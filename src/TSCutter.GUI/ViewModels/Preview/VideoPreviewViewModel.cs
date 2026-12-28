using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Classic.CommonControls.Dialogs;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Rendering;
using TSCutter.GUI.Rendering.Gpu;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Media;

namespace TSCutter.GUI.ViewModels.Preview;

/// <summary>
/// 主窗口预览区的画面：当前视频与显示的帧，以及定位、拖动预览、逐帧移动、色调映射和硬件解码切换。
/// 播放、成片预览、导航条、字幕和节目带各自成类，由它持有。
/// </summary>
public sealed partial class VideoPreviewViewModel : ObservableObject
{
    private readonly IPreviewHost host;
    private readonly IConfigurationService configService;

    internal VideoPreviewViewModel(IPreviewHost host, IConfigurationService configService)
    {
        this.host = host;
        this.configService = configService;
        enableSdrToneMapping = configService.CurrentConfig.EnableSdrToneMapping;
        PreferHardwareDecoding = configService.CurrentConfig.PreferHardwareDecoding;
        Scrub = new ScrubPreviewQueue(this);
        Playback = new PlaybackViewModel(this, host, configService);
        ResultPreview = new ResultPreviewViewModel(this, host);
        Strip = new NavigationStripViewModel(this, host, configService);
        Subtitles = new SubtitlePreviewViewModel(this, host);
        Segments = new TimelineSegmentsViewModel(this, host, configService);
    }

    /// <summary>拖动时间轴时的连续预览。</summary>
    internal ScrubPreviewQueue Scrub { get; }

    public PlaybackViewModel Playback { get; }
    public ResultPreviewViewModel ResultPreview { get; }
    public NavigationStripViewModel Strip { get; }
    public SubtitlePreviewViewModel Subtitles { get; }
    public TimelineSegmentsViewModel Segments { get; }

    internal VideoInstance? Video { get; set; }

    /// <summary>正在打开、替换视频或切换轨道、解码器，期间不接受其他操作。</summary>
    internal bool IsLoading { get; set; }

    /// <summary>当前预览的节目与视频轨。</summary>
    internal PreviewStreamSelection? StreamSelection { get; set; }

    public bool IsInitialized => Video is { Inited: true };

    /// <summary>画面上显示的那一帧，标记起止点时取它的位置。</summary>
    internal DisplayedFrame Frame { get; set; } = DisplayedFrame.Empty;

    /// <summary>当前显示的帧来自播放（而非关键帧导航）；标记前需吸附合法关键帧。</summary>
    internal bool IsPlaybackFrame { get; set; }

    public TimelineViewportState TimelineViewport { get; } = new();

    [ObservableProperty]
    public partial double DurationMax { get; set; } = 0.0;

    partial void OnDurationMaxChanged(double value) => ResultPreview.NotifyDurationChanged();

    [ObservableProperty]
    public partial double CurrentTime { get; set; } = 0.0;

    /// <summary>Timecode anchored at the timeline start, null when the media has none.</summary>
    [ObservableProperty]
    public partial MediaTimecode? Timecode { get; internal set; }

    [ObservableProperty]
    public partial bool TimecodeDisplayEnabled { get; set; }

    public bool HasTimecode => Timecode is not null;
    public bool CanToggleTimecode => !IsLoading && Timecode is not null;
    public string TimecodeToggleText => TimecodeDisplayEnabled
        ? LocalizationManager.Instance.String_Status_TimecodeOn
        : LocalizationManager.Instance.String_Status_TimecodeOff;
    public string TimecodeTipText => Timecode is null
        ? LocalizationManager.Instance.String_Status_TimecodeUnavailableTip
        : LocalizationManager.Instance.String_Status_ToggleTimecodeTip;

    partial void OnTimecodeChanged(MediaTimecode? value)
    {
        TimecodeDisplay.Configure(value, TimecodeDisplayEnabled);
        OnPropertyChanged(nameof(HasTimecode));
        OnPropertyChanged(nameof(CanToggleTimecode));
        OnPropertyChanged(nameof(TimecodeTipText));
    }

    partial void OnTimecodeDisplayEnabledChanged(bool value)
    {
        TimecodeDisplay.Configure(Timecode, value);
        OnPropertyChanged(nameof(TimecodeToggleText));
        ResultPreview.NotifyTimeDisplayChanged();
        // Only persist an explicit user choice while a timecode-bearing file is open;
        // clearing state on video close must not wipe the saved preference.
        if (Timecode is not null)
        {
            configService.CurrentConfig.ShowTimecode = value;
            configService.Save();
        }
    }

    [RelayCommand(CanExecute = nameof(CanToggleTimecode))]
    private void ToggleTimecode() => TimecodeDisplayEnabled = !TimecodeDisplayEnabled;

    partial void OnCurrentTimeChanged(double value)
    {
        TimelineViewport.SetPlayhead(value);
        ResultPreview.LeaveOutsidePlan(value);
        ResultPreview.NotifyPositionChanged();
        // 播放期间挂起缩略图条和 EPG 探测，暂停或导航后再按当前画面刷新。
        if (!Strip.IsScrubbing && !IsLoading && !Playback.IsActive)
        {
            Strip.Request(value, currentPts: Frame.Pts);
            Segments.ProbeAtCurrentPosition();
        }
    }

    [ObservableProperty]
    public partial PixelSize FrameSourceSize { get; set; }

    internal bool NeedsAspectRatioCorrection { get; private set; }

    /// <summary>最近一次解码用时，毫秒。</summary>
    [ObservableProperty]
    public partial long DecodeCost { get; set; } = 0L;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DecodeModeText))]
    public partial bool IsHardwareDecoding { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDecoding))]
    public partial int DecodingOpCount { get; set; } = 0;

    public bool IsDecoding => DecodingOpCount > 0;

    partial void OnDecodingOpCountChanged(int value) => host.NotifyVideoCapabilityChanged();

    public string DecodeModeText => IsHardwareDecoding
        ? LocalizationManager.Instance.String_Status_HardwareDecoding
        : LocalizationManager.Instance.String_Status_SoftwareDecoding;

    [ObservableProperty]
    public partial IGpuFrameLease? DecodedGpuFrame { get; set; }

    private Bitmap? decodedBitmap;

    private IBitmapFrameLease? decodedBitmapLease;

    public Bitmap? DecodedBitmap
    {
        get => decodedBitmap;
        set => SetDecodedBitmap(value);
    }

    internal void SetDecodedBitmap(Bitmap? value, IBitmapFrameLease? bitmapLease = null)
    {
        // GPU 帧没有 CPU 位图；播放时不重复发布 null，也不逐帧刷新无变化的命令状态。
        if (ReferenceEquals(decodedBitmap, value) && ReferenceEquals(decodedBitmapLease, bitmapLease))
            return;
        var previousBitmap = decodedBitmap;
        var previousLease = decodedBitmapLease;

        decodedBitmap = value;
        decodedBitmapLease = bitmapLease;
        OnPropertyChanged(nameof(DecodedBitmap));

        previousLease?.Dispose();
        if (previousLease is null && !ReferenceEquals(previousBitmap, value))
            previousBitmap?.Dispose();
    }

    /// <summary>按当前的解码与映射设置建立预览用的解码器，由调用方初始化。</summary>
    internal VideoInstance CreateVideo(string path, PreviewStreamSelection? selection = null, DiscInput? disc = null,
        bool? preferHardware = null) => new(path, preferHardware ?? PreferHardwareDecoding, selection,
        () => EnableSdrToneMapping, retainPreviewFrame: true, probeHardwareDecoding: true, discInput: disc)
    {
        HardwareDecodingDevice = configService.CurrentConfig.HardwareDecodingDevice,
        IsMainPreview = true
    };

    /// <summary>显示导航或拖动得到的一帧。</summary>
    internal void ShowFrame(DecodeResult result) => ShowFrameCore(result, fromPlayback: false);

    private void ShowFrameCore(DecodeResult result, bool fromPlayback)
    {
        IsPlaybackFrame = fromPlayback;
        SetDynamicRange(result.VideoDynamicRange);
        Frame = DisplayedFrame.From(result);
        host.NotifyMarkCommandsChanged();
        ShowPicture(result);
        _ = Subtitles.RefreshAsync();
    }

    /// <summary>
    /// 显示播放中的一帧。与导航相同地记录位置，但跳过每帧的命令通知与字幕刷新；标记入口会先停止播放并按需刷新。
    /// </summary>
    internal void ShowPlaybackFrame(DecodeResult result)
    {
        var firstFrame = !IsPlaybackFrame;
        IsPlaybackFrame = true;
        Frame = DisplayedFrame.From(result);
        IsHardwareDecoding = result.PresentationMode
            is VideoPresentationMode.HardwareCpuTransfer or VideoPresentationMode.HardwareGpu or VideoPresentationMode.HardwareGpuCopy or VideoPresentationMode.HardwareGpuUpload;
        SetDynamicRange(result.VideoDynamicRange);
        ShowPicture(result);
        if (firstFrame)
            host.NotifyVideoCapabilityChanged();
    }

    private void ShowPicture(DecodeResult result)
    {
        FrameSourceSize = result.SourcePixelSize;
        NeedsAspectRatioCorrection = result.RequiresSampleAspectRatioCorrection;
        DecodedGpuFrame?.Dispose();
        DecodedGpuFrame = result.GpuFrame;
        SetDecodedBitmap(result.Bitmap, result.BitmapLease);
        CurrentTime = result.FrameTimestamp.TotalSeconds;
    }

    /// <summary>清空画面并释放界面持有的帧。</summary>
    internal void ClearPicture()
    {
        DecodedGpuFrame?.Dispose();
        DecodedGpuFrame = null;
        SetDecodedBitmap(null);
        FrameSourceSize = default;
        NeedsAspectRatioCorrection = false;
    }

    /// <summary>清空时长、位置与解码状态。</summary>
    internal void ResetPosition()
    {
        DurationMax = 0.0;
        CurrentTime = 0.0;
        Timecode = null;
        TimecodeDisplayEnabled = false;
        Frame = DisplayedFrame.Empty;
        TimelineViewport.Reset(0, 0);
        DecodeCost = 0L;
        IsHardwareDecoding = false;
    }

    /// <summary>正在进行的解码操作全部结束后完成。</summary>
    internal Task DecodeIdle => decodeIdleCompletion?.Task ?? Task.CompletedTask;

    /// <summary>停止拖动预览，并等待它和映射刷新、解码操作全部退出。</summary>
    internal async Task WaitForIdleAsync()
    {
        await Scrub.CompleteAsync();
        await ToneMappingRefresh;
        await DecodeIdle;
    }

    /// <summary>
    /// 取下当前视频并清空画面。原生解码器等待所有在途操作结束后再销毁，见 <see cref="DisposalTask"/>。
    /// </summary>
    internal void ReleaseVideo()
    {
        toneMappingRefreshPending = false;
        SetDynamicRange(VideoDynamicRange.Standard);
        var scrub = Scrub.Stop();
        var video = Video;
        Video = null;

        // 先释放界面持有的租约。
        SetDecodedBitmap(null);
        DecodedGpuFrame?.Dispose();
        DecodedGpuFrame = null;
        var pending = Task.WhenAll(scrub, ToneMappingRefresh, Playback.StopTask, DecodeIdle);
        DisposalTask = video is not null ? DisposeVideoAsync(pending, video) : pending;
    }

    /// <summary>打开、关闭视频或加载、解码状态变化后，各部分的可用性重新取值。</summary>
    internal void NotifyCapabilityChanged()
    {
        Strip.NotifyVisibleChanged();
        OnPropertyChanged(nameof(CanToggleOptions));
        OnPropertyChanged(nameof(CanToggleHardwareDecoding));
        OnPropertyChanged(nameof(CanToggleSdrToneMapping));
        OnPropertyChanged(nameof(CanToggleTimecode));
        OnPropertyChanged(nameof(TimecodeTipText));
        Playback.RefreshAvailability();
        ToggleHardwareDecodingCommand.NotifyCanExecuteChanged();
        ToggleSdrToneMappingCommand.NotifyCanExecuteChanged();
        ToggleTimecodeCommand.NotifyCanExecuteChanged();
        StartToneMappingRefresh();
    }

    internal void RefreshLocalizedText()
    {
        Subtitles.RefreshLocalizedText();
        Playback.RefreshLocalizedText();
        Segments.RefreshLocalizedText();
        ResultPreview.RefreshLocalizedText();
        OnPropertyChanged(nameof(TimecodeToggleText));
        OnPropertyChanged(nameof(TimecodeTipText));
        OnPropertyChanged(nameof(DecodeModeText));
        OnPropertyChanged(nameof(ToneMappingStatusText));
    }

    public async Task SeekToTimeAsync(TimeSpan timeSpan)
    {
        if (!IsInitialized || IsDecoding) return;
        await RunDecodeAsync(() => Video!.SeekToTimeAsync(timeSpan));
    }

    public Task SeekToKeyFrameAndDrawFrameAsync(long pts)
    {
        if (Video is { Inited: true } video && (!IsDecoding || IsRefreshingToneMapping))
            Strip.Request(video.PtsToTimeSpan(pts).TotalSeconds, immediate: true, currentPts: pts);
        // 帧精确模式的导航条包含非关键帧，按 PTS 精确解码所点的画面。
        var everyFrame = host.ExportSettings.CutMode.UsesFrameAccurate;
        return SeekAndDrawFrameAsync(async instance => await (everyFrame
                ? instance.DecodeFrameAtPtsAsync(pts) : instance.DecodeKeyFrameAtPtsAsync(pts))
            ?? throw new InvalidOperationException(LocalizationManager.Instance.String_Preview_KeyFrameSeekFailed));
    }

    public Task SeekToTimeAndDrawFrameAsync(TimeSpan timeSpan)
    {
        if (IsInitialized && (!IsDecoding || IsRefreshingToneMapping))
            Strip.Request(timeSpan.TotalSeconds, immediate: true);
        return SeekAndDrawFrameAsync(instance => instance.DecodeAtTimeAsync(timeSpan));
    }

    /// <summary>
    /// 跳到总览或画面搜索中的一张画面：time 是它的实际时间，核对时间戳后显示同一关键帧；
    /// 画面还没有取出、time 只是估算时，按时间定位。
    /// </summary>
    public Task SeekToPictureAndDrawFrameAsync(TimeSpan time)
    {
        if (IsInitialized && (!IsDecoding || IsRefreshingToneMapping))
            Strip.Request(time.TotalSeconds, immediate: true);
        return SeekAndDrawFrameAsync(async instance =>
            await instance.DecodeKeyFrameAtPtsAsync(instance.SecondsToPts(time.TotalSeconds))
            ?? await instance.DecodeAtTimeAsync(time));
    }

    private async Task SeekAndDrawFrameAsync(Func<VideoInstance, Task<DecodeResult>> decodeFrame)
    {
        if (!IsInitialized || (IsDecoding && !IsRefreshingToneMapping))
            return;
        var instance = Video!;

        try
        {
            // 拖动结束的最终定位须等待映射刷新，不能因短暂忙碌而丢掉请求。
            await ToneMappingRefresh;
            if (!ReferenceEquals(instance, Video) || IsDecoding) return;
            await RunDecodeAsync(async () =>
            {
                var stopwatch = Stopwatch.StartNew();
                var decodeResult = await decodeFrame(instance);
                if (!ReferenceEquals(instance, Video))
                {
                    DisposeResult(decodeResult);
                    return;
                }
                stopwatch.Stop();
                DecodeCost = stopwatch.ElapsedMilliseconds;
                ShowFrame(decodeResult);
            });
        }
        catch (Exception exception)
        {
            Console.WriteLine(exception);
            if (!ReferenceEquals(instance, Video)) return;
            await ShowDecodeFailureAsync(exception);
        }
        finally
        {
            UpdateDecodeMode();
            if (ReferenceEquals(instance, Video))
                Strip.Request(CurrentTime, immediate: true, currentPts: Frame.Pts);
        }
    }

    /// <summary>提示定位或解码失败。</summary>
    internal Task ShowDecodeFailureAsync(Exception exception) => MainWindowMessages.ShowAsync(
        PreviewFailureText.FormatDecode(exception, host.IsEditingJoinerEntry), PreviewFailureText.DecodeTitle(exception), MessageBoxIcon.Error);

    internal async Task JumpToTimeAsync(long pts)
    {
        if (!IsInitialized || IsDecoding) return;
        await Scrub.CompleteAsync();
        await SeekToKeyFrameAndDrawFrameAsync(pts);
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

    public async Task DrawNextFrameAsync(int count = 1)
    {
        // 预览成片时按接缝移动，不逐个关键帧走进不输出的部分。
        if (!IsInitialized || IsDecoding || ResultPreview.IsActive) return;
        // 帧精确模式的导航条按帧排列，按 GOP 跳转时不能预先移动一格。
        if ((count is 1 or -1) && Strip.ShowKeyFrames && !host.ExportSettings.CutMode.UsesFrameAccurate)
            Strip.KeyFrames.PreviewStep(count);
        try
        {
            await RunDecodeAsync(() => DrawNextFrameCoreAsync(count));
        }
        finally
        {
            // 以主解码器实际结果确认导航；失败、跳帧或到达文件尾时撤回预移位。
            Strip.Request(CurrentTime, currentPts: Frame.Pts);
        }
    }

    internal async Task DrawNextFrameCoreAsync(int count = 1, bool propagateFailure = false)
    {
        try
        {
            DecodeCost = 0;
            var stopwatch = Stopwatch.StartNew();
            var instance = Video!;
            DecodeResult decodeResult;
            if (IsPlaybackFrame)
            {
                var targetPts = Frame.Pts;
                var snapped = await instance.DecodeKeyFrameAtOrBeforePtsAsync(targetPts);
                if (snapped is null)
                    throw new InvalidOperationException(LocalizationManager.Instance.String_Playback_BoundarySnapFailed);
                if (count < 0 && snapped.FramePts < targetPts)
                    count++;
                if (count == 0)
                    decodeResult = snapped;
                else
                {
                    DisposeResult(snapped);
                    decodeResult = await instance.DecodeNextFrameAsync(count);
                }
            }
            else
                decodeResult = await instance.DecodeNextFrameAsync(count);
            if (!ReferenceEquals(instance, Video))
            {
                DisposeResult(decodeResult);
                return;
            }
            DecodeCost = stopwatch.ElapsedMilliseconds;
            Console.WriteLine($"PositionInFile: {instance.PositionInFile}");
            stopwatch.Stop();
            ShowFrame(decodeResult);
        }
        catch (Exception e)
        {
            Console.WriteLine(e);
            if (propagateFailure) throw;
            await ShowDecodeFailureAsync(e);
        }
        finally
        {
            // 即使软件回退后的重试仍失败，状态栏也必须反映解码器的实际模式。
            UpdateDecodeMode();
        }
    }

    internal bool CanStepFrame => host.ExportSettings.CutMode.UsesFrameAccurate && host.CanEditVideo && !ResultPreview.IsActive;

    [RelayCommand(CanExecute = nameof(CanStepFrame))]
    private Task PreviousFrameAsync() => StepFrameAsync(-1);

    [RelayCommand(CanExecute = nameof(CanStepFrame))]
    private Task NextFrameAsync() => StepFrameAsync(1);

    private async Task StepFrameAsync(int direction)
    {
        if (!CanStepFrame || IsDecoding || Frame.Pts == long.MinValue)
            return;
        var anchor = Frame.Pts;
        var frameAnchor = Frame.Anchor;
        if (Strip.ShowKeyFrames)
            Strip.KeyFrames.PreviewStep(direction);
        await DecodeExactFrameAsync(video => video.DecodeAdjacentFrameAsync(anchor, direction, frameAnchor));
    }

    /// <summary>逐帧连续移动多帧；画面没有变化（到达片头片尾或解码失败）时停止并返回 false。</summary>
    internal async Task<bool> StepFramesAsync(int count)
    {
        for (var index = 0; index < Math.Abs(count); index++)
        {
            var before = Frame.Pts;
            await StepFrameAsync(Math.Sign(count));
            if (Frame.Pts == before)
                return false;
        }
        return true;
    }

    /// <summary>精确解码相邻帧并显示；解码失败时提示，结束后导航条按实际画面更新。</summary>
    internal async Task DecodeExactFrameAsync(Func<VideoInstance, Task<DecodeResult?>> decode)
    {
        var video = Video!;
        try
        {
            await RunDecodeAsync(async () =>
            {
                var result = await decode(video);
                if (result is null)
                    return;
                if (!ReferenceEquals(video, Video))
                {
                    DisposeResult(result);
                    return;
                }
                // 逐帧画面不是播放帧，标记时不再吸附到关键帧。
                IsPlaybackFrame = false;
                ShowFrame(result);
            });
        }
        catch (Exception exception)
        {
            Console.WriteLine(exception);
            if (ReferenceEquals(video, Video))
                await MainWindowMessages.ShowAsync(exception is MediaReadTimeoutException or IncompleteMatroskaSeekException
                        ? PreviewFailureText.FormatDecode(exception, host.IsEditingJoinerEntry) : LocalizationManager.Instance.String_Navigate_FrameStepFailed,
                    PreviewFailureText.DecodeTitle(exception), MessageBoxIcon.Error);
        }
        finally
        {
            UpdateDecodeMode();
            Strip.Request(CurrentTime, currentPts: Frame.Pts);
        }
    }

    /// <summary>
    /// 播放画面可能是 P/B 帧，不能作为无损剪辑边界。
    /// 来自播放的显示帧在标记前吸附到不晚于其的关键帧，并把吸附结果作为画面显示，
    /// 让用户确认最终剪切位置；导航画面保持原有零解码路径。
    /// </summary>
    internal async Task<bool> SnapToKeyFrameAsync()
    {
        if (!IsPlaybackFrame || host.ExportSettings.CutMode.UsesFrameAccurate)
            return true;
        var targetPts = Frame.Pts;
        if (Video is not { Inited: true } video || targetPts == long.MinValue)
            return false;
        DecodeResult? snapped = null;
        try
        {
            await RunDecodeAsync(async () => snapped = await video.DecodeKeyFrameAtOrBeforePtsAsync(targetPts));
            if (!ReferenceEquals(video, Video))
                return false;
            if (snapped is null)
                throw new InvalidOperationException(LocalizationManager.Instance.String_Playback_BoundarySnapFailed);
            ShowFrame(snapped);
            snapped = null;
            return true;
        }
        catch (Exception exception)
        {
            if (ReferenceEquals(video, Video))
                await MainWindowMessages.ShowAsync(exception.Message, LocalizationManager.Instance.String_Playback_PlayClip, MessageBoxIcon.Error);
            return false;
        }
        finally
        {
            if (snapped is not null)
                DisposeResult(snapped);
        }
    }

    private int activeDecodeOperations;
    private TaskCompletionSource? decodeIdleCompletion;

    /// <summary>关闭视频后，原生资源释放完成的时刻。</summary>
    internal Task DisposalTask { get; private set; } = Task.CompletedTask;

    internal async Task RunDecodeAsync(Func<Task> action)
    {
        var instance = Video;
        // 等待暂停也属于本次操作，关闭或换源时必须等待它退出。
        if (activeDecodeOperations++ == 0)
            decodeIdleCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DecodingOpCount++;
        try
        {
            await Playback.PauseForNavigationAsync();
            if (!ReferenceEquals(instance, Video))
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

    internal void UpdateDecodeMode()
    {
        if (Video is null)
            return;

        IsHardwareDecoding = Video.IsHardwareDecoding;
        OnPropertyChanged(nameof(CanToggleHardwareDecoding));
        ToggleHardwareDecodingCommand.NotifyCanExecuteChanged();
    }

    // 对话框期间仍可能换帧，先固定截图像素；GPU 预览继续持有自己的帧。
    internal async Task<Bitmap?> CaptureAsync()
    {
        if (!IsPlaybackFrame && DecodedBitmap is { } bitmap)
            return ImageUtil.CreateThumbnail(bitmap, bitmap.PixelSize.Width, bitmap.PixelSize.Height);
        if (Video is not { } video || DecodedGpuFrame is null && !IsPlaybackFrame)
            return null;

        var pts = Frame.Pts;
        Bitmap? snapshot = null;
        await RunDecodeAsync(async () =>
        {
            var frame = await video.CapturePlaybackFrameAsync(pts);
            if (frame is null) return;
            try
            {
                if (ReferenceEquals(video, Video) && frame.Bitmap is { } source)
                    snapshot = ImageUtil.CreateThumbnail(source, source.PixelSize.Width, source.PixelSize.Height);
            }
            finally { DisposeResult(frame); }
        });
        return snapshot;
    }

    internal Bitmap? CreateThumbnail()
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

    private bool toneMappingRefreshPending;

    internal bool IsRefreshingToneMapping { get; set; }

    /// <summary>切换映射后重新生成当前画面的任务。</summary>
    internal Task ToneMappingRefresh { get; set; } = Task.CompletedTask;

    private bool enableSdrToneMapping;

    /// <summary>当前文件使用硬件解码；状态栏切换只影响当前文件，不写入配置。</summary>
    internal bool PreferHardwareDecoding { get; private set; }

    private VideoDynamicRange displayedVideoDynamicRange;

    public bool HasHdr => displayedVideoDynamicRange is
        VideoDynamicRange.Hdr or VideoDynamicRange.Hlg or VideoDynamicRange.DolbyVision;

    internal void SetDynamicRange(VideoDynamicRange value)
    {
        if (displayedVideoDynamicRange == value) return;
        displayedVideoDynamicRange = value;
        OnPropertyChanged(nameof(HasHdr));
        OnPropertyChanged(nameof(CanToggleSdrToneMapping));
        ToggleSdrToneMappingCommand.NotifyCanExecuteChanged();
    }

    // 状态栏只修改当前文件的临时状态，不写入配置。
    public bool EnableSdrToneMapping
    {
        get => enableSdrToneMapping;
        set
        {
            if (!SetProperty(ref enableSdrToneMapping, value)) return;
            OnPropertyChanged(nameof(ToneMappingStatusText));
            Strip.Reset();
            Strip.Request(CurrentTime);
            toneMappingRefreshPending = true;
            StartToneMappingRefresh();
        }
    }

    public bool CanToggleOptions => IsInitialized && !IsDecoding && !IsLoading && !host.IsResolvingClipEnd;
    public bool CanToggleHardwareDecoding => CanToggleOptions && AppConfig.IsHardwareDecodingSupported
        && Video is { IsHardwareDecodingAvailable: true };
    public bool CanToggleSdrToneMapping => HasHdr && CanToggleOptions;

    public string ToneMappingStatusText => EnableSdrToneMapping
        ? LocalizationManager.Instance.String_Status_SdrToneMappingOn
        : LocalizationManager.Instance.String_Status_SdrToneMappingOff;

    [RelayCommand(CanExecute = nameof(CanToggleSdrToneMapping))]
    private void ToggleSdrToneMapping()
    {
        // 映射切换作用于静态预览；播放会话停止后按新映射重新起播。
        Playback.Stop();
        EnableSdrToneMapping = !EnableSdrToneMapping;
    }

    internal void ResetOptions()
    {
        PreferHardwareDecoding = configService.CurrentConfig.PreferHardwareDecoding;
        EnableSdrToneMapping = configService.CurrentConfig.EnableSdrToneMapping;
        toneMappingRefreshPending = false;
    }

    [RelayCommand(CanExecute = nameof(CanToggleHardwareDecoding))]
    private async Task ToggleHardwareDecodingAsync()
    {
        Playback.Stop();
        var playbackFrame = IsPlaybackFrame;
        var previous = Video!;
        var targetHardware = !IsHardwareDecoding;
        var stopwatch = Stopwatch.StartNew();
        VideoInstance? candidate = null;
        DecodeResult? result = null;
        IsLoading = true;
        DecodingOpCount++;
        try
        {
            host.CancelClipEndScan();
            await Scrub.CompleteAsync();
            await ToneMappingRefresh;
            var targetPts = Frame.Pts;
            candidate = CreateVideo(host.VideoPath, StreamSelection, previous.Disc, targetHardware);
            await candidate.InitVideoAsync();
            result = await candidate.DecodePreviewFrameAtPtsAsync(targetPts);
            if (result is null || result.FramePts != targetPts)
                throw new InvalidOperationException(LocalizationManager.Instance.String_Status_DecoderSwitchFailed);
            if (!ReferenceEquals(previous, Video)) return;
            Video = candidate;
            candidate = null;
            PreferHardwareDecoding = targetHardware;
            DecodeCost = stopwatch.ElapsedMilliseconds;
            ShowFrameCore(result, playbackFrame);
            result = null;
            previous.Dispose();
            UpdateDecodeMode();
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Decoder switch failed: {exception}");
            if (ReferenceEquals(previous, Video))
            {
                if (targetHardware && candidate is { Inited: true, IsHardwareDecodingAvailable: false })
                    previous.MarkHardwareDecodingUnavailable();
                await MainWindowMessages.ShowAsync(exception.Message);
            }
        }
        finally
        {
            if (result is not null) DisposeResult(result);
            candidate?.Dispose();
            IsLoading = false;
            DecodingOpCount = Math.Max(0, DecodingOpCount - 1);
            OnPropertyChanged(nameof(IsHardwareDecoding));
            host.NotifyVideoCapabilityChanged();
        }
    }

    internal static void DisposeResult(DecodeResult result)
    {
        result.BitmapLease?.Dispose();
        if (result.BitmapLease is null) result.Bitmap?.Dispose();
        result.GpuFrame?.Dispose();
    }

    private void StartToneMappingRefresh()
    {
        if (!toneMappingRefreshPending || IsRefreshingToneMapping || IsDecoding || IsLoading || !IsInitialized)
            return;
        ToneMappingRefresh = RefreshToneMappingAsync();
    }

    private async Task RefreshToneMappingAsync()
    {
        IsRefreshingToneMapping = true;
        var instance = Video!;
        try
        {
            while (toneMappingRefreshPending && IsInitialized && !IsDecoding && !IsLoading)
            {
                toneMappingRefreshPending = false;
                instance = Video!;
                var expectedPts = Frame.Pts;
                var playbackFrame = IsPlaybackFrame;
                await RunDecodeAsync(async () =>
                {
                    var stopwatch = Stopwatch.StartNew();
                    var result = await instance.RefreshCurrentFrameAsync(expectedPts: expectedPts);
                    if (result is null) return;
                    // 刷新期间若已有新画面发布，旧映射结果不能覆盖新的拖动位置。
                    if (!ReferenceEquals(instance, Video) || Frame.Pts != expectedPts)
                    {
                        DisposeResult(result);
                        return;
                    }
                    DecodeCost = stopwatch.ElapsedMilliseconds;
                    ShowFrameCore(result, playbackFrame);
                });
            }
        }
        catch (Exception exception)
        {
            Console.WriteLine($"SDR preview refresh failed: {exception}");
            // 关闭或换源后不再为旧预览弹出错误对话框。
            if (ReferenceEquals(instance, Video))
                await MainWindowMessages.ShowAsync(exception.Message);
        }
        finally { IsRefreshingToneMapping = false; }
    }

    private static async Task DisposeVideoAsync(Task scrubWorker, VideoInstance videoInstance)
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
}
