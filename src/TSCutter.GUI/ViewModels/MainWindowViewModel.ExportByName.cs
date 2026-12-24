using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Classic.CommonControls.Dialogs;
using CommunityToolkit.Mvvm.Input;
using TSCutter.Core.Editing;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Files;
using TSCutter.GUI.ViewModels.Editing;

namespace TSCutter.GUI.ViewModels;

public partial class MainWindowViewModel
{
    private bool CanExportByName => CanExportAll;

    /// <summary>
    /// 按名称导出参与导出的片段：同名片段按起点顺序合并成一个以名称命名的文件，未命名的片段与分别导出相同，各写一个文件。
    /// 文件按每组最早的起点排序，写到与分别导出相同的输出目录。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanExportByName))]
    private async Task ExportByNameAsync()
    {
        if (_videoInstance is not { } video)
            return;
        var strings = LocalizationManager.Instance;
        var clips = Clips.Where(clip => clip.IsSelected).ToArray();
        if (clips.Length == 0) return;
        var groups = ClipOutputNaming.GroupByName(clips, clip => clip.Name, clip => clip.StartTime)
            .Select(group => group.OrderBy(clip => clip.StartPosition).ToArray()).ToList();
        if (groups.FirstOrDefault(group => group.Length > 1 && !group.All(CanMergeClip)) is { } invalid)
        {
            await ShowMessageAsync(string.Format(strings.String_ExportByName_InvalidGroup, invalid[0].Name.Trim()),
                strings.String_Error, MessageBoxIcon.Error);
            return;
        }
        var outputDirectory = MediaFileAccess.Current.DefaultOutputDirectory ?? Path.GetDirectoryName(clips[0].InFileInfo.FullName)!;
        if (!await ShowConfirmAsync(string.Format(strings.String_ExportByName_Confirm, clips.Length, groups.Count, outputDirectory)))
            return;

        var exportRevision = _exportSettingsRevision;
        var boundaries = clips.Select(ClipBoundary).ToArray();
        var extension = ClipExtension;
        var reservedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(VideoPath) };
        var tasks = new List<BatchTask>();
        for (var index = 0; index < groups.Count; index++)
        {
            var group = groups[index];
            var first = group[0];
            var name = first.Name?.Trim() ?? "";
            var fileName = name.Length > 0
                ? ClipOutputNaming.GenerateGroupName(name, first.InFileInfo.FullName, index + 1,
                    group.Min(clip => clip.StartTime), group.Max(clip => clip.EndTime), extension)
                : GenerateClipFileName(first);
            var path = ClipOutputNaming.UniquePath(outputDirectory, fileName, reservedPaths);
            tasks.Add(group.Length == 1 ? CreateSeparateExportTask(first, path) : CreateMergedExportTask(group, video, path));
        }

        var dialogViewModel = _dialogService.CreateViewModel<OutputWindowViewModel>();
        dialogViewModel.SetBatchTasks(tasks);
        bool SourcesUnchanged() => ReferenceEquals(_videoInstance, video) && _exportSettingsRevision == exportRevision &&
                                   Clips.Where(clip => clip.IsSelected).SequenceEqual(clips) &&
                                   clips.Select(ClipBoundary).SequenceEqual(boundaries);
        if (!await ConfirmGradualRefreshExportAsync()) return;
        if (!await PrepareProgramTableExportAsync(dialogViewModel, selectionUnchanged: SourcesUnchanged)) return;
        if (!await PrepareTimestampNormalizationAsync(dialogViewModel, SourcesUnchanged)) return;
        if (!await ConfirmExportSpaceAsync(dialogViewModel, SourcesUnchanged)) return;
        await _dialogService.ShowDialogAsync(this, dialogViewModel).ConfigureAwait(true);

        await ForgetMissingClipOutputsAsync(tasks.Select(task => task.DestinationPath));
        // 片段已改动时不再回写状态，但导出结果仍然要告诉用户。
        if (!SourcesUnchanged())
        {
            await ShowBatchExportResultAsync(dialogViewModel);
            return;
        }
        var completed = dialogViewModel.CompletedTaskIndices.ToHashSet();
        var failed = dialogViewModel.FailedTaskIndices.ToHashSet();
        for (var index = 0; index < groups.Count; index++)
        {
            var group = groups[index];
            if (completed.Contains(index))
            {
                if (group.Length == 1)
                    MarkClipOutput(group[0], tasks[index].DestinationPath, dialogViewModel.Outcomes);
                else
                    MarkMergedOutput(group, tasks[index].DestinationPath, dialogViewModel.Outcomes);
                continue;
            }
            foreach (var clip in group)
            {
                if (failed.Contains(index))
                    clip.ExportStatus = ClipExportStatus.Failed;
                else if (clip.ExportStatus == ClipExportStatus.Exporting)
                    clip.ExportStatus = ClipExportStatus.Cancelled;
            }
        }
        OnPropertyChanged(nameof(SelectedClipEstimatedSizeStr));
        await ShowBatchExportResultAsync(dialogViewModel);
    }

    private static (long Start, long End, double StartTime, double EndTime) ClipBoundary(PickedClip clip) =>
        (clip.StartPosition, clip.EndPosition, clip.StartTime, clip.EndTime);

    /// <summary>把按起点排好序的多个片段合并导出到 <paramref name="path"/> 的批量任务，设置与合并选中剪辑相同。</summary>
    private BatchTask CreateMergedExportTask(PickedClip[] group, VideoInstance video, string path)
    {
        var merge = CreateBatchMerge(CreateMergeExportSnapshot(group, video), path);
        var first = group[0];
        return new BatchTask(first.InFileInfo.FullName, path, first.StartPosition, group[^1].EndPosition,
            merge.Ts?.ProgramId, merge.Remux?.Segments[0].Settings, first.StartTime,
            FrameAccurate: merge.FrameAccurate?.Segments[0].Settings,
            AudioDelayMs: EffectiveAudioDelayMs, AudioDelayProgramId: AudioDelayProgramId,
            AudioRebuild: CurrentAudioRebuildPlan, ExcludedPids: CurrentExcludedPids)
            { Merge = merge, RemuxContainer = TsExportContainer };
    }
}
