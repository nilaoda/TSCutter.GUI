using System;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Services.Preview;

namespace TSCutter.GUI.ViewModels.Preview;

/// <summary>预览区下方的导航条与音频波形：显示开关、跟随当前位置取帧，以及滚轮定位。</summary>
public sealed partial class NavigationStripViewModel : ObservableObject
{
    private readonly VideoPreviewViewModel preview;
    private readonly IPreviewHost host;
    private readonly IConfigurationService configService;

    internal NavigationStripViewModel(VideoPreviewViewModel preview, IPreviewHost host, IConfigurationService configService)
    {
        this.preview = preview;
        this.host = host;
        this.configService = configService;
        KeyFrames.PropertyChanged += OnKeyFramesChanged;
    }

    /// <summary>正在拖动时间轴，导航条只跟随拖动请求。</summary>
    internal bool IsScrubbing { get; private set; }

    public KeyFrameStripViewModel KeyFrames { get; } = new();

    /// <summary>导航条下方的音频波形，跟随导航条的可见范围读取。</summary>
    public StripWaveformViewModel Waveform { get; } = new();

    // 波形使用与播放相同的音轨；导航条隐藏、没有可解码的音轨时不显示波形条。
    internal void UpdateWaveformSource()
    {
        Waveform.SetSource(ShowKeyFrames && ShowWaveform && preview.IsInitialized
            && preview.Video is { Inited: true } video && preview.Playback.SelectedAudioTrack is { CanDecode: true } track
            ? new AudioWaveformSource(host.VideoPath, video.Disc, video.TsSyncOffset, preview.StreamSelection,
                track.Selection, video.TimelineOriginSeconds, track.DolbyEProgram, track.ChannelMerge)
            : null);
        RequestWaveform();
    }

    private void OnKeyFramesChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(KeyFrameStripViewModel.Items))
            RequestWaveform();
    }

    // 范围取导航条每张画面下方的时间段，与绘制一致；当前位置只决定读取优先级。
    // 不按首尾连成一段：相邻画面之间有时间戳跳变时，中间的空白不读取。
    internal void RequestWaveform()
    {
        if (!Waveform.IsAvailable)
            return;
        var items = KeyFrames.Items;
        var spans = StripWaveformViewModel.GetSpans(items);
        if (spans.Count > 0)
            Waveform.Request(spans, preview.CurrentTime);
        else if (items.FirstOrDefault(item => !item.IsPlaceholder) is { } only)
            Waveform.Request(only.Timestamp.TotalSeconds, only.Timestamp.TotalSeconds + 1, preview.CurrentTime);
    }

    public bool IsVisible => ShowKeyFrames && preview.IsInitialized;

    public bool ShowKeyFrames
    {
        get => configService.CurrentConfig.ShowKeyFrameStrip;
        set
        {
            if (value == ShowKeyFrames)
                return;
            configService.CurrentConfig.ShowKeyFrameStrip = value;
            configService.Save();
        }
    }

    public bool ShowWaveform
    {
        get => configService.CurrentConfig.ShowAudioWaveform;
        set
        {
            if (value == ShowWaveform)
                return;
            configService.CurrentConfig.ShowAudioWaveform = value;
            configService.Save();
        }
    }

    internal void OnWaveformPreferenceChanged()
    {
        OnPropertyChanged(nameof(ShowWaveform));
        UpdateWaveformSource();
    }

    public KeyFrameStripThumbnailSize ThumbnailSize => configService.CurrentConfig.KeyFrameStripThumbnailSize;

    internal void OnThumbnailSizePreferenceChanged()
    {
        // 先释放旧尺寸的缓存图片与解码器，再通知导航条按新尺寸更新布局与可见数量（此时没有来源，不会用旧图片发布或启动解码），
        // 最后以新尺寸作为来源重新解码。
        KeyFrames.SetSource(null);
        OnPropertyChanged(nameof(ThumbnailSize));
        Request(preview.CurrentTime, immediate: true, currentPts: preview.Frame.Pts);
    }

    internal void OnKeyFramesPreferenceChanged()
    {
        // 设置窗口和视图菜单共用同一配置通知；保存仍由各自的提交操作负责。
        OnPropertyChanged(nameof(ShowKeyFrames));
        OnPropertyChanged(nameof(IsVisible));
        if (ShowKeyFrames)
            Request(preview.CurrentTime, immediate: true, currentPts: preview.Frame.Pts);
        else
            KeyFrames.SetSource(null);
        UpdateWaveformSource();
    }

    public void BeginScrub()
    {
        IsScrubbing = true;
        KeyFrames.Cancel();
    }

    public void EndScrub(double time)
    {
        IsScrubbing = false;
        Request(time, immediate: true);
    }

    public void Request(double time, bool immediate = false, long? currentPts = null)
    {
        if (!ShowKeyFrames || !preview.IsInitialized || preview.DurationMax <= 0)
            return;
        // 帧精确模式下导航条显示每一帧；来源（含缩略图大小）变化会清空缓存并重新解码。
        KeyFrames.SetSource(new KeyFrameStripSource(host.VideoPath, preview.StreamSelection,
            preview.EnableSdrToneMapping, preview.Video?.Disc, host.ExportSettings.CutMode.UsesFrameAccurate, ThumbnailSize));
        KeyFrames.RequestAt(time, immediate, currentPts);
    }

    private int pendingWheelSteps;
    private bool wheelNavigationRunning;

    /// <summary>
    /// 滚轮定位：正数前进、负数后退，单位按设置为关键帧、帧（只在智能剪辑模式下逐帧，其他模式按关键帧）或秒。
    /// 定位期间继续滚动的格数累计起来，当前定位完成后一次处理。
    /// </summary>
    public Task ScrollAsync(int steps) => ScrollAsync(steps, byStripItems: false);

    /// <summary>
    /// 展开的导航条按行滚动：按导航条上的画面计数，智能剪辑模式下逐帧，其他模式按关键帧，与滚轮单位设置无关。
    /// </summary>
    public Task ScrollRowsAsync(int rows, int itemsPerRow) =>
        ScrollAsync(rows * Math.Max(1, itemsPerRow), byStripItems: true);

    private async Task ScrollAsync(int steps, bool byStripItems)
    {
        // 自己的滚轮定位进行中时累计格数；其他解码、加载进行中时忽略。
        if (!wheelNavigationRunning && !preview.CanToggleOptions || preview.ResultPreview.IsActive)
            return;
        pendingWheelSteps += steps;
        if (wheelNavigationRunning)
            return;
        wheelNavigationRunning = true;
        try
        {
            while (pendingWheelSteps != 0)
            {
                var count = pendingWheelSteps;
                pendingWheelSteps = 0;
                if (!preview.IsInitialized || preview.IsDecoding || preview.Frame.Pts == long.MinValue)
                    break;
                var unit = byStripItems
                    ? host.ExportSettings.CutMode.UsesFrameAccurate ? WheelStepUnit.Frame : WheelStepUnit.KeyFrame
                    : configService.CurrentConfig.Input.WheelStepUnit;
                if (unit == WheelStepUnit.Frame && preview.CanStepFrame)
                {
                    if (!await preview.StepFramesAsync(count))
                        break;
                }
                else if (unit == WheelStepUnit.Second)
                {
                    if (!await StepSecondsAsync(count))
                        break;
                }
                else
                    await preview.DrawNextFrameAsync(count, clampAtEnd: true);
            }
        }
        finally
        {
            pendingWheelSteps = 0;
            wheelNavigationRunning = false;
        }
    }

    /// <summary>
    /// 按秒前后移动。智能剪辑模式下精确解码目标时间的那一帧；其他模式与点击时间轴相同，落在目标时间附近的关键帧，
    /// 关键帧间隔比步长更长时至少移动一个关键帧，避免滚轮停在原地。画面没有变化（到达片头片尾）时返回 false。
    /// </summary>
    private async Task<bool> StepSecondsAsync(int seconds)
    {
        if (seconds == 0 || preview.Video is not { Inited: true } video)
            return false;
        var before = preview.Frame.Pts;
        var target = Math.Clamp(preview.CurrentTime + seconds, 0, Math.Max(0, preview.DurationMax));
        if (preview.CanStepFrame)
        {
            var targetPts = video.SecondsToPts(target);
            await preview.DecodeExactFrameAsync(instance => instance.DecodeFrameFromPtsAsync(targetPts));
            return preview.Frame.Pts != before;
        }
        await preview.SeekToTimeAndDrawFrameAsync(TimeSpan.FromSeconds(target));
        var moved = seconds > 0 ? preview.Frame.Pts > before : preview.Frame.Pts < before;
        if (!moved)
            await preview.DrawNextFrameAsync(Math.Sign(seconds), clampAtEnd: true);
        return preview.Frame.Pts != before;
    }

    internal void Reset()
    {
        IsScrubbing = false;
        KeyFrames.SetSource(null);
        Waveform.SetSource(null);
    }

    private bool? everyFrame;

    /// <summary>剪辑模式变化后，导航条在关键帧与逐帧之间切换。</summary>
    internal void RefreshCutMode()
    {
        // 只在实际模式变化时重建，避免频繁的能力通知打断加载。
        var value = host.ExportSettings.CutMode.UsesFrameAccurate;
        if (everyFrame == value)
            return;
        everyFrame = value;
        if (preview.IsInitialized && !preview.Playback.IsActive)
            Request(preview.CurrentTime, immediate: true, currentPts: preview.Frame.Pts);
    }

    internal void NotifyVisibleChanged() => OnPropertyChanged(nameof(IsVisible));
}
