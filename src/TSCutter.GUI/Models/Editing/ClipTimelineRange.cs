namespace TSCutter.GUI.Models.Editing;

/// <summary>
/// 主时间轴上的轻量剪辑区间；活动项用于保持当前编辑区间的强调显示。
/// </summary>
/// <param name="Removed">删除模式：范围是要从视频中删除的部分，时间轴用删除颜色标出。</param>
/// <param name="IsIncluded">是否参与导出；不参与的片段画成细线。</param>
public readonly record struct ClipTimelineRange(double Start, double End, bool IsActive,
    string Name = "", string Notes = "", string Color = "", bool Removed = false, bool IsIncluded = true);

/// <summary>预览成片时原片时间轴上会输出的一段，按输出顺序排列；相邻两段之间是一个接缝。</summary>
public readonly record struct TimelineKeptRange(double Start, double End);
