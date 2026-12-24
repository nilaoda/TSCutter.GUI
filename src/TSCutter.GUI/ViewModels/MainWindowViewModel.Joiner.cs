using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels.Editing;

namespace TSCutter.GUI.ViewModels;

public partial class MainWindowViewModel
{
    private readonly JoinerQueue _joinerEntries = [];
    private JoinerWindowViewModel? _joinerWindow;
    private bool _addingBoundedSegmentClip;
    private IDisposable? _joinerFeedbackTimer;
    private string? _savedJoinerState;
    private bool _joinerSourcesRelocated;

    private bool HasUnsavedJoinerChanges => HasJoinerEntries && _joinerSourcesRelocated ||
        (_projectPath is not null || HasJoinerEntries) && _savedJoinerState != CaptureJoinerState();

    // 仅含合并队列的工程在清空队列后仍可保存；新建的空工作区不能保存。
    private bool CanSaveClearedJoiner => !IsVideoInitialized && ExportQueue.Count == 0 && !HasJoinerEntries &&
        (_recoveredUnsaved || _projectPath is not null && _savedJoinerState is not null);

    private string? CaptureJoinerState() => _joinerEntries.Capture() is { } joiner
        ? JsonSerializer.Serialize(joiner, AppJsonContext.Default.ProjectJoiner) : null;

    public int JoinerQueueCount => _joinerEntries.Count;
    public bool HasJoinerEntries => JoinerQueueCount > 0;
    public string JoinerQueueText
    {
        get
        {
            var text = string.Format(_joinerFeedbackTimer is null
                ? LocalizationManager.Instance.String_Joiner_QueueCount
                : LocalizationManager.Instance.String_Joiner_AddedToQueue, JoinerQueueCount);
            return _joinerEntries.EstimatedDuration is { } duration
                ? $"{text} · ≈ {JoinerQueueItem.FormatDuration(duration)}" : text;
        }
    }

    internal void StopJoinerUpdates()
    {
        _joinerFeedbackTimer?.Dispose();
        _joinerEntries.StopProbing();
    }

    private void OnJoinerEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasUnsavedProjectChanges));
        if (e.Action == NotifyCollectionChangedAction.Move)
            return;
        if (e.Action == NotifyCollectionChangedAction.Replace)
        {
            OnPropertyChanged(nameof(JoinerQueueText));
            return;
        }

        SaveProjectCommand.NotifyCanExecuteChanged();
        SaveProjectAsCommand.NotifyCanExecuteChanged();
        _joinerFeedbackTimer?.Dispose();
        _joinerFeedbackTimer = null;
        if (e.Action == NotifyCollectionChangedAction.Add)
        {
            _joinerFeedbackTimer = DispatcherTimer.RunOnce(() =>
            {
                _joinerFeedbackTimer = null;
                OnPropertyChanged(nameof(JoinerQueueText));
            }, TimeSpan.FromSeconds(3));
        }
        OnPropertyChanged(nameof(JoinerQueueCount));
        OnPropertyChanged(nameof(HasJoinerEntries));
        OnPropertyChanged(nameof(JoinerQueueText));
    }

    public string AddToJoinerMenuText => SelectedClipCount switch
    {
        0 => LocalizationManager.Instance.String_Joiner_AddToQueue,
        1 => LocalizationManager.Instance.String_Joiner_AddOneToQueue,
        var count => string.Format(LocalizationManager.Instance.String_Joiner_AddMultipleToQueue, count)
    };

    private bool CanAddToJoiner => CanEditVideo && !_joinerEntries.IsEditing && !IsEditingJoinerEntry && !IsRemoveMode && _discInput is null &&
                                   !_isResolvingClipEnd && !_addingBoundedSegmentClip && SelectedClipCount > 0;

    [RelayCommand(CanExecute = nameof(CanAddToJoiner))]
    private async Task AddToJoinerAsync()
    {
        if (!CanAddToJoiner || _videoInstance is not { } video)
            return;

        var selection = _activePreviewSelection ?? video.StreamSelection;
        // 每个 TS 条目只取一个节目。重新探测时流索引可能变化，因此按标记时的视频 PID 找回原轨道。
        var programId = video.CanBinaryClip ? selection?.ProgramId : null;
        var videoPid = video.CanBinaryClip ? selection?.StreamId ?? video.VideoPid : (int?)null;
        // TS 只记录取消勾选的 PID，不能据此认定用户明确选择了其他视频轨或数据轨。
        var entry = new JoinerEntry(VideoPath, CaptureJoinerRanges(Clips), programId,
            selection?.StreamIndex, CurrentRemuxSettings?.StreamIndices.ToArray(), SelectedExcludedPids, videoPid);

        var precision = UsesFrameAccurateCut ? JoinerPrecision.FrameAccurate : JoinerPrecision.KeyFrame;
        if (_joinerWindow?.PendingImports is { IsCompleted: false } imports)
        {
            var resetRevision = _joinerEntries.ResetRevision;
            await imports;
            if (resetRevision != _joinerEntries.ResetRevision || !CanAddToJoiner || !ReferenceEquals(video, _videoInstance))
                return;
        }
        var queueMode = _joinerEntries.Precision;
        if (HasJoinerEntries && precision != queueMode)
        {
            var strings = LocalizationManager.Instance;
            var message = queueMode == JoinerPrecision.KeyFrame
                ? strings.String_Joiner_ConfirmKeyFrameQueue : strings.String_Joiner_ConfirmSmartQueue;
            if (!await ShowConfirmAsync(message, strings.String_Joiner_Title))
                return;
            // 拼接窗口是非模态的，确认期间队列可能已清空或切换剪辑模式。
            if (!HasJoinerEntries || _joinerEntries.Precision != queueMode || !CanAddToJoiner || !ReferenceEquals(video, _videoInstance))
                return;
        }
        if (_joinerWindow?.PendingOutput is { } output && MediaFileUtil.ConflictsWithSource(output, entry.SourcePath))
        {
            await ShowMessageAsync(LocalizationManager.Instance.String_MergeClips_OutputMatchesSource,
                LocalizationManager.Instance.String_Joiner_Title);
            return;
        }
        _joinerEntries.Add(new JoinerQueueItem(entry, selection), precision);
    }

    internal static KeptRange[] CaptureJoinerRanges(IEnumerable<PickedClip> clips, bool selectedOnly = true) => clips
        .Where(clip => !selectedOnly || clip.IsSelected)
        .OrderBy(clip => clip.StartTime).ThenBy(clip => clip.StartPosition)
        .Select(clip =>
        {
            // 合并队列的出点记录所选帧的位置，而不是 TS 按字节剪辑时的结束位置。
            var start = new KeptBoundary(clip.StartTime, clip.StartPts,
                clip.StartPts == long.MinValue ? -1 : clip.StartPosition, clip.StartSignature);
            KeptBoundary? end = clip.EndPosition < 0 ? null : new(clip.EndTime, clip.EndPts, clip.EndFramePosition, clip.EndSignature);
            return new KeptRange(start, end);
        }).ToArray();

    private bool CanOpenJoiner => !_joinerEntries.IsEditing;

    [RelayCommand(CanExecute = nameof(CanOpenJoiner))]
    private void OpenJoiner()
    {
        if (_joinerWindow is { IsClosed: false } existing)
        {
            _dialogService.Activate(existing);
            return;
        }

        _joinerWindow = new JoinerWindowViewModel(_dialogService, _joinerEntries, EditJoinerEntryAsync);
        _dialogService.Show(null, _joinerWindow);
    }
}
