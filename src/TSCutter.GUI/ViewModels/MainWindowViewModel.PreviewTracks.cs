using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Classic.CommonControls.Dialogs;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels.Preview;

namespace TSCutter.GUI.ViewModels;

public partial class MainWindowViewModel
{
    private bool _updatingPreviewSelection;
    private CancellationTokenSource? _previewSelectionCancellation;

    [ObservableProperty]
    private IReadOnlyList<PreviewProgramOption> _previewPrograms = [];

    [ObservableProperty]
    private IReadOnlyList<PreviewVideoTrackOption> _previewVideoTracks = [];

    [ObservableProperty]
    private PreviewProgramOption? _selectedPreviewProgram;

    [ObservableProperty]
    private PreviewVideoTrackOption? _selectedPreviewVideoTrack;

    [ObservableProperty]
    private bool _exportCurrentProgramOnly;

    public bool ShowPreviewTrackSelector => PreviewPrograms.Count > 1 || PreviewVideoTracks.Count > 1 ||
                                            Preview.Video?.ProgramCount > 1 || Subtitles.HasTracks || Playback.HasAudioTracks;
    // 只有一个可选项时不显示选择框：单节目不显示节目，节目内只有一条视频轨时不显示视频（状态栏已有视频信息）。
    public bool ShowPreviewProgramSelector => PreviewPrograms.Count > 1;
    public bool ShowPreviewVideoSelector => PreviewVideoTracks.Count > 1;
    public bool CanSelectPreviewProgram => CanSwitchPreviewTrack && PreviewPrograms.Count > 1;
    public bool CanSelectPreviewVideo => CanSwitchPreviewTrack && PreviewVideoTracks.Count > 1;
    // 整次拖动期间保持禁用，避免每次预览解码结束时短暂重新启用。
    public bool CanSwitchPreviewTrack => HasCurrentFile && !IsEditingJoinerEntry && !Preview.IsLoading && !Playback.IsTimelineScrubActive
                                         && !Preview.IsDecoding && !_isResolvingClipEnd;
    public bool CanChooseProgramExport => CanEditVideo && !IsEditingJoinerEntry && ShowProgramExportChoice;
    public bool ShowProgramExportChoice => Preview.Video is { CanBinaryClip: true, ProgramCount: > 1 } &&
                                          Preview.StreamSelection?.ProgramId is not null;
    public bool IsProgramExportFiltered => ExportCurrentProgramOnly && ShowProgramExportChoice;
    // 只导出当前节目或删去了轨道时，输出大小要导出后才能确定。
    public bool ShowRawClipSizeEstimate => !IsProgramExportFiltered && !Format.HasTrackSelection;
    public string FilteredClipSizeStr => LocalizationManager.Instance.String_SizePrefix
        + LocalizationManager.Instance.String_PreviewTrack_SizeAfterExport;
    private bool CanLoadVideo => !Preview.IsLoading && !clipPointTransferActive;
    private bool CanUsePreview => IsVideoInitialized && !Preview.IsLoading && !clipPointTransferActive;
    private int? SelectedOutputProgramId => ExportCurrentProgramOnly && CanChooseProgramExport
        ? Preview.StreamSelection?.ProgramId : null;

    partial void OnExportCurrentProgramOnlyChanged(bool value)
    {
        ExportSettings.Invalidate();
        // 用户切换时记住选择；按工程恢复或关闭视频后还原时不改动这一偏好。
        if (!_applyingProgramExport)
        {
            _configService.CurrentConfig.ExportCurrentProgramOnly = value;
            _configService.Save();
        }
        NotifyPreviewTrackChoicesChanged();
    }

    private bool _applyingProgramExport;

    private void ApplyExportCurrentProgramOnly(bool value)
    {
        _applyingProgramExport = true;
        try
        {
            ExportCurrentProgramOnly = value;
        }
        finally
        {
            _applyingProgramExport = false;
        }
    }

    partial void OnSelectedPreviewProgramChanged(PreviewProgramOption? value)
    {
        if (_updatingPreviewSelection)
            return;
        if (value is null)
        {
            SetPreviewTrackChoices(PreviewPrograms, Preview.StreamSelection);
            return;
        }
        _updatingPreviewSelection = true;
        PreviewVideoTracks = value.VideoTracks;
        SelectedPreviewVideoTrack = PreviewVideoTracks.FirstOrDefault();
        _updatingPreviewSelection = false;
        NotifyPreviewTrackChoicesChanged();
        _ = SwitchPreviewTrackAsync(SelectedPreviewVideoTrack);
    }

    partial void OnSelectedPreviewVideoTrackChanged(PreviewVideoTrackOption? value)
    {
        if (_updatingPreviewSelection)
            return;
        if (value is null)
            SetPreviewTrackChoices(PreviewPrograms, Preview.StreamSelection);
        else
            _ = SwitchPreviewTrackAsync(value);
    }

    private void SetPreviewTrackChoices(IReadOnlyList<PreviewProgramOption> programs,
        PreviewStreamSelection? selection)
    {
        _updatingPreviewSelection = true;
        try
        {
            Preview.StreamSelection = selection;
            PreviewPrograms = programs;
            SelectedPreviewProgram = programs.FirstOrDefault(program =>
                program.Id == selection?.ProgramId &&
                program.VideoTracks.Any(track => track.Selection.StreamIndex == selection?.StreamIndex));
            PreviewVideoTracks = SelectedPreviewProgram?.VideoTracks ?? [];
            SelectedPreviewVideoTrack = PreviewVideoTracks.FirstOrDefault(track =>
                track.Selection.StreamIndex == selection?.StreamIndex);
        }
        finally
        {
            _updatingPreviewSelection = false;
        }
        NotifyPreviewTrackChoicesChanged();
    }

    private void NotifyPreviewTrackChoicesChanged()
    {
        OnPropertyChanged(nameof(ShowPreviewTrackSelector));
        OnPropertyChanged(nameof(ShowPreviewProgramSelector));
        OnPropertyChanged(nameof(ShowPreviewVideoSelector));
        OnPropertyChanged(nameof(CanSwitchPreviewTrack));
        OnPropertyChanged(nameof(CanSelectPreviewProgram));
        OnPropertyChanged(nameof(CanSelectPreviewVideo));
        Subtitles.NotifyCanSelectChanged();
        Playback.NotifyCanSelectAudioChanged();
        OnPropertyChanged(nameof(CanChooseProgramExport));
        OnPropertyChanged(nameof(ShowProgramExportChoice));
        OnPropertyChanged(nameof(IsProgramExportFiltered));
        OnPropertyChanged(nameof(ShowRawClipSizeEstimate));
        OnPropertyChanged(nameof(FilteredClipSizeStr));
        OnPropertyChanged(nameof(SelectedClipEstimatedSizeStr));
        Format.RefreshScope();
        LoadVideoClickCommand.NotifyCanExecuteChanged();
        OpenDiscFolderCommand.NotifyCanExecuteChanged();
        Project.RefreshCommands();
    }

    private async Task SwitchPreviewTrackAsync(PreviewVideoTrackOption? choice)
    {
        if (choice is null || choice.Selection == Preview.StreamSelection)
            return;
        if (!CanSwitchPreviewTrack)
        {
            SetPreviewTrackChoices(PreviewPrograms, Preview.StreamSelection);
            return;
        }

        Preview.IsLoading = true;
        Preview.DecodingOpCount++;
        NotifyVideoCapabilityChanged();
        using var cancellation = new CancellationTokenSource();
        _previewSelectionCancellation = cancellation;
        VideoInstance? candidate = null;
        DecodeResult? frame = null;
        try
        {
            if (Clips.Count > 0 && !await MainWindowMessages.ConfirmAsync(
                    LocalizationManager.Instance.String_PreviewTrack_ClearClipsConfirm))
                return;
            cancellation.Token.ThrowIfCancellationRequested();
            Playback.Stop();
            CancelClipEndScan();
            await Preview.Scrub.CompleteAsync();
            candidate = Preview.CreateVideo(VideoPath, choice.Selection, Preview.Video?.Disc);
            await candidate.InitVideoAsync(cancellation.Token);
            var duration = candidate.GetVideoDurationInSeconds();
            if (Preview.CurrentTime > 0 && duration > 0)
                await candidate.SeekToTimeAsync(TimeSpan.FromSeconds(Math.Min(Preview.CurrentTime, duration)), cancellation.Token);
            frame = await candidate.DecodeNextFrameAsync(cancellationToken: cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();

            // 新轨道首帧成功后才释放旧预览、剪辑与历史；失败或取消保留原状态。
            var previous = Preview.Video;
            ClearVars();
            Preview.Video = candidate;
            Format.SetRemux(null);
            candidate = null;
            previous?.Dispose();
            VideoInfoText = Preview.Video.GetVideoInfoText();
            Preview.DurationMax = duration;
            Preview.TimelineViewport.Reset(duration, Preview.Video.EstimatedKeyFrameIntervalSeconds);
            SetPreviewTrackChoices(Preview.Video.PreviewPrograms, Preview.Video.StreamSelection);
            Subtitles.SetTracks(Preview.Video.PreviewSubtitleTracks);
            Playback.SetAudioTracks(Preview.Video.PreviewAudioTracks);
            Preview.ShowFrame(frame);
            Strip.Request(Preview.CurrentTime, immediate: true, currentPts: Preview.Frame.Pts);
            frame = null;
            Preview.UpdateDecodeMode();
            WeakReferenceMessenger.Default.Send(new FitMessage());
            DurationNotice.Check(Preview.Video, VideoPath);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Failed to switch preview track: {exception}");
            await MainWindowMessages.ShowAsync(PreviewFailureText.FormatOpen(exception),
                LocalizationManager.Instance.String_PreviewTrack_SwitchFailed, MessageBoxIcon.Error);
        }
        finally
        {
            if (frame is not null)
                VideoPreviewViewModel.DisposeResult(frame);
            candidate?.Dispose();
            if (ReferenceEquals(_previewSelectionCancellation, cancellation))
                _previewSelectionCancellation = null;
            Preview.IsLoading = false;
            Preview.DecodingOpCount = Math.Max(0, Preview.DecodingOpCount - 1);
            SetPreviewTrackChoices(PreviewPrograms, Preview.StreamSelection);
            NotifyVideoCapabilityChanged();
        }
    }
}
