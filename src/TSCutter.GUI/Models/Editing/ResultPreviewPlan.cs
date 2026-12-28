using System;
using System.Collections.Generic;
using System.Linq;
using TSCutter.Core.Editing;
using TSCutter.GUI.Player;

namespace TSCutter.GUI.Models.Editing;

/// <summary>
/// 成片中的一段原片：<paramref name="Start"/> 到 <paramref name="End"/>（不含）的画面，时间均为原片时间轴的秒数。
/// <paramref name="Range"/> 是播放这一段的区间；<paramref name="ResultStart"/> 是它在成片中的开始时间。
/// <paramref name="StartClip"/> 与 <paramref name="EndClip"/> 是决定起点和终点的片段，从文件开头开始或到文件结尾时为 null。
/// </summary>
public sealed record ResultSegment(double Start, double End, PlaybackRange Range, double ResultStart,
    PickedClip? StartClip, PickedClip? EndClip)
{
    public double Length => End - Start;
    public double ResultEnd => ResultStart + Length;
}

/// <summary>预览时连续播放的一小段；只看接缝时每个接缝前后各一段，其他情况下是整段。</summary>
public readonly record struct ResultPiece(int Segment, PlaybackRange Range, double End);

/// <summary>成片预览的内容：按输出顺序排列的各段，以及原片时间与成片时间的换算。相邻两段之间是一个接缝。</summary>
public sealed class ResultPreviewPlan
{
    /// <summary>只看接缝时在接缝前后各播放的秒数，也是跳到接缝时提前的秒数。</summary>
    public const double JointLeadSeconds = 3;

    private ResultPreviewPlan(IReadOnlyList<ResultSegment> segments) => Segments = segments;

    public IReadOnlyList<ResultSegment> Segments { get; }
    public int JointCount => Segments.Count - 1;
    public double Duration => RoundForDisplay(Segments[^1].ResultEnd);

    // 时间文字舍去毫秒以下的部分。先消去累加的误差，再保证换算为时间刻度时不会少一格，避免 18.08 显示为 18.079。
    private static double RoundForDisplay(double seconds)
    {
        var rounded = Math.Round(seconds, 6);
        var ticks = (long)Math.Round(rounded * TimeSpan.TicksPerSecond);
        while ((long)(rounded * TimeSpan.TicksPerSecond) < ticks)
            rounded = Math.BitIncrement(rounded);
        return rounded;
    }

    /// <summary>
    /// 保留片段的成片。<paramref name="files"/> 的每一组写成一个文件：组内按起点排列，重叠或相接的片段只播放一次；
    /// 各文件依次播放。片段包含终点显示的画面，<paramref name="frameSeconds"/> 是一帧的时长。没有片段时返回 null。
    /// </summary>
    public static ResultPreviewPlan? FromClips(IEnumerable<IEnumerable<PickedClip>> files, double duration, double frameSeconds)
    {
        var segments = new List<ResultSegment>();
        var time = 0.0;
        foreach (var file in files)
        {
            var merged = new List<(double Start, double Last, bool Open, PickedClip StartClip, PickedClip EndClip)>();
            foreach (var clip in file.OrderBy(clip => clip.StartTime))
            {
                var open = clip.EndPosition < 0 && (clip.EndTime < 0 || clip.EndTime >= duration);
                var last = open || clip.EndTime < 0 ? duration : clip.EndTime;
                if (merged.Count > 0 && merged[^1] is var previous && !previous.Open &&
                    clip.StartTime <= previous.Last + frameSeconds + ClipRangePlanner.BoundaryTolerance)
                {
                    if (open || last > previous.Last)
                        merged[^1] = previous with { Last = last, Open = open, EndClip = clip };
                }
                else if (merged.Count == 0 || !merged[^1].Open)
                    merged.Add((clip.StartTime, last, open, clip, clip));
            }
            foreach (var item in merged)
            {
                var end = item.Open ? duration : item.Last + frameSeconds;
                if (end <= item.Start)
                    continue;
                segments.Add(new(item.Start, end, new(item.Start, item.Open ? null : item.Last), time, item.StartClip, item.EndClip));
                time += end - item.Start;
            }
        }
        return segments.Count > 0 ? new(segments) : null;
    }

    /// <summary>
    /// 删除模式的成片：<paramref name="kept"/> 是删除后保留的各段，止于下一个删除范围的起点之前。全部删除时返回 null。
    /// </summary>
    public static ResultPreviewPlan? FromKept(IEnumerable<KeptRange> kept, IReadOnlyList<PickedClip> removed, double duration)
    {
        var segments = new List<ResultSegment>();
        var time = 0.0;
        foreach (var range in kept)
        {
            var start = range.Start.Time;
            var end = range.End?.Time ?? duration;
            if (end <= start)
                continue;
            segments.Add(new(start, end, new(start, range.End?.Time, EndExclusive: true), time,
                removed.FirstOrDefault(clip => clip.EndTime == start),
                range.End is { } boundary ? removed.FirstOrDefault(clip => clip.StartTime == boundary.Time) : null));
            time += end - start;
        }
        return segments.Count > 0 ? new(segments) : null;
    }

    /// <summary>
    /// 原片时间对应的段：优先 <paramref name="preferred"/>（各文件的内容可能重叠），其次是包含它的段；
    /// 落在不输出的部分时取其后最近的一段，之后没有内容时取最后一段。
    /// </summary>
    public int Locate(double sourceTime, int preferred = 0)
    {
        if (preferred >= 0 && preferred < Segments.Count && Contains(preferred, sourceTime))
            return preferred;
        var next = -1;
        for (var index = 0; index < Segments.Count; index++)
        {
            if (Contains(index, sourceTime))
                return index;
            if (Segments[index].Start > sourceTime && (next < 0 || Segments[index].Start < Segments[next].Start))
                next = index;
        }
        return next >= 0 ? next : Segments.Count - 1;
    }

    public bool Contains(int segment, double sourceTime) =>
        sourceTime >= Segments[segment].Start - ClipRangePlanner.BoundaryTolerance &&
        // 播到文件尾的段没有终点，最后的画面可能略晚于标称时长。
        (Segments[segment].Range.End is null || sourceTime < Segments[segment].End);

    public double ToResult(int segment, double sourceTime) =>
        RoundForDisplay(Segments[segment].ResultStart + Math.Clamp(sourceTime - Segments[segment].Start, 0, Segments[segment].Length));

    public (int Segment, double SourceTime) FromResult(double resultTime)
    {
        var index = Segments.Count - 1;
        while (index > 0 && Segments[index].ResultStart > resultTime)
            index--;
        var segment = Segments[index];
        return (index, segment.Start + Math.Clamp(resultTime - segment.ResultStart, 0, segment.Length));
    }

    /// <summary>接缝在成片中的时间；<paramref name="joint"/> 从 0 开始，位于第 joint 段与下一段之间。</summary>
    public double JointTime(int joint) => Segments[joint].ResultEnd;

    /// <summary>跳到接缝时停下的成片时间：接缝之前 <see cref="JointLeadSeconds"/> 秒，前一段较短时为它的开头。</summary>
    public double JointLeadTime(int joint) => Math.Max(Segments[joint].ResultStart, JointTime(joint) - JointLeadSeconds);

    /// <summary>预览依次播放的内容。<paramref name="jointsOnly"/> 为真时只取每个接缝前后各几秒，没有接缝时仍是全部内容。</summary>
    public IReadOnlyList<ResultPiece> CreatePieces(bool jointsOnly)
    {
        if (!jointsOnly || JointCount == 0)
            return [.. Segments.Select((segment, index) => new ResultPiece(index, segment.Range, segment.End))];
        var pieces = new List<ResultPiece>();
        for (var index = 0; index < Segments.Count; index++)
        {
            var segment = Segments[index];
            var headEnd = index > 0 ? segment.Start + JointLeadSeconds : segment.Start;
            var tailStart = index < Segments.Count - 1 ? segment.End - JointLeadSeconds : segment.End;
            // 段较短时前后两小段相接，整段连续播放。
            if (index > 0 && index < Segments.Count - 1 && tailStart <= headEnd || headEnd >= segment.End || tailStart <= segment.Start)
            {
                pieces.Add(new(index, segment.Range, segment.End));
                continue;
            }
            if (index > 0)
                pieces.Add(new(index, new(segment.Start, headEnd, EndExclusive: true), headEnd));
            if (index < Segments.Count - 1)
                pieces.Add(new(index, segment.Range with { Start = tailStart }, segment.End));
        }
        return pieces;
    }

    /// <summary>两份预览的内容相同：各段的起止与决定起止的片段都没有变化。</summary>
    public bool SameAs(ResultPreviewPlan? other) => other is not null && Segments.SequenceEqual(other.Segments);
}
