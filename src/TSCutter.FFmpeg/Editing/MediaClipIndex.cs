using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.Editing;
using TSCutter.Core.Media;
using TSCutter.FFmpeg.Media;

namespace TSCutter.FFmpeg.Editing;

/// <summary>所选视频流中的一帧（场对取第一场）：显示时间戳、包在文件中的字节位置、是否关键帧，以及关键包的内容签名。</summary>
public readonly record struct ClipFrame(long Pts, long Position, bool KeyFrame, PacketEndSignature Signature)
{
    internal long PacketDuration { get; init; }
    // 保留关键包在文件中的位置；GOP 的显示起点可能是稍后才解码的前导画面。
    internal TransportGopBoundary? TransportGop { get; init; }
    internal long? HevcGroupStart { get; init; }
    // 用作出点且显示时间已提前到前导画面时，关键帧本身的显示时间。
    internal long? EndKeyPts { get; init; }
    internal long? RecoveredHevcPesPosition { get; init; }
    internal long TransportPosition => RecoveredHevcPesPosition ?? Position;
}

internal readonly record struct TransportJoinDecision(int ContextPictures,
    (JoinerExportError Code, string Diagnostic)? Refusal = null);

/// <summary>
/// 按时间定位剪辑点所需的视频帧，与桌面端预览的时间轴一致：时间轴原点是首个关键包的 PTS，
/// 秒数 =（PTS − 原点）× 视频流时间基，时长取视频流时长（没有时取容器估算的时长）。
/// 关键帧剪辑按切点用途查找相邻关键帧，帧精确剪辑按显示时间戳选帧。Joiner 还会检查 TS 的 GOP 边界。
/// 打开时只探测开头的关键包，查询时按需读取目标附近的视频包；验证 GOP 或查找末帧时会扩大读取范围。
/// </summary>
public sealed class MediaClipIndex : IDisposable
{
    /// <summary>最近读取的片段数；剪辑的起止点与相邻关键帧通常落在同一片段内。</summary>
    private const int CachedWindows = 8;

    /// <summary>打开时读取开头关键包的范围（秒），用来估算关键帧间隔。</summary>
    private const double KeyFrameProbeSeconds = 10;

    private readonly string path;
    private readonly PreviewStreamSelection? selection;
    private readonly int? videoPid;
    private readonly int? programId;
    private readonly CancellationToken token;
    private readonly long initialMargin;
    private readonly List<Window> windows = [];
    private readonly bool parseFields;
    private readonly bool forJoiner;
    private readonly AVCodecID? joinCodec;
    private readonly Dictionary<long, bool> verifiedIntra = [];
    private bool InspectGops => joinCodec is AVCodecID.AV_CODEC_ID_H264 or AVCodecID.AV_CODEC_ID_HEVC or AVCodecID.AV_CODEC_ID_MPEG2VIDEO;
    private MediaInputFile input;
    private H264Splice.ParameterSets? sets;
    private int lengthSize;

    private readonly record struct FieldPair(long FirstPts, long SecondPts);

    /// <summary>
    /// 一段连续读取的帧：从定位后的第一个关键帧（从文件开头读取时为第一个包）到目标之后的下一个关键帧及其前置画面。
    /// 对早于 <see cref="EndKeyPts"/> 的时刻，所有查询都能在其中得到与整片相同的结果。
    /// </summary>
    private sealed record Window(ClipFrame[] Frames, ClipFrame[] KeyFrames, FieldPair[] FieldPairs, bool FromStart, long EndKeyPts)
    {
        public bool Covers(long pts) => (FromStart || KeyFrames.Length > 0 && KeyFrames[0].Pts <= pts) && pts < EndKeyPts;
    }

    private MediaClipIndex(string path, PreviewStreamSelection? selection, int? videoPid, int? programId,
        CancellationToken token, long? margin = null, bool forJoiner = false)
    {
        this.path = path;
        this.selection = selection;
        this.videoPid = videoPid;
        this.programId = programId;
        this.token = token;
        this.forJoiner = forJoiner;
        input = OpenInput(out var video);
        try
        {
            SourcePath = path;
            VideoIndex = video.Index;
            VideoPid = video.Id;
            FormatName = input.InputFormat?.Name ?? "";
            ProgramId = programId ?? input.Programs.Where(program => program.ContainsStream(video.Index))
                .Select(program => (int?)program.Id).FirstOrDefault();
            TimeBase = video.TimeBase;
            OrdinaryHevc = forJoiner && !IsTransportStream && video.Codecpar?.CodecId == AVCodecID.AV_CODEC_ID_HEVC;
            parseFields = video.Codecpar is { CodecId: AVCodecID.AV_CODEC_ID_H264 };
            if (forJoiner && IsTransportStream)
                joinCodec = video.Codecpar?.CodecId;
            ResetFieldParser(video);
            (OriginPts, var gap) = ProbeKeyFrames();
            Duration = ResolveDuration(video);
            var second = TimeBase.num > 0 ? Math.Max(1, TimeBase.den / TimeBase.num) : 1;
            initialMargin = margin ?? Math.Max(second, gap * 2);
        }
        catch
        {
            input.Dispose();
            throw;
        }
    }

    public string SourcePath { get; }
    public int VideoIndex { get; }
    /// <summary>视频流的流 ID（TS 中为 PID）。</summary>
    public int VideoPid { get; }
    /// <summary>视频流所属的第一个节目（TS），没有节目时为 null。</summary>
    public int? ProgramId { get; }
    public string FormatName { get; }
    public AVRational TimeBase { get; }
    /// <summary>时间轴原点：首个关键包的 PTS。</summary>
    public long OriginPts { get; }
    /// <summary>时间轴时长（秒），与桌面端相同。</summary>
    public double Duration { get; }
    public bool IsTransportStream => FormatName == "mpegts";
    internal bool OrdinaryHevc { get; }
    /// <summary>H.264 时判断关键帧剪辑终点画面是否还有第二场，交给 TS 终点定位；其他编码为 null。</summary>
    public TsClipBoundaryResolver.FieldContinuation? FieldContinuation { get; private set; }

    public double Seconds(long pts) => (pts - OriginPts) * TimeBase.num / (double)TimeBase.den;

    /// <summary>Joiner 按相邻帧的 PTS 差计算显示时长。末帧优先用包时长，缺失时用前一帧的显示间隔。</summary>
    internal long DisplayDuration(ClipFrame frame)
    {
        if (FrameAtOrAfter(frame.Pts + 1) is { } next)
            return next.Pts - frame.Pts;
        if (frame.PacketDuration > 0)
        {
            var fields = Read(frame.Pts).FieldPairs.FirstOrDefault(pair => pair.FirstPts == frame.Pts);
            return frame.PacketDuration + Math.Max(0, fields.SecondPts - fields.FirstPts);
        }
        return FrameAtOrBefore(frame.Pts - 1) is { } previous ? frame.Pts - previous.Pts : 0;
    }

    public long ToPts(double seconds) => (long)Math.Round(seconds * TimeBase.den / TimeBase.num) + OriginPts;

    /// <summary>以 90 kHz 表示的时间戳（TS 的时间基本身就是 90 kHz）。</summary>
    public long Pts90k(long pts) => TimeBase.num * 90_000L == TimeBase.den
        ? pts
        : (long)Math.Round(pts * 90_000.0 * TimeBase.num / TimeBase.den);

    /// <summary>
    /// 打开 <paramref name="path"/> 并定位所选视频流。视频流按 <paramref name="selection"/>（保存的预览轨道）、
    /// <paramref name="videoPid"/> 或 <paramref name="programId"/> 选择；都未指定时取第一个非封面视频流，与桌面端打开文件时相同。
    /// 文件在释放前保持打开。
    /// </summary>
    public static MediaClipIndex Open(string path, PreviewStreamSelection? selection = null, int? videoPid = null,
        int? programId = null, CancellationToken token = default) =>
        new(path, selection, videoPid, programId, token);

    internal static MediaClipIndex OpenForJoiner(string path, PreviewStreamSelection selection, CancellationToken token) =>
        new(path, selection, null, null, token, forJoiner: true);

    /// <summary>以指定的预读余量（时间基单位）打开，供测试在短素材上走定位读取的路径。</summary>
    internal static MediaClipIndex Open(string path, long initialMargin) =>
        new(path, null, null, null, CancellationToken.None, Math.Max(1, initialMargin));

    /// <summary>不晚于 <paramref name="pts"/> 的最后一个关键帧；之前没有关键帧时返回第一个关键帧。</summary>
    public ClipFrame KeyFrameAtOrBefore(long pts)
    {
        var keyFrames = Read(pts).KeyFrames;
        return keyFrames[Math.Max(0, UpperBound(keyFrames, pts) - 1)];
    }

    /// <summary>晚于 <paramref name="pts"/> 的第一个关键帧；没有时返回 null。</summary>
    public ClipFrame? KeyFrameAfter(long pts)
    {
        var keyFrames = Read(pts).KeyFrames;
        var index = UpperBound(keyFrames, pts);
        return index < keyFrames.Length ? keyFrames[index] : null;
    }

    /// <summary>显示时间戳不早于 <paramref name="pts"/> 的第一帧；没有时返回 null。场对按一帧计，落在第二场时间上的时刻取下一帧。</summary>
    public ClipFrame? FrameAtOrAfter(long pts)
    {
        var frames = Read(pts).Frames;
        var index = LowerBound(frames, pts);
        return index < frames.Length ? frames[index] : null;
    }

    /// <summary>显示时间戳不晚于 <paramref name="pts"/> 的最后一帧；没有时返回 null。</summary>
    public ClipFrame? FrameAtOrBefore(long pts)
    {
        var frames = Read(pts).Frames;
        var index = UpperBound(frames, pts) - 1;
        return index >= 0 ? frames[index] : null;
    }

    /// <summary>接缝预览先定位到估算的片尾附近，再读到文件末尾以确定最后一帧。</summary>
    internal ClipFrame PreviewLastFrame(long estimatedEndPts) => Read(estimatedEndPts, toEnd: true).Frames[^1];

    /// <summary>将场对显示区间内的时间戳（例如第二场的 PTS）换为该帧第一场的 PTS，其他时间戳原样返回。</summary>
    internal long ResolveFramePts(long pts)
    {
        if (!parseFields)
            return pts;
        var window = Read(pts);
        var fieldPairs = window.FieldPairs;
        int low = 0, high = fieldPairs.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (fieldPairs[middle].FirstPts <= pts)
                low = middle + 1;
            else
                high = middle;
        }
        if (low == 0)
            return pts;

        var pair = fieldPairs[low - 1];
        // 两场共用一段显示时间；分数帧率下，两个场的间隔可以相差一个时间基单位。
        if (pts - pair.SecondPts > pair.SecondPts - pair.FirstPts)
            return pts;
        var next = UpperBound(window.Frames, pair.FirstPts);
        return next == window.Frames.Length || window.Frames[next].Pts > pts ? pair.FirstPts : pts;
    }

    // previous 为 null 表示无须检查接缝（首段或只检查复制区的配置）；若仅 End 为 null，则上一段没有可供核验的出点。
    internal static TransportJoinDecision AssessTransportJoin(ClipFrame first, ref string? transportConfig,
        (ClipFrame? End, bool AllowVerification)? previous = null)
    {
        var config = first.TransportGop?.Configuration;
        transportConfig ??= config;
        if (config != transportConfig)
            return new(0, (JoinerExportError.TransportConfiguration, "the active video parameter sets differ at the TS splice."));
        if (previous is not { } prior || first.TransportGop?.Continuity is not { } incoming)
            return default;

        var outgoing = prior.End?.TransportGop;
        return incoming.Assess(outgoing?.Configuration == config ? outgoing?.Continuity : null, prior.AllowVerification);
    }

    internal ClipFrame? FindTransportKey(long pts, bool forward, bool forStart)
    {
        var before = KeyFrameAtOrBefore(pts);
        ClipFrame? candidate = forward && before.Pts < pts ? KeyFrameAfter(pts) : before;
        // 目标可能落在下一个关键包的前导画面上。查找不晚于目标的显示边界时，不能只看关键包的 PTS。
        if (!forward && InspectGops && before.Pts < pts && KeyFrameAfter(pts) is { } next && DisplayBoundary(next) <= pts)
            candidate = next;
        for (var attempts = 0; attempts < 16 && candidate is { } frame; attempts++)
        {
            var display = DisplayBoundary(frame);
            if ((forward ? display >= pts : display <= pts) && IsTransportJoinBoundary(frame, forward: forStart))
                return frame with { Pts = display, EndKeyPts = forStart || display == frame.Pts ? null : frame.Pts };
            if (forward)
                candidate = KeyFrameAfter(frame.Pts);
            else
            {
                var previous = KeyFrameAtOrBefore(frame.Pts - 1);
                candidate = previous.Pts < frame.Pts ? previous : null;
            }
        }
        return null;

        // 入点位于闭合 GOP 时保留前导画面，位于开放 GOP 时丢弃前导画面；出点始终设在整个 GOP 之前。
        long DisplayBoundary(ClipFrame frame) => frame.TransportGop is { } group && (!forStart || !group.Open)
            ? group.FirstDisplayPts : frame.Pts;
    }

    internal bool IsTransportJoinBoundary(ClipFrame frame, bool forward)
    {
        if (frame.TransportPosition < 0 || frame.TransportGop is not { } group)
            return false;
        if (group.Continuity is not { } continuity)
        {
            if (!forward || !group.VerifyIntra)
                return true;
            if (!verifiedIntra.TryGetValue(frame.Pts, out var verified))
                verifiedIntra[frame.Pts] = verified = FrameAccurateExportService.VerifyTransportIntra(input, VideoIndex, frame.Pts, token);
            return verified;
        }
        if (!forward && !continuity.CanEndPreviousRange || ProgramId is not { } programId)
            return false;

        // AVPacket.pos 必须是实际 AVS PES 的起点，并且该位置之前已有生效的 PAT/PMT。
        // 纯二进制裁出的文件可能先出现视频，不能用切点之后的表倒推视频的节目归属。
        using var source = TsJoinService.OpenSource(MediaFileAccessHost.Current, SourcePath);
        var layout = TsPacketLayout.Detect(source, token);
        layout.EnsureSupported(standardOnly: true);
        if (frame.Position <= layout.PacketOffset ||
            frame.Position > source.Length - TsPacket.Size)
            return false;
        Span<byte> packet = stackalloc byte[TsPacket.Size];
        source.Position = frame.Position;
        source.ReadExactly(packet);
        var info = TsPacketParser.Parse(packet);
        if (!info.IsValid || info.TransportError || info.ScramblingControl != 0 ||
            !info.HasPayload || !info.PayloadStart || info.Pid != VideoPid)
            return false;
        var pes = packet[info.PayloadOffset..];
        if (!TsTimestampFieldCodec.HasValidPesTimestampHeader(pes, out _) || pes[3] is < 0xE0 or > 0xEF ||
            TsTimestampFieldCodec.ReadPesTimestamp(pes.Slice(9, 5)) != (Pts90k(frame.Pts) & ((1L << 33) - 1)))
            return false;
        var payloadOffset = 9 + pes[8];
        if (payloadOffset > pes.Length || AvsGopJoinProbe.ReadSequencePrefix(pes[payloadOffset..]) != continuity.SequencePrefix)
            return false;
        var tables = new TsProgramTableTracker(new TsCheckResult { FilePath = SourcePath, FileSize = source.Length }, seedStreams: false);
        return tables.LocateAsync(source, layout, frame.Position, programId, token).AsTask().GetAwaiter().GetResult() &&
               tables.Programs.TryGetValue(programId, out var program) &&
               program.StreamDefinitions.TryGetValue(VideoPid, out var definition) && definition.StreamType == AvsGopJoinProbe.StreamType(joinCodec);
    }

    public void Dispose() => input.Dispose();

    private MediaInputFile OpenInput(out MediaStream video)
    {
        var file = MediaInputFile.Open(path, () => token.IsCancellationRequested);
        try
        {
            file.LoadStreamInfo();
            video = ResolveVideo(file, selection, videoPid, programId);
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 与桌面端相同：取视频流时长，没有时取容器估算的时长。FLV 缺少流时长时读取文件尾的时间戳，
    /// 补足未知时长，或修正把末尾时间戳误当成时长的值。
    /// </summary>
    private double ResolveDuration(MediaStream video)
    {
        var duration = TimelineDuration.Resolve(video.Duration, TimeBase.num, TimeBase.den, input.Duration).Seconds;
        if (!input.IsFlv || video.Duration > 0 ||
            FlvTimestampUtil.TryReadFinalTimestamp(path, token.ThrowIfCancellationRequested) is not { } end)
            return duration;
        return (input.Duration <= 0 || input.Duration == end * 1000) && OriginPts >= 0 &&
               TimeBase.num == 1 && TimeBase.den == 1000 && end > OriginPts
            ? (end - OriginPts) / 1000.0
            : duration;
    }

    private unsafe void ResetFieldParser(MediaStream video)
    {
        if (!parseFields)
            return;
        AVCodecParameters* codec = video.Codecpar!;
        sets = new H264Splice.ParameterSets();
        var nals = new List<byte[]>();
        lengthSize = VideoBitstream.ReadParameterSets(new ReadOnlySpan<byte>(codec->extradata, codec->extradata_size),
            hevc: false, nals);
        sets.AddAll(nals);
        FieldContinuation = H264Splice.FieldContinuation(new ReadOnlySpan<byte>(codec->extradata, codec->extradata_size));
    }

    /// <summary>
    /// 从开头读到首个关键包确定时间轴原点，与桌面端打开文件时相同；之后最多再读 <see cref="KeyFrameProbeSeconds"/> 秒，
    /// 由第二个关键包估算关键帧间隔，作为定位时向前预读的余量。
    /// </summary>
    private (long Origin, long Gap) ProbeKeyFrames()
    {
        long? origin = null;
        var probe = (long)Math.Ceiling(KeyFrameProbeSeconds * TimeBase.den / Math.Max(1, TimeBase.num));
        foreach (var packet in input.ReadPackets())
        {
            token.ThrowIfCancellationRequested();
            if (packet.StreamIndex != VideoIndex || !IsTimelinePts(packet.Pts))
                continue;
            if (origin is { } first && packet.Pts - first > probe)
                break;
            if ((packet.Flags & 1) == 0)
                continue;
            if (origin is not { } start)
                origin = packet.Pts;
            else if (packet.Pts > start)
                return (start, packet.Pts - start);
        }
        token.ThrowIfCancellationRequested();
        return origin is { } value ? (value, 0) : throw new InvalidDataException("The video has no keyframes.");
    }

    /// <summary>
    /// 包时间戳能否放上时间轴，与桌面端相同（<see cref="TimelinePts.IsUsable"/>）：TS 中回绕前的负时间戳保留，
    /// 其他容器跳过负时间戳（编辑列表裁掉的前置画面）。
    /// </summary>
    private bool IsTimelinePts(long pts) => TimelinePts.IsUsable(pts, IsTransportStream);

    /// <summary>
    /// 取覆盖 <paramref name="target"/> 的片段：先查最近读取的片段，否则定位到目标之前读取。
    /// 落点之后到目标为止没有关键帧时加倍向前预读的余量，余量越过时间轴原点后从文件开头读取。
    /// </summary>
    private Window Read(long target, bool toEnd = false)
    {
        foreach (var cached in windows)
            if (cached.Covers(target) && (!toEnd || cached.EndKeyPts == long.MaxValue))
                return cached;

        // 查找末帧时，所有定位重试共用同一个包数上限，避免时长未知时扫描并缓存整段长录像。
        int? tailPacketBudget = toEnd ? 16_384 : null;
        var margin = initialMargin;
        Window? window = null;
        while (window is null)
        {
            token.ThrowIfCancellationRequested();
            if (target - margin <= OriginPts)
            {
                window = ReadFromStart(target, ref tailPacketBudget);
                break;
            }
            try
            {
                input.SeekFrame(target - margin, VideoIndex);
                window = Scan(target, fromStart: false, ref tailPacketBudget);
            }
            catch (FFmpegException) when (!token.IsCancellationRequested)
            {
                window = ReadFromStart(target, ref tailPacketBudget);
                break;
            }
            margin = margin > long.MaxValue / 4 ? long.MaxValue / 2 : margin * 2;
        }

        if (windows.Count == CachedWindows)
            windows.RemoveAt(0);
        windows.Add(window);
        return window;
    }

    private Window ReadFromStart(long target, ref int? tailPacketBudget)
    {
        input.Dispose();
        input = OpenInput(out var video);
        if (video.Index != VideoIndex)
            throw new InvalidDataException("The selected video track is not available.");
        return Scan(target, fromStart: true, ref tailPacketBudget)
               ?? throw new InvalidDataException("The video has no keyframes.");
    }

    /// <summary>
    /// 从当前读取位置向后读：定位后跳过第一个关键包之前的包（从开头读取时全部保留），
    /// 通常读到目标之后的第一个关键包及其前导画面。Joiner 验证 GOP 时还要继续读取后续画面。
    /// H.264 的第二场不计为一帧；定位后读到的第一个包无法判断是否第二场，不作为片段起点。
    /// 片段内没有不晚于目标的关键帧时返回 null。
    /// </summary>
    private unsafe Window? Scan(long target, bool fromStart, ref int? tailPacketBudget)
    {
        var toEnd = tailPacketBudget.HasValue;
        var frames = new List<ClipFrame>();
        var fields = new List<FieldPair>();
        var gops = InspectGops ? new TransportGopProbe(joinCodec!.Value, frames) : null;
        var maxLookAhead = ToPts(FrameAccurateExportService.MaxReencodeSeconds) - OriginPts;
        var avs = AvsGopJoinProbe.StreamType(joinCodec) == 0 ? null : new AvsGopJoinProbe(joinCodec!.Value, fromStart);
        List<(int Frame, int Picture)>? avsKeys = avs is null ? null : [];
        var hevcKey = -1;
        var firstAvsKey = -1;
        var endAvsPicture = -1;
        var atEof = true;
        List<H264Splice.Mmco> scratch = [];
        H264Splice.PictureInfo? firstField = null;
        long firstFieldPts = 0;
        var started = fromStart;
        var readBefore = false;
        long? endKey = null;
        var endKeyPts = long.MaxValue;
        foreach (var packet in input.ReadPackets())
        {
            token.ThrowIfCancellationRequested();
            if (toEnd && tailPacketBudget-- == 0)
                throw JoinerExportFailure.WithJoinerError(new InvalidDataException(SourcePath),
                    JoinerExportError.FrameUnavailable, SourcePath);
            if (packet.StreamIndex != VideoIndex)
                continue;
            var usablePts = IsTimelinePts(packet.Pts);
            AVPacket* raw = packet;
            var avsPicture = avs?.Observe(new ReadOnlySpan<byte>(raw->data, raw->size),
                usablePts ? packet.Pts : long.MinValue, packet.Position, (packet.Flags & 2) != 0) ?? -1;
            if (avs is not null && endAvsPicture >= 0 && avsPicture - endAvsPicture >= avs.LookAhead)
            {
                endKeyPts = endKey!.Value;
                atEof = false;
                break;
            }
            if (!usablePts)
            {
                gops?.Invalidate();
                continue;
            }
            var secondField = false;
            var parsedPicture = sets is null;
            if (sets is not null)
            {
                if (H264Splice.ReadPicture(new ReadOnlySpan<byte>(raw->data, raw->size), lengthSize, sets, scratch) is { } picture)
                {
                    parsedPicture = true;
                    var needsSecondField = firstField is not null;
                    secondField = H264Splice.IsSecondField(picture, ref firstField);
                    if (needsSecondField && !secondField)
                        gops?.Invalidate();
                    if (secondField)
                    {
                        if (started && packet.Pts > firstFieldPts)
                            fields.Add(new FieldPair(firstFieldPts, packet.Pts));
                    }
                    else if (firstField is not null)
                        firstFieldPts = packet.Pts;
                }
            }
            var key = (packet.Flags & 1) != 0;
            if (!secondField)
            {
                // Joiner 要读完整个 GOP，检查是否还有前导画面，以及显示时间是否跨越 GOP 边界。
                if (endKey is { } stop && packet.Pts > stop && (gops is null || key || packet.Pts - stop > maxLookAhead))
                {
                    if (!key)
                        gops?.Invalidate(); // 限制额外扫描范围；读不完整个 GOP 时禁用该切点。
                    endKeyPts = stop;
                    if (avs is not null)
                        continue; // 仍需读完 AVS 的参考窗口，但这些帧不属于当前显示索引区间。
                    break;
                }
                if (!started && key && (sets is null || readBefore))
                {
                    // 定位后首个 AVS 关键包之前可能缺少序列头，须从该包开始为出点验证留足回看范围，
                    // 否则短 GOP 的出点能否使用会取决于缓存是否命中。回看范围不足时由 Read 从更早的位置重试。
                    if (avs is not null)
                    {
                        if (packet.Pts > target)
                            return null;
                        if (firstAvsKey < 0)
                            firstAvsKey = avsPicture;
                    }
                    started = avs is null || avsPicture - firstAvsKey >= avs.LookBehind;
                }
                if (started)
                {
                    if (key)
                    {
                        avsKeys?.Add((frames.Count, avsPicture));
                        if (OrdinaryHevc)
                            hevcKey = frames.Count;
                    }
                    else if (hevcKey >= 0 && packet.Pts < frames[hevcKey].Pts)
                    {
                        // MP4/MKV 的 HEVC 关键包可能后跟更早显示的 RADL/RASL。保留关键包位置供解复用器定位。
                        var anchor = frames[hevcKey];
                        frames[hevcKey] = anchor with { HevcGroupStart = Math.Min(anchor.HevcGroupStart ?? anchor.Pts, packet.Pts) };
                    }
                    frames.Add(new ClipFrame(packet.Pts, packet.Position, key, key ? packet.EndSignature : default)
                    {
                        RecoveredHevcPesPosition = forJoiner ? input.RecoveredHevcPesPosition : null,
                        PacketDuration = forJoiner ? raw->duration : 0
                    });
                    gops?.Observe(new ReadOnlySpan<byte>(raw->data, raw->size), !parsedPicture || (packet.Flags & 2) != 0);
                    if (!toEnd && key && endKey is null && packet.Pts > target)
                    {
                        endKey = packet.Pts;
                        endAvsPicture = avsPicture;
                    }
                }
            }
            else if ((packet.Flags & 2) != 0)
                gops?.Invalidate();
            readBefore = true;
        }
        token.ThrowIfCancellationRequested();
        if (endKeyPts == long.MaxValue && firstField is not null)
            gops?.Invalidate();
        gops?.Complete();

        if (avs is not null && avsKeys is not null)
            foreach (var (frame, picture) in avsKeys)
                frames[frame] = frames[frame] with { TransportGop = avs.FindBoundary(picture, atEof) };

        var ordered = frames.OrderBy(frame => frame.Pts).ToArray();
        var keyFrames = ordered.Where(frame => frame.KeyFrame).ToArray();
        if (keyFrames.Length == 0 || !fromStart && keyFrames[0].Pts > target)
            return null;
        return new Window(ordered, keyFrames, fields.OrderBy(pair => pair.FirstPts).ToArray(), fromStart, endKeyPts);
    }

    private static int LowerBound(ClipFrame[] items, long pts)
    {
        int low = 0, high = items.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (items[middle].Pts < pts) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    private static int UpperBound(ClipFrame[] items, long pts)
    {
        int low = 0, high = items.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (items[middle].Pts <= pts) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    /// <summary>
    /// 按保存的预览轨道找回视频流：TS 按 PID 匹配（流序号可能变化），其他容器按流序号并核对流 ID；
    /// 记录的节目或轨道已不存在时抛出 <see cref="InvalidDataException"/>。未指定时取第一个非封面视频流，
    /// 没有时抛出 <see cref="NoVideoTrackException"/>。
    /// </summary>
    public static MediaStream ResolveVideo(FormatContext context, PreviewStreamSelection? selection, int? videoPid = null,
        int? programId = null)
    {
        var videos = context.Streams.Where(stream => stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_VIDEO);
        if (videoPid is { } pid)
        {
            var byPid = videos.Where(stream => stream.Id == pid && !stream.IsAttachedPicture &&
                (programId is not { } id || context.Programs.Any(program => program.Id == id && program.ContainsStream(stream.Index))))
                .ToArray();
            return byPid.Length == 1 ? byPid[0] : throw new InvalidDataException("The selected video track is not available.");
        }
        if (selection is null)
        {
            if (programId is { } id)
            {
                var programs = context.Programs.Where(item => item.Id == id).ToArray();
                if (programs.Length == 0)
                    throw new InvalidDataException("The selected program is not available.");
                var program = programs[0];
                var programVideos = videos.Where(stream => program.ContainsStream(stream.Index) && !stream.IsAttachedPicture)
                    .ToArray();
                return programVideos.Length > 0
                    ? programVideos[0]
                    : throw new InvalidDataException("The selected program has no video track.");
            }
            foreach (var stream in context.Streams)
                if (stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_VIDEO && !stream.IsAttachedPicture)
                    return stream;
            throw new NoVideoTrackException();
        }

        var candidates = videos;
        if (selection.ProgramId is { } selectedProgram)
        {
            var programs = context.Programs.Where(program => program.Id == selectedProgram).ToArray();
            if (programs.Length != 1)
                throw new InvalidDataException("The selected program is no longer available.");
            candidates = candidates.Where(stream => programs[0].ContainsStream(stream.Index));
        }

        var matches = candidates.Where(stream => stream.Id == selection.StreamId &&
            (context.InputFormat?.Name == "mpegts" || stream.Index == selection.StreamIndex)).ToArray();
        if (matches.Length != 1)
            throw new InvalidDataException("The selected video track is no longer available.");
        return matches[0];
    }
}

/// <summary>文件没有视频轨。封面图片不算视频。</summary>
public sealed class NoVideoTrackException() : InvalidOperationException("The file has no video track.");
