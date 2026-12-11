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
public readonly record struct ClipFrame(long Pts, long Position, bool KeyFrame, PacketEndSignature Signature);

/// <summary>
/// 按时间定位剪辑点所需的视频帧，与桌面端预览的时间轴一致：时间轴原点是首个关键包的 PTS，
/// 秒数 =（PTS − 原点）× 视频流时间基，时长取视频流时长（没有时取容器估算的时长）。
/// 关键帧剪辑的起点取不晚于目标时刻的关键帧，终点的 TS 字节位置由其关键包签名确定；帧精确剪辑按每一帧的显示时间戳选择画面。
/// 与桌面端相同，不读取整个文件：打开时只读到开头的关键包，每次查询从目标之前的关键帧读到目标之后的下一个关键帧为止，只看所选视频流的包。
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
        CancellationToken token, long? margin = null)
    {
        this.path = path;
        this.selection = selection;
        this.videoPid = videoPid;
        this.programId = programId;
        this.token = token;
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
            parseFields = video.Codecpar is { CodecId: AVCodecID.AV_CODEC_ID_H264 };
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
    /// <summary>H.264 时判断关键帧剪辑终点画面是否还有第二场，交给 TS 终点定位；其他编码为 null。</summary>
    public TsClipBoundaryResolver.FieldContinuation? FieldContinuation { get; private set; }

    public double Seconds(long pts) => (pts - OriginPts) * TimeBase.num / (double)TimeBase.den;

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
        if (FormatName is not ("flv" or "live_flv") || video.Duration > 0 ||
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
    private Window Read(long target)
    {
        foreach (var cached in windows)
            if (cached.Covers(target))
                return cached;

        var margin = initialMargin;
        Window? window = null;
        while (window is null)
        {
            token.ThrowIfCancellationRequested();
            if (target - margin <= OriginPts)
            {
                window = ReadFromStart(target);
                break;
            }
            try
            {
                input.SeekFrame(target - margin, VideoIndex);
                window = Scan(target, fromStart: false);
            }
            catch (FFmpegException) when (!token.IsCancellationRequested)
            {
                window = ReadFromStart(target);
                break;
            }
            margin = margin > long.MaxValue / 4 ? long.MaxValue / 2 : margin * 2;
        }

        if (windows.Count == CachedWindows)
            windows.RemoveAt(0);
        windows.Add(window);
        return window;
    }

    private Window ReadFromStart(long target)
    {
        input.Dispose();
        input = OpenInput(out var video);
        if (video.Index != VideoIndex)
            throw new InvalidDataException("The selected video track is not available.");
        return Scan(target, fromStart: true)
               ?? throw new InvalidDataException("The video has no keyframes.");
    }

    /// <summary>
    /// 从当前读取位置向后读：定位后跳过第一个关键包之前的包（从开头读取时全部保留），
    /// 读到目标之后的第一个关键包，再读完显示时间早于它的前置画面（遇到显示时间晚于它的画面为止）。
    /// H.264 的第二场不计为一帧；定位后读到的第一个包无法判断是否第二场，不作为片段起点。
    /// 片段内没有不晚于目标的关键帧时返回 null。
    /// </summary>
    private unsafe Window? Scan(long target, bool fromStart)
    {
        var frames = new List<ClipFrame>();
        var fields = new List<FieldPair>();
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
            if (packet.StreamIndex != VideoIndex || !IsTimelinePts(packet.Pts))
                continue;
            var secondField = false;
            if (sets is not null)
            {
                AVPacket* raw = packet;
                if (H264Splice.ReadPicture(new ReadOnlySpan<byte>(raw->data, raw->size), lengthSize, sets, scratch) is { } picture)
                {
                    secondField = H264Splice.IsSecondField(picture, ref firstField);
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
                if (endKey is { } stop && packet.Pts > stop)
                {
                    endKeyPts = stop;
                    break;
                }
                if (!started && key && (sets is null || readBefore))
                    started = true;
                if (started)
                {
                    frames.Add(new ClipFrame(packet.Pts, packet.Position, key, key ? packet.EndSignature : default));
                    if (key && endKey is null && packet.Pts > target)
                        endKey = packet.Pts;
                }
            }
            readBefore = true;
        }
        token.ThrowIfCancellationRequested();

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
    /// 记录的节目或轨道已不存在时抛出 <see cref="InvalidDataException"/>。未指定时取第一个非封面视频流。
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
            return context.GetVideoStream();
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
