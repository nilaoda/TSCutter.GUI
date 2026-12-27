using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Muxing;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Editing;

internal sealed record FrameAccurateExportPreparation(bool NeedsTimestampNormalization,
    long? MissingProgramTablePosition = null, int? ProgramId = null)
{
    internal bool MissingProgramTables => MissingProgramTablePosition is not null;
}

/// <summary>
/// 帧精确剪辑（界面中为“智能剪辑”）：起点到下一个可衔接关键帧、最后一个可衔接关键帧到终点的画面解码后重新编码，
/// 两者之间的原始压缩视频包直接复制。音频和字幕按数据包复制。
/// 常规码流在随机访问点衔接，避免复制区引用被替换的画面；逐行刷新码流则由重编码的片头提供所需的参考画面。
/// H.264 为闭合 IDR 或经验证、改写为 IDR 的普通 I 帧；HEVC 为 IDR（含 RADL 前导画面）或经处理的 CRA/BLA；MPEG-2 为 I 帧（开放 GOP 的前导 B 帧重新编码）；
/// AV1 为显示的关键帧；VP9 为关键帧（可隐藏）。
/// </summary>
internal sealed unsafe partial class FrameAccurateExportService
{
    // 每段重编码的显示时长上限。超过时拒绝导出，不静默扩大为整段重编码。
    internal const double MaxReencodeSeconds = 60;
    private const double ScanMarginSeconds = 3;
    /// <summary>
    /// 逐行刷新码流的解码预滚：从恢复点开始要经过一个刷新周期画面才完整（实测广播源约 4.5 秒），
    /// 头段从起点之前至少这么远的恢复点开始解码，与预览一致。
    /// </summary>
    /// <summary>逐行刷新码流从普通定位点之前多解码的时长（秒），与预览定位一致。</summary>
    internal const double GradualRefreshPrerollSeconds = 12;
    // 只处理短时解码偏移；更大的异常不能当作普通重排序延迟修正。
    private const double MaximumDtsCorrectionSeconds = 1;
    /// <summary>
    /// 由 TS 复用器写出时 PCR 领先 DTS 的量（微秒），即解码器的缓冲时间。不设时复用器让 PCR 等于 DTS，
    /// 个别包晚于自己的解码时间到达，严格的硬件解码器可能丢帧；0.7 秒与常见广播素材的提前量相当。
    /// </summary>
    internal const int TsMuxerBufferDelay = 700_000;

    private readonly List<FrameAccurateSegmentReport> reports = [];
    internal IReadOnlyList<FrameAccurateSegmentReport> Reports => reports;

    /// <summary>片段开始前回看字幕较慢时的提示，见 <see cref="SubtitleLookbackNotice"/>。</summary>
    public IProgress<bool>? SubtitleLookback { get; init; }
    /// <summary>参数为来源轨道的编号（TS 为 PID）：是否补写该 DVB 字幕轨在片段起点的画面；为 null 时都补写。成品不含字幕时不必回看。</summary>
    public Func<int, bool>? RestoresDvbSubtitle { get; init; }

    /// <summary>
    /// 按传输包写出、且节目表在起点之后较远才出现时，把切点附近找到的完整节目表补在开头；找不到时照常写出。
    /// </summary>
    public bool SupplementsLateTables { get; init; }

    /// <param name="transport">
    /// 只用于 TS/M2TS 输出：顺序写入这个流（例如直接送往封装器），不创建也不发布 <see cref="FrameAccurateExportRequest.OutputPath"/>；
    /// 流由调用方关闭。为 null 时写出到输出文件。
    /// </param>
    /// <param name="segmentStarting">
    /// 在写入每个片段之前调用，参数为片段首个画面在源文件中的 PTS 与时间戳的校正量（90 kHz）；只用于 TS 来源。
    /// </param>
    public Task<ExportModifiers> ExportAsync(FrameAccurateExportRequest request, IProgress<FrameAccurateExportProgress>? progress = null,
        CancellationToken cancellationToken = default, ExportTsCheckSession? checkSession = null,
        TsProgramTableRecovery? preparedTables = null, bool currentProgramOnly = false, Stream? transport = null,
        Action<long, long>? segmentStarting = null) =>
        Task.Run(() => Export(request, progress, cancellationToken, checkSession, preparedTables, currentProgramOnly, transport,
                segmentStarting),
            cancellationToken);

    /// <summary>只读取切点窗口的视频包时间戳，不验证衔接点、不创建编码器或输出文件。</summary>
    internal async Task<bool> NeedsTimestampNormalizationAsync(FrameAccurateExportRequest request, CancellationToken token) =>
        (await PrepareAsync(request, token, inspectProgramTables: false).ConfigureAwait(false)).NeedsTimestampNormalization;

    internal Task<FrameAccurateExportPreparation> PrepareAsync(FrameAccurateExportRequest request, CancellationToken token,
        bool inspectProgramTables = true)
    {
        if (request.Segments.FirstOrDefault() is not { Settings.Container: "ts" or "m2ts" } first)
            return Task.FromResult(new FrameAccurateExportPreparation(false));
        return Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                using var input = OpenInput(first.SourcePath, first.Settings.Disc, token, null);
                input.LoadStreamInfo();
                AVFormatContext* raw = input;
                var index = first.Settings.VideoIndex;
                // MP4、MKV 等来源写入 TS 时重新生成节目表与时间戳，不需要这两项检查。
                if (input.InputFormat?.Name != "mpegts" && RemuxExportService.IsSupportedInput(input.InputFormat?.Name))
                    return new FrameAccurateExportPreparation(false);
                if (input.InputFormat?.Name != "mpegts" || index < 0 || index >= raw->nb_streams ||
                    raw->streams[index]->codecpar->codec_type != AVMediaType.AVMEDIA_TYPE_VIDEO)
                    throw new FrameAccurateExportException(FrameAccurateExportError.InvalidRequest);
                var video = raw->streams[index];
                var context = new SpliceContext(input, video, 0, video->codecpar->codec_id == AVCodecID.AV_CODEC_ID_HEVC);
                List<VideoPacket>? scanned = null;
                var reachedEof = false;
                var positions = new Dictionary<long, long>();
                long? decodeStart = null;
                var targets = request.Segments.SelectMany(segment => segment.EndPts is { } end
                    ? new[] { segment.StartPts, end } : new[] { segment.StartPts }).Distinct().Order().ToList();
                var targetSet = inspectProgramTables ? targets.ToHashSet() : [];
                // 与导出相同：逐行刷新码流以恢复点作随机访问点，否则扫描找不到 I 帧而报错。
                if (context.Mpeg2 || video->codecpar->codec_id == AVCodecID.AV_CODEC_ID_H264)
                    context.GradualRefresh = DetectGradualRefresh(context, targets[0], token);
                foreach (var target in targets)
                {
                    token.ThrowIfCancellationRequested();
                    // 同一窗口内的切点共享已经读过的时间戳，不重复定位和扫描。
                    if (scanned is not null && scanned.Any(packet => packet.Pts == target) &&
                        (reachedEof || Confirmed(context, scanned, target)))
                        continue;
                    var (packets, _, _, eof) = ScanAround(context, target, target, token);
                    if (context.MaxDtsAfterPts > context.Ticks(MaximumDtsCorrectionSeconds))
                        throw new FrameAccurateExportException(FrameAccurateExportError.NonMonotonicTimestamp, "video DTS offset");
                    if (context.MaxDtsAfterPts > context.Ticks(0.001))
                        return new FrameAccurateExportPreparation(true);
                    if (inspectProgramTables)
                        foreach (var packet in packets)
                            if (packet.Position >= 0 && targetSet.Contains(packet.Pts))
                                positions.TryAdd(packet.Pts, packet.Position);
                    if (target == first.StartPts)
                        decodeStart = DecodeStartPosition(packets, target);
                    scanned = packets;
                    reachedEof = eof;
                }
                token.ThrowIfCancellationRequested();
                if (!inspectProgramTables || first.Settings.Disc is not null || request.NormalizeTimestamps ||
                    raw->nb_programs > 1 && FindProgram(raw, index, request.NativeProgramId) != null)
                    return new FrameAccurateExportPreparation(false);
                using var source = MediaFileUtil.OpenRead(first.SourcePath);
                var layout = TsPacketLayout.Detect(source, token);
                if (!FrameAccurateTsOutput.CanUse(layout, first.Settings.Container))
                    return new FrameAccurateExportPreparation(false);
                var ranges = request.Segments.Select(segment =>
                {
                    if (!positions.TryGetValue(segment.StartPts, out var start) ||
                        segment.EndPts is { } end && !positions.ContainsKey(end))
                        throw new FrameAccurateExportException(FrameAccurateExportError.FrameNotFound);
                    var from = layout.AlignPosition(start);
                    var to = segment.EndPts is { } endPts
                        ? Math.Min(source.Length, layout.AlignPosition(positions[endPts]) + (segment.EndExclusive ? 0 : layout.PacketSize))
                        : source.Length;
                    // 显示顺序与源包顺序可不同；短片段不反向扫描源包。
                    return (Start: from, End: Math.Max(from, to));
                }).ToArray();
                if (TsExportProgramTableProbe.HasTables(source, ranges, layout, token))
                    return new FrameAccurateExportPreparation(false);
                // 写出时从解码起点之前开始读，切点之前读到的节目表会写在开头。
                if (decodeStart is { } position && layout.AlignPosition(position) is var from && from < ranges[0].Start &&
                    TsExportProgramTableProbe.HasTables(source, [ranges[0] with { Start = from }, .. ranges[1..]], layout, token,
                        (int)Math.Min(int.MaxValue, ranges[0].Start - from + TsExportProgramTableProbe.MaximumProbeBytes)))
                    return new FrameAccurateExportPreparation(false);
                var program = FindProgram(raw, index, request.NativeProgramId);
                return new FrameAccurateExportPreparation(false, ranges[0].Start, program == null ? null : program->id);
            }
            catch (FFmpegException) when (token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }
        }, token);
    }

    /// <summary>
    /// 切点之前最近一个可以开始解码的画面，返回它前一个画面的位置（已是第一个时为它自身）；没有时返回 null。
    /// 导出 TS 时提前 1 秒定位，前一个画面以及它与关键帧之间的节目表都会读到。
    /// </summary>
    private static long? DecodeStartPosition(List<VideoPacket> packets, long start)
    {
        for (var index = packets.FindIndex(packet => packet.Pts == start); index >= 0; index--)
            if (packets[index] is { RandomAccess: true, Position: >= 0 } packet && (!packet.Open || packet.Pts <= start))
                return index > 0 && packets[index - 1].Position >= 0 ? packets[index - 1].Position : packet.Position;
        return null;
    }

    /// <summary>导出前和界面启用模式时调用；只读取已探测的流参数，不扫描文件。</summary>
    internal static FrameAccurateSupport CheckSupport(FormatContext input, int videoIndex, IEnumerable<int> streamIndices,
        string container)
    {
        if (container is not ("ts" or "m2ts" or "vob") && !RemuxContainers.IsValid(container))
            return FrameAccurateSupport.Container;
        AVFormatContext* raw = input;
        if (videoIndex < 0 || videoIndex >= raw->nb_streams)
            return FrameAccurateSupport.Codec;
        var stream = raw->streams[videoIndex];
        var parameters = stream->codecpar;
        if (streamIndices.Count(index => index >= 0 && index < raw->nb_streams &&
                raw->streams[index]->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO &&
                (raw->streams[index]->disposition & 1024) == 0) > 1)
            return FrameAccurateSupport.MultipleVideo;
        var hevc = parameters->codec_id == AVCodecID.AV_CODEC_ID_HEVC;
        var mpeg2 = parameters->codec_id == AVCodecID.AV_CODEC_ID_MPEG2VIDEO;
        var av1 = parameters->codec_id == AVCodecID.AV_CODEC_ID_AV1;
        var vp9 = parameters->codec_id == AVCodecID.AV_CODEC_ID_VP9;
        // HEVC 支持 Main/Main 10 和下述 RExt；H.264 仅 Baseline/Main/High/High 4:2:2（不含 Intra 档次）；MPEG-2 仅 Main/Simple（4:2:0）与 4:2:2 档次。
        // AV1 仅 Main 档次（8/10 位 4:2:0）；VP9 仅 Profile 0（8 位 4:2:0）与 Profile 2（10 位 4:2:0）。
        // 两者都只在 MP4/MKV 及同类容器中（每个样本一个画面）。
        if ((av1 || vp9) && !RemuxContainers.IsValid(container))
            return FrameAccurateSupport.Container;
        // HEVC 另支持格式范围扩展（RExt，profile 4）中的 4:2:2 8/10 位，像素格式在下面检查。
        if (hevc ? parameters->profile is not (1 or 2 or 4)
                : mpeg2 ? parameters->profile is not (4 or 5) && !FrameAccurateVideoEncoder.IsMpeg2Profile422(parameters)
                : av1 ? parameters->profile != 0
                : vp9 ? parameters->profile is not (0 or 2)
                : parameters->codec_id != AVCodecID.AV_CODEC_ID_H264 || FrameAccurateVideoEncoder.H264ProfileName(parameters->profile) is null)
            return FrameAccurateSupport.Codec;
        // 杜比视界仅支持单层 Profile 5、8.1（HDR10 兼容基础层）与 8.4（HLG 兼容基础层），不带增强层、不压缩元数据：
        // 重编码画面由 x265 按每帧解码出的杜比元数据重新生成 RPU，8.1 的 HDR10 静态元数据另行写入；8.4 的颜色描述
        // （HLG 传输特性、BT.2020）沿用源流参数，源无母版显示元数据时不写。8.2（SDR 兼容）暂无样本验证，不放开。
        // TS/M2TS 由 TSCutter 按传输包写出，源 PMT 中的杜比描述符原样保留（多节目时随节目表重建一并保留），
        // 重编码段的 RPU 在码流中；其他来源写成 TS 时由 TransportStreamMuxer 按配置记录写入描述符。
        // ffmpeg 的 TS 复用器不写杜比描述符，TS 来源未按传输包写出时拒绝。
        if (FrameAccurateVideoEncoder.DolbyVisionConfiguration(parameters) is { } dovi &&
            (dovi is not ({ Profile: 5, Compatibility: 0 } or { Profile: 8, Compatibility: 1 or 4 }) ||
             !dovi.Rpu || !dovi.BaseLayer || dovi.EnhancementLayer || dovi.Compression != 0))
            return FrameAccurateSupport.DolbyVision;
        // 隔行 H.264 按完整帧选择，重编码保持原场序；HEVC 隔行及场序混合的码流不支持。
        if (parameters->field_order is AVFieldOrder.AV_FIELD_TB or AVFieldOrder.AV_FIELD_BT ||
            (hevc || av1 || vp9) && parameters->field_order is AVFieldOrder.AV_FIELD_TT or AVFieldOrder.AV_FIELD_BB)
            return FrameAccurateSupport.Interlaced;
        var format = (AVPixelFormat)parameters->format;
        if (!IsSupportedPixelFormat(format, hevc || av1 || vp9, parameters->codec_id == AVCodecID.AV_CODEC_ID_H264 && parameters->profile == 122,
                hevc && parameters->profile == 4, mpeg2 && FrameAccurateVideoEncoder.IsMpeg2Profile422(parameters)))
            return FrameAccurateSupport.PixelFormat;
        // 编码器须能按原像素格式编码（例如运行库中的 x264 是否带 10 位支持）。
        return FrameAccurateVideoEncoder.SupportsPixelFormat(parameters->codec_id, format)
            ? FrameAccurateSupport.Supported : FrameAccurateSupport.Encoder;
    }

    /// <summary>
    /// 可重编码的像素格式：均为 4:2:0 8 位；HEVC、AV1 与 VP9 另支持 4:2:0 10 位；
    /// H.264 High 4:2:2 档次另支持 4:2:2 8 位与 4:2:0/4:2:2 10 位（档次允许的全部格式）；
    /// HEVC 格式范围扩展只支持 4:2:2 8/10 位（以 Main 4:2:2 10 档次重编码），4:4:4、12 位等不支持；
    /// MPEG-2 4:2:2 档次另支持 4:2:2 8 位。
    /// </summary>
    private static bool IsSupportedPixelFormat(AVPixelFormat format, bool tenBit420, bool h264High422, bool hevcRext,
        bool mpeg2Profile422) => format switch
    {
        AVPixelFormat.AV_PIX_FMT_YUV420P or AVPixelFormat.AV_PIX_FMT_YUVJ420P => !hevcRext,
        AVPixelFormat.AV_PIX_FMT_YUV420P10LE => !hevcRext && (tenBit420 || h264High422),
        AVPixelFormat.AV_PIX_FMT_YUV422P => h264High422 || hevcRext || mpeg2Profile422,
        AVPixelFormat.AV_PIX_FMT_YUVJ422P or AVPixelFormat.AV_PIX_FMT_YUV422P10LE => h264High422 || hevcRext,
        _ => false
    };

    internal static void Validate(FrameAccurateExportRequest request) => ValidateRequest(request);

    /// <param name="streaming">写入调用方的流时，输出路径是最终文件，扩展名可以与剪出的 TS 不同。</param>
    private static bool ValidateRequest(FrameAccurateExportRequest request, bool streaming = false)
    {
        if (request.Segments is not { Count: > 0 and <= 256 } || string.IsNullOrWhiteSpace(request.OutputPath))
            throw new FrameAccurateExportException(FrameAccurateExportError.InvalidRequest);
        var first = request.Segments[0];
        if (!streaming && RemuxContainers.OfFile(request.OutputPath) != first.Settings.Container)
            throw new FrameAccurateExportException(FrameAccurateExportError.InvalidRequest, Path.GetExtension(request.OutputPath));
        var sources = new Dictionary<string, FrameAccurateExportSettings>(StringComparer.Ordinal);
        foreach (var segment in request.Segments)
        {
            if (!segment.Settings.IsValid || segment.Settings.Container != first.Settings.Container ||
                string.IsNullOrWhiteSpace(segment.SourcePath) || segment.EndPts is { } end && end < segment.StartPts)
                throw new FrameAccurateExportException(FrameAccurateExportError.InvalidRequest);
            if (MediaFileUtil.ConflictsWithSource(request.OutputPath, segment.SourcePath))
                throw new FrameAccurateExportException(FrameAccurateExportError.SameFile);
            // 文件系统可能区分大小写。按源文件分组时，不能沿用防止覆盖源文件时更保守的路径比较规则。
            var path = Path.GetFullPath(segment.SourcePath);
            if (sources.TryGetValue(path, out var settings))
            {
                if (segment.Settings.VideoIndex != settings.VideoIndex ||
                    !segment.Settings.StreamIndices.SequenceEqual(settings.StreamIndices))
                    throw new FrameAccurateExportException(FrameAccurateExportError.InvalidRequest, segment.SourcePath);
            }
            else
                sources.Add(path, segment.Settings);
        }
        var joined = request.IsOrdinaryJoiner || sources.Count > 1;
        if (joined && (first.Settings.Container is not ("mp4" or "mkv") ||
                       request.Segments.Any(segment => segment.Settings.Disc is not null)))
            throw new FrameAccurateExportException(FrameAccurateExportError.InvalidRequest,
                "Multiple sources require ordinary MP4/MKV files.");
        return joined;
    }

    private ExportModifiers Export(FrameAccurateExportRequest request, IProgress<FrameAccurateExportProgress>? progress,
        CancellationToken token, ExportTsCheckSession? checkSession, TsProgramTableRecovery? preparedTables,
        bool currentProgramOnly, Stream? transport, Action<long, long>? segmentStarting = null)
    {
        var joined = ValidateRequest(request, streaming: transport is not null);
        token.ThrowIfCancellationRequested();
        var settings = request.Segments[0].Settings;
        var sourcePath = request.Segments[0].SourcePath;
        // 光盘标题经读取层打开，输出由复用器写出；来源变化按光盘中的各文件判断。
        var disc = settings.Disc;
        var source = disc is null ? new FileInfo(sourcePath) : null;
        var sourceLength = source?.Length ?? 0;
        var sourceModified = source?.LastWriteTimeUtc ?? default;
        var discSource = disc is null ? null : RemuxExportService.CaptureSource(sourcePath, disc);
        if (disc is null)
            SourceTimestampException.ThrowIfRestarted(sourcePath, token);
        var fileAccess = MediaFileAccessHost.Current;
        fileAccess.DemandOutput(request.OutputPath);
        var temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(request.OutputPath))!,
            $".tscutter-{Guid.NewGuid():N}.tmp");
        // 只取数据流时不写出文件。
        using var record = transport is null ? TemporaryOutputLog.Record(temporary) : null;
        var temporaryOwned = false;
        AVIOInterruptCB_callback interrupt = _ => token.IsCancellationRequested ? 1 : 0;
        AVFormatContext* output = null;
        M2tsAvioWriteContext? avioWriter = null;
        FormatContext? input = null;
        List<JoinedSpliceSource>? joinedSources = joined ? [] : null;
        CodecContext? decoder = null;
        SpliceWriter? spliceWriter = null;
        FrameAccurateTsOutput? tsOutput = null;
        // 按传输包写出时 output->pb 是丢弃文件头用的内存缓冲，必须用 avio_close_dyn_buf 释放，不能按文件关闭。
        var dynamicBuffer = false;
        var isTsOutput = settings.Container is "ts" or "m2ts";
        var nativeOnly = request.RequireNativeTransport;
        if ((transport is not null || nativeOnly) && !isTsOutput)
            throw new FrameAccurateExportException(FrameAccurateExportError.InvalidRequest);
        try
        {
            // DVD 导出从固定锚点顺序读取，见 ResolveDvdSegments；锚点取最早起点之前一段，时间定位偏差较大的光盘也能覆盖。
            // dvdvideo 的时间基固定为 1/90000。
            var dvdAnchor = disc?.Kind == DiscKind.Dvd
                ? DvdExportAnchor.For(request.Segments.Min(segment => segment.StartPts) / 90_000.0) : (double?)null;
            input = OpenInput(sourcePath, disc, token, dvdAnchor);
            input.LoadStreamInfo();
            AVFormatContext* rawInput = input;
            var isTsInput = input.InputFormat?.Name == "mpegts";
            // TS 来源只在这里写出 TS；MP4、MKV 等来源可以写出 TS，由 TransportStreamMuxer 封装，不写 M2TS。
            if (disc is null && (isTsInput ? !isTsOutput : settings.Container == "m2ts"))
                throw new FrameAccurateExportException(FrameAccurateExportError.Unsupported, settings.Container,
                    FrameAccurateSupport.Container);
            if (settings.StreamIndices.Any(index => index >= rawInput->nb_streams))
                throw new FrameAccurateExportException(FrameAccurateExportError.InvalidRequest);
            // 写出的数据流用于封装时，PGS 由封装方补写；这里按其他传输包处理，不解析。
            if (transport is not null && disc is null)
            {
                settings = settings.Snapshot();
                settings.StreamIndices.RemoveAll(index =>
                    rawInput->streams[index]->codecpar->codec_id == AVCodecID.AV_CODEC_ID_HDMV_PGS_SUBTITLE);
            }
            var support = CheckSupport(input, settings.VideoIndex, settings.StreamIndices, settings.Container);
            if (support != FrameAccurateSupport.Supported && !((request.NativeCopyOnly || request.Segments[0].EncodeVideoPatch) && support == FrameAccurateSupport.Encoder))
                throw new FrameAccurateExportException(FrameAccurateExportError.Unsupported, support.ToString(), support);
            // 探测范围内没有读到数据的音轨缺少采样率等参数，写文件头前从输入补全（之后各步骤都会重新定位）。
            if (dvdAnchor is null)
                AudioStreamParameters.Recover(input, settings.StreamIndices, token);
            var video = rawInput->streams[settings.VideoIndex];
            var segments = request.Segments;
            if (dvdAnchor is { } anchor)
            {
                var resolved = ResolveDvdSegments(input, video, request.Segments, token);
                if (resolved is null && anchor > 0)
                {
                    // 锚点之后没有读到所选画面：从标题开头重新读取。
                    input.Dispose();
                    input = OpenInput(sourcePath, disc, token, 0);
                    input.LoadStreamInfo();
                    rawInput = input;
                    video = rawInput->streams[settings.VideoIndex];
                    resolved = ResolveDvdSegments(input, video, request.Segments, token);
                }
                segments = resolved ?? throw new FrameAccurateExportException(FrameAccurateExportError.FrameNotFound, "DVD");
            }
            var configurationRecovered = RecoverAv3a(input, settings, token);
            var context = CreateSpliceContext(input, video);
            context.NativeJoin = nativeOnly;
            context.AudioPatches = request.Segments[0].AudioPatches;
            using var donor = nativeOnly && request.VideoTarget is { } target
                ? OpenInput(target.SourcePath, null, token, null) : null;
            if (donor is not null)
            {
                donor.LoadStreamInfo();
                context.PatchTarget = PreparePatchEncoder(donor, request.VideoTarget!, token);
                context.ExpectedStaticHdr = request.VideoTarget!.StaticHdr;
            }
            PreparedSpliceSegment[] prepared;
            if (joinedSources is not null)
            {
                prepared = PrepareJoined(request, context, joinedSources, ref configurationRecovered, token);
            }
            else
            {
                decoder = OpenDecoder(context);
                InitializePlanner(context, decoder, segments, token);
                var plans = PlanSegments(context, segments, token);
                if (isTsInput && context.MaxDtsAfterPts > context.Ticks(0.001))
                {
                    if (context.MaxDtsAfterPts > context.Ticks(MaximumDtsCorrectionSeconds))
                        throw new FrameAccurateExportException(FrameAccurateExportError.NonMonotonicTimestamp, "video DTS offset");
                    if (!request.NormalizeTimestamps)
                        throw new FrameAccurateExportException(FrameAccurateExportError.TimestampNormalizationRequired);
                    // 先取得所有切点窗口的偏移，再统一重新规划；写出期间不动态改变时间基准。
                    do
                    {
                        context.DtsCorrection = context.MaxDtsAfterPts;
                        plans = PlanSegments(context, segments, token);
                        if (context.MaxDtsAfterPts > context.Ticks(MaximumDtsCorrectionSeconds))
                            throw new FrameAccurateExportException(FrameAccurateExportError.NonMonotonicTimestamp, "video DTS offset");
                    } while (context.MaxDtsAfterPts > context.DtsCorrection);
                }
                var streamEnd = video->duration > 0 && video->start_time != FF.AV_NOPTS_VALUE
                    ? video->start_time + video->duration
                    : plans.Max(plan => plan.EndPts ?? plan.StartPts);
                prepared = plans.Select(plan => new PreparedSpliceSegment(context, plan, settings, streamEnd)).ToArray();
            }
            var hevc = (context.PatchTarget ?? context).Hevc;
            var packetLayout = isTsOutput && isTsInput && disc is null ? TsPacketLayout.Detect(sourcePath, token) : default;
            // 修正 DTS 时由复用器重建 PCR 与 PES（包括补写缺失的 DTS），不再复用原传输包；光盘没有可逐包复制的源文件。
            var native = disc is null && isTsOutput && isTsInput && context.DtsCorrection == 0 &&
                         FrameAccurateTsOutput.CanUse(packetLayout, settings.Container);
            if (nativeOnly && !native)
                throw new FrameAccurateExportException(FrameAccurateExportError.Unsupported, "native transport output",
                    FrameAccurateSupport.Container);
            if (isTsOutput && !native && (transport is null
                    ? AudioRebuild.TsOutputFile.Current?.Plan.HasWork == true
                    : transport is AudioRebuild.AudioRebuildTransportStream { HasAudioRebuild: true }))
                throw new FrameAccurateExportException(context.DtsCorrection != 0
                    ? FrameAccurateExportError.AudioRebuildWithDtsCorrection
                    : FrameAccurateExportError.AudioRebuildRequiresNativeTs);
            if (request.NativeCopyOnly && (!nativeOnly || prepared.Any(item => item.Plan.HasEncoding)))
                throw new FrameAccurateExportException(FrameAccurateExportError.NoRandomAccessPoint,
                    "the selected GOP range would require encoding");
            if (request.RequiredNativeCopy is { } required && prepared.Any(item => !item.Plan.HasCopy ||
                    item.Plan.CopyDisplayStart != required.Start || item.Plan.TailStartPts is not null &&
                    (required.EndExclusive is not { } exclusive || item.Plan.TailDisplayStart < exclusive)))
                throw new FrameAccurateExportException(FrameAccurateExportError.NoRandomAccessPoint,
                    "the native join would change the approved copy range");
            if (!joined && !request.NativeCopyOnly && context.PatchTarget is null)
                ConfigureEncoder(context, decoder!, prepared[0].Plan.DecodeStartPts,
                    prepared.Any(item => item.Plan.Refresh),
                    settings.Container, prepared.Any(item => item.Plan.HasEncoding), token);

            // Joiner 原生 TS 拼接只需要输出轨道描述，不初始化 FFmpeg 复用器。
            if (nativeOnly)
                output = FF.avformat_alloc_context();
            else
                FFmpegException.Check(FF.avformat_alloc_output_context2(&output, null,
                    isTsOutput ? "mpegts" : RemuxExportService.FormatName(settings.Container), temporary));
            if (output == null)
                throw new OutOfMemoryException();
            output->interrupt_callback = new AVIOInterruptCB { callback = interrupt };
            output->avoid_negative_ts = isTsOutput ? 1 : 0;
            var map = CreateStreams(output, input, settings, request.AudioLanguages, context, nativeOnly);
            if (!isTsOutput && video->start_time != FF.AV_NOPTS_VALUE)
                RemuxExportService.ShiftTimecode(output->streams[map.VideoOutput],
                    (prepared[0].Plan.StartPts - video->start_time) * video->time_base.num / (double)video->time_base.den);
            var maps = new Dictionary<SpliceContext, StreamMap> { [context] = map };
            if (joined)
            {
                // 全部来源都适合毫秒刻度时沿用毫秒，见 RemuxExportService.KeepMillisecondTimescale。
                if (settings.Container == "mp4" && !prepared.All(item => RemuxExportService.SuitsMilliseconds(item.Context.Video)))
                    output->streams[map.VideoOutput]->time_base = JoinedVideoTimeBase;
                foreach (var item in prepared.DistinctBy(item => item.Context).Skip(1))
                    maps.Add(item.Context, CreateJoinedMap(item, settings, map));
            }
            // 其他来源写成 TS 由 TSCutter 封装，见 TransportStreamMuxer。
            var packagesTs = settings.Container == "ts" && !isTsInput && disc is null;
            if (isTsOutput && !native && !packagesTs && FrameAccurateVideoEncoder.DolbyVisionConfiguration(video->codecpar) != null)
                throw new FrameAccurateExportException(FrameAccurateExportError.Unsupported, settings.Container,
                    FrameAccurateSupport.DolbyVisionContainer);
            IReadOnlyList<(int Pid, byte[] Data)>? initialTables = null;
            TsCheckResult? recoveredCatalog = null;
            if (preparedTables is not null)
            {
                preparedTables.ValidateSource(sourcePath);
                if (native)
                {
                    if (currentProgramOnly)
                        recoveredCatalog = preparedTables.GetProgramCatalog(sourcePath, preparedTables.CutPosition,
                            preparedTables.CurrentProgramId ?? throw new TsClipMergeException(TsClipMergeErrorCode.ProgramTablesUnavailable), token);
                    else
                        initialTables = preparedTables.GetTables(sourcePath, preparedTables.CutPosition);
                }
            }
            token.ThrowIfCancellationRequested();
            if (transport is null)
                fileAccess.BeginMediaOutput(request.OutputPath, request.Segments.Select(segment => segment.SourcePath));
            if (native)
            {
                if (!nativeOnly)
                {
                    // 非 Joiner 的原包输出仍由 FFmpeg 复用器确定输出时基，文件头写入内存缓冲区后丢弃。
                    FFmpegException.Check(FF.avio_open_dyn_buf(&output->pb));
                    dynamicBuffer = true;
                }
                var program = FindProgram(rawInput, settings.VideoIndex, request.NativeProgramId);
                if (request.NativeProgramId is not null && program == null)
                    throw new TsClipMergeException(TsClipMergeErrorCode.ProgramTablesUnavailable);
                var tables = new List<int> { 0 };
                // 不按 DVB 分配 PID 的录像会把 SDT 的 PID 用于音视频。
                if (!UsesStreamId(rawInput, SdtPid))
                    tables.Add(SdtPid);
                if (program != null)
                    tables.Add(program->pmt_pid);
                // 多节目：只输出预览视频所在节目，节目表按该节目重建（与关键帧剪辑的按节目导出相同）。
                TsServiceFilterService.OutputContext? filter = null;
                if ((rawInput->nb_programs > 1 || recoveredCatalog is not null) && program != null)
                    filter = transport is null
                        ? TsProgramClipExportService.OpenWriterAsync(sourcePath, temporary, program->id, token, checkSession,
                            recoveredCatalog).GetAwaiter().GetResult()
                        : TsProgramClipExportService.OpenStreamWriterAsync(sourcePath, transport, program->id, token,
                            recoveredCatalog).GetAwaiter().GetResult();
                temporaryOwned = filter is not null && transport is null;
                try
                {
                    tsOutput = new FrameAccurateTsOutput(sourcePath, temporary, packetLayout, video->id,
                        MediaPids(rawInput, settings.StreamIndices), tables, hevc,
                        (request.VideoTarget?.Codec ?? video->codecpar->codec_id) == AVCodecID.AV_CODEC_ID_H264,
                        checkSession, filter, initialTables,
                        recoveredCatalog is not null, token, transport, nativeOnly && program != null ? program->pcr_pid : null,
                        AudioPids(rawInput), SupplementsLateTables);
                    temporaryOwned = transport is null;
                }
                catch
                {
                    if (filter is not null)
                        filter.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    throw;
                }
            }
            else if (transport is not null)
            {
                // 由复用器写出的 TS 同样顺序写入调用方的流；与写文件时一样不经音轨重组。
                avioWriter = M2tsAvioWriteContext.Open(new NonClosingStream(
                    transport is AudioRebuild.AudioRebuildTransportStream rebuild ? rebuild.Bypass() : transport), checkSession);
                output->pb = avioWriter.Io;
                output->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
            }
            else if (isTsOutput && AudioRebuild.TsOutputFile.CreateProcessedOnly(temporary,
                         settings.Container == "m2ts" ? TsPacketLayout.M2tsPacketSize : TsUtil.TsPacketSize) is { } processed)
            {
                // 输出处理（起始时间归零、去除空包）：封装器的输出经处理后再写入文件，检测由处理后的输出流接收。
                temporaryOwned = true;
                avioWriter = M2tsAvioWriteContext.Open(processed, checkSession);
                output->pb = avioWriter.Io;
                output->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
            }
            else if (isTsOutput && checkSession is not null)
            {
                var stream = fileAccess.OpenOutput(temporary, FileMode.CreateNew);
                temporaryOwned = true;
                avioWriter = M2tsAvioWriteContext.Open(stream, checkSession);
                output->pb = avioWriter.Io;
                output->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
            }
            else
            {
                using (fileAccess.OpenOutput(temporary, FileMode.CreateNew))
                    temporaryOwned = true;
                FFmpegException.Check(FF.avio_open2(&output->pb, temporary, 2, &output->interrupt_callback, null));
            }
            TransportStreamMuxer? muxer = null;
            if (packagesTs)
            {
                RemuxExportService.LimitServiceName(&output->metadata);
                try { muxer = new TransportStreamMuxer(output); }
                catch (InvalidDataException exception)
                {
                    throw new FrameAccurateExportException(FrameAccurateExportError.UnsupportedTrack, exception.Message);
                }
            }
            else if (!nativeOnly)
            {
                WriteOutputHeader(output, rawInput, settings, native, request.ExcludedSourcePids);
                if (dynamicBuffer)
                {
                    DiscardDynamicBuffer(output);
                    dynamicBuffer = false;
                }
                WriteAttachedPictures(output, input, settings, map);
            }

            var discTimeline = disc is { Kind: DiscKind.BluRay } ? disc.CreateTimeline() : null;
            var writer = new SpliceWriter(output, map, isTsOutput, context, joined, discTimeline, settings.Container)
            {
                Ts = tsOutput,
                Muxer = muxer,
                KeepNativeAudio = request.KeepNativeAudio,
                SegmentStarting = segmentStarting
            };
            spliceWriter = writer;
            var total = prepared.Sum(item => item.Plan.DurationSeconds(item.Context.Video->time_base, item.StreamEnd));
            var parts = PlanParts(prepared);
            var timer = Stopwatch.StartNew();
            var lastReport = TimeSpan.Zero;
            double done = 0;
            var segmentIndex = 0;
            var lastPhase = FrameAccuratePhase.Preparing;
            int encodedBefore = 0;
            long copiedBefore = 0;
            void Report(double percent, FrameAccuratePhase phase, int encoded, long copied)
            {
                var elapsed = Math.Max(timer.Elapsed.TotalSeconds, 0.001);
                progress?.Report(new FrameAccurateExportProgress(percent, writer.Bytes / elapsed,
                    done > 0 && percent < 100 ? elapsed * (total - done) / done : 0, parts, total, segmentIndex, prepared.Length,
                    phase, Math.Min(done, total), encoded, copied));
            }
            Report(0, FrameAccuratePhase.Preparing, 0, 0);
            SpliceContext? decoderSource = joined ? null : context;
            foreach (var item in prepared)
            {
                token.ThrowIfCancellationRequested();
                if (item.Context != decoderSource)
                {
                    decoder?.Dispose();
                    decoder = OpenDecoder(item.Context);
                    decoderSource = item.Context;
                    writer.UseSource(item.Context, maps[item.Context]);
                }
                var before = done;
                var duration = item.Plan.DurationSeconds(item.Context.Video->time_base, item.StreamEnd);
                var report = ExportSegment(item.Context, decoder!, writer, item.Plan, item.Settings, token, (seconds, phase, encoded, copied) =>
                {
                    // 视频包按解码顺序读取，带 B 帧时 PTS 会来回跳动；位置只前进不后退。
                    done = Math.Max(done, before + Math.Min(seconds, duration));
                    // 片段视频写完后只剩其余轨道的收尾，沿用上一阶段的说明；整份导出的“完成”阶段在全部片段之后报告。
                    if (phase == FrameAccuratePhase.Finishing)
                        phase = lastPhase;
                    // 阶段切换时立即报告，短暂的阶段（如很短的片头）也能显示出来。
                    var changed = phase != lastPhase;
                    if (!changed && timer.Elapsed - lastReport < TimeSpan.FromMilliseconds(100))
                        return;
                    lastReport = timer.Elapsed;
                    lastPhase = phase;
                    Report(Math.Min(99.9, done / Math.Max(total, 0.001) * 100), phase, encodedBefore + encoded, copiedBefore + copied);
                });
                reports.Add(report);
                encodedBefore += report.EncodedFrames;
                copiedBefore += report.CopiedPackets;
                done = before + duration;
                segmentIndex = Math.Min(segmentIndex + 1, prepared.Length - 1);
            }
            Report(99.9, FrameAccuratePhase.Finishing, encodedBefore, copiedBefore);
            token.ThrowIfCancellationRequested();
            if (tsOutput is not null)
            {
                tsOutput.Complete();
                tsOutput.Dispose();
            }
            else
            {
                if (muxer is not null)
                    muxer.Complete();
                else
                    FFmpegException.Check(FF.av_write_trailer(output));
                var movLanguages = MovTrackLanguages.Collect(output, settings.Container);
                if (avioWriter is not null)
                {
                    avioWriter.Complete();
                    output->pb = null;
                }
                else
                {
                    FFmpegException.Check(FF.avio_closep(&output->pb));
                    if (movLanguages.Count > 0)
                        using (var written = fileAccess.OpenOutput(temporary, FileMode.Open, FileAccess.ReadWrite))
                            MovTrackLanguages.Write(written, movLanguages);
                }
            }
            // TS 源可能仍在录制追加；只要已读取部分仍在，就不视为来源变化。
            source?.Refresh();
            if (source is not null ? !source.Exists || (isTsInput ? source.Length < sourceLength
                    : source.Length != sourceLength || source.LastWriteTimeUtc != sourceModified)
                : !discSource!.SequenceEqual(RemuxExportService.CaptureSource(sourcePath, disc)))
                throw new FrameAccurateExportException(FrameAccurateExportError.SourceChanged, sourcePath);
            if (joinedSources is not null)
                foreach (var joinedSource in joinedSources)
                    joinedSource.EnsureUnchanged();
            token.ThrowIfCancellationRequested();
            if (transport is null)
                fileAccess.PublishOutput(temporary, request.OutputPath, overwrite: false);
            temporaryOwned = false;
            done = total;
            Report(100, FrameAccuratePhase.Finishing, encodedBefore, copiedBefore);
            return (configurationRecovered ? ExportModifiers.Av3aConfigurationRecovered : ExportModifiers.None) |
                   (writer.TimestampsCorrected ? ExportModifiers.TimestampsCorrected : ExportModifiers.None) |
                   (native && (preparedTables is not null || tsOutput!.TablesSupplemented)
                       ? currentProgramOnly ? ExportModifiers.ProgramOnly : ExportModifiers.TablesSupplemented
                       : ExportModifiers.None);
        }
        catch (FFmpegException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        catch (InvalidDataException exception) when (disc?.Kind == DiscKind.Dvd)
        {
            // 定位落在已登记的关键帧之外，无法确认画面：报告找不到画面，不按近似时间剪切。
            throw new FrameAccurateExportException(FrameAccurateExportError.FrameNotFound, exception.Message);
        }
        finally
        {
            if (output != null)
            {
                if (output->pb != null)
                {
                    if (dynamicBuffer)
                        DiscardDynamicBuffer(output);
                    else if (avioWriter is not null)
                    {
                        output->pb = null;
                        avioWriter.Dispose();
                    }
                    else
                    {
                        FF.avio_closep(&output->pb);
                    }
                }
                FF.avformat_free_context(output);
            }
            spliceWriter?.Dispose();
            tsOutput?.Dispose();
            decoder?.Dispose();
            if (joinedSources is not null)
                foreach (var joinedSource in joinedSources)
                    joinedSource.Input.Dispose();
            input?.Dispose();
            if (temporaryOwned)
                fileAccess.DiscardOutput(temporary);
            GC.KeepAlive(interrupt);
        }
    }

    private static void WriteOutputHeader(AVFormatContext* output, AVFormatContext* input, FrameAccurateExportSettings settings,
        bool native, IReadOnlyCollection<int> excludedSourcePids)
    {
        AVDictionary* options = null;
        try
        {
            if (RemuxContainers.IsMp4Family(settings.Container))
            {
                FFmpegException.Check(FF.av_dict_set(&options, "use_editlist", "1", 0));
                RemuxExportService.KeepMillisecondTimescale(output, &options);
                // MOV 仅在 FF_COMPLIANCE_UNOFFICIAL 模式下写入 dvcC/dvvC。
                if (FrameAccurateVideoEncoder.DolbyVisionConfiguration(input->streams[settings.VideoIndex]->codecpar) != null)
                    output->strict_std_compliance = -1;
            }
            if (settings.Container is "ts" or "m2ts")
            {
                // 由复用器写出时留出解码缓冲：PCR 比 DTS 提前 max_delay，复用器为此把 PTS/DTS 整体后移。
                if (native)
                    FFmpegException.Check(FF.av_dict_set(&options, "mpegts_copyts", "1", 0));
                else
                {
                    output->max_delay = TsMuxerBufferDelay;
                    // 避免延长解码缓冲时一并增加音频 PES 聚合。
                    FFmpegException.Check(FF.av_dict_set(&options, "pes_payload_size", "0", 0));
                }
                var program = FindProgram(input, settings.VideoIndex);
                // 复用器的 PMT PID 不能小于 0x0020。
                var pmtPid = program != null && program->pmt_pid is >= 0x20 and < 0x1FFF ? program->pmt_pid : DefaultPmtPid;
                while (UsesStreamId(input, pmtPid))
                    pmtPid++;
                // 复用器的 m2ts 模式固定以 0x0100 作 PMT PID。按传输包写出时文件头被丢弃，192 字节包由
                // TSCutter 写出，不用此模式；由复用器写出时，与节目表 PID 相同的轨道改用源与输出都未占用、也不在排除列表中的 PID。
                if (!native)
                {
                    if (settings.Container == "m2ts")
                    {
                        FFmpegException.Check(FF.av_dict_set(&options, "mpegts_m2ts_mode", "1", 0));
                        pmtPid = 0x0100;
                    }
                    MoveOffTablePids(output, input, excludedSourcePids, pmtPid);
                }
                FFmpegException.Check(FF.av_dict_set(&options, "mpegts_pmt_start_pid", pmtPid.ToString(), 0));
                if (program != null)
                {
                    FFmpegException.Check(FF.av_dict_set(&options, "mpegts_service_id", program->id.ToString(), 0));
                    FFmpegException.Check(FF.av_dict_copy(&output->metadata, program->metadata, 0));
                }
                RemuxExportService.LimitServiceName(&output->metadata);
            }
            // 复用器拒绝写文件头时（如音轨缺少采样率）说明失败步骤与原因。
            using var logs = new FFmpegLogCapture();
            var result = FF.avformat_write_header(output, &options);
            if (result < 0)
                throw FFmpegException.FromErrorCode(result, WriteHeaderFailure(logs.Messages));
            RemuxExportService.DropWrittenCreationTime(output, settings.Container);
        }
        finally { FF.av_dict_free(&options); }
    }

    private static bool RecoverAv3a(FormatContext input, FrameAccurateExportSettings settings, CancellationToken token) =>
        RemuxContainers.IsMp4Family(settings.Container) && Av3aConfiguration.Recover(input, settings.StreamIndices, token,
            static index => new FrameAccurateExportException(FrameAccurateExportError.UnsupportedTrack, $"#{index}: AV3A"));

    private static SpliceContext CreateSpliceContext(FormatContext input, AVStream* video)
    {
        var codec = video->codecpar->codec_id;
        var hevc = codec == AVCodecID.AV_CODEC_ID_HEVC;
        // AV1 的附加数据是 av1C、VP9 的是 vpcC，都不是 NAL 参数集。
        var lengthSize = codec is AVCodecID.AV_CODEC_ID_AV1 or AVCodecID.AV_CODEC_ID_VP9 ? 0
            : VideoBitstream.ReadParameterSets(
                new ReadOnlySpan<byte>(video->codecpar->extradata, video->codecpar->extradata_size), hevc, []);
        return new SpliceContext(input, video, lengthSize, hevc);
    }

    private static CodecContext OpenDecoder(SpliceContext context)
    {
        var video = context.Video;
        var decoder = new CodecContext(Codec.FindDecoderById(video->codecpar->codec_id));
        try
        {
            decoder.FillParameters(new CodecParameters(video->codecpar));
            decoder.PacketTimeBase = video->time_base;
            decoder.ThreadCount = 0;
            if (context.Hevc)
                ((AVCodecContext*)decoder)->flags |= FF.AV_CODEC_FLAG_COPY_OPAQUE;
            FFmpegException.Check(FF.avcodec_open2(decoder, FF.avcodec_find_decoder(video->codecpar->codec_id), null));
            return decoder;
        }
        catch
        {
            decoder.Dispose();
            throw;
        }
    }

    private static void InitializePlanner(SpliceContext context, CodecContext decoder,
        IReadOnlyList<FrameAccurateExportSegment> segments, CancellationToken token)
    {
        // 规划时用同一解码器验证普通 I 帧能否作为衔接点。
        context.Decoder = decoder;
        if (context.Mpeg2 || context.Video->codecpar->codec_id == AVCodecID.AV_CODEC_ID_H264)
            context.GradualRefresh = DetectGradualRefresh(context, segments.Min(segment => segment.StartPts), token);
        // 逐行刷新的 H.264 要以完整的编码画面（含 SPS 裁剪区）衔接复制画面；其他编码前再裁剪。
        if (context.GradualRefresh && context.Nal && !context.Hevc)
            ((AVCodecContext*)decoder)->apply_cropping = 0;
    }

    private List<SegmentPlan> PlanSegments(SpliceContext context, IReadOnlyList<FrameAccurateExportSegment> segments,
        CancellationToken token)
    {
        var plans = new List<SegmentPlan>(segments.Count);
        foreach (var segment in segments)
        {
            token.ThrowIfCancellationRequested();
            var end = segment.EndExclusive && segment.EndPts is { } exclusive
                ? PreviousFramePts(context, exclusive, token) : segment.EndPts;
            var plan = Plan(context, segment.StartPts, end, token);
            if (context.PatchTarget is not null)
                plan = EncodeEntirePatch(plan);
            plans.Add(plan);
        }
        return plans;
    }

    private static SegmentPlan EncodeEntirePatch(SegmentPlan plan) =>
        new(plan.StartPts, plan.EndPts, plan.EndExclusive, plan.DecodeStartPts, null, 0, null, false, null,
            0, 0, 0, plan.StartPts);

    private static void ChooseParameterSetId(SpliceContext context)
    {
        // H.264 的重编码参数集使用原码流未用的编号；HEVC 由每个 IDR 前的带内参数集重新定义。
        context.ParameterSetId = context.Hevc ? 0 : Enumerable.Range(1, 31).FirstOrDefault(id =>
            !VideoBitstream.OfType(context.OriginalParameterSets, false, 7).Any(sps => VideoBitstream.ReadSpsId(sps) == id) &&
            !VideoBitstream.OfType(context.OriginalParameterSets, false, 8).Any(pps => VideoBitstream.ReadPpsIds(pps).PpsId == id));
        if (!context.Hevc && context.ParameterSetId == 0)
            throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, "no unused H.264 parameter set id");
    }

    private static JoinerStaticHdr StaticHdr(AVFrame* frame) => new(
        FF.av_frame_get_side_data(frame, AVFrameSideDataType.AV_FRAME_DATA_MASTERING_DISPLAY_METADATA) != null,
        FF.av_frame_get_side_data(frame, AVFrameSideDataType.AV_FRAME_DATA_CONTENT_LIGHT_LEVEL) != null);

    internal (AVFieldOrder Order, JoinerStaticHdr? StaticHdr) InspectJoinVideo(FormatContext input, int videoIndex,
        long start, CancellationToken token)
    {
        var context = CreateSpliceContext(input, input.Streams[videoIndex]);
        var parameters = context.Video->codecpar;
        var inspectHdr = context.Hevc && (AVPixelFormat)parameters->format is
            AVPixelFormat.AV_PIX_FMT_YUV420P10LE or AVPixelFormat.AV_PIX_FMT_YUV422P10LE;
        if (!inspectHdr && parameters->field_order != AVFieldOrder.AV_FIELD_UNKNOWN)
            return (parameters->field_order, null);
        // HEVC 等输入常未在流参数中标注场序。按切点附近的实际解码画面确定。
        using var decoder = OpenDecoder(context);
        using var frame = new Frame();
        var (packets, key, _, _) = ScanAround(context, start, start, token);
        var order = ProbeFieldOrder(context, decoder, packets[key].Pts, token, frame);
        return (order, inspectHdr ? StaticHdr(frame) : null);
    }

    internal void CheckPatchEncoder(FormatContext donor, JoinerVideoTarget target, CancellationToken token) =>
        PreparePatchEncoder(donor, target, token);

    private SpliceContext PreparePatchEncoder(FormatContext donor, JoinerVideoTarget target, CancellationToken token)
    {
        AVStream* stream = donor.Streams[target.VideoIndex];
        var parameters = stream->codecpar;
        if (parameters->codec_id != target.Codec || target.Codec is not (AVCodecID.AV_CODEC_ID_H264 or AVCodecID.AV_CODEC_ID_HEVC or AVCodecID.AV_CODEC_ID_MPEG2VIDEO))
            throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, target.SourcePath);
        var context = CreateSpliceContext(donor, stream);
        if (context.Hevc)
        {
            // TS 的静态 HDR 和杜比配置可能只在画面中提供。沿用边缘编码的探测与配置校验。
            using var decoder = OpenDecoder(context);
            var (packets, key, _, _) = ScanAround(context, target.StartPts, target.StartPts, token);
            ConfigureEncoder(context, decoder, packets[key].Pts, false, "ts", true, token);
            return context;
        }
        context.FieldOrder = target.FieldOrder;
        if (context.Nal)
        {
            VideoBitstream.ReadParameterSets(new ReadOnlySpan<byte>(parameters->extradata, parameters->extradata_size),
                false, context.OriginalParameterSets);
            if (!VideoBitstream.OfType(context.OriginalParameterSets, false, 7).Any() ||
                !VideoBitstream.OfType(context.OriginalParameterSets, false, 8).Any())
                throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, "parameter sets");
            ChooseParameterSetId(context);
        }
        using var probe = OpenBoundaryEncoder(context, null);
        context.EncodedParameterSets.AddRange(probe.ParameterSets);
        return context;
    }

    private static void ConfigureEncoder(SpliceContext context, CodecContext decoder, long firstDecodeStart,
        bool refresh, string container, bool hasEncoding, CancellationToken token)
    {
        var video = context.Video;
        var hevc = context.Hevc;
        if (context.Nal &&
            !context.OriginalParameterSets.Any(set => VideoBitstream.IsSps(VideoBitstream.NalType(set, hevc), hevc)))
            throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, "parameter sets");
        ChooseParameterSetId(context);
        context.HighTier = hevc && VideoBitstream.OfType(context.OriginalParameterSets, true, 33)
            .Any(sps => VideoBitstream.IsHevcHighTier(sps));
        // 流参数的场序可能与画面实际场序不同，以首个解码画面为准。
        using var firstFrame = new Frame();
        context.FieldOrder = ProbeFieldOrder(context, decoder, firstDecodeStart, token, firstFrame);
        if (hevc && context.FieldOrder != AVFieldOrder.AV_FIELD_PROGRESSIVE)
            throw new FrameAccurateExportException(FrameAccurateExportError.Unsupported, "", FrameAccurateSupport.Interlaced);
        // 编码配置固定，先打开一次确认可用并取得参数集，写入容器头；后续每段会话核对参数集一致。
        // TS 中的 HDR10 静态元数据与杜比元数据只在画面里；首帧需一并交给编码器。
        using (var cropped = new Frame())
        {
            FFmpegException.Check(FF.av_frame_ref(cropped, firstFrame));
            Crop(cropped);
            using var probe = OpenBoundaryEncoder(context, cropped);
            context.EncodedParameterSets.AddRange(probe.ParameterSets);
        }
        // 逐行刷新衔接的 H.264 头段：沿用源参数集，编码器按其要求另行配置。
        if (context.Nal && !hevc && refresh)
        {
            context.RefreshTarget = RefreshTarget(context);
            context.RefreshPicStruct = H264RefreshSplice.PicStruct(context.RefreshTarget.Sps,
                context.FieldOrder != AVFieldOrder.AV_FIELD_PROGRESSIVE, context.FieldOrder == AVFieldOrder.AV_FIELD_TT);
            var rate = FrameAccurateVideoEncoder.FrameRate(video);
            var sps = context.RefreshTarget.Sps;
            if (sps.NumUnitsInTick > 0 && sps.TimeScale > 0 && rate.num > 0)
                context.RefreshTicksPerFrame = Math.Max(1, (int)Math.Round(
                    (double)sps.TimeScale * rate.den / ((double)sps.NumUnitsInTick * rate.num)));
            using var probe = OpenBoundaryEncoder(context, firstFrame, context.RefreshTarget);
            context.RefreshEncodedParameterSets.AddRange(probe.ParameterSets);
        }
        if (video->codecpar->codec_id == AVCodecID.AV_CODEC_ID_H264 &&
            VideoBitstream.ReadPpsIds(context.EncodedParameterSets[1]).PpsId != context.ParameterSetId)
            throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, "pps id");
        // HEVC MP4 把重编码参数集改号后与源参数集放在同一个 hvc1 样本描述中。
        context.HevcMp4 = hevc && RemuxContainers.IsMp4Family(container);
        if (context.HevcMp4 && hasEncoding)
        {
            try
            {
                context.HevcRenumbering = new HevcParameterSetRenumbering(context.EncodedParameterSets,
                    context.OriginalParameterSets);
            }
            catch (InvalidDataException exception)
            {
                throw new FrameAccurateExportException(FrameAccurateExportError.EncodeFailed,
                    "parameter sets: " + exception.Message);
            }
        }
    }

    private static FrameAccurateVideoEncoder OpenBoundaryEncoder(SpliceContext context, AVFrame* frame,
        FrameAccurateVideoEncoder.H264RefreshTarget? refresh = null, AVFieldOrder? fieldOrder = null,
        Mpeg2Pulldown pulldown = Mpeg2Pulldown.None)
    {
        var source = context.Video;
        AVStream encoderStream;
        if (context.Joined)
        {
            // x264 会把编码器时间基写入 SPS 的 VUI。只统一边缘编码器的时间基，不改输入流或选帧时间戳。
            encoderStream = *source;
            encoderStream.time_base = JoinedVideoTimeBase;
            source = &encoderStream;
        }
        // 合并多个源时各段编码器的参数集必须相同，统一按时间基写定时信息，不随各源的帧率声明变化。
        return FrameAccurateVideoEncoder.Open(source, context.ParameterSetId, context.Hevc, context.HighTier,
            fieldOrder ?? context.FieldOrder, context.SourceBitrate, frame, refresh, context.Mpeg2Sequence, !context.Joined, pulldown);
    }

    /// <summary>
    /// DVD：dvdvideo 按标题时间定位只到 VOBU，并以目标时间重建时间戳；有的光盘定位偏差可达数十秒，
    /// 预览时记下的 PTS 不能直接使用。导出时所有定位都改为回到同一锚点（见 <see cref="InterruptibleInputFormatContext"/>），
    /// 每次读取的内容与时间戳完全相同；从锚点顺序读到各起止画面（附近关键帧签名与相对偏移）的关键帧，
    /// 换算到这条时间轴。锚点之后读不到某个画面时返回 null。
    /// </summary>
    private static IReadOnlyList<FrameAccurateExportSegment>? ResolveDvdSegments(FormatContext input, AVStream* video,
        IReadOnlyList<FrameAccurateExportSegment> segments, CancellationToken token)
    {
        if ((input as InterruptibleInputFormatContext)?.DvdTimeline is not { } timeline)
            throw new FrameAccurateExportException(FrameAccurateExportError.InvalidRequest);
        var pending = new HashSet<PacketEndSignature>();
        foreach (var text in segments.SelectMany(segment => new[] { segment.StartSignature, segment.EndSignature }))
        {
            if (text is null)
                continue;
            if (!DvdFrameAnchor.TryParse(text, out var anchor))
                throw new FrameAccurateExportException(FrameAccurateExportError.FrameNotFound, "DVD");
            pending.Add(anchor.Key);
        }
        input.SeekFrame(0, video->index);
        if (pending.Count > 0)
        {
            foreach (var packet in input.ReadPackets())
            {
                token.ThrowIfCancellationRequested();
                if (packet.StreamIndex == video->index && (packet.Flags & ffmpeg.AV_PKT_FLAG_KEY) != 0 &&
                    pending.Remove(packet.EndSignature) && pending.Count == 0)
                    break;
            }
            if (pending.Count > 0)
                return null;
        }
        long Resolve(long pts, string? text) =>
            text is not null && DvdFrameAnchor.TryParse(text, out var anchor) && timeline.TryGetKeyFramePts(anchor.Key, out var key)
                ? key + anchor.Offset : pts;
        timeline.RequireKnownKeyFrames = true;
        return segments.Select(segment => segment with
        {
            StartPts = Resolve(segment.StartPts, segment.StartSignature),
            EndPts = segment.EndPts is { } end ? Resolve(end, segment.EndSignature) : null
        }).ToArray();
    }

    private static FormatContext OpenInput(string path, DiscInput? disc, CancellationToken token, double? dvdAnchor)
    {
        if (disc is not null)
            return InterruptibleInputFormatContext.Open(disc, () => token.IsCancellationRequested, dvdAnchor);
        var input = InterruptibleInputFormatContext.Open(path, () => token.IsCancellationRequested);
        input.RequireContinuousTimestamps();
        return input;
    }

    private static List<int> AudioPids(AVFormatContext* input)
    {
        var pids = new List<int>();
        for (var index = 0; index < input->nb_streams; index++)
            if (input->streams[index]->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO)
                pids.Add(input->streams[index]->id);
        return pids;
    }

    /// <summary>所选音视频与字幕流的 PID（mpegts 解复用器中 AVStream.id 即 PID，不含封面）。</summary>
    private static List<int> MediaPids(AVFormatContext* input, IEnumerable<int> indices)
    {
        var pids = new List<int>();
        foreach (var index in indices)
        {
            var stream = input->streams[index];
            if (stream->codecpar->codec_type is AVMediaType.AVMEDIA_TYPE_VIDEO or AVMediaType.AVMEDIA_TYPE_AUDIO or
                    AVMediaType.AVMEDIA_TYPE_SUBTITLE && (stream->disposition & 1024) == 0)
                pids.Add(stream->id);
        }
        return pids;
    }

    /// <summary>丢弃写入内存缓冲的复用器头部（按传输包写出时不使用 ffmpeg 的输出）。</summary>
    private static void DiscardDynamicBuffer(AVFormatContext* output)
    {
        byte* buffer = null;
        FF.avio_close_dyn_buf(output->pb, &buffer);
        FF.av_free(buffer);
        output->pb = null;
    }

    /// <summary>从首个解码起点解出第一帧（留在 frame 中），读取实际的隔行与场序标志。</summary>
    private static AVFieldOrder ProbeFieldOrder(SpliceContext context, CodecContext decoder, long decodeStart, CancellationToken token,
        Frame frame)
    {
        var input = context.Input;
        AVFormatContext* raw = input;
        var video = context.Video;
        var discards = new AVDiscard[raw->nb_streams];
        for (var i = 0; i < raw->nb_streams; i++)
        {
            discards[i] = raw->streams[i]->discard;
            if (i != video->index)
                raw->streams[i]->discard = AVDiscard.AVDISCARD_ALL;
        }
        try
        {
            // TS 定位不精确，与导出时相同地向前预留余量，再按 PTS 找到解码起点。
            context.SeekVideo(decodeStart - (input.InputFormat?.Name == "mpegts" ? context.Ticks(1) : 0));
            var started = false;
            foreach (var packet in input.ReadPackets())
            {
                token.ThrowIfCancellationRequested();
                if (packet.StreamIndex != video->index || !started && packet.Pts != decodeStart)
                    continue;
                started = true;
                var result = FF.avcodec_send_packet(decoder, packet);
                if (result < 0 && result != FF.AVERROR_EAGAIN)
                    FFmpegException.Check(result);
                if (FF.avcodec_receive_frame(decoder, frame) >= 0)
                    return FieldOrder(frame);
            }
            FFmpegException.Check(FF.avcodec_send_packet(decoder, null));
            if (FF.avcodec_receive_frame(decoder, frame) >= 0)
                return FieldOrder(frame);
            throw new FrameAccurateExportException(FrameAccurateExportError.FrameNotFound, decodeStart.ToString());
        }
        finally
        {
            FF.avcodec_flush_buffers(decoder);
            for (var i = 0; i < discards.Length; i++)
                raw->streams[i]->discard = discards[i];
        }
    }

    /// <summary>按画面的裁剪信息裁剪（解码器未自行裁剪时）；没有裁剪区时不变。</summary>
    private static void Crop(AVFrame* frame)
    {
        if (frame->crop_top != 0 || frame->crop_bottom != 0 || frame->crop_left != 0 || frame->crop_right != 0)
            FFmpegException.Check(FF.av_frame_apply_cropping(frame, 1));
    }

    internal static AVFieldOrder FieldOrder(AVFrame* frame) => (frame->flags & AV_FRAME_FLAG_INTERLACED) == 0
        ? AVFieldOrder.AV_FIELD_PROGRESSIVE
        : (frame->flags & AV_FRAME_FLAG_TOP_FIELD_FIRST) != 0 ? AVFieldOrder.AV_FIELD_TT : AVFieldOrder.AV_FIELD_BB;

    private const int AV_FRAME_FLAG_INTERLACED = 1 << 3;
    private const int AV_FRAME_FLAG_TOP_FIELD_FIRST = 1 << 4;
    private const ulong PixelFormatPlanar = 1 << 4;

    // mpegts 复用器在节目没有指定 PMT PID 时使用的默认值，以及固定的 SDT PID。
    private const int DefaultPmtPid = 0x1000;
    private const int SdtPid = 0x0011;

    private static bool UsesStreamId(AVFormatContext* input, int id)
    {
        for (var i = 0; i < input->nb_streams; i++)
            if (input->streams[i]->id == id)
                return true;
        return false;
    }

    private static AVProgram* FindProgram(AVFormatContext* input, int streamIndex, int? programId = null)
    {
        for (var i = 0; i < input->nb_programs; i++)
        {
            var program = input->programs[i];
            if (programId is { } selected && program->id != selected)
                continue;
            for (var j = 0; j < program->nb_stream_indexes; j++)
                if (program->stream_index[j] == streamIndex)
                    return program;
        }
        return null;
    }

    // ---------------- 规划 ----------------

    private sealed class SpliceContext(FormatContext input, AVStream* video, int lengthSize, bool hevc)
    {
        public FormatContext Input { get; } = input;
        public AVStream* Video { get; } = video;
        public int LengthSize { get; } = lengthSize;
        public bool Hevc { get; } = hevc;
        public bool Mpeg2 { get; } = video->codecpar->codec_id == AVCodecID.AV_CODEC_ID_MPEG2VIDEO;
        public bool Av1 { get; } = video->codecpar->codec_id == AVCodecID.AV_CODEC_ID_AV1;
        public bool Vp9 { get; } = video->codecpar->codec_id == AVCodecID.AV_CODEC_ID_VP9;
        public bool Joined { get; set; }
        public bool NativeJoin { get; set; }
        // 仅在补片的输入与目标上下文都存活时使用。解码、定位及时间轴仍按输入流处理。
        public SpliceContext? PatchTarget { get; set; }
        public JoinerStaticHdr? ExpectedStaticHdr { get; set; }
        public IReadOnlyList<JoinerAudioTarget> AudioPatches { get; set; } = [];
        public Dictionary<int, MediaStream> AudioDonors { get; } = [];
        /// <summary>H.264/HEVC：码流按 NAL 组织，有参数集与切片头处理；MPEG-2、AV1 与 VP9 不是。</summary>
        public bool Nal => !Mpeg2 && !Av1 && !Vp9;
        private byte[]? av1SequenceHeader;
        /// <summary>AV1 的原始序列头（av1C 中），复制起点的关键帧缺少时补上；首次使用时读取一次。</summary>
        public byte[] Av1SequenceHeader => av1SequenceHeader ??=
            Av1Bitstream.SequenceHeaderFrom(new ReadOnlySpan<byte>(Video->codecpar->extradata, Video->codecpar->extradata_size));
        private byte[]? mpeg2Header;
        /// <summary>MPEG-2 的原始序列头（附加数据），复制起点缺少时补在 I 帧前；首次使用时读取一次。</summary>
        public byte[] Mpeg2Header => mpeg2Header ??=
            new ReadOnlySpan<byte>(Video->codecpar->extradata, Video->codecpar->extradata_size).ToArray();

        /// <summary>
        /// 随机访问点：H.264/HEVC 为 IDR，HEVC 还支持 CRA/BLA；MPEG-2 为 I 帧，GOP 头未声明 closed_gop 时为开放 GOP，
        /// 其前导 B 帧参考上一 GOP，不能随 I 帧复制或从该 I 帧开始解码。
        /// H.264 的普通 I 帧（广播常见，可能没有任何 IDR）按开放 GOP 处理，但须先验证（Candidate）：
        /// 规划选用前确认其后画面不参考 I 帧之前的画面，复制时改写为 IDR。
        /// </summary>
        public (bool RandomAccess, bool Open, bool Candidate, bool Refresh) Classify(ReadOnlySpan<byte> data, bool key)
        {
            // 逐行刷新码流：H.264 解复用器按恢复点 SEI 标为关键包、首个切片是 P 的画面，MPEG-2 带序列头的 P 帧
            // （解复用器不标关键包）。这些画面参考之前的画面，衔接时由头段的重编码画面代替那些画面。
            if (GradualRefresh && (Mpeg2 || key && !Hevc && !Av1 && !Vp9) &&
                KeyFrameTypeReader.Read(data, Video->codecpar->codec_id, LengthSize) == KeyFrameTypeReader.RecoveryPoint)
                return (true, false, false, true);
            if (!key)
                return (false, false, false, false);
            // AV1 显示的关键帧重置全部参考帧，时间单元中没有前导画面，相当于闭合 GOP 的 IDR。
            if (Av1)
                return (Av1Bitstream.IsKeyFrame(data), false, false, false);
            // VP9 关键帧（含超帧中隐藏的关键帧）刷新全部参考帧槽；样本内的隐藏帧在显示帧之前解码，不存在前导画面。
            if (Vp9)
                return (Vp9Bitstream.IsKeyFrame(data), false, false, false);
            if (Mpeg2)
            {
                var picture = VideoBitstream.ReadMpeg2(data);
                return (picture.PictureType == 1, picture.ClosedGop != true, false, false);
            }
            if (IsIdr(data))
                return (true, false, false, false);
            // HEVC 的 CRA/BLA（广播素材常见，全片可能没有 IDR）：此后的普通画面按规范不参考它之前的画面，
            // 只有 RASL 前导画面参考上一 GOP。与 MPEG-2 开放 GOP 相同处理：前导画面丢弃并随片头重新编码，复制时改为 BLA。
            if (Hevc)
                return VideoBitstream.ContainsOpenIrap(data, LengthSize) ? (true, true, false, false) : (false, false, false, false);
            return H264Splice.IsIntraPicture(data, LengthSize) ? (true, true, true, false) : (false, false, false, false);
        }

        /// <summary>逐行刷新码流（没有 I 帧与 IDR，只有恢复点）：以恢复点作衔接点，见 <see cref="H264RefreshSplice"/>。</summary>
        public bool GradualRefresh { get; set; }
        /// <summary>逐行刷新衔接时 H.264 头段沿用的源参数集与头段编码器的配置；MPEG-2 头段沿用的源序列头。</summary>
        public FrameAccurateVideoEncoder.H264RefreshTarget? RefreshTarget { get; set; }
        public List<byte[]> RefreshEncodedParameterSets { get; } = [];
        /// <summary>H.264 头段画面的图像定时 SEI：pic_struct 与每帧的时钟周期数。</summary>
        public int RefreshPicStruct { get; set; }
        public int RefreshTicksPerFrame { get; set; } = 1;
        public VideoBitstream.Mpeg2SequenceUnits? Mpeg2Sequence { get; set; }

        /// <summary>
        /// 切点附近原视频码率（bit/s）：各次扫描窗口内视频包字节数除以时长，取最大值。
        /// 全部重编码会话使用同一上限，保证编码器参数集一致。
        /// </summary>
        public long SourceBitrate { get; set; }
        public long MaxDtsAfterPts { get; set; }
        public long DtsCorrection { get; set; }

        /// <summary>扫描时识别场画面用的参数集（随带内参数集更新）与解析暂存。</summary>
        public H264Splice.ParameterSets H264Sets { get; } = new();
        public List<H264Splice.Mmco> Scratch { get; } = [];

        /// <summary>规划时验证 I 帧衔接点使用的解码器（与导出共用，验证后清空状态）。</summary>
        public CodecContext? Decoder { get; set; }
        /// <summary>已验证的普通 I 帧衔接点（按 PTS），结果在各片段规划间共用。</summary>
        public Dictionary<long, bool> VerifiedSplices { get; } = [];

        /// <summary>按原始参数集新建 H.264 参数集表；复制区改写和验证时按带内参数集继续更新。</summary>
        public H264Splice.ParameterSets CreateH264Sets()
        {
            var sets = new H264Splice.ParameterSets();
            sets.AddAll(OriginalParameterSets);
            return sets;
        }
        public List<byte[]> OriginalParameterSets { get; } = [];

        private List<byte[]>? configurationSei;

        /// <summary>只放在 hvcC 中的 SEI（母版显示、内容亮度）；写入 TS 时没有样本描述，随参数集写入码流。</summary>
        public List<byte[]> ConfigurationSei
        {
            get
            {
                if (configurationSei is not null)
                    return configurationSei;
                configurationSei = [];
                if (Hevc && LengthSize > 0)
                    VideoBitstream.ReadParameterSets(new ReadOnlySpan<byte>(Video->codecpar->extradata,
                        Video->codecpar->extradata_size), true, [], configurationSei: configurationSei);
                return configurationSei;
            }
        }
        public List<byte[]> EncodedParameterSets { get; } = [];
        /// <summary>HEVC 输出为 MP4（hvc1）：重编码画面须经 <see cref="HevcRenumbering"/> 改号。</summary>
        public bool HevcMp4 { get; set; }
        /// <summary>HEVC MP4 有重编码画面时的参数集改号；为 null 时编码输出原样写出。</summary>
        public HevcParameterSetRenumbering? HevcRenumbering { get; set; }
        public int ParameterSetId { get; set; }
        public AVFieldOrder FieldOrder { get; set; }
        public bool HighTier { get; set; }
        public bool IsIdr(ReadOnlySpan<byte> data) =>
            Av1 ? Av1Bitstream.IsKeyFrame(data) : Vp9 ? Vp9Bitstream.IsKeyFrame(data)
                : VideoBitstream.ContainsIdr(data, LengthSize, Hevc);
        public long Ticks(double seconds) => (long)Math.Ceiling(seconds * Video->time_base.den / Video->time_base.num);

        public void SeekVideo(long timestamp)
        {
            // TS 首包可能只有 PTS。按时间回退到流起点时，解复用器可能跳到第二包，漏掉首个 IDR。
            // 文件输入从头按字节读取，光盘仍由各自的时间轴定位。
            var start = Video->start_time == FF.AV_NOPTS_VALUE ? 0 : Video->start_time;
            if (timestamp <= start && Input is MediaInputFile && Input.InputFormat?.Name == "mpegts")
                Input.SeekFrame(0, -1, AVSEEK_FLAG.Byte);
            else
                Input.SeekFrame(timestamp, Video->index);
        }
    }

    /// <summary>
    /// 视频包元数据。H.264 场编码（PAFF）的两个场是两个包，第二场（SecondField）与第一场属于同一画面，
    /// 画面的显示时间取第一场；规划中的画面边界、终点与时长都按画面计算。
    /// </summary>
    private readonly record struct VideoPacket(long Pts, long Dts, long Duration, bool RandomAccess, bool Key, bool Open,
        bool Candidate = false, bool SecondField = false, int Size = 0, bool Refresh = false, long Position = -1, bool Corrupt = false);

    /// <summary>
    /// 衔接点：GroupStart 为该 GOP（含前导画面）最早的显示时间；开放 GOP 的复制只能从 I 帧本身的显示时间开始。
    /// Refresh 为逐行刷新码流的恢复点：复制区开头的画面参考它之前的画面，需要头段代替那些画面。
    /// </summary>
    private readonly record struct Splice(long GroupStart, bool Open, long Pts, bool Refresh = false)
    {
        public long CopyDisplayStart => Open ? Pts : GroupStart;
    }

    /// <summary>
    /// 片段规划，时间戳均为源视频时间基。头段重编码 [StartPts, CopyDisplayStart)，复制 [CopyStartPts, CopyEndPts) 的包
    /// （解码顺序），尾段从 TailStartPts 解码并重编码 [TailDisplayStart, EndPts]。无复制区时整个范围从 DecodeStartPts 解码重编码。
    /// </summary>
    private sealed record SegmentPlan(long StartPts, long? EndPts, long EndExclusive, long DecodeStartPts,
        long? CopyStartPts, long CopyDisplayStart, long? CopyEndPts, bool CopyToEnd, long? TailStartPts,
        long TailDisplayStart, long HeadDelta, long TailDelta, long FirstDts, long CopyStartDts = 0)
    {
        /// <summary>开放 GOP 的复制起点：其前导画面不复制，由头段重新编码。</summary>
        public bool DropLeading { get; init; }
        /// <summary>开放 GOP 的尾段：从该包起在复制的同时送入解码器，供前导画面参考。</summary>
        public long? TailWarmupPts { get; init; }
        /// <summary>尾段有画面因录像丢失或损坏而解不出来：跳过这些画面，尾段从能解码的画面开始。</summary>
        public bool TailLosesPictures { get; init; }
        /// <summary>复制起点为场对时其第二场的 PTS：与 I 场一起暂存，头段解码前导画面时同样需要。</summary>
        public long? CopyStartPairPts { get; init; }
        /// <summary>复制起点是逐行刷新码流的恢复点：头段画面代替复制区开头所参考的画面（H.264 头段改写到源参数集上）。</summary>
        public bool Refresh { get; init; }
        public bool HasCopy => CopyStartPts is not null;
        public bool HasHead => !HasCopy || CopyDisplayStart > StartPts;
        public bool HasEncoding => HasHead || TailStartPts is not null;
        // 保留到文件末尾时按视频流终点估算，仅用于进度显示。
        public double DurationSeconds(AVRational timeBase, long streamEnd) =>
            Math.Max(0, (EndExclusive == long.MaxValue ? streamEnd : EndExclusive) - StartPts) * (double)timeBase.num / timeBase.den;
    }

    private SegmentPlan Plan(SpliceContext context, long start, long? end, CancellationToken token, bool startChecked = false)
    {
        var limit = context.Ticks(MaxReencodeSeconds);
        // 起点：从起点所在 GOP 的 IDR 开始解码；起点之后首个可衔接 IDR 作为复制起点。
        List<VideoPacket> head;
        int headStartIndex, startIndex, k0, k1;
        bool reachedEof;
        long copyDisplayStart;
        bool dropLeading;
        // 逐行刷新码流：解码从起点之前一个预滚时长处开始；以恢复点为复制起点时，头段至少要有源 SPS 允许的参考帧数那么多画面，
        // 复制区开头参考的画面才都由头段画面代替。
        var gradual = context.GradualRefresh;
        var preroll = gradual ? context.Ticks(GradualRefreshPrerollSeconds) : 0;
        // 普通 I 帧在选用时才验证；有候选验证失败时重新扫描，已知不合格的候选不再作为扫描终点，范围随之扩大。
        for (var round = 0; ; round++)
        {
            var rejected = RejectedCount(context);
            (head, headStartIndex, startIndex, reachedEof) = ScanAround(context, start - preroll, start, token,
                gradual ? start + MaximumRefreshHeadFrames * FrameDuration(context) : null);
            k0 = -1;
            // 开放 GOP 的 I 帧之前显示的前导画面不能从该 I 帧开始解码，解码起点须不晚于起点显示。
            for (var i = startIndex; i >= headStartIndex; i--)
                if (head[i].RandomAccess && (!head[i].Open || head[i].Pts <= start) &&
                    (!head[i].Refresh || Content(context, head, head[i].Pts, start) >= preroll) && Usable(context, head[i], token))
                {
                    k0 = i;
                    break;
                }
            // 逐行刷新码流开头不足一个预滚时长：从最早的恢复点开始解码（画面与从文件开头播放时相同）。
            if (k0 < 0 && gradual)
                k0 = head.FindIndex(headStartIndex, packet => packet.RandomAccess && packet.Refresh && packet.Pts <= start);
            k1 = -1;
            copyDisplayStart = 0;
            dropLeading = false;
            var minimumHead = gradual ? RefreshHeadFrames(context) : 0;
            if (k0 >= 0)
                for (var i = k0; i < head.Count; i++)
                    if (SpliceAt(head, i, reachedEof) is { } splice && splice.CopyDisplayStart >= start &&
                        (!splice.Refresh || Frames(head, start, splice.Pts) >= minimumHead) && Usable(context, head[i], token))
                    {
                        (k1, copyDisplayStart, dropLeading) = (i, splice.CopyDisplayStart, splice.Open);
                        break;
                    }
            if (k0 >= 0 && (k1 >= 0 || reachedEof) || RejectedCount(context) == rejected || round >= 8)
                break;
        }
        // 起点前过远才有 IDR（例如只在文件开头有 IDR 的开放 GOP 码流）时拒绝，避免长距离解码。
        // 距离按实际画面计算：信号中断造成的时间戳跳变不算在内。
        if (k0 < 0 || Content(context, head, head[k0].Pts, start) > limit)
            throw new FrameAccurateExportException(FrameAccurateExportError.NoRandomAccessPoint);
        // 录像丢失或损坏画面后，引用它的画面解不出来：改从起点之后第一个能解码的画面开始，都解不出来时即为复制起点。
        var headEnd = k1 >= 0 ? head[k1].Pts : end ?? head.Max(packet => packet.Pts);
        if (!startChecked && (k1 < 0 || copyDisplayStart != start) && MayLosePictures(context, head, k0, headEnd))
        {
            if (DecodablePictures(context, head, k0, start, headEnd, token) is not [var first, ..] || first > end)
                throw new FrameAccurateExportException(FrameAccurateExportError.FrameNotFound, start.ToString());
            if (first != start)
                return Plan(context, first, end, token, startChecked: true);
        }
        long? pairPts = k1 >= 0 && k1 + 1 < head.Count && head[k1 + 1].SecondField ? head[k1 + 1].Pts : null;
        if (k1 < 0 || end is { } bound && copyDisplayStart > bound)
        {
            // 起止之间没有可衔接的 IDR：从 k0 开始解码，整个选择范围重新编码。
            if (end is null && k1 < 0 && !reachedEof || Content(context, head, start, (end ?? head.Max(packet => packet.Pts)) + 1) > limit)
                throw new FrameAccurateExportException(FrameAccurateExportError.ReencodeTooLong);
            // 范围内有关键帧却不能衔接（开放 GOP 或非 IDR 关键帧）：不把跨 GOP 的范围整体重编码。
            // 逐行刷新的恢复点离起点太近（头段画面不够）时同样整体重编码，从预滚处解码即可。
            if (head.Skip(k0 + 1).Any(packet => packet.Key && !packet.Refresh && packet.Pts > start &&
                                                packet.Pts <= (end ?? long.MaxValue)))
                throw new FrameAccurateExportException(FrameAccurateExportError.NoRandomAccessPoint, "open GOP");
            return new SegmentPlan(start, end, EndExclusive(context, head, end), head[k0].Pts, null, 0, null, false, null, 0, 0, 0, start);
        }
        if (Content(context, head, start, copyDisplayStart) > limit)
            throw new FrameAccurateExportException(FrameAccurateExportError.ReencodeTooLong);
        var copyStart = head[k1].Pts;
        var refresh = head[k1].Refresh;
        // 头段不用 B 帧，DTS = PTS − Δ；Δ 取复制区首个显示时间与复制起点 IDR 解码时间之差，
        // 使头段最后一帧的 DTS 早于复制区首包。
        var headDelta = copyDisplayStart - head[k1].Dts;
        var decodeStart = copyDisplayStart == start ? copyStart : head[k0].Pts;
        var firstDts = copyDisplayStart == start ? head[k1].Dts : start - headDelta;
        if (end is not { } endPts)
            return new SegmentPlan(start, null, long.MaxValue, decodeStart, copyStart, copyDisplayStart, null, true, null,
                0, headDelta, 0, firstDts, head[k1].Dts)
            {
                DropLeading = dropLeading, CopyStartPairPts = pairPts, Refresh = refresh
            };

        // 终点：找到显示起点不晚于终点的最后一个可衔接 IDR；该 GOP 中保留的包若恰为解码顺序前缀，直接复制。
        var tailSeek = Math.Max(copyDisplayStart, endPts);
        List<VideoPacket> tail;
        int tailStartIndex, endIndex, k2;
        bool tailEof;
        long tailDisplayStart = 0;
        long? warmup = null;
        // 时间戳跳变时，定位到跳变之内仍会读到跳变之后，向前的步长须逐次加倍才能越过。
        var tailStep = context.Ticks(ScanMarginSeconds);
        while (true)
        {
            var rejected = RejectedCount(context);
            (tail, tailStartIndex, endIndex, tailEof) = ScanAround(context, tailSeek, endPts, token);
            k2 = -1;
            for (var i = endIndex; i >= tailStartIndex; i--)
                if (tail[i].Pts >= copyStart && SpliceAt(tail, i, tailEof) is { } splice && splice.GroupStart <= endPts &&
                    Usable(context, tail[i], token))
                {
                    (k2, tailDisplayStart) = (i, splice.GroupStart);
                    break;
                }
            if (k2 < 0 && RejectedCount(context) > rejected && tailSeek > copyStart)
            {
                tailSeek = Math.Max(copyStart, tail[tailStartIndex].Pts - tailStep);
                tailStep *= 2;
                continue;
            }
            if (k2 < 0)
                throw new FrameAccurateExportException(FrameAccurateExportError.NoRandomAccessPoint, "end");
            if (!tail[k2].Open || tail[k2].Pts == copyStart)
                break;
            // 开放 GOP 的尾段前导画面参考上一 GOP：找到复制区内的上一个随机访问点作为解码预热起点。
            var previous = k2 - 1;
            while (previous >= 0 && !(tail[previous].RandomAccess && Usable(context, tail[previous], token)))
                previous--;
            if (previous >= 0)
            {
                warmup = tail[previous].Pts;
                break;
            }
            if (tailSeek <= copyStart)
                throw new FrameAccurateExportException(FrameAccurateExportError.NoRandomAccessPoint, "end");
            tailSeek = Math.Max(copyStart, tail[tailStartIndex].Pts - tailStep);
            tailStep *= 2;
        }
        // 扫描停在随机访问点上，其前导画面还没有读到。head 可能恰好停在终点之后的这个点上，tail 则已读过终点之后的整个 GOP。
        var endExclusive = EndExclusive(context, tail, endPts);
        var next = k2 + 1;
        while (next < tail.Count && !tail[next].RandomAccess)
            next++;
        var kept = 0;
        // 第二场随所属画面一起保留。
        while (k2 + kept < next && (tail[k2 + kept].SecondField || tail[k2 + kept].Pts <= endPts))
            kept++;
        long? copyEnd = k2 + kept < tail.Count ? tail[k2 + kept].Pts : null;
        var prefix = copyEnd is not null || tailEof;
        for (var i = k2 + kept; i < tail.Count; i++)
            if (tail[i].Pts <= endPts)
                prefix = false;
        if (prefix)
            return new SegmentPlan(start, end, endExclusive, decodeStart, copyStart, copyDisplayStart, copyEnd,
                copyEnd is null, null, 0, headDelta, 0, firstDts, head[k1].Dts)
            {
                DropLeading = dropLeading, CopyStartPairPts = pairPts, Refresh = refresh
            };
        if (tail[k2].Pts == copyStart)
        {
            // 唯一可衔接的 IDR 所在 GOP 也需重编码时，没有可复制的完整区间，整个范围重新编码。
            if (Content(context, head, start, copyStart) + Content(context, tail, copyStart, endPts + 1) > limit)
                throw new FrameAccurateExportException(FrameAccurateExportError.ReencodeTooLong);
            return new SegmentPlan(start, end, endExclusive, head[k0].Pts, null, 0, null, false, null, 0, 0, 0, start);
        }
        // 从恢复点单独解码的画面不完整；逐行刷新码流只有 P 帧时复制区总能直接复制到终点，带重排序的码流不支持重编码尾段。
        if (tail[k2].Refresh)
            throw new FrameAccurateExportException(FrameAccurateExportError.NoRandomAccessPoint, "gradual refresh end");
        if (Content(context, tail, tailDisplayStart, endPts + 1) > limit)
            throw new FrameAccurateExportException(FrameAccurateExportError.ReencodeTooLong);
        var tailLoses = false;
        var tailDecode = warmup is { } warm ? tail.FindIndex(packet => packet.Pts == warm) : k2;
        if (MayLosePictures(context, tail, tailDecode, endPts))
        {
            var decodable = DecodablePictures(context, tail, tailDecode, tailDisplayStart, endPts, token).Count;
            tailLoses = decodable < tail.Count(packet => packet.Pts >= tailDisplayStart && packet.Pts <= endPts);
            // 随机访问点前后的画面不相连时，从它单独解码能得到更多画面，不预热。
            if (tailLoses && warmup is not null && DecodablePictures(context, tail, k2, tailDisplayStart, endPts, token).Count > decodable)
                warmup = null;
        }
        // 尾段首帧使用尾段 IDR 的原始 DTS，晚于复制区最后一个包。
        return new SegmentPlan(start, end, endExclusive, decodeStart, copyStart, copyDisplayStart, tail[k2].Pts, false,
            tail[k2].Pts, tailDisplayStart, headDelta, tailDisplayStart - tail[k2].Dts, firstDts, head[k1].Dts)
        {
            DropLeading = dropLeading, CopyStartPairPts = pairPts, TailWarmupPts = warmup, Refresh = refresh, TailLosesPictures = tailLoses
        };
    }

    /// <summary>
    /// HEVC 录像从 packets[from] 起解码到显示时间 last，可能有画面解不出来：显示时间有缺口（画面丢失），或有数据包标为损坏。
    /// HEVC 解码器不输出参考画面缺失的画面，其他编码照常输出。跨文件拼接由调用方核对起止画面，不作处理。
    /// </summary>
    private static bool MayLosePictures(SpliceContext context, List<VideoPacket> packets, int from, long last)
    {
        if (!context.Hevc || context.Joined || context.NativeJoin || context.PatchTarget is not null)
            return false;
        // 解复用器的损坏标记可能落在损坏画面的前一个包上。
        var end = packets.FindLastIndex(packet => packet.Pts <= last);
        for (var i = Math.Max(0, from - 1); i <= end; i++)
            if (packets[i].Corrupt)
                return true;
        var limit = FrameDuration(context) * 7 / 4;
        long? previous = null;
        foreach (var pts in packets.Skip(from).Select(packet => packet.Pts).Where(pts => pts >= packets[from].Pts && pts <= last).Order())
        {
            if (pts - previous > limit)
                return true;
            previous = pts;
        }
        return false;
    }

    /// <summary>从 packets[from] 起解码，返回显示时间在 [start, last] 内能解码的画面，按显示时间排列。</summary>
    private static List<long> DecodablePictures(SpliceContext context, List<VideoPacket> packets, int from, long start, long last,
        CancellationToken token)
    {
        var decoder = context.Decoder ?? throw new InvalidOperationException("Verification decoder is not ready.");
        // 前导画面在随机访问点之后解码，按解码顺序读到其中最后一个显示不晚于 last 的包。
        var remaining = packets.FindLastIndex(packet => packet.Pts <= last) - from + 1;
        var pictures = new List<long>();
        using var frame = new Frame();
        try
        {
            // TS 定位不精确，与导出时相同地向前预留余量，再按 PTS 找到解码起点。
            context.SeekVideo(packets[from].Pts - (context.Input.InputFormat?.Name == "mpegts" ? context.Ticks(1) : 0));
            var started = false;
            foreach (var packet in context.Input.ReadPackets())
            {
                token.ThrowIfCancellationRequested();
                if (packet.StreamIndex != context.Video->index || packet.Pts == FF.AV_NOPTS_VALUE ||
                    !started && packet.Pts != packets[from].Pts)
                    continue;
                started = true;
                Decode(packet);
                if (--remaining <= 0)
                    break;
            }
            Decode(null);
        }
        finally { FF.avcodec_flush_buffers(decoder); }
        pictures.Sort();
        return pictures;

        void Decode(Packet? packet)
        {
            FF.avcodec_send_packet(decoder, packet);
            while (FF.avcodec_receive_frame(decoder, frame) >= 0)
            {
                AVFrame* raw = frame;
                var pts = raw->pts != FF.AV_NOPTS_VALUE ? raw->pts : raw->best_effort_timestamp;
                if (pts >= start && pts <= last)
                    pictures.Add(pts);
                frame.Unref();
            }
        }
    }

    /// <summary>逐行刷新衔接时头段画面数的上限（H.264 参考帧数的上限），扫描时据此确认足够远的衔接点。</summary>
    private const int MaximumRefreshHeadFrames = 16;

    /// <summary>
    /// 以恢复点为复制起点时头段至少需要的画面数：H.264 为源 SPS 的参考帧数（滑动窗口中的画面全部由头段画面代替），
    /// MPEG-2 的 P 帧只参考上一个画面（场画面为上一帧的两个场）。参数集未知时取上限。
    /// </summary>
    private static int RefreshHeadFrames(SpliceContext context)
    {
        if (context.Mpeg2)
            return 1;
        var frames = VideoBitstream.OfType(context.OriginalParameterSets, false, 7)
            .Select(sps => H264RefreshSplice.ParseSps(sps)?.MaxNumRefFrames ?? MaximumRefreshHeadFrames)
            .DefaultIfEmpty(MaximumRefreshHeadFrames).Max();
        return Math.Clamp(frames, 1, MaximumRefreshHeadFrames);
    }

    /// <summary>显示时间在 [from, to) 内的画面数（场对算一个画面）。</summary>
    private static int Frames(List<VideoPacket> packets, long from, long to) =>
        packets.Count(packet => !packet.SecondField && packet.Pts >= from && packet.Pts < to);

    /// <summary>
    /// 逐行刷新码流的判断：从最早的起点之前一个预滚时长处读取一段视频包（至少覆盖一个预滚时长），
    /// 其中没有 I 帧或 IDR，却有恢复点（H.264 首个切片为 P 的关键包，MPEG-2 带序列头的 P 帧）。
    /// </summary>
    private static bool DetectGradualRefresh(SpliceContext context, long start, CancellationToken token)
    {
        var input = context.Input;
        AVFormatContext* raw = input;
        var video = context.Video;
        var discards = new AVDiscard[raw->nb_streams];
        for (var i = 0; i < raw->nb_streams; i++)
        {
            discards[i] = raw->streams[i]->discard;
            if (i != video->index)
                raw->streams[i]->discard = AVDiscard.AVDISCARD_ALL;
        }
        try
        {
            var preroll = context.Ticks(GradualRefreshPrerollSeconds);
            context.SeekVideo(start - preroll);
            var refresh = 0;
            var frames = 0L;
            foreach (var packet in input.ReadPackets())
            {
                token.ThrowIfCancellationRequested();
                AVPacket* p = packet;
                if (p->stream_index != video->index)
                    continue;
                var data = new ReadOnlySpan<byte>(p->data, p->size);
                var key = (p->flags & 1) != 0;
                if (context.Classify(data, key).RandomAccess)
                    return false;
                if ((context.Mpeg2 || key) &&
                    KeyFrameTypeReader.Read(data, video->codecpar->codec_id, context.LengthSize) == KeyFrameTypeReader.RecoveryPoint)
                    refresh++;
                if (++frames * FrameDuration(context) > 2 * preroll)
                    break;
            }
            return refresh > 0;
        }
        finally
        {
            for (var i = 0; i < discards.Length; i++)
                raw->streams[i]->discard = discards[i];
        }
    }

    /// <summary>逐行刷新衔接的 H.264 头段沿用的源参数集（首个可用的 PPS 及其 SPS）；不能沿用时说明原因。</summary>
    private static FrameAccurateVideoEncoder.H264RefreshTarget RefreshTarget(SpliceContext context)
    {
        var sequences = VideoBitstream.OfType(context.OriginalParameterSets, false, 7)
            .Select(set => H264RefreshSplice.ParseSps(set)).OfType<H264RefreshSplice.SequenceSyntax>().ToList();
        foreach (var set in VideoBitstream.OfType(context.OriginalParameterSets, false, 8))
        {
            if (H264RefreshSplice.ParsePps(set) is not { } pps || sequences.Find(sps => sps.Id == pps.SpsId) is not { } sps)
                continue;
            return H264RefreshSplice.Unsupported(sps, pps) is { } reason
                ? throw new FrameAccurateExportException(FrameAccurateExportError.Unsupported, reason, FrameAccurateSupport.GradualRefresh)
                : new FrameAccurateVideoEncoder.H264RefreshTarget(sps, pps);
        }
        throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, "parameter sets");
    }

    /// <summary>按扫描窗口（至少半秒）统计视频码率，记录各窗口中的最大值。</summary>
    private static void RecordBitrate(SpliceContext context, List<VideoPacket> packets)
    {
        if (packets.Count < 2)
            return;
        long first = long.MaxValue, last = long.MinValue, bytes = 0;
        foreach (var packet in packets)
        {
            first = Math.Min(first, packet.Pts);
            last = Math.Max(last, packet.Pts);
            bytes += packet.Size;
        }
        var seconds = (last - first) * (double)context.Video->time_base.num / context.Video->time_base.den;
        if (seconds >= 0.5)
            context.SourceBitrate = Math.Max(context.SourceBitrate, (long)(bytes * 8 / seconds));
    }

    // 关键帧模式与帧精确模式共用普通 I 帧改写及逐帧比对逻辑，不能仅凭 FFmpeg 的关键帧标志判断能否衔接。
    internal static bool VerifyIntraStart(FormatContext input, int videoIndex, long pts, CancellationToken token)
    {
        AVFormatContext* raw = input;
        var context = CreateSpliceContext(input, raw->streams[videoIndex]);
        using var decoder = OpenDecoder(context);
        context.Decoder = decoder;
        VideoBitstream.ReadParameterSets(new ReadOnlySpan<byte>(context.Video->codecpar->extradata,
            context.Video->codecpar->extradata_size), false, context.OriginalParameterSets);
        return VerifyIntraSplice(context, pts, token);
    }

    /// <summary>已验证不能作为衔接点的普通 I 帧。</summary>
    private static bool Rejected(SpliceContext context, VideoPacket packet) =>
        packet.Candidate && context.VerifiedSplices.TryGetValue(packet.Pts, out var usable) && !usable;

    private static int RejectedCount(SpliceContext context) => context.VerifiedSplices.Count(pair => !pair.Value);

    /// <summary>衔接点可用：IDR 与 MPEG-2 的 I 帧直接可用；H.264 普通 I 帧须通过验证（结果缓存）。</summary>
    private static bool Usable(SpliceContext context, VideoPacket packet, CancellationToken token)
    {
        if (!packet.Candidate)
            return true;
        if (!context.VerifiedSplices.TryGetValue(packet.Pts, out var usable))
            context.VerifiedSplices[packet.Pts] = usable = VerifyIntraSplice(context, packet.Pts, token);
        return usable;
    }

    /// <summary>
    /// 验证 H.264 普通 I 帧能否改写为 IDR 作为衔接点：
    /// I 帧（或 I 场对的第一场）为全 I 切片且作参考；该 GOP 内没有长期参考帧操作。
    /// 前导画面（解码在 I 后、显示在前）会被丢弃并重新编码；作参考的前导画面（B 帧金字塔）须紧跟 I 帧，
    /// 其后画面的编号与参考列表随之改写（见 <see cref="H264Splice.CopyRewriter.SkipLeading"/>）。
    /// 再从上一个关键帧连续解码原码流、与按复制时的方式改写后（I 帧改为 IDR、丢弃前导画面）单独解码，
    /// 逐帧比较 I 帧之后的画面，完全一致才说明它们不参考 I 帧之前的画面与被丢弃的前导画面。
    /// </summary>
    private static bool VerifyIntraSplice(SpliceContext context, long pts, CancellationToken token)
    {
        var input = context.Input;
        AVFormatContext* raw = input;
        var video = context.Video;
        var decoder = context.Decoder ?? throw new InvalidOperationException("Verification decoder is not ready.");
        var discards = new AVDiscard[raw->nb_streams];
        for (var i = 0; i < raw->nb_streams; i++)
        {
            discards[i] = raw->streams[i]->discard;
            if (i != video->index)
                raw->streams[i]->discard = AVDiscard.AVDISCARD_ALL;
        }
        var packets = new List<Packet>();
        try
        {
            var startTime = video->start_time == FF.AV_NOPTS_VALUE ? 0 : video->start_time;
            var limit = context.Ticks(MaxReencodeSeconds + ScanMarginSeconds);
            int splice = -1, end = -1;
            var endPts = long.MaxValue;
            var frame = FrameDuration(context);
            // 范围按读到的画面时长（包时长之和）计算，不按时间戳之差：信号中断时时间戳会跳过一段。
            for (var margin = context.Ticks(ScanMarginSeconds); ; margin *= 2)
            {
                DisposePackets(packets);
                var fromStart = pts - margin <= startTime;
                context.SeekVideo(fromStart ? startTime - context.Ticks(ScanMarginSeconds) : pts - margin);
                splice = end = -1;
                var keyBefore = false;
                long before = 0, after = 0;
                foreach (var packet in input.ReadPackets())
                {
                    token.ThrowIfCancellationRequested();
                    AVPacket* p = packet;
                    if (p->stream_index != video->index || p->pts == FF.AV_NOPTS_VALUE)
                        continue;
                    var key = (p->flags & 1) != 0;
                    var duration = p->duration > 0 ? p->duration : frame;
                    if (splice < 0)
                    {
                        before += duration;
                        if (p->pts == pts)
                            splice = packets.Count;
                        else if (key)
                        {
                            // 只保留 I 帧之前最近一个关键帧起的包，连续解码从这里开始。
                            DisposePackets(packets);
                            keyBefore = true;
                        }
                        else if (!keyBefore)
                            continue;
                    }
                    else if (key)
                    {
                        end = packets.Count;
                        endPts = p->pts;
                        break;
                    }
                    else if ((after += duration) > limit)
                        return false;
                    var copy = new Packet();
                    packets.Add(copy);
                    FFmpegException.Check(FF.av_packet_ref(copy, p));
                }
                if (splice < 0)
                    return false;
                if (keyBefore || fromStart)
                    break;
                if (before > limit)
                    return false;
            }
            if (end < 0)
                end = packets.Count;
            if (!CheckIntraSpliceSyntax(context, packets, splice, end))
                return false;
            // 连续解码与单独解码的 I 帧之后画面（显示不早于 I、早于下一关键帧）。
            // 场编码时两个场合成一帧，按解码输出的画面比较：数量相同、包含 I 帧画面、逐帧哈希一致。
            var continuous = DecodeHashes(decoder, packets, 0, end, pts, endPts, token);
            var standalone = DecodeRewritten(context, packets, splice, end, pts, endPts, token);
            return continuous is not null && standalone is not null && standalone.ContainsKey(pts) &&
                   standalone.Count == continuous.Count &&
                   standalone.All(pair => continuous.TryGetValue(pair.Key, out var hash) && hash == pair.Value);
        }
        finally
        {
            DisposePackets(packets);
            FF.avcodec_flush_buffers(decoder);
            for (var i = 0; i < discards.Length; i++)
                raw->streams[i]->discard = discards[i];
        }

        static void DisposePackets(List<Packet> list)
        {
            foreach (var packet in list)
                packet.Dispose();
            list.Clear();
        }
    }

    /// <summary>
    /// 按复制区的方式改写 I 帧及其后的包（I 帧改为 IDR、前导画面丢弃并重编号，首包前带原始参数集），
    /// 用单独的解码器从改写后的码流解码，返回显示时间在 [lower, upper) 内各画面的哈希。
    /// 改写不支持该码流结构（<see cref="InvalidDataException"/>）或解码出错时返回 null，即该 I 帧不能作为衔接点。
    /// </summary>
    private static Dictionary<long, ulong>? DecodeRewritten(SpliceContext context, List<Packet> packets, int splice, int end,
        long lower, long upper, CancellationToken token)
    {
        var rewriter = new H264Splice.CopyRewriter(context.CreateH264Sets());
        var rewritten = new List<Packet>();
        try
        {
            for (var i = splice; i < end; i++)
            {
                token.ThrowIfCancellationRequested();
                AVPacket* source = packets[i];
                var data = new ReadOnlySpan<byte>(source->data, source->size);
                try
                {
                    if (i > splice && source->pts < lower)
                    {
                        rewriter.SkipLeading(data, context.LengthSize);
                        continue;
                    }
                    var prefix = i == splice ? context.OriginalParameterSets : null;
                    var buffer = ArrayPool<byte>.Shared.Rent(H264Splice.CopyRewriter.OutputBound(data, context.LengthSize, prefix));
                    try
                    {
                        var length = rewriter.Rewrite(data, context.LengthSize, i == splice, 1, prefix, buffer);
                        var packet = new Packet();
                        rewritten.Add(packet);
                        AVPacket* target = packet;
                        FFmpegException.Check(FF.av_new_packet(target, length));
                        buffer.AsSpan(0, length).CopyTo(new Span<byte>(target->data, length));
                        target->pts = source->pts;
                        target->dts = source->dts;
                        target->duration = source->duration;
                        target->flags = source->flags;
                    }
                    finally { ArrayPool<byte>.Shared.Return(buffer); }
                }
                catch (InvalidDataException)
                {
                    // 改写不支持该结构（例如前导画面带影响保留画面的 MMCO）：结论是不能在此衔接，不是解码错误。
                    return null;
                }
            }
            // 改写后为 Annex B 且首包带参数集，用不带附加数据的解码器按带内参数集解码。
            using var decoder = new CodecContext(Codec.FindDecoderById(AVCodecID.AV_CODEC_ID_H264));
            decoder.PacketTimeBase = context.Video->time_base;
            decoder.ThreadCount = 0;
            // 沿用源流的重排序深度：新解码器从 IDR 开始时按 0 帧延迟输出，会丢掉 I 帧之后先解码、后显示的 B 帧。
            ((AVCodecContext*)decoder)->has_b_frames = context.Video->codecpar->video_delay;
            // 与对照解码器一致地裁剪（逐行刷新码流的导出解码器输出完整的编码画面），画面哈希才可比较。
            ((AVCodecContext*)decoder)->apply_cropping = ((AVCodecContext*)context.Decoder!)->apply_cropping;
            FFmpegException.Check(FF.avcodec_open2(decoder, FF.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_H264), null));
            return DecodeHashes(decoder, rewritten, 0, rewritten.Count, lower, upper, token);
        }
        finally
        {
            foreach (var packet in rewritten)
                packet.Dispose();
        }
    }

    /// <summary>检查 I 帧与其 GOP 的切片头是否允许改写为 IDR 衔接（见 <see cref="VerifyIntraSplice"/>）。</summary>
    private static bool CheckIntraSpliceSyntax(SpliceContext context, List<Packet> packets, int splice, int end)
    {
        var sets = context.CreateH264Sets();
        var mmco = new List<H264Splice.Mmco>();
        var rbsp = new byte[512];
        // I 帧是否底场（帧画面为 false）：两场同在一个包时，只要求其中的 I 场改写为 IDR。
        bool? spliceBottom = null;
        for (var i = 0; i < end; i++)
        {
            AVPacket* packet = packets[i];
            var data = new ReadOnlySpan<byte>(packet->data, packet->size);
            try
            {
                foreach (var range in VideoBitstream.EnumerateNals(data, context.LengthSize))
                {
                    var nal = data[range];
                    var type = nal[0] & 0x1F;
                    if (type is 7 or 8)
                        sets.Add(nal);
                    if (i < splice || type is not (1 or 5))
                        continue;
                    var header = nal[1..Math.Min(nal.Length, rbsp.Length)];
                    var length = H264Splice.Unescape(header, rbsp);
                    // 切片头超出读取范围时视为不支持（例如极长的加权预测表）。
                    if (!H264Splice.TryParseSlice(rbsp.AsSpan(0, length), nal[0], sets, mmco, out var slice) ||
                        mmco.Any(op => op.Op is not (1 or 5)))
                        return false;
                    if (i == splice && (spliceBottom ??= slice.Bottom) == slice.Bottom &&
                        (!slice.Intra || slice.NalRefIdc == 0 || slice.NalType != 1))
                        return false;
                }
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>从 from 起送入解码器，返回显示时间在 [lower, upper) 内各画面的哈希；解码出错返回 null。</summary>
    private static Dictionary<long, ulong>? DecodeHashes(CodecContext decoder, List<Packet> packets, int from, int end,
        long lower, long upper, CancellationToken token)
    {
        FF.avcodec_flush_buffers(decoder);
        var hashes = new Dictionary<long, ulong>();
        using var frame = new Frame();
        for (var i = from; i <= end; i++)
        {
            token.ThrowIfCancellationRequested();
            var result = FF.avcodec_send_packet(decoder, i < end ? packets[i] : null);
            if (result < 0 && result != FF.AVERROR_EAGAIN && result != FF.AVERROR_EOF)
                return null;
            while (FF.avcodec_receive_frame(decoder, frame) >= 0)
            {
                try
                {
                    AVFrame* raw = frame;
                    var pts = raw->pts != FF.AV_NOPTS_VALUE ? raw->pts : raw->best_effort_timestamp;
                    if (pts >= lower && pts < upper)
                        hashes[pts] = HashPicture(raw);
                }
                finally { frame.Unref(); }
            }
        }
        FF.avcodec_flush_buffers(decoder);
        return hashes;
    }

    /// <summary>画面内容的 64 位哈希（软件解码的平面 YUV：亮度与两个色度平面），只用于比较两次解码是否一致。</summary>
    private static ulong HashPicture(AVFrame* frame)
    {
        var hash = 14695981039346656037UL;
        var descriptor = FF.av_pix_fmt_desc_get((AVPixelFormat)frame->format);
        if (descriptor == null || descriptor->nb_components < 3 || (descriptor->flags & PixelFormatPlanar) == 0)
            throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, ((AVPixelFormat)frame->format).ToString());
        // 每个样本的字节数（8 位为 1，10 位为 2），色度平面按格式的水平/垂直二次采样缩小。
        var bytes = descriptor->comp[0u].step;
        for (var plane = 0; plane < 3; plane++)
        {
            var width = (plane == 0 ? frame->width : -(-frame->width >> descriptor->log2_chroma_w)) * bytes;
            var height = plane == 0 ? frame->height : -(-frame->height >> descriptor->log2_chroma_h);
            for (var y = 0; y < height; y++)
            {
                var row = new ReadOnlySpan<byte>(frame->data[(uint)plane] + (long)y * frame->linesize[(uint)plane], width);
                var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(row);
                foreach (var word in words)
                    hash = (hash ^ word) * 1099511628211UL;
                foreach (var value in row[(words.Length * 8)..])
                    hash = (hash ^ value) * 1099511628211UL;
            }
        }
        return hash;
    }

    /// <summary>
    /// Matroska 等容器定位后开头几个包可能没有 DTS：按后续已知 DTS 减去包时长回推，结尾缺失时按前一包顺推。
    /// </summary>
    private static void FillMissingDts(List<VideoPacket> packets, long frameDuration)
    {
        long Duration(VideoPacket packet) => packet.Duration > 0 ? packet.Duration : frameDuration;
        for (var i = packets.Count - 2; i >= 0; i--)
            if (packets[i].Dts == FF.AV_NOPTS_VALUE && packets[i + 1].Dts != FF.AV_NOPTS_VALUE)
                packets[i] = packets[i] with { Dts = packets[i + 1].Dts - Duration(packets[i]) };
        for (var i = 1; i < packets.Count; i++)
            if (packets[i].Dts == FF.AV_NOPTS_VALUE && packets[i - 1].Dts != FF.AV_NOPTS_VALUE)
                packets[i] = packets[i] with { Dts = packets[i - 1].Dts + Duration(packets[i - 1]) };
        if (packets.Any(packet => packet.Dts == FF.AV_NOPTS_VALUE))
            throw new FrameAccurateExportException(FrameAccurateExportError.NonMonotonicTimestamp, "dts");
    }

    private static long FrameDuration(SpliceContext context) => EstimateEnd(context, [], 0);

    /// <summary>
    /// 显示时间在 [from, to) 内的画面时长（画面数 × 帧时长）。录制中信号中断时时间戳会跳过一段，
    /// 跳变两侧的画面在码流中相邻，按时间戳相减会把中断的时长当作需要解码或重编码的内容。
    /// </summary>
    private static long Content(SpliceContext context, List<VideoPacket> packets, long from, long to) =>
        packets.Count(packet => !packet.SecondField && packet.Pts >= from && packet.Pts < to) * FrameDuration(context);

    /// <summary>终点画面的结束时间：显示顺序中下一帧的时间，没有后继画面时按时长推算；保留到文件末尾时为 long.MaxValue。</summary>
    private static long EndExclusive(SpliceContext context, List<VideoPacket> packets, long? end)
    {
        if (end is not { } pts)
            return long.MaxValue;
        var next = long.MaxValue;
        foreach (var packet in packets)
            if (!packet.SecondField && packet.Pts > pts && packet.Pts < next)
                next = packet.Pts;
        return next == long.MaxValue ? EstimateEnd(context, packets, pts) : next;
    }

    // 文件最后一帧没有后继画面时，使用包时长；缺失时按平均帧率推算。
    private static long EstimateEnd(SpliceContext context, List<VideoPacket> packets, long pts)
    {
        var index = packets.FindIndex(packet => packet.Pts == pts && !packet.SecondField);
        // 场对的终点取第二场的结束时间。
        if (index >= 0 && index + 1 < packets.Count && packets[index + 1].SecondField && packets[index + 1].Duration > 0)
            return packets[index + 1].Pts + packets[index + 1].Duration;
        if (index >= 0 && packets[index].Duration > 0 && (index + 1 >= packets.Count || !packets[index + 1].SecondField))
            return pts + packets[index].Duration;
        var rate = FrameAccurateVideoEncoder.FrameRate(context.Video);
        var timeBase = context.Video->time_base;
        return pts + Math.Max(1, (long)Math.Round((double)rate.den * timeBase.den / ((double)rate.num * timeBase.num)));
    }

    /// <summary>
    /// 随机访问点可作为衔接点时返回其 GOP 的最早显示时间。闭合 GOP 的前导画面（解码在后、显示在前）只参考本 GOP，
    /// 随随机访问点一起复制或解码；开放 GOP 另行标记。要求上一个随机访问点之后、本点之前的包显示都早于该时间；
    /// 读到下一个随机访问点或文件尾才能确认。
    /// </summary>
    private static Splice? SpliceAt(List<VideoPacket> packets, int index, bool reachedEof)
    {
        if (!packets[index].RandomAccess)
            return null;
        var display = packets[index].Pts;
        var confirmed = reachedEof;
        for (var i = index + 1; i < packets.Count; i++)
        {
            if (packets[i].RandomAccess)
            {
                confirmed = true;
                break;
            }
            display = Math.Min(display, packets[i].Pts);
        }
        if (!confirmed)
            return null;
        for (var i = index - 1; i >= 0 && !packets[i].RandomAccess; i--)
            if (packets[i].Pts >= display)
                return null;
        return new Splice(display, packets[index].Open, packets[index].Pts, packets[index].Refresh);
    }

    /// <summary>
    /// 显示顺序中紧邻 pts 之前的画面（场对取第一场），把“终点不含该帧”换算为包含的终点；pts 之前没有画面时报错。
    /// </summary>
    private long PreviousFramePts(SpliceContext context, long pts, CancellationToken token)
    {
        // FLV 在时间戳空档内定位会落到空档之后，读到的第一帧就是 pts：改从更早处读取。
        var start = context.Video->start_time == FF.AV_NOPTS_VALUE ? 0 : context.Video->start_time;
        for (var distance = 0L; ; distance = Math.Max(context.Ticks(ScanMarginSeconds), distance * 2))
        {
            var (packets, _, _, _) = ScanAround(context, pts - distance, pts, token);
            var previous = packets.Where(packet => !packet.SecondField && packet.Pts < pts)
                .Select(packet => packet.Pts).DefaultIfEmpty(long.MinValue).Max();
            if (previous != long.MinValue)
                return previous;
            if (!context.Input.IsFlv || pts - distance <= start)
                throw new FrameAccurateExportException(FrameAccurateExportError.FrameNotFound, pts.ToString());
        }
    }

    /// <summary>
    /// 从目标之前定位读取视频包元数据，直到目标之后出现已确认闭合的 IDR、文件结束或超过重编码上限。
    /// 返回列表、首个 IDR 的位置、目标帧位置。confirmAfter 为衔接点须晚于的时间（默认为目标本身）。
    /// </summary>
    private (List<VideoPacket> Packets, int FirstIdr, int TargetIndex, bool ReachedEof) ScanAround(
        SpliceContext context, long seekTarget, long target, CancellationToken token, long? confirmAfter = null)
    {
        var input = context.Input;
        AVFormatContext* raw = input;
        var video = context.Video;
        var margin = context.Ticks(ScanMarginSeconds);
        var limit = context.Ticks(MaxReencodeSeconds + ScanMarginSeconds);
        var discards = new AVDiscard[raw->nb_streams];
        for (var i = 0; i < raw->nb_streams; i++)
        {
            discards[i] = raw->streams[i]->discard;
            if (i != video->index)
                raw->streams[i]->discard = AVDiscard.AVDISCARD_ALL;
        }
        try
        {
            var startTime = video->start_time == FF.AV_NOPTS_VALUE ? 0 : video->start_time;
            var frame = FrameDuration(context);
            // 向前定位的余量按时间戳逐次加倍；信号中断时目标之前的时间戳有跳变，余量落在中断内时定位会停在中断之后，
            // 因此以实际读到的目标前画面时长（而不是余量本身）判断是否已超出范围。
            for (; ; margin *= 2)
            {
                var seek = seekTarget - margin;
                var fromStart = seek <= startTime;
                // 带 B 帧的 TS 在首帧附近定位可能越过首个 GOP，从开头读取时再向前预留。
                context.SeekVideo(fromStart ? startTime - context.Ticks(ScanMarginSeconds) : seek);
                var packets = new List<VideoPacket>();
                var reachedEof = true;
                var firstIdr = -1;
                var after = 0;
                H264Splice.PictureInfo? firstField = null;
                long sourcePosition = -1;
                foreach (var packet in input.ReadPackets())
                {
                    token.ThrowIfCancellationRequested();
                    AVPacket* p = packet;
                    if (p->stream_index != video->index)
                        continue;
                    // 同一 PES 的后续访问单元沿用首包位置，与原包导出时的位置登记一致。
                    if (input.RecoveredHevcPesPosition is { } picturePosition)
                        sourcePosition = picturePosition;
                    else if (p->pos >= 0)
                        sourcePosition = p->pos;
                    if (p->pts == FF.AV_NOPTS_VALUE)
                        continue;
                    if (context.Joined)
                        ValidateJoinedVideoPacket(context, p);
                    var data = new ReadOnlySpan<byte>(p->data, p->size);
                    var (idr, open, candidate, refresh) = context.Classify(data, (p->flags & 1) != 0);
                    if (refresh && context.Mpeg2)
                        context.Mpeg2Sequence ??= VideoBitstream.ReadMpeg2Sequence(data);
                    if (idr)
                    {
                        // 记录带内参数集；广播 TS 通常只在码流中携带 SPS/PPS。
                        if (context.Nal && !context.Joined)
                            foreach (var range in VideoBitstream.SplitNals(data, context.LengthSize))
                                VideoBitstream.RecordParameterSet(data[range], context.Hevc, context.OriginalParameterSets);
                        if (firstIdr < 0)
                            firstIdr = packets.Count;
                    }
                    var secondField = false;
                    if (context.Nal && !context.Hevc &&
                        H264Splice.ReadPicture(data, context.LengthSize, context.H264Sets, context.Scratch) is { } picture)
                        secondField = H264Splice.IsSecondField(picture, ref firstField);
                    packets.Add(new VideoPacket(p->pts, p->dts, p->duration, idr, (p->flags & 1) != 0, open, candidate,
                        secondField, p->size, refresh, sourcePosition, (p->flags & ffmpeg.AV_PKT_FLAG_CORRUPT) != 0));
                    if (!secondField && p->pts > target)
                        after++;
                    if (p->pts > target && Confirmed(context, packets, confirmAfter ?? target) || after * frame > limit)
                    {
                        reachedEof = false;
                        break;
                    }
                }
                FillMissingDts(packets, FrameDuration(context));
                if (input.InputFormat?.Name == "mpegts")
                    for (var i = 0; i < packets.Count; i++)
                    {
                        var packet = packets[i];
                        context.MaxDtsAfterPts = Math.Max(context.MaxDtsAfterPts, packet.Dts - packet.Pts);
                        if (context.DtsCorrection > 0)
                            packets[i] = packet with { Dts = packet.Dts - context.DtsCorrection };
                    }
                RecordBitrate(context, packets);
                var targetIndex = packets.FindIndex(packet => packet.Pts == target);
                if (targetIndex >= 0 && firstIdr >= 0 && firstIdr <= targetIndex &&
                    packets.Take(targetIndex + 1).Any(packet => packet.RandomAccess && !Rejected(context, packet) &&
                        (!packet.Open || packet.Pts <= target)))
                {
                    if (context.OriginalParameterSets.Count == 0 && context.Nal)
                        VideoBitstream.ReadParameterSets(new ReadOnlySpan<byte>(video->codecpar->extradata,
                            video->codecpar->extradata_size), context.Hevc, context.OriginalParameterSets,
                            keepLatestById: context.Hevc);
                    return (packets, firstIdr, targetIndex, reachedEof);
                }
                // 未找到目标帧时，若已从文件开头读取且目标不在其中，说明所选画面不是该流的帧。
                if (fromStart)
                {
                    if (targetIndex < 0)
                        throw new FrameAccurateExportException(FrameAccurateExportError.FrameNotFound, target.ToString());
                    throw new FrameAccurateExportException(FrameAccurateExportError.NoRandomAccessPoint);
                }
                if (Content(context, packets, long.MinValue, target) > 2 * limit)
                    throw new FrameAccurateExportException(FrameAccurateExportError.NoRandomAccessPoint);
            }
        }
        finally
        {
            // 读取中可能新增 EPG 等轨道；只恢复本轮实际修改过的轨道。
            for (var i = 0; i < discards.Length; i++)
                raw->streams[i]->discard = discards[i];
        }
    }

    // 目标之后已有闭合 IDR，并且读到了它之后的下一个 IDR（用于确认闭合）。验证不合格的普通 I 帧仍分隔 GOP，但不作为终点。
    private static bool Confirmed(SpliceContext context, List<VideoPacket> packets, long target)
    {
        if (!packets[^1].RandomAccess)
            return false;
        for (var i = packets.Count - 2; i >= 0; i--)
            if (packets[i].RandomAccess && !Rejected(context, packets[i]))
                return SpliceAt(packets, i, false)?.CopyDisplayStart > target;
        return false;
    }

    // ---------------- 输出 ----------------

    /// <summary>
    /// 解码输出与编码之间的小重排序缓冲。正常码流的解码输出已按显示时间排列；接收中断后参考关系与 POC 不再连续，
    /// 解码器可能把中断前最后的画面晚于中断后的画面输出。按 PTS 暂存最多 Depth 帧再送入编码器，
    /// 编码顺序与显示时间一致，与播放器按时间戳显示的画面相同；更晚到达的画面按时间戳错误报出。
    /// </summary>
    private sealed class ReorderedFrames : IDisposable
    {
        internal const int Depth = 4;
        private readonly SortedList<long, Frame> frames = [];
        public int Count => frames.Count;
        public bool Contains(long pts) => frames.ContainsKey(pts);
        public void Add(long pts, Frame frame) => frames.Add(pts, frame.CloneReference());

        /// <summary>
        /// 从 first 起到下一个隔行画面之前，首个带重复标记的画面的软下拉方式：软下拉的首个画面不一定重复，
        /// 由后续已解码的画面判断。
        /// </summary>
        public Mpeg2Pulldown UpcomingPulldown(AVFrame* first)
        {
            var pulldown = FrameAccurateVideoEncoder.PulldownOf(first);
            if (pulldown != Mpeg2Pulldown.None || FieldOrder(first) != AVFieldOrder.AV_FIELD_PROGRESSIVE)
                return pulldown;
            foreach (var frame in frames.Values)
            {
                pulldown = FrameAccurateVideoEncoder.PulldownOf(frame);
                if (pulldown != Mpeg2Pulldown.None || FieldOrder(frame) != AVFieldOrder.AV_FIELD_PROGRESSIVE)
                    return pulldown;
            }
            return Mpeg2Pulldown.None;
        }

        public (long Pts, Frame Frame) TakeFirst()
        {
            var first = (frames.Keys[0], frames.Values[0]);
            frames.RemoveAt(0);
            return first;
        }

        public void Clear()
        {
            foreach (var frame in frames.Values)
                frame.Dispose();
            frames.Clear();
        }

        public void Dispose() => Clear();
    }

    private sealed class StreamMap(int[] output, int videoOutput)
    {
        public int[] Output { get; } = output;
        public int VideoOutput { get; } = videoOutput;
    }

    /// <summary>
    /// mpegts 复用器的 m2ts 模式以 0x0100 作 PMT PID（不受 mpegts_pmt_start_pid 影响），轨道 PID 与 PMT 相同时拒绝写文件头；
    /// 它还总在 0x0011 上写 SDT，与使用这个 PID 的轨道混在一起。
    /// 使用这两个 PID 的轨道按蓝光的分配方式改用新的 PID：视频从 0x1011、音频从 0x1100、其他从 0x1200 起，
    /// 到 0x1FFE 后从 0x0020 继续，跳过输出轨道、源中所有轨道（包括未选和排除的）、源节目表与 PCR 用到的 PID，
    /// 以及 <paramref name="excludedSourcePids"/>（包括源中没有的）；后续按源 PID 排除轨道时不会误中。
    /// 其余轨道保留原 PID；找不到可用 PID 时导出失败。
    /// </summary>
    private static void MoveOffTablePids(AVFormatContext* output, AVFormatContext* input,
        IReadOnlyCollection<int> excludedSourcePids, int pmtPid)
    {
        const int firstPid = 0x0020, lastPid = 0x1FFE;
        var used = new HashSet<int>(excludedSourcePids) { pmtPid };
        for (var i = 0; i < output->nb_streams; i++)
            used.Add(output->streams[i]->id);
        for (var i = 0; i < input->nb_streams; i++)
            used.Add(input->streams[i]->id);
        for (var i = 0; i < input->nb_programs; i++)
        {
            used.Add(input->programs[i]->pmt_pid);
            used.Add(input->programs[i]->pcr_pid);
        }
        for (var i = 0; i < output->nb_streams; i++)
        {
            var stream = output->streams[i];
            if (stream->id != pmtPid && stream->id != SdtPid)
                continue;
            var start = stream->codecpar->codec_type switch
            {
                AVMediaType.AVMEDIA_TYPE_VIDEO => 0x1011,
                AVMediaType.AVMEDIA_TYPE_AUDIO => 0x1100,
                _ => 0x1200
            };
            var pid = Enumerable.Range(start, lastPid - start + 1).Concat(Enumerable.Range(firstPid, start - firstPid))
                .Where(candidate => !used.Contains(candidate)).Select(candidate => (int?)candidate).FirstOrDefault()
                ?? throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream,
                    $"no free PID for the track on 0x{stream->id:X4}");
            used.Add(pid);
            stream->id = pid;
        }
    }

    private static StreamMap CreateStreams(AVFormatContext* output, FormatContext input, FrameAccurateExportSettings settings,
        IReadOnlyDictionary<int, string>? transportLanguages, SpliceContext context, bool nativeOnly)
    {
        AVFormatContext* raw = input;
        var audioDonors = context.AudioDonors;
        // 首段可以是补片。普通封装的样本描述使用主体参数，语言、标志及轨道顺序仍取首段。
        if (!nativeOnly && context.PatchTarget is not null)
            context = context.PatchTarget;
        var map = Enumerable.Repeat(-1, checked((int)raw->nb_streams)).ToArray();
        var videoOutput = -1;
        FFmpegException.Check(FF.av_dict_copy(&output->metadata, raw->metadata, 0));
        foreach (var index in settings.StreamIndices)
        {
            var source = index == settings.VideoIndex ? context.Video : raw->streams[index];
            if (audioDonors.TryGetValue(index, out var donor))
                source = donor;
            var type = source->codecpar->codec_type;
            var cover = CoverArt.Is(source);
            var supported = type switch
            {
                AVMediaType.AVMEDIA_TYPE_VIDEO => index == settings.VideoIndex || cover && CoverArt.Supports(settings.Container, source->codecpar->codec_id),
                AVMediaType.AVMEDIA_TYPE_AUDIO => true,
                AVMediaType.AVMEDIA_TYPE_SUBTITLE => IsTextSubtitle(source->codecpar->codec_id) ||
                    settings.Container is "ts" or "m2ts" && source->codecpar->codec_id is
                        AVCodecID.AV_CODEC_ID_DVB_SUBTITLE or AVCodecID.AV_CODEC_ID_DVB_TELETEXT ||
                    IsBitmapSubtitle(settings.Disc, settings.Container, source->codecpar->codec_id),
                AVMediaType.AVMEDIA_TYPE_ATTACHMENT => settings.Container == "mkv",
                _ => false
            };
            // MP4、MKV 等来源写入 TS 时，按封装导出的规则检查轨道有没有对应的 TS 流类型。
            if (settings.Container == "ts" && settings.Disc is null && input.InputFormat?.Name != "mpegts")
                supported = supported && RemuxExportService.CanCopyTrack("ts", source);
            // mpegts 复用器不提供编码查询，由写文件头时校验。
            if (!supported || !cover && type != AVMediaType.AVMEDIA_TYPE_ATTACHMENT && settings.Container is not ("ts" or "m2ts") &&
                FF.avformat_query_codec(output->oformat, source->codecpar->codec_id, 0) <= 0 &&
                !RemuxExportService.SupportsNativeDiscTrack(settings.Container, source->codecpar->codec_id))
                throw new FrameAccurateExportException(FrameAccurateExportError.UnsupportedTrack,
                    $"#{index}: {input.Streams[index].Codecpar?.CodecName}");
            var stream = FF.avformat_new_stream(output, null);
            if (stream == null)
                throw new OutOfMemoryException();
            FFmpegException.Check(FF.avcodec_parameters_copy(stream->codecpar, source->codecpar));
            // HEVC 的标记取决于参数集，在下面生成附加数据之后选择。
            stream->codecpar->codec_tag = source->codecpar->codec_id == AVCodecID.AV_CODEC_ID_HEVC
                ? 0 : RemuxCodecTag.Select(settings.Container, source->codecpar, output->oformat);
            RemuxCodecTag.FillChannelLayout(stream->codecpar);
            if (settings.Container == "mkv" && context.Joined)
                RemuxExportService.RemoveCopiedMatroskaAudioPriming(stream->codecpar);
            // SMPTE 302M 固定为 48 kHz；AES3 头与 PES 长度不符时探测得不到采样率，复用器写文件头会拒绝。
            // 输出 TS 时，来源中找不到数据的音轨同样如此；TS 不记录采样率，这里的数值不会写进输出。
            if (stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO && stream->codecpar->sample_rate <= 0 &&
                (stream->codecpar->codec_id == AVCodecID.AV_CODEC_ID_S302M || settings.Container is "ts" or "m2ts"))
                stream->codecpar->sample_rate = 48000;
            stream->time_base = nativeOnly ? new AVRational { num = 1, den = 90_000 } : source->time_base;
            stream->avg_frame_rate = source->avg_frame_rate;
            stream->sample_aspect_ratio = source->sample_aspect_ratio;
            stream->disposition = raw->streams[index]->disposition;
            // TS 输出沿用原始 PID，便于与源节目对照；MP4、MKV 的轨道编号不是 PID，由封装器分配。
            if (settings.Container is "ts" or "m2ts" && (settings.Disc is not null || input.InputFormat?.Name == "mpegts") &&
                source->id is > 0x0F and < 0x1FFF)
                stream->id = source->id;
            RemuxExportService.CopyTrackMetadata(stream, raw->streams[index]);
            RemuxExportService.SetTrackLanguage(stream, settings.AudioLanguages, index, settings.Container);
            RemuxExportService.SetTrackLanguage(stream, transportLanguages, source->id, settings.Container);
            if (cover)
                CoverArt.Configure(settings.Container, stream, source);
            map[index] = stream->index;
            if (index == settings.VideoIndex)
                videoOutput = stream->index;
            // MPEG-2 保留原始序列头作为附加数据；重编码段的序列头随其首个 I 帧在码流中输出。
            // AV1 保留原始 av1C；重编码段的序列头在其关键帧的时间单元中。VP9 保留原始 vpcC，每个关键帧自带完整帧头。
            if (index == settings.VideoIndex && context.Nal)
            {
                // 视频统一以 Annex B 写入。H.264 附加数据同时包含原始与重编码参数集，MP4/MKV 由封装器生成
                // 含多组参数集的 avcC。HEVC 的重编码参数集与原始参数集编号相同：MP4（hvc1，封装器从样本中去掉参数集）
                // 把重编码参数集改号后与原始参数集放进同一个 hvcC；TS/MKV 附加数据只有原始参数集，
                // 每个衔接 IDR 前带内重发各自的参数集。
                var parameterSets = new List<byte[]>(context.OriginalParameterSets);
                var encoded = context.Hevc ? context.HevcRenumbering?.ParameterSets ?? [] : context.EncodedParameterSets;
                foreach (var set in encoded)
                    VideoBitstream.AddParameterSet(set, context.Hevc, parameterSets);
                // hvcC 可以单独承载母版显示、内容亮度等 SEI。重建参数集时一并保留，否则复制区可能丢失 HDR10 信息。
                if (context.Hevc && !nativeOnly)
                {
                    var parameters = source->codecpar;
                    VideoBitstream.ReadParameterSets(new ReadOnlySpan<byte>(parameters->extradata, parameters->extradata_size),
                        true, [], configurationSei: parameterSets);
                }
                HevcMp4PacketConverter.SetExtradata(stream->codecpar, VideoBitstream.ToAnnexB([], 0, context.Hevc, parameterSets));
                // 杜比视界为 dvh1（参数集同样只在样本描述中），其余 HEVC 为 hvc1。
                if (context.Hevc && RemuxContainers.IsMp4Family(settings.Container))
                    stream->codecpar->codec_tag = RemuxCodecTag.Select("mp4", stream->codecpar);
            }
        }
        if (videoOutput < 0)
            throw new FrameAccurateExportException(FrameAccurateExportError.InvalidRequest);
        return new StreamMap(map, videoOutput);
    }

    /// <summary>写文件头失败的说明：步骤名加复用器的错误日志（去掉日志行的 [组件 @ 地址] 前缀）。</summary>
    internal static string WriteHeaderFailure(string logs)
    {
        var reasons = logs.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => System.Text.RegularExpressions.Regex.Replace(line, @"^(\[[^\]]*\]\s*)+", ""))
            .Where(line => line.Length > 0)
            .Distinct();
        var reason = string.Join("; ", reasons);
        return reason.Length == 0 ? "Writing the output header failed:" : $"Writing the output header failed ({reason}):";
    }

    private static void WriteAttachedPictures(AVFormatContext* output, FormatContext input, FrameAccurateExportSettings settings,
        StreamMap map)
    {
        foreach (var index in settings.StreamIndices)
        {
            AVStream* stream = input.Streams[index];
            if (CoverArt.Is(stream) && stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO)
                CoverArt.Write(settings.Container, output, map.Output[index], stream);
        }
    }

    /// <summary>
    /// 能写出的位图字幕：光盘的 DVD 字幕写入 VOB 与 MKV，蓝光 PGS 写入 M2TS 与 MKV；MKV 等文件的 PGS、DVD 与 DVB 字幕写入 MKV，
    /// DVB 字幕另可写入 TS，M2TS 文件的 PGS 可写入 M2TS。
    /// PGS 的显示集合会复用之前的对象，片段起点补写当时的显示状态，见 <see cref="ReadPgsStart"/>。
    /// DVD 字幕每个包是完整的位图与显示时间：光盘按包复制（起点之前开始显示的不输出），文件来源裁剪到选择范围。
    /// </summary>
    internal static bool IsBitmapSubtitle(DiscInput? disc, string container, AVCodecID codec) => disc?.Kind switch
    {
        DiscKind.Dvd => codec == AVCodecID.AV_CODEC_ID_DVD_SUBTITLE && container is "vob" or "mkv",
        DiscKind.BluRay => codec == AVCodecID.AV_CODEC_ID_HDMV_PGS_SUBTITLE && container is "m2ts" or "mkv",
        _ => container == "mkv" && codec is AVCodecID.AV_CODEC_ID_HDMV_PGS_SUBTITLE or AVCodecID.AV_CODEC_ID_DVD_SUBTITLE or
            AVCodecID.AV_CODEC_ID_DVB_SUBTITLE || container == "m2ts" && codec == AVCodecID.AV_CODEC_ID_HDMV_PGS_SUBTITLE
    };

    /// <summary>
    /// 片段起点的 PGS 显示状态：从起点前 <see cref="SubtitleReadDefaults.LookbackSeconds"/> 秒读到起点，
    /// 重建当时显示的完整显示集合（不解码图形）。回看范围内没有完整状态（没有找到这段字幕的起点）时，
    /// 视为起点处没有字幕，不补写；之后的显示集合照常复制。<paramref name="keepsDamage"/> 时遇到损坏的显示集合不报错，
    /// 从其后下一个完整状态重新开始。
    /// </summary>
    private Dictionary<int, (PgsSubtitleState State, byte[] Start)> ReadPgsStart(SpliceContext context,
        IEnumerable<int> streams, long startPts, bool keepsDamage, CancellationToken token)
    {
        var input = context.Input;
        AVFormatContext* raw = input;
        var video = context.Video;
        var indices = streams.Where(index => raw->streams[index]->codecpar->codec_id == AVCodecID.AV_CODEC_ID_HDMV_PGS_SUBTITLE)
            .ToArray();
        var result = new Dictionary<int, (PgsSubtitleState, byte[])>();
        if (indices.Length == 0)
            return result;
        using var notice = SubtitleLookbackNotice.Begin(SubtitleLookback);
        var states = indices.ToDictionary(index => index, _ => new PgsSubtitleState());
        var origin = video->start_time == FF.AV_NOPTS_VALUE ? 0 : video->start_time;
        var from = startPts - context.Ticks(SubtitleReadDefaults.LookbackSeconds);
        var fromBeginning = from <= origin;
        var discards = new AVDiscard[raw->nb_streams];
        for (var i = 0; i < raw->nb_streams; i++)
        {
            discards[i] = raw->streams[i]->discard;
            if (i != video->index && !states.ContainsKey(i))
                raw->streams[i]->discard = AVDiscard.AVDISCARD_ALL;
        }
        try
        {
            input.SeekFrame(Math.Max(origin, from), video->index);
            var remaining = indices.ToHashSet();
            var stop = startPts + context.Ticks(2);
            foreach (var packet in input.ReadPackets())
            {
                token.ThrowIfCancellationRequested();
                AVPacket* data = packet;
                if (data->pts == FF.AV_NOPTS_VALUE)
                    continue;
                if (data->stream_index == video->index)
                {
                    // 起点之后一段时间都没有字幕包：其余轨道的状态已经完整读到。
                    if (data->pts > stop)
                        break;
                    continue;
                }
                if (!remaining.Contains(data->stream_index))
                    continue;
                // 显示集合按 PCS 的显示时间取舍（光盘按段分包，PCS 之后的段时间更早），与复制时一致：
                // 起点之后开始的集合不计入起点状态，起点之前开始的集合即使后面的段较晚也读入。
                if (CompareTime(data->pts, raw->streams[data->stream_index]->time_base, startPts, video->time_base) >= 0 &&
                    RemuxExportService.StartsPgsDisplaySet(new ReadOnlySpan<byte>(data->data, data->size)))
                {
                    remaining.Remove(data->stream_index);
                    if (remaining.Count == 0)
                        break;
                    continue;
                }
                try { states[data->stream_index].Read(new ReadOnlySpan<byte>(data->data, data->size)); }
                catch (RemuxExportException) when (keepsDamage) { states[data->stream_index] = new PgsSubtitleState(); }
            }
        }
        catch (RemuxExportException exception)
        {
            throw new FrameAccurateExportException(FrameAccurateExportError.UnsupportedTrack, exception.Message);
        }
        finally
        {
            for (var i = 0; i < discards.Length; i++)
                raw->streams[i]->discard = discards[i];
        }
        foreach (var (index, state) in states)
        {
            byte[]? epoch = null;
            try { epoch = state.CreateEpoch(fromBeginning && !keepsDamage); }
            catch (RemuxExportException) when (keepsDamage) { }
            result[index] = (state, epoch ?? []);
        }
        return result;
    }

    internal static bool IsTextSubtitle(AVCodecID codec) => codec is AVCodecID.AV_CODEC_ID_MOV_TEXT or
        AVCodecID.AV_CODEC_ID_ASS or AVCodecID.AV_CODEC_ID_SSA or AVCodecID.AV_CODEC_ID_SUBRIP or
        AVCodecID.AV_CODEC_ID_TEXT or AVCodecID.AV_CODEC_ID_WEBVTT;

    /// <summary>负责时间戳映射、拼接点 DTS 单调与写包；所有片段共用一个实例。</summary>
    private sealed class SpliceWriter(AVFormatContext* output, StreamMap initialMap, bool annexBParameterSets,
        SpliceContext initialContext, bool joined, DiscTimeline? discTimeline, string container) : IDisposable
    {
        private readonly H264FieldPairWriter packets = new(output, container);
        private readonly long[] lastDts = Enumerable.Repeat(FF.AV_NOPTS_VALUE, (int)output->nb_streams).ToArray();
        private readonly bool[] segmentTrackStarted = new bool[output->nb_streams];
        private readonly Dictionary<int, (long End, long Shift)> repairedAudio = initialContext.AudioDonors.Keys
            .ToDictionary(index => initialMap.Output[index], _ => (long.MinValue, 0L));
        private readonly bool[] timestampWarningReported = new bool[output->nb_streams];
        private readonly long[] assOrders = new long[output->nb_streams];
        /// <summary>各 DVB 字幕轨（输出轨道）在上一片段结束时的显示状态。</summary>
        public Dictionary<int, DvbSubtitleState> DvbStates { get; } = [];
        private readonly Packet scratch = new();
        public long Bytes { get; private set; }
        public bool TimestampsCorrected => timestampWarningReported.Any(corrected => corrected);
        /// <summary>TS → TS 按源传输包写出时的输出；为 null 时经封装器写出。</summary>
        public FrameAccurateTsOutput? Ts { get; init; }
        /// <summary>其他来源写成 TS 时的封装器；为 null 时使用 ffmpeg 复用器。</summary>
        public TransportStreamMuxer? Muxer { get; init; }
        public Func<int, long, long, bool>? KeepNativeAudio { get; init; }
        public Action<long, long>? SegmentStarting { get; init; }
        public AVFormatContext* Output => output;
        public StreamMap Map { get; private set; } = initialMap;
        public bool InBandParameterSets => annexBParameterSets;
        private SpliceContext context = initialContext;
        // 单源沿用视频时基；不同来源的片段在公共时间轴上累积时长。
        public long Offset { get; private set; }
        private long sourceStart;
        private long segmentLength;
        private AVRational TimelineTimeBase => joined ? JoinedTimelineTimeBase : context.Video->time_base;
        private long spliceFirstDts = FF.AV_NOPTS_VALUE;
        private long splicePreviousDts = FF.AV_NOPTS_VALUE;
        private bool lastVideoWasCopy;
        private DiscSegment? lastVideoPlayItem;
        private bool splicePrerollFinished;
        // H.264 复制区从普通 I 帧开始时的改写状态（改为 IDR、frame_num 重编号），每个片段重新开始。
        private H264Splice.CopyRewriter? h264Rewriter;
        // 改写出的 IDR 在 1、2 间交替，与 x264 首个 IDR（0）及相邻的改写 IDR 都不同。
        private int idrPicId = 2;
        // H.264 复制区从逐行刷新的恢复点开始时的重编号状态（接续头段的编号），每个片段重新开始。
        private H264RefreshSplice.CopyRenumberer? h264Renumberer;

        public long LastVideoDts => lastDts[Map.VideoOutput];
        public bool RepairsAudio(int outputIndex) => repairedAudio.ContainsKey(outputIndex);

        public void UseSource(SpliceContext source, StreamMap map)
        {
            context = source;
            Map = map;
        }

        public void BeginSegment(long start, long firstSourceDts)
        {
            sourceStart = start;
            // 按传输包写出的第一个片段保持原始时间戳。
            Offset = Ts is not null && LastVideoDts == FF.AV_NOPTS_VALUE ? start : Offset + segmentLength;
            Array.Clear(segmentTrackStarted);
            var timeBase = output->streams[Map.VideoOutput]->time_base;
            var sourceTimeBase = context.Video->time_base;
            spliceFirstDts = joined ? MapTime(firstSourceDts, sourceTimeBase, Map.VideoOutput)
                : Rescale(firstSourceDts - start + Offset, sourceTimeBase, timeBase);
            splicePreviousDts = LastVideoDts;
            lastVideoWasCopy = false;
            lastVideoPlayItem = null;
            splicePrerollFinished = false;
            h264Rewriter = null;
            h264Renumberer = null;
        }

        public void EndSegment(long length)
        {
            packets.Flush();
            segmentLength = joined ? Rescale(length, context.Video->time_base, TimelineTimeBase) : length;
        }

        public long MapTime(long value, AVRational from, int outputIndex)
        {
            var target = output->streams[outputIndex]->time_base;
            var source = context.Video->time_base;
            if (!joined)
                return Rescale(value, from, target) - Rescale(sourceStart - Offset, source, target);
            var relative = from.num == source.num && from.den == source.den
                ? Rescale(value - sourceStart, from, TimelineTimeBase)
                : Rescale(value, from, TimelineTimeBase) - Rescale(sourceStart, source, TimelineTimeBase);
            return Rescale(Offset + relative, TimelineTimeBase, target);
        }

        private void Mux(AVPacket* packet)
        {
            Bytes += packet->size;
            if (Muxer is null)
            {
                packets.Write(packet);
                return;
            }
            try { Muxer.Write(packet); }
            catch (InvalidDataException exception)
            {
                throw new FrameAccurateExportException(FrameAccurateExportError.UnsupportedTrack, exception.Message);
            }
        }

        public void WriteVideo(AVPacket* packet, long sourcePts, long sourceDts, long sourceDuration,
            TsVideoPiece kind = TsVideoPiece.Source)
        {
            var index = Map.VideoOutput;
            var sourcePosition = packet->pos;
            var timeBase = output->streams[index]->time_base;
            var source = context.Video->time_base;
            packet->stream_index = index;
            packet->pts = MapTime(sourcePts, source, index);
            packet->dts = MapTime(sourceDts, source, index);
            packet->duration = Rescale(sourceDuration, source, timeBase);
            packet->pos = -1;
            var splice = Rescale(Offset, TimelineTimeBase, timeBase);
            if (packet->dts >= splice)
                splicePrerollFinished = true;
            if (!splicePrerollFinished && splicePreviousDts != FF.AV_NOPTS_VALUE && spliceFirstDts <= splicePreviousDts && packet->dts < splice)
            {
                // 片段开头的解码预滚与上一片段的解码时间重叠：把预滚压入拼接点前的可用间隔，
                // 只改 DTS，保留 PTS 与压缩数据。
                var firstAvailable = splicePreviousDts + 1;
                if (firstAvailable >= splice)
                    throw new FrameAccurateExportException(FrameAccurateExportError.NonMonotonicTimestamp, "splice");
                packet->dts = Math.Max(lastDts[index] + 1, firstAvailable + (long)Math.Floor(
                    (packet->dts - spliceFirstDts) / (double)(splice - spliceFirstDts) * (splice - firstAvailable)));
                if (packet->dts >= splice || packet->dts > packet->pts)
                    throw new FrameAccurateExportException(FrameAccurateExportError.NonMonotonicTimestamp, "splice");
            }
            var copied = kind != TsVideoPiece.Encoded;
            var playItemChanged = false;
            if (copied && discTimeline?.FindByByte(sourcePosition) is { } playItem)
            {
                playItemChanged = lastVideoPlayItem is not null && !ReferenceEquals(lastVideoPlayItem, playItem);
                lastVideoPlayItem = playItem;
            }
            // 蓝光播放项交界不是连续复制；倒退可能来自重叠的预滚画面，只顺推 DTS 不会去掉重复画面。
            var repairCopy = !joined && Ts is null && copied && lastVideoWasCopy && !playItemChanged;
            if (joined && packet->dts > packet->pts)
                throw new FrameAccurateExportException(FrameAccurateExportError.NonMonotonicTimestamp, "video DTS after PTS");
            if (context.DtsCorrection > 0 && packet->dts > packet->pts && !repairCopy)
                throw new FrameAccurateExportException(FrameAccurateExportError.NonMonotonicTimestamp, "video DTS correction");
            // 按源传输包连续复制时保留相等或倒退的 DTS。通过复用器写出时，仅普通导出的连续复制区允许告警后校正。
            // Joiner 拼接 MP4/MKV、重编码画面以及片段或编码方式切换处均要求 DTS 严格递增。
            if (Ts is not null && copied && lastVideoWasCopy)
                lastDts[index] = packet->dts;
            else
                CheckDts(packet, index, strict: true, repairCopy: repairCopy);
            lastVideoWasCopy = copied;
            if (Ts is not null)
            {
                Ts.Video(kind, sourcePosition, new ReadOnlySpan<byte>(packet->data, packet->size), packet->pts, packet->dts,
                    (packet->flags & 1) != 0);
                Bytes = Ts.BytesWritten;
                FF.av_packet_unref(packet);
                return;
            }
            Mux(packet);
        }

        /// <summary>写出其他轨道（音频、字幕）的包；sourcePosition 为源 PES 的位置，按传输包写出时用。</summary>
        public void Write(AVPacket* packet, int index, bool strict, long sourcePosition)
        {
            if (output->streams[index]->codecpar->codec_id is AVCodecID.AV_CODEC_ID_ASS or AVCodecID.AV_CODEC_ID_SSA)
            {
                // 各源从自己的 ReadOrder 开始，跨越多段的字幕也会重复写出；输出轨道内的编号必须唯一。
                try { RemuxExportService.RewriteAssReadOrder(packet, assOrders[index]++); }
                catch (RemuxExportException exception)
                {
                    throw new FrameAccurateExportException(FrameAccurateExportError.UnsupportedTrack, exception.Message);
                }
            }
            // 补片尾帧保留全部有效样本。后一段若与尾帧重叠，按整帧移交，平移量只作用于本段本轨。
            if (repairedAudio.TryGetValue(index, out var audio))
            {
                if (!segmentTrackStarted[index] && audio.End > packet->pts)
                {
                    if (audio.End >= packet->pts + packet->duration)
                        return;
                    audio.Shift = audio.End - packet->pts;
                }
                else if (!segmentTrackStarted[index])
                    audio.Shift = 0;
                packet->pts += audio.Shift;
                packet->dts += audio.Shift;
                repairedAudio[index] = (packet->pts + packet->duration, audio.Shift);
            }
            // 原包 TS 的音频在片段内保留源时间戳，包括多帧 PES 展开后已有的重叠或倒退。
            // 每段首包仍须检查与上一段的衔接。复用器只在非 Joiner 的连续复制区校正异常 DTS 并发出警告。
            if (Ts is not null && output->streams[index]->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO)
            {
                if (!segmentTrackStarted[index])
                    CheckDts(packet, index, strict);
                else
                    lastDts[index] = packet->dts;
            }
            // DVB 与 PGS 字幕的显示集可能有重叠时间；按源传输包写出时保留原顺序与时间戳。
            else if (Ts is null || output->streams[index]->codecpar->codec_id is not (AVCodecID.AV_CODEC_ID_DVB_SUBTITLE or
                         AVCodecID.AV_CODEC_ID_HDMV_PGS_SUBTITLE))
                CheckDts(packet, index, strict, repairCopy: !joined && Ts is null && segmentTrackStarted[index]);
            segmentTrackStarted[index] = true;
            if (Ts is not null)
            {
                var stream = output->streams[index];
                var data = new ReadOnlySpan<byte>(packet->data, packet->size);
                if (KeepNativeAudio is not null && stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO)
                    WriteNativeAudio(packet, stream, sourcePosition, data);
                else
                    Ts.Other(sourcePosition, data, packet->pts, packet->dts);
                Bytes = Ts.BytesWritten;
                FF.av_packet_unref(packet);
                return;
            }
            Mux(packet);
        }

        private readonly Dictionary<int, TsJoinLatmReader> latmReaders = [];
        private readonly HashSet<int> startedLatm = [];

        public TsJoinLatmReader LatmReader(int pid)
        {
            if (!latmReaders.TryGetValue(pid, out var reader))
                latmReaders.Add(pid, reader = new TsJoinLatmReader());
            return reader;
        }

        private void WriteNativeAudio(AVPacket* packet, AVStream* stream, long position, ReadOnlySpan<byte> data)
        {
            // 广播音频的一帧可能跨 PES。解复用器交来的完整帧不等于原 PES 的全部字节。
            var format = stream->codecpar->codec_id switch
            {
                AVCodecID.AV_CODEC_ID_AC3 => TsJoinAudioFormat.Ac3,
                AVCodecID.AV_CODEC_ID_EAC3 => TsJoinAudioFormat.Eac3,
                AVCodecID.AV_CODEC_ID_MP2 => TsJoinAudioFormat.Mp2,
                AVCodecID.AV_CODEC_ID_AAC => TsJoinAudioFormat.Adts,
                AVCodecID.AV_CODEC_ID_AAC_LATM => TsJoinAudioFormat.Latm,
                _ => (TsJoinAudioFormat?)null
            };
            var pid = stream->id;
            var announcesConfig = false;
            if (format is { } audioFormat)
            {
                var complete = audioFormat == TsJoinAudioFormat.Latm
                    ? LatmReader(pid).TryRead(data, out var frame, out announcesConfig) && frame.Length == data.Length
                    : TsClipMergeAudioFrames.IsCompleteJoinAudioUnit(audioFormat, data);
                if (!complete || packet->duration <= 0 || (packet->flags & ffmpeg.AV_PKT_FLAG_CORRUPT) != 0)
                    throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, $"incomplete audio unit on PID {pid}");
            }
            if (packet->duration > 0 && packet->pts != FF.AV_NOPTS_VALUE && (packet->flags & ffmpeg.AV_PKT_FLAG_CORRUPT) == 0 &&
                !KeepNativeAudio!(pid, packet->pts, packet->duration))
                return;
            if (format == TsJoinAudioFormat.Latm && startedLatm.Add(pid) && !announcesConfig)
                data = TsJoinLatmReader.WithConfiguration(data, LatmReader(pid).Configuration!) ??
                    throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, "LATM configuration");
            Ts!.Other(position, data, packet->pts, packet->dts, rebuildAudio: format.HasValue);
        }

        /// <summary>该输出轨道上一包的 DTS；还没有写出时为 AV_NOPTS_VALUE。</summary>
        public long LastDts(int index) => lastDts[index];

        private void CheckDts(AVPacket* packet, int index, bool strict, bool repairCopy = false)
        {
            if (repairCopy)
            {
                strict &= (output->oformat->flags & ffmpeg.AVFMT_TS_NONSTRICT) == 0;
                MuxTimestampCorrection.CorrectAndWarn(packet, lastDts[index], strict, index,
                    ref timestampWarningReported[index]);
            }
            if (lastDts[index] != FF.AV_NOPTS_VALUE && (packet->dts < lastDts[index] || strict && packet->dts == lastDts[index]))
                throw new FrameAccurateExportException(FrameAccurateExportError.NonMonotonicTimestamp,
                    $"#{index}: DTS {packet->dts} <= {lastDts[index]}");
            lastDts[index] = packet->dts;
        }

        /// <summary>
        /// 复制源压缩数据，按输出需要转换为 Annex B 并补带内参数集；NAL 与图像数据不变。
        /// refreshPictures 不小于 0 时，复制起点是逐行刷新的恢复点，前面已写出这么多头段画面：
        /// MPEG-2 不结束序列（复制的画面参考头段画面），H.264 此后的切片接续头段编号。
        /// </summary>
        public void WriteCopied(AVPacket* source, long sourceDts, bool insertParameterSets, bool closeGop,
            bool spliceStart, int refreshPictures)
        {
            var data = new ReadOnlySpan<byte>(source->data, source->size);
            // VP9 样本（含超帧与隐藏帧）原样写出：关键帧自带画面尺寸、位深与色彩空间，不需要补任何头。
            if (context.Vp9)
            {
                WriteVideo(source, source->pts, sourceDts, source->duration);
                return;
            }
            if (context.Av1)
            {
                // 重编码段使用编码器自己的序列头；复制起点的关键帧不带序列头时补上原始序列头（新的编码视频序列）。
                if (insertParameterSets && !Av1Bitstream.HasSequenceHeader(data) && context.Av1SequenceHeader.Length > 0)
                    WriteData(source, [.. context.Av1SequenceHeader, .. data], source->pts, sourceDts, source->duration, source->flags);
                else
                    WriteVideo(source, source->pts, sourceDts, source->duration);
                return;
            }
            if (context.Mpeg2)
            {
                byte[]? bytes = null;
                // 复制区从重编码段之后开始：重编码段的序列头参数不同，先结束上一序列再开始新序列。
                ReadOnlySpan<byte> restart = insertParameterSets && refreshPictures < 0 && LastVideoDts != FF.AV_NOPTS_VALUE
                    ? SequenceEndCode : [];
                ReadOnlySpan<byte> header = insertParameterSets && !VideoBitstream.ReadMpeg2(data).SequenceHeader
                    ? context.Mpeg2Header : [];
                if (restart.Length + header.Length > 0)
                    bytes = [.. restart, .. header, .. data];
                if (closeGop)
                {
                    bytes ??= data.ToArray();
                    if (!VideoBitstream.CloseMpeg2Gop(bytes))
                        throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, "GOP header");
                }
                if (bytes is null)
                    WriteVideo(source, source->pts, sourceDts, source->duration);
                else
                    WriteData(source, bytes, source->pts, sourceDts, source->duration, source->flags);
                return;
            }
            List<byte[]>? prefix = null;
            if (insertParameterSets && !VideoBitstream.ContainsSps(data, context.LengthSize, context.Hevc))
                prefix = annexBParameterSets ? [.. context.OriginalParameterSets, .. context.ConfigurationSei] : context.OriginalParameterSets;
            if (context.Hevc && (context.Joined || context.NativeJoin) && spliceStart)
            {
                // 即使是闭合 GOP，IDR 也可能要求丢弃解码图像缓冲区中待显示的画面。拼接时须保留上一段的这些画面。
                byte[]? rewritten;
                try { rewritten = VideoBitstream.RewriteHevcSplice(data, context.LengthSize, closeGop, prefix); }
                catch (InvalidDataException exception)
                {
                    throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, exception.Message);
                }
                if (rewritten is not null)
                {
                    WriteData(source, rewritten, source->pts, sourceDts, source->duration, source->flags);
                    return;
                }
            }
            // 非 Joiner 导出时，将开放 GOP 的 CRA 改为 BLA_W_LP，使 POC 不再接续前面的重编码画面。
            else if (closeGop && context.Hevc)
            {
                FFmpegException.Check(FF.av_packet_make_writable(source));
                var writable = new Span<byte>(source->data, source->size);
                VideoBitstream.ConvertCraToBla(writable, context.LengthSize);
                WriteAnnexB(source, writable, context.LengthSize, prefix, source->pts, sourceDts, source->duration,
                    source->flags);
                return;
            }
            if (refreshPictures >= 0)
                h264Renumberer = new H264RefreshSplice.CopyRenumberer(context.CreateH264Sets(), refreshPictures);
            if (h264Renumberer is { Active: true } renumberer)
            {
                WriteRenumbered(source, renumberer, data, sourceDts);
                return;
            }
            // H.264 复制区从普通 I 帧开始：该 I 帧改写为 IDR，此后的切片重编号，直到码流自身出现 IDR。
            if (closeGop && !context.Hevc)
                h264Rewriter = new H264Splice.CopyRewriter(context.CreateH264Sets());
            if (h264Rewriter is { Active: true } rewriter)
            {
                WriteRewritten(source, rewriter, data, sourceDts, closeGop, prefix);
                return;
            }
            if (prefix is null && context.LengthSize is 0 or 4)
            {
                // TS 源本就是 Annex B；MP4/MKV 的四字节长度前缀与起始码等长，在源包上原地改写，不复制压缩数据。
                // 缓冲区被解码器等共享时由 av_packet_make_writable 复制，不影响其他引用。
                if (context.LengthSize == 4)
                {
                    FFmpegException.Check(FF.av_packet_make_writable(source));
                    VideoBitstream.ConvertToAnnexBInPlace(new Span<byte>(source->data, source->size));
                }
                WriteVideo(source, source->pts, sourceDts, source->duration);
                return;
            }
            WriteAnnexB(source, data, context.LengthSize, prefix, source->pts, sourceDts, source->duration,
                source->flags);
        }

        /// <summary>转为 Annex B（可插入参数集）后直接写入原生包，不经过托管数组。</summary>
        public void WriteAnnexB(AVPacket* properties, ReadOnlySpan<byte> data, int lengthSize, IReadOnlyList<byte[]>? prefix,
            long pts, long dts, long duration, int flags)
        {
            scratch.Unref();
            AVPacket* packet = scratch;
            try
            {
                var size = VideoBitstream.AnnexBSize(data, lengthSize, prefix);
                FFmpegException.Check(FF.av_new_packet(packet, size));
                if (properties != null)
                    FFmpegException.Check(FF.av_packet_copy_props(packet, properties));
                VideoBitstream.WriteAnnexB(data, lengthSize, context.Hevc, prefix, new Span<byte>(packet->data, size));
                packet->flags = flags;
                WriteVideo(packet, pts, dts, duration, TsVideoPiece.Replaced);
            }
            finally { scratch.Unref(); }
        }

        /// <summary>复制区首个 I 帧之后不复制的前导画面：交给改写器记录，作参考时此后画面的编号前移。</summary>
        public void SkipLeading(ReadOnlySpan<byte> data)
        {
            if (h264Rewriter is not { Active: true } rewriter)
                return;
            try { rewriter.SkipLeading(data, context.LengthSize); }
            catch (InvalidDataException exception)
            {
                throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, exception.Message);
            }
        }

        private void WriteRewritten(AVPacket* source, H264Splice.CopyRewriter rewriter, ReadOnlySpan<byte> data, long sourceDts,
            bool convertToIdr, IReadOnlyList<byte[]>? prefix)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(H264Splice.CopyRewriter.OutputBound(data, context.LengthSize, prefix));
            try
            {
                int length;
                try
                {
                    if (convertToIdr)
                        idrPicId = idrPicId == 1 ? 2 : 1;
                    length = rewriter.Rewrite(data, context.LengthSize, convertToIdr, idrPicId, prefix, buffer);
                }
                catch (InvalidDataException exception)
                {
                    throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, exception.Message);
                }
                WriteData(source, buffer.AsSpan(0, length), source->pts, sourceDts, source->duration,
                    convertToIdr ? source->flags | 1 : source->flags);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        private void WriteRenumbered(AVPacket* source, H264RefreshSplice.CopyRenumberer renumberer, ReadOnlySpan<byte> data,
            long sourceDts)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(H264Splice.CopyRewriter.OutputBound(data, context.LengthSize, null));
            try
            {
                int length;
                try { length = renumberer.Rewrite(data, context.LengthSize, buffer); }
                catch (InvalidDataException exception)
                {
                    throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, exception.Message);
                }
                WriteData(source, buffer.AsSpan(0, length), source->pts, sourceDts, source->duration, source->flags);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        /// <summary>写入改写后的数据（MPEG-2 补序列头、H.264 改写切片头等）。</summary>
        public void WriteData(AVPacket* properties, ReadOnlySpan<byte> data, long pts, long dts, long duration, int flags)
        {
            scratch.Unref();
            AVPacket* packet = scratch;
            try
            {
                FFmpegException.Check(FF.av_new_packet(packet, data.Length));
                if (properties != null)
                    FFmpegException.Check(FF.av_packet_copy_props(packet, properties));
                data.CopyTo(new Span<byte>(packet->data, data.Length));
                packet->flags = flags;
                WriteVideo(packet, pts, dts, duration, TsVideoPiece.Replaced);
            }
            finally { scratch.Unref(); }
        }

        /// <summary>写出调用方持有的原生包（如排队的编码输出），写出后包为空，由调用方释放。</summary>
        public void WriteOwned(AVPacket* packet, long pts, long dts, long duration) =>
            WriteVideo(packet, pts, dts, duration, TsVideoPiece.Encoded);

        public void Dispose()
        {
            scratch.Dispose();
            packets.Dispose();
        }
    }

    /// <summary>MPEG-2 sequence_end_code：重编码段与复制段的序列头参数（码率、VBV）不同，切换处结束上一序列。</summary>
    private static ReadOnlySpan<byte> SequenceEndCode => [0, 0, 1, 0xB7];

    private sealed class ByteArrayComparer : IEqualityComparer<byte[]>
    {
        public static readonly ByteArrayComparer Instance = new();
        public bool Equals(byte[]? x, byte[]? y) => x.AsSpan().SequenceEqual(y);
        public int GetHashCode(byte[] obj) => obj.Length;
    }

    private static readonly AVRational Ms = new() { num = 1, den = 1000 };

    private static long Rescale(long value, AVRational from, AVRational to) => MediaTime.Rescale(value, from, to);

    private static int CompareTime(long a, AVRational ta, long b, AVRational tb) =>
        ((Int128)a * ta.num * tb.den).CompareTo((Int128)b * tb.num * ta.den);

    // ---------------- 单个片段导出 ----------------

    // Leading：开放 GOP 复制起点的 I 帧已暂存，其前导画面仍送入头段解码器。
    private enum Phase { WaitStart, Head, Leading, Copy, Tail, Done }

    /// <summary>片段内进度：已读到的视频位置（秒，相对片段起点）、阶段、本片段已重编码画面数与已复制视频包数。</summary>
    private delegate void SegmentProgress(double seconds, FrameAccuratePhase phase, int encodedFrames, int copiedPackets);

    private static FrameAccuratePhase PublicPhase(Phase phase) => phase switch
    {
        Phase.WaitStart => FrameAccuratePhase.Preparing,
        Phase.Head or Phase.Leading => FrameAccuratePhase.EncodingHead,
        Phase.Copy => FrameAccuratePhase.Copying,
        Phase.Tail => FrameAccuratePhase.EncodingTail,
        _ => FrameAccuratePhase.Finishing
    };

    private sealed record PreparedSpliceSegment(SpliceContext Context, SegmentPlan Plan,
        FrameAccurateExportSettings Settings, long StreamEnd);

    /// <summary>
    /// 把各片段的规划换算到输出时间轴（秒）：片头重编码到复制区显示起点，复制到片尾重编码的显示起点，其余为片尾重编码。
    /// 没有可复制关键帧的片段整段重编码；保留到文件末尾的片段按视频流终点估算。
    /// </summary>
    private static List<FrameAccuratePlanPart> PlanParts(IReadOnlyList<PreparedSpliceSegment> prepared)
    {
        var parts = new List<FrameAccuratePlanPart>();
        double offset = 0;
        for (var index = 0; index < prepared.Count; index++)
        {
            var (context, plan, _, streamEnd) = prepared[index];
            var timeBase = context.Video->time_base;
            var scale = (double)timeBase.num / timeBase.den;
            var end = Math.Max(plan.StartPts, plan.EndExclusive == long.MaxValue ? streamEnd : plan.EndExclusive);
            var copyStart = plan.HasCopy ? Math.Clamp(plan.CopyDisplayStart, plan.StartPts, end) : end;
            var copyEnd = !plan.HasCopy ? end : plan.TailStartPts is null ? end : Math.Clamp(plan.TailDisplayStart, copyStart, end);
            void Add(FrameAccuratePartKind kind, long from, long to)
            {
                if (to > from)
                    parts.Add(new FrameAccuratePlanPart(index, kind, offset + (from - plan.StartPts) * scale, (to - from) * scale));
            }
            Add(FrameAccuratePartKind.Encode, plan.StartPts, copyStart);
            Add(FrameAccuratePartKind.Copy, copyStart, copyEnd);
            Add(FrameAccuratePartKind.Encode, copyEnd, end);
            offset += (end - plan.StartPts) * scale;
        }
        return parts;
    }

    private FrameAccurateSegmentReport ExportSegment(SpliceContext context, CodecContext decoder, SpliceWriter writer,
        SegmentPlan plan, FrameAccurateExportSettings settings, CancellationToken token, SegmentProgress report)
    {
        var input = context.Input;
        AVFormatContext* rawInput = input;
        var video = context.Video;
        var videoTimeBase = video->time_base;
        var encoding = context.PatchTarget ?? context;
        var rate = FrameAccurateVideoEncoder.FrameRate(encoding.Video);
        var framePeriod = new AVRational { num = rate.den, den = rate.num };
        var patchKeyInterval = Math.Max(1, (int)Math.Round(2.0 * rate.num / rate.den));
        var isTs = input.InputFormat?.Name == "mpegts";
        long audioDelay = settings.AudioDelayMs;
        // 下一片段从上一片段的显示终点继续。
        writer.BeginSegment(plan.StartPts, plan.FirstDts);
        // 蓝光 PGS：起点补写当时的显示状态，片段内的显示集合照常复制并跟踪状态，片段结束时清屏。
        var pgs = ReadPgsStart(context, settings.StreamIndices, plan.StartPts, writer.Ts is not null, token);
        // 当前显示集合需要复制的 PGS 轨道（源轨道索引）。
        var pgsSetKept = new HashSet<int>();
        foreach (var (index, start) in pgs)
            WriteSubtitle(index, start.Start, plan.StartPts);
        // DVB 字幕同样补写起点的显示状态，并清除上一片段留下的画面。
        var dvb = ReadDvbStart();
        foreach (var (index, start) in dvb)
        {
            var slot = writer.Map.Output[index];
            if (!start.Covered)
                WriteSubtitle(index, start.State.CreateStart(VideoSeconds(plan.StartPts), writer.DvbStates.GetValueOrDefault(slot)), plan.StartPts);
            writer.DvbStates[slot] = start.State;
        }
        if (writer.SegmentStarting is { } starting)
        {
            var clock = new AVRational { num = 1, den = 90_000 };
            starting(Rescale(plan.StartPts, videoTimeBase, clock),
                Rescale(writer.Offset - plan.StartPts, videoTimeBase, clock));
        }
        writer.Ts?.BeginSegment(plan.StartPts, plan.EndPts,
            Rescale(writer.Offset - plan.StartPts, videoTimeBase, new AVRational { num = 1, den = 90000 }));
        // 解析器把同一 PES 中的后续访问单元（场编码的第二场、多帧音频 PES）标为无位置，沿用该 PES 的位置。
        var lastPositions = new Dictionary<int, long>();
        var discards = new AVDiscard[rawInput->nb_streams];
        for (var i = 0; i < rawInput->nb_streams; i++)
        {
            discards[i] = rawInput->streams[i]->discard;
            rawInput->streams[i]->discard = i < writer.Map.Output.Length && writer.Map.Output[i] >= 0
                ? AVDiscard.AVDISCARD_DEFAULT : AVDiscard.AVDISCARD_ALL;
        }
        // TS 的音频可能先于视频写入文件，定位时向前预留余量，早于起点的包会被丢弃。
        // 文件中的文字字幕和 DVD 字幕要裁剪到选择范围，向前回看以读到起点处仍在显示的字幕，范围与封装导出相同。
        // PGS 与 DVB 字幕的起点状态已按同样的范围补齐，不用在这里回看。
        var clipsDvdSubtitles = settings.Disc is null && settings.StreamIndices.Any(index =>
            rawInput->streams[index]->codecpar->codec_id == AVCodecID.AV_CODEC_ID_DVD_SUBTITLE);
        var looksBack = clipsDvdSubtitles ||
            settings.StreamIndices.Any(index => IsTextSubtitle(rawInput->streams[index]->codecpar->codec_id));
        var preroll = looksBack ? context.Ticks(SubtitleReadDefaults.LookbackSeconds)
            : isTs ? context.Ticks(1) : context.AudioPatches.Count > 0 ? context.Ticks(0.25) : 0;
        using var lookback = SubtitleLookbackNotice.Begin(looksBack ? SubtitleLookback : null);
        context.SeekVideo(plan.DecodeStartPts - preroll);
        FF.avcodec_flush_buffers(decoder);
        var phase = Phase.WaitStart;
        FrameAccurateVideoEncoder? encoder = null;
        var encoderActive = false;
        var encodedFrames = 0;
        var copiedPackets = 0;
        var wroteStart = false;
        var wroteEnd = false;
        var pendingDurations = new Dictionary<long, long>();
        // 排队的编码输出保存为原生包引用，不复制成托管数组。
        var encodedQueue = new Queue<(Packet Packet, long Pts)>();
        var lastVideoEnd = long.MinValue;
        var nextCopyDts = FF.AV_NOPTS_VALUE;
        var readLimit = plan.EndExclusive == long.MaxValue ? long.MaxValue : plan.EndExclusive + context.Ticks(5);
        var encodedPts = new List<long>();
        var encodedOutput = 0;
        using var held = new Packet();
        using var heldPair = new Packet();
        // 头段解码时经过的前导画面：不复制，I 帧写出后交给改写器记录（作参考时此后画面的编号前移）。
        var heldLeading = new List<byte[]>();
        var warming = false;
        long encodeDelta = 0;
        var firstEncodedPacket = true;
        // 逐行刷新衔接的头段：编码器按源参数集的要求编码，H.264 输出改写到源参数集上（见 H264RefreshSplice）。
        var refreshEncoding = false;
        H264RefreshSplice.HeadRewriter? headRewriter = null;
        // 头段经过的源画面（帧或场对的第一场）：复制区开头参考的画面须都是参考画面且编号连续，才能由头段画面一一代替。
        var sourcePictures = new List<(int FrameNum, bool Reference)>();
        H264Splice.PictureInfo? sourceField = null;
        var finishedStreams = new HashSet<int>();
        var otherStreams = settings.StreamIndices.Where(index => index != settings.VideoIndex &&
            (rawInput->streams[index]->disposition & 1024) == 0 &&
            rawInput->streams[index]->codecpar->codec_type != AVMediaType.AVMEDIA_TYPE_ATTACHMENT).ToHashSet();
        using var frame = new Frame();
        using var hdrPacket = new Packet();
        using var reordered = new ReorderedFrames();
        var audioPatches = new Dictionary<int, JoinerTranscodeService.AudioPatch>();
        try
        {
            foreach (var target in context.AudioPatches)
            {
                var index = settings.StreamIndices[target.Slot];
                var outputIndex = writer.Map.Output[index];
                var seconds = videoTimeBase.num / (double)videoTimeBase.den;
                var patch = new JoinerTranscodeService.AudioPatch(target, rawInput->streams[index],
                    plan.StartPts * seconds, plan.EndExclusive * seconds,
                    packet => WriteAudioPatch(packet, target, index, outputIndex), token);
                audioPatches.Add(index, patch);
                if (writer.Ts is not null)
                {
                    writer.Output->streams[outputIndex]->codecpar->codec_id = target.Format.Codec;
                    writer.Ts.SetAudioCodec(rawInput->streams[index]->id, target.Format.Codec);
                }
            }
            using var packets = input.ReadPackets().GetEnumerator();
            while (phase != Phase.Done || finishedStreams.Count < otherStreams.Count)
            {
                if (!packets.MoveNext())
                    break;
                token.ThrowIfCancellationRequested();
                AVPacket* packet = packets.Current;
                var streamIndex = packet->stream_index;
                if (writer.Ts is { } ts && (streamIndex == video->index || otherStreams.Contains(streamIndex)))
                {
                    // 若 IDR 的参数集跨越 PES 边界，不能将该 IDR 归入上一画面的 PES。应按两个完整的访问单元分别回填，
                    // 否则上一 PES 会写入 IDR，实际 IDR 所在 PES 又被当成未解复用的中间包保留。
                    if (input.RecoveredHevcPesPosition is { } picturePosition)
                    {
                        ts.SplitHevcPicture(lastPositions[streamIndex], picturePosition);
                        packet->pos = picturePosition;
                    }
                    if (packet->pos >= 0)
                        lastPositions[streamIndex] = packet->pos;
                    else if (lastPositions.TryGetValue(streamIndex, out var inherited))
                        packet->pos = inherited;
                    ts.Demuxed(rawInput->streams[streamIndex]->id, packet->pos);
                }
                if (streamIndex == video->index)
                {
                    if (packet->pts == FF.AV_NOPTS_VALUE)
                    {
                        if (phase is Phase.WaitStart or Phase.Done)
                            continue;
                        throw new FrameAccurateExportException(FrameAccurateExportError.NonMonotonicTimestamp, "video pts");
                    }
                    // 视频完成后只为其他轨道再读取有限范围，稀疏字幕不会拖到文件末尾。
                    if (phase == Phase.Done && packet->pts > readLimit)
                        break;
                    if (context.Joined && phase != Phase.Done)
                        ValidateJoinedVideoPacket(context, packet);
                    // 复制时源包会直接交给封装器写出（时间戳被改写、包被清空），进度位置须在处理前取得。
                    var readPts = packet->pts;
                    if (context.DtsCorrection > 0 && packet->dts != FF.AV_NOPTS_VALUE)
                        packet->dts -= context.DtsCorrection;
                    HandleVideo(packet);
                    report(Math.Max(0, (readPts - plan.StartPts) * (double)videoTimeBase.num / videoTimeBase.den),
                        PublicPhase(phase), encodedFrames, copiedPackets);
                }
                else if (otherStreams.Contains(streamIndex) && !finishedStreams.Contains(streamIndex))
                {
                    HandleOther(packet);
                }
            }
            // 文件结束：排空解码器与编码器。
            foreach (var patch in audioPatches.Values)
                patch.Finish();
            if (phase == Phase.Leading)
            {
                if (context.Joined)
                    StartHeldCopy();
                else
                {
                    CloseHead();
                    phase = Phase.Copy;
                }
            }
            if (phase is Phase.Head or Phase.Tail)
            {
                DecodeAndEncode(null, phase == Phase.Head ? plan.StartPts : plan.TailDisplayStart);
                FinishEncoder(plan.EndExclusive == long.MaxValue ? LastEncodedEnd() : plan.EndExclusive);
                phase = Phase.Done;
            }
            if (phase == Phase.Copy && !plan.CopyToEnd)
                throw new FrameAccurateExportException(FrameAccurateExportError.SourceChanged, "copy end");
            if (phase == Phase.WaitStart || (context.Joined || context.NativeJoin) && !wroteStart)
                throw new FrameAccurateExportException(FrameAccurateExportError.FrameNotFound, plan.StartPts.ToString());
            if ((context.Joined || context.NativeJoin) && plan.EndPts is { } end && !wroteEnd)
                throw new FrameAccurateExportException(FrameAccurateExportError.FrameNotFound, end.ToString());
            // 保留到文件末尾的片段不清屏，与源文件一致。
            if (plan.EndExclusive != long.MaxValue)
            {
                foreach (var (index, state) in pgs)
                {
                    // 按传输包写出时，下一片段的起点另写状态，清屏提前 1 毫秒，两者的时间不重叠。
                    if (writer.Ts is null)
                        WriteSubtitle(index, state.State.CreateClear(), plan.EndExclusive);
                    else if (state.State.IsVisible)
                        WriteSubtitle(index, state.State.CreateClear(), plan.EndExclusive - context.Ticks(0.001));
                }
                foreach (var state in dvb.Values)
                    state.State.Finish(VideoSeconds(plan.EndExclusive));
            }
            writer.Ts?.EndSegment();
        }
        finally
        {
            foreach (var patch in audioPatches.Values)
                patch.Dispose();
            encoder?.Dispose();
            while (encodedQueue.TryDequeue(out var pending))
                pending.Packet.Dispose();
            for (var i = 0; i < discards.Length; i++)
                rawInput->streams[i]->discard = discards[i];
        }
        var segmentEnd = plan.EndExclusive == long.MaxValue ? Math.Max(lastVideoEnd, plan.StartPts) : plan.EndExclusive;
        writer.EndSegment(segmentEnd - plan.StartPts);
        return new FrameAccurateSegmentReport(encodedFrames, copiedPackets, plan.CopyStartPts, plan.CopyEndPts);

        void HandleVideo(AVPacket* packet)
        {
            var pts = packet->pts;
            if (phase == Phase.Done)
                return;
            if (phase == Phase.WaitStart)
            {
                if (pts != plan.DecodeStartPts)
                    return;
                lookback?.Dispose();
                phase = plan.HasHead ? Phase.Head : Phase.Copy;
                if (phase == Phase.Head)
                    StartEncoder(plan.HeadDelta, plan.Refresh);
            }
            if (phase == Phase.Head)
            {
                if (plan.Refresh && context.Nal)
                    TrackSourcePicture(packet, pts == plan.CopyStartPts);
                if (plan.HasCopy && pts == plan.CopyStartPts)
                {
                    if (!plan.DropLeading)
                    {
                        CloseHead();
                        phase = Phase.Copy;
                    }
                    else
                    {
                        // 开放 GOP：前导画面要在头段中重新编码，I 帧与前导画面继续送入头段解码器；
                        // I 帧暂存到头段写完后再复制，保持解码顺序。
                        DecodeAndEncode(packet, plan.StartPts);
                        FFmpegException.Check(FF.av_packet_ref(held, packet));
                        writer.Ts?.Hold(packet->pos);
                        phase = Phase.Leading;
                        return;
                    }
                }
                else
                {
                    DecodeAndEncode(packet, plan.StartPts);
                    return;
                }
            }
            if (phase == Phase.Leading)
            {
                // 前导画面与 I 场对的第二场继续送入头段解码器；第二场同样暂存，随 I 帧按解码顺序复制。
                if (pts < plan.CopyStartPts || pts == plan.CopyStartPairPts)
                {
                    DecodeAndEncode(packet, plan.StartPts);
                    if (pts == plan.CopyStartPairPts)
                    {
                        FFmpegException.Check(FF.av_packet_ref(heldPair, packet));
                        writer.Ts?.Hold(packet->pos);
                    }
                    else
                        heldLeading.Add(new ReadOnlySpan<byte>(packet->data, packet->size).ToArray());
                    return;
                }
                StartHeldCopy();
            }
            if (phase == Phase.Copy)
            {
                if (!plan.CopyToEnd && pts == plan.CopyEndPts)
                {
                    if (plan.TailStartPts is null)
                    {
                        phase = Phase.Done;
                        return;
                    }
                    phase = Phase.Tail;
                    StartEncoder(plan.TailDelta, false);
                }
                else
                {
                    // 开放 GOP 复制起点的前导画面（显示早于复制起点）不复制：有头段时已重新编码，没有头段时不在选择范围内。
                    if (plan.DropLeading && pts < plan.CopyStartPts)
                    {
                        writer.SkipLeading(new ReadOnlySpan<byte>(packet->data, packet->size));
                        return;
                    }
                    // 开放 GOP 的尾段前导画面参考复制区最后一个 GOP，复制时同步送入解码器预热。
                    warming |= pts == plan.TailWarmupPts;
                    if (warming)
                        DecodeAndEncode(packet, plan.TailDisplayStart);
                    CopyPacket(packet);
                    return;
                }
            }
            if (phase == Phase.Tail)
                DecodeAndEncode(packet, plan.TailDisplayStart);
        }

        void CloseHead()
        {
            DecodeAndEncode(null, plan.StartPts);
            FinishEncoder(plan.CopyDisplayStart);
            FF.avcodec_flush_buffers(decoder);
        }

        void StartHeldCopy()
        {
            CloseHead();
            AVPacket* pair = heldPair;
            var hasPair = pair->data != null;
            warming |= plan.TailWarmupPts == plan.CopyStartPts;
            if (warming)
            {
                DecodeAndEncode(held, plan.TailDisplayStart);
                if (hasPair)
                    DecodeAndEncode(heldPair, plan.TailDisplayStart);
            }
            CopyPacket(held);
            held.Unref();
            if (hasPair)
            {
                CopyPacket(heldPair);
                heldPair.Unref();
            }
            foreach (var leading in heldLeading)
                writer.SkipLeading(leading);
            heldLeading.Clear();
            phase = Phase.Copy;
        }

        void CheckSelectedFrame(long pts)
        {
            if (!context.Joined && !context.NativeJoin)
                return;
            // 原生 TS 按整帧选取，最后一帧的第二场仍属于选择范围。
            var pastEnd = context.NativeJoin ? pts >= plan.EndExclusive : plan.EndPts is { } end && pts > end;
            if (pts < plan.StartPts || pastEnd)
                throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, $"frame outside selected range: {pts}");
            wroteStart |= pts == plan.StartPts;
            wroteEnd |= pts == plan.EndPts;
        }

        void CopyPacket(AVPacket* packet)
        {
            var pts = packet->pts;
            CheckSelectedFrame(pts);
            var start = pts == plan.CopyStartPts;
            var (randomAccess, _, candidate, _) = context.Classify(new ReadOnlySpan<byte>(packet->data, packet->size), (packet->flags & 1) != 0);
            // 普通 I 帧只在作为复制起点（改写为 IDR）时视为随机访问点，其余仍按原样复制。
            randomAccess &= !candidate || start;
            // 定位后缺少 DTS 的包按上一包顺推；复制区首包使用规划时回推得到的 DTS。
            // Matroska 定位到 MPEG-2 关键帧时，解复用器可能用 PTS 填补首包 DTS。沿用预扫描的解码时间。
            var dts = context.Joined && context.Mpeg2 && start ? plan.CopyStartDts
                : packet->dts != FF.AV_NOPTS_VALUE ? packet->dts
                : nextCopyDts != FF.AV_NOPTS_VALUE ? nextCopyDts
                : start ? plan.CopyStartDts
                : throw new FrameAccurateExportException(FrameAccurateExportError.NonMonotonicTimestamp, "dts");
            nextCopyDts = dts + (packet->duration > 0 ? packet->duration : FrameDuration(context));
            // MP4 的包时长是解码间隔。MPEG-2 软下拉时各画面时长不同，终点画面须改用显示时长，否则片尾差一场。
            if (context.Mpeg2 && pts == plan.EndPts && plan.EndExclusive != long.MaxValue)
                packet->duration = plan.EndExclusive - pts;
            lastVideoEnd = Math.Max(lastVideoEnd, pts + Math.Max(0, packet->duration));
            // H.264 的 TS 输出在每个复制的 IDR 前确保带内参数集；HEVC 在复制区首包前重发原始参数集，
            // 恢复被重编码段带内重新定义的 0 号参数集；MPEG-2 在复制区首包前补原始序列头（量化矩阵等）。
            // 逐行刷新的复制起点：头段已以源参数集开始，H.264 复制区接续头段的编号，MPEG-2 不结束序列。
            var refreshStart = start && plan.Refresh;
            var insert = !context.Nal ? start
                : randomAccess && !refreshStart && (writer.InBandParameterSets || context.Hevc && start);
            writer.WriteCopied(packet, dts, insert, closeGop: start && plan.DropLeading, spliceStart: start,
                refreshPictures: refreshStart ? context.Nal ? headRewriter!.Pictures : encodedPts.Count : -1);
            copiedPackets++;
        }

        // 逐行刷新衔接（H.264）：记录头段经过的源画面；到复制起点时核对它之前的参考画面（源 SPS 的参考帧数）
        // 都作参考且 frame_num 连续，否则复制区开头按相对编号找到的头段画面与原参考画面不对应。
        void TrackSourcePicture(AVPacket* packet, bool copyStart)
        {
            var data = new ReadOnlySpan<byte>(packet->data, packet->size);
            if (H264Splice.ReadPicture(data, context.LengthSize, context.H264Sets, context.Scratch) is not { } picture)
                throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, "slice header");
            var second = picture.Field && sourceField is { } first && first.FrameNum == picture.FrameNum &&
                         first.Bottom != picture.Bottom;
            sourceField = picture.Field && !second ? picture : null;
            if (second)
                return;
            if (!copyStart)
            {
                sourcePictures.Add((picture.FrameNum, picture.Reference));
                if (sourcePictures.Count > MaximumRefreshHeadFrames)
                    sourcePictures.RemoveAt(0);
                return;
            }
            var sps = context.RefreshTarget!.Sps;
            var max = 1 << sps.Log2MaxFrameNum;
            if (sourcePictures.Count < sps.MaxNumRefFrames)
                throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, "refresh head");
            for (var k = 1; k <= sps.MaxNumRefFrames; k++)
            {
                var (frameNum, reference) = sourcePictures[^k];
                if (!reference || frameNum != ((picture.FrameNum - k) % max + max) % max)
                    throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, "refresh references");
            }
        }

        double VideoSeconds(long pts) => pts * (double)videoTimeBase.num / videoTimeBase.den;

        Dictionary<int, (DvbSubtitleState State, bool Covered)> ReadDvbStart()
        {
            using var notice = SubtitleLookbackNotice.Begin(SubtitleLookback);
            return DvbSubtitleState.ReadStarts(input, video->index, settings.StreamIndices.Where(index =>
                RestoresDvbSubtitle?.Invoke(rawInput->streams[index]->id) != false), VideoSeconds(plan.StartPts), token);
        }

        // 写出补写的 PGS、DVB 显示集合（起点状态或清屏）；sourcePts 为源视频时间基。
        void WriteSubtitle(int sourceIndex, byte[] bytes, long sourcePts)
        {
            if (bytes.Length == 0)
                return;
            var outputIndex = writer.Map.Output[sourceIndex];
            if (writer.Ts is { } transport)
            {
                var time = writer.MapTime(sourcePts, videoTimeBase, outputIndex);
                var pid = rawInput->streams[sourceIndex]->id;
                if (!pgs.ContainsKey(sourceIndex))
                    transport.InsertPes(pid, TsSubtitlePes.CreateDvb(bytes, time));
                else
                    foreach (var pes in TsSubtitlePes.CreatePgs(bytes, time))
                        transport.InsertPes(pid, pes);
                return;
            }
            using var replacement = new Packet();
            AVPacket* raw = replacement;
            FFmpegException.Check(FF.av_new_packet(raw, bytes.Length));
            bytes.CopyTo(new Span<byte>(raw->data, raw->size));
            raw->stream_index = outputIndex;
            raw->pts = raw->dts = RemuxExportService.PgsSpliceTime(
                writer.MapTime(sourcePts, videoTimeBase, outputIndex), writer.LastDts(outputIndex));
            raw->pos = -1;
            raw->flags = 1;
            writer.Write(raw, outputIndex, strict: false, -1);
        }

        void WriteAudioPatch(AVPacket* packet, JoinerAudioTarget target, int sourceIndex, int outputIndex)
        {
            var samples = new AVRational { num = 1, den = target.Format.Rate };
            var timeBase = writer.Output->streams[outputIndex]->time_base;
            var offset = writer.MapTime(plan.StartPts, videoTimeBase, outputIndex);
            var start = Rescale(packet->pts, samples, timeBase);
            var duration = Rescale(packet->pts + packet->duration, samples, timeBase) - start;
            if (writer.Ts is not null && target.Format.Codec == AVCodecID.AV_CODEC_ID_AAC)
            {
                var data = AudioOutputChain.WithAdtsHeader(new ReadOnlySpan<byte>(packet->data, packet->size),
                    target.Format.Channels, target.Format.Rate);
                FF.av_packet_unref(packet);
                FFmpegException.Check(FF.av_new_packet(packet, data.Length));
                data.CopyTo(new Span<byte>(packet->data, data.Length));
            }
            packet->pts = packet->dts = offset + start;
            packet->duration = duration;
            packet->stream_index = outputIndex;
            packet->pos = -1;
            writer.Write(packet, outputIndex, strict: true, lastPositions.GetValueOrDefault(sourceIndex, -1));
        }

        void HandleOther(AVPacket* packet)
        {
            if (context.Joined)
                ValidateJoinedPacket(packet);
            var stream = rawInput->streams[packet->stream_index];
            var timeBase = stream->time_base;
            var outputIndex = writer.Map.Output[packet->stream_index];
            if (packet->pts == FF.AV_NOPTS_VALUE)
            {
                if (packet->dts == FF.AV_NOPTS_VALUE)
                    return;
                packet->pts = packet->dts;
            }
            if (packet->dts == FF.AV_NOPTS_VALUE)
                packet->dts = packet->pts;
            var subtitle = stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_SUBTITLE;
            if (audioPatches.TryGetValue(packet->stream_index, out var patch))
            {
                if (CompareTime(packet->pts, timeBase, plan.EndExclusive, videoTimeBase) >= 0)
                {
                    patch.Finish();
                    finishedStreams.Add(packet->stream_index);
                }
                else if (CompareTime(packet->pts, timeBase, plan.StartPts - context.Ticks(0.25), videoTimeBase) >= 0)
                    patch.Decode(packet);
                return;
            }
            if (plan.EndExclusive != long.MaxValue && CompareTime(packet->pts, timeBase, plan.EndExclusive, videoTimeBase) >= 0)
            {
                finishedStreams.Add(packet->stream_index);
                return;
            }
            var startsBefore = CompareTime(packet->pts, timeBase, plan.StartPts, videoTimeBase) < 0;
            if (subtitle && IsTextSubtitle(stream->codecpar->codec_id))
            {
                // 文字字幕裁剪到选择范围，规则与封装导出相同。
                var endTicks = packet->pts + Math.Max(0, packet->duration);
                if (CompareTime(endTicks, timeBase, plan.StartPts, videoTimeBase) <= 0)
                    return;
                var clipStart = startsBefore ? Rescale(plan.StartPts, videoTimeBase, timeBase) : packet->pts;
                var clipEnd = plan.EndExclusive == long.MaxValue ? endTicks
                    : Math.Min(endTicks, Rescale(plan.EndExclusive, videoTimeBase, timeBase));
                if (stream->codecpar->codec_id is AVCodecID.AV_CODEC_ID_ASS or AVCodecID.AV_CODEC_ID_SSA &&
                    (clipStart > packet->pts || clipEnd < endTicks))
                    RemuxExportService.ClipAssEffects(packet, (clipStart - packet->pts) * timeBase.num / (double)timeBase.den,
                        (endTicks - packet->pts) * timeBase.num / (double)timeBase.den);
                packet->pts = packet->dts = clipStart;
                packet->duration = Math.Max(0, clipEnd - clipStart);
            }
            else if (clipsDvdSubtitles && stream->codecpar->codec_id == AVCodecID.AV_CODEC_ID_DVD_SUBTITLE)
            {
                if (!ClipDvdSubtitle(packet, timeBase))
                    return;
            }
            else if (startsBefore && !pgs.ContainsKey(packet->stream_index))
            {
                // 首个保留的 LATM 帧可能沿用切点前的 StreamMuxConfig。
                if (writer.KeepNativeAudio is not null && stream->codecpar->codec_id == AVCodecID.AV_CODEC_ID_AAC_LATM)
                    writer.LatmReader(stream->id).TryRead(new ReadOnlySpan<byte>(packet->data, packet->size), out _, out _);
                return;
            }
            if (context.Joined && stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO &&
                !writer.RepairsAudio(outputIndex) && plan.EndExclusive != long.MaxValue && !JoinedAudioEndsBy(packet, stream, plan.EndExclusive, videoTimeBase))
                return;
            var isPgs = pgs.TryGetValue(packet->stream_index, out var pgsState);
            if (isPgs)
            {
                try
                {
                    // 显示集合按 PCS 的显示时间整体取舍：光盘按段分包，PCS 在前且时间最晚，其后的段更早，
                    // 起点落在集合内部时不能只复制其中几段；起点之前开始的集合已由起点补写的状态代替。
                    if (RemuxExportService.StartsPgsDisplaySet(new ReadOnlySpan<byte>(packet->data, packet->size)))
                    {
                        if (startsBefore)
                            pgsSetKept.Remove(packet->stream_index);
                        else
                            pgsSetKept.Add(packet->stream_index);
                    }
                    if (!pgsSetKept.Contains(packet->stream_index))
                        return;
                    if (PgsSubtitlePacket.Decompress(new ReadOnlySpan<byte>(packet->data, packet->size)) is { } decoded)
                        RemuxExportService.ReplaceData(packet, decoded);
                    if (packet->duration > 0 && plan.EndExclusive != long.MaxValue)
                        packet->duration = Math.Min(packet->duration, Rescale(plan.EndExclusive, videoTimeBase, timeBase) - packet->pts);
                    pgsState.State.Read(new ReadOnlySpan<byte>(packet->data, packet->size));
                }
                // 按传输包写出时，损坏的字幕与其他包一样原样保留；从下一个完整的显示集合重新跟踪状态。
                catch (RemuxExportException) when (writer.Ts is not null)
                {
                    pgs[packet->stream_index] = (new PgsSubtitleState(), []);
                }
                catch (RemuxExportException exception)
                {
                    throw new FrameAccurateExportException(FrameAccurateExportError.UnsupportedTrack, exception.Message);
                }
            }
            if (dvb.TryGetValue(packet->stream_index, out var dvbState))
                dvbState.State.Read(new ReadOnlySpan<byte>(packet->data, packet->size), packet->pts * (double)timeBase.num / timeBase.den);
            var outputTimeBase = writer.Output->streams[outputIndex]->time_base;
            packet->pts = writer.MapTime(packet->pts, timeBase, outputIndex);
            packet->dts = writer.MapTime(packet->dts, timeBase, outputIndex);
            // 起点补写的状态写在拼接时刻，其后首个集合的 DTS 可能更早：规则与重封装相同。按传输包写出时保留源时间戳。
            if (isPgs && writer.Ts is null)
                (packet->pts, packet->dts) = RemuxExportService.PgsTimestamps(packet->pts, packet->dts, writer.LastDts(outputIndex));
            if (stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO && audioDelay != 0)
            {
                // 音频延迟：各片段的音轨统一平移；提前到输出开头之前的声音不输出。
                var shift = Rescale(audioDelay, Ms, outputTimeBase);
                if (packet->dts + shift < 0)
                    return;
                packet->pts += shift;
                packet->dts += shift;
            }
            packet->duration = Rescale(packet->duration, timeBase, outputTimeBase);
            packet->stream_index = outputIndex;
            var sourcePosition = packet->pos;
            packet->pos = -1;
            writer.Write(packet, outputIndex, strict: !subtitle, sourcePosition);
        }

        // 把 DVD 字幕的显示时间裁剪到选择范围，规则与封装导出相同；范围内不显示时返回 false。
        bool ClipDvdSubtitle(AVPacket* packet, AVRational timeBase)
        {
            static double Seconds(long ticks, AVRational unit) => ticks * (double)unit.num / unit.den;
            // 保留到文件末尾时裁剪到文件结束；文件没有时长或时长偏短时，至少保留到字幕包自己的结束时间。
            var end = plan.EndExclusive == long.MaxValue
                ? Math.Max((Math.Max(0, rawInput->start_time) + rawInput->duration) / (double)FF.AV_TIME_BASE,
                    Seconds(packet->pts + packet->duration, timeBase))
                : Seconds(plan.EndExclusive, videoTimeBase);
            VobSubtitlePacket.Clipped? clipped;
            try
            {
                clipped = VobSubtitlePacket.Clip(new ReadOnlySpan<byte>(packet->data, packet->size),
                    Seconds(packet->pts, timeBase), Seconds(plan.StartPts, videoTimeBase), end);
            }
            catch (InvalidDataException)
            {
                throw new FrameAccurateExportException(FrameAccurateExportError.UnsupportedTrack, $"#{packet->stream_index}");
            }
            if (clipped is null)
                return false;
            RemuxExportService.ReplaceData(packet, clipped.Bytes);
            packet->pts = packet->dts = (long)Math.Round(clipped.Start * timeBase.den / timeBase.num);
            packet->duration = (long)Math.Round(clipped.Duration * timeBase.den / timeBase.num);
            return true;
        }

        // 编码器在收到首帧时打开，HEVC 的 HDR10 静态元数据可能只在画面的 SEI 中。
        void StartEncoder(long delta, bool refresh)
        {
            encoderActive = true;
            encodeDelta = delta;
            refreshEncoding = refresh;
            headRewriter = null;
            firstEncodedPacket = true;
            pendingDurations.Clear();
            encodedPts.Clear();
            encodedOutput = 0;
        }

        void DecodeAndEncode(AVPacket* packet, long lower)
        {
            var decodePacket = context.Hevc ? HevcDynamicHdrMetadata.Attach(packet, hdrPacket, context.LengthSize) : packet;
            var result = FF.avcodec_send_packet(decoder, decodePacket);
            if (result < 0 && result != FF.AVERROR_EOF)
                throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream,
                    FFmpegException.FromErrorCode(result).Message);
            while (true)
            {
                result = FF.avcodec_receive_frame(decoder, frame);
                if (result == FF.AVERROR_EAGAIN)
                    return;
                if (result == FF.AVERROR_EOF)
                {
                    while (reordered.Count > 0)
                        EncodeNext(lower);
                    return;
                }
                FFmpegException.Check(result);
                try
                {
                    AVFrame* raw = frame;
                    var pts = raw->pts != FF.AV_NOPTS_VALUE ? raw->pts : raw->best_effort_timestamp;
                    if (pts < lower)
                        continue;
                    if (phase == Phase.Done)
                    {
                        // 已写完终点：终点之前的画面此时才输出，说明晚于重排序缓冲，不能静默丢弃。
                        if (plan.EndPts is { } finalPts && pts <= finalPts)
                            throw new FrameAccurateExportException(FrameAccurateExportError.NonMonotonicTimestamp, "decoded");
                        continue;
                    }
                    if (reordered.Contains(pts) || encodedPts.Count > 0 && pts <= encodedPts[^1])
                        throw new FrameAccurateExportException(FrameAccurateExportError.NonMonotonicTimestamp, "decoded");
                    reordered.Add(pts, frame);
                }
                finally { frame.Unref(); }
                while (reordered.Count > ReorderedFrames.Depth && phase != Phase.Done)
                    EncodeNext(lower);
            }
        }

        // 按显示时间取出最早的解码画面送入编码器。
        void EncodeNext(long lower)
        {
            var (pts, next) = reordered.TakeFirst();
            using (next)
            {
                if (phase == Phase.Done)
                    return;
                AVFrame* raw = next;
                var upperExclusive = phase is Phase.Head or Phase.Leading && plan.HasCopy ? plan.CopyDisplayStart
                    : plan.EndPts is { } endPts ? endPts + 1 : long.MaxValue;
                if (pts >= upperExclusive)
                {
                    // 按显示时间取出：出现晚于终点的画面后，终点之前已到达的画面已全部编码。
                    if (phase == Phase.Tail || phase == Phase.Head && !plan.HasCopy)
                    {
                        FinishEncoder(plan.EndExclusive);
                        phase = Phase.Done;
                        reordered.Clear();
                    }
                    return;
                }
                if (encodedPts.Count > 0)
                {
                    pendingDurations[encodedPts[^1]] = pts - encodedPts[^1];
                    DrainEncoded();
                }
                else if (pts != lower && !(phase == Phase.Tail && plan.TailLosesPictures))
                    throw new FrameAccurateExportException(FrameAccurateExportError.FrameNotFound, lower.ToString());
                CheckSelectedFrame(pts);
                encodedPts.Add(pts);
                // 按输出包顺序还原源 PTS。MPEG-2 编码器接收帧序号，多源拼接时片头和片尾按统一时基编码。
                raw->pts = encoding.Mpeg2 ? encodedPts.Count - 1
                    : context.Joined ? Rescale(pts - lower, videoTimeBase, JoinedVideoTimeBase) : pts;
                // 只有逐行刷新衔接的 H.264 头段按完整的编码画面编码。
                if (!(refreshEncoding && context.Nal))
                    Crop(raw);
                // MPEG-2 的软下拉与隔行画面可在同一段中交替出现（电影与视频混编）：结束当前序列，按新画面另起一个序列。
                // 逐行刷新衔接的头段须与复制区属于同一序列，替换拼接视频时按目标的固定格式编码，都不能切换。
                var switchable = encoding.Mpeg2 && !refreshEncoding && context.PatchTarget is null;
                if (switchable && encoder is not null && !encoder.Accepts(raw))
                {
                    encoder.Send(null, WriteEncoded);
                    encoder.Dispose();
                    encoder = null;
                    firstEncodedPacket = true;
                }
                if (encoder is null)
                {
                    // 规划时判断有无重编码；判断遗漏时重编码画面会按源参数集解码，宁可报错。
                    if (encoding.HevcMp4 && encoding.HevcRenumbering is null)
                        throw new FrameAccurateExportException(FrameAccurateExportError.EncodeFailed, "parameter sets");
                    var target = refreshEncoding && context.Nal ? context.RefreshTarget : null;
                    var order = FieldOrder(raw);
                    encoder = switchable
                        ? OpenBoundaryEncoder(encoding, raw, null, order == AVFieldOrder.AV_FIELD_PROGRESSIVE ? null : order,
                            reordered.UpcomingPulldown(raw))
                        : OpenBoundaryEncoder(encoding, raw, target);
                    // 单源 HEVC 的带内参数集可在每段重编码时重新定义；共用配置或写入样本描述时则须与探测结果一致。
                    if ((context.Joined || !encoding.Hevc || encoding.HevcRenumbering is not null) &&
                        !encoder.ParameterSets.SequenceEqual(target is null ? encoding.EncodedParameterSets
                            : context.RefreshEncodedParameterSets, ByteArrayComparer.Instance))
                        throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, "encoder parameter sets");
                    if (target is not null)
                    {
                        var sets = new H264Splice.ParameterSets();
                        sets.AddAll(encoder.ParameterSets);
                        headRewriter = new H264RefreshSplice.HeadRewriter(target.Sps, target.Pps, sets, encoder.RefreshPps!,
                            context.RefreshPicStruct, context.RefreshTicksPerFrame);
                    }
                }
                var forceKey = false;
                if (context.PatchTarget is not null)
                {
                    // MKV 转封装为 TS 后仍可能只有毫秒精度。仅对落在毫秒网格上的相对 PTS 容许一毫秒舍入误差。
                    // 写包始终还原实际 PTS，不能逐帧累加舍入误差。
                    var frameIndex = encodedPts.Count - 1;
                    var expected = Rescale(frameIndex, framePeriod, videoTimeBase);
                    if (context.ExpectedStaticHdr is { } hdr && StaticHdr(raw) != hdr)
                        throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, "HDR metadata changed");
                    var relative = pts - lower;
                    var tolerance = isTs && relative % 90 == 0 ? 90 : 1;
                    if (Math.Abs(relative - expected) > tolerance || FieldOrder(raw) != encoding.FieldOrder ||
                        !JoinerTranscodeService.VideoFormat.From(encoding.Video).Matches(raw))
                        throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, "video patch format");
                    forceKey = frameIndex % patchKeyInterval == 0;
                }
                encoder.Send(raw, WriteEncoded, forceKey);
                encodedFrames++;
            }
        }

        void FinishEncoder(long endExclusive)
        {
            if (!encoderActive)
                return;
            if (encoder is null || encodedPts.Count == 0)
            {
                // 尾段的画面都解不出来：片段止于复制区。
                if (phase == Phase.Tail && plan.TailLosesPictures)
                {
                    encoderActive = false;
                    return;
                }
                throw new FrameAccurateExportException(FrameAccurateExportError.FrameNotFound, plan.StartPts.ToString());
            }
            pendingDurations[encodedPts[^1]] = Math.Max(1, endExclusive - encodedPts[^1]);
            encoder.Send(null, WriteEncoded);
            encoder.Dispose();
            encoder = null;
            encoderActive = false;
            DrainEncoded();
            if (encodedQueue.Count > 0)
                throw new FrameAccurateExportException(FrameAccurateExportError.EncodeFailed, "pending packets");
            if ((context.Joined || context.PatchTarget is not null) && encodedOutput != encodedPts.Count)
                throw new FrameAccurateExportException(FrameAccurateExportError.EncodeFailed, "missing encoded packet");
        }

        long LastEncodedEnd() => encodedPts.Count == 0 ? plan.StartPts
            : encodedPts[^1] + Math.Max(1, EstimateEnd(context, [], encodedPts[^1]) - encodedPts[^1]);

        // 编码输出可能早于下一帧到达，此时显示时长未知；排队到时长确定后再写出。
        // 不使用 B 帧，输出顺序等于输入顺序，按序取回源 PTS。
        void WriteEncoded(AVPacket* packet)
        {
            if (encodedOutput >= encodedPts.Count)
                throw new FrameAccurateExportException(FrameAccurateExportError.EncodeFailed, "unexpected packet");
            var sourcePts = encodedPts[encodedOutput++];
            var data = new ReadOnlySpan<byte>(packet->data, packet->size);
            // 逐行刷新衔接的头段：H.264 改写到源参数集上（TS 在首个画面前带内写源参数集），
            // MPEG-2 的序列头改为与源一致（同一序列）。
            byte[]? transformed = null;
            if (headRewriter is not null)
                transformed = RewriteHead(data, firstEncodedPacket && writer.InBandParameterSets ? context.OriginalParameterSets : null);
            else if (refreshEncoding && context.Mpeg2 && context.Mpeg2Sequence is { } sequence)
                transformed = VideoBitstream.AlignMpeg2Sequence(data, sequence);
            else if (encoding.HevcRenumbering is { } renumbering)
            {
                // HEVC MP4：切片改用改号后的参数集，带内参数集已在样本描述中。
                try
                {
                    transformed = renumbering.Rewrite(data);
                }
                catch (InvalidDataException exception)
                {
                    throw new FrameAccurateExportException(FrameAccurateExportError.EncodeFailed, exception.Message);
                }
            }
            if ((context.Joined || context.NativeJoin) && encoding.Hevc && firstEncodedPacket)
            {
                try
                {
                    ReadOnlySpan<byte> encoded = transformed is null ? data : transformed;
                    transformed = VideoBitstream.RewriteHevcSplice(encoded, 0, closeGop: false) ?? transformed;
                }
                catch (InvalidDataException exception)
                {
                    throw new FrameAccurateExportException(FrameAccurateExportError.EncodeFailed, exception.Message);
                }
            }
            if (transformed is not null)
                data = transformed;
            // H.264 的重编码参数集在全局头中，TS 需带内补到首个 IDR；HEVC 编码器已在码流中输出。
            List<byte[]>? prefix = headRewriter is null && writer.InBandParameterSets && encoding.Nal &&
                !encoding.Hevc && (firstEncodedPacket || context.PatchTarget is not null && (packet->flags & 1) != 0)
                ? encoding.EncodedParameterSets : null;
            // MPEG-2 重编码段接在已写出的画面之后：先结束上一序列，新序列从编码器输出的序列头开始。
            var restart = encoding.Mpeg2 && firstEncodedPacket && writer.LastVideoDts != FF.AV_NOPTS_VALUE;
            firstEncodedPacket = false;
            var queued = new Packet();
            try
            {
                AVPacket* raw = queued;
                if (restart)
                {
                    FFmpegException.Check(FF.av_new_packet(raw, data.Length + SequenceEndCode.Length));
                    var target = new Span<byte>(raw->data, raw->size);
                    SequenceEndCode.CopyTo(target);
                    data.CopyTo(target[SequenceEndCode.Length..]);
                    raw->flags = packet->flags;
                }
                else if (transformed is not null && prefix is null)
                {
                    FFmpegException.Check(FF.av_new_packet(raw, transformed.Length));
                    transformed.CopyTo(new Span<byte>(raw->data, raw->size));
                    raw->flags = packet->flags;
                }
                else if (prefix is null)
                {
                    FFmpegException.Check(FF.av_packet_ref(raw, packet));
                    // 只保留压缩数据与标志，编码器附带的统计等侧数据不写入输出。
                    FF.av_packet_side_data_free(&raw->side_data, &raw->side_data_elems);
                }
                else
                {
                    var size = VideoBitstream.AnnexBSize(data, 0, prefix);
                    FFmpegException.Check(FF.av_new_packet(raw, size));
                    VideoBitstream.WriteAnnexB(data, 0, false, prefix, new Span<byte>(raw->data, size));
                    raw->flags = packet->flags;
                }
                encodedQueue.Enqueue((queued, sourcePts));
            }
            catch
            {
                queued.Dispose();
                throw;
            }
            DrainEncoded();
        }

        byte[] RewriteHead(ReadOnlySpan<byte> data, IReadOnlyList<byte[]>? parameterSets)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(H264RefreshSplice.HeadRewriter.OutputBound(data, parameterSets));
            try
            {
                var length = headRewriter!.Rewrite(data, parameterSets, buffer);
                return buffer.AsSpan(0, length).ToArray();
            }
            catch (InvalidDataException exception)
            {
                throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, exception.Message);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        void DrainEncoded()
        {
            while (encodedQueue.TryPeek(out var item) && pendingDurations.Remove(item.Pts, out var duration))
            {
                encodedQueue.Dequeue();
                using (item.Packet)
                    writer.WriteOwned(item.Packet, item.Pts, item.Pts - encodeDelta, duration);
                lastVideoEnd = Math.Max(lastVideoEnd, item.Pts + duration);
            }
        }
    }
}

/// <summary>只转发写入、关闭时不关闭内部流的包装：调用方提供的输出流由调用方关闭。</summary>
internal sealed class NonClosingStream(Stream inner) : Stream
{
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => inner.Flush();
    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
