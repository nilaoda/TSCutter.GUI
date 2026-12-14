using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.Input;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Files;
using TSCutter.GUI.ViewModels.Editing;

namespace TSCutter.GUI.ViewModels;

public partial class MainWindowViewModel
{
    private JoinerEditDraft? _joinerEdit;
    public bool IsEditingJoinerEntry => _joinerEdit is not null;
    public string JoinerEditText => _joinerEdit is { Item: var item }
        ? string.Format(LocalizationManager.Instance.String_Joiner_EditingEntry, item.Number, item.SourceName)
        : "";

    public string JoinerEditHeading => _joinerEdit is { } draft
        ? string.Format(LocalizationManager.Instance.String_Joiner_EditHeading, draft.Item.Number)
        : "";
    public string JoinerEditSource => _joinerEdit?.Item.SourceName ?? "";

    private async Task<JoinerQueueItem?> EditJoinerEntryAsync(JoinerQueueItem item)
    {
        if (_isLoadingVideo || clipPointTransferActive || _addingBoundedSegmentClip || IsEditingJoinerEntry)
            return null;
        _dialogService.Activate(this);
        Task<JoinerQueueItem?> completion;
        try
        {
            var selection = item.PreviewSelection ?? (item.Entry.VideoPid is { } pid
                ? new PreviewStreamSelection(item.Entry.VideoStreamIndex ?? -1, pid, item.Entry.ProgramId) : null);
            if ((selection is null || !IsCurrentJoinerSource(item.SourcePath, selection)) &&
                !await OpenJoinerEditSourceAsync(item.SourcePath, selection))
                return null;

            var video = _videoInstance;
            await PausePlaybackForNavigationAsync();
            await CompleteScrubPreviewAsync();
            await (decodeIdleCompletion?.Task ?? Task.CompletedTask);
            if (_isLoadingVideo || clipPointTransferActive || _addingBoundedSegmentClip || video is null ||
                !ReferenceEquals(video, _videoInstance))
                return null;

            CancelClipEndScan();
            completion = BeginJoinerDraft(item);
            if (SelectedClip is { } first)
                await JumpToTimeAsync(first.StartPts != long.MinValue ? first.StartPts : video.SecondsToPts(first.StartTime));
        }
        catch
        {
            CancelJoinerDraft();
            throw;
        }
        return await completion;
    }

    private bool IsCurrentJoinerSource(string path, PreviewStreamSelection? selection) => IsVideoInitialized && _discInput is null &&
        PathsEqual(VideoPath, path) && MatchesJoinerTrack(selection, _videoInstance?.StreamSelection);

    private static bool MatchesJoinerTrack(PreviewStreamSelection? requested, PreviewStreamSelection? current) =>
        requested is null || current is not null && requested.StreamId == current.StreamId &&
        (requested.ProgramId is { } program ? program == current.ProgramId : requested.StreamIndex == current.StreamIndex);

    private async Task<bool> OpenJoinerEditSourceAsync(string path, PreviewStreamSelection? selection)
    {
        MediaFileAccess.Current.DemandReadable(path);
        using var cancellation = new CancellationTokenSource();
        _previewSelectionCancellation = cancellation;
        _isLoadingVideo = true;
        NotifyVideoCapabilityChanged();
        VideoInstance? candidate = null;
        DecodeResult? frame = null;
        try
        {
            candidate = new VideoInstance(path, preferHardwareDecodingForPreview, selection,
                () => EnableSdrToneMapping, retainPreviewFrame: true, probeHardwareDecoding: true)
            {
                HardwareDecodingDevice = _configService.CurrentConfig.HardwareDecodingDevice,
                IsMainPreview = true
            };
            await candidate.InitVideoAsync(cancellation.Token);
            frame = await candidate.DecodeNextFrameAsync(cancellationToken: cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (frame is null || !candidate.CanClip || !MatchesJoinerTrack(selection, candidate.StreamSelection))
                throw JoinerExportFailure.WithJoinerError(new InvalidDataException(path), JoinerExportError.VideoUnavailable, path);
            if (IsCurrentJoinerSource(path, candidate.StreamSelection))
                return true;

            // 换源前照常确认未保存的工程修改。即使尚未创建工程，清除已有片段前也要询问用户。
            if (HasUnsavedVideoChanges ? !await ConfirmProjectReplacementAsync(keepJoiner: true) :
                _projectPath is null && Clips.Count > 0 && !await ShowConfirmAsync(LocalizationManager.Instance.String_Joiner_SwitchWithClips))
                return false;
            cancellation.Token.ThrowIfCancellationRequested();
            var ready = candidate;
            var readyFrame = frame;
            candidate = null;
            frame = null;
            return await LoadVideoCoreAsync(ready, readyFrame, path, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            if (frame is not null)
                DisposePreviewResult(frame);
            candidate?.Dispose();
            if (ReferenceEquals(_previewSelectionCancellation, cancellation))
                _previewSelectionCancellation = null;
            _isLoadingVideo = false;
            NotifyVideoCapabilityChanged();
        }
    }

    // 编辑草稿时复用主窗口的列表和快捷键，暂存原片段、缩略图及撤销和重做记录，结束编辑时恢复。
    internal Task<JoinerQueueItem?> BeginJoinerDraft(JoinerQueueItem item)
    {
        if (IsEditingJoinerEntry)
            throw new InvalidOperationException();
        var mode = _joinerEntries.Precision == JoinerPrecision.FrameAccurate ? ClipCutMode.FrameAccurate : ClipCutMode.KeyFrame;
        var clips = item.Entry.Ranges.Select(range => new PickedClip
        {
            InFileInfo = new FileInfo(item.SourcePath), RequiresRemux = IsRemuxExport,
            RequiresFrameAccurate = mode == ClipCutMode.FrameAccurate,
            UsesFrameAccurateExport = mode == ClipCutMode.FrameAccurate,
            CanEstimateFrameAccurateSize = CanEstimateFrameAccurateSize,
            StartTime = range.Start.Time, StartPts = range.Start.Pts, StartPosition = Math.Max(0, range.Start.Position),
            EndTime = range.End?.Time ?? DurationMax, EndPts = range.End?.Pts ?? long.MinValue,
            EndPosition = range.End is { } end ? Math.Max(0, end.Position) : -1,
            EndFramePosition = range.End?.Position ?? -1,
            StartSignature = range.Start.Signature, EndSignature = range.End?.Signature, IsSelected = true
        }).ToArray();
        // 初始范围也从片段列表提取，避免把位置默认值或排序变化误判为用户修改。
        var draft = new JoinerEditDraft(item, CaptureJoinerRanges(clips, selectedOnly: false),
            Clips.ToArray(), SelectedClip, _clipSelectionAnchor, CutMode, ClipMode,
            _undoHistory.ToArray(), _redoHistory.ToArray(), new(_historyThumbnails), _historyThumbnailOrder.ToArray());
        _joinerEdit = draft;
        _undoHistory.Clear();
        _redoHistory.Clear();
        _historyThumbnails.Clear();
        _historyThumbnailOrder.Clear();
        Clips.Clear();
        ClipMode = ClipListMode.Keep;
        ApplyCutMode(mode);
        foreach (var clip in clips)
            Clips.Add(clip);
        SelectedClip = clips.FirstOrDefault();
        _clipSelectionAnchor = SelectedClip;
        NotifyJoinerDraftChanged();
        return draft.Completion.Task;
    }

    private bool CanApplyJoinerEdit => IsEditingJoinerEntry && Clips.Count > 0 && !IsDecoding &&
        !_isResolvingClipEnd && !_addingBoundedSegmentClip;

    [RelayCommand(CanExecute = nameof(CanApplyJoinerEdit))]
    private void ApplyJoinerEdit()
    {
        if (_joinerEdit is not { } draft || !CanApplyJoinerEdit)
            return;
        var index = _joinerEntries.IndexOf(draft.Item);
        JoinerQueueItem? replacement = null;
        if (index >= 0)
        {
            var ranges = CaptureJoinerRanges(Clips, selectedOnly: false);
            replacement = draft.Item;
            if (!draft.InitialRanges.SequenceEqual(ranges))
            {
                replacement = new JoinerQueueItem(draft.Item.Entry with { Ranges = ranges },
                    draft.Item.PreviewSelection, draft.Item.Info);
                _joinerEntries[index] = replacement;
            }
        }
        EndJoinerDraft(replacement);
    }

    [RelayCommand]
    private async Task CancelJoinerEditAsync()
    {
        if (await ConfirmDiscardJoinerEditAsync())
            CancelJoinerDraft();
    }

    private async Task<bool> ConfirmDiscardJoinerEditAsync()
    {
        if (_joinerEdit is not { } draft)
            return false;
        if (draft.InitialRanges.SequenceEqual(CaptureJoinerRanges(Clips, selectedOnly: false)))
            return true;
        return await ShowConfirmAsync(LocalizationManager.Instance.String_Joiner_DiscardEdit) &&
            ReferenceEquals(_joinerEdit, draft);
    }

    internal void CancelJoinerDraft() => EndJoinerDraft(null);

    private void EndJoinerDraft(JoinerQueueItem? replacement)
    {
        if (_joinerEdit is not { } draft)
            return;
        CancelClipEndScan();
        StopPlaybackSession();
        DisposeClipThumbnails();
        Clips.Clear();
        ClearHistory();
        _joinerEdit = null;
        ClipMode = draft.ListMode;
        ApplyCutMode(draft.CutMode);
        foreach (var clip in draft.Clips)
            Clips.Add(clip);
        SelectedClip = draft.Selected;
        _clipSelectionAnchor = draft.Anchor;
        foreach (var snapshot in draft.Undo.Reverse())
            _undoHistory.Push(snapshot);
        foreach (var snapshot in draft.Redo.Reverse())
            _redoHistory.Push(snapshot);
        foreach (var (key, bitmap) in draft.Thumbnails)
            _historyThumbnails.Add(key, bitmap);
        foreach (var key in draft.ThumbnailOrder)
            _historyThumbnailOrder.AddLast(key);
        NotifyJoinerDraftChanged();
        draft.Completion.TrySetResult(replacement);
    }

    private void NotifyJoinerDraftChanged()
    {
        OnPropertyChanged(nameof(IsEditingJoinerEntry));
        OnPropertyChanged(nameof(JoinerEditText));
        OnPropertyChanged(nameof(JoinerEditHeading));
        OnPropertyChanged(nameof(JoinerEditSource));
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(SaveClipCommand));
        OnPropertyChanged(nameof(SaveClipMenuText));
        SaveProjectCommand.NotifyCanExecuteChanged();
        SaveProjectAsCommand.NotifyCanExecuteChanged();
        NotifyHistoryChanged();
        NotifyClipSelectionChanged();
        NotifyVideoCapabilityChanged();
    }

    private sealed record JoinerEditDraft(JoinerQueueItem Item, KeptRange[] InitialRanges,
        PickedClip[] Clips, PickedClip? Selected, PickedClip? Anchor,
        ClipCutMode CutMode, ClipListMode ListMode, EditorStateSnapshot[] Undo, EditorStateSnapshot[] Redo,
        Dictionary<HistoryThumbnailKey, Bitmap> Thumbnails, HistoryThumbnailKey[] ThumbnailOrder)
    {
        public TaskCompletionSource<JoinerQueueItem?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
