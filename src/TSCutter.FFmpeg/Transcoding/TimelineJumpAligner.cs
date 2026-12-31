using System;
using System.Collections.Generic;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Transcoding;

/// <summary>
/// 转码 TS 与 FLV 录像时接上中途跳变的时间戳（拼接的录像、节目切换时时钟重置），否则恒定帧率的输出会补出大量重复画面，或一直停在原处。
/// 各轨道在文件中的跳变位置略有先后：先遇到跳变的轨道从自己的结束时间接续，并记下偏移，其他轨道遇到同一次跳变时使用相同的偏移，
/// 跳变前后的音画关系不变。所有轨道都缺少数据的时段不超过 10 秒时视为丢失的内容，保留原时长。
/// 个别损坏的时间戳只影响所在的包：靠后很多的时间须由 <paramref name="returnsBefore"/> 查看后面的包，才能与丢失的内容区分。
/// 时间以同一时基计，这两种格式的各轨道时基相同。
/// </summary>
/// <param name="returnsBefore">该轨道后面不远处是否有早于给定时间的包，参数为轨道序号与来源时间。</param>
internal sealed unsafe class TimelineJumpAligner(AVRational timeBase, Func<int, long, bool> returnsBefore)
{
    private readonly long maximumGap = Ticks(10, timeBase);
    private readonly long regularStep = Ticks(1, timeBase);
    // 同一位置附近各轨道的时间相差不超过这么多。
    private readonly long maximumSkew = Ticks(2, timeBase);
    // 最近用到的偏移，新的在后；严重损坏的录像会不断产生新偏移，只保留有限个。
    private const int MaximumOffsets = 64;
    private readonly List<long> offsets = [0];
    private readonly Dictionary<int, (long Offset, long Next)> tracks = [];
    private long clock = FF.AV_NOPTS_VALUE;

    /// <summary>调整一个包的时间戳，返回从中减去的偏移。字幕包稀疏，不能说明时间是否连续，跟随与音视频最接近的偏移。</summary>
    public long Align(AVPacket* packet, bool subtitle)
    {
        var time = packet->dts != FF.AV_NOPTS_VALUE ? packet->dts : packet->pts;
        if (time == FF.AV_NOPTS_VALUE)
            return 0;
        // 音视频的显示时间与解码时间只差几帧，相差过大时显示时间已损坏。
        if (!subtitle && packet->pts != FF.AV_NOPTS_VALUE && Math.Abs(packet->pts - time) > maximumSkew)
            packet->pts = time;
        var offset = subtitle ? Nearest(time) : Select(packet->stream_index, time, Math.Max(0, packet->duration));
        if (packet->pts != FF.AV_NOPTS_VALUE)
            packet->pts -= offset;
        if (packet->dts != FF.AV_NOPTS_VALUE)
            packet->dts -= offset;
        return offset;
    }

    private long Nearest(long time)
    {
        var best = offsets[0];
        if (clock != FF.AV_NOPTS_VALUE)
            foreach (var offset in offsets)
                if (Math.Abs(time - offset - clock) <= Math.Abs(time - best - clock))
                    best = offset;
        return best;
    }

    private long Select(int stream, long time, long duration)
    {
        var known = tracks.TryGetValue(stream, out var track);
        if ((known ? Continue(stream, time, track.Offset, track.Next) : Join(time)) is not { } offset)
        {
            offset = time - (known && Math.Abs(track.Next - clock) <= maximumGap ? track.Next : clock);
            if (offsets.Count == MaximumOffsets)
                offsets.RemoveAt(0);
            offsets.Add(offset);
        }
        clock = time - offset;
        tracks[stream] = (offset, clock + duration);
        return offset;
    }

    /// <summary>首次出现的轨道取与其他轨道时间相近的偏移，没有时为空。</summary>
    private long? Join(long time)
    {
        for (var index = offsets.Count - 1; index >= 0; index--)
            if (clock == FF.AV_NOPTS_VALUE || Math.Abs(time - offsets[index] - clock) <= maximumGap)
                return offsets[index];
        return null;
    }

    /// <summary>为已有内容的轨道选择偏移，需要新的偏移时为空。</summary>
    private long? Continue(int stream, long time, long current, long next)
    {
        // 与前一个包相接的偏移优先，包括更早的偏移：损坏的时间戳之后，正常的包回到原来的偏移。
        if (Math.Abs(time - current - next) <= regularStep)
            return current;
        for (var index = offsets.Count - 1; index >= 0; index--)
            if (Math.Abs(time - offsets[index] - next) <= regularStep)
                return offsets[index];
        // 往后的空缺是丢失的内容；回到其他轨道所在的时间，说明之前那个靠后的时间戳是损坏的。
        var aligned = time - current;
        if (aligned > next && Math.Abs(aligned - clock) <= maximumGap)
            return returnsBefore(stream, time - regularStep) ? null : current;
        foreach (var (other, state) in tracks)
            if (other != stream && Math.Abs(aligned - state.Next) <= maximumSkew)
                return current;
        for (var index = offsets.Count - 1; index >= 0; index--)
            if (time - offsets[index] is var candidate && candidate > next && Math.Abs(candidate - clock) <= maximumGap)
                return offsets[index];
        return null;
    }

    private static long Ticks(int seconds, AVRational timeBase) => (long)seconds * timeBase.den / timeBase.num;
}
