using System.Collections.Generic;
using System.Linq;
using TSCutter.Core.Editing;

namespace TSCutter.FFmpeg.Editing;

/// <summary>
/// 同一来源的多个片段导出成一个文件时的最终片段表：按在素材中的起点排序，重叠或相接（后一段起点不晚于前一段终点）的片段合并为一段，
/// 同一画面不会重复输出；真正分开的片段仍各自成段。合并后的起点及其签名来自较早的片段，终点、终点是否排除与终点签名
/// 一起取自终点较晚的片段；任一片段开放到结尾时合并结果也开放到结尾。比较直接使用已解析出的实际边界，不加容差。
/// </summary>
internal static class ClipSegmentMerger
{
    /// <param name="ranges">终点画面都输出，或都不输出。</param>
    public static List<KeptRange> Merge(IEnumerable<KeptRange> ranges)
    {
        var merged = new List<KeptRange>();
        foreach (var range in ranges.OrderBy(range => range.Start.Pts))
        {
            if (merged.Count == 0 || merged[^1].End is { } previousEnd && range.Start.Pts > previousEnd.Pts)
                merged.Add(range);
            else if (merged[^1].End is { } end && (range.End is not { } last || last.Pts > end.Pts))
                merged[^1] = merged[^1] with { End = range.End };
        }
        return merged;
    }

    public static List<FrameAccurateExportSegment> Merge(IEnumerable<FrameAccurateExportSegment> segments)
    {
        var merged = new List<FrameAccurateExportSegment>();
        foreach (var segment in segments.OrderBy(segment => segment.StartPts))
        {
            if (merged.Count == 0 || merged[^1].EndPts is { } previousEnd && segment.StartPts > previousEnd)
            {
                merged.Add(segment);
                continue;
            }
            var previous = merged[^1];
            if (previous.EndPts is null)
                continue;
            if (segment.EndPts is null)
                merged[^1] = previous with { EndPts = null, EndExclusive = false, EndSignature = null };
            else if (segment.EndPts > previous.EndPts || segment.EndPts == previous.EndPts && previous.EndExclusive && !segment.EndExclusive)
                merged[^1] = previous with
                {
                    EndPts = segment.EndPts, EndExclusive = segment.EndExclusive, EndSignature = segment.EndSignature
                };
        }
        return merged;
    }

    public static List<RemuxExportSegment> Merge(IEnumerable<RemuxExportSegment> segments)
    {
        var merged = new List<RemuxExportSegment>();
        foreach (var segment in segments.OrderBy(segment => segment.StartSeconds))
        {
            if (merged.Count == 0 || merged[^1].EndSeconds is { } previousEnd && segment.StartSeconds > previousEnd)
            {
                merged.Add(segment);
                continue;
            }
            var previous = merged[^1];
            if (previous.EndSeconds is null)
                continue;
            if (segment.EndSeconds is null)
                merged[^1] = previous with { EndSeconds = null, EndExclusive = false, EndSignature = null };
            else if (segment.EndSeconds > previous.EndSeconds ||
                     segment.EndSeconds == previous.EndSeconds && previous.EndExclusive && !segment.EndExclusive)
                merged[^1] = previous with
                {
                    EndSeconds = segment.EndSeconds, EndExclusive = segment.EndExclusive, EndSignature = segment.EndSignature
                };
        }
        return merged;
    }
}
