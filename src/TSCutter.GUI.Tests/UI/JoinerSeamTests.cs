using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Splat;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Tests.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels.Editing;
using TSCutter.GUI.Views.Editing;
using Xunit;
using static TSCutter.GUI.ViewModels.Editing.JoinerWindowViewModel;

namespace TSCutter.GUI.Tests.UI;

[Collection("Avalonia UI")]
public sealed class JoinerSeamTests
{
    [NativeMediaTheory("frameaccurate")]
    [InlineData("mp4")]
    [InlineData("mkv")]
    [InlineData("ts")]
    public Task AppliedMarksMatchNumberedFramesInTheExport(string format) => RunAsync(async () =>
    {
        var path = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264." + format);
        var frames = FrameAccurateExportTests.Decode(path, out _);
        using var index = MediaClipIndex.Open(path);
        KeptBoundary Mark(int n) => new(index.Seconds(frames[n].Pts), frames[n].Pts, -1);
        var first = new KeptRange(Mark(40), Mark(174));
        var second = new KeptRange(Mark(236), Mark(317));
        // 原始片段乱序且有重叠，应用接缝修改时要找回对应的原始片段，不能按预检顺序直接更新。
        var nested = new KeptRange(Mark(42), Mark(170));
        var item = new JoinerQueueItem(new JoinerEntry(path, [second, first, nested]));
        JoinerQueue queue = [];
        queue.Add(item, JoinerPrecision.FrameAccurate);
        var vm = new JoinerWindowViewModel(null!, queue);
        var output = Path.Combine(Path.GetTempPath(), $"seam-{Guid.NewGuid():N}.{format}");
        try
        {
            var preview = await vm.PrepareSeamPreviewAsync();
            Assert.True(preview.HasValue, vm.StatusText);
            var seam = Assert.Single(preview.Value.Seams);
            using var reader = new SeamPreview(seam, CancellationToken.None);
            var left = await reader.StepAsync(before: true, forward: true, keyFrame: false);
            var right = await reader.StepAsync(before: false, forward: false, keyFrame: false);
            Assert.Equal(Mark(175).Time, left!.Seconds);
            Assert.Equal(Mark(235).Time, right!.Seconds);
            Assert.Same(item, Assert.Single(queue));
            await vm.ApplySeamChangesAsync(seam.Draft, CancellationToken.None);
            var updated = Assert.Single(queue);
            Assert.Same(updated, vm.SelectedEntry);
            Assert.Equal(frames[175].Pts, updated.Entry.Ranges[1].End!.Value.Pts);
            Assert.Equal(frames[235].Pts, updated.Entry.Ranges[0].Start.Pts);
            Assert.Equal(nested, updated.Entry.Ranges[2]);

            await JoinerExportService.ExportAsync(output, [updated.Entry], queue.Precision, allowTranscode: true);
            var decoded = FrameAccurateExportTests.Decode(output, out var errors);
            Assert.Equal(0, errors);
            var expected = frames.Skip(40).Take(136).Concat(frames.Skip(235).Take(83));
            Assert.Equal(expected.Select(frame => frame.Number), decoded.Select(frame => frame.Number));
        }
        finally
        {
            vm.OnClosed();
            File.Delete(output);
        }
    });

    /// <summary>重新编码的片段在接缝处保留开放 GOP 的前导画面，预览的末帧与导出相同；复制的片段在前导画面之前结束。</summary>
    [NativeMediaTheory("frameaccurate", requiredFiles: new[] { "joiner-hdr10-header.mp4" })]
    [InlineData("open-gop.ts", "open-gop-flat.ts", 74)]
    [InlineData("open-gop.ts", "open-gop.ts", 72)]
    [InlineData("hevc-hdr10.mp4", "joiner-hdr10-header.mp4", 74)]
    [InlineData("hevc-hdr10.mp4", "hevc-hdr10.mp4", 72)]
    public Task KeyframeSeamPreviewShowsTheLastExportedFrame(string source, string main, int last) => RunAsync(async () =>
    {
        string Fixture(string name) => Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name);
        JoinerEntry Entry(string name, int from, int to)
        {
            using var index = MediaClipIndex.Open(Fixture(name));
            var frames = FrameAccurateExportTests.Decode(Fixture(name), out _);
            KeptBoundary Mark(int n) => new(index.Seconds(frames[n].Pts), frames[n].Pts, -1);
            return new(Fixture(name), [new(Mark(from), Mark(to))], StreamIndices: name.EndsWith(".mp4") ? [0] : null);
        }
        JoinerQueue queue = [];
        queue.Add(new JoinerQueueItem(Entry(source, 25, 75)), JoinerPrecision.KeyFrame);
        queue.Add(new JoinerQueueItem(Entry(main, 0, 74)), JoinerPrecision.KeyFrame);
        var vm = new JoinerWindowViewModel(null!, queue);
        try
        {
            var preview = await vm.PrepareSeamPreviewAsync();
            Assert.True(preview.HasValue, vm.StatusText);
            using var reader = new SeamPreview(Assert.Single(preview.Value.Seams), CancellationToken.None);
            var (before, _) = await reader.CaptureAsync();
            Assert.Equal(last / 25.0, before.Seconds, 3);
            // 后退一组再前进，仍停在同一帧；继续前进到达下一组。
            Assert.NotNull(await reader.StepAsync(before: true, forward: false, keyFrame: true));
            var stepped = await reader.StepAsync(before: true, forward: true, keyFrame: true);
            Assert.Equal(last / 25.0, stepped!.Seconds, 3);
            var next = await reader.StepAsync(before: true, forward: true, keyFrame: true);
            Assert.InRange(next!.Seconds, 97 / 25.0, 99 / 25.0);
        }
        finally { vm.OnClosed(); }
    });

    [NativeMediaFact("frameaccurate")]
    public Task ImportAndTwoSidedSeamEditEachUndoInOneStep() => RunAsync(async () =>
    {
        var path = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.mp4");
        JoinerQueue queue = [];
        var vm = new JoinerWindowViewModel(null!, queue);
        try
        {
            await vm.AddPathsAsync([path, path]);
            var original = queue.ToArray();
            var preview = await vm.PrepareSeamPreviewAsync();
            Assert.True(preview.HasValue, vm.StatusText);
            var seam = Assert.Single(preview.Value.Seams);
            using var reader = new SeamPreview(seam, CancellationToken.None);
            Assert.NotNull(await reader.StepAsync(before: true, forward: false, keyFrame: false));
            Assert.NotNull(await reader.StepAsync(before: false, forward: true, keyFrame: false));
            await vm.ApplySeamChangesAsync(seam.Draft, CancellationToken.None);
            var edited = queue.ToArray();
            Assert.NotSame(original[0], edited[0]);
            Assert.NotSame(original[1], edited[1]);
            vm.UndoCommand.Execute(null);
            Assert.Equal(original, queue);
            vm.UndoCommand.Execute(null);
            Assert.Empty(queue);
            vm.RedoCommand.Execute(null);
            vm.RedoCommand.Execute(null);
            Assert.Equal(edited, queue);
        }
        finally { vm.OnClosed(); }
    });

    [NativeMediaFact("frameaccurate")]
    public Task RoundedMarksRespectFrameLimitsAndRoundTrip() => RunAsync(async () =>
    {
        var path = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.mp4");
        var pts = FrameAccurateExportTests.DecodeFrames(path);
        using var index = MediaClipIndex.Open(path);
        // 与主窗口一样，用 TimeSpan 换算标记时间，保留 30000/1001 帧/秒下的舍入误差。
        KeptBoundary Mark(int n) => new(TimeSpan.FromSeconds(index.Seconds(pts[n])).TotalSeconds, pts[n], -1);
        JoinerQueue queue = [];
        queue.Add(new JoinerQueueItem(new JoinerEntry(path, [new(Mark(0), Mark(32)), new(Mark(33), Mark(35))])),
            JoinerPrecision.FrameAccurate);
        var vm = new JoinerWindowViewModel(null!, queue);
        try
        {
            var preview = await vm.PrepareSeamPreviewAsync();
            Assert.True(preview.HasValue, vm.StatusText);
            var seam = Assert.Single(preview.Value.Seams);
            using var reader = new SeamPreview(seam, CancellationToken.None);
            Assert.Null(await reader.StepAsync(before: false, forward: false, keyFrame: false));
            Assert.NotNull(await reader.StepAsync(before: true, forward: false, keyFrame: false));
            Assert.NotNull(await reader.StepAsync(before: true, forward: true, keyFrame: false));
            Assert.False(seam.Draft.HasChanges);

            Assert.NotNull(await reader.StepAsync(before: false, forward: true, keyFrame: false));
            Assert.NotNull(await reader.StepAsync(before: false, forward: true, keyFrame: false));
            Assert.Null(await reader.StepAsync(before: false, forward: true, keyFrame: false));
            await vm.ApplySeamChangesAsync(seam.Draft, CancellationToken.None);
            var last = Assert.Single(queue).Entry.Ranges[1];
            Assert.Equal(pts[35], last.Start.Pts);
            Assert.Equal(Mark(35), last.End!.Value);
        }
        finally { vm.OnClosed(); }
    });

    [NativeMediaFact("frameaccurate")]
    public void PreviewReadsPastAnUnderestimatedEndAndAnEarlierCachedWindow()
    {
        var path = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.mp4");
        var pts = FrameAccurateExportTests.DecodeFrames(path);
        using var index = MediaClipIndex.Open(path);
        var estimate = index.ToPts(1);
        Assert.True(index.FrameAtOrBefore(estimate)!.Value.Pts < pts[^1]);
        Assert.Equal(pts[^1], index.PreviewLastFrame(estimate).Pts);
    }

    [NativeMediaFact("frameaccurate")]
    public Task KeyframePreviewStepsFromActualBoundariesAndRejectsStaleEdits() => RunAsync(async () =>
    {
        var path = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.mp4");
        var pts = FrameAccurateExportTests.DecodeFrames(path);
        using var index = MediaClipIndex.Open(path);
        KeptBoundary Mark(int n) => new(index.Seconds(pts[n]), pts[n], -1);
        var item = new JoinerQueueItem(new JoinerEntry(path, [new(Mark(0), Mark(95)), new(Mark(125), null)]));
        JoinerQueue queue = [];
        queue.Add(item, JoinerPrecision.KeyFrame);
        var vm = new JoinerWindowViewModel(null!, queue);
        try
        {
            var preview = await vm.PrepareSeamPreviewAsync();
            Assert.True(preview.HasValue, vm.StatusText);
            var seam = Assert.Single(preview.Value.Seams);
            using var reader = new SeamPreview(seam, CancellationToken.None);
            var actual = await reader.CaptureAsync();
            Assert.Equal(Mark(89).Time, actual.Before.Seconds);
            Assert.Equal(Mark(150).Time, actual.After.Seconds);
            var marks = await reader.CaptureAsync(showMarkers: true);
            Assert.Equal(Mark(95), marks.Before.Marker);
            Assert.NotEqual(actual.Before.Data, marks.Before.Data);
            var moved = await reader.StepAsync(before: true, forward: true, keyFrame: false);
            Assert.Equal(pts[119], moved!.Marker!.Value.Pts);
            Assert.Equal(Mark(119).Time, moved.Seconds);
            var key = await reader.StepAsync(before: false, forward: false, keyFrame: true);
            Assert.Equal(pts[120], key!.Marker!.Value.Pts);
            Assert.Null(await reader.StepAsync(before: true, forward: true, keyFrame: true));
            await reader.CaptureAsync(restore: true);
            Assert.False(seam.Draft.HasChanges);
            var next = await reader.StepAsync(before: false, forward: true, keyFrame: true);
            Assert.Equal(pts[180], next!.Marker!.Value.Pts);
            var previous = await reader.StepAsync(before: true, forward: false, keyFrame: true);
            Assert.Equal(pts[59], previous!.Marker!.Value.Pts);
            queue.Clear();
            queue.Add(item, JoinerPrecision.FrameAccurate);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => vm.ApplySeamChangesAsync(seam.Draft, CancellationToken.None));
            Assert.Equal(JoinerExportError.PlanChanged, JoinerExportFailure.From(error)?.Code);
            Assert.Same(item, Assert.Single(queue));
        }
        finally { vm.OnClosed(); }
    });

    [NativeMediaTheory("frameaccurate")]
    [InlineData(true)]
    [InlineData(false)]
    public Task WheelEditsFollowQueueModeAndStayInTheDialogUntilApplied(bool smart) => RunAsync(async () =>
    {
        var path = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.mp4");
        var pts = FrameAccurateExportTests.DecodeFrames(path);
        JoinerQueue queue = [];
        var precision = smart ? JoinerPrecision.FrameAccurate : JoinerPrecision.KeyFrame;
        for (var i = 0; i < 3; i++)
            queue.Add(new JoinerQueueItem(new JoinerEntry(path, [new(new(0, long.MinValue, -1), null)])), precision);
        var original = queue.ToArray();
        var vm = new JoinerWindowViewModel(null!, queue);
        var window = new JoinerWindow { DataContext = vm };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task WaitFor(Func<bool> condition)
        {
            while (!condition())
                await Task.Delay(15, timeout.Token);
        }
        try
        {
            window.Show();
            var strings = LocalizationManager.Instance;
            window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, strings.String_Joiner_PreviewSeam))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitFor(() => window.OwnedWindows.Count > 0);
            var dialog = Assert.Single(window.OwnedWindows);
            var selector = dialog.GetVisualDescendants().OfType<ComboBox>().Single();
            var seam = Assert.IsType<Seam>(selector.SelectedItem);
            using var reader = new SeamPreview(seam, CancellationToken.None);
            var frameSteps = dialog.GetVisualDescendants().OfType<Button>().Count(button => button.Content is "−1" or "+1");
            Assert.Equal(smart ? 4 : 0, frameSteps);
            var images = dialog.GetVisualDescendants().OfType<Image>().ToArray();
            var left = images.Single(image => AutomationProperties.GetName(image) == strings.String_Joiner_BeforeSeam);
            var right = images.Single(image => AutomationProperties.GetName(image) == strings.String_Joiner_AfterSeam);
            await WaitFor(() => left.Source is not null && right.Source is not null);
            Assert.Null(await reader.StepAsync(before: true, forward: true, keyFrame: false));
            Assert.Null(await reader.StepAsync(before: false, forward: false, keyFrame: false));
            var center = left.TranslatePoint(new Point(left.Bounds.Width / 2, left.Bounds.Height / 2), dialog)!.Value;
            dialog.MouseWheel(center, new Vector(0, 1));
            await WaitFor(() => seam.IsChanged);
            using var index = MediaClipIndex.Open(path);
            var lastKey = index.KeyFrameAtOrBefore(pts[^1]);
            var expected = smart ? pts[^2] : index.FrameAtOrBefore(lastKey.Pts - 1)!.Value.Pts;
            Assert.Equal(expected, seam.Draft.Get(seam.Before).End!.Value.Pts);
            selector.SelectedIndex = 1;
            selector.SelectedIndex = 0;
            await WaitFor(() => left.Source is not null && right.Source is not null);
            Assert.Equal(expected, seam.Draft.Get(seam.Before).End!.Value.Pts);
            dialog.Width = 360;
            dialog.Height = 330;
            await WaitFor(() => right.TranslatePoint(default, dialog)!.Value.Y > left.TranslatePoint(default, dialog)!.Value.Y);
            dialog.GetVisualDescendants().OfType<Button>().Single(b => b.IsCancel).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Empty(window.OwnedWindows);
            Assert.Equal(original, queue);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray())
                dialog.Close();
            window.Close();
        }
    });

    private static async Task RunAsync(Func<Task> test)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            locale.SwitchLanguage("en-US");
            await test();
            return true;
        }, CancellationToken.None);
    }
}
