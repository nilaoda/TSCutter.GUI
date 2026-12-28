using System.Reflection;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.Headless;
using HanumanInstitute.MvvmDialogs;
using Splat;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.UI;
using TSCutter.GUI.Themes;
using TSCutter.GUI.ViewModels;
using TSCutter.GUI.Views;
using Xunit;

namespace TSCutter.GUI.Tests.Player;

/// <summary>
/// 主窗口播放接线的场景化验证：加载文件 → 播放推进画面 → 停止保留画面。
/// 覆盖 TogglePlaybackCommand 的可用性与播放状态属性。
/// </summary>
[Collection("Avalonia UI")]
public sealed class MainWindowPlaybackTests
{
    private static MainWindowViewModel CreateViewModel(MemoryConfiguration? configuration = null)
    {
        var localization = new LocalizationService();
        localization.SwitchLanguage("en-US");
        Locator.CurrentMutable.RegisterConstant<ILocalizationService>(localization);
        return new MainWindowViewModel(
            new HanumanInstitute.MvvmDialogs.Avalonia.DialogService(
                System.Reflection.DispatchProxy.Create<IDialogManager, UnusedDialogs>()),
            configuration ?? new MemoryConfiguration());
    }

    private static async Task WaitForAsync(Func<bool> condition, int timeoutMs = 8000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(30);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        }
    }

    public class UnusedDialogs : System.Reflection.DispatchProxy
    {
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args) => null;
    }

    private sealed class MemoryConfiguration : IConfigurationService
    {
        public AppConfig CurrentConfig { get; } = new() { PreferHardwareDecoding = false };
        public int Saves { get; private set; }
        public void Load() { }
        public void Save() => Saves++;
        public void ApplyTheme(string theme) { }
        public void ApplyLanguage(string language) { }
    }

    [Fact]
    public async Task TrackPickersStayStableThroughoutTimelineScrubbing()
    {
        using var headless = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await headless.Dispatch(() =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var vm = CreateViewModel();
            vm.VideoPath = "unused.mp4";
            var video = new VideoInstance(vm.VideoPath);
            typeof(VideoInstance).GetProperty(nameof(video.Inited))!.SetValue(video, true);
            vm.Preview.Video = video;
            var tracks = new[]
            {
                new PreviewAudioTrackOption(new(1, 101, null), "Audio 1"),
                new PreviewAudioTrackOption(new(2, 102, null), "Unsupported", false),
                new PreviewAudioTrackOption(new(3, 103, null), "Audio 2")
            };
            vm.Playback.SetAudioTracks(tracks);
            vm.Playback.SelectedAudioTrack = tracks[2];
            var window = new MainWindow { DataContext = vm };
            try
            {
                window.Show();
                var picker = window.FindControl<ComboBox>("PreviewAudioPicker")!;
                foreach (var theme in new[] { CustomTheme.Windows8,
                             CustomTheme.Windows11, CustomTheme.MacOS })
                {
                    window.RequestedThemeVariant = theme;
                    Dispatcher.UIThread.RunJobs();
                    var items = picker.ItemsSource;
                    Assert.True(picker.IsEffectivelyEnabled);
                    Assert.True(vm.CanSwitchPreviewTrack);
                    vm.Playback.BeginTimelineScrub();
                    for (var frame = 0; frame < 3; frame++)
                    {
                        vm.Preview.DecodingOpCount++;
                        Assert.True(picker.IsEffectivelyEnabled);
                        Assert.False(vm.CanSwitchPreviewTrack);
                        vm.Preview.DecodingOpCount--;
                        Assert.True(picker.IsEffectivelyEnabled);
                        Assert.False(vm.CanSwitchPreviewTrack);
                        Assert.Same(items, picker.ItemsSource);
                        Assert.Same(tracks[2], picker.SelectedValue);
                    }
                    vm.Playback.EndTimelineScrub();
                    Assert.True(vm.CanSwitchPreviewTrack);
                    Assert.False(picker.Items.OfType<ComboBoxItem>().ElementAt(1).IsEnabled);
                }
                // 单条音轨也保留入口；全部不支持时仍显示具体轨道和解码限制。
                foreach (var choice in new[] { tracks[1], tracks[0] })
                {
                    vm.Playback.SetAudioTracks([choice]);
                    Dispatcher.UIThread.RunJobs();
                    Assert.True(vm.ShowPreviewTrackSelector);
                    Assert.True(picker.IsEffectivelyVisible);
                    Assert.Same(choice, picker.SelectedValue);
                    Assert.Equal(choice.CanDecode, Assert.Single(picker.Items.OfType<ComboBoxItem>()).IsEnabled);
                }
                vm.Close();
                Assert.False(picker.IsEffectivelyEnabled);
            }
            finally
            {
                window.Close();
                vm.Close();
            }
        }, System.Threading.CancellationToken.None);
    }

    [Fact]
    public async Task PlaybackPreparationDelaysProgressAndCanBeCanceledAcrossThemes()
    {
        using var headless = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await headless.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var vm = CreateViewModel();
            vm.VideoPath = "unused.mp4";
            using var video = new VideoInstance(vm.VideoPath);
            typeof(VideoInstance).GetProperty(nameof(video.Inited))!.SetValue(video, true);
            vm.Preview.Video = video;
            var window = new MainWindow { DataContext = vm };
            window.Show();
            try
            {
                foreach (var theme in new[] { CustomTheme.Windows8, CustomTheme.Windows11, CustomTheme.MacOSDark })
                {
                    window.RequestedThemeVariant = theme;
                    Dispatcher.UIThread.RunJobs();
                    var preview = window.FindControl<Grid>("PreviewImageHost")!;
                    var bounds = preview.Bounds;
                    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    vm.Playback.StopTask = ready.Task;
                    var starting = vm.Playback.ToggleCommand.ExecuteAsync(null);
                    try
                    {
                        Dispatcher.UIThread.RunJobs();
                        Assert.True(vm.Playback.IsStarting);
                        Assert.False(vm.Playback.ShowLoading);
                        Assert.False(window.FindControl<Border>("PlaybackLoadingPanel")!.IsVisible);
                        await WaitForAsync(() => vm.Playback.ShowLoading);
                        Assert.True(window.FindControl<Border>("PlaybackLoadingPanel")!.IsEffectivelyVisible);
                        Assert.Equal(bounds, preview.Bounds);
                        Assert.NotEqual("Play (Space)", vm.Playback.ButtonToolTip);
                        Assert.True(vm.Playback.CanToggle);
                        window.ToggleVideoFullScreenCommand.Execute(null);
                        Dispatcher.UIThread.RunJobs();
                        Assert.True(window.FindControl<Border>("FullScreenPlaybackLoadingPanel")!.IsEffectivelyVisible);
                        await vm.Playback.ToggleCommand.ExecuteAsync(null);
                        Dispatcher.UIThread.RunJobs();
                        Assert.False(vm.Playback.IsStarting);
                        Assert.False(window.FindControl<Border>("FullScreenPlaybackLoadingPanel")!.IsVisible);
                    }
                    finally
                    {
                        ready.TrySetResult();
                        await starting;
                        window.ToggleVideoFullScreenCommand.Execute(null);
                    }
                    Assert.False(vm.Playback.IsActive);
                }
                // 立即结束准备时提示始终隐藏，旧计时器也不能在稍后重新显示。
                var fastReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                vm.Playback.StopTask = fastReady.Task;
                var fastStarting = vm.Playback.ToggleCommand.ExecuteAsync(null);
                try
                {
                    Assert.False(vm.Playback.ShowLoading);
                    await vm.Playback.ToggleCommand.ExecuteAsync(null);
                }
                finally { fastReady.TrySetResult(); await fastStarting; }
                await Task.Delay(600);
                Dispatcher.UIThread.RunJobs();
                Assert.False(vm.Playback.ShowLoading);
                Assert.False(window.FindControl<Border>("PlaybackLoadingPanel")!.IsVisible);
                return true;
            }
            finally { window.Close(); vm.Close(); }
        }, System.Threading.CancellationToken.None);
    }

    [NativeMediaFact("keyframes")]
    public async Task TogglePlaybackPlaysAdvancesAndStopsKeepingTheFrame()
    {
        using var headless = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await headless.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(new LocalizationService());
            var configuration = new MemoryConfiguration();
            var vm = CreateViewModel(configuration);
            vm.VideoPath = Path.Combine(NativeTestEnvironment.FixtureDirectory("keyframes"), "fixed.mp4");
            var load = typeof(MainWindowViewModel).GetMethod("LoadVideoAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            try
            {
                Assert.True(await (Task<bool>)load.Invoke(vm, new object?[] { null })!);
                Assert.True(vm.IsVideoInitialized);
                Assert.True(vm.Playback.ToggleCommand.CanExecute(null));
                Assert.False(vm.Playback.IsActive);

                // 模拟按钮绑定：CanExecute 依赖 CanExecuteChanged 事件重查，
                // 加载完成后必须收到通知，否则按钮停留在禁用态。
                vm.Playback.ToggleCommand.Execute(null);
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (!vm.Playback.IsPlaying && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(30);
                    Dispatcher.UIThread.RunJobs();
                }
                Assert.True(vm.Playback.IsPlaying);
                Assert.True(vm.Playback.IsActive);

                double timeWhilePlaying = -1;
                deadline = DateTime.UtcNow.AddSeconds(10);
                while (timeWhilePlaying < 0.3 && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(50);
                    Dispatcher.UIThread.RunJobs();
                    timeWhilePlaying = vm.Preview.CurrentTime;
                }
                Assert.True(timeWhilePlaying >= 0.3, $"播放时间未推进：{timeWhilePlaying}");
                Assert.NotNull(vm.Preview.DecodedBitmap);
                await WaitForAsync(() => vm.Playback.FpsText != "— FPS");
                Assert.NotEqual("— FPS", vm.Playback.FpsText);

                // 再次触发 = 停止播放；画面与显示时间保留。
                var pausedTime = vm.Preview.CurrentTime;
                var pausedBitmap = vm.Preview.DecodedBitmap;
                while (!vm.Playback.ToggleCommand.CanExecute(null))
                {
                    await Task.Delay(30);
                    Dispatcher.UIThread.RunJobs();
                }
                vm.Playback.ToggleCommand.Execute(null);
                Assert.False(vm.Playback.IsActive);
                Assert.Equal("— FPS", vm.Playback.FpsText);
                Assert.Equal(pausedTime, vm.Preview.CurrentTime, 6);
                Assert.Same(pausedBitmap, vm.Preview.DecodedBitmap);
                Assert.True(vm.Playback.ToggleCommand.CanExecute(null));
                var retained = vm.Playback.Session;
                Assert.NotNull(retained);
                await vm.Playback.ToggleCommand.ExecuteAsync(null);
                Assert.Same(retained, vm.Playback.Session);
                await vm.Playback.ToggleCommand.ExecuteAsync(null);
                configuration.CurrentConfig.HardwareDecodingDevice = "d3d11va:changed";
                await vm.Playback.ToggleCommand.ExecuteAsync(null);
                var replaced = Assert.IsType<TSCutter.GUI.Player.PlaybackSession>(vm.Playback.Session);
                Assert.NotSame(retained, replaced);
                Assert.Equal(configuration.CurrentConfig.HardwareDecodingDevice, replaced.HardwareDecodingDevice);
                return true;
            }
            finally
            {
                var close = typeof(MainWindowViewModel).GetMethod("ClearVars",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                close?.Invoke(vm, null);
            }
        }, System.Threading.CancellationToken.None);
    }

    [NativeMediaFact("keyframes")]
    public async Task RepeatedPlaybackAndKeyframeNavigation()
    {
        using var headless = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await headless.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var vm = CreateViewModel();
            vm.VideoPath = Path.Combine(NativeTestEnvironment.FixtureDirectory("keyframes"), "fixed.mp4");
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            try
            {
                Assert.True(await (Task<bool>)typeof(MainWindowViewModel).GetMethod("LoadVideoAsync", flags)!.Invoke(vm, [null])!);
                for (var cycle = 0; cycle < 20; cycle++)
                {
                    if (cycle % 5 == 0)
                    {
                        await vm.Playback.ToggleCommand.ExecuteAsync(null);
                        await WaitForAsync(() => vm.Playback.IsPlaying);
                        Assert.True(vm.Playback.IsPlaying);
                        await Task.Delay(100);
                    }
                    if (vm.Preview.CurrentTime >= vm.Preview.DurationMax / 2)
                        await vm.Preview.SeekToTimeAndDrawFrameAsync(TimeSpan.Zero);
                    var before = vm.Preview.CurrentTime;
                    await vm.Preview.DrawNextFrameAsync();
                    Assert.True(vm.Preview.CurrentTime > before, $"Cycle {cycle}: {before} -> {vm.Preview.CurrentTime}");
                    Dispatcher.UIThread.RunJobs();
                }
                return true;
            }
            finally
            {
                vm.Close();
                await (vm.Preview.DisposalTask).WaitAsync(TimeSpan.FromSeconds(10));
            }
        }, System.Threading.CancellationToken.None);
    }

    [NativeMediaFact("keyframes")]
    public async Task TimelineScrubResumesPlaybackOnlyWhenPlaying()
    {
        using var headless = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await headless.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(new LocalizationService());
            var vm = CreateViewModel();
            vm.VideoPath = Path.Combine(NativeTestEnvironment.FixtureDirectory("keyframes"), "fixed.mp4");
            var load = typeof(MainWindowViewModel).GetMethod("LoadVideoAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            try
            {
                Assert.True(await (Task<bool>)load.Invoke(vm, new object?[] { null })!);

                // 真实导航操作后，绑定按钮也应重新变为可用；不能只测试空的 Begin/End。
                var button = new Avalonia.Controls.Button { Command = vm.Playback.ToggleCommand };
                await vm.Preview.SeekToTimeAndDrawFrameAsync(TimeSpan.FromSeconds(2.5));
                Dispatcher.UIThread.RunJobs();
                Assert.True(button.IsEffectivelyEnabled);
                Assert.True(vm.Playback.ToggleCommand.CanExecute(null));

                // 未在播放时拖动：结束后保持暂停，且仍可再次开始播放。
                vm.Playback.BeginTimelineScrub();
                Assert.False(vm.Playback.IsActive);
                vm.Playback.EndTimelineScrub();
                await Task.Delay(150);
                Dispatcher.UIThread.RunJobs();
                Assert.False(vm.Playback.IsActive);
                Assert.True(vm.Playback.ToggleCommand.CanExecute(null), "拖动后播放按钮应可用");
                Assert.True(button.IsEffectivelyEnabled);
                vm.Playback.ToggleCommand.Execute(null);
                await WaitForAsync(() => vm.Playback.IsPlaying);
                Assert.True(vm.Playback.IsPlaying, "拖动后应能重新开始播放");
                vm.Playback.ToggleCommand.Execute(null);
                await WaitForAsync(() => !vm.Playback.IsActive);

                // 播放中拖动：结束后从新位置恢复播放。
                vm.Playback.ToggleCommand.Execute(null);
                var deadline = DateTime.UtcNow.AddSeconds(8);
                while (!vm.Playback.IsPlaying && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(30);
                    Dispatcher.UIThread.RunJobs();
                }
                Assert.True(vm.Playback.IsPlaying);

                vm.Playback.BeginTimelineScrub();
                Assert.False(vm.Playback.IsActive);
                await vm.Preview.Scrub.CompleteAsync();
                await vm.Preview.SeekToTimeAndDrawFrameAsync(TimeSpan.FromSeconds(3.5));
                vm.Playback.EndTimelineScrub();
                deadline = DateTime.UtcNow.AddSeconds(8);
                while (!vm.Playback.IsPlaying && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(30);
                    Dispatcher.UIThread.RunJobs();
                }
                Assert.True(vm.Playback.IsPlaying);
                return true;
            }
            finally
            {
                vm.Playback.Stop();
                var close = typeof(MainWindowViewModel).GetMethod("ClearVars",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                close?.Invoke(vm, null);
            }
        }, System.Threading.CancellationToken.None);
    }

    [NativeMediaFact("keyframes")]
    public async Task ClosingWhileNavigationWaitsForPauseDiscardsTheOldSeek()
    {
        using var headless = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await headless.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var vm = CreateViewModel();
            vm.VideoPath = Path.Combine(NativeTestEnvironment.FixtureDirectory("keyframes"), "fixed.mp4");
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var load = typeof(MainWindowViewModel).GetMethod("LoadVideoAsync", flags)!;
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task navigation = Task.CompletedTask;
            try
            {
                Assert.True(await (Task<bool>)load.Invoke(vm, [null])!);
                // 固定暂停尚未完成的时刻，无需依赖声卡停止速度或线程调度。
                vm.Playback.PauseTask = paused.Task;
                navigation = vm.Preview.SeekToTimeAsync(TimeSpan.FromSeconds(2));
                Assert.False(navigation.IsCompleted);
                Assert.True(vm.Preview.IsDecoding);
                vm.Close();
                var disposal = vm.Preview.DisposalTask;
                Assert.False(disposal.IsCompleted);
                paused.TrySetResult();
                await navigation.WaitAsync(TimeSpan.FromSeconds(5));
                await disposal.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(vm.Preview.IsDecoding);
                Assert.False(vm.IsVideoInitialized);
                return true;
            }
            finally
            {
                paused.TrySetResult();
                try { await navigation; }
                finally { vm.Close(); }
            }
        }, System.Threading.CancellationToken.None);
    }

    [NativeMediaFact("remux")]
    public async Task MarkAfterPlaybackSnapsToACompatibleKeyframe()
    {
        using var headless = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await headless.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(new LocalizationService());
            var vm = CreateViewModel();
            var path = Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "hdr.mp4");
            vm.VideoPath = path;
            var load = typeof(MainWindowViewModel).GetMethod("LoadVideoAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            try
            {
                Assert.True(await (Task<bool>)load.Invoke(vm, new object?[] { null })!);
                vm.Playback.ToggleCommand.Execute(null);
                var deadline = DateTime.UtcNow.AddSeconds(8);
                while (vm.Preview.CurrentTime < 0.4 && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(30);
                    Dispatcher.UIThread.RunJobs();
                }
                Assert.True(vm.Preview.CurrentTime >= 0.4);
                vm.Playback.ToggleCommand.Execute(null);
                await WaitForAsync(() => !vm.Playback.IsActive);

                var pausedTime = vm.Preview.CurrentTime;
                Assert.True(vm.Preview.HasHdr);
                vm.Preview.ToggleSdrToneMappingCommand.Execute(null);
                await vm.Preview.ToneMappingRefresh;
                Assert.Equal(pausedTime, vm.Preview.CurrentTime, 6);
                vm.Preview.ToggleSdrToneMappingCommand.Execute(null);
                await vm.Preview.ToneMappingRefresh;
                Assert.Equal(pausedTime, vm.Preview.CurrentTime, 6);

                // 播放画面标记（I 键路径）：起点吸附到合法关键帧并显示对齐后的画面。
                await vm.MarkClipStartShortcutCommand.ExecuteAsync(null);
                Assert.NotEmpty(vm.Clips);
                var clip = vm.Clips[0];

                using var reference = TSCutter.FFmpeg.FormatContext.OpenInputUrl(path);
                reference.LoadStreamInfo();
                var videoIndex = reference.GetVideoStream().Index;
                var keyframes = reference.ReadPackets().Where(packet => packet.StreamIndex == videoIndex && (packet.Flags & 1) != 0)
                    .Select(packet => packet.Pts).ToArray();
                Assert.Contains(clip.StartPts, keyframes);
                Assert.Equal(clip.StartTime, vm.Preview.CurrentTime, 3);
                return true;
            }
            finally
            {
                vm.Playback.Stop();
                var close = typeof(MainWindowViewModel).GetMethod("ClearVars",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                close?.Invoke(vm, null);
            }
        }, System.Threading.CancellationToken.None);
    }
}
