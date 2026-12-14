using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Splat;
using TSCutter.GUI.Controls;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Services.Preview;
using TSCutter.GUI.Tests.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.Preview;
using TSCutter.GUI.Utils.Media;
using TSCutter.GUI.ViewModels;
using TSCutter.GUI.ViewModels.Application;
using TSCutter.GUI.ViewModels.Preview;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

[Collection("Avalonia UI")]
public sealed class StripWaveformTests
{
    [Theory]
    [InlineData(KeyFrameStripThumbnailSize.Small)]
    [InlineData(KeyFrameStripThumbnailSize.Medium)]
    [InlineData(KeyFrameStripThumbnailSize.Large)]
    public async Task WaveformClicksSeekToTheThumbnailAbove(KeyFrameStripThumbnailSize size)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            var strip = new KeyFrameStripControl
            {
                ThumbnailSize = size, ShowWaveform = true, Waveform = new StripWaveformViewModel(),
                Items = [new(long.MinValue, default, null, false),
                    new(90000, TimeSpan.FromSeconds(1), null, true),
                    new(180000, TimeSpan.FromSeconds(2), null, false)]
            };
            var window = new Window { Width = 600, Height = 200, Content = strip };
            var selected = new List<KeyFrameStripItem>();
            strip.SeekRequested += (_, item) => selected.Add(item);
            void Click(Point point, MouseButton button = MouseButton.Left)
            {
                var position = strip.TranslatePoint(point, window)!.Value;
                window.MouseDown(position, button);
                window.MouseUp(position, button);
            }
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
                var tiles = strip.GetTiles();
                var waveY = strip.Height - 9;
                foreach (var (item, bounds) in tiles.Where(tile => !tile.Item.IsPlaceholder))
                {
                    Click(bounds.Center);
                    Click(new Point(bounds.Center.X, waveY));
                    // 波形包含缩略图之间的缝隙，两端仍属于同一格。
                    Click(new Point(bounds.Left - 1, waveY));
                    Click(new Point(bounds.Right + 1, waveY));
                    Assert.Equal(4, selected.Count);
                    Assert.All(selected, frame => Assert.Same(item, frame));
                    selected.Clear();
                }
                var x = tiles[1].Bounds.Center.X;
                Click(new Point(tiles[0].Bounds.Center.X, waveY));
                Click(new Point(0, waveY));
                Click(new Point(x, strip.Layout.Height + 1));
                Click(new Point(x, waveY), MouseButton.Right);
                strip.IsEnabled = false;
                Click(new Point(x, waveY));
                strip.IsEnabled = true;
                strip.ShowWaveform = false;
                window.UpdateLayout();
                Click(new Point(x, waveY));
                Assert.Empty(selected);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(0.04)]
    [InlineData(0.48)]
    public async Task WaveformFollowsEveryThumbnailWhenSteppingWithUnequalIntervals(double unit)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            KeyFrameStripItem Frame(int index, bool current) =>
                new(index, TimeSpan.FromSeconds(index * unit), null, current);
            var strip = new KeyFrameStripControl
            {
                Items = [Frame(0, false), Frame(1, false), Frame(3, true), Frame(4, false), Frame(7, false)]
            };
            var window = new Window { Width = 600, Height = 200, Content = strip };
            double XAt(double time)
            {
                var spans = strip.GetWaveformSpans(strip.GetTiles());
                var span = spans.First(span => span.Start <= time && span.End >= time);
                return span.Lane.Left + (time - span.Start) / (span.End - span.Start) * span.Lane.Width;
            }
            void CheckCenters()
            {
                foreach (var (item, bounds) in strip.GetTiles())
                    Assert.Equal(bounds.Center.X, XAt(item.Timestamp.TotalSeconds), 6);
            }
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                CheckCenters();
                // 片头波形从首张画面的时间锚点开始，不向负时间延伸。
                Assert.Equal(0, strip.GetWaveformSpans(strip.GetTiles())[0].Start);
                var before = XAt(4.9 * unit);
                var pitch = strip.GetTiles()[1].Bounds.X - strip.GetTiles()[0].Bounds.X;
                strip.Items = [Frame(1, false), Frame(3, false), Frame(4, true), Frame(7, false), Frame(8, false)];
                CheckCenters();
                Assert.Equal(pitch, before - XAt(4.9 * unit), 6);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public void ManualDelayUsesAudioBeforeAndAfterTheFirstVideoFrame()
    {
        var waveform = new StripWaveformViewModel();
        var before = new float[AudioWaveformReader.BucketsPerSecond];
        var after = new float[AudioWaveformReader.BucketsPerSecond];
        before[750] = 0.7f;
        after[250] = 0.5f;
        var store = typeof(StripWaveformViewModel).GetMethod("Store", BindingFlags.Instance | BindingFlags.NonPublic)!;
        store.Invoke(waveform, [-1, before]);
        store.Invoke(waveform, [0, after]);
        waveform.SetOffset(0.25);
        Assert.True(waveform.TryGetPeak(0, 0.001, out var delayed));
        Assert.Equal(0.7f, delayed);
        waveform.SetOffset(-0.25);
        Assert.True(waveform.TryGetPeak(0, 0.001, out var advanced));
        Assert.Equal(0.5f, advanced);
    }

    [Fact]
    public void ReadAudioGapsUseTheBaselineWhileUnloadedRangesStayEmpty()
    {
        var waveform = new StripWaveformViewModel();
        var peaks = Enumerable.Repeat(float.NaN, AudioWaveformReader.BucketsPerSecond).ToArray();
        peaks[279] = peaks[302] = 0.5f;
        typeof(StripWaveformViewModel).GetMethod("Store", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(waveform, [0, peaks]);
        Assert.True(waveform.TryGetPeak(0.280, 0.302, out var gap));
        Assert.Equal(0, gap);
        Assert.True(waveform.TryGetPeak(0.279, 0.303, out var sound));
        Assert.Equal(0.5f, sound);
        Assert.False(waveform.TryGetPeak(1.280, 1.302, out _));
        Assert.False(waveform.TryGetPeak(0.990, 1.010, out _));
    }

    [Fact]
    public void CenteredSpansStayBoundedAcrossTimestampJumps()
    {
        static KeyFrameStripItem Frame(double seconds) =>
            new((long)(seconds * 90000), TimeSpan.FromSeconds(seconds), null, false);
        var placeholder = new KeyFrameStripItem(long.MinValue, default, null, false);
        var limit = StripWaveformViewModel.MaximumSpanSeconds;

        // 正常间隔左右各取一半；跨过跳变的一侧受限，跳变后的画面不向前读空白。
        var frames = new[] { placeholder, Frame(1), Frame(2), Frame(20002), Frame(20003), placeholder };
        Assert.Null(StripWaveformViewModel.GetSpan(frames, 0));
        Assert.Equal((0.5d, 1.5d), StripWaveformViewModel.GetSpan(frames, 1));
        Assert.Equal((1.5d, 2 + limit / 2), StripWaveformViewModel.GetSpan(frames, 2));
        Assert.Equal((20002d, 20002.5d), StripWaveformViewModel.GetSpan(frames, 3));
        Assert.Equal((20002.5d, 20003.5d), StripWaveformViewModel.GetSpan(frames, 4));
        Assert.Null(StripWaveformViewModel.GetSpan(frames, 5));
        Assert.Equal(4, StripWaveformViewModel.GetSpans(frames).Count);
        Assert.Equal((0d, 0.5d), StripWaveformViewModel.GetSpan([Frame(0), Frame(1)], 0));

        // 跳变后的最后一张按前一段外推时同样受限，不会把读取范围再翻一倍。
        Assert.Equal((20001d, 20001 + limit / 2), StripWaveformViewModel.GetSpan([Frame(1), Frame(20001)], 1));
    }

    [NativeMediaFact("frameaccurate")]
    public async Task WaveformSkipsTheGapOfAForwardClockJumpTheStripSpans()
    {
        // 12 秒的合成 TS（440 Hz 正弦波，振幅 1/8，约每秒一个关键帧）。从第 6 秒的关键帧起，PCR、PTS、DTS
        // 一起向前跳 20000 秒，不设置不连续标志：时间轴约 20012 秒，打开时导航条有一格跨过跳变。
        const double jumpSeconds = 20000;
        using var sample = ClockJumpSample.Create(jumpSeconds);
        var source = sample.Path;
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            var config = new MemoryConfiguration();
            config.CurrentConfig.ClipCutMode = ClipCutMode.KeyFrame;
            var vm = new MainWindowViewModel(
                new DialogService(DispatchProxy.Create<IDialogManager, ExportDialogManager>()), config) { VideoPath = source };
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            try
            {
                Assert.True(await (Task<bool>)typeof(MainWindowViewModel).GetMethod("LoadVideoAsync", flags)!
                    .Invoke(vm, [null])!);
                Assert.InRange(vm.DurationMax, jumpSeconds, jumpSeconds + 20);
                await vm.KeyFrameStrip.IdleTask;
                var items = vm.KeyFrameStrip.Items.Where(item => !item.IsPlaceholder).ToArray();
                Assert.Contains(items, item => item.Timestamp.TotalSeconds < 6);
                Assert.Contains(items, item => item.Timestamp.TotalSeconds > jumpSeconds);

                var waveform = vm.KeyFrameStripWaveform;
                var spans = StripWaveformViewModel.GetSpans(vm.KeyFrameStrip.Items);
                var probes = spans.Select(span => span.Start + 0.1).ToArray();
                for (var attempt = 0; attempt < 100 && !probes.All(second => waveform.TryGetPeak(second, second + 0.1, out _)); attempt++)
                {
                    await waveform.IdleTask;
                    await Task.Delay(50);
                    Dispatcher.UIThread.RunJobs();
                }
                await waveform.IdleTask;
                Dispatcher.UIThread.RunJobs();

                // 跳变前后的每张画面下方都有波形，峰值与正弦波振幅一致。
                foreach (var second in probes)
                {
                    Assert.True(waveform.TryGetPeak(second, second + 0.1, out var peak), $"{second}");
                    Assert.InRange(peak, 0.08, 0.1);
                }
                // 跳变中间的空白不读取：跨过跳变的一格只读开头一段，而不是逐秒读完两万秒。
                Assert.All(spans, span => Assert.InRange(span.End - span.Start, 0, StripWaveformViewModel.MaximumSpanSeconds));
                Assert.False(waveform.TryGetPeak(jumpSeconds / 2, jumpSeconds / 2 + 0.1, out _));
                var cached = ((Dictionary<int, float[]>)typeof(StripWaveformViewModel)
                    .GetField("cache", flags)!.GetValue(waveform)!).Keys;
                Assert.All(cached, second => Assert.True(
                    second <= 6 + StripWaveformViewModel.MaximumSpanSeconds || second >= jumpSeconds, $"{second}"));
            }
            finally
            {
                vm.Close();
                await vm.KeyFrameStrip.IdleTask;
                await vm.KeyFrameStripWaveform.IdleTask;
                Dispatcher.UIThread.RunJobs();
            }
            return true;
        }, CancellationToken.None);
    }

    [NativeMediaTheory("remux")]
    [InlineData(0)]
    [InlineData(20)]
    [InlineData(39)]
    public async Task FullVisibleWaveformLoadsRegardlessOfTheCurrentPosition(double center)
    {
        var path = Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "waveform.mp4");
        Assert.True(File.Exists(path), "缺少 waveform.mp4；请重新生成 remux 合成素材。");
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var input = FormatContext.OpenInputUrl(path);
            input.LoadStreamInfo();
            var video = input.GetVideoStream();
            var selection = PreviewStreamUtil.GetSelection(input, video, null);
            var audio = Assert.Single(PreviewStreamUtil.CreateAudioOptions(input, selection));
            var waveform = new StripWaveformViewModel();
            waveform.SetSource(new AudioWaveformSource(path, null, -1, selection, audio.Selection, 0));
            try
            {
                waveform.Request(0, 20, 0);
                await waveform.IdleTask;
                Dispatcher.UIThread.RunJobs();
                // 回到已缓存的窗口时，另一侧尚未完成的读取必须取消。
                waveform.Request(20, 40, 30);
                var cancellation = (CancellationTokenSource)typeof(StripWaveformViewModel)
                    .GetField("active", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(waveform)!;
                waveform.Request(0, 20, 0);
                Assert.True(cancellation.IsCancellationRequested);
                await waveform.IdleTask;
                Dispatcher.UIThread.RunJobs();

                waveform.Request(0, 40, center);
                await waveform.IdleTask;
                Dispatcher.UIThread.RunJobs();
                foreach (var second in new[] { 0.1, 15.1, 30.1, 39.1 })
                {
                    Assert.True(waveform.TryGetPeak(second, second + 0.1, out var peak), $"{center}: {second}");
                    Assert.InRange(peak, 0.05, 0.2);
                }
                Assert.False(waveform.TryGetPeak(40, 40.1, out _));
                // 正延迟后的片头即使对应视频起点以前，也应是已读取的范围。
                waveform.SetOffset(0.5);
                waveform.Request(0, 1, 0);
                await waveform.IdleTask;
                Dispatcher.UIThread.RunJobs();
                Assert.True(waveform.TryGetPeak(0, 0.01, out _));
            }
            finally
            {
                waveform.SetSource(null);
                await waveform.IdleTask;
                Dispatcher.UIThread.RunJobs();
            }
            return true;
        }, CancellationToken.None);
    }

    [NativeMediaFact("frameaccurate")]
    public async Task WaveformFollowsTheStripAcrossPtsWrapAndDisappearsWithoutDecodableAudio()
    {
        // 8 秒的 440 Hz 正弦波（振幅 1/8），33 位 PTS 约在第 3.7 秒回绕。
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "wrap.ts");
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            locale.SwitchLanguage("zh-CN");
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            var config = new MemoryConfiguration();
            var vm = new MainWindowViewModel(new DialogService(DispatchProxy.Create<IDialogManager, ExportDialogManager>()),
                config) { VideoPath = source };
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            try
            {
                Assert.True(await (Task<bool>)typeof(MainWindowViewModel).GetMethod("LoadVideoAsync", flags)!
                    .Invoke(vm, [null])!);
                await vm.SeekToTimeAndDrawFrameAsync(TimeSpan.FromSeconds(6));
                await vm.KeyFrameStrip.IdleTask;
                var waveform = vm.KeyFrameStripWaveform;
                Assert.True(waveform.IsAvailable);
                // 导航条每格实际覆盖范围的中点，范围跨过回绕点。
                var seconds = StripWaveformViewModel.GetSpans(vm.KeyFrameStrip.Items)
                    .Select(span => (span.Start + span.End) / 2).ToArray();
                Assert.Contains(seconds, second => second < 3.7);
                Assert.Contains(seconds, second => second > 3.7);
                for (var attempt = 0; attempt < 100 && !seconds.All(second => waveform.TryGetPeak(second, second + 0.1, out _)); attempt++)
                {
                    await waveform.IdleTask;
                    await Task.Delay(50);
                }
                // 导航条范围内的波形跨过 PTS 回绕仍然连续，峰值与正弦波振幅一致
                // （单声道转为立体声时声像居中，峰值约为 1/8 × 0.707）。
                foreach (var second in seconds)
                {
                    Assert.True(waveform.TryGetPeak(second, second + 0.1, out var peak));
                    Assert.InRange(peak, 0.08, 0.1);
                }

                // 设置应用后停止读取并收起波形条；视图菜单可重新打开，保持同一偏好。
                var strip = new KeyFrameStripControl { Waveform = waveform };
                using var binding = strip.Bind(KeyFrameStripControl.ShowWaveformProperty,
                    new Binding(nameof(StripWaveformViewModel.IsAvailable)) { Source = waveform });
                var height = strip.Height;
                var settings = new SettingsWindowViewModel(config, locale) { ShowAudioWaveform = false };
                Assert.True(vm.ShowAudioWaveform);
                settings.ApplyCommand.Execute(null);
                await waveform.IdleTask;
                Assert.False(vm.ShowAudioWaveform);
                Assert.False(waveform.IsAvailable);
                Assert.Equal(height - KeyFrameStripControl.WaveformHeight, strip.Height);
                Assert.False(waveform.TryGetPeak(seconds[0], seconds[0] + 0.1, out _));
                vm.ShowAudioWaveform = true;
                await waveform.IdleTask;
                Dispatcher.UIThread.RunJobs();
                Assert.True(new SettingsWindowViewModel(config, locale).ShowAudioWaveform);
                Assert.True(waveform.IsAvailable);
                Assert.Equal(height, strip.Height);
                Assert.True(waveform.TryGetPeak(seconds[0], seconds[0] + 0.1, out _));

                // 所有音轨都不能解码时，整条波形不存在。
                var unsupported = new PreviewAudioTrackOption(vm.SelectedPreviewAudioTrack!.Selection, "", canDecode: false);
                typeof(MainWindowViewModel).GetMethod("SetPlaybackTrackChoices", flags)!.Invoke(vm, [new[] { unsupported }]);
                Assert.False(waveform.IsAvailable);
            }
            finally
            {
                vm.Close();
                await vm.KeyFrameStrip.IdleTask;
                await vm.KeyFrameStripWaveform.IdleTask;
                Dispatcher.UIThread.RunJobs();
            }
            return true;
        }, CancellationToken.None);
    }

    /// <summary>
    /// 音频很晚才开始、探测后音轨没有采样率时，一个包里有多帧音频且只有第一帧带时间戳；
    /// 后面的帧接着上一帧计时，波形从音频开始处连续画出。
    /// </summary>
    [NativeMediaFact("frameaccurate")]
    public void WaveformCoversAudioFramesWithoutTimestamps()
    {
        var path = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "late-audio-h264.ts");
        double origin;
        PreviewStreamSelection selection;
        PreviewStreamSelection audio;
        using (var input = FormatContext.OpenInputUrl(path))
        {
            input.LoadStreamInfo();
            var video = input.GetVideoStream();
            origin = video.StartTime * video.TimeBase.num / (double)video.TimeBase.den;
            selection = PreviewStreamUtil.GetSelection(input, video, null);
            audio = Assert.Single(PreviewStreamUtil.CreateAudioOptions(input, selection)).Selection;
        }
        using var reader = AudioWaveformReader.TryOpen(new AudioWaveformSource(path, null, -1, selection, audio, origin));
        Assert.NotNull(reader);
        var seconds = new Dictionary<int, float[]>();
        reader.Read(0, 3, (second, peaks) => seconds[second] = peaks, CancellationToken.None);
        // 正弦波从 0.64 秒开始（振幅 1/8，单声道转立体声后峰值约 0.088），之前约 20 毫秒是编码器开头的静音帧。
        var peaks = seconds.OrderBy(pair => pair.Key).SelectMany(pair => pair.Value).ToArray();
        var heard = Array.FindIndex(peaks, peak => !float.IsNaN(peak));
        var loud = Array.FindIndex(peaks, peak => peak > 0.05);
        Assert.InRange(heard, 600, 640);
        Assert.InRange(loud, 635, 645);
        Assert.DoesNotContain(peaks[heard..], float.IsNaN);
        Assert.All(peaks[loud..], peak => Assert.True(peak > 0.05, $"{peak}"));
        // 起音处编码有少许过冲，之后峰值稳定。
        Assert.All(peaks[(loud + 50)..], peak => Assert.InRange(peak, 0.05f, 0.1f));
    }

    private sealed class MemoryConfiguration : IConfigurationService
    {
        public AppConfig CurrentConfig { get; } = new();
        public void Load() { }
        public void Save() { }
        public void ApplyTheme(string theme) { }
        public void ApplyLanguage(string language) { }
    }
}
