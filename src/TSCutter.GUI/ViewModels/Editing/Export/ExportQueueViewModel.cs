using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Classic.CommonControls.Dialogs;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.FrameworkDialogs;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Files;

namespace TSCutter.GUI.ViewModels.Editing.Export;

/// <summary>导出队列：可以加入不同文件的片段，每项保留加入时的导出设置。</summary>
public sealed partial class ExportQueueViewModel : ObservableObject
{
    private readonly IEditorContext context;
    private readonly IDialogService dialogs;
    private readonly ExportSettingsViewModel export;
    private readonly ClipTaskBuilder taskBuilder;
    private readonly ExportPreparationViewModel preparation;
    private readonly ExportResultsViewModel results;
    private long lastItemId;
    private bool suppressNotifications;

    internal ExportQueueViewModel(IEditorContext context, IDialogService dialogs, ExportSettingsViewModel export,
        ClipTaskBuilder taskBuilder, ExportPreparationViewModel preparation, ExportResultsViewModel results)
    {
        this.context = context;
        this.dialogs = dialogs;
        this.export = export;
        this.taskBuilder = taskBuilder;
        this.preparation = preparation;
        this.results = results;
        Items.CollectionChanged += OnItemsChanged;
    }

    /// <summary>队列中的条目有增减。</summary>
    internal event Action? Changed;

    public ObservableCollection<ExportQueueItem> Items { get; } = [];

    public bool HasItems => Items.Count > 0;
    public int Count => Items.Count;
    public bool HasRemuxItems => Items.Any(item => item.RemuxSettings is not null);

    internal long NextItemId() => ++lastItemId;

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var processing = ExportFormatViewModel.ConfiguredProcessing;
        foreach (var item in e.NewItems?.OfType<ExportQueueItem>() ?? [])
            item.SizeIsUpperBound = ExportFormatViewModel.IsUpperBound(item, processing);
        NotifyChanged();
    }

    private void NotifyChanged()
    {
        if (suppressNotifications) return;
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(HasRemuxItems));
        OnPropertyChanged(nameof(Count));
        AddCommand.NotifyCanExecuteChanged();
        ClearCommand.NotifyCanExecuteChanged();
        ExportCommand.NotifyCanExecuteChanged();
        Changed?.Invoke();
    }

    /// <summary>当前片段或视频状态变化后，更新“加入导出队列”。</summary>
    internal void Refresh() => AddCommand.NotifyCanExecuteChanged();

    internal void RefreshLocalizedText()
    {
        foreach (var item in Items)
            item.RefreshLocalizedText();
    }

    /// <summary>TS 输出处理的设置变化后，重新判断各项的大小是否只是上限。</summary>
    internal void RefreshSizeUpperBound()
    {
        var processing = ExportFormatViewModel.ConfiguredProcessing;
        foreach (var item in Items)
            item.SizeIsUpperBound = ExportFormatViewModel.IsUpperBound(item, processing);
    }

    /// <summary>转换为工程中的队列任务。</summary>
    internal List<ProjectQueueItem> Capture() => Items.Select(item => new ProjectQueueItem
    {
        Name = item.Name, Notes = item.Notes, Color = item.Color, ClipIndex = item.ClipIndex,
        GeneratedFileName = item.GeneratedFileName,
        Source = new ProjectSource
        {
            Path = item.SourceFilePath,
            Disc = (item.FrameAccurate?.Disc ?? item.RemuxSettings?.Disc) is { } disc ? ProjectDisc.From(disc) : null
        },
        ProgramId = item.ProgramId,
        AudioDelayMs = item.AudioDelayMs,
        AudioDelayProgramId = item.AudioDelayProgramId,
        AudioRebuild = item.AudioRebuild?.Snapshot(),
        ExcludedPids = item.ExcludedPids?.ToList(),
        TsExportContainer = item.TsExportContainer,
        AudioLanguages = AudioTrackLanguages.Snapshot(item.AudioLanguages),
        RemuxSettings = item.RemuxSettings?.Snapshot(),
        FrameAccurate = item.FrameAccurate?.Snapshot(),
        StartPts = item.StartPts,
        EndPts = item.EndPts,
        OutputFilePath = item.OutputFilePath,
        StartTime = item.StartTimeSeconds,
        EndTime = item.EndTimeSeconds,
        StartPosition = item.StartPosition,
        EndPosition = item.EndPosition,
        StartSignature = item.StartSignature,
        EndSignature = item.EndSignature
    }).ToList();

    /// <summary>用工程中的任务替换整个队列。</summary>
    internal void Restore(IReadOnlyList<ProjectQueueItem> items)
    {
        Items.Clear();
        foreach (var saved in items)
            Items.Add(new ExportQueueItem
            {
                Name = saved.Name, Notes = saved.Notes, Color = saved.Color, ClipIndex = saved.ClipIndex,
                GeneratedFileName = saved.GeneratedFileName,
                QueueItemId = NextItemId(),
                SourceFilePath = saved.Source.Path,
                ProgramId = saved.ProgramId,
                AudioDelayMs = AudioDelay.Clamp(saved.AudioDelayMs),
                AudioDelayProgramId = saved.AudioDelayProgramId,
                AudioRebuild = saved.AudioRebuild?.Snapshot(),
                ExcludedPids = saved.ExcludedPids is { Count: > 0 } excluded ? excluded.ToArray() : null,
                TsExportContainer = saved.TsExportContainer,
                AudioLanguages = AudioTrackLanguages.Snapshot(saved.AudioLanguages),
                RemuxSettings = WithAudioDelay(saved.RemuxSettings?.Snapshot(), AudioDelay.Clamp(saved.AudioDelayMs)),
                FrameAccurate = WithAudioDelay(saved.FrameAccurate?.Snapshot(), AudioDelay.Clamp(saved.AudioDelayMs)),
                StartPts = saved.StartPts,
                EndPts = saved.EndPts,
                SourceFileName = Path.GetFileName(saved.Source.Path),
                OutputFilePath = saved.OutputFilePath,
                StartTimeSeconds = saved.StartTime,
                EndTimeSeconds = saved.EndPosition < 0 ? -1 : saved.EndTime,
                StartPosition = saved.StartPosition,
                EndPosition = saved.EndPosition,
                StartSignature = saved.StartSignature,
                EndSignature = saved.EndSignature,
                // 只有当前打开的单节目 TS 能判断帧精确任务的大小可预估；其他来源仍导出后确定。
                SizeIsApproximate = saved.FrameAccurate is not null && export.CutMode.CanEstimateSize &&
                    MediaFileUtil.PathsEqual(saved.Source.Path, context.VideoPath),
                IsTsSource = export.Format.IsTsTrackExport && MediaFileUtil.PathsEqual(saved.Source.Path, context.VideoPath),
                IsStandardTsSource = export.Format.IsStandardTs && MediaFileUtil.PathsEqual(saved.Source.Path, context.VideoPath),
                // 光盘标题的位置不是文件中的位置，大小在导出后确定。
                EstimatedBytes = saved.Source.Disc is not null ? 0 : Math.Max(0,
                    (saved.EndPosition > 0 ? saved.EndPosition :
                        new FileInfo(saved.Source.Path).Length) - saved.StartPosition)
            });
    }

    // 读取工程或队列时，导出设置中的延迟以记录的生效值为准（未启用即为 0），不沿用设置里单独保存的数值。
    internal static RemuxExportSettings? WithAudioDelay(RemuxExportSettings? settings, int effectiveMs)
    {
        if (settings is not null)
            settings.AudioDelayMs = effectiveMs;
        return settings;
    }

    private static FrameAccurateExportSettings? WithAudioDelay(FrameAccurateExportSettings? settings, int effectiveMs)
    {
        if (settings is not null)
            settings.AudioDelayMs = effectiveMs;
        return settings;
    }

    // 删除模式的片段是要删除的范围，不能加入队列。
    private bool CanAdd => !context.IsEditingJoinerEntry && !context.IsRemoveMode && CanEditSelectedClip;

    private bool CanEditSelectedClip => context.CanEditVideo && context.SelectedClip is not null;

    [RelayCommand(CanExecute = nameof(CanAdd))]
    private async Task AddAsync()
    {
        var clip = context.SelectedClip!;
        var format = export.Format;
        var cutMode = export.CutMode;
        var extension = format.Extension;
        var programId = context.OutputProgramId;
        var clipIndex = Math.Max(1, context.Clips.IndexOf(clip) + 1);
        var generatedName = await GenerateFileNameAsync(clip.InFileInfo.FullName, clip.StartTime, clip.EndTime, clip.Name, clipIndex);
        var suggestedName = await SuggestFileNameAsync(generatedName);
        if (!ReferenceEquals(context.SelectedClip, clip) || !CanEditSelectedClip) return;
        var suggestedExtension = Path.GetExtension(suggestedName).TrimStart('.').ToLowerInvariant();
        if (suggestedExtension is "ts" or "m2ts" or "mts" or "vob" || RemuxContainers.IsValid(suggestedExtension))
            suggestedName = Path.ChangeExtension(suggestedName, extension);
        var settings = new SaveFileDialogSettings
        {
            Title = LocalizationManager.Instance.String_AddToQueue,
            SuggestedFileName = suggestedName,
            Filters = [new(format.FileFilterName, [extension]), new(LocalizationManager.Instance.String_AllFiles, "*")],
            DefaultExtension = extension
        };
        var result = await dialogs.ShowSaveFileAtExportFolderAsync(context, settings, Path.GetDirectoryName(clip.InFileInfo.FullName)!);
        if (result?.Path is null) return;
        var outputPath = result.Path.LocalPath;
        var overwriteApproval = MediaFileAccess.Current.TryConsumeOverwrite(outputPath)
            ? new OverwriteApproval(outputPath) : null;
        if (!ReferenceEquals(context.SelectedClip, clip) || !CanEditSelectedClip) return;
        if (MediaFileUtil.ConflictsWithSource(outputPath, clip.InFileInfo.FullName) || Items.Any(item =>
                MediaFileUtil.ConflictsWithSource(outputPath, item.SourceFilePath) ||
                MediaFileUtil.ConflictsWithSource(item.OutputFilePath, clip.InFileInfo.FullName)))
        {
            await ShowErrorAsync(LocalizationManager.Instance.String_MergeClips_OutputMatchesSource);
            return;
        }
        if (Items.Any(item => MediaFileUtil.PathsEqual(item.OutputFilePath, outputPath)))
        {
            await ShowErrorAsync(string.Format(LocalizationManager.Instance.String_ExportQueue_DuplicateOutputPath, outputPath));
            return;
        }

        (FrameAccurateExportSettings Settings, long StartPts, long? EndPts)? frameAccurate =
            cutMode.UsesFrameAccurate ? taskBuilder.CreateFrameAccurateTask(clip) : null;
        Items.Add(new ExportQueueItem
        {
            FrameAccurate = frameAccurate?.Settings,
            StartPts = frameAccurate?.StartPts ?? 0,
            EndPts = frameAccurate?.EndPts,
            Name = clip.Name, Notes = clip.Notes, Color = clip.Color,
            ClipIndex = Math.Max(1, context.Clips.IndexOf(clip) + 1),
            GeneratedFileName = generatedName,
            QueueItemId = NextItemId(),
            SourceFilePath = clip.InFileInfo.FullName,
            ProgramId = frameAccurate is null ? programId : null,
            AudioDelayMs = export.AudioDelay.EffectiveMs,
            AudioDelayProgramId = export.AudioDelayProgramId,
            AudioRebuild = export.AudioRebuild,
            ExcludedPids = format.ExcludedPids,
            TsExportContainer = format.TsContainer,
            AudioLanguages = format.AudioLanguages,
            RemuxSettings = frameAccurate is null ? format.Remux?.Snapshot() : null,
            OutputFilePath = outputPath,
            OverwriteApproval = overwriteApproval,
            StartPosition = clip.StartPosition,
            EndPosition = clip.EndPosition,
            StartSignature = clip.StartSignature,
            EndSignature = clip.EndPosition < 0 ? null : clip.EndSignature,
            SourceFileName = Path.GetFileName(clip.InFileInfo.FullName),
            StartTimeSeconds = clip.StartTime,
            EndTimeSeconds = clip.EndTime,
            EstimatedBytes = format.IsRemux || frameAccurate is not null && !cutMode.CanEstimateSize ? 0 : Math.Max(0,
                (clip.EndPosition > 0 ? clip.EndPosition : clip.InFileInfo.Length)
                - clip.StartPosition),
            SizeIsApproximate = frameAccurate is not null && cutMode.CanEstimateSize,
            IsTsSource = format.IsTsTrackExport,
            IsStandardTsSource = format.IsStandardTs,
        });
    }

    private static Task ShowErrorAsync(string message) =>
        MainWindowMessages.ShowAsync(message, LocalizationManager.Instance.String_Error, MessageBoxIcon.Error);

    /// <summary>
    /// 只有上一项确实偏离系统默认名称时，才把它当作用户的手工命名参照；如果用户
    /// 始终沿用默认名称，则每个源文件继续独立生成文件名，仅记住输出目录。
    /// </summary>
    private async Task<string> SuggestFileNameAsync(string generatedName)
    {
        if (taskBuilder.NameTemplate != ClipOutputNaming.DefaultTemplate || Items.LastOrDefault() is not { EndTimeSeconds: >= 0 } previous)
            return generatedName;
        var previousDefault = string.IsNullOrEmpty(previous.GeneratedFileName)
            ? await GenerateFileNameAsync(previous.SourceFilePath, previous.StartTimeSeconds, previous.EndTimeSeconds,
                previous.Name, previous.ClipIndex)
            : previous.GeneratedFileName;
        return FileNamesEqual(previous.OutputFileName, previousDefault) ? generatedName : previous.OutputFileName;
    }

    private async Task<string> GenerateFileNameAsync(string sourcePath, double startSeconds, double endSeconds, string name, int index) =>
        ClipOutputNaming.Generate(taskBuilder.NameTemplate, sourcePath, name, index, startSeconds, endSeconds,
            await GetExtensionAsync(sourcePath));

    private async Task<string> GetExtensionAsync(string sourcePath)
    {
        if (MediaFileUtil.PathsEqual(sourcePath, context.VideoPath))
            return export.Format.Extension;
        try
        {
            var queued = Items.LastOrDefault(item => MediaFileUtil.PathsEqual(item.SourceFilePath, sourcePath));
            if (queued?.RemuxSettings is { } media) return media.Container;
            if (queued?.TsExportContainer is { } container) return container;
            return await Task.Run(() => TsPacketLayout.Detect(sourcePath).Extension);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 队列源文件可能暂时不可读；命名提示不应阻止当前文件加入队列。
            return Path.GetExtension(sourcePath).Equals(".m2ts", StringComparison.OrdinalIgnoreCase) ||
                   Path.GetExtension(sourcePath).Equals(".mts", StringComparison.OrdinalIgnoreCase) ? "m2ts" : "ts";
        }
    }

    private static bool FileNamesEqual(string left, string right) => string.Equals(
        left, right,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    [RelayCommand]
    private void Remove(object? item)
    {
        if (item is ExportQueueItem queueItem) Items.Remove(queueItem);
    }

    [RelayCommand(CanExecute = nameof(HasItems))]
    private void Clear() => Items.Clear();

    [RelayCommand(CanExecute = nameof(HasItems))]
    private async Task ExportAsync()
    {
        if (Items.Count == 0) return;
        if (!await MainWindowMessages.ConfirmAsync(string.Format(LocalizationManager.Instance.String_BatchExportConfirm, Items.Count)))
            return;

        var submitted = Items.ToArray();
        var tasks = submitted.Select(item =>
            new BatchTask(item.SourceFilePath, item.OutputFilePath, item.StartPosition, item.EndPosition, item.ProgramId,
                item.RemuxSettings?.Snapshot(), item.StartTimeSeconds, item.EndPosition < 0 ? null : item.EndTimeSeconds,
                item.FrameAccurate?.Snapshot(), item.StartPts, item.EndPts, item.StartSignature, item.EndSignature,
                item.AudioDelayMs, item.AudioDelayProgramId, item.AudioRebuild?.Snapshot(), item.ExcludedPids)
            { OverwriteApproval = item.OverwriteApproval, RemuxContainer = item.TsExportContainer, AudioLanguages = item.AudioLanguages }
        ).ToList();

        var output = dialogs.CreateViewModel<OutputWindowViewModel>();
        output.SetBatchTasks(tasks);
        bool IsCurrent() => Items.SequenceEqual(submitted);
        if (!await preparation.PrepareSourcesAsync(output, IsCurrent)) return;
        if (!await preparation.ConfirmSpaceAsync(output, IsCurrent)) return;
        await dialogs.ShowDialogAsync(context, output).ConfigureAwait(true);

        await ApplyResultsAsync(submitted, output);
        await results.ShowBatchAsync(output);
    }

    /// <summary>移除已完成的条目，失败的条目与导出期间新加入的条目保留。</summary>
    internal async Task ApplyResultsAsync(ExportQueueItem[] submitted, OutputWindowViewModel output)
    {
        var completed = output.CompletedTaskIndices.ToHashSet();
        var failed = output.FailedTaskIndices.ToHashSet();
        var completedItems = new HashSet<ExportQueueItem>();
        for (var index = 0; index < submitted.Length; index++)
        {
            if (completed.Contains(index))
            {
                submitted[index].Status = ClipExportStatus.Done;
                completedItems.Add(submitted[index]);
            }
            else if (failed.Contains(index)) submitted[index].Status = ClipExportStatus.Failed;
            if (index % 128 == 127) await Task.Yield();
        }
        if (completedItems.Count == 0) return;
        var remaining = Items.Where(item => !completedItems.Contains(item)).ToArray();
        if (remaining.Length == Items.Count) return;
        suppressNotifications = true;
        try
        {
            Items.Clear();
            foreach (var item in remaining) Items.Add(item);
        }
        finally
        {
            suppressNotifications = false;
            NotifyChanged();
        }
    }
}
