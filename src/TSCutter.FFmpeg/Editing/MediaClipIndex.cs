using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Media;

namespace TSCutter.FFmpeg.Editing;

/// <summary>所选视频流中的一帧（场对取第一场）：显示时间戳、包在文件中的字节位置、是否关键帧，以及关键包的内容签名。</summary>
public readonly record struct ClipFrame(long Pts, long Position, bool KeyFrame, PacketEndSignature Signature);

/// <summary>
/// 按时间定位剪辑点所需的视频帧索引，与桌面端预览的时间轴一致：时间轴原点是首个关键包的 PTS，
/// 秒数 =（PTS − 原点）× 视频流时间基；关键帧剪辑的起点取不晚于目标时刻的关键帧，终点的 TS 字节位置由其关键包签名确定。
/// 帧精确剪辑按每一帧的显示时间戳选择画面。一次顺序读取整个文件，只记录所选视频流的帧。
/// </summary>
public sealed class MediaClipIndex
{
    private readonly ClipFrame[] frames;
    private readonly ClipFrame[] keyFrames;
    private readonly FieldPair[] fieldPairs;

    private readonly record struct FieldPair(long FirstPts, long SecondPts);

    private MediaClipIndex(string path, MediaStream video, string formatName, int? programId, ClipFrame[] frames,
        FieldPair[] fieldPairs, long origin)
    {
        SourcePath = path;
        VideoIndex = video.Index;
        VideoPid = video.Id;
        ProgramId = programId;
        FormatName = formatName;
        TimeBase = video.TimeBase;
        this.frames = frames;
        this.fieldPairs = fieldPairs;
        keyFrames = frames.Where(frame => frame.KeyFrame).ToArray();
        OriginPts = origin;
        Duration = frames.Length == 0 ? 0 : Seconds(frames[^1].Pts);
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
    /// <summary>最后一帧的时间轴秒数。</summary>
    public double Duration { get; }
    /// <summary>按显示时间戳排列的全部帧。</summary>
    public IReadOnlyList<ClipFrame> Frames => frames;
    public IReadOnlyList<ClipFrame> KeyFrames => keyFrames;
    public bool IsTransportStream => FormatName == "mpegts";

    public double Seconds(long pts) => (pts - OriginPts) * TimeBase.num / (double)TimeBase.den;

    public long ToPts(double seconds) => (long)Math.Round(seconds * TimeBase.den / TimeBase.num) + OriginPts;

    /// <summary>以 90 kHz 表示的时间戳（TS 的时间基本身就是 90 kHz）。</summary>
    public long Pts90k(long pts) => TimeBase.num * 90_000L == TimeBase.den
        ? pts
        : (long)Math.Round(pts * 90_000.0 * TimeBase.num / TimeBase.den);

    /// <summary>不晚于 <paramref name="pts"/> 的最后一个关键帧；之前没有关键帧时返回第一个关键帧。</summary>
    public ClipFrame KeyFrameAtOrBefore(long pts)
    {
        if (keyFrames.Length == 0)
            throw new InvalidDataException("The video has no keyframes.");
        var index = UpperBound(keyFrames, pts) - 1;
        return keyFrames[Math.Max(0, index)];
    }

    /// <summary>晚于 <paramref name="pts"/> 的第一个关键帧；没有时返回 null。</summary>
    public ClipFrame? KeyFrameAfter(long pts)
    {
        var index = UpperBound(keyFrames, pts);
        return index < keyFrames.Length ? keyFrames[index] : null;
    }

    /// <summary>显示时间戳不早于 <paramref name="pts"/> 的第一帧；没有时返回 null。场对按一帧计，落在第二场时间上的时刻取下一帧。</summary>
    public ClipFrame? FrameAtOrAfter(long pts)
    {
        var index = LowerBound(frames, pts);
        return index < frames.Length ? frames[index] : null;
    }

    /// <summary>将场对显示区间内的时间戳（例如第二场的 PTS）换为该帧第一场的 PTS，其他时间戳原样返回。</summary>
    internal long ResolveFramePts(long pts)
    {
        if (fieldPairs.Length == 0)
            return pts;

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
        var next = UpperBound(frames, pair.FirstPts);
        return next == frames.Length || frames[next].Pts > pts ? pair.FirstPts : pts;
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
    /// 读取 <paramref name="path"/> 并为所选视频流建立索引。视频流按 <paramref name="selection"/>（保存的预览轨道）、
    /// <paramref name="videoPid"/> 或 <paramref name="programId"/> 选择；都未指定时取第一个非封面视频流，与桌面端打开文件时相同。
    /// <paramref name="progress"/> 报告已读取的字节比例（0–100）。
    /// </summary>
    public static unsafe MediaClipIndex Build(string path, PreviewStreamSelection? selection = null, int? videoPid = null,
        int? programId = null, IProgress<double>? progress = null, CancellationToken token = default)
    {
        using var input = MediaInputFile.Open(path, () => token.IsCancellationRequested);
        input.LoadStreamInfo();
        var video = ResolveVideo(input, selection, videoPid, programId);
        var formatName = input.InputFormat?.Name ?? "";
        var owner = input.Programs.Where(program => program.ContainsStream(video.Index))
            .Select(program => (int?)program.Id).FirstOrDefault();
        var length = new FileInfo(path).Length;
        var list = new List<ClipFrame>();
        var fields = new List<FieldPair>();
        H264Splice.ParameterSets? sets = null;
        List<H264Splice.Mmco> scratch = [];
        H264Splice.PictureInfo? firstField = null;
        long firstFieldPts = 0;
        var lengthSize = 0;
        if (video.Codecpar is { CodecId: AVCodecID.AV_CODEC_ID_H264 } parameters)
        {
            AVCodecParameters* codec = parameters;
            sets = new H264Splice.ParameterSets();
            var nals = new List<byte[]>();
            lengthSize = VideoBitstream.ReadParameterSets(new ReadOnlySpan<byte>(codec->extradata, codec->extradata_size),
                hevc: false, nals);
            sets.AddAll(nals);
        }
        long origin = -1;
        var lastReport = -1;
        foreach (var packet in input.ReadPackets())
        {
            token.ThrowIfCancellationRequested();
            if (packet.StreamIndex != video.Index || packet.Pts < 0)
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
                        if (packet.Pts > firstFieldPts)
                            fields.Add(new FieldPair(firstFieldPts, packet.Pts));
                    }
                    else if (firstField is not null)
                        firstFieldPts = packet.Pts;
                }
            }
            if (!secondField)
            {
                var key = (packet.Flags & 1) != 0;
                if (key && origin < 0)
                    origin = packet.Pts;
                list.Add(new ClipFrame(packet.Pts, packet.Position, key, key ? packet.EndSignature : default));
            }
            if (progress is not null && length > 0 && packet.Position >= 0)
            {
                var percent = (int)(packet.Position * 100 / length);
                if (percent != lastReport)
                {
                    lastReport = percent;
                    progress.Report(percent);
                }
            }
        }
        token.ThrowIfCancellationRequested();
        if (origin < 0)
            throw new InvalidDataException("The video has no keyframes.");
        var ordered = list.OrderBy(frame => frame.Pts).ToArray();
        progress?.Report(100);
        return new MediaClipIndex(path, video, formatName, programId ?? owner, ordered,
            fields.OrderBy(pair => pair.FirstPts).ToArray(), origin);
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
