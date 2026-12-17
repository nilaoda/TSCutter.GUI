using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Editing;

namespace TSCutter.FFmpeg.Editing.Export;

/// <summary>时间线上的一个片段。<see cref="Number"/> 从 1 起，与按序号选择片段时一致；<see cref="End"/> 为 null 表示到文件结尾。</summary>
internal sealed record ProjectSummaryClip(int Number, string Name, string Notes, double Start, double? End, bool Selected,
    bool NeedsReview);

/// <summary>导出队列中的一项：目标（保存的路径或生成的文件名）、来源及是否可用、是否帧精确。</summary>
internal sealed record ProjectSummaryQueueItem(int Number, string Output, string SourcePath, bool SourceAvailable,
    bool FrameAccurate);

/// <summary>
/// 工程的内容摘要：源文件及是否可用、保留或删除模式、剪辑方式、时间线上的片段、合并条目数与导出队列。
/// 只读取工程文件，不打开来源；来源在原位置或工程文件夹中有同名文件时算作可用。没有时间线的工程 <see cref="SourcePath"/> 为 null。
/// </summary>
internal sealed record ProjectSummary(string ProjectPath, string? SourcePath, bool SourceAvailable, bool Remove,
    bool FrameAccurate, IReadOnlyList<ProjectSummaryClip> Clips, int JoinerEntries, IReadOnlyList<ProjectSummaryQueueItem> Queue)
{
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
        bool Available(ProjectSource source) => File.Exists(source.Path) ||
                                                File.Exists(Path.Combine(folder, Path.GetFileName(source.Path)));

        var clips = project.Source is null
            ? []
            : project.Clips.Select((clip, index) => new ProjectSummaryClip(index + 1, ProjectExportPlanner.ClipName(clip),
                clip.Notes ?? "", clip.StartTime, clip.EndPosition < 0 ? null : clip.EndTime, clip.IsSelected,
                clip.NeedsBoundaryReview)).ToArray();
        var queue = project.Queue.Select((item, index) => new ProjectSummaryQueueItem(index + 1,
            item.OutputFilePath.Length > 0 ? item.OutputFilePath : item.GeneratedFileName, item.Source.Path,
            Available(item.Source), item.FrameAccurate is not null)).ToArray();
        return new ProjectSummary(projectPath, project.Source?.Path, project.Source is { } source && Available(source),
            project.ClipMode == ClipListMode.Remove, project.CutMode == ClipCutMode.FrameAccurate, clips,
            project.Joiner?.Entries.Count ?? 0, queue);
    }
}
