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
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media.Imaging;
using Avalonia.Utilities;
using Classic.CommonControls.Dialogs;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.FileSystem;
using HanumanInstitute.MvvmDialogs.FrameworkDialogs;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.GUI.Rendering;
using TSCutter.GUI.Rendering.Gpu;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Models.TransportStream.Processing;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Services.Discs;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Services.TransportStream.Analysis;
using TSCutter.GUI.Utils;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Discs;
using TSCutter.GUI.Utils.Files;
using TSCutter.GUI.Utils.Media;
using TSCutter.GUI.Web;
using TSCutter.GUI.Utils.TransportStream.Packets;
using TSCutter.GUI.ViewModels.Application;
using TSCutter.GUI.ViewModels.Editing;
using TSCutter.GUI.ViewModels.Media;
using TSCutter.GUI.ViewModels.FrameSearch;
using TSCutter.GUI.ViewModels.Preview;
using TSCutter.GUI.ViewModels.TransportStream.Analysis;
using TSCutter.GUI.ViewModels.TransportStream.Processing;
using TSCutter.GUI.ViewModels.TransportStream.Repair;

namespace TSCutter.GUI.ViewModels;

public partial class MainWindowViewModel : ViewModelBase, IWeakEventSubscriber<PropertyChangedEventArgs>
{
    private const int DefaultScrubPreviewWidth = 1280;
    private const int DefaultScrubPreviewHeight = 720;
    private static readonly string[] PreviewFileExtensions =
        ["ts", "m2ts", "mts", "mp4", "mkv", "mov", "avi", "webm", "m4v", "mpg", "mpeg", "vob", "wmv", "flv", "3gp", "iso"];
    private const int MaximumHistoryEntries = 100;
    private const int MaximumHistoryThumbnailEntries = 4;
    private static string TitleInfo => ReleaseInfo.WindowTitle;

    private static string PleaseLoadTip => LocalizationManager.Instance.String_PleaseLoadVideo;
    public string WindowTitle
    {
        get
        {
            var projectName = (_projectPath is null ? string.Empty :
                $" [{Path.GetFileName(_projectPath)}]") +
                (_recoveredUnsaved ? $" ({LocalizationManager.Instance.String_Recovery_TitleMarker})" : string.Empty);
            if (IsEditingJoinerEntry)
                return $"{TitleInfo} - {JoinerEditText}{projectName}";
            if (!string.IsNullOrEmpty(VideoPath))
                return $"{TitleInfo} - {Path.GetFileName(VideoPath)}{projectName}";
            return TitleInfo + projectName;
        }
    }
    private VideoInstance? _videoInstance;
    private bool _isLoadingVideo;
    internal bool IsLoadingMedia => _isLoadingVideo;
    private bool _currentFileSupportsTsTools;
    private DiscInput? _discInput;
    private DiscTitleInfo? _discTitleInfo;
    private CancellationTokenSource? _discScanCancellation;
    private Exception? _previewFailure;
    private KeyFrameOverviewWindowViewModel? keyFrameOverviewWindow;
    private readonly IDialogService _dialogService;
    private readonly IConfigurationService _configService;
    private readonly object _scrubPreviewSync = new();
    private readonly Stack<EditorStateSnapshot> _undoHistory = new();
    private readonly Stack<EditorStateSnapshot> _redoHistory = new();
    private readonly Dictionary<HistoryThumbnailKey, Bitmap> _historyThumbnails = new();
    private readonly LinkedList<HistoryThumbnailKey> _historyThumbnailOrder = new();
    private ScrubPreviewRequest? _pendingScrubPreview;
    private CancellationTokenSource? _activeScrubPreviewCancellation;
    private Task _scrubPreviewWorker = Task.CompletedTask;
    private int activeDecodeOperations;
    private TaskCompletionSource? decodeIdleCompletion;
    private Task previewDisposalTask = Task.CompletedTask;
    private long _scrubPreviewGeneration;
    private bool _acceptScrubPreviews;
    private bool _scrubPreviewWorkerRunning;
    private bool _restoringHistory;
    
    public MainWindowViewModel(IDialogService dialogService, IConfigurationService configService)
    {
        _dialogService = dialogService;
        _configService = configService;
        // 配置监听覆盖整个窗口生命周期，关闭或重新打开视频时仍需保持同步。
        WeakEvents.ThreadSafePropertyChanged.Subscribe(_configService.CurrentConfig, this);
        enableSdrToneMapping = configService.CurrentConfig.EnableSdrToneMapping;
        preferHardwareDecodingForPreview = configService.CurrentConfig.PreferHardwareDecoding;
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
                SaveProjectCommand.NotifyCanExecuteChanged();
                SaveProjectAsCommand.NotifyCanExecuteChanged();
            }
            else if (e.PropertyName == nameof(JoinerQueue.PreferredContainer))
                OnPropertyChanged(nameof(HasUnsavedProjectChanges));
        };
        ExportQueue.CollectionChanged += (_, e) =>
        {
            var processing = ConfiguredTsOutputProcessing;
            foreach (var item in e.NewItems?.OfType<ExportQueueItem>() ?? [])
                item.SizeIsUpperBound = QueueSizeIsUpperBound(item, processing);
            NotifyQueueChanged();
        };
        // 片段的模式和显示序号由当前工作区列表统一维护。
        Clips.CollectionChanged += (_, e) =>
        {
            var upperBound = RawSizeIsUpperBound;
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
            OnPropertyChanged(nameof(SelectedClipRanges));
        };
        // 沿用上次的删除模式选择；打开工程时再按工程记录的模式恢复。
        ClipMode = configService.CurrentConfig.ClipListMode;
        // 构造菜单项
        BuildThemeMenuItems();
        // 计算型本地化文本不会随资源字典自动刷新，语言切换后需主动通知界面重新取值。
        App.LocalizationService.LanguageChanged += OnLanguageChanged;
        KeyFrameStrip.PropertyChanged += OnKeyFrameStripPropertyChanged;
    }

    private void OnLanguageChanged()
    {
        // 集合项的计算属性不会随资源字典自动刷新，需要逐项通知界面重新取值。
        foreach (var program in PreviewPrograms)
            program.RefreshLocalizedText();
        foreach (var subtitle in PreviewSubtitleTracks)
            subtitle.RefreshLocalizedText();
        foreach (var audio in PreviewAudioTracks)
            audio.RefreshLocalizedText();
        OnPropertyChanged(nameof(DolbyEButtonTip));
        OnPropertyChanged(nameof(ChannelMergeButtonTip));
        foreach (var clip in Clips)
            clip.RefreshLocalizedText();
        foreach (var item in ExportQueue)
            item.RefreshLocalizedText();
        RefreshTimelineSegmentTexts();

        OnPropertyChanged(nameof(ZoomFactorStr));
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(DecodeModeText));
        OnPropertyChanged(nameof(ToneMappingStatusText));
        OnPropertyChanged(nameof(PlaybackButtonToolTip));
        OnPropertyChanged(nameof(MuteButtonToolTip));
        OnPropertyChanged(nameof(PlaybackAudioStatusText));
        OnPropertyChanged(nameof(StatusInfoText));
        OnPropertyChanged(nameof(ToolsOnlyMessage));
        OnPropertyChanged(nameof(FilteredClipSizeStr));
        OnPropertyChanged(nameof(ClipOutputText));
        OnPropertyChanged(nameof(ClipOutputToolTip));
        OnPropertyChanged(nameof(SelectedClipEstimatedSizeStr));
        OnPropertyChanged(nameof(SelectedClipsSummaryStr));
        OnPropertyChanged(nameof(RemoveModeToolTip));
        OnPropertyChanged(nameof(FrameAccurateUnavailableText));
        OnPropertyChanged(nameof(FrameAccurateToolTip));
        OnPropertyChanged(nameof(JoinerQueueText));
        OnPropertyChanged(nameof(JoinerEditText));
        OnPropertyChanged(nameof(JoinerEditHeading));
        OnPropertyChanged(nameof(SaveClipMenuText));
        OnPropertyChanged(nameof(AddToJoinerMenuText));
    }

    private long _displayedFramePosition = -1;
    private long _displayedFramePts = long.MinValue;
    private long _displayedFramePts90k = long.MinValue;
    private double _displayedFrameTime;
    private PacketEndSignature _displayedFrameEndSignature;
    private DvdFrameAnchor _displayedFrameAnchor;
    private bool _isResolvingClipEnd;
    private CancellationTokenSource? _clipEndCancellation;
    private long PositionInFile => _displayedFramePosition;
    private long CurrentPts => _displayedFramePts;

    [ObservableProperty]
    private ObservableCollection<MenuItem> _themeMenuItems = new();

    public TimelineViewportState TimelineViewport { get; } = new();

    [ObservableProperty]
    public partial ObservableCollection<PickedClip> Clips { get; set; } = new();

    // SelectedClip 表示用于编辑起止点的活动项；IsSelected 表示参与多选合并的集合。
    private PickedClip? _clipSelectionAnchor;
    public int SelectedClipCount => Clips.Count(clip => clip.IsSelected);

    // 普通剪辑的保存快捷键只保存当前片段；编辑合并队列条目时，保存命令应用草稿中的全部范围。
    public IRelayCommand SaveClipCommand => IsEditingJoinerEntry ? ApplyJoinerEditCommand : SaveVideoClickCommand;
    public string SaveClipMenuText => IsEditingJoinerEntry ? LocalizationManager.Instance.String_Joiner_ApplyEdit
        : LocalizationManager.Instance.String_Menu_SaveClip;

    // 编辑合并队列条目时，输出按钮用于应用草稿；普通剪辑时，按选中数量切换单段保存和合并导出。
    // 删除模式下只有一种输出：删除选中的范围，其余部分合并为一个文件。
    public IRelayCommand ClipOutputCommand => IsEditingJoinerEntry ? ApplyJoinerEditCommand
        : IsRemoveMode ? ExportRemovingSelectedRangesCommand
        : SelectedClipCount > 1 ? MergeSelectedClipsCommand
        : SaveVideoClickCommand;
    public string ClipOutputText => IsEditingJoinerEntry ? LocalizationManager.Instance.String_Joiner_ApplyEdit
        : IsRemoveMode ? LocalizationManager.Instance.String_RemoveMode_Export
        : SelectedClipCount > 1 ? LocalizationManager.Instance.String_MergeClips_Button
        : LocalizationManager.Instance.String_SaveClip;
    public string ClipOutputToolTip => IsEditingJoinerEntry ? LocalizationManager.Instance.String_Joiner_ApplyEditTip
        : IsRemoveMode
        ? string.Format(LocalizationManager.Instance.String_RemoveMode_ExportTip, SelectedClipCount)
        : SelectedClipCount > 1
        ? string.Format(LocalizationManager.Instance.String_MergeClips_ButtonTip, SelectedClipCount)
        : LocalizationManager.Instance.String_SaveClipTip;
    public IReadOnlyList<ClipTimelineRange> SelectedClipRanges => Clips
        .Where(clip => clip.IsSelected)
        .Select(clip => new ClipTimelineRange(
            clip.StartTime,
            clip.EndTime < 0 ? DurationMax : clip.EndTime,
            ReferenceEquals(clip, SelectedClip), clip.DisplayName, clip.Notes, clip.Color, Removed: IsRemoveMode))
        .ToArray();

    public string SelectedClipEstimatedSizeStr => IsEditingJoinerEntry ? string.Empty
        : IsRemoveMode ? RemoveModeSizeStr
        : GetSelectedMergedOutputSize(removed: false) is { } mergedSize ? mergedSize
        : SelectedClipCount > 1
        ? IsProgramExportFiltered || IsRemuxExport || UsesFrameAccurateCut && !CanEstimateFrameAccurateSize ? FilteredClipSizeStr
            // 帧精确导出会重新编码首尾画面，合计按源字节范围预估，与片段上的“~”一致。
            : UsesFrameAccurateCut
                ? LocalizationManager.Instance.String_SizePrefix + string.Format(LocalizationManager.Instance.String_SizeApproximate,
                    CommonUtil.FormatFileSize(GetSelectedClipAggregate().Bytes))
                : LocalizationManager.Instance.String_SizePrefix + (RawSizeIsUpperBound
                    ? string.Format(LocalizationManager.Instance.String_SizeUpperBound, CommonUtil.FormatFileSize(GetSelectedClipAggregate().Bytes))
                    : CommonUtil.FormatFileSize(GetSelectedClipAggregate().Bytes))
        : SelectedClip is { } clip
            ? IsProgramExportFiltered || IsRemuxExport ? clip.ExportSizeStr : clip.EstimatedSizeStr ?? string.Empty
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

    private long _queueIdCounter;
    private string? _projectPath;
    private string? _savedProjectState;
    private void SetProjectPath(string? path)
    {
        _projectPath = path;
        // 换源、打开或保存工程后不再是恢复出来的未保存内容。
        SetRecoveredUnsaved(false);
        OnPropertyChanged(nameof(WindowTitle));
    }
    public ObservableCollection<ExportQueueItem> ExportQueue { get; } = new();

    public bool HasExportQueue => ExportQueue.Count > 0;
    public int ExportQueueCount => ExportQueue.Count;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(
        nameof(AddClipCommand), nameof(RemoveClipCommand), nameof(MarkClipStartCommand),
        nameof(MarkClipEndCommand), nameof(SaveVideoClickCommand), nameof(CloseVideoClickCommand),
        nameof(SaveFrameClickCommand), nameof(ShowMediaInfoClickCommand), nameof(ExportAllCommand),
        nameof(ExportByNameCommand), nameof(AddToQueueCommand)
    )]
    public partial PickedClip? SelectedClip { get; set; }

    partial void OnSelectedClipChanged(PickedClip? value)
    {
        foreach (var clip in Clips)
            clip.IsActive = ReferenceEquals(clip, value);
        OnPropertyChanged(nameof(SelectedClipEstimatedSizeStr));
    }

    partial void OnSelectedClipChanged(PickedClip? oldValue, PickedClip? newValue)
    {
        if (oldValue is not null) oldValue.PropertyChanged -= OnSelectedClipSizeChanged;
        if (newValue is not null) newValue.PropertyChanged += OnSelectedClipSizeChanged;
    }

    private void OnSelectedClipSizeChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(PickedClip.EstimatedSizeStr))
            OnPropertyChanged(nameof(SelectedClipEstimatedSizeStr));
    }

    public void SelectClip(PickedClip clip, KeyModifiers modifiers = KeyModifiers.None)
    {
        var toggle = modifiers.HasFlag(KeyModifiers.Control) ||
                     modifiers.HasFlag(KeyModifiers.Meta);
        if (modifiers.HasFlag(KeyModifiers.Shift) && _clipSelectionAnchor is not null)
        {
            var anchorIndex = Clips.IndexOf(_clipSelectionAnchor);
            var targetIndex = Clips.IndexOf(clip);
            if (anchorIndex >= 0 && targetIndex >= 0)
            {
                if (!toggle)
                    foreach (var item in Clips)
                        item.IsSelected = false;
                var start = Math.Min(anchorIndex, targetIndex);
                var end = Math.Max(anchorIndex, targetIndex);
                for (var index = start; index <= end; index++)
                    Clips[index].IsSelected = true;
                SelectedClip = clip;
            }
        }
        else if (toggle)
        {
            clip.IsSelected = !clip.IsSelected;
            if (clip.IsSelected)
            {
                SelectedClip = clip;
                _clipSelectionAnchor = clip;
            }
            else if (ReferenceEquals(SelectedClip, clip))
            {
                SelectedClip = Clips.LastOrDefault(item => item.IsSelected);
            }
        }
        else
        {
            foreach (var item in Clips)
                item.IsSelected = ReferenceEquals(item, clip);
            SelectedClip = clip;
            _clipSelectionAnchor = clip;
        }

        NotifyClipSelectionChanged();
    }

    private void NotifyClipSelectionChanged()
    {
        ImportClipPointsCommand.NotifyCanExecuteChanged();
        ExportClipPointsCommand.NotifyCanExecuteChanged();
        PlaySelectedClipCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(SelectedClipCount));
        OnPropertyChanged(nameof(AddToJoinerMenuText));
        AddToJoinerCommand.NotifyCanExecuteChanged();
        ApplyJoinerEditCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ClipOutputCommand));
        OnPropertyChanged(nameof(ClipOutputText));
        OnPropertyChanged(nameof(ClipOutputToolTip));
        OnPropertyChanged(nameof(SelectedClipRanges));
        OnPropertyChanged(nameof(KeyFrameStripRanges));
        OnPropertyChanged(nameof(SelectedClipEstimatedSizeStr));
        OnPropertyChanged(nameof(SelectedClipsSummaryStr));
        SelectAllClipsCommand.NotifyCanExecuteChanged();
        MergeSelectedClipsCommand.NotifyCanExecuteChanged();
        ExportRemovingSelectedRangesCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanSelectAllClips))]
    private void SelectAllClips()
    {
        foreach (var clip in Clips)
            clip.IsSelected = true;

        SelectedClip ??= Clips.FirstOrDefault();
        _clipSelectionAnchor = SelectedClip;
        NotifyClipSelectionChanged();
    }

    private bool CanSelectAllClips => Clips.Any(clip => !clip.IsSelected);

    private (int Count, long Bytes, double DurationSeconds) GetSelectedClipAggregate()
    {
        if (IsRemuxExport)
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
                clip.EndTime < 0 ? DurationMax : clip.EndTime))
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
            await JumpToTimeAsync(pickedClip.StartPts);
        }
    }
    
    [RelayCommand]
    private async Task JumpToEndTimeAsync(object? time)
    {
        if (time is PickedClip { EndTime: > -1, EndPosition: >= 0 } pickedClip)
        {
            SelectClip(pickedClip);
            await JumpToTimeAsync(pickedClip.EndPts);
        }
    }

    private async Task JumpToTimeAsync(long pts)
    {
        if (!IsVideoInitialized || IsDecoding) return;
        await CompleteScrubPreviewAsync();
        await SeekToKeyFrameAndDrawFrameAsync(pts);
    }
    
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
            await ShowMessageAsync(LocalizationManager.Instance.String_PleaseLoadAVideo,
                LocalizationManager.Instance.String_VideoNotInit, MessageBoxIcon.Information);
            return;
        }
        
        var vm = _dialogService.CreateViewModel<JumpTimeViewModel>();
        var currentTimeStr = CommonUtil.FormatSeconds(CurrentTime);
        vm.InputText = currentTimeStr;
        var result = await _dialogService.ShowDialogAsync(this, vm);
        
        if (result is false || result is null || currentTimeStr == vm.InputText) return;
        
        if (CommonUtil.TryParseFormattedTime(vm.InputText, out var newTime) && newTime < DurationMax)
        {
            await SeekToTimeAndDrawFrameAsync(TimeSpan.FromSeconds(Math.Max(0, newTime - 1)));
            return;
        }

        await ShowMessageAsync(LocalizationManager.Instance.String_PleaseInputValidTime,
            LocalizationManager.Instance.String_WrongFormat, MessageBoxIcon.Error);
    }

    [RelayCommand]
    private async Task ProcessCommandLineAsync()
    {
        if (WebUiSession.Current is not null)
            return;
        _ = RefreshRecentItemsAsync();
        // 先处理上次未正常退出留下的工作；恢复后不再打开命令行指定的文件，以免覆盖恢复的内容。
        var recovered = await OfferProjectRecoveryAsync();
        StartProjectRecovery();
        if (recovered)
            return;
        var args = Environment.GetCommandLineArgs();
        if (args.Length > 1 && File.Exists(args[1]))
        {
            if (IsProjectFile(args[1]))
            {
                await OpenProjectPathAsync(args[1]);
                return;
            }
            await OpenVideoPathAsync(args[1]);
        }
    }

    // 暂停和定位关键帧期间可能切换视频或进入、退出条目编辑。写入标记前须核对视频和草稿。
    private async Task<bool> PrepareClipMarkAsync()
    {
        var draft = _joinerEdit;
        var video = _videoInstance;
        await PausePlaybackForNavigationAsync();
        return await SnapDisplayedFrameToKeyFrameAsync() && ReferenceEquals(draft, _joinerEdit) &&
            ReferenceEquals(video, _videoInstance);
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
            RequiresRemux = IsRemuxExport,
            RequiresFrameAccurate = UsesFrameAccurateCut,
            UsesFrameAccurateExport = UsesFrameAccurateCut,
            CanEstimateFrameAccurateSize = CanEstimateFrameAccurateSize,
            StartTime = _displayedFrameTime,
            StartPosition = Math.Max(0, PositionInFile),
            StartPts = CurrentPts,
            StartSignature = BoundarySignature(_videoInstance, _displayedFrameEndSignature, _displayedFrameAnchor, UsesFrameAccurateCut),
            EndTime = DurationMax,
        };
        newClip.ReplaceStartThumbnail(CreateCurrentFrameThumbnail());
        Clips.Add(newClip);
        SelectClip(newClip);
        return newClip;
    }

    [RelayCommand(CanExecute = nameof(CanEditSelectedClip))]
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
        SelectedClip = Clips.LastOrDefault(item => item.IsSelected);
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
        SelectedClip!.StartTime = _displayedFrameTime;
        SelectedClip!.StartPts = CurrentPts;
        SelectedClip!.StartSignature = BoundarySignature(_videoInstance, _displayedFrameEndSignature, _displayedFrameAnchor,
            UsesFrameAccurateCut);
        SelectedClip!.RequiresFrameAccurate |= UsesFrameAccurateCut;
        SelectedClip!.StartPosition = Math.Max(0, PositionInFile);
        SelectedClip!.NeedsBoundaryReview = false;
        SelectedClip!.ReplaceStartThumbnail(CreateCurrentFrameThumbnail());
        if (SelectedClip!.EndTime <= _displayedFrameTime)
        {
            SelectedClip!.EndTime = DurationMax;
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
        var video = _videoInstance;
        var path = VideoPath;
        var clip = SelectedClip;
        var time = _displayedFrameTime;
        var pts = CurrentPts;
        var position = PositionInFile;
        var pts90k = _displayedFramePts90k;
        var signature = _displayedFrameEndSignature;
        var anchor = _displayedFrameAnchor;
        var frameAccurate = UsesFrameAccurateCut;
        var thumbnail = CreateCurrentFrameThumbnail();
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
                || !ReferenceEquals(video, _videoInstance) || clip is not null && !Clips.Contains(clip))
                return;
            // 成功定位后才记录历史和修改片段；扫描失败不会留下半个标记。
            RecordHistory();
            if (clip is null)
            {
                clip = new PickedClip
                {
                    InFileInfo = new FileInfo(path), RequiresRemux = IsRemuxExport, UsesFrameAccurateExport = frameAccurate,
                    CanEstimateFrameAccurateSize = CanEstimateFrameAccurateSize
                };
                // 只标记了终点：片段从文件开头开始，起点为时间轴原点的画面（不是 PTS 0，源时间戳常常不从 0 开始）。
                clip.StartPts = video.FirstFramePts;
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
                clip.StartPts = video.FirstFramePts;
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
                && ReferenceEquals(video, _videoInstance))
                await ShowMessageAsync(LocalizationManager.Instance.String_ClipEndBoundaryFailed,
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

    [RelayCommand(CanExecute = nameof(CanMarkVideo))]
    private async Task MarkClipStartShortcutAsync()
    {
        if (!await PrepareClipMarkAsync())
            return;
        RecordHistory();
        // 当前画面在选中片段已标记的终点处或之后时，新建一段而不是改动选中片段，按 I、O 即可连续剪出多段。
        if (SelectedClip is { } clip && clip.EndTime < DurationMax && _displayedFrameTime >= clip.EndTime)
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

    private bool CanUndo => !clipPointTransferActive && _undoHistory.Count > 0;
    private bool CanRedo => !clipPointTransferActive && _redoHistory.Count > 0;

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo()
    {
        if (!_undoHistory.TryPop(out var previousState))
            return;

        var current = CaptureEditorState(includeModes: previousState.CutMode is not null);
        _redoHistory.Push(current);
        RestoreEditorState(previousState, current);
        NotifyHistoryChanged();
    }

    [RelayCommand(CanExecute = nameof(CanRedo))]
    private void Redo()
    {
        if (!_redoHistory.TryPop(out var nextState))
            return;

        var current = CaptureEditorState(includeModes: nextState.CutMode is not null);
        _undoHistory.Push(current);
        RestoreEditorState(nextState, current);
        NotifyHistoryChanged();
    }

    private void RecordHistory() => PushHistory(includeModes: false);

    /// <summary>
    /// 整批操作（导入剪辑点）的撤销记录：同时记录剪辑模式与保留／删除模式，撤销时一并恢复；
    /// 移出列表的片段保留在返回的记录中，撤销或重做时连同缩略图恢复。
    /// </summary>
    private EditorStateSnapshot? RecordBulkHistory()
    {
        if (!PushHistory(includeModes: true))
            return null;
        var entry = _undoHistory.Peek();
        entry.DetachedClips = [];
        return entry;
    }

    private bool PushHistory(bool includeModes)
    {
        if (_restoringHistory)
            return false;

        _undoHistory.Push(CaptureEditorState(includeModes));
        ReleaseDetachedClips(_redoHistory);
        _redoHistory.Clear();
        if (_undoHistory.Count > MaximumHistoryEntries)
        {
            var retained = _undoHistory.Take(MaximumHistoryEntries).ToArray();
            ReleaseDetachedClips(_undoHistory.Skip(MaximumHistoryEntries));
            _undoHistory.Clear();
            for (var index = retained.Length - 1; index >= 0; index--)
                _undoHistory.Push(retained[index]);
        }

        NotifyHistoryChanged();
        return true;
    }

    private void ClearHistory()
    {
        ReleaseDetachedClips(_undoHistory);
        ReleaseDetachedClips(_redoHistory);
        _undoHistory.Clear();
        _redoHistory.Clear();
        foreach (var thumbnail in _historyThumbnails.Values)
            thumbnail.Dispose();
        _historyThumbnails.Clear();
        _historyThumbnailOrder.Clear();
        NotifyHistoryChanged();
    }

    private void NotifyHistoryChanged()
    {
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
    }

    /// <summary>撤销记录被丢弃时，释放其中保留的、已不在列表中的片段。</summary>
    private static void ReleaseDetachedClips(IEnumerable<EditorStateSnapshot> entries)
    {
        foreach (var entry in entries)
        {
            if (entry.DetachedClips is not { } clips)
                continue;
            foreach (var clip in clips)
                clip.Dispose();
            entry.DetachedClips = null;
        }
    }

    private EditorStateSnapshot CaptureEditorState(bool includeModes = false)
    {
        var snapshot = new EditorStateSnapshot(
            Clips.Select(ClipStateSnapshot.Create).ToArray(),
            SelectedClip?.ClipID,
            _clipSelectionAnchor?.ClipID,
            _exportSettingsRevision,
            includeModes ? CutMode : null,
            includeModes ? ClipMode : null);
        CacheSelectedClipThumbnails(snapshot);
        return snapshot;
    }

    private void CacheSelectedClipThumbnails(EditorStateSnapshot snapshot)
    {
        if (snapshot.SelectedClipId is not { } selectedId)
            return;

        var state = snapshot.Clips.FirstOrDefault(clip => clip.ClipId == selectedId);
        var clip = Clips.FirstOrDefault(item => item.ClipID == selectedId);
        if (state is null || clip is null)
            return;

        if (state.HasStartThumbnail && clip.StartThumbnail is not null)
            CacheHistoryThumbnail(CreateThumbnailKey(state, isStart: true), clip.StartThumbnail);
        if (state.HasEndThumbnail && clip.EndThumbnail is not null)
            CacheHistoryThumbnail(CreateThumbnailKey(state, isStart: false), clip.EndThumbnail);
    }

    private void CacheHistoryThumbnail(HistoryThumbnailKey key, Bitmap source)
    {
        if (_historyThumbnails.ContainsKey(key))
        {
            TouchHistoryThumbnail(key);
            return;
        }

        Bitmap copy;
        try
        {
            copy = ImageUtil.CreateThumbnail(source, source.PixelSize.Width, source.PixelSize.Height);
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Unable to cache history thumbnail: {exception.Message}");
            return;
        }

        _historyThumbnails.Add(key, copy);
        _historyThumbnailOrder.AddFirst(key);
        while (_historyThumbnailOrder.Count > MaximumHistoryThumbnailEntries)
        {
            var evictedKey = _historyThumbnailOrder.Last!.Value;
            _historyThumbnailOrder.RemoveLast();
            if (_historyThumbnails.Remove(evictedKey, out var evictedThumbnail))
                evictedThumbnail.Dispose();
        }
    }

    private void TouchHistoryThumbnail(HistoryThumbnailKey key)
    {
        _historyThumbnailOrder.Remove(key);
        _historyThumbnailOrder.AddFirst(key);
    }

    private static HistoryThumbnailKey CreateThumbnailKey(ClipStateSnapshot state, bool isStart) =>
        isStart
            ? new HistoryThumbnailKey(state.ClipId, true, state.StartTime, state.StartPts, state.StartPosition)
            : new HistoryThumbnailKey(state.ClipId, false, state.EndTime, state.EndPts, state.EndPosition);

    private Bitmap? GetHistoryThumbnail(ClipStateSnapshot state, bool isStart)
    {
        var key = CreateThumbnailKey(state, isStart);
        if (!_historyThumbnails.TryGetValue(key, out var cached))
            return null;

        TouchHistoryThumbnail(key);
        try
        {
            return ImageUtil.CreateThumbnail(cached, cached.PixelSize.Width, cached.PixelSize.Height);
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Unable to restore history thumbnail: {exception.Message}");
            return null;
        }
    }

    /// <param name="counterpart">撤销或重做时为对方记录的当前状态；整批操作移出列表的片段转存到其中，再次撤销或重做时连同缩略图恢复。</param>
    private void RestoreEditorState(EditorStateSnapshot snapshot, EditorStateSnapshot? counterpart = null)
    {
        // 撤销/重做已取代当前编辑，旧结尾扫描不能再写回复用的片段对象。
        CancelClipEndScan();
        _restoringHistory = true;
        try
        {
            // 只有整批操作的记录带有模式；普通编辑的撤销不改变工具栏上的模式开关。
            if (snapshot.CutMode is { } cutMode && cutMode != CutMode)
            {
                ApplyCutMode(cutMode);
                _exportSettingsRevision++;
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
                        InFileInfo = new FileInfo(state.FilePath), RequiresRemux = IsRemuxExport,
                        UsesFrameAccurateExport = UsesFrameAccurateCut,
                        CanEstimateFrameAccurateSize = CanEstimateFrameAccurateSize
                    };
                }

                ApplyClipState(clip, state);
                if (snapshot.ExportSettingsRevision != _exportSettingsRevision) clip.InvalidateExport();
                restored.Add(clip);
            }

            Clips.Clear();
            foreach (var clip in restored)
                Clips.Add(clip);

            foreach (var clip in Clips)
                clip.IsActive = false;
            SelectedClip = snapshot.SelectedClipId is { } selectedId
                ? Clips.FirstOrDefault(clip => clip.ClipID == selectedId)
                : null;
            _clipSelectionAnchor = snapshot.SelectionAnchorId is { } anchorId
                ? Clips.FirstOrDefault(clip => clip.ClipID == anchorId)
                : null;
            NotifyClipSelectionChanged();
        }
        finally
        {
            _restoringHistory = false;
            NotifyVideoCapabilityChanged();
        }
    }

    private void ApplyClipState(PickedClip clip, ClipStateSnapshot state)
    {
        var startChanged = clip.StartTime != state.StartTime
                           || clip.StartPts != state.StartPts
                           || clip.StartPosition != state.StartPosition
                           || clip.StartSignature != state.StartSignature;
        var endChanged = clip.EndTime != state.EndTime
                         || clip.EndPts != state.EndPts
                         || clip.EndPosition != state.EndPosition
                         || clip.EndFramePosition != state.EndFramePosition
                         || clip.EndSignature != state.EndSignature;

        clip.Name = state.Name;
        clip.Notes = state.Notes;
        clip.Color = state.Color;
        clip.StartTime = state.StartTime;
        clip.StartPts = state.StartPts;
        clip.StartPosition = state.StartPosition;
        clip.EndTime = state.EndTime;
        clip.EndPts = state.EndPts;
        clip.EndPosition = state.EndPosition;
        clip.EndFramePosition = state.EndFramePosition;
        clip.StartSignature = state.StartSignature;
        clip.EndSignature = state.EndSignature;
        clip.NeedsBoundaryReview = state.NeedsBoundaryReview;
        clip.IsSelected = state.IsSelected;
        clip.MergedOutput = state.MergedOutput;
        clip.OutputFileInfo = state.OutputFilePath is null ? null : new FileInfo(state.OutputFilePath);
        clip.ExportStatus = state.ExportStatus;
        clip.ExportPercent = state.ExportPercent;
        clip.RequiresFrameAccurate = state.RequiresFrameAccurate;

        if (startChanged || clip.HasStartThumbnail != state.HasStartThumbnail)
        {
            clip.ReplaceStartThumbnail(null);
            if (state.HasStartThumbnail)
                clip.ReplaceStartThumbnail(GetHistoryThumbnail(state, isStart: true));
        }
        if (endChanged || clip.HasEndThumbnail != state.HasEndThumbnail)
        {
            clip.ReplaceEndThumbnail(null);
            if (state.HasEndThumbnail)
                clip.ReplaceEndThumbnail(GetHistoryThumbnail(state, isStart: false));
        }
    }

    private Bitmap? CreateCurrentFrameThumbnail()
    {
        if (DecodedBitmap is { } bitmap)
            return ImageUtil.CreateThumbnail(bitmap);
        // GPU 画面没有 CPU 位图，按缩略图尺寸从来源帧转换。
        if (DecodedGpuFrame is not SkiaVideoFrame frame)
            return null;
        try
        {
            using var scaled = frame.CreateBitmap(320, 180);
            return ImageUtil.CreateThumbnail(scaled);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Console.WriteLine($"Clip thumbnail unavailable: {exception.Message}");
            return null;
        }
    }

    // 顶部菜单不传路径，继续选择文件；工具栏传入当前路径，直接创建独立工具窗口。
    private async Task<string?> ResolveTsToolFileAsync(string? filePath, string title, bool standardOnly = false)
    {
        if (filePath is not null)
        {
            if (!CanUseCurrentFileTools || !File.Exists(filePath))
                return null;
        }
        else
        {
            var settings = new OpenFileDialogSettings
            {
                Title = title,
                Filters = [new(LocalizationManager.Instance.String_TsFiles, ["ts", "m2ts", "mts", "m2t", "mpegts"])]
            };
            var result = await _dialogService.ShowOpenFilesAtImportFolderAsync(this, settings);
            filePath = result.FirstOrDefault()?.LocalPath;
        }
        if (standardOnly && filePath is not null)
        {
            try
            {
                var layout = await Task.Run(() => TsPacketLayout.Detect(filePath));
                if (layout.PacketSize != 0) layout.RequireSupported(standardOnly: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                await ShowMessageAsync(exception.Message, LocalizationManager.Instance.String_Error, MessageBoxIcon.Error);
                return null;
            }
        }
        return filePath;
    }

    [RelayCommand]
    private async Task RawCutterClickAsync(string? filePath)
    {
        filePath = await ResolveTsToolFileAsync(filePath, LocalizationManager.Instance.String_OpenTsFile);
        if (filePath is null) return;

        var dialogViewModel = _dialogService.CreateViewModel<RawCutterWindowViewModel>();
        try
        {
            await dialogViewModel.InitializeAsync(filePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            dialogViewModel.OnClosed();
            await ShowMessageAsync(exception.Message, "TSCutter", MessageBoxIcon.Error);
            return;
        }

        // 工具窗口需要与主窗口自由切换前后层级，因此不设置 Owner；文件选择框等
        // 真正的对话框仍继续以主窗口为 Owner。
        _dialogService.Show(null, dialogViewModel);
    }

    [RelayCommand]
    private async Task TsCheckClickAsync(string? filePath)
    {
        filePath = await ResolveTsToolFileAsync(filePath, LocalizationManager.Instance.String_TsCheck_OpenFile);
        if (filePath is null) return;

        var dialogViewModel = _dialogService.CreateViewModel<TsCheckWindowViewModel>();
        dialogViewModel.FilePath = filePath;
        _dialogService.Show(null, dialogViewModel);
    }

    [RelayCommand]
    private void TsBatchCheckClick()
    {
        var dialogViewModel = _dialogService.CreateViewModel<TsBatchCheckWindowViewModel>();
        _dialogService.Show(null, dialogViewModel);
    }

    [RelayCommand]
    private async Task TsTimelineRepairClickAsync(string? filePath)
    {
        filePath = await ResolveTsToolFileAsync(filePath, LocalizationManager.Instance.String_TsTimelineRepair_OpenFile, standardOnly: true);
        if (filePath is null) return;

        var dialogViewModel = _dialogService.CreateViewModel<TsTimelineRepairWindowViewModel>();
        dialogViewModel.Initialize(filePath);
        _dialogService.Show(null, dialogViewModel);
    }

    [RelayCommand]
    private async Task TsFilterClickAsync(string? filePath)
    {
        filePath = await ResolveTsToolFileAsync(filePath, LocalizationManager.Instance.String_TsFilter_OpenFile, standardOnly: true);
        if (filePath is null) return;

        var dialogViewModel = _dialogService.CreateViewModel<TsFilterWindowViewModel>();
        dialogViewModel.FilePath = filePath;
        _dialogService.Show(null, dialogViewModel);
    }

    [RelayCommand]
    private async Task TsServiceFilterClickAsync(string? filePath)
    {
        filePath = await ResolveTsToolFileAsync(filePath, LocalizationManager.Instance.String_TsServiceFilter_OpenFile);
        if (filePath is null) return;

        var dialogViewModel = _dialogService.CreateViewModel<TsServiceFilterWindowViewModel>();
        dialogViewModel.FilePath = filePath;
        _dialogService.Show(null, dialogViewModel);
    }

    [RelayCommand]
    private async Task TsEsExtractorClickAsync(string? filePath)
    {
        filePath = await ResolveTsToolFileAsync(filePath, LocalizationManager.Instance.String_TsEsExtractor_OpenFile);
        if (filePath is null) return;

        var dialogViewModel = _dialogService.CreateViewModel<TsEsExtractorWindowViewModel>();
        dialogViewModel.FilePath = filePath;
        _dialogService.Show(null, dialogViewModel);
    }

    [RelayCommand]
    private void TsMultiSourceRepairClick()
    {
        var dialogViewModel = _dialogService.CreateViewModel<TsMultiSourceRepairWindowViewModel>();
        _dialogService.Show(null, dialogViewModel);
    }

    [RelayCommand]
    private void MediaMuxClick()
    {
        var dialogViewModel = _dialogService.CreateViewModel<Media.MediaMuxWindowViewModel>();
        _dialogService.Show(null, dialogViewModel);
    }

    [RelayCommand]
    private void TsBinaryMergeClick()
    {
        var dialogViewModel = _dialogService.CreateViewModel<TsBinaryMergeWindowViewModel>();
        _dialogService.Show(null, dialogViewModel);
    }

    [RelayCommand]
    private async Task TsPacketViewerClickAsync(string? filePath)
    {
        filePath = await ResolveTsToolFileAsync(filePath, LocalizationManager.Instance.String_TsPacketViewer_OpenFile);
        if (filePath is null) return;

        var dialogViewModel = _dialogService.CreateViewModel<TsPacketViewerWindowViewModel>();
        dialogViewModel.FilePath = filePath;
        _dialogService.Show(null, dialogViewModel);
    }

    [RelayCommand(CanExecute = nameof(CanUsePreview))]
    private async Task KeyFrameOverviewClickAsync()
    {
        keyFrameOverviewWindow?.CloseWindow();
        var dialogViewModel = _dialogService.CreateViewModel<KeyFrameOverviewWindowViewModel>();
        dialogViewModel.FilePath = VideoPath;
        dialogViewModel.EnableSdrToneMapping = EnableSdrToneMapping;
        dialogViewModel.StreamSelection = _activePreviewSelection;
        dialogViewModel.Disc = _videoInstance?.Disc;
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
        dialogViewModel.EnableSdrToneMapping = EnableSdrToneMapping;
        dialogViewModel.StreamSelection = _activePreviewSelection;
        dialogViewModel.Disc = _videoInstance?.Disc;
        await _dialogService.ShowDialogAsync(this, dialogViewModel);
    }

    [RelayCommand(CanExecute = nameof(CanUsePreview))]
    private async Task FrameSearchClickAsync()
    {
        var manager = _dialogService.CreateViewModel<FrameTemplateManagerWindowViewModel>();
        manager.FilePath = VideoPath;
        manager.EnableSdrToneMapping = EnableSdrToneMapping;
        manager.CurrentTimeSeconds = CurrentTime;
        manager.SearchFromCurrent = CurrentTime > 0;
        await _dialogService.ShowDialogAsync(this, manager);
        if (manager.ChosenTemplate is not { } template) return;

        var search = _dialogService.CreateViewModel<FrameSearchWindowViewModel>();
        search.FilePath = VideoPath;
        search.EnableSdrToneMapping = EnableSdrToneMapping;
        search.StreamSelection = _activePreviewSelection;
        search.Disc = _videoInstance?.Disc;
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
            await CompleteScrubPreviewAsync();
            await SeekToTimeAndDrawFrameAsync(time);
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Overview seek failed: {exception.Message}");
        }
    }

    [RelayCommand]
    private async Task TsRemuxClickAsync(string? filePath)
    {
        filePath = await ResolveTsToolFileAsync(filePath, LocalizationManager.Instance.String_TsRemux_OpenFile, standardOnly: true);
        if (filePath is null) return;

        var dialogViewModel = _dialogService.CreateViewModel<TsRemuxWindowViewModel>();
        dialogViewModel.FilePath = filePath;
        _dialogService.Show(null, dialogViewModel);
    }

    // 删除模式的片段是要删除的范围，不能单独保存或加入队列。
    private bool CanOutputSelectedClip => !IsEditingJoinerEntry && CanEditSelectedClip && !IsRemoveMode;

    [RelayCommand(CanExecute = nameof(CanOutputSelectedClip))]
    private async Task SaveVideoClickAsync() => await SaveVideoAsync();

    [RelayCommand(CanExecute = nameof(CanMergeSelectedClips))]
    private async Task MergeSelectedClipsAsync()
    {
        var snapshot = CaptureMergeExportSnapshot();
        if (snapshot is null) return;

        // 节目表提示先于保存对话框；确认时尚未选路径，先用空路径准备同一份任务。
        var output = _dialogService.CreateViewModel<OutputWindowViewModel>();
        output.AudioRebuild = CurrentAudioRebuildPlan;
        output.ExcludedPids = CurrentExcludedPids;
        output.RemuxContainer = TsExportContainer;
        ConfigureMergeExportTask(output, snapshot, string.Empty);
        if (!await ConfirmGradualRefreshExportAsync()) return;
        if (!await PrepareProgramTableExportAsync(output,
                snapshot.Clips.Select(GetProgramTableClipLabel).ToArray(),
                () => IsMergeExportCurrent(snapshot))) return;
        if (!await PrepareTimestampNormalizationAsync(output, () => IsMergeExportCurrent(snapshot)))
            return;

        var outputPath = await ChooseMergedOutputPathAsync(snapshot);
        if (outputPath is null) return;
        ConfigureMergeExportTask(output, snapshot, outputPath);
        if (!await ConfirmExportSpaceAsync(output, () => IsMergeExportCurrent(snapshot))) return;
        await _dialogService.ShowDialogAsync(this, output);
        await ForgetMissingClipOutputsAsync([outputPath]);

        // 异步等待期间若已切换源文件、片段或导出设置，不能把旧任务结果写回当前选择。
        if (IsMergeExportCurrent(snapshot))
            await CompleteMergedExportAsync(snapshot.Clips, outputPath, output);
    }

    private bool CanMergeSelectedClips => !IsEditingJoinerEntry && !IsRemoveMode && CanEditVideo && SelectedClipCount >= 2 &&
                                          Clips.Where(clip => clip.IsSelected).All(CanMergeClip);

    /// <summary>片段能否作为合并导出的一段：终点在起点之后，按字节合并时还要有有效的字节范围。</summary>
    private bool CanMergeClip(PickedClip clip) =>
        clip.EndTime > clip.StartTime &&
        (IsRemuxExport || UsesFrameAccurateCut || clip.StartPosition >= 0 &&
            (clip.EndPosition < 0 || clip.EndPosition > clip.StartPosition));

    private static string FormatMergeError(Exception exception)
    {
        if (DiskSpaceUtil.IsDiskFull(exception))
            return LocalizationManager.Instance.String_Export_DiskFull;
        if (exception is RemuxExportException remuxException)
            return FormatRemuxExportError(remuxException);
        if (exception is FrameAccurateExportException frameAccurateException)
            return FormatFrameAccurateError(frameAccurateException);
        if (exception is MediaMuxException { Code: MediaMuxError.InvalidRequest })
            return LocalizationManager.Instance.String_RemuxExport_Error_Container;
        if (exception is MediaMuxException or MediaMuxFailureException)
            return MediaMuxWindowViewModel.FormatError(exception);
        if (exception is ClipExportPlanException { Code: ClipExportPlanError.PcmContainer } pcm)
            return string.Format(LocalizationManager.Instance.String_TsTracks_PcmContainer,
                pcm.Arguments[2].ToString()!.ToUpperInvariant());
        if (exception is TsFilterException filterException)
        {
            var strings = LocalizationManager.Instance;
            var format = filterException.Code switch
            {
                TsFilterErrorCode.SameFile => strings.String_TsFilter_Error_SameFile,
                TsFilterErrorCode.SyncLost => strings.String_TsFilter_Error_SyncLost,
                TsFilterErrorCode.PatTooLarge => strings.String_TsFilter_Error_PatTooLarge,
                TsFilterErrorCode.PmtTooLarge => strings.String_TsFilter_Error_PmtTooLarge,
                TsFilterErrorCode.SdtTooLarge => strings.String_TsServiceFilter_Error_SdtTooLarge,
                TsFilterErrorCode.MissingProgram => strings.String_TsServiceFilter_Error_MissingProgram,
                _ => null
            };
            return format is null ? filterException.Message : string.Format(format, filterException.Arguments);
        }
        if (exception is not TsClipMergeException mergeException)
            return exception.Message;
        return mergeException.Code switch
        {
            TsClipMergeErrorCode.OutputMatchesSource =>
                LocalizationManager.Instance.String_MergeClips_OutputMatchesSource,
            TsClipMergeErrorCode.ProgramTablesUnavailable =>
                LocalizationManager.Instance.String_TsExport_TablesUnavailable,
            TsClipMergeErrorCode.NoSync =>
                LocalizationManager.Instance.String_MergeClips_NoSync,
            TsClipMergeErrorCode.InvalidRange =>
                LocalizationManager.Instance.String_MergeClips_InvalidRange,
            TsClipMergeErrorCode.AudioDelayTracksUnavailable =>
                LocalizationManager.Instance.String_MergeClips_AudioDelayTracksUnavailable,
            _ => LocalizationManager.Instance.String_MergeClips_SourceChanged
        };
    }

    [RelayCommand(CanExecute = nameof(CanUseCurrentFile))]
    private async Task CloseVideoClickAsync()
    {
        if (!await ConfirmProjectReplacementAsync(keepJoiner: true)) return;
        Close();
        ClearVars();
        SetProjectPath(null);
        if (ExportQueue.Count == 0 && !HasJoinerEntries)
            DiscardRecovery();
    }

    [RelayCommand(CanExecute = nameof(CanUseCurrentFile))]
    private async Task ShowMediaInfoClickAsync()
    {
        var dialogViewModel = _dialogService.CreateViewModel<MediainfoWindowViewModel>();
        dialogViewModel.FilePath = VideoPath;
        dialogViewModel.DiscVideo = _discInput is not null ? _videoInstance : null;
        dialogViewModel.DiscTitle = _discTitleInfo;
        dialogViewModel.SegmentItems = CreateSegmentListItems();
        dialogViewModel.ListsEpgPrograms = HasTimelineSegments && !ShowsChapters;
        dialogViewModel.ShowsSegments = ShowTimelineSegments;
        await _dialogService.ShowDialogAsync(this, dialogViewModel);
        if (dialogViewModel.JumpTarget is { } target)
            await JumpToSegmentStartAsync(target);
    }

    private string DiscKindLabel(DiscKind kind) => kind == DiscKind.BluRay
        ? LocalizationManager.Instance.String_Disc_KindBluRay
        : LocalizationManager.Instance.String_Disc_KindDvd;

    [RelayCommand(CanExecute = nameof(CanUsePreview))]
    private async Task SaveFrameClickAsync()
    {
        await PausePlaybackForNavigationAsync();
        var sourceSize = DecodedFrameSourceSize;
        var correctAspectRatio = decodedFrameRequiresSampleAspectRatioCorrection;
        var sourcePath = VideoPath;
        var timestamp = CurrentTime;
        using var snapshot = await CaptureScreenshotBitmapAsync();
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

    // 对话框期间仍可能换帧，先固定截图像素；GPU 预览继续持有自己的帧。
    private async Task<Bitmap?> CaptureScreenshotBitmapAsync()
    {
        if (!lastFrameFromPlayback && DecodedBitmap is { } bitmap)
            return ImageUtil.CreateThumbnail(bitmap, bitmap.PixelSize.Width, bitmap.PixelSize.Height);
        if (_videoInstance is not { } video || DecodedGpuFrame is null && !lastFrameFromPlayback)
            return null;

        var pts = _displayedFramePts;
        Bitmap? snapshot = null;
        await RunDecodeOperationAsync(async () =>
        {
            var frame = await video.CapturePlaybackFrameAsync(pts);
            if (frame is null) return;
            try
            {
                if (ReferenceEquals(video, _videoInstance) && frame.Bitmap is { } source)
                    snapshot = ImageUtil.CreateThumbnail(source, source.PixelSize.Width, source.PixelSize.Height);
            }
            finally { DisposePreviewResult(frame); }
        });
        return snapshot;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowTitle), nameof(IsPreviewOnly),
        nameof(HasCurrentFile), nameof(CanUseCurrentFile), nameof(CanUseCurrentFileTools),
        nameof(IsToolsOnly), nameof(ToolsOnlyMessage), nameof(StatusInfoText), nameof(ShowRecentStartPage))]
    public partial string VideoPath { get; set; }

    private Bitmap? decodedBitmap;
    private IBitmapFrameLease? decodedBitmapLease;

    public Bitmap? DecodedBitmap
    {
        get => decodedBitmap;
        set => SetDecodedBitmap(value);
    }

    private void SetDecodedBitmap(Bitmap? value, IBitmapFrameLease? bitmapLease = null)
    {
        // GPU 帧没有 CPU 位图；播放时不重复发布 null，也不逐帧刷新无变化的命令状态。
        if (ReferenceEquals(decodedBitmap, value) && ReferenceEquals(decodedBitmapLease, bitmapLease))
            return;
        var previousBitmap = decodedBitmap;
        var previousLease = decodedBitmapLease;

        decodedBitmap = value;
        decodedBitmapLease = bitmapLease;
        OnPropertyChanged(nameof(DecodedBitmap));
        SaveFrameClickCommand.NotifyCanExecuteChanged();
        ShowMediaInfoClickCommand.NotifyCanExecuteChanged();

        previousLease?.Dispose();
        if (previousLease is null && !ReferenceEquals(previousBitmap, value))
            previousBitmap?.Dispose();
    }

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
            OnKeyFrameStripPreferenceChanged();
        else if (e.PropertyName == nameof(AppConfig.ShowAudioWaveform))
            OnAudioWaveformPreferenceChanged();
        else if (e.PropertyName == nameof(AppConfig.KeyFrameStripThumbnailSize))
            OnKeyFrameStripThumbnailSizeChanged();
        else if (e.PropertyName == nameof(AppConfig.ShowTimelineSegments))
            OnTimelineSegmentsPreferenceChanged();
        else if (e.PropertyName is nameof(AppConfig.ThemeName) or nameof(AppConfig.DarkThemeName))
            UpdateThemeMenuChecks();
        else if (e.PropertyName is nameof(AppConfig.AutoSaveRecovery) or nameof(AppConfig.AutoSaveIntervalSeconds))
            ApplyRecoverySettings();
    }

    public double MaxZoomFactor => 3.0;
    public double MinZoomFactor => 0.1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusInfoText))]
    public partial string VideoInfoText { get; set; } = PleaseLoadTip;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddClipCommand))]
    public partial double DurationMax { get; set; } = 0.0;

    [ObservableProperty]
    public partial double CurrentTime { get; set; } = 0.0;

    [ObservableProperty]
    public partial PixelSize DecodedFrameSourceSize { get; set; }

    private bool decodedFrameRequiresSampleAspectRatioCorrection;

    partial void OnCurrentTimeChanged(double value)
    {
        TimelineViewport.SetPlayhead(value);
        // 播放期间挂起缩略图条和 EPG 探测，暂停或导航后再按当前画面刷新。
        if (!keyFrameStripScrubbing && !_isLoadingVideo && !IsPlaybackActive)
        {
            RequestKeyFrameStrip(value, currentPts: _displayedFramePts);
            RequestEpgProbeAtCurrentPosition();
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusInfoText))]
    public partial long DecodeCost { get; set; } = 0L;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusInfoText), nameof(DecodeModeText))]
    public partial bool IsHardwareDecoding { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDecoding))]
    public partial int DecodingOpCount { get; set; } = 0;

    public string DecodeModeText => IsHardwareDecoding
        ? LocalizationManager.Instance.String_Status_HardwareDecoding
        : LocalizationManager.Instance.String_Status_SoftwareDecoding;

    public string StatusInfoText => IsCheckingExportTimestamps
        ? LocalizationManager.Instance.String_TsExport_Checking
        : IsToolsOnly
        ? LocalizationManager.Instance.String_Status_ToolsOnly
        : IsVideoInitialized
        ? $"{VideoInfoText}{(IsPreviewOnly ? $" | {LocalizationManager.Instance.String_PreviewOnly}" : string.Empty)} | {DecodeCost,3}ms"
        : PleaseLoadTip;
    public bool IsDecoding => DecodingOpCount > 0;

    partial void OnDecodingOpCountChanged(int value) => NotifyVideoCapabilityChanged();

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
    
    [RelayCommand]
    private void CheckUpdate()
    {
        if (WebUiSession.Current is null)
            Process.Start(new ProcessStartInfo("https://github.com/nilaoda/TSCutter.GUI/releases") { UseShellExecute = true });
    }

    /// <summary>Shows the in-app update dialog; a null argument performs a manual check.</summary>
    [RelayCommand]
    private async Task ShowUpdateDialogAsync(UpdateInfo? info)
    {
        if (WebUiSession.Current is not null)
            return;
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
            Filters =
            [
                new(LocalizationManager.Instance.String_VideoFiles, PreviewFileExtensions),
                new(LocalizationManager.Instance.String_AllFiles, "*")
            ]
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

    [RelayCommand(CanExecute = nameof(CanLoadVideo))]
    private async Task OpenProjectAsync()
    {
        var settings = new OpenFileDialogSettings
        {
            Title = LocalizationManager.Instance.String_Project_Open,
            Filters = [new(LocalizationManager.Instance.String_Project_Files, ["tscut"])]
        };
        var selected = await _dialogService.ShowOpenFilesAtImportFolderAsync(this, settings);
        if (!selected.Any())
            return;

        await OpenProjectPathAsync(selected[0].LocalPath);
    }

    private Task OpenProjectPathAsync(string projectPath) => OpenProjectCoreAsync(projectPath, recoveryPath: null);

    /// <summary>
    /// 打开工程文件；<paramref name="recoveryPath"/> 不为 null 时改从恢复文件载入，
    /// 此时 <paramref name="projectPath"/> 是它对应的工程文件（可能为 null），载入后标记为未保存。返回是否已载入。
    /// </summary>
    private async Task<bool> OpenProjectCoreAsync(string? projectPath, string? recoveryPath)
    {
        if (clipPointTransferActive)
            return false;
        if (_isLoadingVideo) return false;
        CutterProject? project;
        var sourceLocations = new Dictionary<string, string>(MediaFileUtil.PathComparer);
        var openFailed = recoveryPath is null
            ? LocalizationManager.Instance.String_Project_OpenFailed
            : LocalizationManager.Instance.String_Recovery_Failed;
        try
        {
            project = await LoadProjectWithSourceLocationsAsync(projectPath, recoveryPath, sourceLocations);
            if (project is null)
                return false;
        }
        catch (Exception exception)
        {
            await ShowMessageAsync(string.Format(openFailed, FormatProjectError(exception)),
                LocalizationManager.Instance.String_Error, MessageBoxIcon.Error);
            return false;
        }

        if (_isLoadingVideo || _joinerWindow is { IsBusy: true }) return false;
        var revision = _joinerEntries.Revision;
        if (IsEditingJoinerEntry || HasUnsavedProjectChanges)
        {
            if (!await ConfirmProjectReplacementAsync()) return false;
        }
        else if ((IsVideoInitialized || Clips.Count > 0 || ExportQueue.Count > 0 || HasJoinerEntries) &&
                 !await ShowConfirmAsync(LocalizationManager.Instance.String_Project_ReplaceConfirm))
            return false;

        // 确认期间仍可在拼接窗口修改队列。若队列未变，则锁定队列直至工程加载完成。
        if (_isLoadingVideo || _joinerEntries.Revision != revision || _joinerEntries.IsEditing ||
            _joinerWindow is { IsBusy: true })
            return false;
        _joinerEntries.IsEditing = true;
        try
        {
            if (!await InstallProjectAsync(project, openFailed))
                return false;
        }
        finally
        {
            _joinerEntries.IsEditing = false;
        }
        SetProjectPath(projectPath);
        // 单独记录源文件的重新定位，保留用于比较的队列快照，才能在删掉最后一项时识别出改动。
        _joinerSourcesRelocated = sourceLocations.Count > 0 && project.Joiner is { } joiner &&
            joiner.Entries.Any(item => sourceLocations.Values.Contains(item.Source.Path, MediaFileUtil.PathComparer));
        if (recoveryPath is not null)
        {
            // 从恢复文件载入的内容尚未保存。换源后，合并队列仍须按未保存的内容处理。
            _savedProjectState = null;
            _savedJoinerState = null;
            SetRecoveredUnsaved(true);
            if (projectPath is null && project.Source is not null)
                RecordRecentItem(new RecentItem { Kind = RecentItemKind.Video, Path = project.Source.Path });
            return true;
        }
        MarkProjectCheckpoint();
        DiscardRecovery();
        RecordRecentProject(projectPath!, project.Clips.Count);
        DialogFolderMemory.Shared.RememberImport(projectPath);
        if (sourceLocations.Count > 0)
        {
            _savedProjectState = null;
            OnPropertyChanged(nameof(HasUnsavedProjectChanges));
        }
        return true;
    }

    private async Task<bool> InstallProjectAsync(CutterProject project, string openFailed)
    {
        if (project.Source is not null)
        {
            VideoInstance? prepared = null;
            _isLoadingVideo = true;
            NotifyVideoCapabilityChanged();
            try
            {
                prepared = new VideoInstance(project.Source.Path,
                    _configService.CurrentConfig.PreferHardwareDecoding, project.PreviewSelection,
                    () => EnableSdrToneMapping, retainPreviewFrame: true, probeHardwareDecoding: true)
                {
                    HardwareDecodingDevice = _configService.CurrentConfig.HardwareDecodingDevice,
                    IsMainPreview = true
                };
                await prepared.InitVideoAsync();
                if (project.Clips.Count > 0 && !prepared.CanClip)
                    throw new InvalidDataException("Clips require a supported TS, M2TS, MP4 or MKV source file.");
            }
            catch (Exception exception)
            {
                prepared?.Dispose();
                await ShowMessageAsync(string.Format(openFailed, FormatProjectError(exception)),
                    LocalizationManager.Instance.String_Error, MessageBoxIcon.Error);
                return false;
            }
            finally
            {
                _isLoadingVideo = false;
                NotifyVideoCapabilityChanged();
            }
            _discInput = null;
            _discTitleInfo = null;
            VideoPath = project.Source.Path;
            if (!await LoadVideoAsync(prepared))
                return false;
        }
        else
        {
            await CompleteScrubPreviewAsync();
            Close();
            ClearVars();
        }

        await RestoreProjectAsync(project);
        return true;
    }

    private async Task<CutterProject?> LoadProjectWithSourceLocationsAsync(string? projectPath, string? recoveryPath,
        Dictionary<string, string> sourceLocations)
    {
        var projectFolder = projectPath is null ? null : Path.GetDirectoryName(Path.GetFullPath(projectPath));
        var attempt = await TryLoadAsync();
        while (attempt.SourcePath is { } sourcePath)
        {
            var nearby = projectFolder is null ? null
                : Path.Combine(projectFolder, CutterProjectService.GetSourceFileName(sourcePath));
            string location;
            if (nearby is not null && !attempt.ContentsChanged && !sourceLocations.ContainsKey(sourcePath) &&
                File.Exists(nearby) && !PathsEqual(nearby, sourcePath))
            {
                location = nearby;
            }
            else
            {
                var prompt = string.Format(attempt.ContentsChanged
                    ? LocalizationManager.Instance.String_Project_SourceLocateMismatch
                    : LocalizationManager.Instance.String_Project_SourceLocateConfirm, sourcePath);
                if (!await ShowConfirmAsync(prompt, LocalizationManager.Instance.String_Project_SourceLocate))
                    return null;
                // 没有工程文件时（从视频开始的恢复内容）从原源文件所在的文件夹开始，文件夹也不在时由系统决定。
                var startFolder = projectFolder ?? ExistingFolderOf(sourcePath);
                var selected = await _dialogService.ShowOpenFilesDialogAsync(this, new OpenFileDialogSettings
                {
                    Title = LocalizationManager.Instance.String_Project_SourceLocate,
                    SuggestedStartLocation = startFolder is null ? null : new DesktopDialogStorageFolder(startFolder),
                    Filters =
                    [
                        new(LocalizationManager.Instance.String_VideoFiles, PreviewFileExtensions),
                        new(LocalizationManager.Instance.String_AllFiles, "*")
                    ]
                });
                if (selected.Count == 0)
                    return null;
                location = selected[0].LocalPath;
                DialogFolderMemory.Shared.RememberImport(location);
            }
            sourceLocations[sourcePath] = location;
            attempt = await TryLoadAsync();
        }
        return attempt.Project;

        async Task<(CutterProject? Project, string? SourcePath, bool ContentsChanged)> TryLoadAsync()
        {
            try
            {
                var project = recoveryPath is null
                    ? await CutterProjectService.LoadAsync(projectPath!, sourceLocations: sourceLocations)
                    : await Task.Run(() => CutterProjectService.Prepare(
                        ProjectRecoveryStore.Read(recoveryPath).Project, sourceLocations));
                return (project, null, false);
            }
            catch (FileNotFoundException missing) when (missing.FileName is not null &&
                                                       !PathsEqual(missing.FileName, recoveryPath ?? projectPath!))
            {
                return (null, missing.FileName, false);
            }
            catch (ProjectSourceChangedException changed)
            {
                return (null, changed.SourcePath, true);
            }
        }

        static string? ExistingFolderOf(string path)
        {
            try
            {
                var folder = Path.GetDirectoryName(path);
                return Path.IsPathFullyQualified(path) && Directory.Exists(folder) ? folder : null;
            }
            catch (Exception exception) when (exception is ArgumentException or PathTooLongException)
            {
                return null;
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanSaveProject))]
    private async Task SaveProjectAsync() => await SaveProjectCoreAsync(saveAs: false);

    [RelayCommand(CanExecute = nameof(CanSaveProject))]
    private async Task SaveProjectAsAsync() => await SaveProjectCoreAsync(saveAs: true);

    // 首版不支持把 ISO 来源与所选标题写入工程文件，避免只存路径而丢失标题。
    private bool CanSaveProject => !_isLoadingVideo && !_joinerEntries.IsEditing && !IsEditingJoinerEntry &&
        !HasDiscSources && HasProjectContent;
    private bool HasProjectContent => IsVideoInitialized || ExportQueue.Count > 0 || HasJoinerEntries || CanSaveClearedJoiner;
    private bool HasDiscSources => _discInput is not null || ExportQueue.Any(item =>
        item.RemuxSettings?.Disc is not null || item.FrameAccurate?.Disc is not null);

    private async Task<bool> SaveProjectCoreAsync(bool saveAs)
    {
        if (IsEditingJoinerEntry)
            return false;
        if (HasDiscSources)
        {
            await ShowMessageAsync(LocalizationManager.Instance.String_Disc_ProjectUnsupported,
                LocalizationManager.Instance.String_Project_Save, MessageBoxIcon.Warning);
            return false;
        }
        var path = saveAs ? null : _projectPath;
        if (path is not null && !MediaFileAccess.Current.AllowsOutput(path))
            path = null;
        var overwrite = path is not null || !MediaFileAccess.Current.IsRestricted;
        if (path is null)
        {
            var settings = new SaveFileDialogSettings
            {
                Title = LocalizationManager.Instance.String_Project_Save,
                SuggestedFileName = GetSuggestedProjectName(),
                Filters = [new(LocalizationManager.Instance.String_Project_Files, ["tscut"])],
                DefaultExtension = "tscut"
            };
            // 已保存过的工程另存为时仍从工程所在目录开始，新工程按导出目录定位。
            IDialogStorageFile? result;
            if (_projectPath is not null)
            {
                settings.SuggestedStartLocation = new DesktopDialogStorageFolder(Path.GetDirectoryName(_projectPath)!);
                result = await _dialogService.ShowSaveFileDialogAsync(this, settings);
                DialogFolderMemory.Shared.RememberExport(result?.LocalPath);
            }
            else
            {
                result = await _dialogService.ShowSaveFileAtExportFolderAsync(this, settings,
                    Path.GetDirectoryName(VideoPath) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            }
            if (result?.Path is null)
                return false;
            path = result.Path.LocalPath;
            if (IsEditingJoinerEntry || HasDiscSources)
                return false;
        }

        try
        {
            var project = CaptureProject(includeThumbnails: true);
            var savedState = CutterProjectService.Serialize(CaptureMainProject(includeThumbnails: false));
            var savedJoiner = CaptureJoinerState();
            var thumbnails = new Bitmap?[project.Clips.Count * 2];
            try
            {
                for (var index = 0; index < Clips.Count; index++)
                {
                    var clip = Clips[index];
                    thumbnails[index * 2] = CopyProjectThumbnail(clip.StartThumbnail);
                    thumbnails[index * 2 + 1] = CopyProjectThumbnail(clip.EndThumbnail);
                }
                await Task.Run(() =>
                {
                    for (var index = 0; index < project.Clips.Count; index++)
                    {
                        project.Clips[index].StartThumbnailJpeg = EncodeProjectThumbnail(thumbnails[index * 2]);
                        project.Clips[index].EndThumbnailJpeg = EncodeProjectThumbnail(thumbnails[index * 2 + 1]);
                    }
                    CutterProjectService.PopulateSources(project);
                });
                await CutterProjectService.SaveAsync(path, project, overwrite: overwrite);
            }
            finally
            {
                foreach (var thumbnail in thumbnails) thumbnail?.Dispose();
            }
            SetProjectPath(path);
            _savedProjectState = savedState;
            _savedJoinerState = savedJoiner;
            _joinerSourcesRelocated = false;
            SaveProjectCommand.NotifyCanExecuteChanged();
            SaveProjectAsCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(HasUnsavedProjectChanges));
            if (!HasUnsavedProjectChanges)
                DiscardRecovery();
            RecordRecentProject(path, project.Clips.Count);
            return true;
        }
        catch (Exception exception)
        {
            await ShowMessageAsync(string.Format(
                    LocalizationManager.Instance.String_Project_SaveFailed,
                    FormatProjectError(exception)),
                LocalizationManager.Instance.String_Error, MessageBoxIcon.Error);
            return false;
        }
    }

    private string GetSuggestedProjectName()
    {
        var name = _projectPath is not null
            ? Path.GetFileNameWithoutExtension(_projectPath)
            : string.IsNullOrEmpty(VideoPath) ? "TSCutter" : Path.GetFileNameWithoutExtension(VideoPath);
        while (name.EndsWith(".tscut", StringComparison.OrdinalIgnoreCase))
            name = name[..^".tscut".Length];
        return string.IsNullOrWhiteSpace(name) ? "TSCutter" : name;
    }

    private CutterProject CaptureProject(bool includeThumbnails)
    {
        var project = CaptureMainProject(includeThumbnails);
        project.Joiner = _joinerEntries.Capture();
        if (project.Joiner is null && CanSaveClearedJoiner)
            project.Joiner = new ProjectJoiner();
        if (project.Joiner is not null)
            project.Version = Math.Max(project.Version, 7);
        if (CutterProjectFile.RequiresContainerVersion(project))
            project.Version = Math.Max(project.Version, 8);
        return project;
    }

    // 编辑合并队列条目时，界面只显示草稿。判断工程是否改动和生成恢复快照时，仍使用原片段列表及其模式。
    private CutterProject CaptureMainProject(bool includeThumbnails) => _joinerEdit is { } draft
        ? BuildMainProject(includeThumbnails, draft.Clips, draft.Selected, draft.CutMode, draft.ListMode)
        : BuildMainProject(includeThumbnails, Clips, SelectedClip, CutMode, ClipMode);

    private CutterProject BuildMainProject(bool includeThumbnails, IList<PickedClip> clips, PickedClip? selected,
        ClipCutMode cutMode, ClipListMode listMode) => new()
    {
        // 旧版程序不认识换封装设置，会按来源格式写出，使用版本 8。
        // 含帧精确内容的工程使用新版本号，旧版程序不会把它们误当作关键帧片段。
        // 删除模式的片段表示要删除的范围，旧版程序会误当作保留片段，至少使用版本 6；含删除模式导出记录时同样如此。
        Version = CaptureTsExportContainer() is not null || ExportQueue.Any(item => item.TsExportContainer is not null) ? 8
            : listMode == ClipListMode.Remove || clips.Any(clip => clip.MergedOutput?.Removed == true) ? 6
            : cutMode == ClipCutMode.FrameAccurate || clips.Any(clip => clip.RequiresFrameAccurate) ||
              ExportQueue.Any(item => item.FrameAccurate is not null) ? 5 : 4,
        CutMode = cutMode,
        ClipMode = listMode,
        Source = IsVideoInitialized ? new ProjectSource { Path = VideoPath } : null,
        PreviewSelection = IsVideoInitialized ? _activePreviewSelection : null,
        ExportCurrentProgramOnly = ExportCurrentProgramOnly,
        RemuxSettings = CurrentRemuxSettings?.Snapshot(),
        AudioDelayMs = AudioDelayMs,
        AudioDelayEnabled = AudioDelayEnabled,
        DolbyE = CaptureDolbyESettings(),
        ChannelMerge = CaptureChannelMergeSettings(),
        ExcludedTsPids = CaptureTsTrackSelection(),
        TsExportContainer = CaptureTsExportContainer(),
        Clips = clips.Select(clip => new ProjectClip
        {
            Name = clip.Name, Notes = clip.Notes, Color = clip.Color,
            StartTime = clip.StartTime,
            EndTime = clip.EndTime,
            StartPts = clip.StartPts,
            EndPts = clip.EndPts,
            StartPosition = clip.StartPosition,
            EndPosition = clip.EndPosition,
            EndFramePosition = clip.EndFramePosition,
            StartSignature = clip.StartSignature,
            EndSignature = clip.EndSignature,
            IsSelected = clip.IsSelected,
            FrameAccurate = clip.RequiresFrameAccurate,
            NeedsBoundaryReview = clip.NeedsBoundaryReview,
            OutputFilePath = clip.OutputFileInfo?.FullName,
            MergedOutput = clip.MergedOutput,
            WasExported = clip.ExportStatus == ClipExportStatus.Done &&
                          clip.OutputFileInfo?.Exists == true
        }).ToList(),
        Queue = ExportQueue.Select(item => new ProjectQueueItem
        {
            Name = item.Name, Notes = item.Notes, Color = item.Color, ClipIndex = item.ClipIndex,
            GeneratedFileName = item.GeneratedFileName,
            Source = new ProjectSource { Path = item.SourceFilePath },
            ProgramId = item.ProgramId,
            AudioDelayMs = item.AudioDelayMs,
            AudioDelayProgramId = item.AudioDelayProgramId,
            AudioRebuild = item.AudioRebuild?.Snapshot(),
            ExcludedPids = item.ExcludedPids?.ToList(),
            TsExportContainer = item.TsExportContainer,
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
        }).ToList(),
        SelectedClipIndex = selected is null ? -1 : clips.IndexOf(selected),
        CurrentTime = includeThumbnails ? CurrentTime : 0,
        TimelineZoomLevel = includeThumbnails ? TimelineViewport.ZoomLevel : 0,
        TimelineViewStart = includeThumbnails ? TimelineViewport.ViewStart : 0
    };

    // 换源时保留合并队列，不因队列改动提示保存；替换整个工程或退出时才检查队列。
    private bool HasUnsavedVideoChanges
    {
        get
        {
            if (_recoveredUnsaved || _projectPath is not null && _savedProjectState is null)
                return IsVideoInitialized || ExportQueue.Count > 0;
            return _projectPath is not null &&
                _savedProjectState != CutterProjectService.Serialize(CaptureMainProject(includeThumbnails: false));
        }
    }

    public bool HasUnsavedProjectChanges => _recoveredUnsaved || HasUnsavedVideoChanges || HasUnsavedJoinerChanges;

    private void MarkProjectCheckpoint()
    {
        _savedProjectState = CutterProjectService.Serialize(CaptureMainProject(includeThumbnails: false));
        _savedJoinerState = CaptureJoinerState();
        OnPropertyChanged(nameof(HasUnsavedProjectChanges));
    }

    public async Task<bool> ConfirmProjectReplacementAsync(bool keepJoiner = false)
    {
        if (IsEditingJoinerEntry)
        {
            if (!await ConfirmDiscardJoinerEditAsync())
                return false;
            // 取消草稿后，等编辑命令在 finally 中解锁队列，再替换工程。
            var editing = _joinerWindow?.EditRangesCommand.ExecutionTask;
            CancelJoinerDraft();
            if (editing is not null)
                await editing;
        }
        var willLoseChanges = keepJoiner ? HasUnsavedVideoChanges : HasUnsavedProjectChanges;
        if (!willLoseChanges) return true;
        var revision = _joinerEntries.Revision;
        if (Avalonia.Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktopApp)
            return false;
        var result = await MessageBox.ShowDialog(desktopApp.MainWindow!,
            LocalizationManager.Instance.String_Project_UnsavedChanges,
            LocalizationManager.Instance.String_Project_Save,
            MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
        if (result == MessageBoxResult.Yes)
        {
            if (!await SaveProjectCoreAsync(saveAs: false))
                return false;
        }
        else if (result != MessageBoxResult.No)
            return false;

        // 确认只适用于提示时的队列。若替换工程会丢失确认期间新增的修改，则中止操作。
        return keepJoiner || revision == _joinerEntries.Revision;
    }

    private async Task OpenVideoPathAsync(string path)
    {
        if (clipPointTransferActive)
            return;
        if (_isLoadingVideo)
            return;
        if (!MediaFileAccess.Current.AllowsInput(path))
        {
            await ShowMessageAsync(LocalizationManager.Instance.String_WebUi_MediaOutside,
                LocalizationManager.Instance.String_Error, MessageBoxIcon.Error);
            return;
        }
        if (DiscScanService.IsDiscPath(path))
        {
            await OpenDiscAsync(path);
            return;
        }
        if (!await ConfirmProjectReplacementAsync(keepJoiner: true) || _isLoadingVideo) return;
        _discInput = null;
        _discTitleInfo = null;
        VideoPath = path;
        if (!await LoadVideoAsync())
            return;
        RecordRecentItem(new RecentItem { Kind = RecentItemKind.Video, Path = path });
        // 拖放、最近打开和命令行打开成功后同样记住导入目录。
        DialogFolderMemory.Shared.RememberImport(path);
    }

    // 光盘镜像和目录先经 libbluray/libdvdread 枚举标题，
    // 用户选择标题后再打开预览。光盘来源与标题选择不写入工程文件。
    private async Task OpenDiscAsync(string sourcePath, RecentItem? previous = null)
    {
        if (WebUiSession.Current is not null)
        {
            await ShowMessageAsync(LocalizationManager.Instance.String_WebUi_DiscUnavailable,
                LocalizationManager.Instance.String_Error, MessageBoxIcon.Error);
            return;
        }
        if (_isLoadingVideo)
            return;
        if (!await ConfirmProjectReplacementAsync(keepJoiner: true) || _isLoadingVideo)
            return;
        using var cancellation = new CancellationTokenSource();
        _discScanCancellation = cancellation;
        _isLoadingVideo = true;
        NotifyVideoCapabilityChanged();
        DiscInput? selectedInput = null;
        DiscTitleInfo? selectedTitle = null;
        try
        {
            var scan = await RunExportPreparationAsync((_, token) =>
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
                await ShowMessageAsync(DiscScanService.DescribeFailure(exception),
                    LocalizationManager.Instance.String_FailedToLoadVideo, MessageBoxIcon.Error);
        }
        finally
        {
            if (ReferenceEquals(_discScanCancellation, cancellation))
                _discScanCancellation = null;
            _isLoadingVideo = false;
            NotifyVideoCapabilityChanged();
        }
        if (selectedInput is null || cancellation.IsCancellationRequested)
            return;
        _discInput = selectedInput;
        _discTitleInfo = selectedTitle;
        VideoPath = selectedInput.SourcePath;
        if (await LoadVideoAsync())
        {
            RecordRecentItem(new RecentItem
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

    private async Task RestoreProjectAsync(CutterProject project)
    {
        ApplyExportCurrentProgramOnly(project.ExportCurrentProgramOnly);
        ApplyCutMode(project.CutMode);
        ClipMode = project.ClipMode;
        var currentSourceLength = project.Source is null ? 0 : new FileInfo(project.Source.Path).Length;
        foreach (var saved in project.Clips)
        {
            var outputIsCurrent = CutterProjectService.IsSavedExportCurrent(saved, project.Source!.Length, currentSourceLength)
                && saved.OutputFilePath is not null && File.Exists(saved.OutputFilePath);
            var clip = new PickedClip
            {
                InFileInfo = new FileInfo(project.Source!.Path),
                RequiresRemux = IsRemuxExport,
                RequiresFrameAccurate = saved.FrameAccurate,
                UsesFrameAccurateExport = UsesFrameAccurateCut,
                CanEstimateFrameAccurateSize = CanEstimateFrameAccurateSize,
                Name = saved.Name, Notes = saved.Notes, Color = saved.Color,
                StartTime = saved.StartTime,
                EndTime = saved.EndPosition < 0 ? DurationMax : saved.EndTime,
                StartPts = saved.StartPts,
                EndPts = saved.EndPts,
                StartPosition = saved.StartPosition,
                EndPosition = saved.EndPosition,
                EndFramePosition = saved.EndFramePosition,
                StartSignature = saved.StartSignature,
                EndSignature = saved.EndSignature,
                NeedsBoundaryReview = saved.NeedsBoundaryReview,
                IsSelected = saved.IsSelected,
                MergedOutput = outputIsCurrent ? saved.MergedOutput : null,
                OutputFileInfo = outputIsCurrent ? new FileInfo(saved.OutputFilePath!) : null,
                ExportStatus = outputIsCurrent ? ClipExportStatus.Done : ClipExportStatus.Pending
            };
            clip.ReplaceStartThumbnail(DecodeProjectThumbnail(saved.StartThumbnailJpeg));
            clip.ReplaceEndThumbnail(DecodeProjectThumbnail(saved.EndThumbnailJpeg));
            Clips.Add(clip);
        }

        SelectedClip = project.SelectedClipIndex >= 0 ? Clips[project.SelectedClipIndex] : null;
        _clipSelectionAnchor = SelectedClip;
        NotifyClipSelectionChanged();

        _remuxExportSettings = WithAudioDelay(project.RemuxSettings?.Snapshot(),
            project.AudioDelayEnabled ? AudioDelay.Clamp(project.AudioDelayMs) : 0);
        RestoreAudioDelay(AudioDelay.Clamp(project.AudioDelayMs), project.AudioDelayEnabled);
        RestoreDolbyESettings(project.DolbyE);
        RestoreChannelMergeSettings(project.ChannelMerge);
        RestoreTsTrackSelection(project.ExcludedTsPids, project.TsExportContainer);
        ExportQueue.Clear();
        foreach (var saved in project.Queue)
            ExportQueue.Add(new ExportQueueItem
            {
                Name = saved.Name, Notes = saved.Notes, Color = saved.Color, ClipIndex = saved.ClipIndex,
                GeneratedFileName = saved.GeneratedFileName,
                QueueItemId = Interlocked.Increment(ref _queueIdCounter),
                SourceFilePath = saved.Source.Path,
                ProgramId = saved.ProgramId,
                AudioDelayMs = AudioDelay.Clamp(saved.AudioDelayMs),
                AudioDelayProgramId = saved.AudioDelayProgramId,
                AudioRebuild = saved.AudioRebuild?.Snapshot(),
                ExcludedPids = saved.ExcludedPids is { Count: > 0 } excluded ? excluded.ToArray() : null,
                TsExportContainer = saved.TsExportContainer,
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
                SizeIsApproximate = saved.FrameAccurate is not null && CanEstimateFrameAccurateSize &&
                    PathsEqual(saved.Source.Path, VideoPath),
                IsTsSource = IsTsTrackExport && PathsEqual(saved.Source.Path, VideoPath),
                IsStandardTsSource = IsStandardTsSource && PathsEqual(saved.Source.Path, VideoPath),
                EstimatedBytes = Math.Max(0,
                    (saved.EndPosition > 0 ? saved.EndPosition :
                        new FileInfo(saved.Source.Path).Length) - saved.StartPosition)
            });
        NotifyQueueChanged();

        if (IsVideoInitialized)
        {
            // The saved time is a navigation hint. Decode to a real keyframe before
            // the user edits a boundary, so byte offsets and PTS stay in sync.
            await SeekToTimeAndDrawFrameAsync(TimeSpan.FromSeconds(
                Math.Clamp(project.CurrentTime, 0, DurationMax)));
            TimelineViewport.SetZoomLevel(project.TimelineZoomLevel, CurrentTime);
            TimelineViewport.ViewStart = project.TimelineViewStart;
        }
        _joinerEntries.Restore(project.Joiner);
    }

    private void NotifyQueueChanged()
    {
        if (suppressQueueNotifications) return;
        OnPropertyChanged(nameof(HasExportQueue));
        OnPropertyChanged(nameof(HasRemuxQueue));
        OnPropertyChanged(nameof(ExportQueueCount));
        AddToQueueCommand.NotifyCanExecuteChanged();
        ClearQueueCommand.NotifyCanExecuteChanged();
        BatchExportQueueCommand.NotifyCanExecuteChanged();
        SaveProjectCommand.NotifyCanExecuteChanged();
        SaveProjectAsCommand.NotifyCanExecuteChanged();
    }

    private static string FormatProjectError(Exception exception) => exception switch
    {
        ProjectSourceChangedException changed => string.Format(
            LocalizationManager.Instance.String_Project_SourceChanged, changed.SourcePath),
        FileNotFoundException missing when missing.FileName is not null => string.Format(
            LocalizationManager.Instance.String_Project_SourceMissing, missing.FileName),
        InvalidDataException or System.Text.Json.JsonException =>
            LocalizationManager.Instance.String_Project_Invalid,
        _ => exception.Message
    };

    private static Bitmap? CopyProjectThumbnail(Bitmap? bitmap) => bitmap is null ? null :
        ImageUtil.CreateThumbnail(bitmap, bitmap.PixelSize.Width, bitmap.PixelSize.Height);

    private static byte[]? EncodeProjectThumbnail(Bitmap? bitmap)
    {
        if (bitmap is null)
            return null;
        using var stream = new MemoryStream();
        ImageUtil.SaveAsJpeg(bitmap, stream, quality: 80);
        return stream.ToArray();
    }

    private static Bitmap? DecodeProjectThumbnail(byte[]? jpeg)
    {
        if (jpeg is null)
            return null;
        try
        {
            using var stream = new MemoryStream(jpeg, writable: false);
            return new Bitmap(stream);
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Unable to restore project thumbnail: {exception.Message}");
            return null;
        }
    }

    [RelayCommand]
    private async Task PrevGopClickAsync() => await DrawNextFrameAsync(-1);

    [RelayCommand]
    private async Task NextGopClickAsync() => await DrawNextFrameAsync(1);

    [RelayCommand]
    private async Task Prev10GopClickAsync() => await DrawNextFrameAsync(-10);

    [RelayCommand]
    private async Task Next10GopClickAsync() => await DrawNextFrameAsync(10);

    [RelayCommand]
    private async Task Prev20GopClickAsync() => await DrawNextFrameAsync(-20);

    [RelayCommand]
    private async Task Next20GopClickAsync() => await DrawNextFrameAsync(20);

    [RelayCommand]
    private void ZoomIn() => ZoomFactor = Math.Min(MaxZoomFactor, ZoomFactor + 0.1);
    
    [RelayCommand]
    private void ZoomOut() => ZoomFactor = Math.Max(MinZoomFactor, ZoomFactor - 0.1);

    [RelayCommand]
    private void ZoomNone()
    {
        ZoomFactor = 1.0;
        OffsetX = 0;
        OffsetY = 0;
    }

    [RelayCommand]
    private async Task SettingsClickAsync() => await ShowSettingsAsync(0);

    private async Task ShowSettingsAsync(int tabIndex)
    {
        var dialogViewModel = _dialogService.CreateViewModel<SettingsWindowViewModel>();
        dialogViewModel.SelectedTabIndex = tabIndex;
        var processing = ConfiguredTsOutputProcessing;
        await _dialogService.ShowDialogAsync(this, dialogViewModel);
        var changedProcessing = processing ^ ConfiguredTsOutputProcessing;
        if (changedProcessing != TsOutputProcessing.None)
        {
            if (IsStandardTsSource ||
                (changedProcessing & ~TsOutputProcessing.RemoveStuffingPackets) != TsOutputProcessing.None)
                InvalidateClipExports();
            NotifyTsTracksChanged(selectionChanged: false);
        }
        // 设置中可能关闭了记录、清空了列表或切换了语言。
        await RefreshRecentItemsAsync();
    }

    public async Task SeekToTimeAsync(TimeSpan timeSpan)
    {
        if (!IsVideoInitialized || IsDecoding) return;
        await RunDecodeOperationAsync(() => _videoInstance!.SeekToTimeAsync(timeSpan));
    }

    [ObservableProperty]
    public partial IGpuFrameLease? DecodedGpuFrame { get; set; }

    public void BeginScrubPreview()
    {
        lock (_scrubPreviewSync)
        {
            if (_isLoadingVideo)
                return;
            _scrubPreviewGeneration++;
            _acceptScrubPreviews = true;
            _pendingScrubPreview = null;
            _activeScrubPreviewCancellation?.Cancel();
        }
    }

    public void RequestScrubPreview(double timeSeconds, PixelSize targetSize = default)
    {
        // 拖动预览暂停连续输出，保留播放会话供新位置复用。
        PausePlaybackForNavigation();
        var startWorker = false;
        lock (_scrubPreviewSync)
        {
            if (_isLoadingVideo || !_acceptScrubPreviews || !IsVideoInitialized)
                return;

            _pendingScrubPreview = new ScrubPreviewRequest(
                _scrubPreviewGeneration,
                TimeSpan.FromSeconds(Math.Clamp(timeSeconds, 0, DurationMax)),
                NormalizeScrubPreviewTarget(targetSize));
            if (!_scrubPreviewWorkerRunning)
            {
                _scrubPreviewWorkerRunning = true;
                startWorker = true;
            }
        }

        if (!startWorker)
            return;

        var worker = ProcessScrubPreviewQueueAsync();
        lock (_scrubPreviewSync)
            _scrubPreviewWorker = worker;
    }

    public void CancelScrubPreview() => StopAcceptingScrubPreviews();

    public async Task CompleteScrubPreviewAsync()
    {
        Task worker;
        lock (_scrubPreviewSync)
        {
            StopAcceptingScrubPreviewsCore();
            worker = _scrubPreviewWorker;
        }
        await worker;
    }

    public Task SeekToKeyFrameAndDrawFrameAsync(long pts)
    {
        if (_videoInstance is { Inited: true } video && (!IsDecoding || toneMappingRefreshRunning))
            RequestKeyFrameStrip(video.PtsToTimeSpan(pts).TotalSeconds, immediate: true, currentPts: pts);
        // 帧精确模式的导航条包含非关键帧，按 PTS 精确解码所点的画面。
        var everyFrame = UsesFrameAccurateCut;
        return SeekAndDrawFrameAsync(async instance => await (everyFrame
                ? instance.DecodeFrameAtPtsAsync(pts) : instance.DecodeKeyFrameAtPtsAsync(pts))
            ?? throw new InvalidOperationException(LocalizationManager.Instance.String_Preview_KeyFrameSeekFailed));
    }

    public Task SeekToTimeAndDrawFrameAsync(TimeSpan timeSpan)
    {
        if (IsVideoInitialized && (!IsDecoding || toneMappingRefreshRunning))
            RequestKeyFrameStrip(timeSpan.TotalSeconds, immediate: true);
        return SeekAndDrawFrameAsync(instance => instance.DecodeAtTimeAsync(timeSpan));
    }

    private async Task SeekAndDrawFrameAsync(Func<VideoInstance, Task<DecodeResult>> decodeFrame)
    {
        if (!IsVideoInitialized || (IsDecoding && !toneMappingRefreshRunning))
            return;
        var instance = _videoInstance!;

        try
        {
            // 拖动结束的最终定位须等待映射刷新，不能因短暂忙碌而丢掉请求。
            await toneMappingRefreshTask;
            if (!ReferenceEquals(instance, _videoInstance) || IsDecoding) return;
            await RunDecodeOperationAsync(async () =>
            {
                var stopwatch = Stopwatch.StartNew();
                var decodeResult = await decodeFrame(instance);
                if (!ReferenceEquals(instance, _videoInstance))
                {
                    DisposePreviewResult(decodeResult);
                    return;
                }
                stopwatch.Stop();
                DecodeCost = stopwatch.ElapsedMilliseconds;
                ApplyDecodeResult(decodeResult);
            });
        }
        catch (Exception exception)
        {
            Console.WriteLine(exception);
            if (!ReferenceEquals(instance, _videoInstance)) return;
            await ShowMessageAsync(
                FormatDecodeFailure(exception),
                DecodeFailureTitle(exception),
                MessageBoxIcon.Error);
        }
        finally
        {
            UpdateDecodeMode();
            if (ReferenceEquals(instance, _videoInstance))
                RequestKeyFrameStrip(CurrentTime, immediate: true, currentPts: _displayedFramePts);
        }
    }

    private async Task ProcessScrubPreviewQueueAsync()
    {
        while (true)
        {
            ScrubPreviewRequest request;
            CancellationTokenSource cancellation;
            VideoInstance? videoInstance;
            lock (_scrubPreviewSync)
            {
                if (_pendingScrubPreview is not { } pending)
                {
                    _scrubPreviewWorkerRunning = false;
                    return;
                }

                request = pending;
                _pendingScrubPreview = null;
                cancellation = new CancellationTokenSource();
                _activeScrubPreviewCancellation = cancellation;
                videoInstance = _videoInstance;
            }

            if (videoInstance is null)
            {
                lock (_scrubPreviewSync)
                {
                    if (ReferenceEquals(_activeScrubPreviewCancellation, cancellation))
                        _activeScrubPreviewCancellation = null;
                }
                cancellation.Dispose();
                continue;
            }

            DecodingOpCount++;
            try
            {
                var stopwatch = Stopwatch.StartNew();
                var decodeResult = await videoInstance.DecodeAtTimeAsync(
                    request.Time,
                    request.TargetSize.Width,
                    request.TargetSize.Height,
                    cancellation.Token);
                stopwatch.Stop();

                bool shouldPublish;
                lock (_scrubPreviewSync)
                {
                    shouldPublish = _acceptScrubPreviews &&
                                    request.Generation == _scrubPreviewGeneration;
                }

                if (shouldPublish)
                {
                    DecodeCost = stopwatch.ElapsedMilliseconds;
                    ApplyDecodeResult(decodeResult);
                    UpdateDecodeMode();
                }
                else
                {
                    decodeResult.BitmapLease?.Dispose();
                    if (decodeResult.BitmapLease is null)
                        decodeResult.Bitmap?.Dispose();
                    decodeResult.GpuFrame?.Dispose();
                }
            }
            catch (OperationCanceledException)
            {
                // 新拖动会话或最终 seek 已取代当前预览。
            }
            catch (Exception exception)
            {
                // 拖动预览失败时保留上一帧，最终 seek 仍会报告真正的解码错误。
                Console.WriteLine($"Scrub preview failed: {exception}");
            }
            finally
            {
                DecodingOpCount = Math.Max(0, DecodingOpCount - 1);
                lock (_scrubPreviewSync)
                {
                    if (ReferenceEquals(_activeScrubPreviewCancellation, cancellation))
                        _activeScrubPreviewCancellation = null;
                }
                cancellation.Dispose();
            }
        }
    }

    private void StopAcceptingScrubPreviews()
    {
        lock (_scrubPreviewSync)
            StopAcceptingScrubPreviewsCore();
    }

    private void StopAcceptingScrubPreviewsCore()
    {
        _scrubPreviewGeneration++;
        _acceptScrubPreviews = false;
        _pendingScrubPreview = null;
        _activeScrubPreviewCancellation?.Cancel();
    }

    private void ApplyDecodeResult(DecodeResult decodeResult) => ApplyDecodedFrame(decodeResult, fromPlayback: false);

    private void ApplyDecodedFrame(DecodeResult decodeResult, bool fromPlayback)
    {
        lastFrameFromPlayback = fromPlayback;
        SetDisplayedVideoDynamicRange(decodeResult.VideoDynamicRange);
        _displayedFramePosition = decodeResult.FramePosition;
        _displayedFramePts = decodeResult.FramePts;
        _displayedFramePts90k = decodeResult.FramePts90k;
        _displayedFrameTime = decodeResult.FrameTimestamp.TotalSeconds;
        _displayedFrameEndSignature = decodeResult.FrameEndSignature;
        _displayedFrameAnchor = decodeResult.FrameAnchor;
        AddClipCommand.NotifyCanExecuteChanged();
        MarkClipStartCommand.NotifyCanExecuteChanged();
        MarkClipEndCommand.NotifyCanExecuteChanged();
        MarkClipStartShortcutCommand.NotifyCanExecuteChanged();
        MarkClipEndShortcutCommand.NotifyCanExecuteChanged();
        DecodedFrameSourceSize = decodeResult.SourcePixelSize;
        decodedFrameRequiresSampleAspectRatioCorrection =
            decodeResult.RequiresSampleAspectRatioCorrection;
        DecodedGpuFrame?.Dispose();
        DecodedGpuFrame = decodeResult.GpuFrame;
        SetDecodedBitmap(decodeResult.Bitmap, decodeResult.BitmapLease);
        CurrentTime = decodeResult.FrameTimestamp.TotalSeconds;
        _ = RefreshSubtitleOverlayAsync();
    }

    private static PixelSize NormalizeScrubPreviewTarget(PixelSize targetSize) =>
        targetSize.Width > 0 && targetSize.Height > 0
            ? targetSize
            : new PixelSize(DefaultScrubPreviewWidth, DefaultScrubPreviewHeight);
    
    public async Task SeekFileAsync(long pts)
    {
        await SeekFileAsync(pts, false);
    }

    private async Task SeekFileAsync(long pts, bool bypassBusyCheck)
    {
        if (!IsVideoInitialized || (!bypassBusyCheck && IsDecoding)) return;
        if (bypassBusyCheck)
        {
            await SeekFileCoreAsync(pts);
            return;
        }
        await RunDecodeOperationAsync(() => SeekFileCoreAsync(pts));
    }
    
    public async Task DrawNextFrameAsync(int count = 1, bool clampAtEnd = false)
    {
        if (!IsVideoInitialized || IsDecoding) return;
        // 帧精确模式的导航条按帧排列，按 GOP 跳转时不能预先移动一格。
        if ((count is 1 or -1) && ShowKeyFrameStrip && !UsesFrameAccurateCut)
            KeyFrameStrip.PreviewStep(count);
        try
        {
            await RunDecodeOperationAsync(() => DrawNextFrameCoreAsync(count, clampAtEnd: clampAtEnd));
        }
        finally
        {
            // 以主解码器实际结果确认导航；失败、跳帧或到达文件尾时撤回预移位。
            RequestKeyFrameStrip(CurrentTime, currentPts: _displayedFramePts);
        }
    }

    private async Task DrawNextFrameCoreAsync(int count = 1, bool propagateFailure = false, bool clampAtEnd = false)
    {
        try
        {
            DecodeCost = 0;
            var stopwatch = Stopwatch.StartNew();
            var instance = _videoInstance!;
            var anchorPts = _displayedFramePts;
            DecodeResult decodeResult;
            if (lastFrameFromPlayback)
            {
                var targetPts = _displayedFramePts;
                var snapped = await instance.DecodeKeyFrameAtOrBeforePtsAsync(targetPts);
                if (snapped is null)
                    throw new InvalidOperationException(LocalizationManager.Instance.String_Playback_BoundarySnapFailed);
                if (count < 0 && snapped.FramePts < targetPts)
                    count++;
                if (count == 0)
                    decodeResult = snapped;
                else
                {
                    DisposePreviewResult(snapped);
                    decodeResult = await instance.DecodeNextFrameAsync(count);
                }
            }
            else
                decodeResult = await instance.DecodeNextFrameAsync(count);
            // 超出片尾后解码器可能回退到更早的关键帧；滚轮应停在最后关键帧，避免回跳。
            if (clampAtEnd && count > 0 && decodeResult.FramePts <= anchorPts && ReferenceEquals(instance, _videoInstance))
            {
                DisposePreviewResult(decodeResult);
                decodeResult = await instance.DecodeKeyFrameAtOrBeforePtsAsync(instance.SecondsToPts(DurationMax))
                    ?? throw new InvalidOperationException(LocalizationManager.Instance.String_Navigate_FrameStepFailed);
            }
            if (!ReferenceEquals(instance, _videoInstance))
            {
                DisposePreviewResult(decodeResult);
                return;
            }
            DecodeCost = stopwatch.ElapsedMilliseconds;
            Console.WriteLine($"PositionInFile: {instance.PositionInFile}");
            stopwatch.Stop();
            ApplyDecodeResult(decodeResult);
        }
        catch (Exception e)
        {
            Console.WriteLine(e);
            if (propagateFailure) throw;
            await ShowMessageAsync(
                FormatDecodeFailure(e),
                DecodeFailureTitle(e), MessageBoxIcon.Error);
        }
        finally
        {
            // 即使软件回退后的重试仍失败，状态栏也必须反映解码器的实际模式。
            UpdateDecodeMode();
        }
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
        StopPlaybackSession();
        timelineScrubActive = false;
        scrubResumePlayback = false;
        lastFrameFromPlayback = false;
        ResetKeyFrameStrip();
        ResetTimelineSegments();
        ResetAudioDelayState();
        SetDisplayedVideoDynamicRange(VideoDynamicRange.Standard);
        SetPreviewTrackChoices([], null);
        SetSubtitleTrackChoices([]);
        SetPlaybackTrackChoices([]);
        _currentFileSupportsTsTools = false;
        _previewFailure = null;
        CancelClipEndScan();
        keyFrameOverviewWindow?.CloseWindow();
        keyFrameOverviewWindow = null;
        StopAcceptingScrubPreviews();
        VideoInfoText = PleaseLoadTip;
        DecodedGpuFrame?.Dispose();
        DecodedGpuFrame = null;
        SetDecodedBitmap(null);
        DecodedFrameSourceSize = default;
        decodedFrameRequiresSampleAspectRatioCorrection = false;
        DisposeClipThumbnails();
        Clips.Clear();
        SelectedClip = null;
        _clipSelectionAnchor = null;
        NotifyClipSelectionChanged();
        DurationMax = 0.0;
        CurrentTime = 0.0;
        _displayedFramePosition = -1;
        _displayedFramePts = long.MinValue;
        _displayedFramePts90k = long.MinValue;
        _displayedFrameTime = 0;
        _displayedFrameEndSignature = default;
        _displayedFrameAnchor = default;
        TimelineViewport.Reset(0, 0);
        DecodeCost = 0L;
        IsHardwareDecoding = false;
        ClearHistory();
        NotifyVideoCapabilityChanged();
    }

    private Task<bool> LoadVideoAsync(VideoInstance? prepared = null) => LoadVideoCoreAsync(prepared, null);

    private async Task<bool> LoadVideoCoreAsync(VideoInstance? prepared, DecodeResult? preparedFrame,
        string? preparedSource = null, CancellationToken cancellationToken = default)
    {
        var uninstalled = prepared;
        var replacingSource = false;
        _isLoadingVideo = true;
        // 换源从等待预览任务时就禁用标记，避免用旧画面的位置扫描新路径。
        DecodingOpCount++;
        try
        {
            CancelClipEndScan();
            _discScanCancellation?.Cancel();
            await CompleteScrubPreviewAsync();
            await toneMappingRefreshTask;
            await (decodeIdleCompletion?.Task ?? Task.CompletedTask);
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
            ResetPreviewDefaults();
            SetProjectPath(null);
            _videoInstance?.Close();
            await RunDecodeOperationAsync(async () =>
            {
                _videoInstance = prepared ?? new VideoInstance(
                    VideoPath,
                    preferHardwareDecodingForPreview,
                    enableSdrToneMapping: () => EnableSdrToneMapping, retainPreviewFrame: true, probeHardwareDecoding: true,
                    discInput: _discInput)
                {
                    HardwareDecodingDevice = _configService.CurrentConfig.HardwareDecodingDevice,
                    IsMainPreview = true
                };
                uninstalled = null;
                if (prepared is null)
                    await _videoInstance.InitVideoAsync();
                _remuxExportSettings = null;
                SetPreviewTrackChoices(_videoInstance.PreviewPrograms, _videoInstance.StreamSelection);
                SetSubtitleTrackChoices(_videoInstance.PreviewSubtitleTracks);
                SetPlaybackTrackChoices(_videoInstance.PreviewAudioTracks);
                UpdateDecodeMode();
                VideoInfoText = _discInput is { } disc
                    ? string.Format(LocalizationManager.Instance.String_Disc_InfoText,
                        DiscKindLabel(disc.Kind), disc.TitleNumber, _videoInstance.GetVideoInfoText(includeFileSize: false))
                    : _videoInstance.GetVideoInfoText();
                DurationMax = _videoInstance.GetVideoDurationInSeconds();
                TimelineViewport.Reset(
                    DurationMax,
                    _videoInstance.EstimatedKeyFrameIntervalSeconds);
        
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
                    ApplyDecodeResult(frame);
                }
                else
                    await DrawNextFrameCoreAsync(1, propagateFailure: true);
                StartTimelineSegmentLoad(_videoInstance);
                RequestKeyFrameStrip(CurrentTime, immediate: true, currentPts: _displayedFramePts);
                // 发送消息通知 View 执行 FitCommand
                WeakReferenceMessenger.Default.Send(new FitMessage());
            });
            cancellationToken.ThrowIfCancellationRequested();
            if (_videoInstance is { HasIncompleteMatroska: true })
                await ShowMessageAsync(LocalizationManager.Instance.String_Matroska_IncompleteWarning,
                    LocalizationManager.Instance.String_Matroska_IncompleteTitle, MessageBoxIcon.Warning);
            if (_videoInstance is { ScrambledTracks.Count: > 0 } video)
                await ShowMessageAsync(string.Format(LocalizationManager.Instance.String_PartiallyScrambledTs,
                        string.Join(Environment.NewLine, video.ScrambledTracks.Select(track => track.Description))),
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

            var failedPrograms = _videoInstance?.PreviewPrograms ?? [];
            var failedSelection = _videoInstance?.StreamSelection;
            ClearVars();
            _videoInstance?.Dispose();
            _videoInstance = null;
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
            await ShowMessageAsync(FormatPreviewFailure(e),
                LocalizationManager.Instance.String_FailedToLoadVideo,
                MessageBoxIcon.Error);
            return false;
        }
        finally
        {
            if (preparedFrame is not null)
                DisposePreviewResult(preparedFrame);
            uninstalled?.Dispose();
            _isLoadingVideo = false;
            DecodingOpCount = Math.Max(0, DecodingOpCount - 1);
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

    private string FormatDecodeFailure(Exception exception) => IsEditingJoinerEntry ? JoinerText.FormatError(exception) : exception switch
    {
        IncompleteMatroskaSeekException => LocalizationManager.Instance.String_Matroska_SeekFailed,
        MediaReadTimeoutException => LocalizationManager.Instance.String_MediaReadTimeout,
        _ => exception.Message
    };

    private static string DecodeFailureTitle(Exception exception) => exception is IncompleteMatroskaSeekException
        ? LocalizationManager.Instance.String_Preview_SeekFailedTitle : LocalizationManager.Instance.String_FailedToDecode;

    private static string FormatPreviewFailure(Exception exception) => exception switch
    {
        NotSupportedException => exception.Message,
        MediaReadTimeoutException => LocalizationManager.Instance.String_MediaReadTimeout,
        IncompleteMatroskaSeekException => LocalizationManager.Instance.String_Matroska_SeekFailed,
        ScrambledTsException => LocalizationManager.Instance.String_ScrambledTs,
        NoVideoStreamException => LocalizationManager.Instance.String_NoVideoStream,
        VideoDecoderUnavailableException decoder => string.Format(
            LocalizationManager.Instance.String_VideoDecoderUnavailable, decoder.CodecName),
        DiscScanException => DiscScanService.DescribeFailure(exception),
        DiscOpenException open => string.Format(
            LocalizationManager.Instance.String_Disc_OpenFailed, open.Message),
        _ => FFmpegNativeBootstrapper.BuildLoadFailureMessage(exception)
    };

    private async Task RunDecodeOperationAsync(Func<Task> action)
    {
        var instance = _videoInstance;
        // 等待暂停也属于本次操作，关闭或换源时必须等待它退出。
        if (activeDecodeOperations++ == 0)
            decodeIdleCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DecodingOpCount++;
        try
        {
            await PausePlaybackForNavigationAsync();
            if (!ReferenceEquals(instance, _videoInstance))
                return;
            await action();
        }
        finally
        {
            if (--activeDecodeOperations == 0)
            {
                var completion = decodeIdleCompletion;
                decodeIdleCompletion = null;
                completion?.TrySetResult();
            }
            DecodingOpCount = Math.Max(0, DecodingOpCount - 1);
        }
    }
    
    private async Task SeekFileCoreAsync(long pts)
    {
        await _videoInstance!.SeekFileAsync(pts);
    }

    private async Task ShowMessageAsync(string message, string title = "TSCutter", MessageBoxIcon icon = MessageBoxIcon.None)
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktopApp)
        {
            await MessageBox.ShowDialog(desktopApp.MainWindow!, message, title, MessageBoxButtons.Ok, icon);
        }
    }

    private async Task<bool> ShowConfirmAsync(string message, string title = "TSCutter")
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktopApp)
        {
            var result = await MessageBox.ShowDialog(desktopApp.MainWindow!, message, title, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            return result == MessageBoxResult.Yes;
        }
        return false;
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
            if (IsProjectFile(filePath))
            {
                await OpenProjectPathAsync(filePath);
                return;
            }
            await OpenVideoPathAsync(filePath);
        }
    }

    private string? CheckDropPath(DragEventArgs? e, bool requireExistingSource)
    {
        if (e is null || _isLoadingVideo)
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

    private static bool IsProjectFile(string? path) =>
        string.Equals(Path.GetExtension(path), ".tscut", StringComparison.OrdinalIgnoreCase);

    public void Close()
    {
        CancelJoinerDraft();
        // 结束条目编辑会还原编辑前的模式，恢复偏好须在其后。
        ResetProjectPreferences();
        clipPointCancellation?.Cancel();
        timestampCheckCancellation?.Cancel();
        StopPlaybackSession();
        ResetKeyFrameStrip();
        ResetTimelineSegments();
        ResetAudioDelayState();
        _previewSelectionCancellation?.Cancel();
        SetPreviewTrackChoices([], null);
        SetSubtitleTrackChoices([]);
        SetPlaybackTrackChoices([]);
        CancelClipEndScan();
        keyFrameOverviewWindow?.CloseWindow();
        keyFrameOverviewWindow = null;
        toneMappingRefreshPending = false;
        SetDisplayedVideoDynamicRange(VideoDynamicRange.Standard);
        Task scrubWorker;
        VideoInstance? videoInstance;
        lock (_scrubPreviewSync)
        {
            StopAcceptingScrubPreviewsCore();
            scrubWorker = _scrubPreviewWorker;
            videoInstance = _videoInstance;
            _videoInstance = null;
        }

        // 先释放界面持有的租约，原生解码器等待所有在途操作结束后再销毁。
        SetDecodedBitmap(null);
        DecodedGpuFrame?.Dispose();
        DecodedGpuFrame = null;
        DisposeClipThumbnails();
        var pendingPreview = Task.WhenAll(scrubWorker, toneMappingRefreshTask, playbackStopTask,
            decodeIdleCompletion?.Task ?? Task.CompletedTask);
        previewDisposalTask = videoInstance is not null
            ? DisposeVideoAfterScrubStopsAsync(pendingPreview, videoInstance) : pendingPreview;
        VideoPath = string.Empty;
        _discInput = null;
        _discTitleInfo = null;
        _discScanCancellation?.Cancel();
        _discScanCancellation = null;
    }

    private static async Task DisposeVideoAfterScrubStopsAsync(Task scrubWorker, VideoInstance videoInstance)
    {
        try
        {
            await scrubWorker.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // 操作自身负责错误提示；关闭时只记录失败，仍须完成原生资源释放。
            Console.WriteLine($"Preview operation ended while closing: {exception}");
        }
        finally
        {
            videoInstance.Dispose();
        }
    }

    private void UpdateDecodeMode()
    {
        if (_videoInstance is null)
            return;

        IsHardwareDecoding = _videoInstance.IsHardwareDecoding;
        OnPropertyChanged(nameof(CanToggleHardwareDecoding));
        ToggleHardwareDecodingCommand.NotifyCanExecuteChanged();
    }

    // 文件工具独立读取源文件，拖动预览时仍可使用；换源加载期间才需要禁用。
    public bool HasCurrentFile => !string.IsNullOrEmpty(VideoPath);
    public bool CanUseCurrentFile => HasCurrentFile && !_isLoadingVideo;
    public bool CanUseCurrentFileTools => CanUseCurrentFile && (_videoInstance is { CanBinaryClip: true } || _currentFileSupportsTsTools);
    public bool IsToolsOnly => HasCurrentFile && _previewFailure is not null;
    public string ToolsOnlyMessage => _previewFailure is null ? string.Empty :
        $"{LocalizationManager.Instance.String_ToolsOnly_Title}\n\n{FormatPreviewFailure(_previewFailure)}\n\n" +
        (_currentFileSupportsTsTools
            ? LocalizationManager.Instance.String_ToolsOnly_TsHint
            : LocalizationManager.Instance.String_ToolsOnly_MediaHint);

    public bool IsPreviewOnly => IsVideoInitialized && !CanEditVideo;

    private bool CanEditVideo => !_isLoadingVideo && !clipPointTransferActive && _videoInstance is { Inited: true, CanClip: true };
    private bool CanEditSelectedClip => CanEditVideo && HasSelectedClip;
    // 标记取已显示帧的快照，后台 seek 不影响可用状态；加载、边界扫描和无效帧仍需禁用。
    private bool CanMarkVideo => CanEditVideo && !_isResolvingClipEnd
        && (lastFrameFromPlayback || PositionInFile >= 0 || IsRemuxExport || UsesFrameAccurateCut) && CurrentPts != long.MinValue;
    private bool CanMarkSelectedClip => CanMarkVideo && HasSelectedClip;

    private void NotifyVideoCapabilityChanged()
    {
        SyncSizeUpperBound();
        NotifyPreviewTrackChoicesChanged();
        OnPropertyChanged(nameof(IsVideoInitialized));
        OnPropertyChanged(nameof(ShowRecentStartPage));
        OpenRecentItemCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsKeyFrameStripVisible));
        OnPropertyChanged(nameof(CanTogglePreviewOptions));
        OnPropertyChanged(nameof(CanToggleHardwareDecoding));
        OnPropertyChanged(nameof(CanToggleSdrToneMapping));
        // Avalonia 按钮只在 CanExecuteChanged 时重查可用性：加载/忙碌变化必须显式通知。
        OnPropertyChanged(nameof(CanTogglePlayback));
        OnPropertyChanged(nameof(CanPlaySelectedClip));
        TogglePlaybackCommand.NotifyCanExecuteChanged();
        PlaySelectedClipCommand.NotifyCanExecuteChanged();
        ToggleHardwareDecodingCommand.NotifyCanExecuteChanged();
        ToggleSdrToneMappingCommand.NotifyCanExecuteChanged();
        StartToneMappingRefresh();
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
        RemuxExportOptionsCommand.NotifyCanExecuteChanged();
        ConfigureDolbyECommand.NotifyCanExecuteChanged();
        ConfigureChannelMergeCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsRemuxExport));
        OnPropertyChanged(nameof(IsTsTrackExport));
        OnPropertyChanged(nameof(ShowsExportSettings));
        OnPropertyChanged(nameof(StatusInfoText));
        AddClipCommand.NotifyCanExecuteChanged();
        RemoveClipCommand.NotifyCanExecuteChanged();
        MarkClipStartCommand.NotifyCanExecuteChanged();
        MarkClipEndCommand.NotifyCanExecuteChanged();
        MarkClipStartShortcutCommand.NotifyCanExecuteChanged();
        MarkClipEndShortcutCommand.NotifyCanExecuteChanged();
        SaveVideoClickCommand.NotifyCanExecuteChanged();
        AddToQueueCommand.NotifyCanExecuteChanged();
        MergeSelectedClipsCommand.NotifyCanExecuteChanged();
        ExportAllCommand.NotifyCanExecuteChanged();
        ExportByNameCommand.NotifyCanExecuteChanged();
        SaveProjectCommand.NotifyCanExecuteChanged();
        SaveProjectAsCommand.NotifyCanExecuteChanged();
        NotifyCutModeChanged();
        // 打开、关闭视频或加载状态变化后，删除模式的导出可用性需要重新取值。
        ExportRemovingSelectedRangesCommand.NotifyCanExecuteChanged();
    }

    private void DisposeClipThumbnails()
    {
        foreach (var clip in Clips)
            clip.Dispose();
    }

    private bool HasSelectedClip => SelectedClip is not null;
    private bool CanExportAll => !IsEditingJoinerEntry && !IsRemoveMode && CanEditVideo && Clips.Count > 0;
    public bool IsVideoInitialized => _videoInstance is { Inited: true };
    
    private async Task SaveVideoAsync()
    {
        var clip = SelectedClip!;
        var video = _videoInstance;
        var exportRevision = _exportSettingsRevision;
        var extension = ClipExtension;
        var defaultName = CreateClipOutputName(clip);
        var dialogViewModel = _dialogService.CreateViewModel<OutputWindowViewModel>();
        dialogViewModel.SourceFilePath = clip.InFileInfo.FullName;
        dialogViewModel.StartPosition = clip.StartPosition;
        dialogViewModel.EndPosition = clip.EndPosition;
        dialogViewModel.ProgramId = SelectedOutputProgramId;
        dialogViewModel.RemuxSettings = CurrentRemuxSettings?.Snapshot();
        dialogViewModel.AudioDelayMs = EffectiveAudioDelayMs;
        dialogViewModel.AudioDelayProgramId = AudioDelayProgramId;
        dialogViewModel.AudioRebuild = CurrentAudioRebuildPlan;
        dialogViewModel.ExcludedPids = CurrentExcludedPids;
        dialogViewModel.RemuxContainer = TsExportContainer;
        if (UsesFrameAccurateCut)
        {
            (dialogViewModel.FrameAccurate, dialogViewModel.StartPts, dialogViewModel.EndPts) = CreateFrameAccurateTask(clip);
            dialogViewModel.ProgramId = null;
            dialogViewModel.RemuxSettings = null;
        }
        dialogViewModel.StartSeconds = clip.StartTime;
        dialogViewModel.EndSeconds = clip.EndPosition < 0 ? null : clip.EndTime;
        dialogViewModel.StartSignature = UsesFrameAccurateCut && dialogViewModel.StartPts != clip.StartPts ? null : clip.StartSignature;
        dialogViewModel.EndSignature = clip.EndPosition < 0 ? null : clip.EndSignature;
        bool ClipUnchanged() => _exportSettingsRevision == exportRevision && ReferenceEquals(_videoInstance, video) && ReferenceEquals(SelectedClip, clip) &&
            clip.StartPosition == dialogViewModel.StartPosition && clip.EndPosition == dialogViewModel.EndPosition &&
            clip.StartTime == dialogViewModel.StartSeconds &&
            (clip.EndPosition < 0 ? (double?)null : clip.EndTime) == dialogViewModel.EndSeconds;
        dialogViewModel.OutputPath = defaultName;
        if (!await ConfirmGradualRefreshExportAsync()) return;
        if (!await PrepareProgramTableExportAsync(dialogViewModel, [GetProgramTableClipLabel(clip)], ClipUnchanged)) return;
        if (!await PrepareTimestampNormalizationAsync(dialogViewModel, ClipUnchanged))
            return;

        var settings = new SaveFileDialogSettings
        {
            Title = LocalizationManager.Instance.String_SaveYourClip,
            SuggestedFileName = defaultName,
            Filters = new List<FileFilter>()
            {
                new(ExportFileFilterName, new[] { extension }),
                new(LocalizationManager.Instance.String_AllFiles, "*")
            },
            DefaultExtension = extension
        };
        var result = await _dialogService.ShowSaveFileAtExportFolderAsync(this, settings,
            Path.GetDirectoryName(clip.InFileInfo.FullName));
        if (result?.Path is null || !ClipUnchanged()) return;

        dialogViewModel.OutputPath = result.Path.LocalPath;
        if (!await ConfirmExportSpaceAsync(dialogViewModel, ClipUnchanged)) return;
        await _dialogService.ShowDialogAsync(this, dialogViewModel).ConfigureAwait(true);
        await ForgetMissingClipOutputsAsync([dialogViewModel.OutputPath]);
        // 片段在导出期间未被修改时才记录导出结果；结果窗口照常显示本次导出的文件。
        if (ClipUnchanged() && dialogViewModel.Exception is null && dialogViewModel.DialogResult == true &&
            File.Exists(dialogViewModel.OutputPath))
        {
            clip.MergedOutput = null;
            clip.OutputFileInfo = new FileInfo(dialogViewModel.OutputPath);
            clip.ExportStatus = ClipExportStatus.Done;
            clip.ExportCheck = BuildClipExportCheck(dialogViewModel.OutputPath, dialogViewModel.Outcomes);
        }
        await ShowExportResultAsync(dialogViewModel, dialogViewModel.OutputPath,
            FormatExportDuration((dialogViewModel.EndSeconds ?? DurationMax) - dialogViewModel.StartSeconds));
    }

    [RelayCommand(CanExecute = nameof(CanExportAll))]
    private async Task ExportAllAsync()
    {
        var outputDirectory = MediaFileAccess.Current.DefaultOutputDirectory ?? Path.GetDirectoryName(Clips[0].InFileInfo.FullName)!;
        var confirmMsg = string.Format(LocalizationManager.Instance.String_ExportAllConfirm, Clips.Count, outputDirectory);
        if (!await ShowConfirmAsync(confirmMsg)) return;

        var clips = Clips.ToArray();
        var video = _videoInstance;
        var exportRevision = _exportSettingsRevision;
        var tasks = new List<BatchTask>();
        var reservedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(VideoPath) };
        foreach (var clip in clips)
            tasks.Add(CreateSeparateExportTask(clip,
                ClipOutputNaming.UniquePath(outputDirectory, GenerateClipFileName(clip), reservedPaths)));

        var dialogViewModel = _dialogService.CreateViewModel<OutputWindowViewModel>();
        dialogViewModel.SetBatchTasks(tasks);
        bool SourcesUnchanged() => ReferenceEquals(_videoInstance, video) && _exportSettingsRevision == exportRevision &&
            Clips.SequenceEqual(clips) && clips.Select((clip, index) =>
                clip.StartPosition == tasks[index].StartPosition && clip.EndPosition == tasks[index].EndPosition &&
                clip.StartTime == tasks[index].StartSeconds &&
                (clip.EndPosition < 0 ? (double?)null : clip.EndTime) == tasks[index].EndSeconds).All(matches => matches);
        if (!await ConfirmGradualRefreshExportAsync()) return;
        if (!await PrepareProgramTableExportAsync(dialogViewModel, selectionUnchanged: SourcesUnchanged)) return;
        if (!await PrepareTimestampNormalizationAsync(dialogViewModel, SourcesUnchanged))
            return;
        if (!await ConfirmExportSpaceAsync(dialogViewModel, SourcesUnchanged)) return;
        await _dialogService.ShowDialogAsync(this, dialogViewModel).ConfigureAwait(true);

        var completedSet = dialogViewModel.CompletedTaskIndices.ToHashSet();
        await ForgetMissingClipOutputsAsync(tasks.Select(task => task.DestinationPath));
        // 片段已改动时不再回写状态，但导出结果仍然要告诉用户。
        if (!SourcesUnchanged())
        {
            await ShowBatchExportResultAsync(dialogViewModel);
            return;
        }
        var failedSet = dialogViewModel.FailedTaskIndices.ToHashSet();
        for (int i = 0; i < Clips.Count; i++)
        {
            if (completedSet.Contains(i))
            {
                MarkClipOutput(Clips[i], tasks[i].DestinationPath, dialogViewModel.Outcomes);
            }
            else if (failedSet.Contains(i))
            {
                Clips[i].ExportStatus = ClipExportStatus.Failed;
            }
            else if (Clips[i].ExportStatus == ClipExportStatus.Exporting)
            {
                Clips[i].ExportStatus = ClipExportStatus.Cancelled;
            }
        }
        await ShowBatchExportResultAsync(dialogViewModel);
    }

    /// <summary>按当前导出设置把单个片段导出到 <paramref name="destPath"/> 的批量任务。</summary>
    private BatchTask CreateSeparateExportTask(PickedClip clip, string destPath)
    {
        var task = new BatchTask(clip.InFileInfo.FullName, destPath, clip.StartPosition, clip.EndPosition, SelectedOutputProgramId,
            CurrentRemuxSettings?.Snapshot(), clip.StartTime, clip.EndPosition < 0 ? null : clip.EndTime,
            StartSignature: clip.StartSignature, EndSignature: clip.EndPosition < 0 ? null : clip.EndSignature,
            AudioDelayMs: EffectiveAudioDelayMs, AudioDelayProgramId: AudioDelayProgramId,
            AudioRebuild: CurrentAudioRebuildPlan, ExcludedPids: CurrentExcludedPids) { RemuxContainer = TsExportContainer };
        if (!UsesFrameAccurateCut)
            return task;
        var (settings, startPts, endPts) = CreateFrameAccurateTask(clip);
        // DVD 起点被钳到时间轴原点时不再是标记的画面，不按签名定位。
        return task with
        {
            ProgramId = null, RemuxSettings = null, FrameAccurate = settings, StartPts = startPts, EndPts = endPts,
            StartSignature = startPts == clip.StartPts ? task.StartSignature : null
        };
    }

    /// <summary>记录片段单独导出的结果文件。</summary>
    private static void MarkClipOutput(PickedClip clip, string outputPath, IReadOnlyList<ExportTaskOutcome> outcomes)
    {
        clip.ExportStatus = ClipExportStatus.Done;
        clip.MergedOutput = null;
        clip.OutputFileInfo = new FileInfo(outputPath);
        clip.ExportCheck = BuildClipExportCheck(outputPath, outcomes);
    }

    /// <summary>把导出结果表中的检测结论整理成片段上的轻量入口数据；找不到记录时返回 null。</summary>
    private static ClipExportCheck? BuildClipExportCheck(string outputPath, IReadOnlyList<ExportTaskOutcome> outcomes)
    {
        if (App.ExportRecordRegistry is not { } registry)
            return null;
        foreach (var outcome in outcomes)
        {
            if (!outcome.Success || outcome.RecordId is null ||
                !MediaFileUtil.PathsEqual(outcome.OutputPath, outputPath))
                continue;
            var record = registry.Find(outcome.RecordId.Value);
            if (record is null)
                return null;
            return new ClipExportCheck
            {
                RecordId = record.Id,
                CheckEnabled = record.CheckEnabled,
                CheckApplicable = record.CheckApplicable,
                CheckState = record.CheckState,
                Verdict = record.CheckVerdict,
                ErrorCount = record.ErrorCount,
                WarningCount = record.WarningCount,
            };
        }
        return null;
    }

    [RelayCommand]
    private void OpenExportResult(object? parameter)
    {
        if (parameter is not PickedClip clip || clip.ExportCheck is not { } check)
            return;
        ShowExportRecordsInternal(check.RecordId);
    }

    [RelayCommand]
    private void ShowExportRecords() => ShowExportRecordsInternal(null);

    private void ShowExportRecordsInternal(long? selectRecordId)
    {
        var viewModel = _dialogService.CreateViewModel<ExportRecordsWindowViewModel>();
        if (selectRecordId is { } id)
            viewModel.SelectRecord(id);
        _dialogService.Show(this, viewModel);
    }

    private string ClipExtension => CurrentRemuxSettings?.Container ?? TsExportContainer ?? _videoInstance?.ClipExtension ?? "ts";

    private async Task<string> GetClipExtensionAsync(string sourcePath)
    {
        if (PathsEqual(sourcePath, VideoPath))
            return ClipExtension;
        try
        {
            var queued = ExportQueue.LastOrDefault(item => PathsEqual(item.SourceFilePath, sourcePath));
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

    private string GenerateClipFileName(PickedClip clip)
    {
        return CreateClipOutputName(clip);
    }

    // ---- 导出队列 ----

    [RelayCommand(CanExecute = nameof(CanOutputSelectedClip))]
    private async Task AddToQueueAsync()
    {
        var clip = SelectedClip!;
        var extension = ClipExtension;
        var programId = SelectedOutputProgramId;
        var sourceDirectory = Path.GetDirectoryName(clip.InFileInfo.FullName)!;
        var generatedName = await GenerateQueueFileNameAsync(
            clip.InFileInfo.FullName, clip.StartTime, clip.EndTime,
            clip.Name, Math.Max(1, Clips.IndexOf(clip) + 1));
        var previousItem = ExportQueue.LastOrDefault();
        // 只有上一项确实偏离系统默认名称时，才把它当作用户的手工命名参照；如果用户
        // 始终沿用默认名称，则每个源文件继续独立生成文件名，仅记住输出目录。
        var suggestedName = OutputNameTemplate == ClipOutputNaming.DefaultTemplate && previousItem is not null &&
            previousItem.EndTimeSeconds >= 0 && !FileNamesEqual(
            previousItem.OutputFileName,
            string.IsNullOrEmpty(previousItem.GeneratedFileName)
                ? await GenerateQueueFileNameAsync(previousItem.SourceFilePath, previousItem.StartTimeSeconds,
                    previousItem.EndTimeSeconds,
                    previousItem.Name, previousItem.ClipIndex)
                : previousItem.GeneratedFileName)
            ? previousItem.OutputFileName
            : generatedName;
        if (!ReferenceEquals(SelectedClip, clip) || !CanEditSelectedClip) return;
        var previousExtension = Path.GetExtension(suggestedName);
        if (previousExtension.Equals(".ts", StringComparison.OrdinalIgnoreCase) ||
            previousExtension.Equals(".m2ts", StringComparison.OrdinalIgnoreCase) ||
            previousExtension.Equals(".mts", StringComparison.OrdinalIgnoreCase) ||
            RemuxContainers.IsValid(previousExtension.TrimStart('.').ToLowerInvariant()) ||
            previousExtension.Equals(".vob", StringComparison.OrdinalIgnoreCase))
            suggestedName = Path.ChangeExtension(suggestedName, extension);
        var settings = new SaveFileDialogSettings
        {
            Title = LocalizationManager.Instance.String_AddToQueue,
            SuggestedFileName = suggestedName,
            Filters = new List<FileFilter>()
            {
                new(ExportFileFilterName, new[] { extension }),
                new(LocalizationManager.Instance.String_AllFiles, "*")
            },
            DefaultExtension = extension
        };
        var result = await _dialogService.ShowSaveFileAtExportFolderAsync(this, settings, sourceDirectory);
        if (result?.Path is null) return;
        var outputPath = result.Path.LocalPath;
        var overwriteApproval = MediaFileAccess.Current.TryConsumeOverwrite(outputPath)
            ? new OverwriteApproval(outputPath) : null;
        if (!ReferenceEquals(SelectedClip, clip) || !CanEditSelectedClip) return;
        if (MediaFileUtil.ConflictsWithSource(outputPath, clip.InFileInfo.FullName) || ExportQueue.Any(item =>
                MediaFileUtil.ConflictsWithSource(outputPath, item.SourceFilePath) ||
                MediaFileUtil.ConflictsWithSource(item.OutputFilePath, clip.InFileInfo.FullName)))
        {
            await ShowMessageAsync(LocalizationManager.Instance.String_MergeClips_OutputMatchesSource,
                LocalizationManager.Instance.String_Error, MessageBoxIcon.Error);
            return;
        }
        if (ExportQueue.Any(item => PathsEqual(item.OutputFilePath, outputPath)))
        {
            await ShowMessageAsync(
                string.Format(
                    LocalizationManager.Instance.String_ExportQueue_DuplicateOutputPath,
                    outputPath),
                LocalizationManager.Instance.String_Error,
                MessageBoxIcon.Error);
            return;
        }

        (FrameAccurateExportSettings Settings, long StartPts, long? EndPts)? frameAccurate =
            UsesFrameAccurateCut ? CreateFrameAccurateTask(clip) : null;
        var item = new ExportQueueItem
        {
            FrameAccurate = frameAccurate?.Settings,
            StartPts = frameAccurate?.StartPts ?? 0,
            EndPts = frameAccurate?.EndPts,
            Name = clip.Name, Notes = clip.Notes, Color = clip.Color,
            ClipIndex = Math.Max(1, Clips.IndexOf(clip) + 1),
            GeneratedFileName = generatedName,
            QueueItemId = Interlocked.Increment(ref _queueIdCounter),
            SourceFilePath = clip.InFileInfo.FullName,
            ProgramId = frameAccurate is null ? programId : null,
            AudioDelayMs = EffectiveAudioDelayMs,
            AudioDelayProgramId = AudioDelayProgramId,
            AudioRebuild = CurrentAudioRebuildPlan,
            ExcludedPids = CurrentExcludedPids,
            TsExportContainer = TsExportContainer,
            RemuxSettings = frameAccurate is null ? CurrentRemuxSettings?.Snapshot() : null,
            OutputFilePath = outputPath,
            OverwriteApproval = overwriteApproval,
            StartPosition = clip.StartPosition,
            EndPosition = clip.EndPosition,
            StartSignature = clip.StartSignature,
            EndSignature = clip.EndPosition < 0 ? null : clip.EndSignature,
            SourceFileName = Path.GetFileName(clip.InFileInfo.FullName),
            StartTimeSeconds = clip.StartTime,
            EndTimeSeconds = clip.EndTime,
            EstimatedBytes = IsRemuxExport || frameAccurate is not null && !CanEstimateFrameAccurateSize ? 0 : Math.Max(0,
                (clip.EndPosition > 0 ? clip.EndPosition : clip.InFileInfo.Length)
                - clip.StartPosition),
            SizeIsApproximate = frameAccurate is not null && CanEstimateFrameAccurateSize,
            IsTsSource = IsTsTrackExport,
            IsStandardTsSource = IsStandardTsSource,
        };
        ExportQueue.Add(item);
    }

    [RelayCommand]
    private void RemoveFromQueue(object? item)
    {
        if (item is ExportQueueItem queueItem) ExportQueue.Remove(queueItem);
    }

    [RelayCommand(CanExecute = nameof(HasExportQueueItems))]
    private void ClearQueue() => ExportQueue.Clear();

    private bool HasExportQueueItems => ExportQueue.Count > 0;

    private async Task<string> GenerateQueueFileNameAsync(
        string sourceFilePath,
        double startTimeSeconds,
        double endTimeSeconds,
        string name,
        int index) => ClipOutputNaming.Generate(OutputNameTemplate, sourceFilePath, name, index,
            startTimeSeconds, endTimeSeconds, await GetClipExtensionAsync(sourceFilePath));

    private static bool FileNamesEqual(string left, string right) => string.Equals(
        left, right,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool PathsEqual(string left, string right) => MediaFileUtil.PathsEqual(left, right);

    [RelayCommand(CanExecute = nameof(HasExportQueueItems))]
    private async Task BatchExportQueueAsync()
    {
        if (ExportQueue.Count == 0) return;

        var confirmMsg = string.Format(
            LocalizationManager.Instance.String_BatchExportConfirm,
            ExportQueue.Count);
        if (!await ShowConfirmAsync(confirmMsg)) return;

        var submitted = ExportQueue.ToArray();
        var tasks = submitted.Select(item =>
            new BatchTask(item.SourceFilePath, item.OutputFilePath, item.StartPosition, item.EndPosition, item.ProgramId,
                item.RemuxSettings?.Snapshot(), item.StartTimeSeconds, item.EndPosition < 0 ? null : item.EndTimeSeconds,
                item.FrameAccurate?.Snapshot(), item.StartPts, item.EndPts, item.StartSignature, item.EndSignature,
                item.AudioDelayMs, item.AudioDelayProgramId, item.AudioRebuild?.Snapshot(), item.ExcludedPids)
            { OverwriteApproval = item.OverwriteApproval, RemuxContainer = item.TsExportContainer }
        ).ToList();

        var dialogViewModel = _dialogService.CreateViewModel<OutputWindowViewModel>();
        dialogViewModel.SetBatchTasks(tasks);
        if (!await PrepareProgramTableExportAsync(dialogViewModel,
                selectionUnchanged: () => ExportQueue.SequenceEqual(submitted))) return;
        if (!await PrepareTimestampNormalizationAsync(dialogViewModel, () => ExportQueue.SequenceEqual(submitted)))
            return;
        if (!await ConfirmExportSpaceAsync(dialogViewModel, () => ExportQueue.SequenceEqual(submitted))) return;
        await _dialogService.ShowDialogAsync(this, dialogViewModel).ConfigureAwait(true);

        await ApplyQueueExportResultsAsync(submitted, dialogViewModel);
        await ShowBatchExportResultAsync(dialogViewModel);
    }
    
    private void BuildThemeMenuItems()
    {
        ThemeMenuItems.Clear();
        // 配套方案以浅色配色为标识；多种配色的系列通过子菜单完整展示。
        foreach (var family in ThemeModel.AllThemes.GroupBy(theme => theme.Family))
        {
            var themes = family.ToArray();
            if (themes.Length == 1)
            {
                ThemeMenuItems.Add(CreateThemeMenuItem(themes[0], family.Key));
                continue;
            }

            var group = new MenuItem { Header = family.Key, ToggleType = MenuItemToggleType.CheckBox };
            foreach (var theme in themes)
                group.Items.Add(CreateThemeMenuItem(theme, theme.Name));
            ThemeMenuItems.Add(group);
        }

        var custom = new MenuItem { ToggleType = MenuItemToggleType.Radio };
        custom.Bind(MenuItem.HeaderProperty, new DynamicResourceExtension("String.Menu.CustomTheme"));
        custom.Click += async (_, _) =>
        {
            // 单选菜单在 Click 前可能已修改勾选；取消设置时也应保留当前方案的勾选。
            UpdateThemeMenuChecks();
            await ShowSettingsAsync(1);
        };
        ThemeMenuItems.Add(custom);
        UpdateThemeMenuChecks();
    }

    private MenuItem CreateThemeMenuItem(ThemeModel lightTheme, string header)
    {
        var menuItem = new MenuItem
        {
            Header = header,
            Tag = lightTheme,
            ToggleType = MenuItemToggleType.Radio
        };
        menuItem.Click += (_, _) => ApplyThemePreset(lightTheme, ThemeModel.GetPairedDarkTheme(lightTheme)!);
        return menuItem;
    }

    private void ApplyThemePreset(ThemeModel lightTheme, ThemeModel darkTheme)
    {
        // 同时保存该配色方案的明暗主题，保留用户当前的明暗模式。
        var config = _configService.CurrentConfig;
        config.ThemeName = lightTheme.Name;
        config.DarkThemeName = darkTheme.Name;
        var theme = config.ThemeVariantMode switch
        {
            ThemeVariantMode.Automatic when AppConfig.IsSystemDarkMode => darkTheme,
            ThemeVariantMode.Dark => darkTheme,
            _ => lightTheme
        };
        _configService.ApplyTheme(theme.Name);
        _configService.Save();
        UpdateThemeMenuChecks();
    }

    private void UpdateThemeMenuChecks()
    {
        var config = _configService.CurrentConfig;
        var matched = false;
        foreach (var menuItem in ThemeMenuItems)
        {
            if (menuItem.Items.Count > 0)
            {
                var children = menuItem.Items.OfType<MenuItem>().ToArray();
                foreach (var child in children)
                    child.IsChecked = MatchesPreset(child);
                menuItem.IsChecked = children.Any(child => child.IsChecked);
                matched |= menuItem.IsChecked;
            }
            else if (menuItem.Tag is ThemeModel)
            {
                menuItem.IsChecked = MatchesPreset(menuItem);
                matched |= menuItem.IsChecked;
            }
        }
        ThemeMenuItems[^1].IsChecked = !matched;

        bool MatchesPreset(MenuItem item) => item.Tag is ThemeModel light &&
            config.ThemeName == light.Name && config.DarkThemeName == ThemeModel.GetPairedDarkTheme(light)?.Name;
    }

    private sealed record EditorStateSnapshot(
        IReadOnlyList<ClipStateSnapshot> Clips,
        long? SelectedClipId,
        long? SelectionAnchorId,
        long ExportSettingsRevision,
        ClipCutMode? CutMode = null,
        ClipListMode? ClipMode = null)
    {
        /// <summary>整批操作移出列表的片段对象，保留到撤销或重做时连同缩略图恢复；记录被丢弃时释放。</summary>
        public List<PickedClip>? DetachedClips { get; set; }
    }

    private sealed record ClipStateSnapshot(
        long ClipId,
        string FilePath,
        double StartTime,
        long StartPts,
        long StartPosition,
        double EndTime,
        long EndPts,
        long EndPosition,
        bool IsSelected,
        bool HasStartThumbnail,
        bool HasEndThumbnail,
        string? OutputFilePath,
        MergedClipOutput? MergedOutput,
        ClipExportStatus ExportStatus,
        double ExportPercent,
        string Name,
        string Notes,
        string Color,
        bool RequiresFrameAccurate,
        long EndFramePosition,
        string? StartSignature,
        string? EndSignature,
        bool NeedsBoundaryReview)
    {
        public static ClipStateSnapshot Create(PickedClip clip) => new(
            clip.ClipID,
            clip.InFileInfo.FullName,
            clip.StartTime,
            clip.StartPts,
            clip.StartPosition,
            clip.EndTime,
            clip.EndPts,
            clip.EndPosition,
            clip.IsSelected,
            clip.HasStartThumbnail,
            clip.HasEndThumbnail,
            clip.OutputFileInfo?.FullName,
            clip.MergedOutput,
            clip.ExportStatus,
            clip.ExportPercent,
            clip.Name,
            clip.Notes,
            clip.Color,
            clip.RequiresFrameAccurate,
            clip.EndFramePosition,
            clip.StartSignature,
            clip.EndSignature,
            clip.NeedsBoundaryReview);
    }

    private readonly record struct HistoryThumbnailKey(
        long ClipId,
        bool IsStart,
        double Time,
        long Pts,
        long Position);

    private readonly record struct ClipAggregateRange(
        long StartPosition,
        long EndPosition,
        double StartTime,
        double EndTime);

    private readonly record struct ScrubPreviewRequest(
        long Generation,
        TimeSpan Time,
        PixelSize TargetSize);
}
