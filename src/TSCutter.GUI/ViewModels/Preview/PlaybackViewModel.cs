using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Player;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Web;

namespace TSCutter.GUI.ViewModels.Preview;

/// <summary>
/// 预览区的播放：会话的建立与停止、暂停与恢复、音轨与音量，以及呈现回调到界面状态的转换。
/// 播放引擎细节（线程、队列、时钟）都在 Player 目录，这里只做窄接口调用。
/// </summary>
public sealed partial class PlaybackViewModel : ObservableObject
{
    private readonly VideoPreviewViewModel preview;
    private readonly IPreviewHost host;
    private readonly IConfigurationService configService;

    internal PlaybackViewModel(VideoPreviewViewModel preview, IPreviewHost host, IConfigurationService configService)
    {
        this.preview = preview;
        this.host = host;
        this.configService = configService;
    }

    private PlaybackSession? activeSession;

    /// <summary>正在播放或暂停保留的会话。</summary>
    internal PlaybackSession? Session => activeSession;

    private bool updatingTracks;
    private IDisposable? performanceTimer;
    private PlaybackPerformance? performance;

    public string FpsText => performance is { } value ? $"{value.PlaybackFps:0.0##} FPS" : "— FPS";
    public bool IsSmooth => performance?.Fluency == PlaybackFluency.Smooth;
    public bool IsLimited => performance?.Fluency == PlaybackFluency.Limited;
    public bool IsSlow => performance?.Fluency == PlaybackFluency.Slow;

    private void SetPerformance(PlaybackPerformance? value)
    {
        if (performance == value)
            return;
        performance = value;
        OnPropertyChanged(nameof(FpsText));
        OnPropertyChanged(nameof(IsSmooth));
        OnPropertyChanged(nameof(IsLimited));
        OnPropertyChanged(nameof(IsSlow));
    }

    [ObservableProperty]
    public partial IReadOnlyList<PreviewAudioTrackOption> AudioTracks { get; set; } = [];
    [ObservableProperty]
    public partial PreviewAudioTrackOption? SelectedAudioTrack { get; set; }
    public bool HasAudioTracks => AudioTracks.Count > 0;
    // 音轨只影响独立播放会话，不随视频逐帧解码反复禁用。
    public bool CanSelectAudio => AudioTracks.Count > 0 && preview.IsInitialized && !preview.IsLoading;

    internal void SetAudioTracks(IReadOnlyList<PreviewAudioTrackOption> tracks)
    {
        updatingTracks = true;
        try
        {
            AudioTracks = tracks;
            SelectedAudioTrack = tracks.FirstOrDefault(track => track.CanDecode) ?? tracks.FirstOrDefault();
            audioStatus = PlaybackAudioStatus.Normal;
            OnPropertyChanged(nameof(AudioStatusText));
            OnPropertyChanged(nameof(HasAudioProblem));
            OnPropertyChanged(nameof(HasAudioTracks));
            OnPropertyChanged(nameof(CanSelectAudio));
        }
        finally { updatingTracks = false; }
        host.ExportSettings.ResetTracks();
        preview.Strip.UpdateWaveformSource();
    }

    partial void OnSelectedAudioTrackChanged(PreviewAudioTrackOption? oldValue, PreviewAudioTrackOption? newValue)
    {
        if (updatingTracks)
            return;
        if (newValue is { CanDecode: false } || newValue is null && HasAudioTracks)
        {
            updatingTracks = true;
            try
            {
                SelectedAudioTrack = oldValue is { CanDecode: true }
                    ? oldValue : AudioTracks.FirstOrDefault(track => track.CanDecode) ?? AudioTracks.FirstOrDefault();
            }
            finally { updatingTracks = false; }
            return;
        }
        RestartAudio();
    }

    /// <summary>预览音轨改变后：更新波形，正在播放时从当前位置以新音轨重新开始。</summary>
    private void RestartAudio()
    {
        preview.Strip.UpdateWaveformSource();
        var resume = IsActive;
        var range = activeSession?.Range ?? default;
        Stop();
        if (resume)
            _ = RestartAsync(range);
    }

    /// <summary>从当前位置重新开始播放：预览成片时继续播放成片，否则播到 <paramref name="previous"/> 的终点。</summary>
    private Task RestartAsync(PlaybackRange previous) => preview.ResultPreview.IsActive
        ? preview.ResultPreview.PlayAsync(replay: false) : StartAsync(previous with { Start = preview.CurrentTime });

    private bool isStarting;
    private IDisposable? loadingDelay;
    [ObservableProperty]
    public partial bool ShowLoading { get; set; }
    /// <summary>启动请求代次：<see cref="Stop"/> 递增，晚到的会话据此自我丢弃。</summary>
    private long startGeneration;
    private readonly Stopwatch subtitleThrottle = Stopwatch.StartNew();
    private bool isTimelineScrubActive;
    private bool resumeAfterScrub;

    // 释放暂停的会话后，从原处继续播放时仍止于原来的终点。
    private PlaybackRange? releasedRange;

    private bool isSuspending, isNavigating;

    /// <summary>正在进行的暂停；没有时已完成。</summary>
    internal Task PauseTask { get; set; } = Task.CompletedTask;

    /// <summary>正在起播或播放；暂停保留的会话不占用导航和标记操作。</summary>
    public bool IsActive => isStarting || !isSuspending && !isNavigating
        && activeSession is { State: PlaybackState.Playing or PlaybackState.Starting };

    public bool IsPlaying => !isSuspending && !isNavigating
        && activeSession is { State: PlaybackState.Playing };

    public bool IsStarting => !isAdvancing && IsPending;

    // 预览成片越过接缝时也在起播，但界面保持播放中的样子。
    private bool IsPending => isStarting || !isSuspending && !isNavigating
        && activeSession is { State: PlaybackState.Starting };

    public bool CanToggle => preview.IsInitialized && !preview.IsLoading
        && (IsActive || !preview.IsDecoding && !isTimelineScrubActive);

    [RelayCommand(CanExecute = nameof(CanToggle), AllowConcurrentExecutions = true)]
    private async Task ToggleAsync()
    {
        if (IsActive)
        {
            if (isStarting || activeSession?.State == PlaybackState.Starting)
                Stop();
            else
            {
                Pause(navigation: false);
                await PauseTask;
            }
            return;
        }
        if (preview.ResultPreview.IsActive)
        {
            await preview.ResultPreview.PlayAsync();
            return;
        }
        var range = PausedRange is { End: { } boundary } paused && preview.CurrentTime <= boundary ? paused : default;
        await StartAsync(range with { Start = preview.CurrentTime });
    }

    // 暂停时的播放区间；预览成片时的区间只是其中一小段，退出预览后不沿用。
    private PlaybackRange? PausedRange => PausedInResult || preview.ResultPreview.IsActive ? null
        : activeSession is { State: PlaybackState.Paused } session ? session.Range : releasedRange;

    /// <summary>
    /// 打开系统文件对话框之前停止播放，并等待声音设备和解码器释放，包括预览成片时为下一段提前准备的那一套，
    /// 使对话框打开时与没有播放过一样。当前画面、位置和成片预览保持不变，之后可继续播放。
    /// </summary>
    public async Task ReleaseForPickerAsync()
    {
        // 网页端的文件对话框在页面中显示，不受影响。
        if (WebUiSession.Current is not null)
            return;
        if (activeSession is not null || isStarting || Upcoming is not null)
        {
            await PauseForNavigationAsync();
            var range = PausedRange;
            Stop();
            releasedRange = range;
        }
        // 设备迟迟不退出时也要能打开对话框。
        if (!StopTask.IsCompleted)
            await Task.WhenAny(StopTask, Task.Delay(TimeSpan.FromSeconds(2)));
    }

    private void StopPerformance()
    {
        performanceTimer?.Dispose();
        performanceTimer = null;
        SetPerformance(null);
    }

    internal void Pause(bool navigation = true)
    {
        if (isStarting || activeSession?.State == PlaybackState.Starting)
        {
            Stop();
            return;
        }
        if (activeSession is not { } session)
            return;
        isNavigating |= navigation;
        if (!isSuspending && session.State == PlaybackState.Playing)
        {
            isSuspending = true;
            PauseTask = PauseCoreAsync(session);
        }
        StopPerformance();
        NotifyStateChanged();
    }

    private async Task PauseCoreAsync(PlaybackSession owner)
    {
        try { await owner.PauseAsync(); }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            if (ReferenceEquals(activeSession, owner))
                OnFailed(owner, exception);
        }
        finally
        {
            if (ReferenceEquals(activeSession, owner))
            {
                isSuspending = false;
                NotifyStateChanged();
            }
        }
    }

    internal async Task PauseForNavigationAsync()
    {
        Pause();
        await PauseTask;
    }

    public bool CanPlayClip => CanToggle && !preview.ResultPreview.IsActive
        && host.SelectedClip is { } clip && clip.EndTime > clip.StartTime;

    /// <summary>播放当前选中片段：使用片段实际保存的边界，到终点自动暂停（结束状态保留画面）。</summary>
    [RelayCommand(CanExecute = nameof(CanPlayClip))]
    private async Task PlayClipAsync()
    {
        if (host.SelectedClip is not { } clip || !CanToggle)
            return;
        await PauseForNavigationAsync();
        // 现有语义：EndTime 即用户所选截止关键帧的显示时间，播放包含该帧。
        await StartAsync(new(clip.StartTime, clip.EndTime));
    }

    /// <summary>时间轴拖动开始：记录播放状态并暂停输出，保留会话供跳转后复用。</summary>
    public void BeginTimelineScrub()
    {
        if (!isTimelineScrubActive)
        {
            isTimelineScrubActive = true;
            resumeAfterScrub = IsActive;
            host.NotifyPreviewTrackChoicesChanged();
        }
        Pause();
    }

    /// <summary>时间轴拖动结束：只有原先正在播放才从新位置恢复。</summary>
    public void EndTimelineScrub()
    {
        if (!isTimelineScrubActive)
            return;
        isTimelineScrubActive = false;
        host.NotifyPreviewTrackChoicesChanged();
        NotifyStateChanged();
        if (!resumeAfterScrub || !CanToggle)
        {
            resumeAfterScrub = false;
            return;
        }
        resumeAfterScrub = false;
        _ = RestartAsync(default);
    }

    public bool IsTimelineScrubActive => isTimelineScrubActive;

    /// <summary>关闭或更换视频时停止播放，并放弃未结束的时间轴拖动。</summary>
    internal void Reset()
    {
        Stop();
        isTimelineScrubActive = false;
        resumeAfterScrub = false;
    }

    /// <summary>视频、加载或解码状态变化后，播放按钮的可用性重新取值。</summary>
    internal void RefreshAvailability()
    {
        OnPropertyChanged(nameof(CanToggle));
        OnPropertyChanged(nameof(CanPlayClip));
        ToggleCommand.NotifyCanExecuteChanged();
        PlayClipCommand.NotifyCanExecuteChanged();
    }

    internal void NotifyCanSelectAudioChanged() => OnPropertyChanged(nameof(CanSelectAudio));

    internal void RefreshLocalizedText()
    {
        foreach (var track in AudioTracks)
            track.RefreshLocalizedText();
        OnPropertyChanged(nameof(ButtonToolTip));
        OnPropertyChanged(nameof(MuteToolTip));
        OnPropertyChanged(nameof(AudioStatusText));
    }

    internal void NotifyStateChanged()
    {
        if (!IsPending)
        {
            loadingDelay?.Dispose();
            loadingDelay = null;
            ShowLoading = false;
        }
        var wasSuspended = preview.Strip.KeyFrames.IsSuspended;
        preview.Strip.KeyFrames.SetSuspended(IsActive);
        if (wasSuspended && !IsActive)
            preview.Strip.Request(preview.CurrentTime, currentPts: preview.Frame.Pts);
        OnPropertyChanged(nameof(CanToggle));
        OnPropertyChanged(nameof(CanPlayClip));
        PlayClipCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(IsPlaying));
        OnPropertyChanged(nameof(IsStarting));
        OnPropertyChanged(nameof(ButtonToolTip));
        ToggleCommand.NotifyCanExecuteChanged();
        preview.ResultPreview.NotifyPositionChanged();
    }

    /// <summary>预览音量（0..1）；只作用于预览输出，不影响源数据与导出。</summary>
    [ObservableProperty]
    public partial double Volume { get; set; } = 1.0;

    /// <summary>预览静音开关；与“音轨不可播放”是不同的状态。</summary>
    [ObservableProperty]
    public partial bool Muted { get; set; }

    /// <summary>当前会话音频状态（无声/设备不可用/音轨不支持时用于提示）。</summary>
    private PlaybackAudioStatus audioStatus = PlaybackAudioStatus.Normal;

    /// <summary>由主窗口注入的预览呈现目标尺寸（按预览区域与 DPI 换算）。</summary>
    public Func<PixelSize>? TargetSizeProvider { get; set; }

    internal PixelSize TargetSize => TargetSizeProvider?.Invoke() ?? default;

    public void UpdatePresentationSize() => activeSession?.SetPresentationSize(TargetSize);

    public double EffectiveVolume => Muted ? 0.0 : Volume;

    partial void OnVolumeChanged(double value) => ApplyVolume();
    partial void OnMutedChanged(bool value)
    {
        OnPropertyChanged(nameof(MuteTextDecorations));
        OnPropertyChanged(nameof(MuteToolTip));
        ApplyVolume();
    }

    private void ApplyVolume()
    {
        if (activeSession is { } session)
            session.SetVolume(EffectiveVolume);
    }

    [RelayCommand]
    private void ToggleMute() => Muted = !Muted;

    public Avalonia.Media.TextDecorationCollection? MuteTextDecorations => Muted
        ? Avalonia.Media.TextDecorations.Strikethrough
        : null;

    public string MuteToolTip => Muted
        ? LocalizationManager.Instance.String_Playback_Unmute
        : LocalizationManager.Instance.String_Playback_Mute;

    /// <summary>音频链路存在问题时的人工可读提示；正常时为空。</summary>
    public string AudioStatusText => audioStatus switch
    {
        PlaybackAudioStatus.NoAudioTrack => LocalizationManager.Instance.String_Playback_NoAudio,
        PlaybackAudioStatus.DeviceUnavailable => LocalizationManager.Instance.String_Playback_AudioDeviceUnavailable,
        PlaybackAudioStatus.TrackUnsupported => LocalizationManager.Instance.String_Playback_AudioTrackUnsupported,
        _ => string.Empty,
    };

    public bool HasAudioProblem => audioStatus != PlaybackAudioStatus.Normal;

    private void OnAudioStatusChanged(PlaybackSession owner, PlaybackAudioStatus status)
    {
        if (!ReferenceEquals(activeSession, owner))
            return;
        audioStatus = status;
        OnPropertyChanged(nameof(AudioStatusText));
        OnPropertyChanged(nameof(HasAudioProblem));
    }

    public string ButtonToolTip => IsStarting
        ? LocalizationManager.Instance.String_Playback_CancelStart
        : IsActive ? LocalizationManager.Instance.String_Playback_Pause
        : LocalizationManager.Instance.String_Playback_Play;

    private CancellationTokenSource? startCancellation;

    /// <summary>已停止的会话全部释放后完成。</summary>
    internal Task StopTask { get; set; } = Task.CompletedTask;

    /// <param name="range">播放区间。</param>
    /// <param name="upcoming">为这个区间提前准备的会话；没有或准备失败时重新定位现有会话。</param>
    internal async Task StartAsync(PlaybackRange range, UpcomingPlayback? upcoming = null)
    {
        var instance = preview.Video;
        if (instance is null || !CanToggle || IsActive)
            return;
        if (upcoming is null)
            DiscardUpcoming();
        PausedInResult = false;
        releasedRange = null;
        var hardwareDevice = configService.CurrentConfig.HardwareDecodingDevice;
        // 设备未变时继续复用暂停会话；换设备后在本次起播中重新创建解码器。
        if (activeSession is { } previous && previous.HardwareDecodingDevice != hardwareDevice)
            Stop();
        using var cancellation = new CancellationTokenSource();
        startCancellation = cancellation;
        isStarting = true;
        // 短暂起播只更新按钮；持续等待半秒后再显示提示，避免快速加载时闪烁。
        loadingDelay = DispatcherTimer.RunOnce(() =>
        {
            if (ReferenceEquals(startCancellation, cancellation) && IsPending)
                ShowLoading = true;
        }, TimeSpan.FromMilliseconds(500));
        var requestGeneration = Interlocked.Read(ref startGeneration);
        NotifyStateChanged();
        PlaybackSession? session = null;
        try
        {
            await StopTask;
            cancellation.Token.ThrowIfCancellationRequested();
            await PauseTask;
            cancellation.Token.ThrowIfCancellationRequested();
            isNavigating = false;
            if (upcoming is not null && await TakeUpcomingAsync(upcoming, cancellation.Token) is { } next)
            {
                session = next;
                await next.BeginAsync();
            }
            else if (activeSession is { State: PlaybackState.Paused or PlaybackState.Ended } retained)
            {
                session = retained;
                if (retained.State == PlaybackState.Paused && retained.Range with { Start = range.Start } == range
                    && Math.Abs(retained.LastPresentedSeconds - range.Start) < 0.001)
                    await retained.ResumeAsync();
                else
                    await retained.SeekAsync(range);
            }
            else
            {
                session = await PlaybackSession.StartAsync(CreateOptions(instance, range), uiPost: null,
                    cancellationToken: cancellation.Token, initialize: owner =>
                    {
                        activeSession = owner;
                        Attach(owner, instance);
                    }, audioOutputFactory: WebUiSession.Current is { } webSession ? webSession.CreateAudioOutput : null);
            }
            if (!ReferenceEquals(preview.Video, instance) || cancellation.IsCancellationRequested ||
                Interlocked.Read(ref startGeneration) != requestGeneration)
            {
                await session.DisposeAsync();
                return;
            }
            OnAudioStatusChanged(session, session.AudioStatus);
            if (ReferenceEquals(activeSession, session) && session.State == PlaybackState.Playing)
            {
                var owner = session;
                performanceTimer = DispatcherTimer.Run(() =>
                {
                    if (!ReferenceEquals(activeSession, owner))
                        return false;
                    SetPerformance(owner.MeasurePerformance());
                    return true;
                }, TimeSpan.FromMilliseconds(500));
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            Console.WriteLine($"Failed to start playback: {exception}");
            if (Interlocked.Read(ref startGeneration) == requestGeneration && ReferenceEquals(instance, preview.Video))
            {
                Stop();
                await preview.ShowDecodeFailureAsync(exception);
            }
        }
        finally
        {
            if (ReferenceEquals(startCancellation, cancellation))
            {
                startCancellation = null;
                isStarting = isAdvancing = false;
                if (activeSession?.State == PlaybackState.Idle)
                    Stop();
                NotifyStateChanged();
            }
        }
    }

    private PlaybackOptions CreateOptions(VideoInstance instance, PlaybackRange range)
    {
        var targetSize = TargetSize;
        return new()
        {
            FilePath = host.VideoPath, Disc = instance.Disc,
            StartSeconds = range.Start, EndSeconds = range.End, EndExclusive = range.EndExclusive,
            TimelineOriginSeconds = instance.TimelineOriginSeconds,
            AudioDelaySeconds = host.ExportSettings.AudioDelay.EffectiveMs / 1000.0,
            EstimatedKeyFrameIntervalSeconds = instance.EstimatedKeyFrameIntervalSeconds,
            MinimumPrerollSeconds = instance.RecoveryPrerollSeconds,
            Mpeg2RefreshPoints = instance.UsesMpeg2RefreshPoints,
            StreamSelection = instance.StreamSelection, AudioSelection = SelectedAudioTrack?.Selection,
            AudioDolbyEProgram = SelectedAudioTrack?.DolbyEProgram,
            AudioChannelMerge = SelectedAudioTrack?.ChannelMerge,
            TsSyncOffset = instance.TsSyncOffset,
            EnableSdrToneMapping = preview.EnableSdrToneMapping, Volume = EffectiveVolume,
            PreferHardwareDecoding = preview.PreferHardwareDecoding,
            // 无头截图需要系统内存中的画面。硬解可用时先解码，再把帧回读给截图。
            EnableGpuPresentation = WebUiSession.Current is null,
            EnableHardwareSurfacePresentation = WebUiSession.Current is null,
            HardwareDecodingDevice = configService.CurrentConfig.HardwareDecodingDevice,
            MaxPresentWidth = targetSize.Width, MaxPresentHeight = targetSize.Height
        };
    }

    private void Attach(PlaybackSession owner, VideoInstance instance)
    {
        owner.CapturePresentedFrame += instance.RetainPlaybackFrame;
        owner.FramePresented += result => OnFramePresented(owner, result);
        owner.Ended += () => OnEnded(owner);
        owner.Failed += exception => OnFailed(owner, exception);
        owner.AudioStatusChanged += status => OnAudioStatusChanged(owner, status);
    }

    /// <summary>取消正在启动或播放的会话，后台释放；下一次启动会等待上次设备退出。</summary>
    internal void Stop()
    {
        StopPerformance();
        DiscardUpcoming();
        isSuspending = isNavigating = isAdvancing = false;
        releasedRange = null;
        Interlocked.Increment(ref startGeneration);
        startCancellation?.Cancel();
        startCancellation = null;
        isStarting = false;
        var session = Interlocked.Exchange(ref activeSession, null);
        if (session is not null)
        {
            session.Cancel();
            StopTask = Task.WhenAll(StopTask, DisposeAsync(session));
        }
        NotifyStateChanged();
    }

    private static async Task DisposeAsync(PlaybackSession session)
    {
        try { await session.DisposeAsync().ConfigureAwait(false); }
        catch (Exception exception) { Console.WriteLine($"Playback dispose failed: {exception}"); }
    }

    private void OnFramePresented(PlaybackSession owner, DecodeResult result)
    {
        if (!ReferenceEquals(activeSession, owner) || isNavigating)
        {
            VideoPreviewViewModel.DisposeResult(result);
            return;
        }
        preview.ShowPlaybackFrame(result);
        preview.ResultPreview.PrepareNextPiece();
        // 播放期间不推进缩略图条；字幕合并刷新请求，复用未变化的渲染结果，
        // 避免逐帧重建解码/渲染任务；暂停后由导航路径恢复缩略图条刷新。
        if (subtitleThrottle.ElapsedMilliseconds >= 33)
        {
            subtitleThrottle.Restart();
            _ = preview.Subtitles.RefreshAsync();
        }
    }

    private void OnEnded(PlaybackSession owner)
    {
        if (!ReferenceEquals(activeSession, owner))
            return;
        if (preview.ResultPreview.PlayNextPiece())
            return;
        // 保留已打开的资源，结束后再次定位仍可复用。
        StopPerformance();
        NotifyStateChanged();
    }

    private async void OnFailed(PlaybackSession owner, Exception exception)
    {
        if (!ReferenceEquals(activeSession, owner))
            return;
        Stop();
        await preview.ShowDecodeFailureAsync(exception);
    }

    internal void ApplyAudioDelay()
    {
        preview.Strip.Waveform.SetOffset(host.ExportSettings.AudioDelay.EffectiveMs / 1000.0);
        preview.Strip.RequestWaveform();
        // 播放会话按启动时的延迟输出声音：正在播放时按新延迟重新开始，暂停保留的会话也不再沿用。
        var resume = IsActive;
        var range = activeSession?.Range ?? default;
        Stop();
        if (resume)
            _ = RestartAsync(range);
    }

    /// <summary>
    /// 试听：当前节目设置了合并时，音频下拉末尾加一项“合并 5.1（下混试听）”，播放与波形按合并结果下混为立体声；
    /// 取消合并时去掉。正在试听时映射改变，按新映射重新开始。
    /// </summary>
    internal void UpdateChannelMergeTrack()
    {
        var tracks = AudioTracks.Where(track => track.ChannelMerge is null).ToList();
        var settings = host.ExportSettings.ChannelMerge.CurrentSettings;
        PreviewAudioTrackOption? merged = null;
        if (settings is not null && tracks.FirstOrDefault(track => track.DolbyEProgram is null &&
                                                                   track.Selection.StreamId == settings.AnchorPid) is { } anchor)
        {
            merged = new PreviewAudioTrackOption(anchor.Selection,
                string.Format(LocalizationManager.Instance.String_ChannelMerge_PreviewTrack,
                    string.Join(" + ", settings.SourcePids.Select(pid => $"0x{pid:X4}"))),
                channelMerge: settings.Sources.Select(source => new PreviewChannelMergeSource(source.Pid, source.Swap)).ToArray());
            tracks.Add(merged);
        }
        var existing = AudioTracks.FirstOrDefault(track => track.ChannelMerge is not null);
        if (merged is null && existing is null)
            return;
        // 映射没有变化时保留原来的选项，不打断试听。
        if (merged is not null && existing is not null && existing.ChannelMerge!.SequenceEqual(merged.ChannelMerge!))
            return;
        var previous = SelectedAudioTrack;
        updatingTracks = true;
        try
        {
            AudioTracks = tracks;
            SelectedAudioTrack = previous?.ChannelMerge is not null
                ? merged ?? tracks.FirstOrDefault(track => track.CanDecode) ?? tracks.FirstOrDefault()
                : previous;
            OnPropertyChanged(nameof(HasAudioTracks));
            OnPropertyChanged(nameof(CanSelectAudio));
        }
        finally { updatingTracks = false; }
        if (!ReferenceEquals(previous, SelectedAudioTrack))
            RestartAudio();
    }

    // 退出预览后保留的会话只到成片中这一小段的终点，继续播放时不沿用它。
    internal bool PausedInResult { get; set; }

    // 正在从一段切换到下一段。
    private bool isAdvancing;

    /// <summary>为成片的下一段提前准备的会话。</summary>
    internal UpcomingPlayback? Upcoming { get; private set; }

    /// <summary>提前打开并解码成片的下一段。</summary>
    internal void PrepareUpcoming(int piece, PlaybackRange range, VideoInstance instance)
    {
        var cancellation = new CancellationTokenSource();
        var options = CreateOptions(instance, range);
        Upcoming = new(piece, cancellation, Task.Run(() => PlaybackSession.PrepareAsync(options, cancellation.Token,
            owner => Attach(owner, instance))));
    }

    /// <summary>当前一段播完后接着播放下一段，起播期间界面保持播放中的样子；没有开始起播时返回 false。</summary>
    internal bool Advance(Func<Task> play)
    {
        performanceTimer?.Dispose();
        performanceTimer = null;
        isAdvancing = true;
        _ = play();
        if (!isStarting)
            isAdvancing = false;
        return isStarting;
    }

    /// <summary>取出提前准备的会话并替换当前会话；准备失败时返回 null，由调用方重新定位当前会话。</summary>
    private async Task<PlaybackSession?> TakeUpcomingAsync(UpcomingPlayback upcoming, CancellationToken token)
    {
        PlaybackSession session;
        try { session = await upcoming.Session; }
        catch (Exception exception)
        {
            token.ThrowIfCancellationRequested();
            Console.WriteLine($"Failed to prepare the next segment: {exception}");
            DiscardUpcoming();
            return null;
        }
        // 等待期间已停止播放时，会话由 DiscardUpcoming 释放。
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(Upcoming, upcoming))
            return null;
        Upcoming = null;
        var previous = activeSession;
        activeSession = session;
        session.SetVolume(EffectiveVolume);
        session.SetPresentationSize(TargetSize);
        if (previous is not null)
        {
            previous.Cancel();
            StopTask = Task.WhenAll(StopTask, DisposeAsync(previous));
        }
        return session;
    }

    internal void DiscardUpcoming()
    {
        if (Upcoming is not { } upcoming)
            return;
        Upcoming = null;
        upcoming.Cancellation.Cancel();
        StopTask = Task.WhenAll(StopTask, DisposeUpcomingAsync(upcoming.Session));
    }

    private static async Task DisposeUpcomingAsync(Task<PlaybackSession> session)
    {
        PlaybackSession prepared;
        try { prepared = await session.ConfigureAwait(false); }
        catch { return; /* 取消或失败时会话已自行释放。 */ }
        await DisposeAsync(prepared).ConfigureAwait(false);
    }
}
