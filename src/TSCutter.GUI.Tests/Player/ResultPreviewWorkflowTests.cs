using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Splat;
using TSCutter.GUI.Controls;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.UI;
using TSCutter.GUI.ViewModels;
using TSCutter.GUI.ViewModels.Preview;
using TSCutter.GUI.Views;
using Xunit;

namespace TSCutter.GUI.Tests.Player;

/// <summary>
/// 预览成片的完整流程：连续播放导出内容、跳过其余部分，按接缝移动、只看接缝、回到切点，以及编辑操作的限制和退出条件。
/// 素材每秒 12 帧，关键帧间隔 1 秒。
/// </summary>
[Collection("Avalonia UI")]
public sealed class ResultPreviewWorkflowTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const double Frame = 1 / 12.0;

    public class UnusedDialogs : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) => null;
    }

    private sealed class MemoryConfiguration : IConfigurationService
    {
        public AppConfig CurrentConfig { get; } = new() { PreferHardwareDecoding = false };
        public void Load() { }
        public void Save() { }
        public void ApplyTheme(string theme) { }
        public void ApplyLanguage(string language) { }
    }

    private static async Task WaitForAsync(Func<bool> condition, int timeoutMs = 15000)
    {
        var watch = Stopwatch.StartNew();
        while (!condition() && watch.ElapsedMilliseconds < timeoutMs)
        {
            await Task.Delay(15);
            Dispatcher.UIThread.RunJobs();
        }
        Assert.True(condition());
    }

    private static async Task RunAsync(Func<MainWindowViewModel, Task> test)
    {
        using var headless = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await headless.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            locale.SwitchLanguage("zh-CN");
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            var vm = new MainWindowViewModel(new DialogService(DispatchProxy.Create<IDialogManager, UnusedDialogs>()),
                new MemoryConfiguration());
            vm.Playback.Muted = true;
            vm.VideoPath = Path.Combine(NativeTestEnvironment.FixtureDirectory("keyframes"), "fixed.mp4");
            try
            {
                Assert.True(await (Task<bool>)typeof(MainWindowViewModel).GetMethod("LoadVideoAsync", Private)!.Invoke(vm, [null])!);
                Assert.False(vm.ResultPreview.StartCommand.CanExecute(null));
                await test(vm);
                return true;
            }
            finally { typeof(MainWindowViewModel).GetMethod("ClearVars", Private)!.Invoke(vm, null); }
        }, CancellationToken.None);
    }

    /// <summary>按界面操作标记一段：定位到关键帧后标记起点和终点。</summary>
    private static async Task<PickedClip> MarkAsync(MainWindowViewModel vm, int start, int end)
    {
        await vm.Preview.SeekToTimeAndDrawFrameAsync(TimeSpan.FromSeconds(start));
        await vm.AddClipCommand.ExecuteAsync(null);
        await vm.Preview.SeekToTimeAndDrawFrameAsync(TimeSpan.FromSeconds(end));
        await vm.MarkClipEndCommand.ExecuteAsync(null);
        var clip = vm.SelectedClip!;
        Assert.Equal((start, end), (clip.StartTime, clip.EndTime));
        return clip;
    }

    /// <summary>进入预览：停在成片的第一个画面，不自动播放。</summary>
    private static async Task PreviewPausedAsync(MainWindowViewModel vm)
    {
        await vm.ResultPreview.StartCommand.ExecuteAsync(null);
        Assert.True(vm.ResultPreview.IsActive);
        Assert.False(vm.Playback.IsActive);
        Assert.Equal(vm.ResultPreview.Ranges![0].Start, vm.Preview.CurrentTime, 2);
        Assert.Equal(0, vm.ResultPreview.DisplayedTime, 2);
    }

    private static object? Session(MainWindowViewModel vm) => vm.Playback.Session;

    private static List<double> RecordTimes(MainWindowViewModel vm)
    {
        var times = new List<double>();
        ((INotifyPropertyChanged)vm.Preview).PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(VideoPreviewViewModel.CurrentTime))
                times.Add(vm.Preview.CurrentTime);
        };
        return times;
    }

    [NativeMediaFact("keyframes")]
    public Task PlaysOnlyTheExportedPartsAndStopsAtTheEnd() => RunAsync(async vm =>
    {
        await MarkAsync(vm, 8, 9);
        await MarkAsync(vm, 2, 3);
        await MarkAsync(vm, 5, 6);
        await PreviewPausedAsync(vm);
        var times = RecordTimes(vm);
        var active = new List<bool>();
        ((INotifyPropertyChanged)vm.Playback).PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PlaybackViewModel.IsStarting) && times.Count > 0)
                active.Add(!vm.Playback.IsStarting);
        };

        await vm.Playback.ToggleCommand.ExecuteAsync(null);

        Assert.True(vm.ResultPreview.IsActive);
        Assert.Equal(3 * (1 + Frame), vm.ResultPreview.DisplayedDuration, 3);
        await WaitForAsync(() => !vm.Playback.IsActive);
        // 每段包含终点画面，段与段之间没有播放任何其他画面。
        var expected = new[] { 2, 5, 8 }.SelectMany(start => Enumerable.Range(0, 13).Select(index => start + index * Frame)).ToArray();
        Assert.All(times, time => Assert.Contains(expected, frame => Math.Abs(frame - time) < 0.002));
        Assert.Equal([2, 5, 8], times.Select(time => (int)Math.Floor((time - 2 + 0.001) / 3) * 3 + 2).Distinct());
        Assert.Equal(9, times[^1], 3);
        Assert.Equal(times.Order(), times);
        Assert.DoesNotContain(false, active);
        Assert.Equal(vm.ResultPreview.DisplayedDuration - Frame, vm.ResultPreview.DisplayedTime, 3);
        Assert.True(vm.ResultPreview.IsActive);

        // 播完后再次播放从头开始。
        times.Clear();
        await vm.Playback.ToggleCommand.ExecuteAsync(null);
        await WaitForAsync(() => times.Count > 0);
        Assert.Equal(2, times[0], 3);
        vm.ResultPreview.ExitCommand.Execute(null);
        Assert.False(vm.ResultPreview.IsActive);
        Assert.False(vm.Playback.IsActive);
        Assert.Equal(vm.Preview.CurrentTime, vm.ResultPreview.DisplayedTime);
    });

    [NativeMediaFact("keyframes")]
    public Task JointsCanBeVisitedPlayedAloneAndAdjusted() => RunAsync(async vm =>
    {
        // 删除 [4,5) 与 [9,10)：接缝在成片的第 4 秒和第 8 秒。
        var first = await MarkAsync(vm, 4, 5);
        var second = await MarkAsync(vm, 9, 10);
        vm.IsRemoveMode = true;
        await PreviewPausedAsync(vm);
        Assert.Equal(10, vm.ResultPreview.DisplayedDuration, 3);

        await vm.ResultPreview.NextJointCommand.ExecuteAsync(null);
        Assert.Equal(1, vm.Preview.CurrentTime, 2);
        Assert.Equal(1, vm.ResultPreview.ActiveJoint);
        await vm.ResultPreview.NextJointCommand.ExecuteAsync(null);
        // 第二个接缝前 3 秒：成片 5 秒，对应原片 6 秒。
        Assert.Equal(6, vm.Preview.CurrentTime, 2);
        Assert.Equal(5, vm.ResultPreview.DisplayedTime, 2);
        // 离第一个接缝更近，但显示的是刚跳到的接缝；直接定位到同一位置时取较近的。
        Assert.Equal(2, vm.ResultPreview.ActiveJoint);
        await vm.ResultPreview.SeekSourceTimeAsync(6);
        Assert.Equal(1, vm.ResultPreview.ActiveJoint);
        Assert.False(vm.ResultPreview.NextJointCommand.CanExecute(null));
        await vm.ResultPreview.PreviousJointCommand.ExecuteAsync(null);
        Assert.Equal(1, vm.Preview.CurrentTime, 2);

        // 删除的部分不可停留，点到那里时显示其后的第一个画面。
        await vm.ResultPreview.SeekSourceTimeAsync(4.5);
        Assert.Equal(5, vm.Preview.CurrentTime, 2);
        Assert.Equal(4, vm.ResultPreview.DisplayedTime, 2);
        // 不在关键帧上的位置也精确显示。
        await vm.ResultPreview.SeekSourceTimeAsync(3.75);
        Assert.Equal(3.75, vm.Preview.CurrentTime, 2);
        Assert.True(vm.ResultPreview.IsActive);

        // 停在接缝之前时回到删除范围的起点，之后时回到它的终点。
        Assert.True(vm.ResultPreview.AdjustJointCommand.CanExecute(null));
        await vm.ResultPreview.AdjustJointCommand.ExecuteAsync(null);
        Assert.False(vm.ResultPreview.IsActive);
        Assert.Same(first, vm.SelectedClip);
        Assert.Equal(4, vm.Preview.CurrentTime, 2);
        await PreviewPausedAsync(vm);
        await vm.ResultPreview.SeekSourceTimeAsync(10.5);
        await vm.ResultPreview.AdjustJointCommand.ExecuteAsync(null);
        Assert.Same(second, vm.SelectedClip);
        Assert.Equal(10, vm.Preview.CurrentTime, 2);

        // 只看接缝：接缝之前从 3 秒前开始，两段之间较短时整段播放。
        vm.ResultPreview.JointsOnly = true;
        await PreviewPausedAsync(vm);
        var times = RecordTimes(vm);
        await vm.Playback.ToggleCommand.ExecuteAsync(null);
        await WaitForAsync(() => !vm.Playback.IsActive);
        Assert.Equal(1, times[0], 2);
        Assert.DoesNotContain(times, time => time is >= 3.999 and < 4.99 or >= 8.999 and < 9.99);
        Assert.Contains(times, time => time > 11);
    });

    [NativeMediaFact("keyframes")]
    public Task SeekingToTheEndStaysThereAndPlaybackAfterExitIsNotLimited() => RunAsync(async vm =>
    {
        await MarkAsync(vm, 2, 3);
        await MarkAsync(vm, 5, 6);
        await PreviewPausedAsync(vm);
        // 全屏进度条拖到末尾、点击时间轴上最后一段之后，都停在成片的最后一个画面。
        await vm.ResultPreview.SeekDisplayedTimeAsync(vm.ResultPreview.DisplayedDuration);
        Assert.Equal(6, vm.Preview.CurrentTime, 2);
        await vm.ResultPreview.SeekSourceTimeAsync(2);
        Assert.Equal(2, vm.Preview.CurrentTime, 2);
        await vm.ResultPreview.SeekSourceTimeAsync(11);
        Assert.Equal(6, vm.Preview.CurrentTime, 2);
        // 段内最后一个画面显示期间的位置仍属于这一段，不会显示段外的画面。
        await vm.ResultPreview.SeekDisplayedTimeAsync(1 + Frame * 0.7);
        Assert.Equal(3, vm.Preview.CurrentTime, 2);
        Assert.True(vm.ResultPreview.IsActive);

        // 正在播放时拖到末尾：停在那里，不从头重播。
        await vm.ResultPreview.SeekSourceTimeAsync(2);
        await vm.Playback.ToggleCommand.ExecuteAsync(null);
        await WaitForAsync(() => vm.Playback.IsPlaying);
        vm.Playback.BeginTimelineScrub();
        await vm.Preview.Scrub.CompleteAsync();
        await vm.ResultPreview.SeekDisplayedTimeAsync(vm.ResultPreview.DisplayedDuration);
        vm.Playback.EndTimelineScrub();
        Assert.False(vm.Playback.IsActive);
        Assert.Equal(6, vm.Preview.CurrentTime, 2);

        // 退出后继续播放原片，不再止于预览中那一段的终点。
        await vm.ResultPreview.SeekSourceTimeAsync(2);
        await vm.Playback.ToggleCommand.ExecuteAsync(null);
        await WaitForAsync(() => vm.Playback.IsPlaying && vm.Preview.CurrentTime > 2);
        vm.ResultPreview.ExitCommand.Execute(null);
        await WaitForAsync(() => vm.Playback.CanToggle);
        await vm.Playback.ToggleCommand.ExecuteAsync(null);
        await WaitForAsync(() => vm.Preview.CurrentTime > 3.4);
        Assert.True(vm.Playback.IsActive);
        await vm.Playback.ToggleCommand.ExecuteAsync(null);
    });

    [NativeMediaFact("keyframes")]
    public Task ClicksDuringASeekTakeEffectOnceItFinishes() => RunAsync(async vm =>
    {
        await MarkAsync(vm, 1, 3);
        await MarkAsync(vm, 6, 8);
        // 按钮在定位期间保持可用，此时点击要等画面就绪后生效，不能被忽略。
        var seek = vm.ResultPreview.SeekSourceTimeAsync(5);
        Assert.True(vm.Preview.IsDecoding);
        Assert.True(vm.ResultPreview.StartCommand.CanExecute(null));
        await vm.ResultPreview.StartCommand.ExecuteAsync(null);
        await seek;
        Assert.True(vm.ResultPreview.IsActive);

        await vm.ResultPreview.GoToJointAsync(0);
        Assert.True(vm.ResultPreview.AdjustJointCommand.CanExecute(null));
        seek = vm.ResultPreview.GoToJointAsync(0);
        await vm.ResultPreview.AdjustJointCommand.ExecuteAsync(null);
        await seek;
        Assert.False(vm.ResultPreview.IsActive);
        Assert.Same(vm.Clips[0], vm.SelectedClip);
    });

    [NativeMediaFact("keyframes")]
    public Task PreviewButtonsFollowEveryChangeOfTheirAvailability() => RunAsync(async vm =>
    {
        // 按钮只在收到通知时重新取值，记录下它们实际显示的可用状态。
        var commands = new (string Name, ICommand Command)[]
        {
            ("start", vm.ResultPreview.StartCommand), ("adjust", vm.ResultPreview.AdjustJointCommand),
            ("previous", vm.ResultPreview.PreviousJointCommand), ("next", vm.ResultPreview.NextJointCommand)
        };
        var shown = commands.ToDictionary(item => item.Name, item => item.Command.CanExecute(null));
        // 每次变化都会重画按钮，记录下来检查是否闪烁。
        var changes = new List<string>();
        foreach (var (name, command) in commands)
            command.CanExecuteChanged += (_, _) =>
            {
                if (shown[name] == command.CanExecute(null))
                    return;
                shown[name] = !shown[name];
                changes.Add(name);
            };
        void AssertCurrent(string step)
        {
            Dispatcher.UIThread.RunJobs();
            foreach (var (name, command) in commands)
                Assert.True(command.CanExecute(null) == shown[name], $"{step}: {name} shows {shown[name]}");
        }
        // 连续拖动经过各个位置，最后停在指定时间；期间按钮不变化。
        async Task ScrubAsync(double time)
        {
            changes.Clear();
            for (var round = 0; round < 3; round++)
            {
                vm.Playback.BeginTimelineScrub();
                vm.Preview.Scrub.Begin();
                foreach (var passed in new[] { 0.5, 2, 5, 7, 10 })
                {
                    vm.Preview.Scrub.Request(passed);
                    await Task.Delay(20);
                    Dispatcher.UIThread.RunJobs();
                }
                await vm.Preview.Scrub.CompleteAsync();
                await vm.ResultPreview.SeekSourceTimeAsync(time);
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(changes);
                vm.Playback.EndTimelineScrub();
                AssertCurrent("scrub released");
                Assert.DoesNotContain("start", changes);
                changes.Clear();
            }
        }

        await MarkAsync(vm, 1, 3);
        AssertCurrent("first clip");
        await MarkAsync(vm, 6, 8);
        AssertCurrent("second clip");
        Assert.True(shown["start"]);

        // 暂停和播放时拖动时间轴。
        await ScrubAsync(4);
        AssertCurrent("scrubbed");
        Assert.True(shown["start"]);
        await vm.Playback.ToggleCommand.ExecuteAsync(null);
        await WaitForAsync(() => vm.Playback.IsPlaying);
        AssertCurrent("playing");
        await ScrubAsync(5);
        await WaitForAsync(() => vm.Playback.IsPlaying);
        AssertCurrent("scrubbed while playing");
        await vm.Playback.ToggleCommand.ExecuteAsync(null);
        AssertCurrent("paused");
        await vm.PrepareForPickerAsync();
        AssertCurrent("dialog");
        Assert.True(shown["start"]);

        // 修改切点、撤销、切换编辑的片段和导出方式。
        await vm.Preview.SeekToTimeAndDrawFrameAsync(TimeSpan.FromSeconds(9));
        await vm.MarkClipStartCommand.ExecuteAsync(null);
        AssertCurrent("start moved past the end");
        vm.UndoCommand.Execute(null);
        AssertCurrent("undone");
        vm.SelectClip(vm.Clips[0]);
        vm.ClipExport.Mode = ClipOutputMode.Separate;
        vm.IsRemoveMode = true;
        AssertCurrent("remove mode");
        vm.IsRemoveMode = false;
        vm.ClipExport.Mode = ClipOutputMode.Merge;
        AssertCurrent("merge");
        Assert.True(shown["start"]);

        // 预览期间播放、拖动和退出。
        await PreviewPausedAsync(vm);
        AssertCurrent("previewing");
        await vm.Playback.ToggleCommand.ExecuteAsync(null);
        await WaitForAsync(() => vm.Playback.IsPlaying);
        AssertCurrent("previewing and playing");
        await vm.Playback.ToggleCommand.ExecuteAsync(null);
        AssertCurrent("preview paused");
        await ScrubAsync(7);
        AssertCurrent("preview scrubbed");
        await vm.ResultPreview.PreviousJointCommand.ExecuteAsync(null);
        AssertCurrent("joint");
        vm.ResultPreview.ExitCommand.Execute(null);
        AssertCurrent("exited");
        Assert.True(shown["start"]);
    });

    [NativeMediaFact("keyframes")]
    public Task FileDialogsReleasePlaybackAndKeepThePosition() => RunAsync(async vm =>
    {
        await MarkAsync(vm, 1, 3);
        await MarkAsync(vm, 6, 8);
        await PreviewPausedAsync(vm);
        await vm.Playback.ToggleCommand.ExecuteAsync(null);
        await WaitForAsync(() => vm.Playback.IsPlaying && vm.Preview.CurrentTime > 1.2);
        await vm.Playback.ToggleCommand.ExecuteAsync(null);
        object? Upcoming() => vm.Playback.Upcoming;
        Assert.NotNull(Session(vm));
        // 第一段只有几秒，暂停时下一段也已经在准备。
        Assert.NotNull(Upcoming());
        var time = vm.Preview.CurrentTime;

        // 暂停后打开对话框：两套播放占用的设备都已释放，画面仍停在原处，也没有退出预览。
        await vm.PrepareForPickerAsync();
        Assert.Null(Session(vm));
        Assert.Null(Upcoming());
        Assert.True(vm.Playback.StopTask.IsCompleted);
        Assert.True(vm.ResultPreview.IsActive);
        Assert.Equal(time, vm.Preview.CurrentTime);
        Assert.NotNull(vm.Preview.DecodedBitmap);

        // 关闭对话框后从原处继续播放成片。
        var times = RecordTimes(vm);
        await vm.Playback.ToggleCommand.ExecuteAsync(null);
        await WaitForAsync(() => vm.Preview.CurrentTime > 6);
        // 重新显示的同一画面不算时间变化，记录可能从下一帧开始。
        Assert.InRange(times[0], time - 0.002, time + Frame + 0.002);
        Assert.DoesNotContain(times, value => value is > 3.01 and < 5.99);
        // 正在播放时打开对话框会停下。
        await vm.PrepareForPickerAsync();
        Assert.False(vm.Playback.IsActive);
        Assert.Null(Session(vm));
        vm.ResultPreview.ExitCommand.Execute(null);

        // 播放单个片段时暂停，关闭对话框后继续播放，仍止于片段的终点。
        await vm.Playback.PlayClipCommand.ExecuteAsync(null);
        await WaitForAsync(() => vm.Playback.IsPlaying && vm.Preview.CurrentTime is > 6.2 and < 7.5);
        await vm.Playback.ToggleCommand.ExecuteAsync(null);
        await vm.PrepareForPickerAsync();
        await vm.Playback.ToggleCommand.ExecuteAsync(null);
        await WaitForAsync(() => !vm.Playback.IsActive);
        Assert.Equal(8, vm.Preview.CurrentTime, 2);
    });

    [NativeMediaFact("keyframes")]
    public Task EditingIsBlockedAndChangesLeaveThePreview() => RunAsync(async vm =>
    {
        var first = await MarkAsync(vm, 1, 2);
        var second = await MarkAsync(vm, 6, 8);
        await PreviewPausedAsync(vm);
        Assert.False(vm.AddClipCommand.CanExecute(null));
        Assert.False(vm.RemoveClipCommand.CanExecute(null));
        Assert.False(vm.MarkClipStartCommand.CanExecute(null));
        Assert.False(vm.UndoCommand.CanExecute(null));
        Assert.False(vm.ResultPreview.StartCommand.CanExecute(null));
        Assert.Equal(2, vm.ResultPreview.Ranges!.Count);
        // 逐个关键帧移动在预览时不起作用，不会走进不输出的部分。
        var time = vm.Preview.CurrentTime;
        await vm.Preview.DrawNextFrameAsync(5);
        Assert.Equal(time, vm.Preview.CurrentTime);

        // 分别导出时各文件依次播放，切换方式后成片不同则退出；内容相同则继续。
        vm.ClipExport.Mode = ClipOutputMode.Separate;
        Assert.True(vm.ResultPreview.IsActive);
        vm.SelectClip(first, KeyModifiers.Control);
        Assert.False(vm.ResultPreview.IsActive);
        Assert.Null(vm.ResultPreview.Ranges);
        Assert.True(vm.AddClipCommand.CanExecute(null));
        Assert.True(vm.UndoCommand.CanExecute(null));

        await PreviewPausedAsync(vm);
        Assert.False(vm.ResultPreview.HasJoints);
        // 用其他方式跳到不输出的画面时退出，跳到成片内时继续。
        await vm.Preview.SeekToTimeAndDrawFrameAsync(TimeSpan.FromSeconds(7));
        Assert.True(vm.ResultPreview.IsActive);
        await vm.Preview.SeekToTimeAndDrawFrameAsync(TimeSpan.FromSeconds(3));
        Assert.False(vm.ResultPreview.IsActive);
        Assert.Equal(3, vm.Preview.CurrentTime, 2);

        vm.SelectClip(second, KeyModifiers.Control);
        Assert.False(vm.ResultPreview.StartCommand.CanExecute(null));
    });

    [NativeMediaFact("keyframes")]
    public Task WindowShowsJointsAndEscapeLeavesThePreview() => RunAsync(async vm =>
    {
        await MarkAsync(vm, 1, 2);
        await MarkAsync(vm, 6, 8);
        var window = new MainWindow { DataContext = vm, Width = 1000, Height = 720 };
        try
        {
            window.Show();
            void Flush()
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }
            Flush();
            // 窄窗口放不下文字按钮时改为标记按钮旁的图标，两者只出现一个，各组按钮互不重叠。
            var button = window.FindControl<Button>("ResultPreviewButton")!;
            var compact = window.FindControl<Button>("CompactResultPreviewButton")!;
            Assert.True(button.IsEffectivelyVisible);
            Assert.False(compact.IsEffectivelyVisible);
            window.Width = window.MinWidth;
            foreach (var smart in new[] { false, true })
            {
                vm.ExportSettings.CutMode.IsFrameAccurateMode = smart;
                Flush();
                Assert.False(button.IsEffectivelyVisible);
                Assert.True(compact.IsEffectivelyVisible);
                double Left(Control control) => control.TranslatePoint(default, window)!.Value.X;
                var navigation = window.FindControl<StackPanel>("PlaybackNavigationControls")!;
                var mute = window.FindControl<Button>("PreviewMuteButton")!;
                Assert.True(Left(compact) + compact.Bounds.Width <= Left(navigation));
                Assert.True(Left(mute) + mute.Bounds.Width <= Left(window.FindControl<Button>("OutputModeButton")!));
            }
            vm.ExportSettings.CutMode.IsFrameAccurateMode = false;
            window.Width = 1000;
            Flush();
            var timeline = window.GetVisualDescendants().OfType<TimelineControl>().Single();
            Assert.Empty(timeline.GetJointMarkers());
            var bar = window.FindControl<Grid>("ResultPreviewBar")!;
            Assert.False(bar.IsVisible);
            await PreviewPausedAsync(vm);
            Flush();
            Assert.True(bar.IsEffectivelyVisible);
            Assert.True(window.FindControl<Button>("AdjustJointButton")!.IsEffectivelyVisible);
            Assert.False(window.FindControl<Button>("ResultPreviewButton")!.IsVisible);

            var marker = Assert.Single(timeline.GetJointMarkers());
            // 位于被跳过的 2 秒到 6 秒中间。
            Assert.InRange(marker.Bounds.Center.X / timeline.Bounds.Width, 4 / 12.0 - 0.03, 4 / 12.0 + 0.03);
            var point = timeline.TranslatePoint(marker.Bounds.Center, window)!.Value;
            await vm.ResultPreview.SeekSourceTimeAsync(7.5);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            await WaitForAsync(() => !vm.Preview.IsDecoding && Math.Abs(vm.Preview.CurrentTime - 1) < 0.01);
            Assert.False(vm.Playback.IsActive);

            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Flush();
            Assert.False(vm.ResultPreview.IsActive);
            Assert.False(bar.IsVisible);
            Assert.Empty(timeline.GetJointMarkers());
        }
        finally { window.Close(); }
    });
}
