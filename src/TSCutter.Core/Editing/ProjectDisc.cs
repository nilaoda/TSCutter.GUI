using System;
using System.Collections.Generic;
using System.Linq;
using TSCutter.Core.Discs;

namespace TSCutter.Core.Editing;

/// <summary>
/// 工程来源为 DVD 或蓝光时所选的标题。保存读取标题所需的全部信息，打开工程时不必重新枚举标题也能还原导出任务；
/// 光盘内容由 <see cref="ProjectSource"/> 的指纹核对。从工程版本 9 开始保存。
/// </summary>
public sealed class ProjectDisc
{
    private const int MaximumSegments = 99_999;

    public DiscKind Kind { get; set; }
    /// <summary>来源是光盘文件夹（或光驱）而不是镜像文件。</summary>
    public bool IsFolder { get; set; }
    public int Title { get; set; }
    public int Angle { get; set; }
    public double Duration { get; set; }
    /// <summary>蓝光播放列表的各个片段；DVD 为空。</summary>
    public List<DiscSegment> Segments { get; set; } = [];
    /// <summary>首个关键帧在标题时间轴上的位置（秒）与时间戳，从标题开头保留时以它为起点；导出队列中的来源不记录。</summary>
    public double FirstFrameTime { get; set; }
    public long FirstFramePts { get; set; }

    public static ProjectDisc From(DiscInput input, double firstFrameTime = 0, long firstFramePts = 0) => new()
    {
        Kind = input.Kind, Title = input.TitleNumber, Angle = input.Angle, Duration = input.Duration.TotalSeconds,
        Segments = [.. input.Segments], FirstFrameTime = firstFrameTime, FirstFramePts = firstFramePts
    };

    internal DiscInput ToInput(string path) =>
        new(Kind, path, Title, Angle, TimeSpan.FromSeconds(Duration), Segments.ToArray());

    internal bool IsValid => Enum.IsDefined(Kind) && Title is >= 0 and <= 99_999 && Angle is >= 0 and <= 99 &&
        IsTime(Duration) && IsTime(FirstFrameTime) && FirstFramePts != long.MinValue &&
        Segments is { Count: <= MaximumSegments } && (Kind == DiscKind.BluRay || Segments.Count == 0) &&
        Segments.All(segment => segment is not null && segment.InPts90k >= 0 && segment.OutPts90k >= segment.InPts90k &&
                                segment.RelativeStart90k >= 0 && segment.TitleEndByte >= segment.TitleStartByte);

    private static bool IsTime(double value) =>
        double.IsFinite(value) && value >= 0 && value <= TimeSpan.MaxValue.TotalSeconds / 4;
}
