using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.ViewModels.Preview;

/// <summary>
/// 节目带：文件或光盘标题有章节时按章节分段；没有章节的录制 TS 在后台读取 EPG，按节目分段。
/// EPG 只在开头探测；开头没有时视为不存在，用户跳转后才在当前位置有限地再探测。
/// </summary>
public sealed partial class TimelineSegmentsViewModel : ObservableObject
{
    private readonly VideoPreviewViewModel preview;
    private readonly IPreviewHost host;
    private readonly IConfigurationService configService;

    internal TimelineSegmentsViewModel(VideoPreviewViewModel preview, IPreviewHost host, IConfigurationService configService)
    {
        this.preview = preview;
        this.host = host;
        this.configService = configService;
    }

    // 跳转后停留这么久才在当前位置探测 EPG，连续跳转只探测最后停下的位置。
    private static readonly TimeSpan EpgProbeDelay = TimeSpan.FromSeconds(1);
    private CancellationTokenSource? epgCancellation;
    private EpgSource? epgSource;
    private IReadOnlyList<MediaChapter> loadedChapters = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasItems), nameof(SummaryText),
        nameof(JumpToStartText), nameof(JumpToEndText), nameof(AddClipText))]
    private IReadOnlyList<TimelineSegmentItem> _items = [];

    /// <summary>当前文件的 EPG（录制中的节目段与读到的全部节目）。</summary>
    public EpgGuide EpgGuide { get; private set; } = EpgGuide.Empty;

    public bool HasItems => Items.Count > 0;

    internal bool ShowsChapters => Items is [{ Kind: TimelineSegmentKind.Chapter }, ..];

    public string SummaryText => !HasItems ? string.Empty
        : string.Format(ShowsChapters ? LocalizationManager.Instance.String_Chapter_Summary
            : LocalizationManager.Instance.String_Epg_Summary, Items.Count);

    public string JumpToStartText => ShowsChapters
        ? LocalizationManager.Instance.String_Chapter_JumpToStart : LocalizationManager.Instance.String_Epg_JumpToStart;

    public string JumpToEndText => ShowsChapters
        ? LocalizationManager.Instance.String_Chapter_JumpToEnd : LocalizationManager.Instance.String_Epg_JumpToEnd;

    public string AddClipText => ShowsChapters
        ? LocalizationManager.Instance.String_Chapter_AddClip : LocalizationManager.Instance.String_Epg_AddClip;

    internal void Load(VideoInstance video)
    {
        Reset();
        if (!IsEnabled)
            return;
        var chapters = video.GetChapters(host.DiscTitle);
        if (chapters.Count > 0)
        {
            loadedChapters = chapters;
            Items = TimelineSegmentItem.FromChapters(chapters, preview.DurationMax);
            return;
        }
        if (!video.CanReadEpg)
            return;
        long length;
        try
        {
            length = new FileInfo(host.VideoPath).Length;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return;
        }
        var (videoPid, serviceId) = video.GetEpgStreamInfo();
        var duration = video.GetVideoDurationInSeconds();
        epgSource = new EpgSource(video, host.VideoPath, videoPid, serviceId, video.FirstFramePts, duration,
            TsEpgReader.ProbeWindowBytes(length, duration));
        StartEpgRead(epgSource, () => 0, TimeSpan.Zero);
    }

    /// <summary>
    /// 开头读不到 EPG 的录制：用户跳转并停留后，在当前画面的位置探测一次；已探测过的范围不再读取，
    /// 读到后不再探测。播放期间不探测；开头的读取完成前也不探测，以免取消它。
    /// </summary>
    internal void ProbeAtCurrentPosition()
    {
        if (epgSource is { ProbedOffsets.Count: > 0 } source && ReferenceEquals(source.Video, preview.Video))
            StartEpgRead(source, () => preview.Frame.Position, EpgProbeDelay);
    }

    private void StartEpgRead(EpgSource source, Func<long> anchorOffset, TimeSpan delay)
    {
        epgCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        epgCancellation = cancellation;
        _ = ReadEpgAsync(source, anchorOffset, delay, cancellation);
    }

    private async Task ReadEpgAsync(EpgSource source, Func<long> anchorOffset, TimeSpan delay,
        CancellationTokenSource cancellation)
    {
        try
        {
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, cancellation.Token);
            // 停留后再取位置：跳转期间的中间画面不探测。
            var offset = anchorOffset();
            if (offset < 0 || source.ProbedOffsets.Any(probed => offset >= probed && offset < probed + source.ProbeBytes))
                return;
            var guide = await TsEpgReader.ReadAsync(source.Path, source.VideoPid, source.ServiceId, source.FirstFramePts,
                source.Duration, offset, cancellation.Token);
            // 读取期间关闭或更换了视频时丢弃结果。
            if (cancellation.IsCancellationRequested || !ReferenceEquals(source, epgSource))
                return;
            source.ProbedOffsets.Add(offset);
            if (!guide.HasPrograms)
                return;
            epgSource = null;
            EpgGuide = guide;
            Items = TimelineSegmentItem.FromEpg(guide);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            // EPG 只是辅助信息，读取失败不影响剪辑。
            Console.WriteLine($"EPG unavailable: {exception.Message}");
        }
        finally
        {
            // 读取都在界面线程上开始与结束：先摘下字段再释放，之后的取消不会碰到已释放的对象。
            if (ReferenceEquals(epgCancellation, cancellation))
                epgCancellation = null;
            cancellation.Dispose();
        }
    }

    /// <summary>章节/节目带开关，与“视图”菜单和设置共用配置。</summary>
    public bool IsEnabled
    {
        get => configService.CurrentConfig.ShowTimelineSegments;
        set
        {
            if (value == IsEnabled)
                return;
            configService.CurrentConfig.ShowTimelineSegments = value;
            configService.Save();
        }
    }

    /// <summary>
    /// 关闭时停止 EPG 读取并清空章节与节目段；开启时为当前文件重新读取。
    /// 视频仍在载入时，由载入完成后的节目带读取按设置处理。
    /// </summary>
    internal void OnPreferenceChanged()
    {
        OnPropertyChanged(nameof(IsEnabled));
        if (!IsEnabled)
            Reset();
        else if (preview.Video is { Inited: true } video && !preview.IsLoading && !HasItems && epgSource is null)
            Load(video);
    }

    internal void Reset()
    {
        epgCancellation?.Cancel();
        epgCancellation = null;
        epgSource = null;
        EpgGuide = EpgGuide.Empty;
        loadedChapters = [];
        Items = [];
    }

    /// <summary>读取 EPG 所需的录制信息，以及已探测过的位置（每次探测读取 ProbeBytes 字节）。</summary>
    private sealed record EpgSource(VideoInstance Video, string Path, int VideoPid, int? ServiceId, long FirstFramePts,
        double Duration, long ProbeBytes)
    {
        public List<long> ProbedOffsets { get; } = [];
    }

    // 标签与悬停说明按语言生成，切换语言后重建。
    internal void RefreshLocalizedText()
    {
        if (loadedChapters.Count > 0)
            Items = TimelineSegmentItem.FromChapters(loadedChapters, preview.DurationMax);
        else if (EpgGuide.HasPrograms)
            Items = TimelineSegmentItem.FromEpg(EpgGuide);
    }

    /// <summary>媒体信息中的节目/章节列表：有章节时列出章节，否则列出读到的全部 EPG 节目。</summary>
    internal IReadOnlyList<SegmentListItem> CreateListItems() => ShowsChapters
        ? SegmentListItem.FromChapters(Items)
        : SegmentListItem.FromEpg(EpgGuide, Items);

    [RelayCommand]
    internal async Task JumpToStartAsync(TimelineSegmentItem? item)
    {
        if (item is null || !preview.IsInitialized)
            return;
        await preview.Playback.PauseForNavigationAsync();
        await preview.SeekToTimeAndDrawFrameAsync(TimeSpan.FromSeconds(item.JumpStartSeconds));
    }

    [RelayCommand]
    private async Task JumpToEndAsync(TimelineSegmentItem? item)
    {
        if (item is null || !preview.IsInitialized)
            return;
        await preview.Playback.PauseForNavigationAsync();
        await preview.SeekToTimeAndDrawFrameAsync(TimeSpan.FromSeconds(item.EndsAtEnd ? preview.DurationMax : item.EndSeconds));
    }
}
