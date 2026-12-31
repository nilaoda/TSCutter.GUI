using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Discs;
using TSCutter.Core.Editing;

namespace TSCutter.FFmpeg.Editing.Export;

/// <summary>
/// 时间线上的一个片段。<see cref="Number"/> 从 1 起，与按序号选择片段时一致。<see cref="StartPts"/> 和 <see cref="EndPts"/>
/// 是保留的第一帧和最后一帧在视频流时间基下的 PTS；到文件结尾的片段 <see cref="End"/> 与 <see cref="EndPts"/> 为 null。
/// </summary>
internal sealed record ProjectSummaryClip(int Number, string Name, string Notes, double Start, double? End, long StartPts,
    long? EndPts, bool Selected, bool NeedsReview);

/// <summary>
/// 导出队列中的一项：目标（保存的路径或生成的文件名）、来源及是否可用、写入目标的各段、是否帧精确；来源是光盘时
/// <see cref="Disc"/> 为所选标题。单个片段只有一段；合并项的各段保持加入时的标记，重叠或相接的在导出时合并。
/// </summary>
internal sealed record ProjectSummaryQueueItem(int Number, string Output, string SourcePath, bool SourceAvailable,
    IReadOnlyList<ProjectSummaryRange> Ranges, bool FrameAccurate, ProjectDisc? Disc);

/// <summary>导出队列项中的一段（秒）；到文件结尾时 <see cref="End"/> 为 null。</summary>
internal readonly record struct ProjectSummaryRange(double Start, double? End);

/// <summary>
/// 工程的内容摘要：源文件及是否可用、保留或删除模式、剪辑方式、时间线上的片段、拼接条目数与导出队列。
/// 只读取工程文件，不打开来源；来源在原位置或工程文件夹中有同名文件时算作可用。没有时间线的工程 <see cref="SourcePath"/> 为 null。
/// 来源是 DVD 或蓝光时 <see cref="Disc"/> 为所选标题。
/// <see cref="AudioDelayMs"/> 是保存的音频延迟，<see cref="AudioDelayEnabled"/> 为真时导出时间线才应用它。
/// </summary>
internal sealed record ProjectSummary(string ProjectPath, string? SourcePath, bool SourceAvailable, bool Remove,
    bool FrameAccurate, IReadOnlyList<ProjectSummaryClip> Clips, int JoinerEntries, IReadOnlyList<ProjectSummaryQueueItem> Queue,
    ProjectDisc? Disc, int AudioDelayMs, bool AudioDelayEnabled)
{
    /// <summary>光盘类型与标题：DVD 为标题号，蓝光为播放列表文件名。</summary>
    public static string DescribeDisc(ProjectDisc disc) => disc.Kind == DiscKind.Dvd
        ? string.Create(CultureInfo.InvariantCulture, $"DVD {disc.Title}")
        : string.Create(CultureInfo.InvariantCulture, $"Blu-ray {disc.Title:D5}.mpls");

    public int SelectedClips => Clips.Count(clip => clip.Selected);

    /// <summary>读取工程文件；文件过大或内容无效时抛出 <see cref="InvalidDataException"/> 或 JSON 异常。</summary>
    public static async Task<ProjectSummary> LoadAsync(string projectPath, CancellationToken token)
    {
        projectPath = Path.GetFullPath(projectPath);
        if (new FileInfo(projectPath).Length > CutterProjectFile.MaximumProjectBytes)
            throw new InvalidDataException("The project file is too large.");
        var project = CutterProjectFile.Deserialize(await File.ReadAllTextAsync(projectPath, token).ConfigureAwait(false), out _);
        CutterProjectFile.Validate(project, checkSourceFiles: false);

        var folder = Path.GetDirectoryName(projectPath)!;
        bool Available(ProjectSource source) => CutterProjectFile.SourceExists(source, source.Path) ||
            CutterProjectFile.FindNearby(folder, source.Path, source.Disc is { IsFolder: true }) is not null;

        var clips = project.Source is null
            ? []
            : project.Clips.Select((clip, index) => new ProjectSummaryClip(index + 1, ProjectExportPlanner.ClipName(clip),
                clip.Notes ?? "", clip.StartTime, clip.EndPosition < 0 ? null : clip.EndTime,
                clip.StartPts, clip.EndPosition < 0 ? null : clip.EndPts, clip.IsSelected, clip.NeedsBoundaryReview)).ToArray();
        var queue = project.Queue.Select((item, index) => new ProjectSummaryQueueItem(index + 1,
            item.OutputFilePath.Length > 0 ? item.OutputFilePath : item.GeneratedFileName, item.Source.Path,
            Available(item.Source), item.Merge is { } merge
                ? merge.Ranges.Select(range => new ProjectSummaryRange(range.Start.Time, range.End?.Time)).ToArray()
                : [new ProjectSummaryRange(item.StartTime, item.EndPosition < 0 ? null : item.EndTime)],
            item.FrameAccurate is not null, item.Source.Disc)).ToArray();
        return new ProjectSummary(projectPath, project.Source?.Path, project.Source is { } source && Available(source),
            project.ClipMode == ClipListMode.Remove, project.CutMode == ClipCutMode.FrameAccurate, clips,
            project.Joiner?.Entries.Count ?? 0, queue, project.Source?.Disc,
            AudioDelay.Clamp(project.AudioDelayMs), project.AudioDelayEnabled);
    }
}
