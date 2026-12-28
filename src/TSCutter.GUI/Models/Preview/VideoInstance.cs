using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;
using TSCutter.GUI.Rendering;
using static TSCutter.GUI.Utils.CommonUtil;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Services.TransportStream.Analysis;
using TSCutter.GUI.Utils;
using TSCutter.GUI.Utils.Discs;
using TSCutter.GUI.Utils.Media;
using TSCutter.GUI.Utils.TransportStream.Packets;
using TSCutter.Core.Editing;
using TSCutter.FFmpeg.Media;

namespace TSCutter.GUI.Models.Preview;

/// <summary>扫描关键帧时对一个关键包的处理：解码、跳过（已由其他解码实例解出）或停止扫描。</summary>
internal enum KeyPacketDecision { Decode, Skip, Stop }

public partial class VideoInstance(string filePath, bool enableHardwareDecoding = false,
    PreviewStreamSelection? streamSelection = null, Func<bool>? enableSdrToneMapping = null,
    bool retainPreviewFrame = false, bool probeHardwareDecoding = false,
    DiscInput? discInput = null) : IDisposable
{
    private static readonly HashSet<string> HardwareTags = new() 
    { 
        "cuvid", "qsv", "vaapi", "dxva2", "d3d11va", "videotoolbox", "mediacodec", "nvdec", "amf" 
    };

    private const int MAX_FAILURE_COUT = 100;
    private const int FastPathNoFrameThreshold = 8;
    // 逐行刷新码流从恢复点起需要数秒才能刷新完整（实测最长约 9 秒），定位时从更早处连续解码。
    internal const double GradualRefreshPrerollSeconds = FrameAccurateExportService.GradualRefreshPrerollSeconds;
    // MPEG-2 入口包（带序列头的 P 帧）跨过这么长仍没有 I 帧，才认定为帧内刷新，避免误判长 GOP 的普通码流。
    private const double Mpeg2RefreshProbeSeconds = 10;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan KeyFrameProbeTimeout = TimeSpan.FromSeconds(5);
    private MediaReadDeadline? activeReadDeadline;
    private readonly Lock decoderSync = new();
    private bool closed;
    private const int HardwareNoFrameFailureThreshold = 3;
    private const int MaximumEstimatedKeyFrames = 100_000;
    private const int AV_PKT_FLAG_KEY_FRAME = 0x0001;
    private static readonly AVHWDeviceType[] MacHardwareDevices = [AVHWDeviceType.AV_HWDEVICE_TYPE_VIDEOTOOLBOX];
    private static readonly AVHWDeviceType[] WindowsHardwareDevices =
        [AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA, AVHWDeviceType.AV_HWDEVICE_TYPE_DXVA2];
    private static readonly AVHWDeviceType[] NoHardwareDevices = [];

    public long PositionInFile { get; private set; } = -1;
    public long CurrentPts => currentKeyFramePts;
    public double EstimatedKeyFrameIntervalSeconds => keyFrameGap > 0 && timeBase.den != 0
        ? keyFrameGap * timeBase.num / (double)timeBase.den
        : 0;
    public bool Inited { get; private set; } = false;
    internal bool HasIncompleteMatroska => inFc is InterruptibleInputFormatContext { HasIncompleteMatroska: true };
    public bool CanBinaryClip { get; private set; }
    /// <summary>H.264 或 MPEG-2 关键帧都是 P/B 条带的恢复点（逐行刷新）：单独从关键帧解码不完整，需预滚。</summary>
    internal bool UsesGradualRefresh { get; private set; }
    /// <summary>
    /// MPEG-2 帧内刷新：没有 I 帧，关键包由读取层按序列头补标。其他打开同一文件的读取（如播放）也须补标，
    /// 见 <see cref="InterruptibleInputFormatContext.Mpeg2RefreshPointStreamIndex"/>。
    /// </summary>
    internal bool UsesMpeg2RefreshPoints { get; private set; }
    // 解码器不会把 MPEG-2 入口 P 帧标为关键帧；完整解码时按送入的入口包 PTS 认出这些画面。
    private readonly long[] mpeg2RefreshFramePts = [.. Enumerable.Repeat(long.MinValue, 16)];
    private int nextMpeg2RefreshFrame;
    /// <summary>定位到关键帧前需要连续解码的秒数；0 表示关键帧可独立解码。</summary>
    internal double RecoveryPrerollSeconds => UsesGradualRefresh ? GradualRefreshPrerollSeconds : 0;
    public IReadOnlyList<PreviewProgramOption> PreviewPrograms { get; private set; } = [];
    public PreviewStreamSelection? StreamSelection { get; private set; }
    public IReadOnlyList<PreviewSubtitleTrackOption> PreviewSubtitleTracks { get; private set; } = [];
    internal IReadOnlyList<PreviewAudioTrackOption> PreviewAudioTracks { get; private set; } = [];
    internal IReadOnlyList<TsExportTrack> ScrambledTracks { get; private set; } = [];
    /// <summary>按 PID 识别出的杜比 E 轨（只识别可按字节剪辑的 TS）。</summary>
    /// <summary>可以多轨合并为 5.1 的节目（TS 原包导出时）。</summary>
    internal IReadOnlyList<ChannelMergeProgramInfo> ChannelMergePrograms { get; private set; } = [];
    internal IReadOnlyDictionary<int, DolbyETrackInfo> DolbyETracks { get; private set; } =
        new Dictionary<int, DolbyETrackInfo>();
    internal int AudioTrackCount => inFc.Streams.Count(stream => stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO);
    internal double TimelineOriginSeconds => firstFrameTimestamp * timeBase.num / (double)timeBase.den;
    /// <summary>Timecode anchored at the start of the timeline; null when the media has none.</summary>
    public MediaTimecode? Timecode { get; private set; }
    internal bool HasTimecode => Timecode is not null;
    internal int TimeBaseNumerator => timeBase.num;
    internal int TimeBaseDenominator => timeBase.den;
    /// <summary>
    /// 首个关键帧在时间轴上的时间。普通文件以首个关键帧为原点，恒为 0；光盘标题以标题起点为原点，
    /// 首帧可能略晚于 0。
    /// </summary>
    internal double FirstKeyFrameSeconds { get; private set; }
    internal Avalonia.PixelSize CodedVideoSize => new(inVideoStream.Codecpar!.Width, inVideoStream.Codecpar.Height);
    /// <summary>预览节目在 PMT 中声明的 PCR PID；不是 TS 或没有节目信息时为 null。</summary>
    public int? ProgramPcrPid { get; private set; }
    public int ProgramCount { get; private set; }
    internal long TsSyncOffset { get; private set; } = -1;
    internal TsPacketLayout PacketLayout { get; private set; }
    public bool CanRemuxClip { get; private set; }
    internal bool IsFlv => inFc?.IsFlv == true;
    public bool CanClip => CanBinaryClip || CanRemuxClip;
    internal string ClipExtension => Disc is { } disc
        ? disc.Kind == DiscKind.Dvd ? "vob" : "m2ts"
        : CanRemuxClip ? _remuxContainer : PacketLayout.Extension;
    private string _remuxContainer = "mp4";
    /// <summary>默认输出格式就是来源的格式；3GP 等默认换成 MP4 或 MKV 的来源为 false。</summary>
    internal bool ClipExtensionMatchesSource => !CanRemuxClip || Disc is not null ||
        string.Equals(Path.GetExtension(videoPath), "." + ClipExtension, StringComparison.OrdinalIgnoreCase);
    internal IReadOnlyList<RemuxExportTrack> ExportTracks { get; private set; } = [];
    /// <summary>可按字节剪辑的 TS 中可选的轨道（按 PID，节目表中列出的基本流）；其他来源为空。</summary>
    internal IReadOnlyList<TsExportTrack> TsExportTracks { get; private set; } = [];
    /// <summary>预览视频的 PID（TS 中为流 ID）；导出时这条轨道不能取消。</summary>
    internal int VideoPid => inVideoStream.Id;

    /// <summary>H.264 时判断关键帧剪辑终点画面是否还有第二场，交给 TS 终点定位；其他编码为 null。</summary>
    internal unsafe TsClipBoundaryResolver.FieldContinuation? EndFieldContinuation
    {
        get
        {
            if (inVideoStream.Codecpar is not { CodecId: AVCodecID.AV_CODEC_ID_H264 } codec)
                return null;
            AVCodecParameters* raw = codec;
            return H264Splice.FieldContinuation(new ReadOnlySpan<byte>(raw->extradata, raw->extradata_size));
        }
    }
    internal RemuxExportSettings CreateExportSettings() =>
        ClipExportSettings.CreateRemux(inFc, videoStreamIndex, firstFrameTimestamp, timeBase, ClipExtension, Disc);
    public bool IsHardwareDecoding { get; private set; }
    public bool IsHardwareDecodingAvailable { get; private set; }
    public bool IsGpuPresentation { get; private set; }
    public VideoPresentationMode PresentationMode { get; private set; } = VideoPresentationMode.SoftwareBitmap;
    private string hardwareDecoderName = string.Empty;
    private bool AudioMode { get; set; } = false;
    private bool hardwareDecoderOpened;
    private bool useFullPacketDecoding;
    private readonly bool preferHardwareDecoding = enableHardwareDecoding && AppConfig.IsHardwareDecodingSupported;

    /// <summary>硬件解码使用的显卡 Id；null 或显卡已移除时按系统默认选择。</summary>
    internal string? HardwareDecodingDevice { get; init; }

    /// <summary>
    /// 缩略图解码：只解关键帧的解码器跳过环路滤波，小尺寸缩略图看不出差别，4K HEVC 约快一成。
    /// 每个关键帧独立解码，误差不会传给其他画面；完整解码（逐帧、精确定位）仍按规范解码。
    /// </summary>
    internal bool ThumbnailDecoding { get; init; }

    /// <summary>
    /// 在“只解关键帧”和“完整解码每一帧”之间切换当前解码器。完整解码必须按规范做环路滤波，否则误差沿参考帧累积；
    /// 完整解码器替换期间（<see cref="UsesFullDecoder"/>）只切换跳帧，缩略图选项只用于关键帧解码器。
    /// </summary>
    private void SetKeyFramesOnly(bool keyFramesOnly)
    {
        var keyOnly = keyFramesOnly && !useFullPacketDecoding;
        videoDecoder.SkipFrame = keyOnly ? AVDiscard.AVDISCARD_NONKEY : AVDiscard.AVDISCARD_DEFAULT;
        if (ThumbnailDecoding && !UsesFullDecoder)
            videoDecoder.SkipLoopFilter = keyOnly ? AVDiscard.AVDISCARD_ALL : AVDiscard.AVDISCARD_DEFAULT;
    }

    private void ApplyKeyFrameDecodingOptions(CodecContext decoder, bool fullPacketDecoding)
    {
        if (!fullPacketDecoding)
            decoder.SkipFrame = AVDiscard.AVDISCARD_NONKEY;
        if (!fullPacketDecoding && ThumbnailDecoding)
            decoder.SkipLoopFilter = AVDiscard.AVDISCARD_ALL;
    }

    private readonly Lazy<IGpuFramePresenter> gpuFramePresenter = new(GpuFramePresenterFactory.CreateDefault);
    private readonly HostFramePresenter hostFramePresenter = new();
    private Frame? reusableSoftwareFrame;
    private Frame? reusableDecodeFrame;
    private Packet? avs2KeyFrameBoundaryPacket;
    private H264KeyPacketReader? keyPacketReader;
    private (long Position, long Pts, PacketEndSignature Signature)[] keyPacketBoundaries = [];
    private int keyPacketBoundaryCount;
    private int nextKeyPacketBoundary;
    private readonly (long Pts, string? Type)[] keyFrameTypes = new (long, string?)[32];
    private int nextKeyFrameType;
    private List<Codec> softwareDecoders = [];
    
    private FormatContext inFc;
    private CodecContext videoDecoder;
    private MediaStream inVideoStream;
    private int videoStreamIndex = 0;
    private AVRational timeBase;
    private long firstFrameTimestamp = -1;
    private long firstKeyFramePts;
    private bool firstFrameTimestampResolved;
    private long maxPts;
    private long currentKeyFramePts;
    private bool hasDecodedFrame;
    private long keyFrameGap;
    // 关键帧的显示时间比容器定位时比较的时间最多晚多少，见 MeasureKeyFrameSeekLead。
    private long keyFrameSeekLead;
    private long? firstKeyFrameDelay;
    private long lastSeekPts;
    private long recoveryPrerollPts;
    // 预滚期间早于该 PTS 的画面只用于推进解码，不输出、不计为失败。
    private long prerollUntilPts = long.MinValue;
    private double timelineDurationSeconds;
    private long timelineDurationPts;
    private bool isSearchScan;
    
    private readonly string videoPath = filePath;
    public DiscInput? Disc { get; } = discInput;
    private readonly DiscTimeline? discTimeline = discInput?.Kind == DiscKind.BluRay
        ? discInput.CreateTimeline() : null;

    public async Task InitVideoAsync(CancellationToken cancellationToken = default)
    {
        await Task.Run(() => InitVideo(cancellationToken), cancellationToken);
    }

    public void InitVideo() => InitVideo(CancellationToken.None);

    public void InitVideo(CancellationToken cancellationToken)
    {
        lock (decoderSync)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            InitVideoCore(cancellationToken);
        }
    }

    private void InitVideoCore(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var probedBeforeOpening = Disc is null && TsScramblingProbe.ShouldProbeBeforeOpening(videoPath);
        var tsEvidence = probedBeforeOpening ? TsScramblingProbe.ProbeDetails(videoPath, cancellationToken) : null;
        var tsProbe = tsEvidence?.Summary ?? default;
        if (tsProbe.Layout.PacketSize != 0)
            tsProbe.Layout.RequireSupported();
        if (tsProbe.HasScrambledPayload && tsEvidence?.HasClearPes != true)
            throw new ScrambledTsException();

        void OpenInput(long syncOffset = -1)
        {
            RunReadOperation(() =>
            {
                inFc = Disc is { } disc
                    ? InterruptibleInputFormatContext.Open(disc, () => activeReadDeadline?.ShouldInterrupt == true)
                    : InterruptibleInputFormatContext.Open(videoPath,
                        () => activeReadDeadline?.ShouldInterrupt == true, syncOffset);
                inFc.LoadStreamInfo();
                activeReadDeadline!.ThrowIfInterrupted();
                if (IsMainPreview && Disc is null && inFc.InputFormat?.Name == "matroska,webm" &&
                    inFc is InterruptibleInputFormatContext matroska)
                    matroska.HasIncompleteMatroska = MatroskaHeaderProbe.IsIncomplete(videoPath,
                        () => activeReadDeadline.ThrowIfInterrupted());
                return true;
            }, cancellationToken);

            if (!inFc.Streams.Any(stream => stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_VIDEO &&
                                            !stream.IsAttachedPicture))
                throw new NoVideoStreamException();
        }

        try
        {
            OpenInput(tsProbe.IsSupportedTransportStream && tsProbe.Layout.PacketOffset > 0 ? tsProbe.Layout.PacketOffset : -1);
        }
        catch (Exception exception) when (!probedBeforeOpening && Disc is null &&
            exception is FFmpegException or NoVideoStreamException)
        {
            // 普通容器不额外扫描。自动探测失败时才检查其他后缀的损坏 TS。
            tsEvidence = TsScramblingProbe.ProbeDetails(videoPath, cancellationToken);
            tsProbe = tsEvidence.Summary;
            probedBeforeOpening = true;
            if (tsProbe.Layout.PacketSize != 0)
                tsProbe.Layout.RequireSupported();
            if (!tsProbe.IsSupportedTransportStream)
                throw;
            if (tsProbe.HasScrambledPayload && !tsEvidence.HasClearPes)
                throw new ScrambledTsException();
            inFc?.Dispose();
            OpenInput(tsProbe.Layout.PacketOffset);
        }

        var isMpegTs = Disc is null && inFc.InputFormat?.Name == "mpegts";
        // 其他后缀在解复用器确认 TS 后再探测，避免误扫普通容器中的 TS 相似数据。
        if (isMpegTs && !probedBeforeOpening)
        {
            tsEvidence = TsScramblingProbe.ProbeDetails(videoPath, cancellationToken);
            tsProbe = tsEvidence.Summary;
        }
        if (isMpegTs && tsProbe.HasScrambledPayload && tsEvidence?.HasClearPes != true)
            throw new ScrambledTsException();
        // MPEG-TS 解复用器可能直到探测参数时才创建轨道，须按最终流列表再次排除。
        if (isMpegTs)
            PreviewStreamUtil.DiscardScrambledStreams(inFc, tsEvidence);
        CanBinaryClip = isMpegTs && tsProbe.IsSupportedTransportStream;
        CanRemuxClip = Disc is not null || RemuxExportService.CanExport(inFc!);
        if (CanRemuxClip)
        {
            ExportTracks = RemuxExportService.DescribeTracks(inFc);
            if (Disc is null)
                _remuxContainer = RemuxExportService.SourceContainer(inFc, videoPath);
        }
        else if (CanBinaryClip) TsExportTracks = DescribeTsTracks();
        ScrambledTracks = TsExportTracks.Where(track => tsEvidence?.ScrambledPids.Contains(track.Pid) == true).ToArray();
        PacketLayout = tsProbe.Layout;
        if (isMpegTs)
            PacketLayout.RequireSupported();
        TsSyncOffset = CanBinaryClip ? PacketLayout.PacketOffset : -1;
        // 可按字节剪辑的 TS 用压缩包摘要定位终点；DVD 跳转后会以目标时间重建时间戳，导出按摘要找到用户看到的关键帧。
        // 其他格式不分配缓存、不计算摘要。
        if (CanBinaryClip || Disc?.Kind == DiscKind.Dvd)
            keyPacketBoundaries = new (long, long, PacketEndSignature)[16];
        ProgramCount = inFc.Programs.Count;
        PreviewPrograms = PreviewStreamUtil.CreateOptions(inFc);
        inVideoStream = PreviewStreamUtil.ResolveVideo(inFc, streamSelection);
        StreamSelection = PreviewStreamUtil.GetSelection(inFc, inVideoStream, streamSelection);
        PreviewSubtitleTracks = PreviewStreamUtil.CreateSubtitleOptions(inFc, StreamSelection);
        ProgramPcrPid = isMpegTs ? inFc.Programs.Where(program => program.Id == StreamSelection.ProgramId)
            .Select(program => (int?)program.PcrPid).FirstOrDefault() : null;
        if (CanBinaryClip)
        {
            DolbyETracks = DolbyEProbe.Probe(inFc, videoPath, TsSyncOffset, cancellationToken);
            ChannelMergePrograms = ChannelMergeProbe.Probe(inFc);
        }
        PreviewAudioTracks = PreviewStreamUtil.CreateAudioOptions(inFc, StreamSelection, DolbyETracks);
        if (inVideoStream.Codecpar?.CodecId is null)
        {
            throw new Exception("Read Failed!");
        }

        softwareDecoders = Codec.FindDecoders(inVideoStream.Codecpar!.CodecId)
            .Where(x =>
            {
                var name = x.Name;
                // 排除名称中有硬件标识符的解码器
                return HardwareTags.All(tag => !name.Contains(tag, StringComparison.OrdinalIgnoreCase));
            })
            .ToList();
        if (softwareDecoders.Count == 0)
        {
            throw new VideoDecoderUnavailableException(inVideoStream.Codecpar.CodecId.ToString());
        }

        foreach (var decoder in softwareDecoders)
        {
            Console.WriteLine($"Found decoder: {decoder.Name}");
        }

        videoStreamIndex = inVideoStream.Index;
        timeBase = inVideoStream.TimeBase;
        keyPacketReader = CreateKeyPacketReader();
        Timecode = TimecodeUtil.Read(inFc, inVideoStream);
        if (Timecode is null && isMpegTs && Disc is null && !string.IsNullOrEmpty(videoPath))
        {
            // Broadcast recordings may carry a DVB TDT/TOT wall-clock instead of a
            // timecode tag. Use its time of day as the timecode at the timeline start.
            var broadcastOffset = TsSyncOffset >= 0 ? TsSyncOffset : 0;
            var broadcastUtc = TsBroadcastTimecodeProbe.TryReadFirstUtc(videoPath, broadcastOffset);
            var frameRate = inVideoStream.AvgFrameRate.den == 0
                ? 0 : inVideoStream.AvgFrameRate.num / (double)inVideoStream.AvgFrameRate.den;
            if (broadcastUtc is not null && frameRate < 10)
                // Damaged recordings can report a nonsense rate; broadcast timecode
                // uses a nominal PAL rate for its frame numbers in that case.
                frameRate = 25;
            if (broadcastUtc is not null && frameRate >= 1)
                Timecode = TimecodeUtil.FromUtc(broadcastUtc.Value, frameRate);
        }
        FrameAccurateSupport = !CanClip ? FrameAccurateSupport.Container
            : FrameAccurateExportService.CheckSupport(inFc, videoStreamIndex,
                CreateFrameAccurateSettings(CanRemuxClip ? CreateExportSettings() : null).StreamIndices, ClipExtension);
        UpdateTimelineDuration();

        var decoderOpened = preferHardwareDecoding && TryOpenHardwareDecoder();
        if (!preferHardwareDecoding && probeHardwareDecoding)
        {
            // 主预览即使默认软解，也需确认设备及当前编码能否打开；探测上下文立即释放。
            using var hardwareProbe = TryCreateHardwareDecoder(false, out _);
            IsHardwareDecodingAvailable = hardwareProbe is not null;
        }
        if (!decoderOpened)
            decoderOpened = TryOpenSoftwareDecoder();

        if (!decoderOpened)
            throw new VideoDecoderUnavailableException(inVideoStream.Codecpar.CodecId.ToString());

        Console.WriteLine($"GPU presentation: {(gpuFramePresenter.Value.Capabilities.IsAvailable ? "available" : "fallback to bitmap")} - "
            + gpuFramePresenter.Value.Capabilities.UnavailableReason);

        var (firstPts, gap) = ReadKeyFramePacketPts(cancellationToken);
        firstFrameTimestamp = discTimeline is null ? firstPts : 0;
        firstFrameTimestampResolved = true;
        firstKeyFramePts = firstPts;
        FirstKeyFrameSeconds = discTimeline is null ? 0 : Math.Max(0, firstPts * timeBase.num / (double)timeBase.den);
        if (IsFlv && inVideoStream.Duration <= 0)
        {
            var endTimestamp = RunReadOperation(
                () => FlvTimestampUtil.TryReadFinalTimestamp(videoPath, () => activeReadDeadline!.ThrowIfInterrupted()),
                cancellationToken);
            // 直播 FLV 可能缺失时长，或将末尾绝对 DTS 当成时长；截断尾部也会导致时长未知。
            // 仅补足未知值或修正与尾部时间戳吻合的值，保留已有真实时长。
            if (endTimestamp is { } end && (inFc.Duration <= 0 || inFc.Duration == end * 1000) && firstFrameTimestamp >= 0 &&
                timeBase.num == 1 && timeBase.den == 1000 && end > firstFrameTimestamp)
            {
                timelineDurationPts = end - firstFrameTimestamp;
                timelineDurationSeconds = timelineDurationPts / 1000.0;
            }
        }
        maxPts = timelineDurationPts + firstFrameTimestamp;
        keyFrameGap = gap;
        Console.WriteLine($"keyFrameGap: {keyFrameGap}");
        if (UsesGradualRefresh)
        {
            // 恢复点之间的 P 帧携带刷新内容，必须喂入完整码流；之后每次定位都从更早处预滚。
            recoveryPrerollPts = Math.Max(1, (long)Math.Ceiling(GradualRefreshPrerollSeconds * timeBase.den / timeBase.num));
            var reopened = hardwareDecoderOpened && TryOpenHardwareDecoder(fullPacketDecoding: true);
            if (!reopened && !TryOpenSoftwareDecoder(fullPacketDecoding: true))
                throw new VideoDecoderUnavailableException(inVideoStream.Codecpar.CodecId.ToString());
            Console.WriteLine("Gradual intra refresh detected; decoding full packets with preroll.");
            // 智能剪辑以恢复点衔接，复制区开头几秒与原片略有差别（见 H264RefreshSplice）；
            // 只有恢复点的码流只出现在 H.264 与 MPEG-2，两者都支持。
        }
        RunReadOperation(() => { SeekToTime(TimeSpan.Zero); return true; }, cancellationToken);
        
        Inited = true;
    }

    private bool TryOpenHardwareDecoder(bool fullPacketDecoding = false)
    {
        var candidate = TryCreateHardwareDecoder(fullPacketDecoding, out var deviceType);
        IsHardwareDecodingAvailable = candidate is not null;
        if (candidate is null) return false;
        try { ReplaceVideoDecoder(candidate); }
        catch { candidate.Dispose(); throw; }
        hardwareDecoderOpened = true;
        useFullPacketDecoding = fullPacketDecoding;
        IsHardwareDecoding = true;
        IsGpuPresentation = false;
        PresentationMode = VideoPresentationMode.HardwareCpuTransfer;
        hardwareDecoderName = GetHardwareDeviceDisplayName(deviceType);
        Console.WriteLine($"Hardware decoder opened: {hardwareDecoderName} ("
            + (fullPacketDecoding ? "full packets" : "key packets") + ")"
            + (HardwareDecodingDevices.DescribeAdapter(videoDecoder) is { } adapter ? " on " + adapter : string.Empty));
        return true;
    }

    private CodecContext? TryCreateHardwareDecoder(bool fullPacketDecoding, out AVHWDeviceType selectedDevice)
    {
        // 指定设备时只用该设备的接口（Windows 上 DXVA2 序号按显示器编号，无法对应到显卡）。
        var selected = HardwareDecodingDevices.Resolve(HardwareDecodingDevice);
        foreach (var deviceType in selected is null ? GetHardwareDeviceCandidates() : [selected.DeviceType])
        {
            foreach (var decoder in softwareDecoders.AsEnumerable().Reverse())
            {
                if (!decoder.SupportsHardwareDevice(deviceType))
                    continue;

                CodecContext? candidate = null;
                try
                {
                    candidate = new CodecContext(decoder);
                    candidate.FillParameters(inVideoStream.Codecpar!);
                    candidate.PacketTimeBase = inVideoStream.TimeBase;
                    ApplyKeyFrameDecodingOptions(candidate, fullPacketDecoding);
                    // 固定大小的 D3D11VA/DXVA2 表面池为逐帧缓存与保留帧预留余量，避免解码器取不到表面。
                    if (deviceType is AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA or AVHWDeviceType.AV_HWDEVICE_TYPE_DXVA2)
                        candidate.ExtraHardwareFrames = StepCacheHardwareFrameLimit;
                    candidate.AttachHardwareDevice(deviceType, selected?.DeviceArgument);
                    candidate.Open();
                    var opened = candidate;
                    candidate = null;
                    selectedDevice = deviceType;
                    return opened;
                }
                catch (Exception exception)
                {
                    Console.WriteLine($"Failed to open {decoder.Name} with {deviceType}: {exception.Message}");
                }
                finally
                {
                    candidate?.Close();
                    candidate?.Dispose();
                }
            }
        }

        Console.WriteLine("No supported hardware decoder was available; falling back to software decoding.");
        selectedDevice = AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;
        return null;
    }

    internal void MarkHardwareDecodingUnavailable()
    {
        lock (decoderSync) IsHardwareDecodingAvailable = false;
    }

    /// <summary>软解候选顺序：保持原有的倒序优先级，只有 AV1 按 <see cref="Codec.SoftwareDecodingOrder"/> 调整。</summary>
    private IEnumerable<Codec> SoftwareDecoderCandidates => softwareDecoders.AsEnumerable().Reverse()
        .OrderBy(codec => codec.SoftwareDecodingOrder);

    private bool TryOpenSoftwareDecoder(bool fullPacketDecoding = false)
    {
        foreach (var decoder in SoftwareDecoderCandidates)
        {
            CodecContext? candidate = null;
            try
            {
                candidate = new CodecContext(decoder);
                candidate.FillParameters(inVideoStream.Codecpar!);
                candidate.PacketTimeBase = inVideoStream.TimeBase;
                ApplyKeyFrameDecodingOptions(candidate, fullPacketDecoding);
                // 逐行刷新每次定位都要连续解码十余秒画面，默认单线程过慢；自动线程数与播放一致。
                if (fullPacketDecoding && UsesGradualRefresh)
                    candidate.ThreadCount = 0;
                candidate.Open();
                ReplaceVideoDecoder(candidate);
                candidate = null;

                hardwareDecoderOpened = false;
                useFullPacketDecoding = fullPacketDecoding;
                IsHardwareDecoding = false;
                IsGpuPresentation = false;
                PresentationMode = VideoPresentationMode.SoftwareBitmap;
                hardwareDecoderName = string.Empty;
                Console.WriteLine($"Software decoder opened: {decoder.Name}");
                return true;
            }
            catch (Exception exception)
            {
                Console.WriteLine($"Failed to open software decoder {decoder.Name}: {exception.Message}");
            }
            finally
            {
                candidate?.Close();
                candidate?.Dispose();
            }
        }

        return false;
    }

    private void ReplaceVideoDecoder(CodecContext decoder)
    {
        // 缓存的画面可能来自旧解码器的表面池，续解状态也随旧解码器失效。
        ClearStepCache();
        videoDecoder?.Close();
        videoDecoder?.Dispose();
        videoDecoder = decoder;
    }

    private static IReadOnlyList<AVHWDeviceType> GetHardwareDeviceCandidates()
    {
        if (OperatingSystem.IsMacOS())
            return MacHardwareDevices;
        if (OperatingSystem.IsWindows())
            return WindowsHardwareDevices;
        return NoHardwareDevices;
    }

    private static string GetHardwareDeviceDisplayName(AVHWDeviceType deviceType) => deviceType switch
    {
        AVHWDeviceType.AV_HWDEVICE_TYPE_VIDEOTOOLBOX => "VideoToolbox",
        AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA => "D3D11VA",
        AVHWDeviceType.AV_HWDEVICE_TYPE_DXVA2 => "DXVA2",
        _ => deviceType.ToString()
    };

    private void InitAudio(FormatContext inFc)
    {
        inVideoStream = inFc.GetAudioStream();
        if (inVideoStream.Codecpar?.CodecId is null)
        {
            throw new Exception("Read Failed!");
        }

        var decoders = Codec.FindDecoders(inVideoStream.Codecpar!.CodecId).ToList();
        if (decoders.Count == 0)
        {
            throw new Exception("Cant find decoder!");
        }

        videoStreamIndex = inVideoStream.Index;
        timeBase = inVideoStream.TimeBase;
        UpdateTimelineDuration();

        var firstDecoder = decoders.First();
        var audioDecoder = new CodecContext(Codec.FindDecoderById(firstDecoder.Id));
        audioDecoder.FillParameters(inVideoStream.Codecpar!);
        audioDecoder.PacketTimeBase = inVideoStream.TimeBase;
        audioDecoder.Open();
        ReplaceVideoDecoder(audioDecoder);

        keyFrameGap = 90000;
        AudioMode = true;
        IsHardwareDecodingAvailable = false;
        hardwareDecoderOpened = false;
        IsHardwareDecoding = false;
        hardwareDecoderName = string.Empty;
    }
    
    public async Task SeekToTimeAsync(TimeSpan timeSpan, CancellationToken cancellationToken = default)
    {
        await Task.Run(() => RunReadOperation(() =>
        {
            SeekToTime(timeSpan);
            return true;
        }, cancellationToken), cancellationToken);
    }
    
    public async Task SeekFileAsync(long pts)
    {
        await Task.Run(() => SeekFile(pts));
    }

    public Task<DecodeResult> DecodeAtTimeAsync(
        TimeSpan timeSpan,
        int maxWidth = 0,
        int maxHeight = 0,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => RunReadOperation(() =>
        {
            SeekToTime(timeSpan);
            return DecodeNextFrame(1, cancellationToken, maxWidth, maxHeight, isNavigation: false);
        }, cancellationToken), cancellationToken);
    }

    // 同步解码入口：供测试与 headless 场景使用，避免后台线程与 UI 线程互相等待。
    internal static DecodeResult DecodeAtTimeSync(VideoInstance video, TimeSpan timeSpan,
        CancellationToken cancellationToken = default) =>
        video.RunReadOperation(() =>
        {
            video.SeekToTime(timeSpan);
            return video.DecodeNextFrame(1, cancellationToken, 0, 0, isNavigation: false);
        }, cancellationToken);

    internal DecodeResult DecodeNextFrameSync(int count, CancellationToken cancellationToken = default) =>
        RunReadOperation(() => DecodeNextFrame(count, cancellationToken, 0, 0, isNavigation: true),
            cancellationToken);

    // 缩略图保留了原始 PTS，点击时不再经过秒数和 TimeSpan 的往返换算。
    internal Task<DecodeResult?> DecodeKeyFrameAtPtsAsync(long targetPts, CancellationToken cancellationToken = default) =>
        Task.Run(() => RunReadOperation(() => DecodeKeyFrameAtPts(targetPts, cancellationToken),
            cancellationToken), cancellationToken);

    /// <summary>
    /// 解码 PTS 为 <paramref name="targetPts"/> 的关键帧，找不到时返回 null。TS 按时间定位可能落在关键包之后，
    /// 已知它的字节位置时先直接定位过去。
    /// </summary>
    private DecodeResult? DecodeKeyFrameAtPts(long targetPts, CancellationToken cancellationToken, long position = -1)
    {
        if (position >= 0 && Disc is null && inFc.InputFormat?.Name == "mpegts")
            SeekToKeyPacket((targetPts, position));
        else
            Seek(targetPts, AVSEEK_FLAG.Backward);
        var result = DecodeNextFrame(1, cancellationToken, 0, 0, isNavigation: false);
        if (result.FramePts == targetPts)
            return result;
        result.BitmapLease?.Dispose();
        if (result.BitmapLease is null)
            result.Bitmap?.Dispose();
        result.GpuFrame?.Dispose();
        // TS 索引可能落到目标之后；提前预读，并逐帧核对原始 PTS。
        // 片头允许 seek 到首帧之前，避免带 B 帧的 TS 漏掉第一个 GOP。
        Seek(targetPts - Math.Max(1, keyFrameGap * 2), AVSEEK_FLAG.Backward);
        for (var attempt = 0; attempt < 32; attempt++)
        {
            result = DecodeNextFrame(1, cancellationToken, 0, 0, isNavigation: false);
            if (result.FramePts == targetPts)
                return result;
            result.BitmapLease?.Dispose();
            if (result.BitmapLease is null)
                result.Bitmap?.Dispose();
            result.GpuFrame?.Dispose();
            if (result.FramePts > targetPts)
                break;
        }
        return null;
    }

    /// <summary>
    /// 定位并解码不晚于目标 PTS 的第一个关键帧（用于播放画面标记后吸附合法剪辑边界）。
    /// 返回 null 表示范围内找不到关键帧；调用方负责释放结果位图。
    /// </summary>
    internal Task<DecodeResult?> DecodeKeyFrameAtOrBeforePtsAsync(long targetPts, CancellationToken cancellationToken = default) =>
        Task.Run(() => RunReadOperation<DecodeResult?>(() =>
            DecodePreviousKeyFrame(-1, targetPts + 1, cancellationToken), cancellationToken), cancellationToken);

    internal Task SeekBeforeTimeAsync(TimeSpan time, CancellationToken cancellationToken) =>
        Task.Run(() => RunReadOperation(() =>
        {
            var target = Math.Clamp(TimeSpanToPts(time), firstFrameTimestamp, Math.Max(firstFrameTimestamp, maxPts - 1));
            // 带 B 帧的 TS 在首帧 PTS 处 seek 也可能越过首个 GOP，需允许向片头之前预读。
            if (target == firstFrameTimestamp)
                Seek(target - Math.Max(1, keyFrameGap * 2), AVSEEK_FLAG.Backward);
            else
                SeekBeforeAcrossGap(target, cancellationToken);
            return true;
        }, cancellationToken), cancellationToken);

    public void SeekToTime(TimeSpan timeSpan)
    {
        var targetTimestamp = TimeSpanToPts(timeSpan);
        targetTimestamp = Math.Min(maxPts, targetTimestamp);
        // TS 在首帧 PTS 处向前 seek 可能越过首个 GOP，片头须允许从其之前预读。
        if (targetTimestamp <= firstFrameTimestamp)
            Seek(firstFrameTimestamp - Math.Max(1, keyFrameGap * 2), AVSEEK_FLAG.Backward);
        else
        {
            // 逐行刷新从更早处预滚，按显示时间取画面，不需要扣除。
            var lead = UsesGradualRefresh ? 0 : keyFrameSeekLead;
            Seek(targetTimestamp - lead);
        }
    }

    /// <summary>
    /// 带 B 帧时关键帧的解码时间早于显示时间。TS 与 AVI 按解码时间定位，时间正好落在关键帧上也会跳到下一个，
    /// 因此记下两者的最大差值，按时间定位时先扣除。MP4 定位时已扣除开头画面的差值，只记其后关键帧多出的部分。
    /// 其他格式按显示时间定位，光盘有自己的定位接口，都不需要。
    /// </summary>
    private void MeasureKeyFrameSeekLead(Packet packet)
    {
        if (Disc is not null || packet.Pts == FF.AV_NOPTS_VALUE || packet.Dts == FF.AV_NOPTS_VALUE)
            return;
        var delay = packet.Pts - packet.Dts;
        firstKeyFrameDelay ??= delay;
        var lead = inFc.InputFormat?.Name switch
        {
            "mpegts" or "avi" => delay,
            "mov,mp4,m4a,3gp,3g2,mj2" => delay - firstKeyFrameDelay.Value,
            _ => 0
        };
        // 超过一秒的差值来自损坏的时间戳，采用它会让之后的定位都提前。
        if (lead <= timeBase.den / Math.Max(1, timeBase.num))
            keyFrameSeekLead = Math.Max(keyFrameSeekLead, lead);
    }

    public void SeekFile(long pts)
    {
        RunReadOperation(() =>
        {
            Console.WriteLine($"SeekFile lastSeekPts: {lastSeekPts}, targetPts: {pts}");
            lastSeekPts = pts;
            ResetStepReadPosition();
            inFc.SeekFrame(pts - keyFrameGap * 4, videoStreamIndex);
            activeReadDeadline!.ThrowIfInterrupted();
            PrerollToRecoveredKeyFrame(pts - keyFrameGap * 4, 0);
            videoDecoder.FlushBuffers();
            keyPacketReader?.Reset();
            Array.Clear(keyFrameTypes);
            nextKeyFrameType = 0;
            return true;
        }, CancellationToken.None);
    }

    public void Seek(long pts, AVSEEK_FLAG flag = 0)
    {
        RunReadOperation(() =>
        {
            // FLV 及 EOF 重试从目标之前的关键帧开始，避免向前定位找不到帧。
            if (flag == 0 && IsFlv)
                flag = AVSEEK_FLAG.Backward;
            Console.WriteLine($"lastSeekPts: {lastSeekPts}, targetPts: {pts}, flag: {flag}");
            lastSeekPts = pts;
            ResetStepReadPosition();
            if (Disc is not null)
                pts = Math.Max(0, pts);
            try
            {
                inFc.SeekFrame(pts, videoStreamIndex, flag);
            }
            catch (FFmpegException) when (Disc is { Kind: DiscKind.Dvd })
            {
                activeReadDeadline!.ThrowIfInterrupted();
                // dvdnav 到达标题末尾后可能无法再次定位，重新打开读取上下文后重试一次。
                var replacement = InterruptibleInputFormatContext.Open(Disc, () => activeReadDeadline?.ShouldInterrupt == true);
                try
                {
                    replacement.LoadStreamInfo();
                    try
                    {
                        replacement.SeekFrame(pts, videoStreamIndex, flag);
                    }
                    catch (FFmpegException)
                    {
                        // 标题结尾附近及之后不能向后定位，改从结尾之前读起。
                        activeReadDeadline!.ThrowIfInterrupted();
                        flag = AVSEEK_FLAG.Backward;
                        replacement.SeekFrame(Math.Min(pts, maxPts), videoStreamIndex, flag);
                    }
                }
                catch
                {
                    replacement.Dispose();
                    throw;
                }
                inFc.Dispose();
                inFc = replacement;
                inVideoStream = inFc.Streams[videoStreamIndex];
            }
            catch (FFmpegException) when (Disc is null)
            {
                // 晚于最后一个关键帧的位置，MP4、MKV 等格式向后找不到关键帧就会失败：改取另一方向最近的关键帧。
                activeReadDeadline!.ThrowIfInterrupted();
                flag ^= AVSEEK_FLAG.Backward;
                inFc.SeekFrame(pts, videoStreamIndex, flag);
            }
            activeReadDeadline!.ThrowIfInterrupted();
            PrerollToRecoveredKeyFrame(pts, flag);
            videoDecoder.FlushBuffers();
            keyPacketReader?.Reset();
            Array.Clear(keyFrameTypes);
            nextKeyFrameType = 0;
            return true;
        }, CancellationToken.None);
    }

    /// <summary>
    /// 逐行刷新码流：先读出普通定位会落到的关键包，再从其之前 <see cref="GradualRefreshPrerollSeconds"/> 处连续解码，
    /// 早于该关键包的画面全部丢弃。调用方看到的仍是同一个关键帧，只是画面已刷新完整。
    /// </summary>
    private void PrerollToRecoveredKeyFrame(long pts, AVSEEK_FLAG flag)
    {
        prerollUntilPts = long.MinValue;
        if (recoveryPrerollPts <= 0)
            return;
        long? landing = null;
        foreach (var packet in inFc.ReadPackets())
        {
            activeReadDeadline!.ThrowIfInterrupted();
            if (packet.StreamIndex == videoStreamIndex && packet.Pts != FF.AV_NOPTS_VALUE
                && (packet.Flags & AV_PKT_FLAG_KEY_FRAME) != 0)
            {
                landing = packet.Pts;
                break;
            }
        }
        if (landing is { } target)
        {
            inFc.SeekFrame(target - recoveryPrerollPts, videoStreamIndex, AVSEEK_FLAG.Backward);
            prerollUntilPts = target;
        }
        else
        {
            // 之后已没有关键包：恢复原定位，让调用方按文件尾处理。
            inFc.SeekFrame(pts, videoStreamIndex, flag);
        }
        activeReadDeadline!.ThrowIfInterrupted();
    }

    public async Task<DecodeResult> DecodeNextFrameAsync(int count = 1, CancellationToken cancellationToken = default)
    {
        return await Task.Run(() => RunReadOperation(
            () => DecodeNextFrame(count, cancellationToken, 0, 0, isNavigation: true), cancellationToken), cancellationToken);
    }

    /// <summary>
    /// 并行扫描关键帧的条件：只解关键包的软解码。光盘标题的时间线需要映射，逐行刷新素材必须连续解码，
    /// 硬件解码本身已足够快且每个实例都占用显存，均只用一个解码实例。
    /// </summary>
    internal bool SupportsParallelKeyFrameScan =>
        Disc is null && !useFullPacketDecoding && !hardwareDecoderOpened && !UsesGradualRefresh;

    /// <summary>
    /// 按文件中的包顺序扫描关键帧，供画面搜索使用。
    /// 扫描结束时返回空结果，不像交互式跳帧那样回退并重试。
    /// <paramref name="keyPacketFilter"/> 在解码前按关键包的 PTS 决定解码、跳过（已由其他解码实例解出）或停止；
    /// 只在只解关键包时生效，返回“停止”时与扫描结束一样返回空结果。
    /// </summary>
    internal Task<DecodeResult?> DecodeNextSearchFrameAsync(
        int maxWidth, int maxHeight, CancellationToken cancellationToken, Func<long, KeyPacketDecision>? keyPacketFilter = null)
    {
        return Task.Run(() => RunReadOperation(() =>
        {
            isSearchScan = true;
            try
            {
                try
                {
                    return DecodeNextSearchFrame(maxWidth, maxHeight, cancellationToken, keyPacketFilter);
                }
                catch (FullDecodeRequiredException exception)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!TryOpenSoftwareDecoder(fullPacketDecoding: true))
                        ThrowDecodeFailure();

                    // 从首次失败的关键包前预读，避免重新扫描已搜索过的长片段。
                    Seek(Math.Max(SeekFloorPts, (exception.ResumePts ?? lastSeekPts) - keyFrameGap * 2),
                        AVSEEK_FLAG.Backward);
                    return DecodeNextSearchFrame(maxWidth, maxHeight, cancellationToken);
                }
            }
            finally
            {
                isSearchScan = false;
            }
        }, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// 扫描在中途停止后，取出解码器中仍缓存的关键帧（H.264、MPEG-2 等有重排序延迟），再重置解码器，
    /// 之后可以重新定位继续使用。
    /// </summary>
    internal Task<IReadOnlyList<DecodeResult>> DrainSearchFramesAsync(int maxWidth, int maxHeight,
        CancellationToken cancellationToken) =>
        Task.Run(() => RunReadOperation(() =>
        {
            isSearchScan = true;
            var results = new List<DecodeResult>();
            try
            {
                Collect(null);
                // 已经读出、等前面的画面取完才送入的关键包，同样取出它的画面。
                if (keyPacketReader is { HasReturnedKey: true })
                {
                    foreach (var packet in inFc.ReadPackets())
                    {
                        Collect(DecodeKeyFramePacket(packet, cancellationToken, maxWidth, maxHeight, preserveRemainingOutput: true));
                        break;
                    }
                }
                return (IReadOnlyList<DecodeResult>)results;
            }
            catch
            {
                foreach (var item in results)
                {
                    item.BitmapLease?.Dispose();
                    if (item.BitmapLease is null)
                        item.Bitmap?.Dispose();
                    item.GpuFrame?.Dispose();
                }
                throw;
            }
            finally
            {
                videoDecoder.FlushBuffers();
                keyPacketReader?.Reset();
                isSearchScan = false;
            }

            void Collect(DecodeResult? result)
            {
                result ??= DecodePacket(null, cancellationToken, maxWidth, maxHeight, preserveRemainingOutput: true);
                while (result is not null)
                {
                    results.Add(result);
                    result = DecodePacket(null, cancellationToken, maxWidth, maxHeight, preserveRemainingOutput: true);
                }
            }
        }, cancellationToken), cancellationToken);

    private DecodeResult? DecodeNextSearchFrame(
        int maxWidth, int maxHeight, CancellationToken cancellationToken, Func<long, KeyPacketDecision>? keyPacketFilter = null)
    {
        // 上次可能在一个包或 EOF 中取到关键帧后提前返回；先接收剩余输出。
        var pending = DecodePacket(null, cancellationToken, maxWidth, maxHeight, receiveOnly: true);
        if (pending is not null) return pending;
        var failures = 0;
        long? firstFailedKeyPts = null;
        foreach (var packet in inFc.ReadPackets())
        {
            cancellationToken.ThrowIfCancellationRequested();
            activeReadDeadline!.ThrowIfInterrupted();
            if (packet.StreamIndex != videoStreamIndex
                || (!useFullPacketDecoding && !IsTimelinePts(packet.Pts)))
                continue;

            var isKeyPacket = (packet.Flags & AV_PKT_FLAG_KEY_FRAME) != 0;
            if (!useFullPacketDecoding && !isKeyPacket)
                continue;
            if (!useFullPacketDecoding && keyPacketFilter?.Invoke(packet.Pts) is { } decision && decision != KeyPacketDecision.Decode)
            {
                if (decision == KeyPacketDecision.Stop)
                    return null;
                continue;
            }

            var result = DecodeKeyFramePacket(packet, cancellationToken, maxWidth, maxHeight, preserveRemainingOutput: true);
            if (result is not null)
                return result;
            if (!isKeyPacket || packet.Pts < prerollUntilPts)
                continue;

            firstFailedKeyPts ??= packet.Pts;
            if (++failures > MAX_FAILURE_COUT)
                ThrowDecodeFailure();
            if (!useFullPacketDecoding && failures >= FastPathNoFrameThreshold)
                throw new FullDecodeRequiredException(firstFailedKeyPts);
        }

        activeReadDeadline!.ThrowIfInterrupted();
        // 文件尾仍可能缓存最后一个关键帧，发送空包取出延迟输出。
        return DecodePacket(null, cancellationToken, maxWidth, maxHeight, preserveRemainingOutput: true);
    }

    private DecodeResult? DecodeKeyFramePacket(Packet packet, CancellationToken cancellationToken,
        int maxWidth, int maxHeight, bool preserveRemainingOutput = false)
    {
        if ((packet.Flags & AV_PKT_FLAG_KEY_FRAME) != 0)
            MeasureKeyFrameSeekLead(packet);
        // 开放 GOP 的 H.264：解码器会把这个关键帧排到前一个之前时，先取完已有的画面，再清空解码器重新开始排序。
        if (!useFullPacketDecoding && keyPacketReader?.AppearsEarlier(packet) == true)
        {
            if (DecodePacket(null, cancellationToken, maxWidth, maxHeight, preserveRemainingOutput: true) is { } earlier)
            {
                keyPacketReader.Return(packet, inFc);
                return earlier;
            }
            videoDecoder.FlushBuffers();
        }
        // 场编码的关键帧连同第二场一起解码；完整解码时两个场都会依次送入。
        var fieldPair = useFullPacketDecoding ? null : keyPacketReader?.Join(packet, inFc);
        activeReadDeadline?.ThrowIfInterrupted();
        var result = DecodePacket(packet, cancellationToken, maxWidth, maxHeight, preserveRemainingOutput: preserveRemainingOutput,
            payload: fieldPair);
        // HEVC 和 AVS2 仅喂关键包时会积压延迟输出；HEVC 还可能因跳过 POC 回绕而误判重复画面。
        // 每个关键包独立排空并重置解码状态，避免误回退为整个 GOP 的完整解码。
        // 硬解同样需要：重排序深度较大时，不重置的解码器要积压多帧才输出；IDR 与场景切换处的 CRA 混用时，
        // CRA 还会引用没有送入的参考帧而不出画面。连续几个关键包没有画面即判定硬解失败，整段改为完整解码，
        // 之后每次跳转都很慢。AVS2 没有硬件解码器，仍只在软解时处理。
        if (!useFullPacketDecoding
            && (inVideoStream.Codecpar!.CodecId is AVCodecID.AV_CODEC_ID_HEVC
                || inVideoStream.Codecpar.CodecId is AVCodecID.AV_CODEC_ID_AVS2 && !hardwareDecoderOpened))
        {
            try
            {
                // libdavs2 缓存最后一个输入包；直接排空会跳过该包的防伪码移除，导致首帧丢失或画面损坏。
                // 先送独立的序列结束边界，让关键包经过正常处理，再取出延迟画面；不解码中间的 P/B 帧。
                if (inVideoStream.Codecpar.CodecId == AVCodecID.AV_CODEC_ID_AVS2)
                    result ??= DecodePacket(GetAvs2KeyFrameBoundaryPacket(), cancellationToken, maxWidth, maxHeight,
                        preserveRemainingOutput: preserveRemainingOutput);
                // 发送空包进入排空流程，取出仍缓存在解码器中的延迟画面。
                result ??= DecodePacket(null, cancellationToken, maxWidth, maxHeight, preserveRemainingOutput: preserveRemainingOutput);
            }
            finally
            {
                // 清理排空和重排状态，恢复接收下一个关键包，无需重新打开解码器。
                videoDecoder.FlushBuffers();
            }
        }
        return result;
    }

    private unsafe H264KeyPacketReader? CreateKeyPacketReader() => H264KeyPacketReader.Create(inVideoStream.Codecpar!);

    private unsafe Packet GetAvs2KeyFrameBoundaryPacket()
    {
        if (avs2KeyFrameBoundaryPacket is not null)
            return avs2KeyFrameBoundaryPacket;
        var packet = new Packet();
        try
        {
            AVPacket* raw = packet;
            FFmpegException.Check(FF.av_new_packet(raw, 4));
            raw->data[0] = raw->data[1] = 0;
            raw->data[2] = 1;
            raw->data[3] = 0xB1; // AVS2 sequence_end_code，仅用于结束独立关键帧的解码，不修改输入文件。
            return avs2KeyFrameBoundaryPacket = packet;
        }
        catch
        {
            packet.Dispose();
            throw;
        }
    }

    private DecodeResult DecodeNextFrame(
        int count,
        CancellationToken cancellationToken,
        int maxWidth,
        int maxHeight,
        bool isNavigation)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // 关键帧导航从当前读取位置继续；逐帧画面取自缓存时先恢复到该帧之后的位置。
        RestoreStepReadPosition(cancellationToken);
        var anchorPts = currentKeyFramePts;
        // 已在片头时按单步钳位处理，避免粗跳反复查找不存在的更早画面。
        if (count < -1 && isNavigation && anchorPts <= firstFrameTimestamp)
            count = -1;
        try
        {
            // 只有单步回退查找精确相邻帧；前 10/20 按估算间隔直接定位，避免扫描整段候选帧。
            if (count == -1 && isNavigation)
                return DecodePreviousKeyFrame(count, anchorPts, cancellationToken);
            // 逐帧解码已经读过下一个关键帧的包：直接定位到它，继续往后读会漏掉。
            if (count == 1 && isNavigation && FindReadKeyPacketAfter(anchorPts) is { } key
                && (DecodeKeyFrameAtPts(key.Pts, cancellationToken, key.Position)
                    ?? DecodeFollowingKeyFrame(count, anchorPts, cancellationToken)) is { } next)
                return next;
            return DecodeNextFrame(
                count,
                anchorPts,
                true,
                0,
                cancellationToken,
                maxWidth,
                maxHeight,
                requireForwardAfterAnchor: isNavigation && count > 0 && Disc?.Kind == DiscKind.Dvd,
                stepAnchorPts: isNavigation && count > 0 && hasDecodedFrame ? anchorPts : null);
        }
        catch (HardwareDecodeException exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Console.WriteLine($"Hardware decoding failed: {exception.InnerException?.Message ?? exception.Message}");
            return DecodeWithFullPacketFallback(
                count, anchorPts, isNavigation, cancellationToken, maxWidth, maxHeight,
                tryHardwareFirst: !useFullPacketDecoding && exception.AllowFullPacketRetry,
                failurePts: exception.RetryPts);
        }
        catch (FullDecodeRequiredException)
        {
            return DecodeWithFullPacketFallback(
                count, anchorPts, isNavigation, cancellationToken, maxWidth, maxHeight);
        }
    }

    private DecodeResult DecodePreviousKeyFrame(int count, long anchorPts, CancellationToken token)
    {
        var steps = Math.Abs(count);
        var distance = Math.Max(1, keyFrameGap) * (steps + 1);
        long? selected = null;
        // 锚点之前紧挨着时间戳跳变时，按时间往前退只会落在跳变的空白里：改从跳变之前的关键包向前预读。
        (long Pts, long Position)? gapKey = null;
        var gapDistance = 0L;
        var scanMode = isSearchScan;
        try
        {
            isSearchScan = true;
            for (var attempt = 0; attempt < 8; attempt++)
            {
                var start = Math.Max(firstFrameTimestamp, gapKey is { } gap ? gap.Pts - gapDistance : anchorPts - distance);
                if (start == firstFrameTimestamp)
                    Seek(start - Math.Max(1, keyFrameGap * 2), AVSEEK_FLAG.Backward);
                else if (gapKey is { } key && gapDistance == 0)
                    SeekToKeyPacket(key);
                else
                    Seek(start, AVSEEK_FLAG.Backward);
                var preceding = new SortedSet<long>();
                var reachedAnchor = false;
                long? lastPts = null;
                long observedGap = 0;
                for (var index = 0; index < Math.Max(48, steps * 4); index++)
                {
                    token.ThrowIfCancellationRequested();
                    var frame = DecodeNextSearchFrame(320, 180, token);
                    if (frame is null)
                    {
                        reachedAnchor = true;
                        break;
                    }
                    var pts = frame.FramePts;
                    frame.BitmapLease?.Dispose();
                    if (frame.BitmapLease is null)
                        frame.Bitmap?.Dispose();
                    frame.GpuFrame?.Dispose();
                    if (pts >= anchorPts)
                    {
                        reachedAnchor = true;
                        break;
                    }
                    if (pts >= firstFrameTimestamp)
                    {
                        preceding.Add(pts);
                        if (preceding.Count > steps)
                            preceding.Remove(preceding.Min);
                        if (lastPts is { } previous && pts > previous)
                            observedGap = pts - previous;
                        lastPts = pts;
                    }
                }
                // seek 只是预读起点，必须扫描到原位置，再按实际 PTS 选择最近的前 N 个关键帧。
                // 直接返回预读后第一帧会把“向前一帧”变成跳过两帧甚至更多。
                if (reachedAnchor && (preceding.Count >= steps || start == firstFrameTimestamp))
                {
                    selected = preceding.Count > 0 ? preceding.Min : anchorPts;
                    break;
                }
                if (gapKey is not null)
                {
                    // 跳变之前的关键帧还不够：从跳变之前继续向前加倍；预读预算用完时按实际间隔重新估算，与下面相同。
                    gapDistance = !reachedAnchor
                        ? Math.Max(1, observedGap > 0 ? observedGap : keyFrameGap) * (steps + 1)
                        : gapDistance == 0 ? Math.Max(1, keyFrameGap) * (steps + 1) : gapDistance * 2;
                    continue;
                }
                // 扫描到了锚点，之前的关键帧却不够：起点可能落在时间戳跳变的空白里，扫描实际从跳变之后开始。
                if (reachedAnchor && FindKeyPacketBeforeGap(start, token) is { } found)
                {
                    gapKey = found;
                    continue;
                }
                distance = reachedAnchor ? distance * 2
                    : Math.Max(1, observedGap > 0 ? observedGap : keyFrameGap) * (steps + 2);
            }
        }
        finally { isSearchScan = scanMode; }
        // 扫描结束时游标已到原位置，重新精确解码选中帧，保证随后的“下一帧”也相邻。
        if (selected is { } target && DecodeKeyFrameAtPts(target, token) is { } result)
            return result;
        throw new InvalidOperationException("Unable to locate the previous keyframe.");
    }

    /// <summary>
    /// 往后跳读到了文件尾：从锚点重新向后数，取其后第 <paramref name="count"/> 个关键帧，不足时取最后一个；
    /// 锚点之后没有关键帧时取锚点处或之前最近的一个。选中的关键帧无法单独解码时返回 null。
    /// </summary>
    private DecodeResult? DecodeFollowingKeyFrame(int count, long anchorPts, CancellationToken token)
    {
        long? selected = null;
        var scanMode = isSearchScan;
        try
        {
            isSearchScan = true;
            // 与精确定位相同，提前预读：TS 可能落到目标之后。
            Seek(anchorPts - Math.Max(1, keyFrameGap * 2), AVSEEK_FLAG.Backward);
            while (count > 0 && DecodeNextSearchFrame(320, 180, token) is { } frame)
            {
                frame.BitmapLease?.Dispose();
                if (frame.BitmapLease is null)
                    frame.Bitmap?.Dispose();
                frame.GpuFrame?.Dispose();
                if (frame.FramePts <= selected)
                    continue;
                selected = frame.FramePts;
                if (selected > anchorPts)
                    count--;
            }
        }
        finally { isSearchScan = scanMode; }
        return DecodeKeyFrameAtPts(selected ?? anchorPts, token);
    }

    private DecodeResult DecodeWithFullPacketFallback(
        int count, long anchorPts, bool isNavigation,
        CancellationToken cancellationToken, int maxWidth, int maxHeight,
        bool tryHardwareFirst = false, long? failurePts = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var targetPts = isNavigation
            ? ResolveHardwareFallbackSeekPts(count, anchorPts, lastSeekPts, failurePts)
            : lastSeekPts;
        var selectionAnchorPts = count < 0 ? anchorPts : targetPts - 1;

        // 快速硬解没有画面时，先让同一设备接收完整码流；设备仍失败才用软解。
        if (tryHardwareFirst && TryOpenHardwareDecoder(fullPacketDecoding: true))
        {
            try
            {
                return DecodeFullPacketsFromTarget();
            }
            catch (HardwareDecodeException exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Console.WriteLine($"Full-packet hardware decoding failed, switching to software: "
                    + (exception.InnerException?.Message ?? exception.Message));
            }
        }

        if (hardwareDecoderOpened) IsHardwareDecodingAvailable = false;
        if (!TryOpenSoftwareDecoder(fullPacketDecoding: true))
            ThrowDecodeFailure();
        return DecodeFullPacketsFromTarget();

        DecodeResult DecodeFullPacketsFromTarget()
        {
            if (count == -1 && isNavigation)
                return DecodePreviousKeyFrame(count, anchorPts, cancellationToken);
            var prerollPts = Math.Max(SeekFloorPts, targetPts - keyFrameGap * 2);
            Seek(prerollPts, AVSEEK_FLAG.Backward);
            return DecodeNextFrame(
                count,
                selectionAnchorPts,
                applyInitialSeek: false,
                retryCount: 0,
                cancellationToken: cancellationToken,
                maxWidth: maxWidth,
                maxHeight: maxHeight,
                requireForwardAfterAnchor: count >= 0,
                stepAnchorPts: isNavigation && count > 0 && hasDecodedFrame ? anchorPts : null);
        }
    }

    private DecodeResult DecodeNextFrame(
        int count,
        long anchorPts,
        bool applyInitialSeek,
        int retryCount,
        CancellationToken cancellationToken,
        int maxWidth,
        int maxHeight,
        bool requireForwardAfterAnchor = false,
        long? stepAnchorPts = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var failureCount = 0;
        var backward = count < 0;

        if (retryCount > MAX_FAILURE_COUT)
            ThrowDecodeFailure();
        
        // 一次跳多个关键帧时按估算间隔定位，随后取定位处的第一个关键帧。目标比第 N 个关键帧的估算位置
        // 少半个间隔：向后定位取不晚于目标的关键帧、向前定位取不早于目标的关键帧，间隔均匀时正好移动 N 个，
        // 间隔略有出入也不会多走或少走一个。
        var gap = Math.Abs(keyFrameGap);
        if (applyInitialSeek && count < 0)
        {
            var targetPts = Math.Max(SeekFloorPts, currentKeyFramePts - gap * Math.Abs(count) + gap / 2);
            Seek(targetPts, AVSEEK_FLAG.Backward);
        }

        if (applyInitialSeek && count > 1)
        {
            var targetPts = Math.Min(maxPts, currentKeyFramePts + gap * count - gap / 2);
            // DVD 不能定位到标题结尾，超出时直接从锚点往后数。
            if (targetPts == maxPts && Disc?.Kind == DiscKind.Dvd && stepAnchorPts is { } anchor
                && DecodeFollowingKeyFrame(count, anchor, cancellationToken) is { } lastKeyFrame)
                return lastKeyFrame;
            Seek(targetPts);
        }

        // 上次取到画面后，解码器中可能还有已解出的后续关键帧，先取完再读新的包，否则会漏掉它们。
        while (DecodePacket(null, cancellationToken, maxWidth, maxHeight, receiveOnly: true) is { } pending)
        {
            if (AcceptOrDispose(pending))
                return pending;
        }

        foreach (var packet in inFc.ReadPackets())
        {
            cancellationToken.ThrowIfCancellationRequested();
            activeReadDeadline?.ThrowIfInterrupted();
            if (packet.StreamIndex != videoStreamIndex
                || (!useFullPacketDecoding && !IsTimelinePts(packet.Pts)))
                continue;
            var isKeyPacket = (packet.Flags & AV_PKT_FLAG_KEY_FRAME) != 0;
            if (!useFullPacketDecoding && !isKeyPacket)
            {
                // Console.WriteLine($"Skip[NonKey] packet: {packet.Pts}");
                continue;
            }

            if (!useFullPacketDecoding)
                Console.WriteLine($"Current packet: {packet.Pts}");
            // PositionInFile = packet.Position;
            // Console.WriteLine($"Current packet positon: {packet.Position}");

            var result = DecodeKeyFramePacket(packet, cancellationToken, maxWidth, maxHeight, preserveRemainingOutput: true);
            if (result != null)
            {
                if (AcceptOrDispose(result))
                    return result;
                if (backward)
                    break;
                continue;
            }
            if (!isKeyPacket || packet.Pts < prerollUntilPts)
                continue;
            failureCount++;
            if (!useFullPacketDecoding && !hardwareDecoderOpened
                && failureCount >= FastPathNoFrameThreshold)
                throw new FullDecodeRequiredException();
            // 硬解设备在首帧初始化失败时通常只返回空结果，不会抛出异常。
            // 连续几个关键包都没有帧即可判定硬解链路不可用，及时切换软件解码。
            if (failureCount > MAX_FAILURE_COUT
                || (hardwareDecoderOpened && failureCount >= HardwareNoFrameFailureThreshold))
                ThrowDecodeFailure();
            Console.WriteLine("result is null");
        }

        activeReadDeadline?.ThrowIfInterrupted();
        // 文件尾可能还有几个关键帧没有输出，取第一个合适的，其余留给下次。
        for (var delayed = DecodePacket(null, cancellationToken, maxWidth, maxHeight, preserveRemainingOutput: true);
             delayed is not null; delayed = DecodePacket(null, cancellationToken, maxWidth, maxHeight, receiveOnly: true))
        {
            if (AcceptOrDispose(delayed))
                return delayed;
        }
        var endSeekPts = lastSeekPts;
        if (stepAnchorPts is { } stepAnchor && DecodeFollowingKeyFrame(count, stepAnchor, cancellationToken) is { } following)
            return following;
        // 没找到合适的关键帧，稍微向前 seek 后重试。
        if (!AudioMode && endSeekPts - 1000 < SeekFloorPts)
            throw new Exception("Decode Failed!");

        // 片尾可能有很长一段没有关键帧：多次重试仍未遇到时逐渐加大步长。
        var retryStep = backward ? keyFrameGap : (keyFrameGap / 2) << (retryCount / 16);
        var retryPts = endSeekPts - retryStep;
        // 向前跳的目标落在时间戳跳变的空白里时，按时间重试只会一直落回跳变之后，直到报解码失败：
        // 改为定位到跳变之前的最后一个关键帧，即不晚于目标的关键帧。
        if (backward && FindKeyPacketBeforeGap(retryPts, cancellationToken) is { } beforeGap)
            SeekToKeyPacket(beforeGap);
        else
            Seek(retryPts, backward ? AVSEEK_FLAG.Backward : 0);
        return DecodeNextFrame(
            backward ? -1 : 1,
            anchorPts,
            applyInitialSeek: false,
            retryCount: retryCount + 1,
            cancellationToken: cancellationToken,
            maxWidth: maxWidth,
            maxHeight: maxHeight,
            requireForwardAfterAnchor: requireForwardAfterAnchor);

        bool AcceptOrDispose(DecodeResult result)
        {
            if (IsDecodedFrameAtRequestedSide(backward, requireForwardAfterAnchor, currentKeyFramePts, anchorPts))
                return true;
            Console.WriteLine($"Skip[SameOrLaterFrame] keyFrame: {currentKeyFramePts}, anchorPts: {anchorPts}");
            result.BitmapLease?.Dispose();
            if (result.BitmapLease is null)
                result.Bitmap?.Dispose();
            result.GpuFrame?.Dispose();
            return false;
        }
    }

    internal static long ResolveHardwareFallbackSeekPts(
        int count,
        long anchorPts,
        long lastSeekPts,
        long? failurePts)
    {
        if (count < 0)
            return failurePts ?? lastSeekPts;

        var firstPtsAfterAnchor = anchorPts == long.MaxValue ? long.MaxValue : anchorPts + 1;
        return Math.Max(firstPtsAfterAnchor, failurePts ?? lastSeekPts);
    }

    internal static bool IsDecodedFrameAtRequestedSide(
        bool backward,
        bool requireForwardAfterAnchor,
        long currentPts,
        long anchorPts)
    {
        return backward
            ? currentPts < anchorPts
            : !requireForwardAfterAnchor || currentPts > anchorPts;
    }

    private void ThrowDecodeFailure()
    {
        var exception = new TooManyDecodeFailuresException("Too many failed packets!");
        if (hardwareDecoderOpened)
            throw new HardwareDecodeException(exception);
        throw exception;
    }

    public double GetVideoDurationInSeconds()
    {
        return timelineDurationSeconds;
    }

    /// <summary>
    /// 创建轻量的、基于时间的总览索引。不扫描整个输入文件，只有 tile
    /// 进入可视范围时，才将对应时间点解析为实际关键帧。
    /// </summary>
    internal IReadOnlyList<KeyFrameIndexEntry> CreateEstimatedKeyFrameIndex()
    {
        if (AudioMode || timelineDurationSeconds <= 0)
            return [];

        var interval = EstimatedKeyFrameIntervalSeconds;
        if (!double.IsFinite(interval) || interval <= 0)
            interval = 1;

        var estimatedCount = Math.Ceiling(timelineDurationSeconds / interval);
        var count = estimatedCount >= MaximumEstimatedKeyFrames
            ? MaximumEstimatedKeyFrames
            : Math.Max(1, (int)estimatedCount);
        if (estimatedCount >= MaximumEstimatedKeyFrames)
        {
            count = MaximumEstimatedKeyFrames;
            interval = timelineDurationSeconds / count;
        }

        var entries = new List<KeyFrameIndexEntry>(count);
        for (var index = 0; index < count; index++)
        {
            var timestamp = Math.Min(timelineDurationSeconds, index * interval);
            var time = TimeSpan.FromSeconds(timestamp);
            entries.Add(new KeyFrameIndexEntry(
                index,
                TimeSpanToPts(time),
                time,
                FilePosition: -1));
        }

        return entries;
    }

    public string GetDiscMediaInfoText(DiscTitleInfo? title = null)
    {
        lock (decoderSync)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (!Inited || Disc is null)
                throw new InvalidOperationException("No disc title is open.");
            // 只格式化现有的轨道与章节元数据，不定位、不重新探测，也不读取视频包。
            return MediaInfoBuilder.BuildDisc(inFc, Disc, title);
        }
    }

    public string GetVideoInfoText(bool includeFileSize = true)
    {
        var width = inVideoStream.Codecpar!.Width;
        var height = inVideoStream.Codecpar.Height;
        if (!includeFileSize || Disc is not null)
            return $"{inVideoStream.Codecpar.CodecName}, {width}x{height}, {FormatSeconds(timelineDurationSeconds)}";
        var fileSize = inFc.GetFileSize();
        return $"{inVideoStream.Codecpar.CodecName}, {width}x{height}, {FormatSeconds(timelineDurationSeconds)}, {FormatFileSize(fileSize)}";
    }

    private void UpdateTimelineDuration()
    {
        // 光盘时长来自所选标题的导航结构，避免容器估算或损坏的 PGC 汇总值影响范围。
        if (Disc is { } discTitle)
        {
            timelineDurationSeconds = discTitle.Duration.TotalSeconds;
            timelineDurationPts = (long)Math.Round(timelineDurationSeconds * timeBase.den / timeBase.num);
            return;
        }

        (timelineDurationSeconds, timelineDurationPts) = ResolveTimelineDuration(
            inVideoStream.Duration,
            timeBase.num,
            timeBase.den,
            inFc.Duration);
    }

    internal static (double Seconds, long StreamPts) ResolveTimelineDuration(
        long streamDuration,
        int timeBaseNumerator,
        int timeBaseDenominator,
        long containerDuration) =>
        TimelineDuration.Resolve(streamDuration, timeBaseNumerator, timeBaseDenominator, containerDuration);

    /// <summary>
    /// 仅读取 packet 级别的 PTS 来计算关键帧间隔，不执行真正的帧解码。
    /// 用于 InitVideo 阶段快速估算 keyFrameGap。
    /// </summary>
    private (long firstPts, long gap) ReadKeyFramePacketPts(CancellationToken cancellationToken, int requiredKeyFrames = 3)
    {
        var keyFramePtsList = new List<long>();
        var recoveryPoints = 0;
        // MPEG-2 帧内刷新的码流没有关键包，只在部分 P 帧前重复序列头；始终读不到关键包时改用这些入口。
        var mpeg2RefreshPts = new List<long>();
        var detectMpeg2Refresh = Disc is null && inFc is InterruptibleInputFormatContext &&
            inVideoStream.Codecpar!.CodecId == AVCodecID.AV_CODEC_ID_MPEG2VIDEO;
        var mpeg2RefreshProbePts = (long)Math.Ceiling(Mpeg2RefreshProbeSeconds * timeBase.den / timeBase.num);
        try
        {
            RunReadOperation(() =>
            {
                foreach (var packet in inFc.ReadPackets())
                {
                    activeReadDeadline!.ThrowIfInterrupted();
                    if (packet.StreamIndex != videoStreamIndex || !IsTimelinePts(packet.Pts))
                        continue;
                    if ((packet.Flags & AV_PKT_FLAG_KEY_FRAME) == 0)
                    {
                        if (detectMpeg2Refresh && keyFramePtsList.Count == 0 &&
                            KeyFrameTypeReader.Read(packet, inVideoStream.Codecpar!) == KeyFrameTypeReader.RecoveryPoint)
                        {
                            mpeg2RefreshPts.Add(packet.Pts);
                            if (mpeg2RefreshPts.Count >= requiredKeyFrames &&
                                packet.Pts - mpeg2RefreshPts[0] >= mpeg2RefreshProbePts)
                                break;
                        }
                        continue;
                    }

                    keyFramePtsList.Add(packet.Pts);
                    MeasureKeyFrameSeekLead(packet);
                    if (inVideoStream.Codecpar!.CodecId == AVCodecID.AV_CODEC_ID_H264
                        && KeyFrameTypeReader.Read(packet, inVideoStream.Codecpar) == KeyFrameTypeReader.RecoveryPoint)
                        recoveryPoints++;
                    if (keyFramePtsList.Count >= requiredKeyFrames)
                        break;
                }
                activeReadDeadline!.ThrowIfInterrupted();
                return true;
            }, cancellationToken, KeyFrameProbeTimeout);
        }
        catch (MediaReadTimeoutException)
        {
            // Sampling is optional; a long GOP must not switch the selected video to audio.
            Console.WriteLine("Keyframe sampling timed out; using the available timestamps.");
        }
        UsesMpeg2RefreshPoints = detectMpeg2Refresh && keyFramePtsList.Count == 0 && mpeg2RefreshPts.Count > 0;
        if (UsesMpeg2RefreshPoints)
        {
            // 此后读到的入口包都补标为关键包；这些入口与 H.264 恢复点一样需要预滚。
            ((InterruptibleInputFormatContext)inFc).Mpeg2RefreshPointStreamIndex = videoStreamIndex;
            keyFramePtsList = mpeg2RefreshPts;
            recoveryPoints = keyFramePtsList.Count;
            Console.WriteLine("MPEG-2 intra refresh detected; sequence headers before P pictures are used as keyframes.");
        }
        UsesGradualRefresh = Disc is null && keyFramePtsList.Count > 0 && recoveryPoints == keyFramePtsList.Count;

        return ResolveKeyFrameTiming(keyFramePtsList, inVideoStream.StartTime, timeBase.num, timeBase.den);
    }

    /// <summary>直接打开的 TS 中回绕前的画面带负时间戳，也在时间轴上；光盘与其他容器不是。</summary>
    private bool NegativePtsOnTimeline => Disc is null && inFc.InputFormat?.Name == "mpegts";

    /// <summary>包或画面的时间戳能否放上时间轴，与命令行的剪辑索引相同（<see cref="TimelinePts.IsUsable"/>）。</summary>
    private bool IsTimelinePts(long pts) => TimelinePts.IsUsable(pts, NegativePtsOnTimeline);

    /// <summary>
    /// 向前定位与重试的下限：TS 时间轴原点为负（开头在回绕之前）时退到原点之前两个关键帧间隔，否则为 0。
    /// </summary>
    private long SeekFloorPts => NegativePtsOnTimeline
        ? Math.Min(0, firstFrameTimestamp - Math.Max(1, keyFrameGap * 2))
        : 0;

    internal static (long firstPts, long gap) ResolveKeyFrameTiming(
        IReadOnlyList<long> keyFramePts, long streamStartTime, int timeBaseNumerator, int timeBaseDenominator)
    {
        var firstPts = keyFramePts.Count > 0 ? keyFramePts[0] :
            streamStartTime == FF.AV_NOPTS_VALUE ? 0 : streamStartTime;
        var gap = keyFramePts.Count >= 2 ? Math.Abs(keyFramePts[^1] - keyFramePts[^2]) : 0;
        if (gap == 0)
            gap = timeBaseNumerator > 0 && timeBaseDenominator > 0
                ? Math.Max(1, (long)Math.Round(timeBaseDenominator / (double)timeBaseNumerator))
                : 1;
        return (firstPts, gap);
    }

    // 同一实例的定位、解码和缓存刷新共用原生状态，必须完整互斥；嵌套调用可重入。
    private T RunReadOperation<T>(Func<T> operation, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        lock (decoderSync)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            // 逐帧续解保留了解码器输出；其他读取开始前先清空，恢复关键帧导航的状态。
            if (!stepOperation)
                EndStepContinuation();
            return RunReadOperationCore(operation, cancellationToken, timeout);
        }
    }

    private unsafe T RunReadOperationCore<T>(Func<T> operation, CancellationToken cancellationToken, TimeSpan? timeout)
    {
        if (activeReadDeadline is not null)
        {
            activeReadDeadline.ThrowIfInterrupted();
            return operation();
        }

        var deadline = new MediaReadDeadline(timeout ?? ReadTimeout, cancellationToken);
        activeReadDeadline = deadline;
        try
        {
            deadline.ThrowIfInterrupted();
            return operation();
        }
        catch
        {
            // Translate native AVERROR_EXIT (or EOF after interruption) to cancellation/timeout.
            deadline.ThrowIfInterrupted();
            throw;
        }
        finally
        {
            activeReadDeadline = null;
            if (deadline.ShouldInterrupt)
            {
                AVFormatContext* context = inFc;
                if (context != null && context->pb != null)
                {
                    // Interrupted I/O can retain EOF/error state; allow the next seek to recover.
                    context->pb->eof_reached = 0;
                    if (context->pb->error == FF.AVERROR_EXIT)
                        context->pb->error = 0;
                }
            }
        }
    }

    public void Close()
    {
        lock (decoderSync)
        {
            if (closed) return;
            closed = true;
            CloseCore();
        }
    }

    private void CloseCore()
    {
        Inited = false;
        IsHardwareDecodingAvailable = false;
        inFc?.Close();
        inFc?.Dispose();
        videoDecoder?.Close();
        videoDecoder?.Dispose();
        CloseFullDecoder();
        reusableSoftwareFrame?.Dispose();
        reusableSoftwareFrame = null;
        reusableDecodeFrame?.Dispose();
        reusableDecodeFrame = null;
        avs2KeyFrameBoundaryPacket?.Dispose();
        avs2KeyFrameBoundaryPacket = null;
        keyPacketReader?.Dispose();
        keyPacketReader = null;
        retainedPreviewFrame?.Dispose();
        retainedPreviewFrame = null;
        retainedPreviewInfo = null;
        ClearStepCache();
        hostFramePresenter.Dispose();
    }

    public void Dispose()
    {
        Close();
        if (gpuFramePresenter.IsValueCreated)
            gpuFramePresenter.Value.Dispose();
        previewGpuPresenter?.Dispose();
    }

    private long TimeSpanToPts(TimeSpan timeSpan)
    {
        var t = (double)timeBase.den / timeBase.num;
        // TimeSpan 只精确到 100 ns，由时间戳换算来的时间可能略小，加上容差才能换回原值。
        return (long)Math.Floor(timeSpan.TotalSeconds * t + 0.01) + firstFrameTimestamp;
    }

    private bool IsFrameInDiscTitle(long pts, long packetPosition)
    {
        if (discTimeline is null)
            return true;
        var ticks = (long)Math.Round(pts * (double)timeBase.num * 90_000 / timeBase.den);
        // MPLS 使用 [入点, 出点) 区间，PTS 等于出点的画面已在标题之外。
        // B 帧重排不改变显示时间语义，不能把越界画面 clamp 成标题内的最后一帧。
        if (ticks < 0 || ticks >= Disc!.Duration.TotalSeconds * 90_000)
            return false;
        var segment = discTimeline.FindByByte(packetPosition);
        return segment is null || (ticks >= segment.RelativeStart90k &&
            ticks < segment.RelativeStart90k + segment.OutPts90k - segment.InPts90k);
    }

    internal TimeSpan PtsToTimeSpan(long pts)
    {
        var t = (double)timeBase.den / timeBase.num;
        return TimeSpan.FromSeconds((pts - firstFrameTimestamp) / t);
    }
    
    /// <summary>
    /// 章节（按时间轴秒数）：蓝光取播放列表的章节，起点为标题相对时间，与时间轴一致；其他来源（MP4、MKV、DVD 等）
    /// 取容器章节表并减去时间轴起点画面的时间。每章到下一章开始为止，最后一章到时间轴结尾
    /// （容器记录的章节终点常与视频时长差几毫秒）。少于两章时返回空。
    /// </summary>
    internal unsafe IReadOnlyList<MediaChapter> GetChapters(DiscTitleInfo? title)
    {
        lock (decoderSync)
        {
            if (closed || !Inited || AudioMode)
                return [];
            var duration = timelineDurationSeconds;
            var raw = new List<(double Start, string? Title)>();
            if (Disc?.Kind == DiscKind.BluRay)
            {
                foreach (var chapter in title?.Chapters ?? [])
                    raw.Add((chapter.Start.TotalSeconds, chapter.Name));
            }
            else
            {
                var origin = firstFrameTimestamp * timeBase.num / (double)timeBase.den;
                AVFormatContext* fc = inFc;
                for (var i = 0; i < fc->nb_chapters; i++)
                {
                    var chapter = fc->chapters[i];
                    if (chapter == null || chapter->start == FF.AV_NOPTS_VALUE ||
                        chapter->time_base.num <= 0 || chapter->time_base.den <= 0)
                        continue;
                    new NativeMetadata(chapter->metadata).TryGetValue("title", out var name);
                    raw.Add((chapter->start * chapter->time_base.ToDouble() - origin, name));
                }
            }
            // 按毫秒取整，避免时间基换算的浮点误差出现在显示中。
            var ordered = raw.Where(item => double.IsFinite(item.Start) && item.Start < duration)
                .Select(item => item with { Start = Math.Round(Math.Max(0, item.Start), 3) })
                .OrderBy(item => item.Start).ToList();
            var chapters = new List<MediaChapter>();
            for (var i = 0; i < ordered.Count; i++)
            {
                var (start, name) = ordered[i];
                var end = i + 1 < ordered.Count ? ordered[i + 1].Start : duration;
                // 起点相同的章节（例如被裁到 0 的片头章节）只保留后一个。
                if (end <= start)
                    continue;
                chapters.Add(new MediaChapter(chapters.Count + 1, string.IsNullOrWhiteSpace(name) ? null : name.Trim(),
                    start, end));
            }
            return chapters.Count >= 2 ? chapters : [];
        }
    }

    /// <summary>可读取 EPG 的录制：文件形式的 TS（光盘标题与其他封装没有 EIT）。</summary>
    internal bool CanReadEpg => Disc is null && !AudioMode && inFc.InputFormat?.Name == "mpegts";

    /// <summary>TS 的可选轨道：节目中列出的每个 PID 一条（同一 PID 出现在多个节目中时只列一次），按 PID 排序。</summary>
    private IReadOnlyList<TsExportTrack> DescribeTsTracks()
    {
        var described = RemuxExportService.DescribeTracks(inFc);
        return inFc.Streams
            .Select(stream => new TsExportTrack(stream.Id, described[stream.Index],
                inFc.Programs.Where(program => program.ContainsStream(stream.Index)).Select(program => program.Id).ToArray(),
                MediaMuxService.DescribeCopyContainers(stream)))
            .Where(track => track.Pid is > 0 and < 0x1FFF)
            .GroupBy(track => track.Pid).Select(group => group.First())
            .OrderBy(track => track.Pid).ToArray();
    }

    /// <summary>EPG 读取所需的视频 PID 与其所属节目的 service_id（PMT 的节目号）。</summary>
    internal (int VideoPid, int? ServiceId) GetEpgStreamInfo() =>
        (inVideoStream.Id, inFc.Programs.Where(program => program.ContainsStream(inVideoStream.Index))
            .Select(program => (int?)program.Id).FirstOrDefault());

    internal (int VideoPid, int[] AudioPids) GetMergeStreamPids(bool selectedProgramOnly = false) =>
        (inVideoStream.Id, inFc.Streams
            .Where(stream => stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO &&
                (!selectedProgramOnly || StreamSelection?.ProgramId is not { } programId ||
                 inFc.Programs.Any(program => program.Id == programId && program.ContainsStream(stream.Index))))
            .Select(stream => stream.Id).Distinct().ToArray());

    private void RememberKeyPacketBoundary(Packet packet)
    {
        // 有界值类型缓存用于重排序/延迟输出；反复 seek 同一包时复用已有摘要。
        for (var index = 0; index < keyPacketBoundaryCount; index++)
            if (keyPacketBoundaries[index].Position == packet.Position && keyPacketBoundaries[index].Pts == packet.Pts)
                return;
        keyPacketBoundaries[nextKeyPacketBoundary] = (packet.Position, packet.Pts, packet.EndSignature);
        nextKeyPacketBoundary = (nextKeyPacketBoundary + 1) % keyPacketBoundaries.Length;
        keyPacketBoundaryCount = Math.Min(keyPacketBoundaryCount + 1, keyPacketBoundaries.Length);
    }

    // DVD：本次读取中最近送入解码器的视频关键包（统一时间轴上的 PTS），解码出的画面以它为定位锚点；
    // 定位之前读到的关键包不用，避免两次读取的时间轴没有对齐时算错偏移。
    private (PacketEndSignature Key, long Pts, long Generation) lastDvdKeyPacket;

    private DvdFrameAnchor DvdAnchor(long pts) => lastDvdKeyPacket.Key.IsValid && pts != FF.AV_NOPTS_VALUE &&
        inFc is InterruptibleInputFormatContext { DvdTimeline: { } timeline } && timeline.Generation == lastDvdKeyPacket.Generation
            ? new DvdFrameAnchor(lastDvdKeyPacket.Key, pts - lastDvdKeyPacket.Pts) : default;

    private PacketEndSignature FindKeyPacketBoundary(long position, long pts)
    {
        var matches = 0;
        PacketEndSignature signature = default;
        for (var index = 0; index < keyPacketBoundaryCount; index++)
        {
            var boundary = keyPacketBoundaries[index];
            if (position < 0 || boundary.Position != position) continue;
            if (boundary.Pts == pts) return boundary.Signature;
            signature = boundary.Signature;
            matches++;
        }
        // CAVS 可能修正显示 PTS；只有该位置对应唯一关键包时才接受位置匹配。
        return matches == 1 ? signature : default;
    }

    private bool IsMpeg2RefreshFrame(Frame frame) =>
        UsesMpeg2RefreshPoints &&
        Array.IndexOf(mpeg2RefreshFramePts, frame.Pts != FF.AV_NOPTS_VALUE ? frame.Pts : frame.BestEffortTimestamp) >= 0;

    /// <summary>
    /// <paramref name="payload"/> 是实际送入解码器的包（场编码关键帧的两个场），不指定时送入 <paramref name="packet"/>；
    /// 剪辑点等记录始终按 <paramref name="packet"/>。
    /// </summary>
    private DecodeResult? DecodePacket(
        Packet? packet,
        CancellationToken cancellationToken,
        int maxWidth,
        int maxHeight,
        bool receiveOnly = false,
        bool preserveRemainingOutput = false,
        Packet? payload = null)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (keyPacketBoundaries.Length > 0 && !isSearchScan && packet is { Position: >= 0 } && (packet.Flags & AV_PKT_FLAG_KEY_FRAME) != 0)
                RememberKeyPacketBoundary(packet);
            if (packet is not null && (packet.Flags & AV_PKT_FLAG_KEY_FRAME) != 0 && packet.Pts != FF.AV_NOPTS_VALUE &&
                inFc is InterruptibleInputFormatContext { DvdTimeline: { } dvdTimeline })
                lastDvdKeyPacket = (packet.EndSignature, packet.Pts, dvdTimeline.Generation);
            if (exactFrameFilter is not null && packet is not null && (packet.Flags & AV_PKT_FLAG_KEY_FRAME) != 0 &&
                packet.Pts != FF.AV_NOPTS_VALUE)
                RememberStepKeyPacket(packet);
            if (isSearchScan && packet is not null && (packet.Flags & AV_PKT_FLAG_KEY_FRAME) != 0)
            {
                // 包与输出画面可能错开，按原始 PTS 保存类型，不把当前输入包的类型套到延迟输出上。
                keyFrameTypes[nextKeyFrameType] = (packet.Pts, KeyFrameTypeReader.Read(packet, inVideoStream.Codecpar!));
                nextKeyFrameType = (nextKeyFrameType + 1) % keyFrameTypes.Length;
            }
            if (UsesMpeg2RefreshPoints && packet is not null && (packet.Flags & AV_PKT_FLAG_KEY_FRAME) != 0 &&
                packet.Pts != FF.AV_NOPTS_VALUE)
            {
                mpeg2RefreshFramePts[nextMpeg2RefreshFrame] = packet.Pts;
                nextMpeg2RefreshFrame = (nextMpeg2RefreshFrame + 1) % mpeg2RefreshFramePts.Length;
            }
            reusableDecodeFrame ??= new Frame();
            var destRef = reusableDecodeFrame;
            // 1 packet -> 0..N frame
            var frames = receiveOnly ? videoDecoder.ReceiveFrames(destRef)
                : videoDecoder.DecodePacket(payload ?? packet, destRef, preserveRemainingOutput);
            foreach (var frame in frames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // 回退路径仍只向关键帧导航返回关键帧，但必须先喂入完整码流。
                if (useFullPacketDecoding && !AudioMode && exactFrameFilter is null
                    && (frame.Flags & FF.AV_FRAME_FLAG_KEY) == 0 && !IsMpeg2RefreshFrame(frame))
                    continue;
                if (!firstFrameTimestampResolved)
                {
                    firstFrameTimestamp = frame.BestEffortTimestamp;
                    firstFrameTimestampResolved = true;
                    maxPts = timelineDurationPts + firstFrameTimestamp;
                }

                var pts = frame.Pts;
                if (!AudioMode && !IsTimelinePts(pts))
                    pts = frame.BestEffortTimestamp;
                if (pts < prerollUntilPts)
                    continue;
                
                var pktPosition = frame.PacketPosition;
                if (!IsFrameInDiscTitle(pts, pktPosition))
                    continue;
                // 逐帧定位只转换目标画面，其余画面仅用于推进解码；步进时同时缓存，供相邻帧直接取用。
                CacheStepFrame(frame, pts);
                if (exactFrameFilter is { } filter && !filter(pts))
                    continue;
                currentKeyFramePts = pts;
                hasDecodedFrame = true;
                if (!isSearchScan)
                    Console.WriteLine($"Current keyFrame: {pts}");
                // 延迟输出的帧不一定属于本次输入包；来源未知时保留 -1，避免剪错位置。
                
                PositionInFile = CanBinaryClip && PacketLayout.IsM2ts && pktPosition >= 0 ? PacketLayout.AlignPosition(pktPosition) : pktPosition;
                if (!isSearchScan)
                    Console.WriteLine($"Current keyFrame PktPosition: {pktPosition}");
                if (AudioMode && pktPosition == -1)
                    continue;

                // 成功打开硬件解码器并不代表当前编码器一定输出了硬件帧。
                // VideoToolbox/D3D11 的部分失败只会在首帧初始化时才报告，
                // 此时解码器其实已经完成打开。
                if (!AudioMode) CompleteFrameColorMetadata(frame);
                var isHardwareFrame = !AudioMode && frame.HasHardwareFramesContext;
                // 设备打开后仍可能只返回软件帧，状态栏以实际输出为准。
                if (hardwareDecoderOpened) IsHardwareDecodingAvailable = isHardwareFrame;
                var displayGeometry = AudioMode
                    ? default
                    : GetDisplayGeometry(frame);
                var videoDynamicRange = AudioMode
                    ? VideoDynamicRange.Standard
                    : GetVideoDynamicRange(frame);

                // 优先让平台 presenter 直接使用原生 surface。只有 presenter
                // 明确无法处理时，才进入下面的 CPU 回读兜底路径。
                if (!AudioMode && frame.HasHardwareFramesContext)
                {
                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (gpuFramePresenter.Value.TryPresent(frame, out var gpuFrame) && gpuFrame != null)
                        {
                            IsHardwareDecoding = true;
                            IsGpuPresentation = true;
                            PresentationMode = VideoPresentationMode.HardwareGpu;
                            return new DecodeResult
                            {
                                Bitmap = null,
                                GpuFrame = gpuFrame,
                                SourcePixelSize = displayGeometry.PixelSize,
                                RequiresSampleAspectRatioCorrection = displayGeometry.RequiresCorrection,
                                VideoDynamicRange = videoDynamicRange,
                                FrameTimestamp = PtsToTimeSpan(pts),
                                FramePts = pts,
                                KeyFrameType = isSearchScan ? GetKeyFrameType(frame, pts) : null,
                                FramePts90k = pts == FF.AV_NOPTS_VALUE ? FF.AV_NOPTS_VALUE
                                    : (long)Math.Round(pts * (double)timeBase.num * 90_000 / timeBase.den),
                                FramePosition = PositionInFile,
                                FrameEndSignature = FindKeyPacketBoundary(pktPosition, pts),
                                FrameAnchor = DvdAnchor(pts),
                                PresentationMode = PresentationMode,
                            };
                        }
                    }
                    catch (Exception exception)
                    {
                        if (exception is OperationCanceledException)
                            throw;
                        Console.WriteLine($"GPU frame presentation unavailable; using CPU fallback: {exception.Message}");
                    }
                }

                // 主预览交给 GPU 着色器转色和映射，不在 CPU 上转换整幅画面。
                if (!AudioMode && TryCreatePreviewGpuFrame(frame, maxWidth, maxHeight, out var previewFrame, out var previewMode))
                {
                    IsHardwareDecoding = isHardwareFrame;
                    IsGpuPresentation = true;
                    PresentationMode = previewMode;
                    var gpuResult = new DecodeResult
                    {
                        GpuFrame = previewFrame,
                        SourcePixelSize = displayGeometry.PixelSize,
                        RequiresSampleAspectRatioCorrection = displayGeometry.RequiresCorrection,
                        VideoDynamicRange = videoDynamicRange,
                        FrameTimestamp = PtsToTimeSpan(pts),
                        FramePts = pts,
                        FramePts90k = pts == FF.AV_NOPTS_VALUE ? FF.AV_NOPTS_VALUE
                            : (long)Math.Round(pts * (double)timeBase.num * 90_000 / timeBase.den),
                        FramePosition = PositionInFile,
                        FrameEndSignature = FindKeyPacketBoundary(pktPosition, pts),
                        FrameAnchor = DvdAnchor(pts),
                        PresentationMode = PresentationMode,
                    };
                    try
                    {
                        // GPU 画面没有 CPU 位图，保留来源帧供截图和映射开关时重新呈现。
                        RetainPreviewFrame(frame, gpuResult, retainStandardFrame: true);
                        return gpuResult;
                    }
                    catch
                    {
                        previewFrame!.Dispose();
                        throw;
                    }
                }

                // 硬件帧兜底：仅当原生 presenter 拒绝处理或不可用时，
                // 才将帧复制到系统内存。
                Frame? softwareFrame = null;
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!AudioMode && frame.HasHardwareFramesContext)
                    {
                        reusableSoftwareFrame ??= new Frame();
                        frame.TransferToSoftwareFrame(reusableSoftwareFrame);
                        softwareFrame = reusableSoftwareFrame;
                    }
                }
                catch (Exception exception)
                {
                    if (exception is OperationCanceledException)
                        throw;
                    // 硬件帧无法回读通常表示设备链路失效，此时才立即切换软件解码器。
                    throw new HardwareDecodeException(exception, pts, allowFullPacketRetry: false);
                }
                {
                    IBitmapFrameLease? bitmapLease = null;
                    IsHardwareDecoding = isHardwareFrame;
                    IsGpuPresentation = false;
                    PresentationMode = isHardwareFrame
                        ? VideoPresentationMode.HardwareCpuTransfer
                        : VideoPresentationMode.SoftwareBitmap;
                    Avalonia.Media.Imaging.Bitmap bitmap;
                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (AudioMode)
                        {
                            bitmap = ImageUtil.BlankImage;
                        }
                        else
                        {
                            bitmap = ConvertPreviewFrame(softwareFrame ?? frame, maxWidth, maxHeight, out bitmapLease);
                        }
                    }
                    catch (Exception exception)
                    {
                        bitmapLease?.Dispose();
                        if (exception is OperationCanceledException)
                            throw;
                        // 位图绘制属于界面链路，失败时不能据此判定硬件解码器不可用。
                        Console.WriteLine(exception);
                        return null;
                    }
                    var result = new DecodeResult()
                    {
                        Bitmap = bitmap,
                        BitmapLease = bitmapLease,
                        SourcePixelSize = AudioMode
                            ? bitmap.PixelSize
                            : displayGeometry.PixelSize,
                        RequiresSampleAspectRatioCorrection =
                            !AudioMode && displayGeometry.RequiresCorrection,
                        VideoDynamicRange = videoDynamicRange,
                        FrameTimestamp = PtsToTimeSpan(pts),
                        FramePts = pts,
                        KeyFrameType = isSearchScan ? GetKeyFrameType(frame, pts) : null,
                        FramePts90k = pts == FF.AV_NOPTS_VALUE ? FF.AV_NOPTS_VALUE
                            : (long)Math.Round(pts * (double)timeBase.num * 90_000 / timeBase.den),
                        FramePosition = PositionInFile,
                        FrameEndSignature = FindKeyPacketBoundary(pktPosition, pts),
                        FrameAnchor = DvdAnchor(pts),
                        PresentationMode = PresentationMode,
                    };
                    try
                    {
                        RetainPreviewFrame(softwareFrame ?? frame, result);
                        return result;
                    }
                    catch
                    {
                        bitmapLease?.Dispose();
                        if (bitmapLease is null) bitmap.Dispose();
                        throw;
                    }
                }
            }
        }
        catch (HardwareDecodeException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            Console.WriteLine(e);
            if (hardwareDecoderOpened)
                throw new HardwareDecodeException(e, currentKeyFramePts);
            // 局部码流错误在硬解和软解下都可能出现，继续尝试后续关键帧。
            return null;
        }
        
        // If no frames were successfully processed
        if (!receiveOnly && !isSearchScan)
            Console.WriteLine("no frames were successfully processed");
        return null;
    }

    // 部分解码器只在流参数中报告色彩信息，补齐帧上缺失的字段再传递给映射器。
    private unsafe void CompleteFrameColorMetadata(Frame frame)
    {
        AVFrame* raw = frame;
        var parameters = inVideoStream.Codecpar!;
        if (raw->color_trc == AVColorTransferCharacteristic.AVCOL_TRC_UNSPECIFIED)
            raw->color_trc = parameters.ColorTrc;
        if (raw->color_primaries == AVColorPrimaries.AVCOL_PRI_UNSPECIFIED)
            raw->color_primaries = parameters.ColorPrimaries;
        if (raw->colorspace == AVColorSpace.AVCOL_SPC_UNSPECIFIED)
            raw->colorspace = parameters.ColorSpace;
        if (raw->color_range == AVColorRange.AVCOL_RANGE_UNSPECIFIED)
            raw->color_range = parameters.ColorRange;
    }

    // 播放会话复用同一动态范围判定，保证预览与播放的状态栏一致。
    internal static unsafe VideoDynamicRange GetVideoDynamicRange(Frame frame)
    {
        AVFrame* rawFrame = frame;
        var hasDolbyVisionMetadata =
            FF.av_frame_get_side_data(rawFrame, AVFrameSideDataType.AV_FRAME_DATA_DOVI_RPU_BUFFER) != null
            || FF.av_frame_get_side_data(rawFrame, AVFrameSideDataType.AV_FRAME_DATA_DOVI_METADATA) != null;
        var hasHdrMetadata =
            FF.av_frame_get_side_data(rawFrame, AVFrameSideDataType.AV_FRAME_DATA_MASTERING_DISPLAY_METADATA) != null
            || FF.av_frame_get_side_data(rawFrame, AVFrameSideDataType.AV_FRAME_DATA_CONTENT_LIGHT_LEVEL) != null
            || FF.av_frame_get_side_data(rawFrame, AVFrameSideDataType.AV_FRAME_DATA_DYNAMIC_HDR_PLUS) != null;
        return VideoDynamicRangeDetector.Detect(
            rawFrame->color_trc,
            hasDolbyVisionMetadata,
            hasHdrMetadata,
            codecTag: 0);
    }

    private (Avalonia.PixelSize PixelSize, bool RequiresCorrection) GetDisplayGeometry(Frame frame)
    {
        var (width, height, requiresCorrection) = VideoDisplayGeometry.Resolve(frame, inVideoStream);
        return (new Avalonia.PixelSize(width, height), requiresCorrection);
    }

    internal static bool RequiresSampleAspectRatioCorrection(
        int sampleAspectRatioNumerator,
        int sampleAspectRatioDenominator) =>
        DisplayGeometry.RequiresSampleAspectRatioCorrection(sampleAspectRatioNumerator, sampleAspectRatioDenominator);

    internal static Avalonia.PixelSize CalculateDisplayPixelSize(
        int codedWidth,
        int codedHeight,
        int sampleAspectRatioNumerator,
        int sampleAspectRatioDenominator)
    {
        var (width, height) = DisplayGeometry.CalculateDisplayPixelSize(
            codedWidth, codedHeight, sampleAspectRatioNumerator, sampleAspectRatioDenominator);
        return new Avalonia.PixelSize(width, height);
    }

    private unsafe string GetKeyFrameType(Frame frame, long pts)
    {
        foreach (var entry in keyFrameTypes)
            if (entry.Pts == pts && entry.Type is { } type)
                return type;
        // I 帧并不一定是 IDR；没有可靠 NAL 类型时只报告解码器确认的画面类型。
        AVFrame* raw = frame;
        return raw->pict_type switch
        {
            AVPictureType.AV_PICTURE_TYPE_I => "I",
            AVPictureType.AV_PICTURE_TYPE_P => "P",
            AVPictureType.AV_PICTURE_TYPE_B => "B",
            AVPictureType.AV_PICTURE_TYPE_SI => "SI",
            AVPictureType.AV_PICTURE_TYPE_SP => "SP",
            AVPictureType.AV_PICTURE_TYPE_BI => "BI",
            _ => "KEY"
        };
    }

    private sealed class HardwareDecodeException(
        Exception innerException, long? retryPts = null, bool allowFullPacketRetry = true)
        : Exception("Hardware decoding failed.", innerException)
    {
        public long? RetryPts { get; } = retryPts;
        public bool AllowFullPacketRetry { get; } = allowFullPacketRetry;
    }

    private sealed class FullDecodeRequiredException(long? resumePts = null) : Exception
    {
        public long? ResumePts { get; } = resumePts;
    }
}
