using System.Collections.Generic;
using System.Linq;

namespace TSCutter.Core.Editing;

/// <summary>保留段的一端：时间轴秒数、画面 PTS、TS 字节位置与关键帧压缩包签名（DVD 按画面定位）。</summary>
public readonly record struct KeptBoundary(double Time, long Pts, long Position, string? Signature = null);

/// <summary>删除范围取反后的保留段；End 为 null 表示到文件结尾，否则止于该画面之前（不含）。</summary>
public readonly record struct KeptRange(KeptBoundary Start, KeptBoundary? End);

/// <summary>
/// 删除模式的一个范围 [起点, 终点)：终点是恢复播放的画面，本身保留。<paramref name="EndFramePosition"/> 是终点画面所在包的字节位置
/// （TS 关键帧剪辑从这里恢复，旧工程为 -1）；<paramref name="ToEnd"/> 表示删到文件结尾。
/// </summary>
public readonly record struct RemovedRange(
    double StartTime, long StartPts, long StartPosition, string? StartSignature,
    double EndTime, long EndPts, long EndFramePosition, string? EndSignature, bool ToEnd)
{
    public static RemovedRange FromClip(ProjectClip clip) => new(clip.StartTime, clip.StartPts, clip.StartPosition,
        clip.StartSignature, clip.EndTime, clip.EndPts, clip.EndFramePosition, clip.EndSignature, clip.EndPosition < 0);
}

/// <summary>保留/删除片段的导出规划，桌面端删除模式与命令行共用。</summary>
public static class ClipRangePlanner
{
    /// <summary>保留段起止的时间比较容差，与导出定位关键帧的容差一致。</summary>
    public const double BoundaryTolerance = 0.002;

    /// <summary>
    /// 把删除范围取反为按时间排列的保留段：重叠或相接的删除范围合并；删除范围从文件开头开始或到文件结尾时，
    /// 对应一侧没有保留段。终点（恢复播放的画面）作为下一段的起点。开头的保留段从 <paramref name="origin"/>
    /// （首个关键帧）开始，结尾的保留段在 <paramref name="duration"/> 之前才存在。
    /// </summary>
    public static List<KeptRange> Complement(IEnumerable<RemovedRange> removed, KeptBoundary origin, double duration)
    {
        var result = new List<KeptRange>();
        KeptBoundary? cursor = origin;
        foreach (var clip in removed.OrderBy(clip => clip.StartTime))
        {
            if (cursor is not { } start)
                break;
            // 删除起点晚于当前保留起点时，中间是一段保留内容。
            if (clip.StartTime - start.Time > BoundaryTolerance)
                result.Add(new KeptRange(start,
                    new KeptBoundary(clip.StartTime, clip.StartPts, clip.StartPosition, clip.StartSignature)));
            if (clip.ToEnd)
            {
                cursor = null;
                continue;
            }
            // 重叠的删除范围取较晚的终点。
            if (clip.EndTime - start.Time > BoundaryTolerance)
                cursor = new KeptBoundary(clip.EndTime, clip.EndPts, clip.EndFramePosition, clip.EndSignature);
        }
        if (cursor is { } last && last.Time < duration)
            result.Add(new KeptRange(last, null));
        return result;
    }
}
