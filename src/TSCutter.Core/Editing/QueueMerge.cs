using System;
using System.Collections.Generic;
using System.Linq;

namespace TSCutter.Core.Editing;

/// <summary>导出队列中合并为一个文件的各段，都来自同一个来源。</summary>
public sealed record QueueMerge
{
    /// <summary>
    /// 各段在来源中的起止，按起点排列；保留加入时的标记，重叠或相接的在导出时合并。终点为 null 表示到文件结尾。
    /// </summary>
    public required IReadOnlyList<KeptRange> Ranges { get; init; }

    /// <summary>终点画面不输出：各段是删除范围之外保留的部分，止于删除起点之前。为 false 时终点是最后保留的画面。</summary>
    public bool EndExclusive { get; init; }

    /// <summary>TS 关键帧剪辑接缝处衔接时间戳的视频与音频轨道（PID）；其他剪辑方式不需要，为 null。</summary>
    public int? VideoPid { get; init; }
    public IReadOnlyList<int>? AudioPids { get; init; }

    /// <summary>各段在来源中占用的字节数，重叠部分只算一次；有一段缺少字节位置时为 0。</summary>
    public long CoveredBytes(long sourceLength)
    {
        if (Ranges.Any(range => range.Start.Position < 0))
            return 0;
        long total = 0, covered = 0;
        foreach (var (start, end) in Ranges.Select(range => (Start: range.Start.Position, End: range.End?.Position ?? sourceLength))
                     .OrderBy(range => range.Start))
        {
            total += Math.Max(0, end - Math.Max(start, covered));
            covered = Math.Max(covered, end);
        }
        return total;
    }
}
