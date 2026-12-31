using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using Classic.CommonControls.Dialogs;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.FileSystem;
using HanumanInstitute.MvvmDialogs.FrameworkDialogs;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Files;

namespace TSCutter.GUI.ViewModels.Editing.Export;

/// <summary>
/// 导出队列：每项导出为一个文件，内容是单个片段，或同一视频的几个片段合并；各项可以来自不同的视频，保留加入时的导出设置。
/// 这里加入和保存条目，在 <see cref="ExportQueueWindowViewModel"/> 中调整与导出。
/// </summary>
public sealed partial class ExportQueueViewModel : ObservableObject
{
    private readonly IEditorContext context;
    private readonly IDialogService dialogs;
    private readonly ExportSettingsViewModel export;
    private readonly ClipTaskBuilder taskBuilder;
    private IDisposable? addedMessageTimer;
    private long lastItemId;
    private bool suppressNotifications;

    internal ExportQueueViewModel(IEditorContext context, IDialogService dialogs, ExportSettingsViewModel export,
        ClipTaskBuilder taskBuilder)
    {
        this.context = context;
        this.dialogs = dialogs;
        this.export = export;
        this.taskBuilder = taskBuilder;
        Items.CollectionChanged += OnItemsChanged;
        export.CutMode.Changed += AddMergedCommand.NotifyCanExecuteChanged;
    }

    /// <summary>队列中的条目有增减或换了顺序。</summary>
    internal event Action? Changed;

    public ObservableCollection<ExportQueueItem> Items { get; } = [];

    public bool HasItems => Items.Count > 0;
    public int Count => Items.Count;
    public bool HasRemuxItems => Items.Any(item => item.RemuxSettings is not null);

    /// <summary>“导出”菜单中打开队列窗口的一项，队列不为空时写明条目数。</summary>
    public string OpenMenuText => HasItems ? string.Format(LocalizationManager.Instance.String_ExportQueue_OpenMenuCount, Count)
        : LocalizationManager.Instance.String_ExportQueue_OpenMenu;

    /// <summary>状态栏中的条目数，刚加入条目时短暂显示已加入。</summary>
    public string StatusText => string.Format(addedMessageTimer is null ? LocalizationManager.Instance.String_ExportQueue_Count
        : LocalizationManager.Instance.String_ExportQueue_Added, Count);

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
        OnPropertyChanged(nameof(OpenMenuText));
        OnPropertyChanged(nameof(StatusText));
        Changed?.Invoke();
    }

    /// <summary>条目加入后，在状态栏短暂提示。</summary>
    internal void ShowAdded()
    {
        addedMessageTimer?.Dispose();
        addedMessageTimer = DispatcherTimer.RunOnce(HideAdded, TimeSpan.FromSeconds(3));
        OnPropertyChanged(nameof(StatusText));
    }

    internal void HideAdded()
    {
        addedMessageTimer?.Dispose();
        addedMessageTimer = null;
        OnPropertyChanged(nameof(StatusText));
    }

    /// <summary>“加入导出队列”子菜单的文字，写明勾选的片段数；删除模式下最后一项加入的是删除后的视频。</summary>
    public string AddSeparatelyText => string.Format(LocalizationManager.Instance.String_ExportQueue_AddSeparately, IncludedCount);

    public string AddMergedText => string.Format(context.IsRemoveMode ? LocalizationManager.Instance.String_ExportQueue_AddRemaining
        : LocalizationManager.Instance.String_ExportQueue_AddMerged, IncludedCount);

    private int IncludedCount => context.Clips.Count(clip => clip.IsSelected);

    private PickedClip[] IncludedClips => context.Clips.Where(clip => clip.IsSelected).ToArray();

    /// <summary>当前片段、勾选的片段、剪辑模式或视频状态变化后，更新“加入导出队列”的各项。</summary>
    internal void Refresh()
    {
        AddCommand.NotifyCanExecuteChanged();
        AddSeparatelyCommand.NotifyCanExecuteChanged();
        AddMergedCommand.NotifyCanExecuteChanged();
        RefreshText();
    }

    private void RefreshText()
    {
        OnPropertyChanged(nameof(AddSeparatelyText));
        OnPropertyChanged(nameof(AddMergedText));
    }

    internal void RefreshLocalizedText()
    {
        RefreshText();
        OnPropertyChanged(nameof(OpenMenuText));
        OnPropertyChanged(nameof(StatusText));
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

    /// <summary>转换为工程中的队列任务。导出时已完成的条目等整批结束才移出队列，不写入工程，重新打开后不会再导出一次。</summary>
    internal List<ProjectQueueItem> Capture() => Items.Where(item => item.Status != ClipExportStatus.Done).Select(item => new ProjectQueueItem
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
        EndSignature = item.EndSignature,
        Merge = item.Merge
    }).ToList();

    /// <summary>用工程中的任务替换整个队列。</summary>
    internal void Restore(IReadOnlyList<ProjectQueueItem> items)
    {
        ReplaceItems(items.Select(saved =>
        {
            // 光盘标题的位置不是文件中的位置，大小在导出后确定。
            var end = saved.EndPosition > 0 || saved.Source.Disc is not null ? saved.EndPosition : new FileInfo(saved.Source.Path).Length;
            var estimatedBytes = saved.Source.Disc is not null ? 0
                : saved.Merge?.CoveredBytes(end) ?? Math.Max(0, end - saved.StartPosition);
            return new ExportQueueItem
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
                Merge = saved.Merge,
                // 只有当前打开的单节目 TS 能判断帧精确任务的大小可预估；其他来源仍导出后确定。
                SizeIsApproximate = saved.FrameAccurate is not null && export.CutMode.CanEstimateSize &&
                    (saved.Merge is null || estimatedBytes > 0) && MediaFileUtil.PathsEqual(saved.Source.Path, context.VideoPath),
                IsTsSource = export.Format.IsTsTrackExport && MediaFileUtil.PathsEqual(saved.Source.Path, context.VideoPath),
                IsStandardTsSource = export.Format.IsStandardTs && MediaFileUtil.PathsEqual(saved.Source.Path, context.VideoPath),
                EstimatedBytes = estimatedBytes
            };
        }).ToArray());
        HideAdded();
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

    private bool CanAddClips => !context.IsEditingJoinerEntry && context.CanEditVideo;

    // 删除模式的片段是要删除的范围，不能单独加入，只能加入删除后的视频。
    private bool CanAdd => CanAddClips && !context.IsRemoveMode && context.SelectedClip is not null;

    private bool CanAddSeparately => CanAddClips && !context.IsRemoveMode && IncludedCount > 0;

    private bool CanAddMerged => CanAddClips && (context.IsRemoveMode
        ? IncludedCount > 0 && IncludedClips.All(clip => clip.EndTime > clip.StartTime)
        : IncludedCount > 1 && IncludedClips.All(taskBuilder.CanMerge));

    /// <summary>选择保存位置后加入当前编辑的片段，不论它是否勾选。</summary>
    [RelayCommand(CanExecute = nameof(CanAdd))]
    private async Task AddAsync()
    {
        var clip = context.SelectedClip!;
        var clipIndex = Math.Max(1, context.Clips.IndexOf(clip) + 1);
        var generatedName = await GenerateFileNameAsync(clip.InFileInfo.FullName, clip.StartTime, clip.EndTime, clip.Name, clipIndex);
        var suggestedName = await SuggestFileNameAsync(generatedName);
        bool IsCurrent() => ReferenceEquals(context.SelectedClip, clip) && CanAdd;
        if (!IsCurrent()) return;
        var suggestedExtension = Path.GetExtension(suggestedName).TrimStart('.').ToLowerInvariant();
        if (suggestedExtension is "ts" or "m2ts" or "mts" or "tp" or "trp" or "vob" || RemuxContainers.IsValid(suggestedExtension))
            suggestedName = Path.ChangeExtension(suggestedName, export.Format.Extension);
        if (await ChooseOutputAsync(suggestedName, clip.InFileInfo.FullName, IsCurrent) is not { } output) return;
        Items.Add(CreateItem([clip], output.Path, generatedName, null, output.Approval));
        ShowAdded();
    }

    /// <summary>
    /// 把勾选的片段各加入一项，不逐个询问保存位置：与分别导出写到相同的文件夹，用默认的文件名，避开已有的文件和队列中已有的目标。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanAddSeparately))]
    private async Task AddSeparatelyAsync()
    {
        var clips = IncludedClips;
        var directory = Path.GetFullPath(ClipExportViewModel.OutputDirectory(clips));
        var reserved = FindOutputsIn(directory, Items);
        var added = clips.Select(clip =>
        {
            var path = ClipOutputNaming.UniquePath(directory, taskBuilder.CreateOutputName(clip), reserved);
            return CreateItem([clip], path, Path.GetFileName(path), null, null);
        }).ToArray();
        // 新文件名已避开现有文件，不会覆盖来源；各项来源相同，检查一次队列中的目标是否就是这个来源即可。
        if (ConflictsWithSources(added[0].OutputFilePath, added[0].SourceFilePath))
        {
            await ShowErrorAsync(context, LocalizationManager.Instance.String_MergeClips_OutputMatchesSource);
            return;
        }
        ReplaceItems([.. Items, .. added]);
        ShowAdded();
    }

    // 队列中的目标多半还没有写出，不能只看文件是否存在；按实际位置比较，同一文件夹可以有不同的写法。
    private static HashSet<string> FindOutputsIn(string directory, IEnumerable<ExportQueueItem> items)
    {
        var folder = MediaFileUtil.CanonicalDirectory(directory);
        return items.Select(item => MediaFileUtil.CanonicalPath(item.OutputFilePath))
            .Where(path => MediaFileUtil.PathComparer.Equals(Path.GetDirectoryName(path), folder))
            .Select(path => Path.Combine(directory, Path.GetFileName(path))).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>选择保存位置后，把勾选的片段加入为合并成一个文件的一项；删除模式下加入的是删除勾选范围后的视频。</summary>
    [RelayCommand(CanExecute = nameof(CanAddMerged))]
    private async Task AddMergedAsync()
    {
        var remove = context.IsRemoveMode;
        var clips = remove ? IncludedClips.OrderBy(clip => clip.StartTime).ToArray() : IncludedClips.OrderBy(clip => clip.StartPosition).ToArray();
        IReadOnlyList<KeptRange> ranges = remove ? taskBuilder.CreateKeptRanges(clips) : clips.Select(taskBuilder.CreateQueueRange).ToArray();
        if (remove && taskBuilder.FindRemovalProblem(ranges) is { } problem)
        {
            await ClipExportViewModel.ShowRemovalProblemAsync(problem, ranges);
            return;
        }

        var video = context.Video;
        var revision = export.Revision;
        var states = IncludedClips.Select(ClipStateSnapshot.Create).ToArray();
        bool IsCurrent() => CanAddMerged && context.IsRemoveMode == remove && ReferenceEquals(context.Video, video) &&
                            export.Revision == revision && IncludedClips.Select(ClipStateSnapshot.Create).SequenceEqual(states);
        var sourcePath = clips[0].InFileInfo.FullName;
        // 同一视频可以加入几个合并项，默认名称避开队列中已有的文件名。
        var generatedName = Path.GetFileName(ClipOutputNaming.UniquePath(".",
            $"{Path.GetFileNameWithoutExtension(sourcePath)}{(remove ? "_cut" : "_merged")}.{export.Format.Extension}",
            Items.Select(item => Path.GetFullPath(item.OutputFileName)).ToHashSet(StringComparer.OrdinalIgnoreCase), avoidExisting: false));
        if (await ChooseOutputAsync(generatedName, sourcePath, IsCurrent) is not { } output) return;
        Items.Add(CreateItem(clips, output.Path, generatedName, taskBuilder.CreateQueueMerge(ranges, remove), output.Approval));
        ShowAdded();
    }

    /// <summary>为新加入的一项选择保存位置；取消、冲突或选择期间片段已改动时返回 null。</summary>
    private async Task<(string Path, OverwriteApproval? Approval)?> ChooseOutputAsync(string fileName, string sourcePath, Func<bool> isCurrent)
    {
        var format = export.Format;
        var settings = new SaveFileDialogSettings
        {
            Title = LocalizationManager.Instance.String_AddToQueueTitle,
            SuggestedFileName = fileName,
            Filters = [new(format.FileFilterName, [format.Extension]), new(LocalizationManager.Instance.String_AllFiles, "*")],
            DefaultExtension = format.Extension
        };
        var result = await dialogs.ShowSaveFileAtExportFolderAsync(context, settings, Path.GetDirectoryName(sourcePath)!);
        return await CheckOutputAsync(context, result, sourcePath, isCurrent, null);
    }

    /// <summary>
    /// 确认选择的保存位置不是来源文件，也不与队列中的目标重复，<paramref name="changing"/> 自己现在的位置除外；
    /// 取消、冲突或 <paramref name="isCurrent"/> 不再成立时返回 null。
    /// </summary>
    private async Task<(string Path, OverwriteApproval? Approval)?> CheckOutputAsync(INotifyPropertyChanged owner, IDialogStorageFile? file,
        string sourcePath, Func<bool> isCurrent, ExportQueueItem? changing)
    {
        if (file?.Path is null) return null;
        var outputPath = file.Path.LocalPath;
        var overwriteApproval = MediaFileAccess.Current.TryConsumeOverwrite(outputPath)
            ? new OverwriteApproval(outputPath) : null;
        if (!isCurrent()) return null;
        if (ConflictsWithSources(outputPath, sourcePath))
        {
            await ShowErrorAsync(owner, LocalizationManager.Instance.String_MergeClips_OutputMatchesSource);
            return null;
        }
        if (Items.Any(item => item != changing && MediaFileUtil.PathsEqual(item.OutputFilePath, outputPath)))
        {
            await ShowErrorAsync(owner, string.Format(LocalizationManager.Instance.String_ExportQueue_DuplicateOutputPath, outputPath));
            return null;
        }
        return (outputPath, overwriteApproval);
    }

    /// <summary>重新选择一项的保存位置和文件名，从现在的位置开始；对话框以 <paramref name="owner"/> 为所属窗口。</summary>
    internal async Task ChangeOutputAsync(INotifyPropertyChanged owner, ExportQueueItem item, Func<bool> isCurrent)
    {
        var extension = Path.GetExtension(item.OutputFilePath).TrimStart('.');
        var settings = new SaveFileDialogSettings
        {
            Title = LocalizationManager.Instance.String_ExportQueue_ChangeOutputTitle,
            SuggestedFileName = item.OutputFileName,
            SuggestedStartLocation = Path.GetDirectoryName(item.OutputFilePath) is { Length: > 0 } folder ? new DesktopDialogStorageFolder(folder) : null,
            Filters = extension.Length == 0 ? [new(LocalizationManager.Instance.String_AllFiles, "*")]
                : [new(string.Format(LocalizationManager.Instance.String_RemuxExport_Files, extension.ToUpperInvariant()), [extension]),
                    new(LocalizationManager.Instance.String_AllFiles, "*")],
            DefaultExtension = extension
        };
        var file = await dialogs.ShowSaveFileInFolderAsync(owner, settings);
        if (await CheckOutputAsync(owner, file, item.SourceFilePath, isCurrent, item) is { } output)
        {
            SetOutput(item, output.Path, output.Approval);
            context.NotifyProjectChanged();
        }
    }

    /// <summary>把几项改存到另一个文件夹，文件名不变，避开已有的文件和队列中其他条目的目标；已在这个文件夹中的条目不变。</summary>
    internal void MoveOutputs(IReadOnlyCollection<ExportQueueItem> items, string directory)
    {
        directory = Path.GetFullPath(directory);
        var folder = MediaFileUtil.CanonicalDirectory(directory);
        var moving = items.Where(item => !MediaFileUtil.PathComparer.Equals(
            Path.GetDirectoryName(MediaFileUtil.CanonicalPath(item.OutputFilePath)), folder)).ToHashSet();
        if (moving.Count == 0)
            return;
        var reserved = FindOutputsIn(directory, Items.Where(item => !moving.Contains(item)));
        foreach (var item in Items.Where(moving.Contains))
            SetOutput(item, ClipOutputNaming.UniquePath(directory, item.OutputFileName, reserved), null);
        context.NotifyProjectChanged();
    }

    // 换了位置后按还没有导出处理。
    private static void SetOutput(ExportQueueItem item, string path, OverwriteApproval? approval)
    {
        item.OutputFilePath = path;
        item.OverwriteApproval = approval;
        item.Status = ClipExportStatus.Pending;
        item.ErrorText = "";
    }

    /// <summary>新加入的一项是否会覆盖自己或队列中其他项的来源，或者其他项会覆盖它的来源。</summary>
    private bool ConflictsWithSources(string outputPath, string sourcePath) =>
        MediaFileUtil.ConflictsWithSource(outputPath, sourcePath) ||
        Items.Select(item => item.SourceFilePath).Distinct(MediaFileUtil.PathComparer)
            .Any(source => MediaFileUtil.ConflictsWithSource(outputPath, source)) ||
        Items.Any(item => MediaFileUtil.ConflictsWithSource(item.OutputFilePath, sourcePath));

    /// <summary>
    /// 按当前导出设置生成一项。<paramref name="merge"/> 为 null 时是单个片段；否则各片段合并为一个文件，起止记录整体范围，
    /// 名称、备注和颜色在各片段相同时沿用。
    /// </summary>
    private ExportQueueItem CreateItem(PickedClip[] clips, string outputPath, string generatedName, QueueMerge? merge,
        OverwriteApproval? approval)
    {
        var format = export.Format;
        var cutMode = export.CutMode;
        var clip = clips[0];
        var source = clip.InFileInfo;
        var frameAccurate = cutMode.UsesFrameAccurate ? export.CreateFrameAccurateSettings(context.Video!) : null;
        var range = merge is null ? taskBuilder.CreateQueueRange(clip) : new KeptRange(merge.Ranges.MinBy(item => item.Start.Time).Start,
            merge.Ranges.Any(item => item.End is null) ? null : merge.Ranges.MaxBy(item => item.End!.Value.Time).End);
        var bytes = format.IsRemux || frameAccurate is not null && !cutMode.CanEstimateSize ? 0
            : merge?.CoveredBytes(source.Length) ??
              Math.Max(0, (clip.EndPosition > 0 ? clip.EndPosition : source.Length) - clip.StartPosition);
        // 删除模式的名称、备注和颜色属于被删除的范围，不用于删除后的视频。
        string Label(Func<PickedClip, string> value) =>
            merge?.EndExclusive == true || clips.Any(item => value(item) != value(clip)) ? "" : value(clip);
        return new ExportQueueItem
        {
            FrameAccurate = frameAccurate,
            StartPts = frameAccurate is not null && merge is null ? range.Start.Pts : 0,
            EndPts = frameAccurate is not null && merge is null ? range.End?.Pts : null,
            Name = Label(item => item.Name), Notes = Label(item => item.Notes), Color = Label(item => item.Color),
            ClipIndex = Math.Max(1, context.Clips.IndexOf(clip) + 1),
            GeneratedFileName = generatedName,
            QueueItemId = NextItemId(),
            SourceFilePath = source.FullName,
            ProgramId = frameAccurate is null ? context.OutputProgramId : null,
            AudioDelayMs = export.AudioDelay.EffectiveMs,
            AudioDelayProgramId = export.AudioDelayProgramId,
            AudioRebuild = export.AudioRebuild,
            ExcludedPids = format.ExcludedPids,
            TsExportContainer = format.TsContainer,
            AudioLanguages = format.AudioLanguages,
            RemuxSettings = frameAccurate is null ? format.Remux?.Snapshot() : null,
            OutputFilePath = outputPath,
            OverwriteApproval = approval,
            StartPosition = Math.Max(0, range.Start.Position),
            EndPosition = range.End?.Position ?? -1,
            StartSignature = merge is null ? range.Start.Signature : null,
            EndSignature = merge is null ? range.End?.Signature : null,
            Merge = merge,
            SourceFileName = source.Name,
            StartTimeSeconds = range.Start.Time,
            EndTimeSeconds = merge is null ? clip.EndTime : range.End?.Time ?? -1,
            EstimatedBytes = bytes,
            SizeIsApproximate = frameAccurate is not null && cutMode.CanEstimateSize && (merge is null || bytes > 0),
            IsTsSource = format.IsTsTrackExport,
            IsStandardTsSource = format.IsStandardTs
        };
    }

    private static Task ShowErrorAsync(INotifyPropertyChanged owner, string message) =>
        WindowMessages.ShowAsync(owner, message, LocalizationManager.Instance.String_Error, MessageBoxIcon.Error);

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
            return RemuxContainers.FileExtension(await Task.Run(() => TsPacketLayout.Detect(sourcePath).Extension), sourcePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 队列源文件可能暂时不可读；命名提示不应阻止当前文件加入队列。
            return RemuxContainers.FileExtension(RemuxContainers.OfFile(sourcePath) == "m2ts" ? "m2ts" : "ts", sourcePath);
        }
    }

    private static bool FileNamesEqual(string left, string right) => string.Equals(
        left, right,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>移除几项，只通知一次。</summary>
    internal void Remove(IReadOnlyCollection<ExportQueueItem> items)
    {
        suppressNotifications = true;
        try
        {
            foreach (var item in items) Items.Remove(item);
        }
        finally
        {
            suppressNotifications = false;
            NotifyChanged();
        }
    }

    /// <summary>队列中一项的导出任务，只使用加入时保存的内容，来源不必是当前打开的视频。</summary>
    internal static BatchTask CreateTask(ExportQueueItem item)
    {
        var remux = item.RemuxSettings?.Snapshot();
        var frameAccurate = item.FrameAccurate?.Snapshot();
        BatchMerge? merged = null;
        if (item.Merge is { } merge)
        {
            var sizes = merge.Ranges.Select(range => new ExportSizeSegment(range.Start.Position, range.End?.Position ?? -1,
                range.Start.Time, range.End?.Time)).ToArray();
            merged = frameAccurate is not null
                ? new(null, null, QueueMergeRequests.FrameAccurate(merge, item.SourceFilePath, item.OutputFilePath, frameAccurate), sizes,
                    OutputWindowViewModel.FormatRangeList(merge.Ranges.Select(range => (range.Start.Time, range.End?.Time))))
                : remux is not null
                    ? new(null, QueueMergeRequests.Remux(merge, item.SourceFilePath, item.OutputFilePath, remux), null, sizes, "")
                    : new(QueueMergeRequests.Transport(merge, item.SourceFilePath, item.OutputFilePath, item.ProgramId,
                        item.AudioDelayMs, item.AudioDelayProgramId), null, null, sizes, "");
        }
        return new BatchTask(item.SourceFilePath, item.OutputFilePath, item.StartPosition, item.EndPosition, item.ProgramId,
            remux, item.StartTimeSeconds, item.EndPosition < 0 ? null : item.EndTimeSeconds,
            frameAccurate, item.StartPts, item.EndPts, item.StartSignature, item.EndSignature,
            item.AudioDelayMs, item.AudioDelayProgramId, item.AudioRebuild?.Snapshot(), item.ExcludedPids)
        {
            OverwriteApproval = item.OverwriteApproval, RemuxContainer = item.TsExportContainer, AudioLanguages = item.AudioLanguages,
            Merge = merged
        };
    }

    /// <summary>移除已完成的条目；失败的条目记下原因，与没有执行的条目和导出期间新加入的条目一起保留。</summary>
    internal async Task ApplyResultsAsync(ExportQueueItem[] submitted, OutputWindowViewModel output)
    {
        var completed = output.CompletedTaskIndices.ToHashSet();
        var failed = output.FailedTaskIndices.ToHashSet();
        var completedItems = new HashSet<ExportQueueItem>();
        for (var index = 0; index < submitted.Length; index++)
        {
            var item = submitted[index];
            if (completed.Contains(index))
            {
                item.Status = ClipExportStatus.Done;
                item.ErrorText = "";
                completedItems.Add(item);
            }
            else if (failed.Contains(index))
            {
                item.Status = ClipExportStatus.Failed;
                item.ErrorText = output.SkippedTaskIndices.Contains(index) ? LocalizationManager.Instance.String_BatchResult_Skipped
                    : output.TaskErrors.GetValueOrDefault(index) is { } error ? ExportErrorText.Format(error) : "";
            }
            else if (item.Status == ClipExportStatus.Exporting) item.Status = ClipExportStatus.Pending;
            if (index % 128 == 127) await Task.Yield();
        }
        if (completedItems.Count == 0) return;
        var remaining = Items.Where(item => !completedItems.Contains(item)).ToArray();
        if (remaining.Length < Items.Count)
            ReplaceItems(remaining);
    }

    // 一次增减多项时只通知一次。
    private void ReplaceItems(ExportQueueItem[] items)
    {
        suppressNotifications = true;
        try
        {
            Items.Clear();
            foreach (var item in items) Items.Add(item);
        }
        finally
        {
            suppressNotifications = false;
            NotifyChanged();
        }
    }
}
