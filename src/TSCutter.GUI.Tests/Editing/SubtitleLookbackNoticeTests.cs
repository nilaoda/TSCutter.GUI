using System.Diagnostics;
using Avalonia.Headless;
using Splat;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.GUI.Tests.UI;
using TSCutter.GUI.ViewModels.Editing;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

[Collection("Avalonia UI")]
public sealed class SubtitleLookbackNoticeTests
{
    [Fact]
    public void QuickReadsAreNotAnnounced()
    {
        var progress = new Recorder();
        using (SubtitleLookbackNotice.Begin(progress, TimeSpan.FromMinutes(1)))
        {
        }
        Assert.Empty(progress.Values);
        Assert.Null(SubtitleLookbackNotice.Begin(null));
    }

    [Fact]
    public void SlowReadsAreAnnouncedOnceAndCleared()
    {
        var progress = new Recorder();
        var notice = SubtitleLookbackNotice.Begin(progress, TimeSpan.Zero)!;
        Assert.True(progress.Shown.Wait(TimeSpan.FromSeconds(30)));
        notice.Dispose();
        notice.Dispose();
        Assert.Equal([true, false], progress.Values);
    }

    [Fact]
    public async Task ConsecutiveReadsKeepTheMessageWithoutFlicker()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            new App().Initialize();
            var output = new OutputWindowViewModel();
            var speed = output.SpeedStr;
            var changes = 0;
            output.PropertyChanged += (_, e) => changes += e.PropertyName == nameof(output.IsReadingSubtitles) ? 1 : 0;

            var started = Stopwatch.GetTimestamp();
            _ = output.ShowSubtitleLookbackAsync(true);
            Assert.NotEqual(speed, output.SpeedStr);
            var first = output.ShowSubtitleLookbackAsync(false);
            // 上一段刚读完，下一段又开始读取：说明一直显示。
            _ = output.ShowSubtitleLookbackAsync(true);
            await first;
            Assert.True(output.IsReadingSubtitles);
            await output.ShowSubtitleLookbackAsync(false);

            Assert.False(output.IsReadingSubtitles);
            Assert.Equal(speed, output.SpeedStr);
            Assert.Equal(2, changes);
            Assert.True(Stopwatch.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(500));
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public void PercentUpdatesDoNotClearTheMessage()
    {
        var reports = new List<(double, bool)>();
        var progress = new ClipTaskProgress((percent, reading) => reports.Add((percent, reading)));
        progress.Report(10);
        ((IProgress<bool>)progress).Report(true);
        progress.Report(11);
        ((IProgress<bool>)progress).Report(false);
        Assert.Equal([(10, false), (10, true), (11, true), (11, false)], reports);
    }

    [Fact]
    public void FailingReceiverDoesNotStopTheProgram()
    {
        using var called = new ManualResetEventSlim();
        var notice = SubtitleLookbackNotice.Begin(new Failing(called), TimeSpan.Zero)!;
        Assert.True(called.Wait(TimeSpan.FromSeconds(30)));
        notice.Dispose();
    }

    private sealed class Failing(ManualResetEventSlim called) : IProgress<bool>
    {
        public void Report(bool value)
        {
            called.Set();
            throw new IOException();
        }
    }

    private sealed class Recorder : IProgress<bool>
    {
        public List<bool> Values { get; } = [];
        public ManualResetEventSlim Shown { get; } = new();

        public void Report(bool value)
        {
            Values.Add(value);
            if (value)
                Shown.Set();
        }
    }
}
