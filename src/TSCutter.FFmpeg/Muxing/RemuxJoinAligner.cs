using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.Editing;
using TSCutter.FFmpeg.Media;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Muxing;

/// <summary>
/// 多段合并的剪辑 TS 再封装为其他格式时，让接缝前后的画面首尾相接；直接输出 TS 时不经过这里。
/// 剪辑 TS 的后一段要等前一段的声音和时钟都结束才开始，画面因此可能空出一小段；此处把后一段的全部轨道一起提前，
/// 与前一段重叠的声音不写出，片段内的音画关系不变。后一段开头的前导画面缺少参考帧，都能丢弃时不写出。
/// 写出方登记接缝，封装方逐包调整。
/// 时间戳均为 90 kHz，按 33 位回绕比较。
/// </summary>
internal sealed unsafe class RemuxJoinAligner
{
    // 画面空出更久时，前一段末尾的视频多半已经缺失，不能据此提前后一段。
    private const long MaximumPull = 5 * 90_000;
    // 音频包的时间可能由上一帧推算，与登记的起点相差不到 5 毫秒时视为后一段的开头。
    private const long AudioTolerance = 450;
    // 查找后一段开头的画面时最多预读的包数。
    private const int MaximumLookahead = 4096;

    private readonly ConcurrentQueue<TsClipMergeJoin> upcoming = [];
    private readonly List<Placement> placements = [];
    private readonly Dictionary<int, Track> tracks = [];

    /// <summary>
    /// 后一段的位置：<paramref name="Pull"/> 是它相对剪辑 TS 提前的时间，含之前各段；找不到起点画面时 <paramref name="KeyPts"/> 为 null。
    /// <paramref name="KeyPackets"/> 不为 0 时丢弃前导画面，起点画面（分两场时为两个包）的解码时间放在前一段末帧与
    /// <paramref name="NextDts"/> 之间。
    /// </summary>
    private sealed record Placement(TsClipMergeJoin Join, long Pull, long? KeyPts = null, int KeyPackets = 0, long NextDts = 0);

    private sealed class Track
    {
        public int Segment { get; set; }
        public long LastDts { get; set; } = FF.AV_NOPTS_VALUE;
        /// <summary>已写出内容显示或播放结束的时间。</summary>
        public long End { get; set; } = FF.AV_NOPTS_VALUE;
        public bool Joining { get; set; }
        public int KeyPackets { get; set; }
    }

    // ---------------- 写出方 ----------------

    /// <summary>即将写出第二个或之后的片段。</summary>
    public void Begin(TsClipMergeJoin join) => upcoming.Enqueue(join);

    // ---------------- 封装方 ----------------

    /// <summary>据以计算接缝的视频轨道在输入中的序号。</summary>
    public int VideoIndex { get; set; } = -1;

    /// <summary>
    /// 调整一个包的时间，返回 false 时不写出。<paramref name="lookahead"/> 依次给出其后的包，只在接缝处读取。
    /// </summary>
    public bool Place(AVPacket* packet, AVFormatContext* input, IEnumerable<Packet> lookahead)
    {
        var stream = input->streams[packet->stream_index];
        var type = stream->codecpar->codec_type;
        var video = packet->stream_index == VideoIndex;
        if (!tracks.TryGetValue(packet->stream_index, out var track))
            tracks.Add(packet->stream_index, track = new Track());
        while (true)
        {
            if (track.Segment == placements.Count)
            {
                if (!upcoming.TryPeek(out var next) || !Reaches(packet->pts, next, video, stream->id))
                    break;
                upcoming.TryDequeue(out _);
                placements.Add(Resolve(next, packet, input->streams[VideoIndex]->codecpar, lookahead));
            }
            var following = placements[track.Segment];
            if (!(video && following.KeyPts is null) && !Reaches(packet->pts, following.Join, video, stream->id))
                break;
            track.Segment++;
            track.Joining = true;
            track.KeyPackets = following.KeyPackets;
        }

        var placement = track.Segment > 0 ? placements[track.Segment - 1] : null;
        var pull = placement?.Pull ?? 0;
        var joining = track.Joining;
        if (video && joining && placement!.KeyPackets > 0)
        {
            if (packet->pts < placement.KeyPts)
                return false;
            joining = track.Joining = track.KeyPackets > 0;
        }
        packet->pts -= pull;
        packet->dts -= pull;
        if (video && joining && track.KeyPackets > 0)
        {
            // 前导画面不写出，起点画面的解码时间顺延到它们原来的位置，间隔与别处相同。
            var room = placement!.NextDts - pull - track.LastDts;
            packet->dts = track.LastDts + Math.Max(1, Math.Min(packet->duration > 0 ? packet->duration : room, room / (track.KeyPackets + 1)));
            packet->dts = Math.Min(packet->dts, packet->pts);
            track.KeyPackets--;
        }
        else if (type == AVMediaType.AVMEDIA_TYPE_AUDIO && joining)
        {
            var overlap = track.End == FF.AV_NOPTS_VALUE ? 0 : track.End - packet->pts;
            // 只处理提前造成的重叠；来源自身的时间戳跳变照常报告。
            if (overlap > 90 && overlap <= MaximumPull)
                return false;
            track.Joining = false;
        }
        else if (!video && joining && track.LastDts != FF.AV_NOPTS_VALUE && packet->dts < track.LastDts &&
                 track.LastDts - packet->dts <= MaximumPull)
            packet->pts = packet->dts = track.LastDts;
        track.LastDts = packet->dts;
        track.End = Math.Max(track.End, packet->pts + Math.Max(0, packet->duration));
        return true;
    }

    /// <summary>剪辑 TS 中的时间在输出中的位置，以画面所在的片段为准；接缝之前的时间不晚于后一段的起点。</summary>
    public long Map(long time)
    {
        var limit = long.MaxValue;
        for (var index = placements.Count - 1; index >= 0; index--)
        {
            if (placements[index] is not { KeyPts: { } start } placement)
                continue;
            if (time >= start)
                return Math.Min(time - placement.Pull, limit);
            limit = start - placement.Pull;
        }
        return Math.Min(time, limit);
    }

    private static bool Reaches(long pts, TsClipMergeJoin join, bool video, int pid) => video
        ? Difference(pts, join.VideoStart) == 0
        : Difference(pts, join.AudioStarts.TryGetValue(pid, out var start) ? start
            : join.AudioStarts.Count > 0 ? join.AudioStarts.Values.Min() : join.VideoStart) >= -AudioTolerance;

    /// <summary>从当前包起找到后一段的起点画面和它的前导画面，计算这一段提前多少；无法确定时与前一段相同。</summary>
    private Placement Resolve(TsClipMergeJoin join, AVPacket* current, AVCodecParameters* codec, IEnumerable<Packet> lookahead)
    {
        var pull = placements.Count > 0 ? placements[^1].Pull : 0;
        var unchanged = new Placement(join, pull);
        if (!tracks.TryGetValue(VideoIndex, out var video) || video.End == FF.AV_NOPTS_VALUE)
            return unchanged;
        var end = video.End;
        var last = video.LastDts;
        long keyPts = 0, keyDts = 0, keyDuration = 0, earliest = 0;
        long? next = null;
        var keyPackets = 0;
        var leading = false;
        var droppable = true;
        if (!Read(current))
            foreach (var packet in lookahead.Take(MaximumLookahead))
                if (Read(packet))
                    break;
        if (keyPackets == 0 || keyDts == FF.AV_NOPTS_VALUE)
            return unchanged;

        droppable &= leading && next is not null;
        var target = (droppable ? keyPts : earliest) - end;
        // 解码时间不能与前一段重叠。
        target = Math.Min(target, droppable ? next!.Value - last - keyPackets - 1 : keyDts - last - 1);
        if (target - pull > MaximumPull)
            return unchanged with { KeyPts = keyPts };
        return new Placement(join, Math.Max(pull, target), keyPts, droppable ? keyPackets : 0, next ?? 0);

        // 读完起点画面和前导画面、到达其后的画面时返回 true。
        bool Read(AVPacket* packet)
        {
            if (packet->stream_index != VideoIndex || packet->pts == FF.AV_NOPTS_VALUE)
                return false;
            if (keyPackets == 0)
            {
                if (Difference(packet->pts, join.VideoStart) != 0)
                {
                    end = Math.Max(end, packet->pts - pull + Math.Max(0, packet->duration));
                    if (packet->dts != FF.AV_NOPTS_VALUE)
                        last = packet->dts - pull;
                    return false;
                }
                keyPackets = 1;
                keyPts = earliest = packet->pts;
                keyDts = packet->dts;
                keyDuration = packet->duration;
                droppable = (packet->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0;
                return false;
            }
            if (packet->pts < keyPts)
            {
                leading = true;
                earliest = Math.Min(earliest, packet->pts);
                droppable = droppable && LeadingPicture.CanDrop(codec->codec_id, new ReadOnlySpan<byte>(packet->data, packet->size),
                    new ReadOnlySpan<byte>(codec->extradata, codec->extradata_size));
                return false;
            }
            // 两场各占一个包时，第二场紧跟第一场，前导画面在它之后。
            if (codec->codec_id == AVCodecID.AV_CODEC_ID_H264 && keyPackets == 1 && !leading && packet->pts - keyPts <= keyDuration)
            {
                keyPackets = 2;
                return false;
            }
            if (packet->dts != FF.AV_NOPTS_VALUE)
                next = packet->dts;
            return true;
        }
    }

    /// <summary>两个 33 位时间戳的差，取回绕后较近的一侧。</summary>
    private static long Difference(long value, long reference)
    {
        const long mask = (1L << 33) - 1;
        var difference = (value - reference) & mask;
        return difference > mask / 2 ? difference - mask - 1 : difference;
    }
}
