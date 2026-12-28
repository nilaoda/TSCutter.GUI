using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Classic.CommonControls.Dialogs;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.FrameworkDialogs;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Utils;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Files;

namespace TSCutter.GUI.ViewModels.Editing.Export;

/// <summary>片段的导出：导出所有勾选的片段（保存、合并、分别、按名称或删除后导出），或只导出指定的一段。</summary>
public sealed partial class ClipExportViewModel : ObservableObject
{
    private readonly IEditorContext context;
    private readonly IDialogService dialogs;
    private readonly IConfigurationService configService;
    private readonly ExportSettingsViewModel export;
    private readonly ClipTaskBuilder taskBuilder;
    private readonly ExportPreparationViewModel preparation;
    private readonly ExportResultsViewModel results;
    private readonly IRelayCommand applyJoinerEdit;

    internal ClipExportViewModel(IEditorContext context, IDialogService dialogs, IConfigurationService configService,
        ExportSettingsViewModel export, ClipTaskBuilder taskBuilder, ExportPreparationViewModel preparation,
        ExportResultsViewModel results, IRelayCommand applyJoinerEdit)
    {
        this.context = context;
        this.dialogs = dialogs;
        this.configService = configService;
        this.export = export;
        this.taskBuilder = taskBuilder;
        this.preparation = preparation;
        this.results = results;
        this.applyJoinerEdit = applyJoinerEdit;
        export.CutMode.Changed += MergeCommand.NotifyCanExecuteChanged;
    }

    /// <summary>导出方式有变化，成片的内容随之不同。</summary>
    internal event Action? ModeChanged;

    private int IncludedCount => context.Clips.Count(clip => clip.IsSelected);

    private PickedClip[] IncludedClips => context.Clips.Where(clip => clip.IsSelected).ToArray();

    /// <summary>
    /// 导出按钮、“导出”菜单第一项与 Ctrl+S 执行的操作：编辑合并队列条目时应用草稿，删除模式下删除勾选的范围；
    /// 其他情况下只勾选一个片段时保存该片段，勾选多个时按 <see cref="Mode"/> 导出。
    /// </summary>
    public IRelayCommand Command => context.IsEditingJoinerEntry ? applyJoinerEdit
        : context.IsRemoveMode ? RemoveRangesCommand
        : IncludedCount <= 1 ? SaveIncludedCommand
        : Mode switch
        {
            ClipOutputMode.Separate => ExportSeparatelyCommand,
            ClipOutputMode.ByName => ExportByNameCommand,
            _ => MergeCommand
        };

    public string Text
    {
        get
        {
            var strings = LocalizationManager.Instance;
            var count = IncludedCount;
            if (context.IsEditingJoinerEntry)
                return strings.String_Joiner_ApplyEdit;
            // 列表中有多个片段而只勾选一个时写明编号，它不一定是当前编辑的片段。
            var number = count == 1 && context.Clips.Count > 1 ? context.Clips.First(clip => clip.IsSelected).DisplayNumber : 0;
            if (context.IsRemoveMode)
                return count == 0 ? strings.String_RemoveMode_Export
                    : number > 0 ? string.Format(strings.String_RemoveMode_ExportNumber, number)
                    : string.Format(strings.String_RemoveMode_ExportCount, count);
            if (count <= 1)
                return number > 0 ? string.Format(strings.String_SaveClipNumber, number) : strings.String_SaveClip;
            return string.Format(Mode switch
            {
                ClipOutputMode.Separate => strings.String_ClipOutput_Separate,
                ClipOutputMode.ByName => strings.String_ClipOutput_ByName,
                _ => strings.String_ClipOutput_Merge
            }, count);
        }
    }

    /// <summary>“导出”菜单第一项的文字，与导出按钮相同；应用草稿不打开其他窗口，不加省略号。</summary>
    public string MenuText => context.IsEditingJoinerEntry ? Text
        : string.Format(LocalizationManager.Instance.String_Menu_ClipOutput, Text);

    /// <summary>“导出”菜单中单独导出当前片段的文字，有当前片段时写明编号。</summary>
    public string CurrentClipMenuText => string.Format(LocalizationManager.Instance.String_Menu_ExportCurrentClip,
        context.SelectedClip is { } clip ? $" #{clip.DisplayNumber}" : "");

    public string ToolTip
    {
        get
        {
            var strings = LocalizationManager.Instance;
            var count = IncludedCount;
            if (context.IsEditingJoinerEntry)
                return strings.String_Joiner_ApplyEditTip;
            if (count == 0)
                return context.Clips.Count == 0 ? strings.String_SaveClipTip : strings.String_ClipOutput_NoneTip;
            if (context.IsRemoveMode)
                return string.Format(strings.String_RemoveMode_ExportTip, count);
            if (count == 1)
                return string.Format(strings.String_ClipOutput_SingleTip, context.Clips.First(clip => clip.IsSelected).DisplayName);
            return string.Format(Mode switch
            {
                ClipOutputMode.Separate => strings.String_ClipOutput_SeparateTip,
                ClipOutputMode.ByName => strings.String_ClipOutput_ByNameTip,
                _ => strings.String_MergeClips_ButtonTip
            }, count);
        }
    }

    /// <summary>勾选多个片段时的导出方式，下次启动时沿用。</summary>
    public ClipOutputMode Mode
    {
        get => configService.CurrentConfig.ClipOutputMode;
        set
        {
            if (value != Mode)
            {
                configService.CurrentConfig.ClipOutputMode = value;
                configService.Save();
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsMerge));
            OnPropertyChanged(nameof(IsSeparate));
            OnPropertyChanged(nameof(IsByName));
            Refresh();
            ModeChanged?.Invoke();
        }
    }

    // 菜单中的单选项只在选中时写入，取消选中由另一项的选中带来。
    public bool IsMerge
    {
        get => !IsSeparate && !IsByName;
        set { if (value) Mode = ClipOutputMode.Merge; }
    }

    public bool IsSeparate
    {
        get => Mode == ClipOutputMode.Separate;
        set { if (value) Mode = ClipOutputMode.Separate; }
    }

    public bool IsByName
    {
        get => Mode == ClipOutputMode.ByName;
        set { if (value) Mode = ClipOutputMode.ByName; }
    }

    /// <summary>只勾选一个片段或删除模式下没有可选的导出方式。</summary>
    public bool CanChooseMode => !context.IsEditingJoinerEntry && !context.IsRemoveMode && IncludedCount > 1;

    /// <summary>勾选的片段、剪辑模式或视频状态变化后，更新各导出入口。</summary>
    internal void Refresh()
    {
        OnPropertyChanged(nameof(Command));
        OnPropertyChanged(nameof(CanChooseMode));
        RefreshText();
        ExportOnlyCommand.NotifyCanExecuteChanged();
        SaveIncludedCommand.NotifyCanExecuteChanged();
        MergeCommand.NotifyCanExecuteChanged();
        RemoveRangesCommand.NotifyCanExecuteChanged();
        RefreshCurrentClipCommands();
    }

    /// <summary>文字中带有片段编号，增删或移动片段后编号会变，也需刷新。</summary>
    internal void RefreshText()
    {
        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(MenuText));
        OnPropertyChanged(nameof(ToolTip));
        OnPropertyChanged(nameof(CurrentClipMenuText));
    }

    /// <summary>当前编辑的片段变化后更新。</summary>
    internal void RefreshCurrentClip()
    {
        OnPropertyChanged(nameof(CurrentClipMenuText));
        RefreshCurrentClipCommands();
    }

    private void RefreshCurrentClipCommands()
    {
        ExportCurrentCommand.NotifyCanExecuteChanged();
        ExportSeparatelyCommand.NotifyCanExecuteChanged();
        ExportByNameCommand.NotifyCanExecuteChanged();
    }

    private bool CanSaveIncluded => CanExportOnly && IncludedCount == 1;

    /// <summary>保存唯一勾选的片段，它不一定是当前编辑的片段。</summary>
    [RelayCommand(CanExecute = nameof(CanSaveIncluded))]
    private Task SaveIncludedAsync() => SaveAsync(context.Clips.First(clip => clip.IsSelected));

    /// <summary>片段能否单独保存；删除模式的片段是要删除的范围。</summary>
    public bool CanExportOnly => !context.IsEditingJoinerEntry && !context.IsRemoveMode && context.CanEditVideo;

    private bool CanExportClip(PickedClip? clip) => CanExportOnly;

    /// <summary>只保存指定的片段，不改变勾选。</summary>
    [RelayCommand(CanExecute = nameof(CanExportClip))]
    private async Task ExportOnlyAsync(PickedClip? clip)
    {
        if (clip is not null && CanExportOnly && context.Clips.Contains(clip))
            await SaveAsync(clip);
    }

    private bool CanExportCurrent => CanExportOnly && context.SelectedClip is not null;

    /// <summary>只保存当前编辑的片段，不论它是否勾选，也不改变勾选。</summary>
    [RelayCommand(CanExecute = nameof(CanExportCurrent))]
    private Task ExportCurrentAsync() => ExportOnlyAsync(context.SelectedClip);

    /// <summary>把 <paramref name="clip"/> 单独保存为一个文件，不论它是否参与导出。</summary>
    internal async Task SaveAsync(PickedClip clip)
    {
        var video = context.Video;
        var revision = export.Revision;
        var extension = export.Format.Extension;
        var defaultName = taskBuilder.CreateOutputName(clip);
        var task = taskBuilder.CreateSeparateTask(clip, defaultName);
        var output = dialogs.CreateViewModel<OutputWindowViewModel>();
        output.SourceFilePath = task.SourcePath;
        output.OutputPath = defaultName;
        output.StartPosition = task.StartPosition;
        output.EndPosition = task.EndPosition;
        output.ProgramId = task.ProgramId;
        output.RemuxSettings = task.RemuxSettings;
        output.FrameAccurate = task.FrameAccurate;
        output.StartPts = task.StartPts;
        output.EndPts = task.EndPts;
        output.StartSeconds = task.StartSeconds;
        output.EndSeconds = task.EndSeconds;
        output.StartSignature = task.StartSignature;
        output.EndSignature = task.EndSignature;
        output.AudioDelayMs = task.AudioDelayMs;
        output.AudioDelayProgramId = task.AudioDelayProgramId;
        output.AudioRebuild = task.AudioRebuild;
        output.ExcludedPids = task.ExcludedPids;
        output.AudioLanguages = task.AudioLanguages;
        output.RemuxContainer = task.RemuxContainer;
        bool ClipUnchanged() => export.Revision == revision && ReferenceEquals(context.Video, video) && context.Clips.Contains(clip) &&
            clip.StartPosition == task.StartPosition && clip.EndPosition == task.EndPosition &&
            clip.StartTime == task.StartSeconds &&
            (clip.EndPosition < 0 ? (double?)null : clip.EndTime) == task.EndSeconds;
        if (!await preparation.PrepareAsync(output, ClipUnchanged, [ClipTaskBuilder.ClipLabel(clip)])) return;

        var path = await ChoosePathAsync(LocalizationManager.Instance.String_SaveYourClip, defaultName, extension,
            export.Format.FileFilterName, clip.InFileInfo.FullName);
        if (path is null || !ClipUnchanged()) return;

        output.OutputPath = path;
        if (!await preparation.ConfirmSpaceAsync(output, ClipUnchanged)) return;
        await dialogs.ShowDialogAsync(context, output).ConfigureAwait(true);
        await results.ForgetMissingAsync([output.OutputPath]);
        // 片段在导出期间未被修改时才记录导出结果；结果窗口照常显示本次导出的文件。
        if (ClipUnchanged() && Succeeded(output, output.OutputPath))
        {
            ExportResultsViewModel.Record(clip, output.OutputPath, output.Outcomes);
            context.NotifyClipSizesChanged();
        }
        await results.ShowAsync(output, output.OutputPath, string.Format(LocalizationManager.Instance.String_ExportResult_Duration,
            CommonUtil.FormatSeconds(Math.Max(0, (task.EndSeconds ?? context.DurationMax) - task.StartSeconds))));
    }

    private static bool Succeeded(OutputWindowViewModel output, string path) =>
        output.Exception is null && output.DialogResult == true && File.Exists(path);

    private async Task<string?> ChoosePathAsync(string title, string fileName, string extension, string filterName, string sourcePath)
    {
        var settings = new SaveFileDialogSettings
        {
            Title = title,
            SuggestedFileName = fileName,
            Filters = [new(filterName, [extension]), new(LocalizationManager.Instance.String_AllFiles, "*")],
            DefaultExtension = extension
        };
        var result = await dialogs.ShowSaveFileAtExportFolderAsync(context, settings, Path.GetDirectoryName(sourcePath));
        return result?.Path is null ? null : result.Path.LocalPath;
    }

    private bool CanMerge => CanExportOnly && IncludedCount >= 2 && IncludedClips.All(taskBuilder.CanMerge);

    /// <summary>把勾选的片段合并为一个文件。</summary>
    [RelayCommand(CanExecute = nameof(CanMerge))]
    private async Task MergeAsync()
    {
        var clips = IncludedClips.OrderBy(clip => clip.StartPosition).ToArray();
        if (clips.Length < 2 || context.Video is not { } video) return;
        var snapshot = taskBuilder.CreateMergeSnapshot(clips, video);
        bool IsCurrent() => IsMergeCurrent(snapshot);
        if (await ExportMergedAsync(snapshot, IsCurrent, LocalizationManager.Instance.String_MergeClips_Title, "_merged") is not { } output)
            return;

        // 异步等待期间若已切换源文件、片段或导出设置，不能把旧任务结果写回当前选择。
        if (!IsCurrent()) return;
        if (Succeeded(output.Window, output.Path))
        {
            ExportResultsViewModel.RecordShared(clips, output.Path, output.Window.Outcomes);
            context.NotifyClipSizesChanged();
        }
        await results.ShowAsync(output.Window, output.Path, string.Format(LocalizationManager.Instance.String_ExportResult_Merged,
            clips.Length, CommonUtil.FormatSeconds(CoveredDuration(clips))));
    }

    private bool IsMergeCurrent(MergeExportSnapshot snapshot)
    {
        if (export.Revision != snapshot.SettingsRevision ||
            !ReferenceEquals(context.Video, snapshot.Video) || IncludedCount != snapshot.Clips.Length)
            return false;

        // 同时核对片段身份和边界，避免删除后重新添加、或改变切点时沿用旧任务。
        var currentClips = context.Clips.ToHashSet();
        for (var index = 0; index < snapshot.Clips.Length; index++)
        {
            var clip = snapshot.Clips[index];
            var range = snapshot.TsRequest.Ranges[index];
            if (!clip.IsSelected || !currentClips.Contains(clip) ||
                clip.StartPosition != range.StartPosition || clip.EndPosition != range.EndPosition ||
                clip.StartTime != range.StartTimeSeconds ||
                (clip.EndTime < 0 ? context.DurationMax : clip.EndTime) != range.EndTimeSeconds)
                return false;
        }
        return true;
    }

    /// <summary>检查、选择路径并导出为一个文件；中途取消或任务过期时返回 null。</summary>
    private async Task<(OutputWindowViewModel Window, string Path)?> ExportMergedAsync(MergeExportSnapshot snapshot,
        Func<bool> isCurrent, string title, string suffix)
    {
        // 节目表提示先于保存对话框；确认时尚未选路径，先用空路径准备同一份任务。
        var output = dialogs.CreateViewModel<OutputWindowViewModel>();
        output.AudioRebuild = export.AudioRebuild;
        output.ExcludedPids = export.Format.ExcludedPids;
        output.AudioLanguages = export.Format.AudioLanguages;
        output.RemuxContainer = export.Format.TsContainer;
        SetMergedTask(output, snapshot, string.Empty);
        if (!await preparation.PrepareAsync(output, isCurrent, snapshot.Clips.Select(ClipTaskBuilder.ClipLabel).ToArray()))
            return null;

        var sourcePath = snapshot.TsRequest.SourcePath;
        var path = await ChoosePathAsync(title, Path.GetFileNameWithoutExtension(sourcePath) + suffix + "." + snapshot.Extension,
            snapshot.Extension, snapshot.FileFilterName, sourcePath);
        if (path is null || !isCurrent()) return null;
        if (MediaFileUtil.PathsEqual(sourcePath, path))
        {
            await MainWindowMessages.ShowAsync(LocalizationManager.Instance.String_MergeClips_OutputMatchesSource,
                LocalizationManager.Instance.String_Error, MessageBoxIcon.Error);
            return null;
        }
        SetMergedTask(output, snapshot, path);
        if (!await preparation.ConfirmSpaceAsync(output, isCurrent)) return null;
        await dialogs.ShowDialogAsync(context, output);
        await results.ForgetMissingAsync([path]);
        return (output, path);
    }

    private static void SetMergedTask(OutputWindowViewModel output, MergeExportSnapshot snapshot, string path)
    {
        // 选好路径后只替换目标位置，保留准备阶段已确认的节目表处理方式。
        var merge = snapshot.CreateMerge(path);
        output.MergeSizeSegments = merge.SizeSegments;
        if (merge.FrameAccurate is { } frameAccurate)
            output.SetFrameAccurateTask(frameAccurate, merge.RangeSummary);
        else if (merge.Remux is { } remux)
            output.SetRemuxTask(remux);
        else
            output.SetMergeTask(merge.Ts!);
    }

    /// <summary>片段覆盖的总时长：按时间合并重叠部分，未标记终点的片段算到文件结尾。</summary>
    private double CoveredDuration(IEnumerable<PickedClip> clips)
    {
        var total = 0.0;
        var covered = double.NegativeInfinity;
        foreach (var (start, end) in clips.Select(clip => (clip.StartTime, clip.EndPosition < 0 ? context.DurationMax : clip.EndTime))
                     .OrderBy(range => range.StartTime))
        {
            var from = Math.Max(start, covered);
            if (end > from)
                total += end - from;
            covered = Math.Max(covered, end);
        }
        return total;
    }

    private bool CanRemoveRanges => context.IsRemoveMode && context.CanEditVideo &&
        IncludedCount >= 1 && IncludedClips.All(clip => clip.EndTime > clip.StartTime);

    /// <summary>删除选中的范围，其余部分合并为一个文件。</summary>
    [RelayCommand(CanExecute = nameof(CanRemoveRanges))]
    private async Task RemoveRangesAsync()
    {
        var strings = LocalizationManager.Instance;
        var removed = IncludedClips.OrderBy(clip => clip.StartTime).ToArray();
        if (removed.Length == 0 || context.Video is null)
            return;
        var kept = taskBuilder.CreateKeptRanges(removed);
        if (kept.Count == 0)
        {
            await MainWindowMessages.ShowAsync(strings.String_RemoveMode_NothingLeft, strings.String_RemoveMode_Title,
                MessageBoxIcon.Information);
            return;
        }
        // TS 关键帧剪辑从删除终点画面所在的包开始保留；旧工程中未记录该位置时需要重新标记终点。
        var frameAccurate = export.CutMode.UsesFrameAccurate;
        if (!frameAccurate && !export.Format.IsRemux && kept.Any(range => range.Start.Position < 0))
        {
            await MainWindowMessages.ShowAsync(strings.String_RemoveMode_RemarkEnd, strings.String_RemoveMode_Title,
                MessageBoxIcon.Warning);
            return;
        }

        var snapshot = taskBuilder.CreateRemoveSnapshot(removed, kept, frameAccurate);
        var boundaries = removed.Select(ClipStateSnapshot.Create).ToArray();
        bool IsCurrent() => context.IsRemoveMode && ReferenceEquals(context.Video, snapshot.Video) &&
                            export.Revision == snapshot.SettingsRevision &&
                            IncludedClips.OrderBy(clip => clip.StartTime)
                                .Select(ClipStateSnapshot.Create).SequenceEqual(boundaries);
        if (await ExportMergedAsync(snapshot, IsCurrent, strings.String_RemoveMode_Export, "_cut") is not { } output)
            return;
        if (Succeeded(output.Window, output.Path))
        {
            // 删除的范围共享这次的输出文件：主界面汇总显示实际大小，修改范围后记录随之失效。
            ExportResultsViewModel.RecordShared(removed, output.Path, output.Window.Outcomes, removed: true);
            context.NotifyClipSizesChanged();
        }
        var keptSeconds = kept.Sum(range => (range.End?.Time ?? context.DurationMax) - range.Start.Time);
        await results.ShowAsync(output.Window, output.Path, string.Format(strings.String_ExportResult_Removed,
            removed.Length, CommonUtil.FormatSeconds(Math.Max(0, keptSeconds))), strings.String_ExportResult_RemoveTag);
    }

    private bool CanExportFiles => CanExportOnly && IncludedCount > 0;

    /// <summary>把勾选的片段各写成一个文件。</summary>
    [RelayCommand(CanExecute = nameof(CanExportFiles))]
    private async Task ExportSeparatelyAsync()
    {
        var clips = IncludedClips;
        if (clips.Length == 0) return;
        var directory = OutputDirectory(clips);
        if (!await MainWindowMessages.ConfirmAsync(string.Format(LocalizationManager.Instance.String_ExportAllConfirm,
                clips.Length, directory))) return;
        var video = context.Video;
        var reservedPaths = ReservedPaths();
        var tasks = clips.Select(clip => taskBuilder.CreateSeparateTask(clip,
            ClipOutputNaming.UniquePath(directory, taskBuilder.CreateOutputName(clip), reservedPaths))).ToList();
        await ExportFilesAsync(clips, clips.Select(clip => new[] { clip }).ToArray(), tasks, video);
    }

    /// <summary>
    /// 按名称导出参与导出的片段：同名片段按起点顺序合并成一个以名称命名的文件，未命名的片段与分别导出相同，各写一个文件。
    /// 文件按每组最早的起点排序，写到与分别导出相同的输出目录。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanExportFiles))]
    private async Task ExportByNameAsync()
    {
        if (context.Video is not { } video)
            return;
        var strings = LocalizationManager.Instance;
        var clips = IncludedClips;
        if (clips.Length == 0) return;
        var groups = ClipOutputNaming.GroupByName(clips, clip => clip.Name, clip => clip.StartTime)
            .Select(group => group.OrderBy(clip => clip.StartPosition).ToArray()).ToArray();
        if (groups.FirstOrDefault(group => group.Length > 1 && !group.All(taskBuilder.CanMerge)) is { } invalid)
        {
            await MainWindowMessages.ShowAsync(string.Format(strings.String_ExportByName_InvalidGroup, invalid[0].Name.Trim()),
                strings.String_Error, MessageBoxIcon.Error);
            return;
        }
        var directory = OutputDirectory(clips);
        if (!await MainWindowMessages.ConfirmAsync(string.Format(strings.String_ExportByName_Confirm, clips.Length, groups.Length, directory)))
            return;

        var reservedPaths = ReservedPaths();
        var tasks = new List<BatchTask>();
        for (var index = 0; index < groups.Length; index++)
        {
            var group = groups[index];
            var first = group[0];
            var name = first.Name?.Trim() ?? "";
            var fileName = name.Length > 0
                ? ClipOutputNaming.GenerateGroupName(name, first.InFileInfo.FullName, index + 1,
                    group.Min(clip => clip.StartTime), group.Max(clip => clip.EndTime), export.Format.Extension)
                : taskBuilder.CreateOutputName(first);
            var path = ClipOutputNaming.UniquePath(directory, fileName, reservedPaths);
            tasks.Add(group.Length == 1 ? taskBuilder.CreateSeparateTask(first, path) : taskBuilder.CreateMergedTask(group, video, path));
        }
        await ExportFilesAsync(clips, groups, tasks, video);
    }

    private static string OutputDirectory(PickedClip[] clips) =>
        MediaFileAccess.Current.DefaultOutputDirectory ?? Path.GetDirectoryName(clips[0].InFileInfo.FullName)!;

    private HashSet<string> ReservedPaths() => new(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(context.VideoPath) };

    /// <summary>批量导出多个文件，<paramref name="groups"/> 与 <paramref name="tasks"/> 一一对应，每组片段写成一个文件。</summary>
    private async Task ExportFilesAsync(PickedClip[] clips, PickedClip[][] groups, List<BatchTask> tasks, VideoInstance? video)
    {
        var revision = export.Revision;
        var boundaries = clips.Select(Boundary).ToArray();
        bool SourcesUnchanged() => ReferenceEquals(context.Video, video) && export.Revision == revision &&
                                   IncludedClips.SequenceEqual(clips) && clips.Select(Boundary).SequenceEqual(boundaries);
        var output = dialogs.CreateViewModel<OutputWindowViewModel>();
        output.SetBatchTasks(tasks);
        if (!await preparation.PrepareAsync(output, SourcesUnchanged)) return;
        if (!await preparation.ConfirmSpaceAsync(output, SourcesUnchanged)) return;
        await dialogs.ShowDialogAsync(context, output).ConfigureAwait(true);

        await results.ForgetMissingAsync(tasks.Select(task => task.DestinationPath));
        // 片段已改动时不再回写状态，但导出结果仍然要告诉用户。
        if (SourcesUnchanged())
        {
            RecordFiles(groups, tasks, output);
            context.NotifyClipSizesChanged();
        }
        await results.ShowBatchAsync(output);
    }

    private static void RecordFiles(PickedClip[][] groups, List<BatchTask> tasks, OutputWindowViewModel output)
    {
        var completed = output.CompletedTaskIndices.ToHashSet();
        var failed = output.FailedTaskIndices.ToHashSet();
        for (var index = 0; index < groups.Length; index++)
        {
            var group = groups[index];
            if (completed.Contains(index))
            {
                if (group.Length == 1)
                    ExportResultsViewModel.Record(group[0], tasks[index].DestinationPath, output.Outcomes);
                else
                    ExportResultsViewModel.RecordShared(group, tasks[index].DestinationPath, output.Outcomes);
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
    }

    private static (long Start, long End, double StartTime, double EndTime) Boundary(PickedClip clip) =>
        (clip.StartPosition, clip.EndPosition, clip.StartTime, clip.EndTime);
}
