using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Files;
using TSCutter.GUI.ViewModels.Editing;
using TSCutter.GUI.ViewModels.Preview;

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
        if (Preview.IsLoading || clipPointTransferActive || _addingBoundedSegmentClip || IsEditingJoinerEntry)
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

            var video = Preview.Video;
            await Playback.PauseForNavigationAsync();
            await Preview.Scrub.CompleteAsync();
            await Preview.DecodeIdle;
            if (Preview.IsLoading || clipPointTransferActive || _addingBoundedSegmentClip || video is null ||
                !ReferenceEquals(video, Preview.Video))
                return null;

            CancelClipEndScan();
            completion = BeginJoinerDraft(item);
            if (SelectedClip is { } first)
                await Preview.JumpToTimeAsync(first.StartPts != long.MinValue ? first.StartPts : video.SecondsToPts(first.StartTime));
        }
        catch
        {
            CancelJoinerDraft();
            throw;
        }
        return await completion;
    }

    private bool IsCurrentJoinerSource(string path, PreviewStreamSelection? selection) => IsVideoInitialized && _discInput is null &&
        PathsEqual(VideoPath, path) && MatchesJoinerTrack(selection, Preview.Video?.StreamSelection);

    private static bool MatchesJoinerTrack(PreviewStreamSelection? requested, PreviewStreamSelection? current) =>
        requested is null || current is not null && requested.StreamId == current.StreamId &&
        (requested.ProgramId is { } program ? program == current.ProgramId : requested.StreamIndex == current.StreamIndex);

    private async Task<bool> OpenJoinerEditSourceAsync(string path, PreviewStreamSelection? selection)
    {
        MediaFileAccess.Current.DemandReadable(path);
        using var cancellation = new CancellationTokenSource();
        _previewSelectionCancellation = cancellation;
        Preview.IsLoading = true;
        NotifyVideoCapabilityChanged();
        VideoInstance? candidate = null;
        DecodeResult? frame = null;
        try
        {
            candidate = Preview.CreateVideo(path, selection);
            await candidate.InitVideoAsync(cancellation.Token);
            frame = await candidate.DecodeNextFrameAsync(cancellationToken: cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (frame is null || !candidate.CanClip || !MatchesJoinerTrack(selection, candidate.StreamSelection))
                throw JoinerExportFailure.WithJoinerError(new InvalidDataException(path), JoinerExportError.VideoUnavailable, path);
            if (IsCurrentJoinerSource(path, candidate.StreamSelection))
                return true;

            // 换源前照常确认未保存的工程修改。即使尚未创建工程，清除已有片段前也要询问用户。
            if (Project.HasUnsavedVideoChanges ? !await Project.ConfirmReplacementAsync(keepJoiner: true) :
                Project.FilePath is null && Clips.Count > 0 && !await MainWindowMessages.ConfirmAsync(LocalizationManager.Instance.String_Joiner_SwitchWithClips))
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
                VideoPreviewViewModel.DisposeResult(frame);
            candidate?.Dispose();
            if (ReferenceEquals(_previewSelectionCancellation, cancellation))
                _previewSelectionCancellation = null;
            Preview.IsLoading = false;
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
            InFileInfo = new FileInfo(item.SourcePath), RequiresRemux = Format.IsRemux,
            RequiresFrameAccurate = mode == ClipCutMode.FrameAccurate,
            UsesFrameAccurateExport = mode == ClipCutMode.FrameAccurate,
            CanEstimateFrameAccurateSize = CutMode.CanEstimateSize,
            StartTime = range.Start.Time, StartPts = range.Start.Pts, StartPosition = Math.Max(0, range.Start.Position),
            EndTime = range.End?.Time ?? Preview.DurationMax, EndPts = range.End?.Pts ?? long.MinValue,
            EndPosition = range.End is { } end ? Math.Max(0, end.Position) : -1,
            EndFramePosition = range.End?.Position ?? -1,
            StartSignature = range.Start.Signature, EndSignature = range.End?.Signature, IsSelected = true
        }).ToArray();
        // 初始范围也从片段列表提取，避免把位置默认值或排序变化误判为用户修改。
        var draft = new JoinerEditDraft(item, CaptureJoinerRanges(clips, selectedOnly: false),
            Clips.ToArray(), SelectedClip, _clipSelectionAnchor, CutMode.Mode, ClipMode,
            history.Suspend());
        _joinerEdit = draft;
        Clips.Clear();
        ClipMode = ClipListMode.Keep;
        CutMode.Apply(mode);
        foreach (var clip in clips)
            Clips.Add(clip);
        SelectedClip = clips.FirstOrDefault();
        _clipSelectionAnchor = SelectedClip;
        NotifyJoinerDraftChanged();
        return draft.Completion.Task;
    }

    private bool CanApplyJoinerEdit => IsEditingJoinerEntry && Clips.Count > 0 && !Preview.IsDecoding &&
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
        return await MainWindowMessages.ConfirmAsync(LocalizationManager.Instance.String_Joiner_DiscardEdit) &&
            ReferenceEquals(_joinerEdit, draft);
    }

    internal void CancelJoinerDraft() => EndJoinerDraft(null);

    private void EndJoinerDraft(JoinerQueueItem? replacement)
    {
        if (_joinerEdit is not { } draft)
            return;
        CancelClipEndScan();
        Playback.Stop();
        DisposeClipThumbnails();
        Clips.Clear();
        ClearHistory();
        _joinerEdit = null;
        ClipMode = draft.ListMode;
        CutMode.Apply(draft.CutMode);
        foreach (var clip in draft.Clips)
            Clips.Add(clip);
        SelectedClip = draft.Selected;
        _clipSelectionAnchor = draft.Anchor;
        history.Resume(draft.History);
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
        Project.RefreshCommands();
        NotifyHistoryChanged();
        NotifyClipSelectionChanged();
        NotifyVideoCapabilityChanged();
    }

    private sealed record JoinerEditDraft(JoinerQueueItem Item, KeptRange[] InitialRanges,
        PickedClip[] Clips, PickedClip? Selected, PickedClip? Anchor,
        ClipCutMode CutMode, ClipListMode ListMode, EditorHistory.Suspended History)
    {
        public TaskCompletionSource<JoinerQueueItem?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
