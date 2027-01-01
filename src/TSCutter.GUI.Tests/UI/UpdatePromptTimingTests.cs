using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using TSCutter.GUI.Services.Application;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

[Collection("Avalonia UI")]
public sealed class UpdatePromptTimingTests
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    [Fact]
    public Task PromptWaitsForOtherWindowsWorkAndInput() => RunAsync(async (main, time) =>
    {
        var busy = false;
        var hasVideo = false;
        Window? dialog = null;
        var timing = new UpdatePromptTiming(main, () => dialog is null ? [main] : [main, dialog], () => busy, () => hasVideo, time);
        var wait = timing.WaitAsync(() => false);

        // 开着别的窗口时一直不提示，关闭后重新计时。
        dialog = new Window();
        dialog.Show(main);
        Assert.False(await AdvanceAsync(60));
        dialog.Close();
        main.Activate();
        Assert.False(await AdvanceAsync(2));

        busy = true;
        Assert.False(await AdvanceAsync(60));
        busy = false;
        Assert.False(await AdvanceAsync(2));

        // 打开视频后，鼠标和键盘操作都会让等待重新开始。
        hasVideo = true;
        Assert.False(await AdvanceAsync(25));
        main.MouseMove(new Avalonia.Point(20, 20));
        Assert.False(await AdvanceAsync(25));
        main.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        Assert.False(await AdvanceAsync(25));
        Assert.True(await AdvanceAsync(10));
        Assert.True(await wait);

        async Task<bool> AdvanceAsync(int seconds)
        {
            for (var second = 0; second < seconds && !wait.IsCompleted; second++)
            {
                time.Advance(Second);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            }
            return wait.IsCompleted;
        }
    });

    /// <summary>用户已自行检查更新，或主窗口已关闭时，不再提示。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task WaitEndsWithoutPrompt(bool cancel) => RunAsync(async (main, time) =>
    {
        var cancelled = false;
        var wait = new UpdatePromptTiming(main, () => [main], () => false, () => false, time).WaitAsync(() => cancelled);
        Assert.False(wait.IsCompleted);
        if (cancel)
            cancelled = true;
        else
            main.Close();
        time.Advance(UpdatePromptTiming.QuietPeriod);
        Assert.False(await wait);
    });

    private static async Task RunAsync(Func<Window, ManualTime, Task> test)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var main = new Window { Width = 200, Height = 100 };
            main.Show();
            main.Activate();
            Dispatcher.UIThread.RunJobs();
            await test(main, new ManualTime());
            return true;
        }, CancellationToken.None);
    }

    /// <summary>由测试推进的时钟，计时器在推进时触发。</summary>
    private sealed class ManualTime : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private long _now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _now;

        public void Advance(TimeSpan value)
        {
            _now += value.Ticks;
            foreach (var timer in _timers.Where(timer => timer.Due <= _now).ToArray())
            {
                _timers.Remove(timer);
                timer.Callback(timer.State);
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state) { Due = _now + dueTime.Ticks };
            _timers.Add(timer);
            return timer;
        }

        private sealed class ManualTimer(ManualTime owner, TimerCallback callback, object? state) : ITimer
        {
            public TimerCallback Callback => callback;
            public object? State => state;
            public long Due { get; init; }
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;
            public void Dispose() => owner._timers.Remove(this);
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
