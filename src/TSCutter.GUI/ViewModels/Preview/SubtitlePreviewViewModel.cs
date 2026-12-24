using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Classic.CommonControls.Dialogs;
using CommunityToolkit.Mvvm.ComponentModel;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Services.Preview;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.ViewModels.Preview;

/// <summary>预览画面上的字幕：选择字幕轨并随当前画面渲染。</summary>
public sealed partial class SubtitlePreviewViewModel : ObservableObject
{
    private readonly VideoPreviewViewModel preview;
    private readonly IPreviewHost host;

    internal SubtitlePreviewViewModel(VideoPreviewViewModel preview, IPreviewHost host)
    {
        this.preview = preview;
        this.host = host;
    }

    private SubtitlePreviewService? activeService;
    private CancellationTokenSource? loadCancellation, renderCancellation;
    private bool updatingSelection;
    private SubtitleOverlay? currentOverlay;

    [ObservableProperty]
    private IReadOnlyList<PreviewSubtitleTrackOption> _tracks = [];
    [ObservableProperty]
    private PreviewSubtitleTrackOption? _selectedTrack;
    [ObservableProperty]
    private bool _isLoading;

    public SubtitleOverlay? Overlay => currentOverlay;
    public bool HasTracks => Tracks.Count > 1;
    public bool CanSelect => preview.IsInitialized && !preview.IsLoading;

    internal void SetTracks(IReadOnlyList<PreviewSubtitleTrackOption> tracks)
    {
        Stop();
        updatingSelection = true;
        try
        {
            Tracks = tracks.Count == 0 ? [] : new[] { new PreviewSubtitleTrackOption(null, "") }.Concat(tracks).ToArray();
            SelectedTrack = Tracks.FirstOrDefault();
        }
        finally { updatingSelection = false; }
        OnPropertyChanged(nameof(HasTracks));
        OnPropertyChanged(nameof(CanSelect));
    }

    partial void OnSelectedTrackChanged(PreviewSubtitleTrackOption? value)
    {
        if (!updatingSelection) _ = SwitchTrackAsync(value);
    }

    private async Task SwitchTrackAsync(PreviewSubtitleTrackOption? choice)
    {
        preview.Playback.Stop();
        Stop();
        if (choice?.Selection is not { } selection || preview.Video is not { Inited: true } video) return;
        using var cancellation = new CancellationTokenSource();
        loadCancellation = cancellation;
        IsLoading = true;
        SubtitlePreviewService? candidate = null;
        try
        {
            var path = host.VideoPath;
            var origin = video.TimelineOriginSeconds;
            var duration = preview.DurationMax;
            var codedSize = video.CodedVideoSize;
            var syncOffset = video.TsSyncOffset;
            var displayedSeconds = preview.Frame.Time;
            var disc = video.Disc;
            candidate = await Task.Run(() => SubtitlePreviewService.Load(path, selection, codedSize, origin,
                duration, syncOffset, cancellation.Token, displayedSeconds, disc), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(video, preview.Video)) return;
            activeService = candidate;
            candidate = null;
            await RefreshAsync();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!cancellation.IsCancellationRequested && ReferenceEquals(video, preview.Video))
            {
                SelectedTrack = Tracks.FirstOrDefault();
                await MainWindowMessages.ShowAsync(FFmpegNativeBootstrapper.BuildLoadFailureMessage(exception),
                    LocalizationManager.Instance.String_SubtitlePreview_Failed, MessageBoxIcon.Error);
            }
        }
        finally
        {
            candidate?.Dispose();
            if (ReferenceEquals(loadCancellation, cancellation))
            {
                loadCancellation = null;
                IsLoading = false;
            }
        }
    }

    internal async Task RefreshAsync()
    {
        if (preview.Playback.IsActive && renderCancellation is not null)
            return;
        renderCancellation?.Cancel();
        if (activeService is not { } service)
        {
            SetOverlay(null);
            return;
        }
        using var cancellation = new CancellationTokenSource();
        renderCancellation = cancellation;
        SubtitleOverlay? overlay = null;
        try
        {
            var time = preview.Frame.Time;
            var size = preview.FrameSourceSize;
            var continuousPlayback = preview.Playback.IsActive;
            overlay = await Task.Run(() => service.Render(time, size, cancellation.Token, continuousPlayback), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(service, activeService)) return;
            SetOverlay(overlay);
            overlay = null;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (!ReferenceEquals(service, activeService)) { }
        catch (Exception exception)
        {
            if (!cancellation.IsCancellationRequested && ReferenceEquals(service, activeService))
            {
                SelectedTrack = Tracks.FirstOrDefault();
                await MainWindowMessages.ShowAsync(FFmpegNativeBootstrapper.BuildLoadFailureMessage(exception),
                    LocalizationManager.Instance.String_SubtitlePreview_Failed, MessageBoxIcon.Error);
            }
        }
        finally
        {
            overlay?.Dispose();
            if (ReferenceEquals(renderCancellation, cancellation)) renderCancellation = null;
        }
    }

    private void SetOverlay(SubtitleOverlay? overlay)
    {
        var previous = currentOverlay;
        currentOverlay = overlay;
        OnPropertyChanged(nameof(Overlay));
        // 旧图与视频位图一样延迟到本次界面更新后释放，避免绘制持有已释放的图像。
        if (previous is not null) Dispatcher.UIThread.Post(previous.Dispose, DispatcherPriority.Background);
    }

    internal void NotifyCanSelectChanged() => OnPropertyChanged(nameof(CanSelect));

    internal void RefreshLocalizedText()
    {
        foreach (var track in Tracks)
            track.RefreshLocalizedText();
    }

    private void Stop()
    {
        loadCancellation?.Cancel();
        renderCancellation?.Cancel();
        loadCancellation = renderCancellation = null;
        IsLoading = false;
        var previous = activeService;
        activeService = null;
        SetOverlay(null);
        // 关闭或换轨不等待后台渲染；服务内部锁保证最后一次渲染结束后才释放原生资源。
        if (previous is not null) _ = Task.Run(previous.Dispose);
    }
}
