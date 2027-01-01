using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Utilities;
using Classic.CommonControls.Dialogs;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.FrameworkDialogs;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Services.Discs;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Utils;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Files;
using TSCutter.GUI.Utils.Media;
using TSCutter.GUI.Web;
using TSCutter.GUI.ViewModels.Application;
using TSCutter.GUI.ViewModels.Editing;
using TSCutter.GUI.ViewModels.Editing.Export;
using TSCutter.GUI.ViewModels.Editing.Projects;
using TSCutter.GUI.ViewModels.FrameSearch;
using TSCutter.GUI.ViewModels.Preview;

namespace TSCutter.GUI.ViewModels;

public partial class MainWindowViewModel : ViewModelBase, IWeakEventSubscriber<PropertyChangedEventArgs>
{
    private static string TitleInfo => ReleaseInfo.WindowTitle;

    private static string PleaseLoadTip => LocalizationManager.Instance.String_PleaseLoadVideo;
    public string WindowTitle
    {
        get
        {
            var projectName = (Project.FilePath is null ? string.Empty :
                $" [{Path.GetFileName(Project.FilePath)}]") +
                (Project.IsRecovered ? $" ({LocalizationManager.Instance.String_Recovery_TitleMarker})" : string.Empty);
            if (IsEditingJoinerEntry)
                return $"{TitleInfo} - {JoinerEditText}{projectName}";
            if (!string.IsNullOrEmpty(VideoPath))
                return $"{TitleInfo} - {Path.GetFileName(VideoPath)}{projectName}";
            return TitleInfo + projectName;
        }
    }
    private bool _currentFileSupportsTsTools;
    private DiscInput? _discInput;
    private DiscTitleInfo? _discTitleInfo;
    private CancellationTokenSource? _discScanCancellation;
    private Exception? _previewFailure;
    private KeyFrameOverviewWindowViewModel? keyFrameOverviewWindow;
    private readonly IDialogService _dialogService;
    private readonly IConfigurationService _configService;
    private readonly EditorHistory history = new();
    private bool restoringHistory;
    
    public MainWindowViewModel(IDialogService dialogService, IConfigurationService configService)
    {
        _dialogService = dialogService;
        _configService = configService;
        Preview = new VideoPreviewViewModel(this, configService);
        ExportSettings = new ExportSettingsViewModel(this, dialogService, configService);
        ClipTasks = new ClipTaskBuilder(this, ExportSettings, configService);
        ExportPreparation = new ExportPreparationViewModel(this, dialogService, ExportSettings.CutMode);
        ExportResults = new ExportResultsViewModel(this, dialogService, configService, ExportPreparation);
        ClipExport = new ClipExportViewModel(this, dialogService, configService, ExportSettings, ClipTasks,
            ExportPreparation, ExportResults, ApplyJoinerEditCommand);
        ExportQueue = new ExportQueueViewModel(this, dialogService, ExportSettings, ClipTasks);
        ClipTranscode = new ClipTranscodeViewModel(this, ExportSettings, ClipTasks, AddClipsToTranscoder);
        RecentItems = new RecentItemsViewModel(this, configService);
        Project = new ProjectViewModel(this, dialogService, configService, RecentItems);
        // 配置监听覆盖整个窗口生命周期，关闭或重新打开视频时仍需保持同步。
        WeakEvents.ThreadSafePropertyChanged.Subscribe(_configService.CurrentConfig, this);
        _exportCurrentProgramOnly = configService.CurrentConfig.ExportCurrentProgramOnly;
        _joinerEntries.CollectionChanged += OnJoinerEntriesChanged;
        _joinerEntries.SourceInfoChanged += () =>
        {
            OnPropertyChanged(nameof(JoinerQueueText));
            if (IsEditingJoinerEntry)
                OnPropertyChanged(nameof(SelectedClipsSummaryStr));
        };
        ((INotifyPropertyChanged)_joinerEntries).PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(JoinerQueue.IsEditing))
            {
                AddToJoinerCommand.NotifyCanExecuteChanged();
                OpenJoinerCommand.NotifyCanExecuteChanged();
                Project.RefreshCommands();
            }
            else if (e.PropertyName == nameof(JoinerQueue.PreferredContainer))
                Project.NotifyChanged();
        };
        WatchPreview();
        WatchExports();
        WatchProject();
        // 片段的模式和显示序号由当前工作区列表统一维护。
        Clips.CollectionChanged += (_, e) =>
        {
            var upperBound = Format.SizeIsUpperBound;
            foreach (var clip in e.NewItems?.OfType<PickedClip>() ?? [])
            {
                clip.IsRemoval = IsRemoveMode;
                clip.SizeIsUpperBound = upperBound;
            }
            var startIndex = e.Action == NotifyCollectionChangedAction.Move
                ? Math.Min(e.OldStartingIndex, e.NewStartingIndex)
                : Math.Max(e.OldStartingIndex, e.NewStartingIndex);
            for (var index = Math.Max(0, startIndex); index < Clips.Count; index++)
                Clips[index].DisplayNumber = index + 1;
            OnPropertyChanged(nameof(ClipRanges));
            ClipExport.RefreshText();
            ExportQueue.Refresh();
            ClipTranscode.Refresh();
            ResultPreview.RefreshAvailability();
        };
        // 沿用上次的删除模式选择；打开工程时再按工程记录的模式恢复。
        ClipMode = configService.CurrentConfig.ClipListMode;
        ThemeMenu = new ThemeMenuViewModel(configService, () => ShowSettingsAsync(1));
        Tools = new ToolWindowsViewModel(dialogService, this, () => CanUseCurrentFileTools);
        // 计算型本地化文本不会随资源字典自动刷新，语言切换后需主动通知界面重新取值。
        App.LocalizationService.LanguageChanged += OnLanguageChanged;
    }

    private void OnLanguageChanged()
    {
        // 集合项的计算属性不会随资源字典自动刷新，需要逐项通知界面重新取值。
        foreach (var program in PreviewPrograms)
            program.RefreshLocalizedText();
        Preview.RefreshLocalizedText();
        ExportSettings.RefreshLocalizedText();
        foreach (var clip in Clips)
            clip.RefreshLocalizedText();
        ExportQueue.RefreshLocalizedText();
        ClipTranscode.RefreshLocalizedText();
        OnPropertyChanged(nameof(OpenTranscoderText));
        OnPropertyChanged(nameof(TranscoderStatusText));
        DurationNotice.RefreshLocalizedText();

        OnPropertyChanged(nameof(ZoomFactorStr));
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(StatusInfoText));
        OnPropertyChanged(nameof(ToolsOnlyMessage));
        OnPropertyChanged(nameof(FilteredClipSizeStr));
        ClipExport.RefreshText();
        OnPropertyChanged(nameof(SelectedClipEstimatedSizeStr));
        OnPropertyChanged(nameof(SelectedClipsSummaryStr));
        OnPropertyChanged(nameof(RemoveModeToolTip));
        OnPropertyChanged(nameof(JoinerQueueText));
        OnPropertyChanged(nameof(JoinerEditText));
        OnPropertyChanged(nameof(JoinerEditHeading));
    }

    private bool _isResolvingClipEnd;
    private CancellationTokenSource? _clipEndCancellation;

    public ThemeMenuViewModel ThemeMenu { get; }

    /// <summary>“工具”菜单中的独立工具窗口。</summary>
    public ToolWindowsViewModel Tools { get; }

    [ObservableProperty]
    public partial ObservableCollection<PickedClip> Clips { get; set; } = new();

    // SelectedClip 是当前编辑起止点的片段；IsSelected 表示参与导出，两者互不影响。
    private PickedClip? _clipSelectionAnchor;
    public int SelectedClipCount => Clips.Count(clip => clip.IsSelected);

    /// <summary>时间轴上的片段范围；不参与导出的片段也列出，画成细线。</summary>
    public IReadOnlyList<ClipTimelineRange> ClipRanges => Clips
        .Select(clip => new ClipTimelineRange(
            clip.StartTime,
            clip.EndTime < 0 ? Preview.DurationMax : clip.EndTime,
            ReferenceEquals(clip, SelectedClip), clip.DisplayName, clip.Notes, clip.Color, Removed: IsRemoveMode,
            IsIncluded: clip.IsSelected || IsEditingJoinerEntry))
        .ToArray();

    // 删除模式的片段是要删除的范围：导航条用删除颜色标出被删除的画面，终点（恢复播放的画面）不在其中。
    public IReadOnlyList<KeyFrameRetentionRange> KeyFrameStripRanges => Clips
        .Select(clip => new KeyFrameRetentionRange(
            clip.StartTime,
            clip.EndPosition < 0 ? double.PositiveInfinity : clip.EndTime,
            clip.StartPts is 0 or long.MinValue ? null : clip.StartPts,
            clip.EndPosition < 0 || clip.EndPts is 0 or long.MinValue ? null : clip.EndPts,
            IsActive: ReferenceEquals(clip, SelectedClip), clip.Color, Removed: IsRemoveMode))
        .ToArray();

    public string SelectedClipEstimatedSizeStr => IsEditingJoinerEntry ? string.Empty
        : IsRemoveMode ? RemoveModeSizeStr
        : GetSelectedMergedOutputSize(removed: false) is { } mergedSize ? mergedSize
        : SelectedClipCount > 1
        ? IsProgramExportFiltered || Format.IsRemux || CutMode.UsesFrameAccurate && !CutMode.CanEstimateSize ? FilteredClipSizeStr
            // 帧精确导出会重新编码首尾画面，合计按源字节范围预估，与片段上的“~”一致。
            : CutMode.UsesFrameAccurate
                ? LocalizationManager.Instance.String_SizePrefix + string.Format(LocalizationManager.Instance.String_SizeApproximate,
                    CommonUtil.FormatFileSize(GetSelectedClipAggregate().Bytes))
                : LocalizationManager.Instance.String_SizePrefix + (Format.SizeIsUpperBound
                    ? string.Format(LocalizationManager.Instance.String_SizeUpperBound, CommonUtil.FormatFileSize(GetSelectedClipAggregate().Bytes))
                    : CommonUtil.FormatFileSize(GetSelectedClipAggregate().Bytes))
        : Clips.FirstOrDefault(clip => clip.IsSelected) is { } single
            ? IsProgramExportFiltered || Format.IsRemux ? single.ExportSizeStr : single.EstimatedSizeStr ?? string.Empty
            : string.Empty;

    /// <summary>
    /// 选中的片段恰好是同一次合并导出（或删除模式导出）的全部片段且文件仍在时，返回输出文件的实际大小。
    /// 合并导出至少两个片段；删除模式导出可以只删除一个范围。
    /// </summary>
    private string? GetSelectedMergedOutputSize(bool removed)
    {
        var selected = Clips.Where(clip => clip.IsSelected).ToArray();
        if (selected.Length < (removed ? 1 : 2) || selected[0].MergedOutput is not { } group ||
            group.Removed != removed || group.ClipCount != selected.Length ||
            selected[0].OutputFileInfo is not { Exists: true } file ||
            selected.Any(clip => clip.MergedOutput != group || clip.OutputFileInfo is not { Exists: true } output ||
                                 !PathsEqual(file.FullName, output.FullName))) return null;
        return LocalizationManager.Instance.String_SizePrefix + CommonUtil.FormatFileSize(file.Length);
    }

    public string SelectedClipsSummaryStr
    {
        get
        {
            if (_joinerEdit is { } draft)
            {
                if (Clips.Count == 0)
                    return LocalizationManager.Instance.String_Joiner_EditEmpty;
                var ranges = JoinerExportService.NormalizeEntry(CaptureJoinerRanges(Clips, selectedOnly: false));
                var seconds = JoinerQueueItem.EstimateDuration(ranges, draft.Item.Info);
                return string.Format(LocalizationManager.Instance.String_Joiner_EditSummary,
                    Clips.Count, JoinerQueueItem.FormatDuration(seconds));
            }
            if (IsRemoveMode)
                return RemoveModeSummaryStr;
            var aggregate = GetSelectedClipAggregate();
            if (aggregate.Count == 0)
                return string.Empty;
            var duration = CommonUtil.FormatSeconds(aggregate.DurationSeconds);
            return aggregate.Count == 1
                ? string.Format(
                    LocalizationManager.Instance.String_Clips_SelectionSummarySingle,
                    aggregate.Count,
                    duration)
                : string.Format(
                    LocalizationManager.Instance.String_Clips_SelectionSummary,
                    aggregate.Count,
                    duration);
        }
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(
        nameof(AddClipCommand), nameof(RemoveClipCommand), nameof(MarkClipStartCommand),
        nameof(MarkClipEndCommand), nameof(CloseVideoClickCommand),
        nameof(SaveFrameClickCommand), nameof(ShowMediaInfoClickCommand)
    )]
    public partial PickedClip? SelectedClip { get; set; }

    partial void OnSelectedClipChanged(PickedClip? value)
    {
        foreach (var clip in Clips)
            clip.IsActive = ReferenceEquals(clip, value);
        ClipExport.RefreshCurrentClip();
        ExportQueue.Refresh();
        ClipTranscode.Refresh();
        OnPropertyChanged(nameof(SelectedClipEstimatedSizeStr));
    }

    private PickedClip[] _sizeSources = [];

    // 合计大小取自勾选的片段，它们不一定是当前编辑的片段。
    private void WatchIncludedClipSizes()
    {
        foreach (var clip in _sizeSources)
            clip.PropertyChanged -= OnIncludedClipSizeChanged;
        _sizeSources = Clips.Where(clip => clip.IsSelected).ToArray();
        foreach (var clip in _sizeSources)
            clip.PropertyChanged += OnIncludedClipSizeChanged;
    }

    private void OnIncludedClipSizeChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(PickedClip.EstimatedSizeStr))
            OnPropertyChanged(nameof(SelectedClipEstimatedSizeStr));
    }

    /// <summary>
    /// 点击片段：设为当前编辑的片段，不改变哪些片段参与导出。按住 Ctrl（或 ⌘）切换该片段是否参与导出；
    /// 按住 Shift 把上次点击的片段到该片段之间全部设为与前者相同。
    /// </summary>
    public void SelectClip(PickedClip clip, KeyModifiers modifiers = KeyModifiers.None)
    {
        // 拼接条目的草稿总是使用全部片段。
        if (IsEditingJoinerEntry)
            modifiers = KeyModifiers.None;
        if (modifiers.HasFlag(KeyModifiers.Shift) && _clipSelectionAnchor is { } anchor &&
            Clips.IndexOf(anchor) is var from and >= 0 && Clips.IndexOf(clip) is var to and >= 0)
        {
            for (var index = Math.Min(from, to); index <= Math.Max(from, to); index++)
                Clips[index].IsSelected = anchor.IsSelected;
        }
        else
        {
            if (modifiers.HasFlag(KeyModifiers.Control) || modifiers.HasFlag(KeyModifiers.Meta))
                clip.IsSelected = !clip.IsSelected;
            else
                SelectedClip = clip;
            _clipSelectionAnchor = clip;
        }

        NotifyClipSelectionChanged();
    }

    private void NotifyClipSelectionChanged()
    {
        WatchIncludedClipSizes();
        ImportClipPointsCommand.NotifyCanExecuteChanged();
        ExportClipPointsCommand.NotifyCanExecuteChanged();
        Playback.PlayClipCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(SelectedClipCount));
        AddToJoinerCommand.NotifyCanExecuteChanged();
        ApplyJoinerEditCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ClipRanges));
        OnPropertyChanged(nameof(KeyFrameStripRanges));
        OnPropertyChanged(nameof(SelectedClipEstimatedSizeStr));
        OnPropertyChanged(nameof(SelectedClipsSummaryStr));
        NotifyClipOutputChanged();
    }

    private bool CanSelectAllClips => !IsEditingJoinerEntry && Clips.Any(clip => !clip.IsSelected);

    private bool CanSelectNoClips => !IsEditingJoinerEntry && Clips.Any(clip => clip.IsSelected);

    /// <summary>勾选全部片段，不改变当前编辑的片段。</summary>
    [RelayCommand(CanExecute = nameof(CanSelectAllClips))]
    private void SelectAllClips() => SetAllClipsSelected(true);

    /// <summary>取消勾选全部片段，不改变当前编辑的片段。</summary>
    [RelayCommand(CanExecute = nameof(CanSelectNoClips))]
    private void SelectNoClips() => SetAllClipsSelected(false);

    private void SetAllClipsSelected(bool selected)
    {
        foreach (var clip in Clips)
            clip.IsSelected = selected;
        NotifyClipSelectionChanged();
    }

    /// <summary>勾选的片段、模式或视频状态变化后，更新依赖它们的操作。</summary>
    private void NotifyClipOutputChanged()
    {
        ClipExport.Refresh();
        ExportQueue.Refresh();
        ClipTranscode.Refresh();
        SelectAllClipsCommand.NotifyCanExecuteChanged();
        SelectNoClipsCommand.NotifyCanExecuteChanged();
        ResultPreview.RefreshAvailability();
    }

    private (int Count, long Bytes, double DurationSeconds) GetSelectedClipAggregate()
    {
        if (Format.IsRemux)
        {
            var selected = Clips.Where(clip => clip.IsSelected && clip.EndTime > clip.StartTime)
                .OrderBy(clip => clip.StartTime).ToArray();
            if (selected.Length == 0) return default;
            var start = selected[0].StartTime;
            var end = selected[0].EndTime;
            double duration = 0;
            foreach (var clip in selected.Skip(1))
            {
                if (clip.StartTime > end) { duration += end - start; start = clip.StartTime; }
                end = Math.Max(end, clip.EndTime);
            }
            return (selected.Length, 0, duration + end - start);
        }
        var ranges = Clips
            .Where(clip => clip.IsSelected)
            .Select(clip => new ClipAggregateRange(
                Math.Max(0, clip.StartPosition),
                clip.EndPosition > 0
                    ? Math.Min(clip.EndPosition, clip.InFileInfo.Length)
                    : clip.InFileInfo.Length,
                Math.Max(0, clip.StartTime),
                clip.EndTime < 0 ? Preview.DurationMax : clip.EndTime))
            .Where(range => range.EndPosition > range.StartPosition &&
                            range.EndTime > range.StartTime)
            .OrderBy(range => range.StartPosition)
            .ToArray();
        if (ranges.Length == 0)
            return default;

        long totalBytes = 0;
        double totalDuration = 0;
        var current = ranges[0];
        for (var index = 1; index < ranges.Length; index++)
        {
            var next = ranges[index];
            if (next.StartPosition > current.EndPosition)
            {
                totalBytes += current.EndPosition - current.StartPosition;
                totalDuration += current.EndTime - current.StartTime;
                current = next;
                continue;
            }

            // 与实际合并服务保持一致：重叠剪辑只输出一次，大小和时长按并集统计。
            current = current with
            {
                EndPosition = Math.Max(current.EndPosition, next.EndPosition),
                EndTime = Math.Max(current.EndTime, next.EndTime)
            };
        }

        totalBytes += current.EndPosition - current.StartPosition;
        totalDuration += current.EndTime - current.StartTime;
        return (ranges.Length, totalBytes, totalDuration);
    }
    
    [RelayCommand]
    private async Task JumpToStartTimeAsync(object? time)
    {
        if (time is PickedClip { StartTime: > -1 } pickedClip)
        {
            SelectClip(pickedClip);
            await Preview.JumpToTimeAsync(pickedClip.StartPts);
        }
    }
    
    [RelayCommand]
    private async Task JumpToEndTimeAsync(object? time)
    {
        if (time is PickedClip { EndTime: > -1, EndPosition: >= 0 } pickedClip)
        {
            SelectClip(pickedClip);
            await Preview.JumpToTimeAsync(pickedClip.EndPts);
        }
    }

    // 快捷键的可用条件与点击片段卡片的缩略图一致：切点已标记，且不在预览成片。
    private bool CanJumpToSelectedClipStart =>
        CanEditVideo && !ResultPreview.IsActive && SelectedClip is { HasStartThumbnail: true };
    private bool CanJumpToSelectedClipEnd =>
        CanEditVideo && !ResultPreview.IsActive && SelectedClip is { HasEndThumbnail: true };

    [RelayCommand(CanExecute = nameof(CanJumpToSelectedClipStart))]
    private Task JumpToSelectedClipStartAsync() => JumpToStartTimeAsync(SelectedClip);

    [RelayCommand(CanExecute = nameof(CanJumpToSelectedClipEnd))]
    private Task JumpToSelectedClipEndAsync() => JumpToEndTimeAsync(SelectedClip);

    [RelayCommand]
    private void FindFile(object? fileInfo)
    {
        if (fileInfo is FileInfo file)
        {
            CommonUtil.OpenFileLocation(file.FullName);
        }
    }

    [RelayCommand]
    private async Task JumpToClickAsync()
    {
        if (!IsVideoInitialized)
        {
            await MainWindowMessages.ShowAsync(LocalizationManager.Instance.String_PleaseLoadAVideo,
                LocalizationManager.Instance.String_VideoNotInit, MessageBoxIcon.Information);
            return;
        }
        
        var vm = _dialogService.CreateViewModel<JumpTimeViewModel>();
        // 预览成片时输入的是成片时间。
        var currentTimeStr = CommonUtil.FormatSeconds(ResultPreview.DisplayedTime);
        vm.InputText = currentTimeStr;
        var result = await _dialogService.ShowDialogAsync(this, vm);
        
        if (result is false || result is null || currentTimeStr == vm.InputText) return;
        
        if (CommonUtil.TryParseFormattedTime(vm.InputText, out var newTime) && newTime < ResultPreview.DisplayedDuration)
        {
            if (ResultPreview.IsActive)
            {
                await Playback.PauseForNavigationAsync();
                await Preview.Scrub.CompleteAsync();
                await ResultPreview.SeekDisplayedTimeAsync(newTime);
                return;
            }
            await Preview.SeekToTimeAndDrawFrameAsync(TimeSpan.FromSeconds(Math.Max(0, newTime - 1)));
            return;
        }

        await MainWindowMessages.ShowAsync(LocalizationManager.Instance.String_PleaseInputValidTime,
            LocalizationManager.Instance.String_WrongFormat, MessageBoxIcon.Error);
    }

    [RelayCommand]
    private async Task ProcessCommandLineAsync()
    {
        if (WebUiSession.Current is not null)
            return;
        _ = RecentItems.RefreshAsync();
        // 先处理上次未正常退出留下的工作；恢复后不再打开命令行指定的文件，以免覆盖恢复的内容。
        var recovered = await Project.Recovery.OfferAsync();
        Project.Recovery.Start();
        if (recovered)
            return;
        var args = Environment.GetCommandLineArgs();
        if (args.Length > 1 && File.Exists(args[1]))
        {
            if (ProjectViewModel.IsProjectFile(args[1]))
            {
                await Project.OpenPathAsync(args[1]);
                return;
            }
            await OpenVideoPathAsync(args[1]);
            return;
        }
        // 直接打开文件或恢复工作时不打断，留到下次启动再显示。
        await ShowThemeIntroAsync();
    }

    internal async Task ShowThemeIntroAsync()
    {
        if (!_configService.ShouldShowThemeIntro)
            return;
        // 先记下再显示，中途退出程序也不会再次出现。
        _configService.CurrentConfig.ThemeIntroShown = true;
        _configService.Save();
        await _dialogService.ShowDialogAsync(this, _dialogService.CreateViewModel<ThemeIntroWindowViewModel>());
    }

    // 暂停和定位关键帧期间可能切换视频或进入、退出条目编辑。写入标记前须核对视频和草稿。
    private async Task<bool> PrepareClipMarkAsync()
    {
        var draft = _joinerEdit;
        var video = Preview.Video;
        await Playback.PauseForNavigationAsync();
        return await Preview.SnapToKeyFrameAsync() && ReferenceEquals(draft, _joinerEdit) &&
            ReferenceEquals(video, Preview.Video);
    }

    [RelayCommand(CanExecute = nameof(CanMarkVideo))]
    private async Task AddClipAsync()
    {
        if (!await PrepareClipMarkAsync())
            return;
        RecordHistory();
        AddClipCore();
    }

    // 只有 DVD 需要按画面定位切点（跳转后的时间戳不稳定），其他来源不保存关键帧签名。
    // 关键帧剪辑保存切点关键帧本身的签名；智能剪辑的切点可以是任意帧，保存附近关键帧的签名与相对偏移。
    private static string? BoundarySignature(VideoInstance? video, PacketEndSignature signature, DvdFrameAnchor anchor,
        bool frameAccurate) =>
        video?.Disc?.Kind != DiscKind.Dvd ? null : frameAccurate ? anchor.ToTextOrNull() : signature.ToTextOrNull();

    private PickedClip AddClipCore()
    {
        var newClip = new PickedClip()
        {
            InFileInfo = new FileInfo(VideoPath),
            RequiresRemux = Format.IsRemux,
            RequiresFrameAccurate = CutMode.UsesFrameAccurate,
            UsesFrameAccurateExport = CutMode.UsesFrameAccurate,
            CanEstimateFrameAccurateSize = CutMode.CanEstimateSize,
            StartTime = Preview.Frame.Time,
            StartPosition = Math.Max(0, Preview.Frame.Position),
            StartPts = Preview.Frame.Pts,
            StartSignature = BoundarySignature(Preview.Video, Preview.Frame.EndSignature, Preview.Frame.Anchor, CutMode.UsesFrameAccurate),
            EndTime = Preview.DurationMax,
        };
        newClip.ReplaceStartThumbnail(Preview.CreateThumbnail());
        Clips.Add(newClip);
        SelectClip(newClip);
        return newClip;
    }

    private bool CanRemoveClip => CanEditSelectedClip && !ResultPreview.IsActive;

    [RelayCommand(CanExecute = nameof(CanRemoveClip))]
    private void RemoveClip()
    {
        var index = Clips.ToList().FindIndex(x => x.ClipID == SelectedClip?.ClipID);
        if (index <= -1) return;

        RecordHistory();

        var removed = Clips[index];
        Clips.RemoveAt(index);
        removed.Dispose();
        if (ReferenceEquals(_clipSelectionAnchor, removed))
            _clipSelectionAnchor = null;
        // 不自动选中其他片段：没有当前片段时标记终点会新建一段，而不是改动用户没有点选的片段。
        SelectedClip = null;
        NotifyClipSelectionChanged();
    }

    [RelayCommand(CanExecute = nameof(CanMarkSelectedClip))]
    private async Task MarkClipStartAsync()
    {
        if (!await PrepareClipMarkAsync())
            return;
        RecordHistory();
        MarkClipStartCore();
    }

    private void MarkClipStartCore()
    {
        SelectedClip!.StartTime = Preview.Frame.Time;
        SelectedClip!.StartPts = Preview.Frame.Pts;
        SelectedClip!.StartSignature = BoundarySignature(Preview.Video, Preview.Frame.EndSignature, Preview.Frame.Anchor,
            CutMode.UsesFrameAccurate);
        SelectedClip!.RequiresFrameAccurate |= CutMode.UsesFrameAccurate;
        SelectedClip!.StartPosition = Math.Max(0, Preview.Frame.Position);
        SelectedClip!.NeedsBoundaryReview = false;
        SelectedClip!.ReplaceStartThumbnail(Preview.CreateThumbnail());
        if (SelectedClip!.EndTime <= Preview.Frame.Time)
        {
            SelectedClip!.EndTime = Preview.DurationMax;
            SelectedClip!.EndPosition = -1;
            SelectedClip!.EndSignature = null;
            SelectedClip!.ReplaceEndThumbnail(null);
        }
        NotifyClipSelectionChanged();
    }

    // 并发由当前视频的扫描状态控制，更换源后不等待旧任务退出。
    [RelayCommand(CanExecute = nameof(CanMarkSelectedClip), AllowConcurrentExecutions = true)]
    private Task MarkClipEndAsync() => MarkClipEndCoreAsync(ensureSelectedClip: false);

    private async Task MarkClipEndCoreAsync(bool ensureSelectedClip)
    {
        if (!CanMarkVideo || (!ensureSelectedClip && SelectedClip is null))
            return;
        if (!await PrepareClipMarkAsync())
            return;
        // 先冻结当前显示帧。扫描期间允许导航，结果仍属于点击时的画面和片段。
        var video = Preview.Video;
        var path = VideoPath;
        var clip = SelectedClip;
        var time = Preview.Frame.Time;
        var pts = Preview.Frame.Pts;
        var position = Preview.Frame.Position;
        var pts90k = Preview.Frame.Pts90k;
        var signature = Preview.Frame.EndSignature;
        var anchor = Preview.Frame.Anchor;
        var frameAccurate = CutMode.UsesFrameAccurate;
        var thumbnail = Preview.CreateThumbnail();
        using var cancellation = new CancellationTokenSource();
        _clipEndCancellation = cancellation;
        _isResolvingClipEnd = true;
        NotifyVideoCapabilityChanged();
        try
        {
            // 帧精确导出按 PTS 定位，不需要关键帧模式的 TS 字节终点。
            var endPosition = video is { CanRemuxClip: true } || frameAccurate ? Math.Max(1, position) :
                await TsClipBoundaryResolver.ResolveEndAsync(path, position, pts90k,
                    signature, cancellation.Token, video?.EndFieldContinuation);
            if (cancellation.IsCancellationRequested || !ReferenceEquals(_clipEndCancellation, cancellation)
                || !ReferenceEquals(video, Preview.Video) || clip is not null && !Clips.Contains(clip))
                return;
            // 成功定位后才记录历史和修改片段；扫描失败不会留下半个标记。
            RecordHistory();
            if (clip is null)
            {
                clip = new PickedClip
                {
                    InFileInfo = new FileInfo(path), RequiresRemux = Format.IsRemux, UsesFrameAccurateExport = frameAccurate,
                    CanEstimateFrameAccurateSize = CutMode.CanEstimateSize
                };
                // 只标记了终点：片段从文件开头开始，起点为时间轴原点的画面（不是 PTS 0，源时间戳常常不从 0 开始）。
                clip.StartPts = video!.FirstFramePts;
                Clips.Add(clip);
                SelectClip(clip);
            }
            clip.EndTime = time;
            clip.EndPts = pts;
            clip.EndPosition = endPosition;
            clip.EndFramePosition = position;
            clip.EndSignature = BoundarySignature(video, signature, anchor, frameAccurate);
            clip.NeedsBoundaryReview = false;
            clip.RequiresFrameAccurate |= frameAccurate;
            clip.ReplaceEndThumbnail(thumbnail);
            thumbnail = null;
            if (clip.StartTime >= time)
            {
                clip.StartTime = 0;
                clip.StartPts = video!.FirstFramePts;
                clip.StartPosition = 0;
                clip.StartSignature = null;
                clip.ReplaceStartThumbnail(null);
            }
            NotifyClipSelectionChanged();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // 关闭或更换视频时取消尚未完成的边界扫描。
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Unable to mark clip end: {exception}");
            if (!cancellation.IsCancellationRequested && ReferenceEquals(_clipEndCancellation, cancellation)
                && ReferenceEquals(video, Preview.Video))
                await MainWindowMessages.ShowAsync(LocalizationManager.Instance.String_ClipEndBoundaryFailed,
                    LocalizationManager.Instance.String_Error, MessageBoxIcon.Error);
        }
        finally
        {
            thumbnail?.Dispose();
            // 旧扫描的结束回调不能解锁或清除新视频的扫描。
            if (ReferenceEquals(_clipEndCancellation, cancellation))
            {
                _clipEndCancellation = null;
                _isResolvingClipEnd = false;
                NotifyVideoCapabilityChanged();
            }
        }
    }

    /// <summary>
    /// 按一段的范围添加片段：定位到段的开始添加片段，再定位到段的结束标记终点（到结尾的段保留到文件末尾），
    /// 起止与手动标记相同地按当前剪辑模式确定。片段以节目名或章节名命名；EPG 时间不精确，节目片段标记为需要核对起止。
    /// </summary>
    [RelayCommand]
    private async Task AddClipFromSegmentAsync(TimelineSegmentItem? item)
    {
        if (item is null || !CanMarkVideo)
            return;
        var draft = _joinerEdit;
        var video = Preview.Video;
        await Playback.PauseForNavigationAsync();
        await Preview.SeekToTimeAndDrawFrameAsync(TimeSpan.FromSeconds(item.JumpStartSeconds));
        if (!CanMarkVideo || !ReferenceEquals(draft, _joinerEdit) || !ReferenceEquals(video, Preview.Video))
            return;
        // 定位终点前，片段会暂时延伸到文件末尾。此时禁止加入片段拼接或应用条目修改。
        _addingBoundedSegmentClip = !item.EndsAtEnd;
        AddToJoinerCommand.NotifyCanExecuteChanged();
        ApplyJoinerEditCommand.NotifyCanExecuteChanged();
        try
        {
            RecordHistory();
            var clip = AddClipCore();
            clip.Name = item.Title;
            if (!item.EndsAtEnd)
            {
                await Preview.SeekToTimeAndDrawFrameAsync(TimeSpan.FromSeconds(item.EndSeconds));
                if (ReferenceEquals(SelectedClip, clip))
                    await MarkClipEndCoreAsync(ensureSelectedClip: false);
            }
            if (item.Kind == TimelineSegmentKind.EpgProgram && Clips.Contains(clip))
                clip.NeedsBoundaryReview = true;
        }
        finally
        {
            _addingBoundedSegmentClip = false;
            AddToJoinerCommand.NotifyCanExecuteChanged();
            ApplyJoinerEditCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(CanMarkVideo))]
    private async Task MarkClipStartShortcutAsync()
    {
        if (!await PrepareClipMarkAsync())
            return;
        RecordHistory();
        // 当前画面在选中片段已标记的终点处或之后时，新建一段而不是改动选中片段，按 I、O 即可连续剪出多段。
        if (SelectedClip is { } clip && clip.EndTime < Preview.DurationMax && Preview.Frame.Time >= clip.EndTime)
        {
            AddClipCore();
            return;
        }
        EnsureSelectedClipCore();
        MarkClipStartCore();
    }

    [RelayCommand(CanExecute = nameof(CanMarkVideo), AllowConcurrentExecutions = true)]
    private Task MarkClipEndShortcutAsync() => MarkClipEndCoreAsync(ensureSelectedClip: true);

    private void EnsureSelectedClipCore()
    {
        if (SelectedClip is null)
            AddClipCore();
    }

    private bool CanUndo => !clipPointTransferActive && !ResultPreview.IsActive && history.CanUndo;
    private bool CanRedo => !clipPointTransferActive && !ResultPreview.IsActive && history.CanRedo;

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo()
    {
        if (history.Undo(CaptureCounterpart) is not { } step)
            return;

        RestoreEditorState(step.Target, step.Current);
        NotifyHistoryChanged();
    }

    [RelayCommand(CanExecute = nameof(CanRedo))]
    private void Redo()
    {
        if (history.Redo(CaptureCounterpart) is not { } step)
            return;

        RestoreEditorState(step.Target, step.Current);
        NotifyHistoryChanged();
    }

    private EditorStateSnapshot CaptureCounterpart(EditorStateSnapshot target) =>
        CaptureEditorState(includeModes: target.CutMode is not null);

    private void RecordHistory() => PushHistory(includeModes: false);

    /// <summary>
    /// 整批操作（导入剪辑点）的撤销记录：同时记录剪辑模式与保留／删除模式，撤销时一并恢复；
    /// 移出列表的片段保留在返回的记录中，撤销或重做时连同缩略图恢复。
    /// </summary>
    private EditorStateSnapshot? RecordBulkHistory()
    {
        if (PushHistory(includeModes: true) is not { } entry)
            return null;
        entry.DetachedClips = [];
        return entry;
    }

    private EditorStateSnapshot? PushHistory(bool includeModes)
    {
        if (restoringHistory)
            return null;
        var state = CaptureEditorState(includeModes);
        history.Record(state);
        NotifyHistoryChanged();
        return state;
    }

    private void ClearHistory()
    {
        history.Clear();
        NotifyHistoryChanged();
    }

    private void NotifyHistoryChanged()
    {
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
    }

    private EditorStateSnapshot CaptureEditorState(bool includeModes = false)
    {
        var snapshot = new EditorStateSnapshot(
            Clips.Select(ClipStateSnapshot.Create).ToArray(),
            SelectedClip?.ClipID,
            _clipSelectionAnchor?.ClipID,
            ExportSettings.Revision,
            includeModes ? CutMode.Mode : null,
            includeModes ? ClipMode : null);
        history.CacheThumbnails(snapshot, Clips);
        return snapshot;
    }

    /// <param name="counterpart">撤销或重做时为对方记录的当前状态；整批操作移出列表的片段转存到其中，再次撤销或重做时连同缩略图恢复。</param>
    private void RestoreEditorState(EditorStateSnapshot snapshot, EditorStateSnapshot? counterpart = null)
    {
        // 撤销/重做已取代当前编辑，旧结尾扫描不能再写回复用的片段对象。
        CancelClipEndScan();
        restoringHistory = true;
        try
        {
            // 只有整批操作的记录带有模式；普通编辑的撤销不改变工具栏上的模式开关。
            if (snapshot.CutMode is { } cutMode && cutMode != CutMode.Mode)
            {
                CutMode.Apply(cutMode);
                ExportSettings.AdvanceRevision();
            }
            if (snapshot.ClipMode is { } clipMode)
                ClipMode = clipMode;
            var detached = snapshot.DetachedClips;
            snapshot.DetachedClips = null;
            var existing = Clips.Concat(detached ?? []).ToDictionary(clip => clip.ClipID);
            var targetIds = snapshot.Clips.Select(state => state.ClipId).ToHashSet();
            foreach (var clip in Clips.Where(clip => !targetIds.Contains(clip.ClipID)))
            {
                if (detached is not null && counterpart is not null)
                    (counterpart.DetachedClips ??= []).Add(clip);
                else
                    clip.Dispose();
            }
            foreach (var clip in detached ?? [])
                if (!targetIds.Contains(clip.ClipID))
                    clip.Dispose();

            var restored = new List<PickedClip>(snapshot.Clips.Count);
            foreach (var state in snapshot.Clips)
            {
                if (!existing.TryGetValue(state.ClipId, out var clip))
                {
                    clip = new PickedClip(state.ClipId)
                    {
                        // 勾选不计入撤销记录：仍在列表中的片段保持现在的勾选，只有重新建立的片段取记录中的值。
                        IsSelected = state.IsSelected,
                        InFileInfo = new FileInfo(state.FilePath), RequiresRemux = Format.IsRemux,
                        UsesFrameAccurateExport = CutMode.UsesFrameAccurate,
                        CanEstimateFrameAccurateSize = CutMode.CanEstimateSize
                    };
                }

                state.ApplyTo(clip, history);
                if (snapshot.ExportSettingsRevision != ExportSettings.Revision) clip.InvalidateExport();
                restored.Add(clip);
            }

            Clips.Clear();
            foreach (var clip in restored)
                Clips.Add(clip);

            SelectedClip = snapshot.SelectedClipId is { } selectedId
                ? Clips.FirstOrDefault(clip => clip.ClipID == selectedId)
                : null;
            // 当前片段没有变化时不会触发属性通知，这里统一更新卡片的高亮。
            foreach (var clip in Clips)
                clip.IsActive = ReferenceEquals(clip, SelectedClip);
            _clipSelectionAnchor = snapshot.SelectionAnchorId is { } anchorId
                ? Clips.FirstOrDefault(clip => clip.ClipID == anchorId)
                : null;
            NotifyClipSelectionChanged();
        }
        finally
        {
            restoringHistory = false;
            NotifyVideoCapabilityChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(CanUsePreview))]
    private async Task KeyFrameOverviewClickAsync()
    {
        keyFrameOverviewWindow?.CloseWindow();
        var dialogViewModel = _dialogService.CreateViewModel<KeyFrameOverviewWindowViewModel>();
        dialogViewModel.FilePath = VideoPath;
        dialogViewModel.EnableSdrToneMapping = Preview.EnableSdrToneMapping;
        dialogViewModel.StreamSelection = Preview.StreamSelection;
        dialogViewModel.Disc = Preview.Video?.Disc;
        keyFrameOverviewWindow = dialogViewModel;
        try
        {
            await _dialogService.ShowDialogAsync(this, dialogViewModel);
            await dialogViewModel.ClosedTask;
            if (dialogViewModel.SelectedTime is { } time)
                await OnOverviewTimeSelected(time);
        }
        finally
        {
            if (ReferenceEquals(keyFrameOverviewWindow, dialogViewModel))
                keyFrameOverviewWindow = null;
        }
    }

    [RelayCommand(CanExecute = nameof(CanUsePreview))]
    private async Task ThumbnailSheetClickAsync()
    {
        var dialogViewModel = _dialogService.CreateViewModel<ThumbnailSheetWindowViewModel>();
        dialogViewModel.FilePath = VideoPath;
        dialogViewModel.EnableSdrToneMapping = Preview.EnableSdrToneMapping;
        dialogViewModel.StreamSelection = Preview.StreamSelection;
        dialogViewModel.Disc = Preview.Video?.Disc;
        await _dialogService.ShowDialogAsync(this, dialogViewModel);
    }

    [RelayCommand(CanExecute = nameof(CanUsePreview))]
    private async Task FrameSearchClickAsync()
    {
        var manager = _dialogService.CreateViewModel<FrameTemplateManagerWindowViewModel>();
        manager.FilePath = VideoPath;
        manager.EnableSdrToneMapping = Preview.EnableSdrToneMapping;
        manager.CurrentTimeSeconds = Preview.CurrentTime;
        manager.SearchFromCurrent = Preview.CurrentTime > 0;
        await _dialogService.ShowDialogAsync(this, manager);
        if (manager.ChosenTemplate is not { } template) return;

        var search = _dialogService.CreateViewModel<FrameSearchWindowViewModel>();
        search.FilePath = VideoPath;
        search.EnableSdrToneMapping = Preview.EnableSdrToneMapping;
        search.StreamSelection = Preview.StreamSelection;
        search.Disc = Preview.Video?.Disc;
        search.Template = template;
        search.StartTime = manager.SearchFromCurrent
            ? TimeSpan.FromSeconds(manager.CurrentTimeSeconds) : TimeSpan.Zero;
        await _dialogService.ShowDialogAsync(this, search);
        await search.ClosedTask;
        if (search.SelectedTime is { } time)
            await OnOverviewTimeSelected(time);
    }

    private async Task OnOverviewTimeSelected(TimeSpan time)
    {
        if (!IsVideoInitialized)
            return;
        try
        {
            await Preview.Scrub.CompleteAsync();
            await Preview.SeekToPictureAndDrawFrameAsync(time);
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Overview seek failed: {exception.Message}");
        }
    }

    [RelayCommand(CanExecute = nameof(CanUseCurrentFile))]
    private async Task CloseVideoClickAsync()
    {
        if (!await Project.ConfirmReplacementAsync(keepJoiner: true)) return;
        Close();
        ClearVars();
        Project.SetPath(null);
        if (ExportQueue.Count == 0 && !HasJoinerEntries)
            Project.Recovery.Discard();
    }

    [RelayCommand(CanExecute = nameof(CanUseCurrentFile))]
    private async Task ShowMediaInfoClickAsync()
    {
        var dialogViewModel = _dialogService.CreateViewModel<MediainfoWindowViewModel>();
        dialogViewModel.FilePath = VideoPath;
        dialogViewModel.DiscVideo = _discInput is not null ? Preview.Video : null;
        dialogViewModel.DiscTitle = _discTitleInfo;
        dialogViewModel.SegmentItems = Segments.CreateListItems();
        dialogViewModel.ListsEpgPrograms = Segments.HasItems && !Segments.ShowsChapters;
        dialogViewModel.ShowsSegments = Segments.IsEnabled;
        await _dialogService.ShowDialogAsync(this, dialogViewModel);
        if (dialogViewModel.JumpTarget is { } target)
            await Segments.JumpToStartAsync(target);
    }

    private string DiscKindLabel(DiscKind kind) => kind == DiscKind.BluRay
        ? LocalizationManager.Instance.String_Disc_KindBluRay
        : LocalizationManager.Instance.String_Disc_KindDvd;

    [RelayCommand(CanExecute = nameof(CanUsePreview))]
    private async Task SaveFrameClickAsync()
    {
        await Playback.PauseForNavigationAsync();
        var sourceSize = Preview.FrameSourceSize;
        var correctAspectRatio = Preview.NeedsAspectRatioCorrection;
        var sourcePath = VideoPath;
        var timestamp = Preview.CurrentTime;
        using var snapshot = await Preview.CaptureAsync();
        if (snapshot is null) return;

        var captureVm = _dialogService.CreateViewModel<CaptureFrameViewModel>();
        var dialogResult = await _dialogService.ShowDialogAsync(this, captureVm);
        if (dialogResult != true) return;

        if (captureVm.IsSaveToFile)
        {
            var defaultName = Path.GetFileNameWithoutExtension(sourcePath) + $"_{CommonUtil.FormatSeconds(timestamp, true)}";
            var isPng = captureVm.IsPngFormat;
            var ext = isPng ? "png" : "jpg";
            var filterName = isPng
                ? LocalizationManager.Instance.String_PngImages
                : LocalizationManager.Instance.String_JpgImages;
            var settings = new SaveFileDialogSettings
            {
                Title = LocalizationManager.Instance.String_SaveFrame,
                SuggestedFileName = defaultName + "." + ext,
                Filters = [new(filterName, [ext])],
                DefaultExtension = ext
            };
            var result = await _dialogService.ShowSaveFileAtExportFolderAsync(this, settings, Path.GetDirectoryName(sourcePath));
            if (result is null) return;

            var outputPath = result.Path!.LocalPath;
            await Task.Run(() =>
            {
                using var correctedBitmap = ImageUtil.CreateSampleAspectRatioCorrectedBitmap(
                    snapshot, sourceSize, correctAspectRatio);
                var bitmapToSave = correctedBitmap ?? snapshot;
                return MediaFileAccess.Current.WriteOutputAsync(outputPath, stream =>
                {
                    if (isPng)
                        bitmapToSave.Save(stream);
                    else
                        ImageUtil.SaveAsJpeg(bitmapToSave, stream);
                    return Task.CompletedTask;
                }, sources: [sourcePath]);
            });
        }
        else
        {
            using var correctedBitmap = await Task.Run(() => ImageUtil.CreateSampleAspectRatioCorrectedBitmap(
                snapshot, sourceSize, correctAspectRatio));
            await ImageUtil.CopyBitmapToClipboardAsync(correctedBitmap ?? snapshot, captureVm.IsPngFormat);
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowTitle), nameof(IsPreviewOnly),
        nameof(HasCurrentFile), nameof(CanUseCurrentFile), nameof(CanUseCurrentFileTools),
        nameof(IsToolsOnly), nameof(ToolsOnlyMessage), nameof(StatusInfoText), nameof(ShowRecentStartPage))]
    public partial string VideoPath { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ZoomFactorStr))]
    public partial double ZoomFactor { get; set; } = 1.0;
    [ObservableProperty]
    public partial double OffsetX { get; set; } = 0;
    [ObservableProperty]
    public partial double OffsetY { get; set; } = 0;

    public AppConfig ViewerPreferences => _configService.CurrentConfig;

    public bool ShowImageNavigator
    {
        get => ViewerPreferences.ShowImageNavigator;
        set
        {
            if (value == ShowImageNavigator)
                return;
            ViewerPreferences.ShowImageNavigator = value;
            _configService.Save();
        }
    }

    void IWeakEventSubscriber<PropertyChangedEventArgs>.OnEvent(object? sender, WeakEvent ev, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppConfig.ShowImageNavigator))
            OnPropertyChanged(nameof(ShowImageNavigator));
        else if (e.PropertyName == nameof(AppConfig.ShowKeyFrameStrip))
            Strip.OnKeyFramesPreferenceChanged();
        else if (e.PropertyName == nameof(AppConfig.ShowAudioWaveform))
            Strip.OnWaveformPreferenceChanged();
        else if (e.PropertyName == nameof(AppConfig.KeyFrameStripThumbnailSize))
            Strip.OnThumbnailSizePreferenceChanged();
        else if (e.PropertyName == nameof(AppConfig.ShowTimelineSegments))
            Segments.OnPreferenceChanged();
        else if (e.PropertyName is nameof(AppConfig.ThemeName) or nameof(AppConfig.DarkThemeName))
            ThemeMenu.UpdateChecks();
        else if (e.PropertyName is nameof(AppConfig.AutoSaveRecovery) or nameof(AppConfig.AutoSaveIntervalSeconds))
            Project.Recovery.ApplySettings();
    }

    public double MaxZoomFactor => 3.0;
    public double MinZoomFactor => 0.1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusInfoText))]
    public partial string VideoInfoText { get; set; } = PleaseLoadTip;

    public string StatusInfoText => ExportPreparation.IsCheckingTimestamps
        ? LocalizationManager.Instance.String_TsExport_Checking
        : IsToolsOnly
        ? LocalizationManager.Instance.String_Status_ToolsOnly
        : IsVideoInitialized
        ? $"{VideoInfoText}{(IsPreviewOnly ? $" | {LocalizationManager.Instance.String_PreviewOnly}" : string.Empty)} | {Preview.DecodeCost,3}ms"
        : PleaseLoadTip;

    public string ZoomFactorStr => string.Format(LocalizationManager.Instance.String_ZoomFactor, $"{ZoomFactor * 100.0:0}");

    [RelayCommand]
    private void OpenFileInExplorer()
    {
        CommonUtil.OpenFileLocation(VideoPath);
    }

    [RelayCommand]
    private void ExitApplication()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktopApp)
        {
            desktopApp.MainWindow?.Close();
        }
    }
    
    /// <summary>本次运行中已经打开过更新窗口或下载页面。</summary>
    internal bool HasCheckedForUpdates { get; private set; }

    [RelayCommand]
    private void CheckUpdate()
    {
        HasCheckedForUpdates = true;
        if (WebUiSession.Current is null)
            Process.Start(new ProcessStartInfo("https://github.com/nilaoda/TSCutter.GUI/releases") { UseShellExecute = true });
    }

    /// <summary>Shows the in-app update dialog; a null argument performs a manual check.</summary>
    [RelayCommand]
    private async Task ShowUpdateDialogAsync(UpdateInfo? info)
    {
        if (WebUiSession.Current is not null)
            return;
        HasCheckedForUpdates = true;
        if (App.ConfigService?.CurrentConfig.EnableInPlaceUpdates == false)
        {
            CheckUpdateCommand.Execute(null);
            return;
        }
        var (target, checkFailed) = info is null
            ? await VersionChecker.CheckForUpdateAsync(forceRefresh: true)
            : (info, false);
        var viewModel = App.UpdatesInfoDialog;
        viewModel.Prepare(target, checkFailed);
        await _dialogService.ShowDialogAsync(this, viewModel);
    }
    
    [RelayCommand]
    private async Task ShowAboutDialogAsync()
    {
        var dialogViewModel = _dialogService.CreateViewModel<AboutWindowViewModel>();
        await _dialogService.ShowDialogAsync(this, dialogViewModel);
    }

    /// <summary>打开本机 MCP 服务窗口；网页端编辑进程不提供本机服务。</summary>
    [RelayCommand]
    private async Task ShowMcpServiceAsync()
    {
        if (WebUiSession.Current is not null)
            return;
        var dialogViewModel = _dialogService.CreateViewModel<McpServiceWindowViewModel>();
        await _dialogService.ShowDialogAsync(this, dialogViewModel);
    }
    
    [RelayCommand(CanExecute = nameof(CanLoadVideo))]
    private async Task LoadVideoClickAsync()
    {
        var settings = new OpenFileDialogSettings()
        {
            Title = LocalizationManager.Instance.String_OpenVideoFile,
            Filters = VideoFileFilters.Open
        };
        var result = await _dialogService.ShowOpenFilesAtImportFolderAsync(this, settings);
        if (!result.Any()) return;

        await OpenVideoPathAsync(result[0].LocalPath);
    }

    [RelayCommand(CanExecute = nameof(CanLoadVideo))]
    private async Task OpenDiscFolderAsync()
    {
        var selected = await _dialogService.ShowOpenFolderAtImportFolderAsync(this, new OpenFolderDialogSettings
        {
            Title = LocalizationManager.Instance.String_Disc_OpenFolder
        });
        if (selected?.Path is not null && CanLoadVideo)
            await OpenDiscAsync(selected.Path.LocalPath);
    }

    private async Task OpenVideoPathAsync(string path)
    {
        if (clipPointTransferActive)
            return;
        if (Preview.IsLoading)
            return;
        if (!MediaFileAccess.Current.AllowsInput(path))
        {
            await MainWindowMessages.ShowAsync(LocalizationManager.Instance.String_WebUi_MediaOutside,
                LocalizationManager.Instance.String_Error, MessageBoxIcon.Error);
            return;
        }
        if (DiscScanService.IsDiscPath(path))
        {
            await OpenDiscAsync(path);
            return;
        }
        if (!await Project.ConfirmReplacementAsync(keepJoiner: true) || Preview.IsLoading) return;
        _discInput = null;
        _discTitleInfo = null;
        VideoPath = path;
        if (!await LoadVideoAsync())
            return;
        RecentItems.Record(new RecentItem { Kind = RecentItemKind.Video, Path = path });
        // 拖放、最近打开和命令行打开成功后同样记住导入目录。
        DialogFolderMemory.Shared.RememberImport(path);
    }

    // 光盘镜像和目录先经 libbluray/libdvdread 枚举标题，
    // 用户选择标题后再打开预览。
    private async Task OpenDiscAsync(string sourcePath, RecentItem? previous = null)
    {
        if (WebUiSession.Current is not null)
        {
            await MainWindowMessages.ShowAsync(LocalizationManager.Instance.String_WebUi_DiscUnavailable,
                LocalizationManager.Instance.String_Error, MessageBoxIcon.Error);
            return;
        }
        if (Preview.IsLoading)
            return;
        if (!await Project.ConfirmReplacementAsync(keepJoiner: true) || Preview.IsLoading)
            return;
        using var cancellation = new CancellationTokenSource();
        _discScanCancellation = cancellation;
        Preview.IsLoading = true;
        NotifyVideoCapabilityChanged();
        DiscInput? selectedInput = null;
        DiscTitleInfo? selectedTitle = null;
        try
        {
            var scan = await ExportPreparation.RunAsync((_, token) =>
            {
                return ScanAsync(token);
            }, caption: LocalizationManager.Instance.String_Disc_Scanning);
            cancellation.Token.ThrowIfCancellationRequested();
            var dialog = _dialogService.CreateViewModel<ViewModels.Discs.DiscTitleSelectionViewModel>();
            dialog.Initialize(scan.Inputs[scan.RecommendedIndex].SourcePath, scan,
                previous?.DiscTitle is { } title ? (previous.DiscInputPath, title) : null);
            await _dialogService.ShowDialogAsync(this, dialog);
            cancellation.Token.ThrowIfCancellationRequested();
            if (dialog.DialogResult == true)
            {
                selectedInput = dialog.SelectedInput;
                selectedTitle = dialog.SelectedTitle;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            if (!cancellation.IsCancellationRequested)
                await MainWindowMessages.ShowAsync(DiscScanService.DescribeFailure(exception),
                    LocalizationManager.Instance.String_FailedToLoadVideo, MessageBoxIcon.Error);
        }
        finally
        {
            if (ReferenceEquals(_discScanCancellation, cancellation))
                _discScanCancellation = null;
            Preview.IsLoading = false;
            NotifyVideoCapabilityChanged();
        }
        if (selectedInput is null || cancellation.IsCancellationRequested)
            return;
        _discInput = selectedInput;
        _discTitleInfo = selectedTitle;
        VideoPath = selectedInput.SourcePath;
        if (await LoadVideoAsync())
        {
            RecentItems.Record(new RecentItem
            {
                Kind = RecentItemKind.Disc, Path = sourcePath, DiscKind = selectedInput.Kind,
                DiscInputPath = selectedInput.SourcePath, DiscTitle = selectedInput.TitleNumber
            });
            DialogFolderMemory.Shared.RememberImport(sourcePath);
        }

        async Task<DiscScanResult> ScanAsync(CancellationToken token)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, cancellation.Token);
            return await DiscScanService.ScanAsync(sourcePath, linked.Token);
        }
    }

    [RelayCommand]
    private async Task SettingsClickAsync() => await ShowSettingsAsync(0);

    private async Task ShowSettingsAsync(int tabIndex)
    {
        var dialogViewModel = _dialogService.CreateViewModel<SettingsWindowViewModel>();
        dialogViewModel.SelectedTabIndex = tabIndex;
        var processing = ExportFormatViewModel.ConfiguredProcessing;
        await _dialogService.ShowDialogAsync(this, dialogViewModel);
        var changedProcessing = processing ^ ExportFormatViewModel.ConfiguredProcessing;
        if (changedProcessing != TsOutputProcessing.None)
        {
            if (Format.IsStandardTs ||
                (changedProcessing & ~TsOutputProcessing.RemoveStuffingPackets) != TsOutputProcessing.None)
                ExportSettings.Invalidate();
            Format.NotifyTracksChanged(selectionChanged: false);
        }
        // 设置中可能关闭了记录、清空了列表或切换了语言。
        await RecentItems.RefreshAsync();
    }

    private void CancelClipEndScan()
    {
        _clipEndCancellation?.Cancel();
        _clipEndCancellation = null;
        _isResolvingClipEnd = false;
    }

    private void ClearVars()
    {
        CancelJoinerDraft();
        clipPointCancellation?.Cancel();
        Playback.Reset();
        Preview.IsPlaybackFrame = false;
        Strip.Reset();
        Segments.Reset();
        DurationNotice.Reset();
        ExportSettings.AudioDelay.Reset();
        Preview.SetDynamicRange(VideoDynamicRange.Standard);
        SetPreviewTrackChoices([], null);
        Subtitles.SetTracks([]);
        Playback.SetAudioTracks([]);
        _currentFileSupportsTsTools = false;
        _previewFailure = null;
        CancelClipEndScan();
        keyFrameOverviewWindow?.CloseWindow();
        keyFrameOverviewWindow = null;
        Preview.Scrub.Stop();
        VideoInfoText = PleaseLoadTip;
        Preview.ClearPicture();
        DisposeClipThumbnails();
        Clips.Clear();
        SelectedClip = null;
        _clipSelectionAnchor = null;
        NotifyClipSelectionChanged();
        Preview.ResetPosition();
        ClearHistory();
        NotifyVideoCapabilityChanged();
    }

    private Task<bool> LoadVideoAsync(VideoInstance? prepared = null) => LoadVideoCoreAsync(prepared, null);

    private async Task<bool> LoadVideoCoreAsync(VideoInstance? prepared, DecodeResult? preparedFrame,
        string? preparedSource = null, CancellationToken cancellationToken = default)
    {
        var uninstalled = prepared;
        var replacingSource = false;
        Preview.IsLoading = true;
        // 换源从等待预览任务时就禁用标记，避免用旧画面的位置扫描新路径。
        Preview.DecodingOpCount++;
        try
        {
            CancelClipEndScan();
            _discScanCancellation?.Cancel();
            await Preview.WaitForIdleAsync();
            cancellationToken.ThrowIfCancellationRequested();
            replacingSource = true;
            if (preparedSource is not null)
            {
                _discInput = null;
                _discTitleInfo = null;
                VideoPath = preparedSource;
            }
            ClearVars();
            ResetProjectPreferences();
            Preview.ResetOptions();
            Project.SetPath(null);
            Preview.Video?.Close();
            await Preview.RunDecodeAsync(async () =>
            {
                var video = prepared ?? Preview.CreateVideo(VideoPath, disc: _discInput);
                Preview.Video = video;
                uninstalled = null;
                if (prepared is null)
                    await video.InitVideoAsync();
                Format.SetRemux(null);
                SetPreviewTrackChoices(video.PreviewPrograms, video.StreamSelection);
                Subtitles.SetTracks(video.PreviewSubtitleTracks);
                Playback.SetAudioTracks(video.PreviewAudioTracks);
                Preview.UpdateDecodeMode();
                VideoInfoText = _discInput is { } disc
                    ? string.Format(LocalizationManager.Instance.String_Disc_InfoText,
                        DiscKindLabel(disc.Kind), disc.TitleNumber, video.GetVideoInfoText(includeFileSize: false))
                    : video.GetVideoInfoText();
                Preview.DurationMax = video.GetVideoDurationInSeconds();
                Preview.TimelineViewport.Reset(
                    Preview.DurationMax,
                    video.EstimatedKeyFrameIntervalSeconds);
        
                CloseVideoClickCommand.NotifyCanExecuteChanged();
                SaveFrameClickCommand.NotifyCanExecuteChanged();
                ShowMediaInfoClickCommand.NotifyCanExecuteChanged();
                KeyFrameOverviewClickCommand.NotifyCanExecuteChanged();
                ThumbnailSheetClickCommand.NotifyCanExecuteChanged();
                FrameSearchClickCommand.NotifyCanExecuteChanged();
                NotifyVideoCapabilityChanged();

                if (preparedFrame is { } frame)
                {
                    preparedFrame = null;
                    Preview.ShowFrame(frame);
                }
                else
                    await Preview.DrawNextFrameCoreAsync(1, propagateFailure: true);
                Segments.Load(video);
                Strip.Request(Preview.CurrentTime, immediate: true, currentPts: Preview.Frame.Pts);
                // 发送消息通知 View 执行 FitCommand
                WeakReferenceMessenger.Default.Send(new FitMessage());
            });
            cancellationToken.ThrowIfCancellationRequested();
            DurationNotice.Check(Preview.Video, VideoPath);
            if (Preview.Video is { HasIncompleteMatroska: true })
                await MainWindowMessages.ShowAsync(LocalizationManager.Instance.String_Matroska_IncompleteWarning,
                    LocalizationManager.Instance.String_Matroska_IncompleteTitle, MessageBoxIcon.Warning);
            if (Preview.Video is { ScrambledTracks.Count: > 0 } scrambled)
                await MainWindowMessages.ShowAsync(string.Format(LocalizationManager.Instance.String_PartiallyScrambledTs,
                        string.Join(Environment.NewLine, scrambled.ScrambledTracks.Select(track => track.Description))),
                    LocalizationManager.Instance.String_PartiallyScrambledTsTitle, MessageBoxIcon.Warning);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception e)
        {
            if (preparedSource is not null && !replacingSource)
                throw;

            var failedPrograms = Preview.Video?.PreviewPrograms ?? [];
            var failedSelection = Preview.Video?.StreamSelection;
            ClearVars();
            Preview.Video?.Dispose();
            Preview.Video = null;
            Console.WriteLine($"Failed to load video: {e}");
            // 项目导入仍要求可靠的预览与剪辑状态；普通文件打开可降级为工具模式。
            if (prepared is null && _discInput is null && await TryRetainFileForToolsAsync(e))
            {
                SetPreviewTrackChoices(failedPrograms, failedSelection);
                return true;
            }

            VideoPath = string.Empty;
            _discInput = null;
            _discTitleInfo = null;
            if (preparedSource is not null)
                throw; // 由拼接窗口按当前语言显示错误，不再弹出常规的文件打开失败提示。
            await MainWindowMessages.ShowAsync(PreviewFailureText.FormatOpen(e),
                LocalizationManager.Instance.String_FailedToLoadVideo,
                MessageBoxIcon.Error);
            return false;
        }
        finally
        {
            if (preparedFrame is not null)
                VideoPreviewViewModel.DisposeResult(preparedFrame);
            uninstalled?.Dispose();
            Preview.IsLoading = false;
            Preview.DecodingOpCount = Math.Max(0, Preview.DecodingOpCount - 1);
            NotifyVideoCapabilityChanged();
        }
    }

    private async Task<bool> TryRetainFileForToolsAsync(Exception failure)
    {
        try
        {
            if (failure is NotSupportedException)
                return false;
            // 无视频轨道的文件已完成媒体探测，仅保留媒体信息入口。
            // 其他预览失败仍做有界探测，确认 TS 工具支持的包结构。
            var probe = failure is NoVideoStreamException ? default :
                await Task.Run(() => TsScramblingProbe.Probe(VideoPath));
            if (!probe.IsSupportedTransportStream &&
                failure is not (VideoDecoderUnavailableException or NoVideoStreamException))
                return false;

            _currentFileSupportsTsTools = probe.IsSupportedTransportStream;
            _previewFailure = failure;
            NotifyVideoCapabilityChanged();
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.WriteLine($"Cannot retain file for tools: {exception.Message}");
            return false;
        }
    }

    [RelayCommand]
    private void DragOver(DragEventArgs? e)
    {
        if (e is null)
            return;
        var filePath = CheckDropPath(e, requireExistingSource: false);
        e.DragEffects = filePath is not null ? DragDropEffects.Copy : DragDropEffects.None;
    }

    [RelayCommand]
    private async Task Drop(DragEventArgs? e)
    {
        var filePath = CheckDropPath(e, requireExistingSource: true);
        if (filePath is not null)
        {
            if (ProjectViewModel.IsProjectFile(filePath))
            {
                await Project.OpenPathAsync(filePath);
                return;
            }
            await OpenVideoPathAsync(filePath);
        }
    }

    private string? CheckDropPath(DragEventArgs? e, bool requireExistingSource)
    {
        if (e is null || Preview.IsLoading)
            return null;
        if (!e.Data.Contains(DataFormats.Files))
            return null;

        var fileNames = e.Data.GetFiles()?.ToArray();
        if (fileNames is not { Length: > 0 })
            return null;
        var filePath = fileNames[0].Path.LocalPath;
        if (Directory.Exists(filePath))
        {
            var root = DiscScanService.GetDirectoryRoot(filePath);
            if (root is null)
                return null;
            filePath = root;
        }
        if ((!requireExistingSource || File.Exists(filePath) || Directory.Exists(filePath))
            && (string.IsNullOrWhiteSpace(VideoPath) || !PathsEqual(VideoPath, filePath)))
        {
            return filePath;
        }
        return null;
    }

    public void Close()
    {
        CancelJoinerDraft();
        // 结束条目编辑会还原编辑前的模式，恢复偏好须在其后。
        ResetProjectPreferences();
        clipPointCancellation?.Cancel();
        ExportPreparation.Cancel();
        Playback.Stop();
        Strip.Reset();
        Segments.Reset();
        DurationNotice.Reset();
        ExportSettings.AudioDelay.Reset();
        _previewSelectionCancellation?.Cancel();
        SetPreviewTrackChoices([], null);
        Subtitles.SetTracks([]);
        Playback.SetAudioTracks([]);
        CancelClipEndScan();
        keyFrameOverviewWindow?.CloseWindow();
        keyFrameOverviewWindow = null;
        Preview.ReleaseVideo();
        DisposeClipThumbnails();
        VideoPath = string.Empty;
        _discInput = null;
        _discTitleInfo = null;
        _discScanCancellation?.Cancel();
        _discScanCancellation = null;
    }

    // 文件工具独立读取源文件，拖动预览时仍可使用；换源加载期间才需要禁用。
    public bool HasCurrentFile => !string.IsNullOrEmpty(VideoPath);
    public bool CanUseCurrentFile => HasCurrentFile && !Preview.IsLoading;
    public bool CanUseCurrentFileTools => CanUseCurrentFile && (Preview.Video is { CanBinaryClip: true } || _currentFileSupportsTsTools);
    public bool IsToolsOnly => HasCurrentFile && _previewFailure is not null;
    public string ToolsOnlyMessage => _previewFailure is null ? string.Empty :
        $"{LocalizationManager.Instance.String_ToolsOnly_Title}\n\n{PreviewFailureText.FormatOpen(_previewFailure)}\n\n" +
        (_currentFileSupportsTsTools
            ? LocalizationManager.Instance.String_ToolsOnly_TsHint
            : LocalizationManager.Instance.String_ToolsOnly_MediaHint);

    public bool IsPreviewOnly => IsVideoInitialized && !CanEditVideo;

    private bool CanEditVideo => !Preview.IsLoading && !clipPointTransferActive && Preview.Video is { Inited: true, CanClip: true };
    private bool CanEditSelectedClip => CanEditVideo && HasSelectedClip;
    // 标记取已显示帧的快照，后台 seek 不影响可用状态；加载、边界扫描和无效帧仍需禁用。
    private bool CanMarkVideo => CanEditVideo && !ResultPreview.IsActive && !_isResolvingClipEnd
        && (Preview.IsPlaybackFrame || Preview.Frame.Position >= 0 || Format.IsRemux || CutMode.UsesFrameAccurate) && Preview.Frame.Pts != long.MinValue;
    private bool CanMarkSelectedClip => CanMarkVideo && HasSelectedClip;

    private void NotifyVideoCapabilityChanged()
    {
        SyncSizeUpperBound();
        NotifyPreviewTrackChoicesChanged();
        OnPropertyChanged(nameof(IsVideoInitialized));
        OnPropertyChanged(nameof(ShowRecentStartPage));
        RecentItems.RefreshCommands();
        Preview.NotifyCapabilityChanged();
        SaveFrameClickCommand.NotifyCanExecuteChanged();
        KeyFrameOverviewClickCommand.NotifyCanExecuteChanged();
        ThumbnailSheetClickCommand.NotifyCanExecuteChanged();
        FrameSearchClickCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanUseCurrentFile));
        OnPropertyChanged(nameof(CanUseCurrentFileTools));
        OnPropertyChanged(nameof(CanUseFileToolsMenu));
        OnPropertyChanged(nameof(CanUsePlaybackBenchmark));
        OnPropertyChanged(nameof(IsToolsOnly));
        OnPropertyChanged(nameof(ToolsOnlyMessage));
        CloseVideoClickCommand.NotifyCanExecuteChanged();
        ShowMediaInfoClickCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsPreviewOnly));
        EditClipDetailsCommand.NotifyCanExecuteChanged();
        AddToJoinerCommand.NotifyCanExecuteChanged();
        ApplyJoinerEditCommand.NotifyCanExecuteChanged();
        ImportClipPointsCommand.NotifyCanExecuteChanged();
        ExportClipPointsCommand.NotifyCanExecuteChanged();
        ExportSettings.Refresh();
        OnPropertyChanged(nameof(StatusInfoText));
        AddClipCommand.NotifyCanExecuteChanged();
        RemoveClipCommand.NotifyCanExecuteChanged();
        MarkClipStartCommand.NotifyCanExecuteChanged();
        MarkClipEndCommand.NotifyCanExecuteChanged();
        MarkClipStartShortcutCommand.NotifyCanExecuteChanged();
        MarkClipEndShortcutCommand.NotifyCanExecuteChanged();
        CutMode.Refresh();
        // 打开、关闭视频或加载状态变化后，各导出命令的可用性需要重新取值。
        NotifyClipOutputChanged();
    }

    private void DisposeClipThumbnails()
    {
        foreach (var clip in Clips)
            clip.Dispose();
    }

    private bool HasSelectedClip => SelectedClip is not null;
    public bool IsVideoInitialized => Preview.IsInitialized;
    
    private static bool PathsEqual(string left, string right) => MediaFileUtil.PathsEqual(left, right);

    private readonly record struct ClipAggregateRange(
        long StartPosition,
        long EndPosition,
        double StartTime,
        double EndTime);
}
