using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Classic.Avalonia.Theme;
using TSCutter.GUI.Controls;
using TSCutter.GUI.Services.Preview;
using TSCutter.GUI.Themes;
using TSCutter.GUI.ViewModels;
using TSCutter.GUI.ViewModels.Preview;
using Avalonia.VisualTree;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Splat;
using System.Reflection;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.ViewModels.Application;
using TSCutter.GUI.Views;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

[Collection("Avalonia UI")]
public sealed class KeyFrameStripTests
{
    /// <summary>
    /// 删除模式：删除范围 [起点, 终点) 中的画面用删除颜色标出（不随片段标注颜色变化），终点是恢复播放的画面，不标出；
    /// 起点在起点帧左侧画“[”，终点的收口画在恢复帧左侧与前一帧之间的缝隙里，而不是恢复帧右侧。
    /// </summary>
    [Fact]
    public async Task RemovedRangesExcludeTheResumeFrame()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            var strip = new KeyFrameStripControl { BorderBrush = Brushes.Gray, ClipBrush = Brushes.Green, RemovedBrush = Brushes.Red };
            var before = new KeyFrameStripItem(90_000, TimeSpan.FromSeconds(1), null, false);
            var first = new KeyFrameStripItem(180_000, TimeSpan.FromSeconds(2), null, false);
            var middle = new KeyFrameStripItem(270_000, TimeSpan.FromSeconds(3), null, false);
            var resume = new KeyFrameStripItem(360_000, TimeSpan.FromSeconds(4), null, false);
            strip.Items = [before, first, middle, resume];
            strip.Measure(new Size(448, 80));
            strip.Arrange(new Rect(0, 0, 448, 80));
            var tiles = strip.GetTiles();
            strip.Ranges = [new KeyFrameRetentionRange(2, 4, 180_000, 360_000, false, "blue", Removed: true)];
            Assert.Same(Brushes.Gray, strip.GetRetentionBrush(before));
            Assert.Same(Brushes.Red, strip.GetRetentionBrush(first));
            Assert.Same(Brushes.Red, strip.GetRetentionBrush(middle));
            Assert.Same(Brushes.Gray, strip.GetRetentionBrush(resume));
            var markers = strip.GetBoundaryMarkers(tiles);
            Assert.All(markers, marker => Assert.Same(Brushes.Red, marker.Brush));
            Assert.Equal(tiles[1].Bounds.Left + 4, Assert.Single(markers, marker => marker.IsStart).Bounds.Left);
            var end = Assert.Single(markers, marker => !marker.IsStart).Bounds;
            // 收口完整落在前一帧与恢复帧之间的缝隙里，不压住任何一帧。
            Assert.Equal(tiles[2].Bounds.Right, end.Left);
            Assert.Equal(tiles[3].Bounds.Left, end.Right);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task RetentionIndicatorsRespectExactBoundariesOverlapsAndUnknownFrames()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            var strip = new KeyFrameStripControl { BorderBrush = Brushes.Gray, ClipBrush = Brushes.Green };
            var range = new KeyFrameRetentionRange(1, 3, 180_000, 360_000, false, "blue");
            // 用非零 PTS 起点和略有舍入偏差的时间，确认判断依据是原始 PTS。
            var first = new KeyFrameStripItem(180_000, TimeSpan.FromSeconds(0.9999999), null, false);
            var last = new KeyFrameStripItem(360_000, TimeSpan.FromSeconds(2.9999999), null, false);
            strip.Items = [first with { Pts = 179_999 }, first, last, last with { Pts = 360_001 }];
            strip.Measure(new Size(448, 80));
            strip.Arrange(new Rect(0, 0, 448, 80));
            var tiles = strip.GetTiles();
            strip.Ranges = [range];
            Assert.Same(ClipLabelBrushes.Brush("blue"), strip.GetRetentionBrush(first));
            Assert.Same(ClipLabelBrushes.Brush("blue"), strip.GetRetentionBrush(last));
            Assert.Same(Brushes.Gray, strip.GetRetentionBrush(first with { Pts = 179_999 }));
            Assert.Same(Brushes.Gray, strip.GetRetentionBrush(last with { Pts = 360_001 }));
            var markers = strip.GetBoundaryMarkers(tiles);
            Assert.Equal(2, markers.Count);
            Assert.Equal(tiles[1].Bounds.Left + 4, Assert.Single(markers, marker => marker.IsStart).Bounds.Left);
            Assert.Equal(tiles[2].Bounds.Right - 4, Assert.Single(markers, marker => !marker.IsStart).Bounds.Right);
            strip.Ranges = [range, range with { IsActive = true, Color = "red" }, range with { Color = "purple" }];
            Assert.Same(ClipLabelBrushes.Brush("red"), strip.GetRetentionBrush(first));
            strip.Ranges = [range with { End = double.PositiveInfinity, EndPts = null, Color = "" }];
            Assert.Same(Brushes.Green, strip.GetRetentionBrush(last with { Pts = 900_000, Timestamp = TimeSpan.FromSeconds(9) }));
            Assert.True(Assert.Single(strip.GetBoundaryMarkers(tiles)).IsStart);
            strip.Ranges = [range with { StartPts = 1, EndPts = 900_000 }];
            Assert.Empty(strip.GetBoundaryMarkers(tiles)); // 可见区边缘不是剪辑边界。
            // 旧项目没有 PTS 时仍按时间判断；未知帧不提前声称被保留或丢弃。
            strip.Ranges = [range with { StartPts = null, EndPts = null }];
            Assert.Same(Brushes.Gray, strip.GetRetentionBrush(first));
            Assert.Same(ClipLabelBrushes.Brush("blue"), strip.GetRetentionBrush(first with { Timestamp = TimeSpan.FromSeconds(1) }));
            Assert.Same(ClipLabelBrushes.Brush("blue"), strip.GetRetentionBrush(last with { Timestamp = TimeSpan.FromSeconds(3) }));
            Assert.Null(strip.GetRetentionBrush(first with { Pts = long.MinValue }));
            strip.Ranges = [];
            Assert.Same(Brushes.Gray, strip.GetRetentionBrush(first));
            strip.Ranges = [range];
            strip.Items = [last, last with { Pts = 360_001 }];
            var edgeTiles = strip.GetTiles();
            var edgeMarker = Assert.Single(strip.GetBoundaryMarkers(edgeTiles));
            Assert.False(edgeMarker.IsStart);
            Assert.True(edgeMarker.Bounds.Left >= edgeTiles[0].Bounds.Left);
            Assert.True(edgeMarker.Bounds.Right <= edgeTiles[0].Bounds.Right);
        }, CancellationToken.None);
    }

    /// <summary>
    /// 分行显示：按阅读顺序连续排列，当前画面所在的一行居中，每行与单行时放下的数量相同。
    /// </summary>
    [Fact]
    public async Task RowsKeepReadingOrderWithTheCurrentFrameInTheMiddleRow()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            var single = new KeyFrameStripControl();
            var strip = new KeyFrameStripControl { Rows = 3 };
            var layout = strip.Layout;
            Assert.Equal(layout.Height * 3, strip.Height);
            var width = 8 + layout.Pitch * 5 + 10;
            foreach (var control in new[] { single, strip })
            {
                control.Measure(new Size(width, control.Height));
                control.Arrange(new Rect(0, 0, width, control.Height));
            }
            var perRow = strip.VisibleCapacity;
            Assert.Equal(5, perRow);
            Assert.Equal(perRow, single.VisibleCapacity);
            var items = Enumerable.Range(0, perRow * 3).Select(index => new KeyFrameStripItem(index * 3600L,
                TimeSpan.FromSeconds(index * 0.04), null, IsCurrent: index == (perRow * 3 - 1) / 2)).ToArray();
            strip.Items = items;
            single.Items = items;
            var tiles = strip.GetTiles();
            Assert.Equal(items, tiles.Select(tile => tile.Item));
            for (var index = 0; index < tiles.Count; index++)
            {
                Assert.Equal(index / perRow * layout.Height + 3, tiles[index].Bounds.Y);
                Assert.Equal(tiles[index % perRow].Bounds.X, tiles[index].Bounds.X);
            }
            // 中间一行与单行导航条显示的画面和位置都相同。
            var singleTiles = single.GetTiles();
            Assert.Equal(singleTiles.Select(tile => tile.Item), tiles.Skip(perRow).Take(perRow).Select(tile => tile.Item));
            Assert.Equal(singleTiles.Select(tile => tile.Bounds.X), tiles.Skip(perRow).Take(perRow).Select(tile => tile.Bounds.X));
            Assert.Equal(1, tiles.Select((tile, index) => (tile, index)).Single(pair => pair.tile.Item.IsCurrent).index / perRow);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ContinuousMovementDebouncesAndReleaseRunsImmediately()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var fake = new FakeService();
            var vm = new KeyFrameStripViewModel(() => fake);
            vm.SetSource(new("one.mp4", null, true));
            try
            {
                for (var i = 0; i < 5; i++)
                {
                    vm.RequestAt(i * 10);
                    await Task.Delay(35);
                }
                Assert.Empty(fake.Targets);
                vm.RequestAt(80, immediate: true);
                await vm.IdleTask;
                Assert.Equal(new double[] { 80 }, fake.Targets);
                Assert.Equal(80, Assert.Single(vm.Items, item => item.IsCurrent).Timestamp.TotalSeconds);
                Assert.All(vm.Items, item => Assert.Equal("CRA", item.KeyFrameType));
                var displayed = vm.Items;
                vm.RequestAt(81);
                Assert.Same(displayed, vm.Items); // 拖动命中已有缓存时也必须等待停住。
                vm.Cancel();
                await vm.IdleTask;
                vm.RequestAt(90);
                Assert.All(vm.Items, item => Assert.True(item.IsPlaceholder));
                Assert.Single(fake.Targets); // 拖动到未缓存位置先清空，停住后才取帧。
                await vm.IdleTask;
                Assert.Equal(new double[] { 80, 90 }, fake.Targets);
            }
            finally { vm.SetSource(null); await vm.IdleTask; }
            Assert.True(fake.Disposed);
            return true;
        }, CancellationToken.None);
    }

    /// <summary>打开导航条解码实例的过程中关闭视频：已创建的服务必须释放，否则源文件一直被占用。</summary>
    [Fact]
    public async Task CancelledOpenDisposesTheService()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var fake = new SlowOpenService();
            var vm = new KeyFrameStripViewModel(() => fake);
            vm.SetSource(new("one.mp4", null, true));
            vm.RequestAt(5, immediate: true);
            await fake.Opening.Task;
            vm.SetSource(null);
            await vm.IdleTask;
            Assert.True(fake.Disposed);
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ObsoleteResultsNeverPublishAndCacheRemainsBounded()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var fake = new FakeService();
            var vm = new KeyFrameStripViewModel(() => fake);
            vm.SetSource(new("one.mp4", null, true));
            try
            {
                vm.RequestAt(10, true);
                await vm.IdleTask;
                vm.RequestAt(10.5, true);
                await vm.IdleTask;
                Assert.Single(fake.Targets); // 同一 GOP 内复用已完成的邻域。
                fake.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                vm.RequestAt(100, true);
                vm.RequestAt(200, true);
                Assert.All(vm.Items, item => Assert.True(item.IsPlaceholder));
                var published = new List<double>();
                vm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(vm.Items) && vm.Items.Any(item => item.IsCurrent))
                        published.Add(vm.Items.Single(item => item.IsCurrent).Timestamp.TotalSeconds);
                };
                fake.Gate.SetResult();
                await vm.IdleTask;
                Assert.Equal(new double[] { 200 }, published.Distinct());
                for (var i = 3; i < 15; i++)
                {
                    vm.RequestAt(i * 100, true);
                    await vm.IdleTask;
                }
                Assert.InRange(vm.CachedCount, 9, 64);
                Assert.Equal(1, fake.MaximumConcurrency);
            }
            finally { vm.SetSource(null); await vm.IdleTask; }
            Assert.Empty(vm.Items);
            Assert.Equal(0, vm.CachedCount);
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ChangingSourceDuringReadDisposesOldDecoderAndRejectsItsPictures()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var old = new FakeService { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            var next = new FakeService();
            var services = new Queue<FakeService>([old, next]);
            var vm = new KeyFrameStripViewModel(() => services.Dequeue());
            vm.SetSource(new("old.mp4", null, true));
            vm.RequestAt(10, true);
            vm.SetSource(new("new.mp4", null, false));
            vm.RequestAt(50, true);
            old.Gate.SetResult();
            await vm.IdleTask;
            Assert.True(old.Disposed);
            Assert.False(next.Disposed);
            Assert.Equal(50, vm.Items.Single(item => item.IsCurrent).Timestamp.TotalSeconds);
            Assert.Equal(9, vm.CachedCount);
            vm.SetSource(null);
            await vm.IdleTask;
            Assert.True(next.Disposed);
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task StripAdaptsToWindowWidthAndSeeksToTheClickedActualTimestamp()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var vm = new KeyFrameStripViewModel(() => new FakeService());
            vm.SetSource(new("one.mp4", null, true));
            vm.RequestAt(10, true);
            await vm.IdleTask;
            var strip = new KeyFrameStripControl { Items = vm.Items };
            strip.SizeChanged += (_, _) => vm.SetVisibleCount(strip.VisibleCapacity);
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(vm.Items))
                    strip.Items = vm.Items;
            };
            var window = new Window { Content = strip, Width = 1200, Height = 120 };
            KeyFrameStripItem? requested = null;
            strip.SeekRequested += (_, frame) => requested = frame;
            try
            {
                window.Show();
                foreach (var theme in new[] { ClassicTheme.Standard, CustomTheme.Windows10,
                             CustomTheme.Windows11, CustomTheme.Windows11Dark, CustomTheme.MacOS, CustomTheme.MacOSDark })
                {
                    Avalonia.Application.Current!.RequestedThemeVariant = theme;
                    Dispatcher.UIThread.RunJobs();
                    foreach (var width in new[] { 1200, 2200, 660, 3840, 300 })
                    {
                        window.Width = width;
                        Dispatcher.UIThread.RunJobs();
                        window.UpdateLayout();
                        await vm.IdleTask;
                        var tiles = strip.GetTiles();
                        Assert.Equal(strip.VisibleCapacity, tiles.Count);
                        Assert.Contains(tiles, tile => tile.Item.IsCurrent);
                        Assert.All(tiles, tile => Assert.True(tile.Bounds.Left >= 0 && tile.Bounds.Right <= strip.Bounds.Width));
                        var tile = tiles[0];
                        window.MouseDown(strip.TranslatePoint(tile.Bounds.Center, window)!.Value, Avalonia.Input.MouseButton.Left);
                        window.MouseUp(strip.TranslatePoint(tile.Bounds.Center, window)!.Value, Avalonia.Input.MouseButton.Left);
                        Assert.Same(tile.Item, requested);
                    }
                }
            }
            finally { window.Close(); vm.SetSource(null); await vm.IdleTask; }
            return true;
        }, CancellationToken.None);
    }

    [TSCutter.GUI.Tests.FFmpeg.NativeMediaFact("keyframes")]
    public async Task NativeStripUsesActualAdjacentKeyframesForMp4TsAndVariableGops()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var directory = TSCutter.GUI.Tests.FFmpeg.NativeTestEnvironment.FixtureDirectory("keyframes");
            foreach (var path in Directory.EnumerateFiles(directory).Where(path => path.EndsWith(".mp4") || path.EndsWith(".ts")))
            {
                var expected = System.Text.Json.JsonSerializer.Deserialize<double[]>(File.ReadAllText(path + ".json"))!;
                await using var service = new KeyFrameStripService();
                await service.OpenAsync(new(path, null, true), CancellationToken.None);
                using var preview = new TSCutter.GUI.Models.Preview.VideoInstance(path, enableHardwareDecoding: true);
                await preview.InitVideoAsync();
                foreach (var target in new[] { 0, 1.5, expected[Math.Min(4, expected.Length - 1)], expected[^1] / 2, expected[^1] + 1 }.Distinct())
                {
                    var pictures = new List<KeyFrameStripFrame>();
                    try
                    {
                        var progressCounts = new List<int>();
                        var range = await service.ReadAsync(target, _ => false, pictures.Add, CancellationToken.None,
                            partial => progressCounts.Add(partial.Frames.Count));
                        var times = range.Frames.Select(frame => frame.Timestamp.TotalSeconds).ToArray();
                        Assert.Equal(Math.Min(9, expected.Length), times.Length);
                        if (target == 0)
                        {
                            Assert.Equal(0, times[0]);
                            Assert.NotEmpty(progressCounts);
                            Assert.Equal(1, progressCounts[0]);
                            Assert.Equal(times.Length, progressCounts[^1]);
                        }
                        Assert.Equal(times.Order().Distinct(), times);
                        Assert.All(times, time => Assert.Contains(expected, item => Math.Abs(item - time) < 0.001));
                        var current = times.LastOrDefault(time => time <= target);
                        Assert.Equal(expected.LastOrDefault(time => time <= target), current, 3);
                        if (expected.Length >= 9 && target >= expected[4] && target < expected[^4])
                            Assert.Equal(4, Array.IndexOf(times, current));
                        // 连续扫描结果必须对应真实相邻帧，不能跳过中间的关键帧。
                        var indices = times.Select(time => Array.FindIndex(expected, item => Math.Abs(item - time) < 0.001)).ToArray();
                        Assert.Equal(Enumerable.Range(indices[0], indices.Length), indices);
                        Assert.All(pictures, frame => Assert.NotNull(frame.Bitmap));
                        Assert.All(pictures, frame => Assert.False(string.IsNullOrEmpty(frame.KeyFrameType)));
                        foreach (var direction in new[] { 1, -1 })
                        {
                            var anchorFrame = direction > 0 ? range.Frames[^1] : range.Frames[0];
                            var anchorIndex = Array.FindIndex(expected,
                                time => Math.Abs(time - anchorFrame.Timestamp.TotalSeconds) < 0.001);
                            var neighbor = await service.ReadNeighborAsync(anchorFrame, direction, _ => false, CancellationToken.None);
                            try
                            {
                                var index = anchorIndex + direction;
                                if (index < 0 || index >= expected.Length)
                                    Assert.Null(neighbor);
                                else
                                {
                                    Assert.NotNull(neighbor);
                                    Assert.Equal(expected[index], neighbor.Timestamp.TotalSeconds, 3);
                                    Assert.NotNull(neighbor.Bitmap);
                                }
                            }
                            finally { neighbor?.Bitmap?.Dispose(); }
                        }

                        foreach (var frame in new[] { range.Frames[^1], range.Frames[0], range.Frames[range.Frames.Count / 2] })
                        {
                            var decoded = await preview.DecodeKeyFrameAtPtsAsync(frame.Pts);
                            Assert.NotNull(decoded);
                            try { Assert.Equal(frame.Pts, decoded.FramePts); }
                            finally
                            {
                                decoded.BitmapLease?.Dispose();
                                if (decoded.BitmapLease is null)
                                    decoded.Bitmap?.Dispose();
                                decoded.GpuFrame?.Dispose();
                            }
                        }
                    }
                    finally { foreach (var picture in pictures) picture.Bitmap?.Dispose(); }
                }
            }
            return true;
        }, CancellationToken.None);
    }

    [TSCutter.GUI.Tests.FFmpeg.NativeMediaFact("keyframes")]
    public async Task MainWindowKeepsStripFrozenDuringDraggingAndSupportsThemeAndVisibilityChanges()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            locale.SwitchLanguage("zh-CN");
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            var config = new MemoryConfiguration();
            var vm = new MainWindowViewModel(
                new DialogService(DispatchProxy.Create<IDialogManager, UnusedDialogs>()), config)
            {
                VideoPath = Path.Combine(TSCutter.GUI.Tests.FFmpeg.NativeTestEnvironment.FixtureDirectory("keyframes"), "fractional.ts")
            };
            var window = new MainWindow { DataContext = vm };
            try
            {
                var load = typeof(MainWindowViewModel).GetMethod("LoadVideoAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                Assert.True(await (Task<bool>)load.Invoke(vm, new object?[] { null })!);
                window.Show();
                await vm.KeyFrameStrip.IdleTask;
                var strip = window.GetVisualDescendants().OfType<KeyFrameStripControl>().Single();
                var timeline = window.FindControl<TimelineControl>("MainTimeline")!;
                Assert.Equal(strip.VisibleCapacity, strip.Items!.Count);
                Assert.Equal(0, strip.Items[0].Timestamp.TotalSeconds);
                Assert.Contains(strip.GetTiles(), tile => tile.Item.IsCurrent);
                if (Environment.GetEnvironmentVariable("TSCUTTER_KEYFRAME_STRIP_CAPTURE") is { Length: > 0 } initialOutput)
                {
                    Directory.CreateDirectory(initialOutput);
                    using var bitmap = new RenderTargetBitmap(new PixelSize((int)window.Bounds.Width * 2,
                        (int)window.Bounds.Height * 2), new Vector(192, 192));
                    bitmap.Render(window);
                    bitmap.Save(Path.Combine(initialOutput, "Initial.png"));
                }
                // 分数帧率、非零起始 PTS 的 TS：点击前后跳转均须命中同一个原始 PTS。
                foreach (var frame in new[] { strip.Items[0], strip.Items[5], strip.Items[1], strip.Items[3], strip.Items[3], strip.Items[^1] })
                {
                    var beforeClick = strip.GetTiles();
                    var tile = beforeClick.Single(tile => tile.Item.Pts == frame.Pts);
                    var click = strip.TranslatePoint(tile.Bounds.Center, window)!.Value;
                    window.MouseDown(click, Avalonia.Input.MouseButton.Left);
                    window.MouseUp(click, Avalonia.Input.MouseButton.Left);
                    var seekDeadline = DateTime.UtcNow.AddSeconds(10);
                    while ((!timeline.IsEffectivelyEnabled || vm.IsDecoding) && DateTime.UtcNow < seekDeadline)
                        await Task.Delay(10);
                    await vm.KeyFrameStrip.IdleTask;
                    var actualPts = (long)typeof(MainWindowViewModel).GetField("_displayedFramePts",
                        BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;
                    Assert.Equal(frame.Pts, actualPts);
                    if (frame.Pts == beforeClick[^1].Item.Pts)
                    {
                        var center = (beforeClick.Count - 1) / 2;
                        Assert.Equal(beforeClick[beforeClick.Count - 1 - center].Item.Pts, strip.Items[0].Pts);
                        Assert.Equal(frame.Pts, strip.Items[center].Pts);
                    }
                }
                var startFrame = strip.Items[1];
                var endFrame = strip.Items[4];
                var clip = new TSCutter.GUI.Models.Editing.PickedClip
                {
                    InFileInfo = new FileInfo(vm.VideoPath),
                    StartTime = startFrame.Timestamp.TotalSeconds, StartPts = startFrame.Pts, StartPosition = 188,
                    EndTime = endFrame.Timestamp.TotalSeconds, EndPts = endFrame.Pts, EndPosition = 376
                };
                vm.Clips.Add(clip);
                Assert.False(clip.IsSelected);
                Assert.Single(vm.KeyFrameStripRanges);
                vm.SelectClip(clip);
                Assert.True(Assert.Single(strip.Ranges!).Contains(endFrame.Pts, endFrame.Timestamp.TotalSeconds));
                vm.UpdateClipDetails(clip, "", "", "purple");
                Assert.Same(ClipLabelBrushes.Brush("purple"), strip.GetRetentionBrush(startFrame));
                Assert.Same(ClipLabelBrushes.Brush("purple"), strip.GetRetentionBrush(endFrame));
                vm.UndoCommand.Execute(null);
                Assert.Equal("", Assert.Single(strip.Ranges!).Color);
                var boundaries = (clip.StartTime, clip.StartPts, clip.StartPosition,
                    clip.EndTime, clip.EndPts, clip.EndPosition);
                try
                {
                    // 右侧图片和时间按钮共用这些命令，起点、终点都必须命中对应帧。
                    foreach (var isStart in new[] { false, true, false, true })
                    {
                        await (isStart ? vm.JumpToStartTimeCommand : vm.JumpToEndTimeCommand).ExecuteAsync(clip);
                        var actualPts = (long)typeof(MainWindowViewModel).GetField("_displayedFramePts",
                            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;
                        Assert.Equal(isStart ? clip.StartPts : clip.EndPts, actualPts);
                        Assert.Same(clip, vm.SelectedClip);
                        Assert.Equal(boundaries, (clip.StartTime, clip.StartPts, clip.StartPosition,
                            clip.EndTime, clip.EndPts, clip.EndPosition));
                    }
                    // 未显式标记的文件尾不使用 EndPts 跳转。
                    clip.EndPosition = -1;
                    await vm.JumpToEndTimeCommand.ExecuteAsync(clip);
                    var unchangedPts = (long)typeof(MainWindowViewModel).GetField("_displayedFramePts",
                        BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;
                    Assert.Equal(clip.StartPts, unchangedPts);
                }
                finally
                {
                    vm.Clips.Remove(clip);
                    vm.SelectedClip = null;
                    clip.Dispose();
                    await vm.KeyFrameStrip.IdleTask;
                }
                await vm.SeekToKeyFrameAndDrawFrameAsync(strip.Items[5].Pts);
                await vm.KeyFrameStrip.IdleTask;
                var beforeStep = strip.Items.ToArray();
                var expectedNext = beforeStep[Array.FindIndex(beforeStep, item => item.IsCurrent) + 1];
                var navigation = vm.NextGopClickCommand.ExecuteAsync(null);
                // 主预览尚未完成时先居中，选中帧复用已有图片。
                Assert.Equal(expectedNext.Pts, strip.Items.Single(item => item.IsCurrent).Pts);
                Assert.Same(expectedNext.Bitmap, strip.Items.Single(item => item.IsCurrent).Bitmap);
                await navigation;
                await vm.KeyFrameStrip.IdleTask;
                Assert.DoesNotContain(strip.Items, item => item.IsPlaceholder);
                var navigatedPts = (long)typeof(MainWindowViewModel).GetField("_displayedFramePts",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;
                Assert.Equal(expectedNext.Pts, navigatedPts);
                Assert.DoesNotContain(strip.Items, item => item.IsPlaceholder);
                var original = strip.Items;
                var point = timeline.TranslatePoint(new Point(timeline.Bounds.Width * 0.2, 12), window)!.Value;
                window.MouseDown(point, Avalonia.Input.MouseButton.Left);
                for (var i = 0; i < 8; i++)
                {
                    window.MouseMove(timeline.TranslatePoint(new Point(timeline.Bounds.Width * (0.3 + i * 0.05), 12), window)!.Value);
                    await Task.Delay(30);
                    // 未缓存的位置允许清空；持续拖动期间不应发布新缩略图。
                    Assert.True(ReferenceEquals(original, strip.Items) || strip.Items!.All(item => item.IsPlaceholder));
                }
                window.MouseUp(timeline.TranslatePoint(new Point(timeline.Bounds.Width * 0.65, 12), window)!.Value,
                    Avalonia.Input.MouseButton.Left);
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while ((!timeline.IsEffectivelyEnabled || vm.IsDecoding) && DateTime.UtcNow < deadline)
                    await Task.Delay(10);
                await vm.KeyFrameStrip.IdleTask;
                Assert.True(timeline.IsEffectivelyEnabled);
                Assert.NotSame(original, strip.Items);
                Assert.InRange(Math.Abs(vm.KeyFrameStrip.Items.Single(item => item.IsCurrent).Timestamp.TotalSeconds - vm.CurrentTime), 0, 2.01);
                foreach (var theme in new[] { ClassicTheme.Standard, CustomTheme.Windows10, CustomTheme.Windows11,
                             CustomTheme.Windows11Dark, CustomTheme.MacOS, CustomTheme.MacOSDark })
                {
                    Avalonia.Application.Current!.RequestedThemeVariant = theme;
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    Assert.True(strip.IsEffectivelyVisible);
                    Assert.Equal(80, strip.Bounds.Height);
                    Assert.True(timeline.Bounds.Height > 0);
                    Assert.True(window.FindControl<ImageViewer>("ImageViewer")!.Bounds.Height >= 300);
                    var stripBottom = strip.TranslatePoint(new Point(0, strip.Bounds.Height), window)!.Value.Y;
                    Assert.True(stripBottom <= timeline.TranslatePoint(default, window)!.Value.Y + 1);
                    if (Environment.GetEnvironmentVariable("TSCUTTER_KEYFRAME_STRIP_CAPTURE") is { Length: > 0 } output)
                    {
                        Directory.CreateDirectory(output);
                        using var bitmap = new RenderTargetBitmap(new PixelSize((int)window.Bounds.Width * 2,
                            (int)window.Bounds.Height * 2), new Vector(192, 192));
                        bitmap.Render(window);
                        bitmap.Save(Path.Combine(output, theme.Key + ".png"));
                    }
                }
                var settings = new SettingsWindowViewModel(config, locale) { ShowKeyFrameStrip = false };
                settings.ApplyCommand.Execute(null);
                Assert.False(vm.ShowKeyFrameStrip);
                await vm.KeyFrameStrip.IdleTask;
                Dispatcher.UIThread.RunJobs();
                Assert.False(strip.IsVisible);
                Assert.Empty(vm.KeyFrameStrip.Items);
                Assert.False(config.CurrentConfig.ShowKeyFrameStrip);
                vm.RequestKeyFrameStrip(0, immediate: true);
                await vm.KeyFrameStrip.IdleTask;
                Assert.Empty(vm.KeyFrameStrip.Items);
                vm.ShowKeyFrameStrip = true;
                await vm.KeyFrameStrip.IdleTask;
                Assert.NotEmpty(vm.KeyFrameStrip.Items);
                Assert.Equal(2, config.Saves);
                // 缩略图大小：可见数量随设置立即按新尺寸计算，条高、每格尺寸与解码尺寸随之改变，缓存全部换成新尺寸的图片。
                foreach (var size in new[] { KeyFrameStripThumbnailSize.Large, KeyFrameStripThumbnailSize.Small,
                             KeyFrameStripThumbnailSize.Medium })
                {
                    new SettingsWindowViewModel(config, locale) { KeyFrameStripThumbnailSize = size }.ApplyCommand.Execute(null);
                    Assert.Equal(strip.VisibleCapacity, vm.KeyFrameStrip.VisibleCount);
                    await vm.KeyFrameStrip.IdleTask;
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    var layout = KeyFrameStripLayout.For(size);
                    Assert.Equal(layout.Height, strip.Bounds.Height);
                    Assert.Equal(strip.VisibleCapacity, strip.Items!.Count);
                    Assert.All(strip.GetTiles(), tile => Assert.Equal(layout.TileHeight, tile.Bounds.Height));
                    Assert.All(strip.Items.Where(item => !item.IsPlaceholder), item =>
                        Assert.Equal(new PixelSize(layout.DecodeWidth, layout.DecodeHeight), item.Bitmap!.PixelSize));
                }
            }
            finally { window.Close(); vm.Close(); await vm.KeyFrameStrip.IdleTask; }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ExpandedStripScrollsByRowsAndCollapsesOnEscapeOrClick()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            locale.SwitchLanguage("zh-CN");
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            var vm = new MainWindowViewModel(
                new DialogService(DispatchProxy.Create<IDialogManager, UnusedDialogs>()), new MemoryConfiguration())
            {
                // 智能剪辑模式下导航条逐帧显示，三行都有画面。
                VideoPath = Path.Combine(TSCutter.GUI.Tests.FFmpeg.NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.ts"),
                IsFrameAccurateMode = true
            };
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 800 };
            long DisplayedPts() => (long)typeof(MainWindowViewModel).GetField("_displayedFramePts",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;
            try
            {
                var load = typeof(MainWindowViewModel).GetMethod("LoadVideoAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                Assert.True(await (Task<bool>)load.Invoke(vm, new object?[] { null })!);
                window.Show();
                await vm.KeyFrameStrip.IdleTask;
                var strip = window.FindControl<KeyFrameStripControl>("KeyFrameStripView")!;
                var expanded = window.FindControl<KeyFrameStripControl>("KeyFrameStripExpandedView")!;
                var popup = window.FindControl<Popup>("KeyFrameStripPopup")!;
                var button = window.FindControl<Button>("KeyFrameStripExpandButton")!;
                var timeline = window.FindControl<TimelineControl>("MainTimeline")!;
                var perRow = strip.VisibleCapacity;
                async Task SettleAsync()
                {
                    var deadline = DateTime.UtcNow.AddSeconds(10);
                    while ((!timeline.IsEffectivelyEnabled || vm.IsDecoding) && DateTime.UtcNow < deadline)
                        await Task.Delay(10);
                    await vm.KeyFrameStrip.IdleTask;
                    Dispatcher.UIThread.RunJobs();
                }
                void Expand()
                {
                    var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                    window.MouseDown(center, Avalonia.Input.MouseButton.Left);
                    window.MouseUp(center, Avalonia.Input.MouseButton.Left);
                }

                // 先移到中段，上方、下方各一行都有画面。
                var frames = TSCutter.GUI.Tests.Editing.FrameAccurateExportTests.DecodeFrames(vm.VideoPath);
                Assert.True(frames.Count > perRow * 5);
                await vm.SeekToKeyFrameAndDrawFrameAsync(frames[perRow * 2]);
                await SettleAsync();
                Expand();
                Assert.True(popup.IsOpen);
                Assert.Equal(perRow * 3, vm.KeyFrameStrip.VisibleCount);
                await SettleAsync();
                Assert.Equal(strip.Layout.Height * 3, expanded.Height);
                Assert.Equal(perRow, expanded.VisibleCapacity);
                var tiles = expanded.GetTiles();
                Assert.Equal(perRow * 3, tiles.Count);
                Assert.Equal(DisplayedPts(), tiles.Single(tile => tile.Item.IsCurrent).Item.Pts);
                Assert.Equal(1, tiles.Select((tile, index) => (tile, index)).Single(pair => pair.tile.Item.IsCurrent).index / perRow);
                // 导航条本身仍显示中间一行。
                Assert.Equal(tiles.Skip(perRow).Take(perRow).Select(tile => tile.Item.Pts),
                    strip.GetTiles().Select(tile => tile.Item.Pts));
                // 各主题下展开层都有不透明背景，盖住底下的预览画面和时间轴；设置环境变量时保存截图以便目视检查。
                var capture = Environment.GetEnvironmentVariable("TSCUTTER_KEYFRAME_STRIP_CAPTURE");
                foreach (var theme in new[] { ClassicTheme.Standard, CustomTheme.Windows10, CustomTheme.Windows11,
                             CustomTheme.Windows11Dark, CustomTheme.MacOS, CustomTheme.MacOSDark })
                {
                    Avalonia.Application.Current!.RequestedThemeVariant = theme;
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    // 换主题时导航条尺寸可能变化，展开层随之收起，重新展开。
                    if (!popup.IsOpen)
                    {
                        Expand();
                        await SettleAsync();
                    }
                    Assert.True(popup.IsOpen);
                    var frame = window.FindControl<Border>("KeyFrameStripPopupFrame")!;
                    Assert.IsAssignableFrom<ISolidColorBrush>(frame.Background);
                    Assert.Equal(255, ((ISolidColorBrush)frame.Background!).Color.A);
                    if (capture is not { Length: > 0 })
                        continue;
                    Directory.CreateDirectory(capture);
                    // 无头平台的弹出层画在窗口的覆盖层里，截窗口即可。
                    using var bitmap = new RenderTargetBitmap(new PixelSize((int)window.Bounds.Width * 2,
                        (int)window.Bounds.Height * 2), new Vector(192, 192));
                    bitmap.Render(window);
                    bitmap.Save(Path.Combine(capture, $"Expanded-{theme.Key}.png"));
                }
                Avalonia.Application.Current!.RequestedThemeVariant = ClassicTheme.Standard;
                Dispatcher.UIThread.RunJobs();
                if (!popup.IsOpen)
                    Expand();
                await SettleAsync();
                Assert.True(popup.IsOpen);

                window.KeyPress(Avalonia.Input.Key.Escape, Avalonia.Input.RawInputModifiers.None,
                    Avalonia.Input.PhysicalKey.Escape, null);
                Assert.False(popup.IsOpen);
                Assert.Equal(perRow, vm.KeyFrameStrip.VisibleCount);

                // 滚轮每格移动一行，展开层保持打开。
                Expand();
                await SettleAsync();
                var before = vm.KeyFrameStrip.Items.ToArray();
                var expected = before[Array.FindIndex(before, item => item.IsCurrent) + perRow];
                Assert.False(expected.IsPlaceholder);
                Assert.True(expanded.ApplyWheel(new Vector(0, -1), Avalonia.Input.KeyModifiers.None, (ulong)Environment.TickCount64));
                await Task.Delay(50);
                await SettleAsync();
                Assert.True(popup.IsOpen);
                Assert.Equal(expected.Pts, DisplayedPts());

                // 点击画面：收起并定位过去。
                var target = expanded.GetTiles().First(tile => !tile.Item.IsPlaceholder && !tile.Item.IsCurrent);
                var root = (TopLevel)expanded.GetVisualRoot()!;
                var point = expanded.TranslatePoint(target.Bounds.Center, root)!.Value;
                root.MouseDown(point, Avalonia.Input.MouseButton.Left);
                Assert.True(popup.IsOpen);
                root.MouseUp(point, Avalonia.Input.MouseButton.Left);
                Assert.False(popup.IsOpen);
                await SettleAsync();
                Assert.Equal(target.Item.Pts, DisplayedPts());
                Assert.Equal(perRow, vm.KeyFrameStrip.VisibleCount);

                // 收起后的第一次点击就能再次展开，不需要额外点击来释放旧弹层的指针捕获。
                Expand();
                Assert.True(popup.IsOpen);
            }
            finally { window.Close(); vm.Close(); await vm.KeyFrameStrip.IdleTask; }
            return true;
        }, CancellationToken.None);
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

    public class UnusedDialogs : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) => null;
    }

    [Fact]
    public async Task StepsCenterTheWindowAndReuseCachedPicturesInBothDirections()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var fake = new FakeService();
            var vm = new KeyFrameStripViewModel(() => fake);
            vm.SetSource(new("one.mp4", null, true));
            try
            {
                vm.RequestAt(10, immediate: true);
                await vm.IdleTask;
                foreach (var direction in new[] { 1, 1, -1, -1 })
                {
                    var original = vm.Items.ToArray();
                    var next = original[4 + direction];
                    Assert.True(vm.PreviewStep(direction));
                    Assert.Equal(next.Pts, vm.Items[4].Pts);
                    Assert.Same(next.Bitmap, vm.Items[4].Bitmap);
                    await vm.IdleTask;
                    Assert.Equal(Enumerable.Range((int)next.Pts - 4, 9).Select(pts => (long)pts),
                        vm.Items.Select(item => item.Pts));
                }
                Assert.Single(fake.Targets);
                Assert.Equal(1, fake.MaximumConcurrency);
            }
            finally { vm.SetSource(null); await vm.IdleTask; }
            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(9, 10, 0, 2)]
    [InlineData(9, 10, 4, 6)]
    [InlineData(9, 10, 8, 10)]
    [InlineData(9, 0, 8, 4)]
    [InlineData(6, 10, 5, 11)]
    [InlineData(4, 10, 3, 11)]
    [InlineData(48, 100, 47, 101)]
    [InlineData(3, 10, 2, 10)]
    [InlineData(2, 10, 1, 11)]
    [InlineData(1, 10, 0, 10)]
    public async Task NavigationCentersTheSelectedFrameAndReusesPictures(int count, int time, int index, int expectedStart)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var fake = new FakeService();
            var vm = new KeyFrameStripViewModel(() => fake);
            vm.SetVisibleCount(count);
            vm.SetSource(new("one.mp4", null, true));
            try
            {
                vm.RequestAt(time, immediate: true);
                await vm.IdleTask;
                var original = vm.Items.ToArray();
                var clicked = original[index];
                vm.RequestAt(clicked.Timestamp.TotalSeconds, immediate: true, currentPts: clicked.Pts);
                await vm.IdleTask;
                Assert.Equal(Enumerable.Range(expectedStart, count).Select(pts => (long)pts),
                    vm.Items.Select(item => item.Pts));
                Assert.Equal(clicked.Pts, vm.Items[(count - 1) / 2].Pts);
                Assert.True(vm.Items[(count - 1) / 2].IsCurrent);
                foreach (var item in vm.Items.Where(item => original.Any(old => old.Pts == item.Pts)))
                    Assert.Same(original.Single(old => old.Pts == item.Pts).Bitmap, item.Bitmap);
            }
            finally { vm.SetSource(null); await vm.IdleTask; }
            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(10, 14, 14, 6, 9)]
    [InlineData(10, 16, 14, 8, 9)]
    [InlineData(0, 2, 2, 0, 3)]
    public async Task CenteredWindowClampsAtTheEndAndFillsShortVideos(int time, int end, int clicked, int expectedStart, int expectedCount)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var fake = new FakeService { EndPts = end };
            var vm = new KeyFrameStripViewModel(() => fake);
            vm.SetSource(new("one.mp4", null, true));
            try
            {
                vm.RequestAt(time, immediate: true);
                await vm.IdleTask;
                vm.RequestAt(clicked, immediate: true, currentPts: clicked);
                await vm.IdleTask;
                Assert.Equal(Enumerable.Range(expectedStart, expectedCount).Select(pts => (long)pts), vm.Items.Select(item => item.Pts));
                Assert.Equal(clicked, vm.Items.Single(item => item.IsCurrent).Pts);
                Assert.DoesNotContain(vm.Items, item => item.IsPlaceholder);
                Assert.Single(fake.Targets);
            }
            finally { vm.SetSource(null); await vm.IdleTask; }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task RepeatedNavigationKeepsTheCenteredWindowAfterSeekConfirmation()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var fake = new FakeService();
            var vm = new KeyFrameStripViewModel(() => fake);
            vm.SetSource(new("one.mp4", null, true));
            try
            {
                vm.RequestAt(10, immediate: true);
                await vm.IdleTask;
                vm.RequestAt(12, immediate: true, currentPts: 12);
                await vm.IdleTask;
                fake.NeighborRequests.Clear();
                foreach (var pts in new[] { 14, 12, 16, 16 })
                {
                    vm.RequestAt(pts, immediate: true, currentPts: pts);
                    await vm.IdleTask;
                    var displayed = vm.Items;
                    var decoded = fake.NeighborRequests.Count;
                    vm.RequestAt(pts, immediate: true);
                    await vm.IdleTask;
                    Assert.Same(displayed, vm.Items);
                    Assert.Equal(decoded, fake.NeighborRequests.Count);
                    Assert.Equal(pts, vm.Items.Single(item => item.IsCurrent).Pts);
                }
                Assert.Equal(Enumerable.Range(12, 9).Select(pts => (long)pts), vm.Items.Select(item => item.Pts));
                Assert.Single(fake.Targets);
            }
            finally { vm.SetSource(null); await vm.IdleTask; }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ClickingWhileAnEdgeIsLoadingKeepsTheLatestWindowAndSelection()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var fake = new FakeService();
            var vm = new KeyFrameStripViewModel(() => fake);
            vm.SetSource(new("one.mp4", null, true));
            try
            {
                vm.RequestAt(10, immediate: true);
                await vm.IdleTask;
                fake.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                vm.RequestAt(12, immediate: true, currentPts: 12);
                Assert.Single(fake.NeighborRequests);
                Assert.Contains(vm.Items, item => item.IsPlaceholder);
                vm.Cancel();
                vm.RequestAt(14, immediate: true, currentPts: 14);
                fake.Gate.SetResult();
                await vm.IdleTask;
                Assert.Equal(Enumerable.Range(10, 9).Select(pts => (long)pts), vm.Items.Select(item => item.Pts));
                Assert.Equal(14, vm.Items.Single(item => item.IsCurrent).Pts);
                Assert.Single(fake.Targets);
                Assert.Equal(1, fake.MaximumConcurrency);
            }
            finally { fake.Gate?.TrySetResult(); vm.SetSource(null); await vm.IdleTask; }
            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task PartialLeftEdgeReloadsOneWindowAndReusesCachedPictures(int target)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var fake = new FakeService { StartAtTarget = true };
            var vm = new KeyFrameStripViewModel(() => fake);
            vm.SetSource(new("one.ts", null, true));
            try
            {
                vm.RequestAt(10, immediate: true);
                await vm.IdleTask;
                Assert.Equal(4, vm.Items.Count(item => item.IsPlaceholder));
                var current = vm.Items.Single(item => item.Pts == target);
                fake.StartAtTarget = false;
                vm.RequestAt(target, immediate: true, currentPts: target);
                await vm.IdleTask;
                Assert.Equal(new double[] { 10, target }, fake.Targets);
                if (target == 10)
                    Assert.Empty(fake.NeighborRequests);
                else
                    Assert.All(fake.NeighborRequests, request => Assert.Equal(1, request.Direction));
                Assert.Equal(Enumerable.Range(target - 4, 9).Select(pts => (long)pts), vm.Items.Select(item => item.Pts));
                Assert.Same(current.Bitmap, vm.Items.Single(item => item.IsCurrent).Bitmap);
                Assert.Equal(1, fake.MaximumConcurrency);
            }
            finally { vm.SetSource(null); await vm.IdleTask; }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task FailedNeighborReadReloadsTheCurrentWindow()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var fake = new FakeService();
            var vm = new KeyFrameStripViewModel(() => fake);
            vm.SetSource(new("one.mp4", null, true));
            try
            {
                vm.RequestAt(10, immediate: true);
                await vm.IdleTask;
                vm.SetVisibleCount(10);
                fake.FailNextNeighbor = true;
                vm.RequestAt(10, immediate: true, currentPts: 10);
                await vm.IdleTask;
                Assert.Equal(new double[] { 10, 10 }, fake.Targets);
                Assert.Single(fake.NeighborRequests);
                Assert.Equal(Enumerable.Range(6, 10).Select(pts => (long)pts), vm.Items.Select(item => item.Pts));
                Assert.Equal(10, vm.Items.Single(item => item.IsCurrent).Pts);
                Assert.Equal(1, fake.MaximumConcurrency);
            }
            finally { vm.SetSource(null); await vm.IdleTask; }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task RepeatedStepsAndCanceledPrefetchKeepTheLatestWindow()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var fake = new FakeService();
            var vm = new KeyFrameStripViewModel(() => fake);
            vm.SetSource(new("one.mp4", null, true));
            vm.RequestAt(10, true);
            await vm.IdleTask;
            fake.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                Assert.True(vm.PreviewStep(1));
                Assert.True(vm.PreviewStep(1));
                Assert.Equal(12, vm.Items.Single(item => item.IsCurrent).Timestamp.TotalSeconds);
                Assert.Contains(vm.Items, item => item.IsPlaceholder);
                fake.Gate.SetResult();
                await vm.IdleTask;
                Assert.Equal(Enumerable.Range(8, 9).Select(pts => (long)pts), vm.Items.Select(item => item.Pts));
                Assert.Single(fake.Targets);
                Assert.Equal(7, fake.NeighborRequests.Count);
                Assert.Equal(1, fake.MaximumConcurrency);
                fake.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                for (var index = 0; index < 7; index++)
                    Assert.True(vm.PreviewStep(1));
                Assert.Equal(19, vm.Items.Single(item => item.IsCurrent).Pts);
                Assert.True(vm.PreviewStep(1));
                Assert.True(vm.PreviewStep(1));
                var waiting = vm.Items;
                Assert.Equal(21, waiting[4].Pts);
                Assert.False(vm.PreviewStep(1));
                Assert.Same(waiting, vm.Items);
                vm.RequestAt(24, immediate: true, currentPts: 24);
                fake.Gate.SetResult();
                await vm.IdleTask;
                Assert.Equal(24, vm.Items[4].Pts);
                Assert.DoesNotContain(vm.Items, item => item.IsPlaceholder);
                Assert.Equal(1, fake.MaximumConcurrency);
            }
            finally { fake.Gate.TrySetResult(); vm.SetSource(null); await vm.IdleTask; }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task InitialFramesFillProgressivelyAndUncachedJumpsClearImmediately()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var fake = new FakeService { PauseAfterFirst = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            var vm = new KeyFrameStripViewModel(() => fake);
            vm.SetSource(new("one.mp4", null, true));
            try
            {
                vm.RequestAt(0, immediate: true);
                await fake.FirstFrameReady.Task;
                Assert.Equal(0, vm.Items[0].Pts);
                Assert.NotNull(vm.Items[0].Bitmap);
                Assert.Equal("CRA", vm.Items[0].KeyFrameType);
                Assert.All(vm.Items.Skip(1), item => Assert.True(item.IsPlaceholder));
                var partiallyLoaded = vm.Items;
                vm.RequestAt(0, immediate: true, currentPts: 0);
                Assert.Same(partiallyLoaded, vm.Items);
                Assert.Single(fake.Targets); // 主预览确认同一位置不能重新清空或解码。

                var published = new List<long>();
                vm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(vm.Items))
                        published.AddRange(vm.Items.Where(item => !item.IsPlaceholder).Select(item => item.Pts));
                };
                vm.RequestAt(100, immediate: true);
                Assert.Equal(9, vm.Items.Count);
                Assert.All(vm.Items, item => Assert.True(item.IsPlaceholder));
                fake.PauseAfterFirst.SetResult();
                await vm.IdleTask;
                Assert.DoesNotContain(published, pts => pts < 96);
                Assert.Equal(100, vm.Items.Single(item => item.IsCurrent).Pts);
                Assert.DoesNotContain(vm.Items, item => item.IsPlaceholder);

                vm.RequestAt(0, immediate: true);
                Assert.Equal(0, vm.Items[0].Pts);
                await vm.IdleTask;
                Assert.Equal(new double[] { 0, 100 }, fake.Targets); // 返回已缓存位置时仍直接复用。
                // 非常接近的秒数仍可能对应不同的目标帧，不能把精确确认合并到旧目标。
                fake.PauseAfterFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
                vm.RequestAt(9.99999995, immediate: true);
                vm.RequestAt(10, immediate: true, currentPts: 10);
                fake.PauseAfterFirst.SetResult();
                await vm.IdleTask;
                Assert.Equal(10, vm.Items.Single(item => item.IsCurrent).Pts);
            }
            finally
            {
                fake.PauseAfterFirst.TrySetResult();
                vm.SetSource(null);
                await vm.IdleTask;
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PlaybackSuspensionShowsOnlyPlaceholdersUntilResumed()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var fake = new FakeService { PauseAfterFirst = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            var vm = new KeyFrameStripViewModel(() => fake);
            vm.SetSource(new("one.mp4", null, true));
            try
            {
                vm.RequestAt(0, immediate: true);
                await fake.FirstFrameReady.Task;
                var firstBitmap = vm.Items[0].Bitmap;
                vm.SetSuspended(true);
                fake.PauseAfterFirst.SetResult();
                await vm.IdleTask;
                Assert.Equal(vm.VisibleCount, vm.Items.Count);
                Assert.All(vm.Items, item => Assert.True(item.IsPlaceholder));
                vm.SetVisibleCount(12);
                vm.RequestAt(100, immediate: true);
                await vm.IdleTask;
                Assert.Equal(12, vm.Items.Count);
                Assert.All(vm.Items, item => Assert.True(item.IsPlaceholder));
                Assert.Single(fake.Targets);
                vm.SetSuspended(false);
                vm.RequestAt(0, immediate: true);
                await vm.IdleTask;
                Assert.DoesNotContain(vm.Items, item => item.IsPlaceholder);
                Assert.Same(firstBitmap, vm.Items[0].Bitmap);
            }
            finally { fake.PauseAfterFirst.TrySetResult(); vm.SetSource(null); await vm.IdleTask; }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ResizingReusesPicturesAndDebouncesAdditionalDecoding()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var fake = new FakeService();
            var vm = new KeyFrameStripViewModel(() => fake);
            vm.SetSource(new("one.mp4", null, true));
            vm.RequestAt(100, true);
            await vm.IdleTask;
            var original = vm.Items.ToDictionary(item => item.Pts, item => item.Bitmap);
            try
            {
                vm.SetVisibleCount(18);
                Assert.Equal(18, vm.Items.Count);
                Assert.Equal(9, vm.Items.Count(item => item.IsPlaceholder));
                foreach (var item in vm.Items.Where(item => !item.IsPlaceholder))
                    Assert.Same(original[item.Pts], item.Bitmap);
                await vm.IdleTask;
                Assert.Equal(18, vm.Items.Count);
                Assert.DoesNotContain(vm.Items, item => item.IsPlaceholder);
                Assert.Equal(9, fake.NeighborRequests.Count);
                Assert.Single(fake.Targets);
                vm.SetVisibleCount(6);
                await vm.IdleTask;
                Assert.Equal(6, vm.Items.Count);
                Assert.Equal(9, fake.NeighborRequests.Count);
                foreach (var count in new[] { 19, 22, 24 })
                {
                    vm.SetVisibleCount(count);
                    await Task.Delay(35);
                }
                Assert.Equal(9, fake.NeighborRequests.Count);
                await vm.IdleTask;
                Assert.Equal(24, vm.Items.Count);
                Assert.DoesNotContain(vm.Items, item => item.IsPlaceholder);
                Assert.Equal(100, vm.Items.Single(item => item.IsCurrent).Pts);
                Assert.Equal(15, fake.NeighborRequests.Count);
                Assert.Single(fake.Targets);
                Assert.Equal(1, fake.MaximumConcurrency);
                fake.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                vm.SetVisibleCount(48);
                await Task.Delay(250);
                vm.SetVisibleCount(12);
                fake.Gate.SetResult();
                await vm.IdleTask;
                Assert.Equal(12, vm.Items.Count);
                Assert.DoesNotContain(vm.Items, item => item.IsPlaceholder);
                Assert.Equal(100, vm.Items.Single(item => item.IsCurrent).Pts);
                vm.SetVisibleCount(1000);
                await vm.IdleTask;
                Assert.Equal(KeyFrameStripViewModel.MaximumVisibleCount, vm.Items.Count);
                Assert.InRange(vm.CachedCount, vm.Items.Count, vm.CacheLimit);
            }
            finally { fake.Gate?.TrySetResult(); vm.SetSource(null); await vm.IdleTask; }
            return true;
        }, CancellationToken.None);
    }

    [TSCutter.GUI.Tests.FFmpeg.NativeMediaFact("keyframes")]
    public async Task StripFillsRequestedCountsAtStartMiddleAndEnd()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var directory = TSCutter.GUI.Tests.FFmpeg.NativeTestEnvironment.FixtureDirectory("keyframes");
            foreach (var name in new[] { "variable.mp4", "hevc-hlg.ts", "single.mp4" })
            {
                var path = Path.Combine(directory, name);
                var expected = System.Text.Json.JsonSerializer.Deserialize<double[]>(File.ReadAllText(path + ".json"))!;
                await using var service = new KeyFrameStripService();
                await service.OpenAsync(new(path, null, true), CancellationToken.None);
                foreach (var count in new[] { 1, 18, 48 })
                foreach (var target in new[] { 0, expected[^1] / 2, expected[^1] + 1 })
                {
                    var pictures = new List<KeyFrameStripFrame>();
                    try
                    {
                        var range = await service.ReadAsync(target, _ => false, pictures.Add,
                            CancellationToken.None, frameCount: count);
                        Assert.Equal(Math.Min(count, expected.Length), range.Frames.Count);
                        var times = range.Frames.Select(frame => frame.Timestamp.TotalSeconds).ToArray();
                        Assert.Equal(expected.Last(time => time <= target), times.Last(time => time <= target), 3);
                        var first = Array.FindIndex(expected, time => Math.Abs(time - times[0]) < 0.001);
                        Assert.Equal(expected.Skip(first).Take(times.Length).Select(time => Math.Round(time, 3)),
                            times.Select(time => Math.Round(time, 3)));
                    }
                    finally { foreach (var frame in pictures) frame.Bitmap?.Dispose(); }
                }
            }
            return true;
        }, CancellationToken.None);
    }

    /// <summary>居中导航沿移动方向批量预取，前后逐帧复用窗口及预取缓存。</summary>
    [Fact]
    public async Task CenteredStepsPrefetchBothDirectionsInBatches()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var fake = new BatchFakeService();
            var vm = new KeyFrameStripViewModel(() => fake);
            vm.SetSource(new("one.ts", null, true, EveryFrame: true));
            try
            {
                vm.RequestAt(30, immediate: true);
                await vm.IdleTask;
                for (var current = 29; current >= 24; current--)
                {
                    Assert.True(vm.PreviewStep(-1));
                    await vm.IdleTask;
                    Assert.Equal(current, vm.Items[4].Pts);
                    Assert.Equal(Enumerable.Range(current - 4, 9).Select(pts => (long)pts), vm.Items.Select(item => item.Pts));
                }
                Assert.Equal((26L, -1, 9), fake.BatchRequests[0]);
                Assert.All(fake.BatchRequests, request => Assert.Equal(-1, request.Direction));
                Assert.Empty(fake.SingleRequests);
                vm.RequestAt(60, immediate: true);
                await vm.IdleTask;
                Assert.True(vm.PreviewStep(1));
                await vm.IdleTask;
                Assert.Contains((64L, 1, 5), fake.BatchRequests);
                Assert.True(vm.PreviewStep(1));
                await vm.IdleTask;
                Assert.Equal((64L, 1, 5), fake.BatchRequests[^1]);
                Assert.Equal(2, fake.BatchRequests.Count);
                Assert.Equal(Enumerable.Range(58, 9).Select(pts => (long)pts), vm.Items.Select(item => item.Pts));
                Assert.Equal(62, vm.Items[4].Pts);
                Assert.Empty(fake.SingleRequests);
            }
            finally { vm.SetSource(null); await vm.IdleTask; }
            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task ContinuousCenteredStepsRefillThePrefetchMarginInBatches(int direction)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var fake = new BatchFakeService();
            var vm = new KeyFrameStripViewModel(() => fake);
            vm.SetVisibleCount(9);
            vm.SetSource(new("one.ts", null, true, EveryFrame: true));
            try
            {
                vm.RequestAt(100, immediate: true);
                await vm.IdleTask;
                for (var step = 1; step <= 30; step++)
                {
                    Assert.True(vm.PreviewStep(direction));
                    Assert.Equal(100 + step * direction, vm.Items[4].Pts);
                    // 首步建立窗口外缓存后，每步都已有边缘图片，不先显示占位图。
                    if (step > 1)
                        Assert.DoesNotContain(vm.Items, item => item.IsPlaceholder);
                    await vm.IdleTask;
                    Assert.DoesNotContain(vm.Items, item => item.IsPlaceholder);
                }
                Assert.Equal(direction < 0 ? (96L, -1, 9) : (104L, 1, 1), fake.BatchRequests[0]);
                // 向后首批为 FillEdgesAsync 多读一屏；向前首批只补窗口边缘缺少的一帧。
                // 其余批次均为窗口外预取，不能退化成每步补一帧。
                var prefetch = fake.BatchRequests.Skip(1).ToArray();
                Assert.All(prefetch, request => Assert.True(request.Count >= 2));
                Assert.InRange(fake.BatchRequests.Count, 1, direction < 0 ? 8 : 9);
                Assert.Empty(fake.SingleRequests);
            }
            finally { vm.SetSource(null); await vm.IdleTask; }
            return true;
        }, CancellationToken.None);
    }

    private sealed class BatchFakeService : IKeyFrameStripService
    {
        public List<(long Pts, int Direction, int Count)> BatchRequests { get; } = [];
        public List<long> SingleRequests { get; } = [];
        private static KeyFrameStripFrame Frame(long pts, Func<long, bool> isCached) =>
            new(pts, TimeSpan.FromSeconds(pts), isCached(pts) ? null :
                new WriteableBitmap(new PixelSize(32, 18), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque), "P");
        public Task OpenAsync(KeyFrameStripSource source, CancellationToken token) => Task.CompletedTask;
        public Task<KeyFrameStripRange> ReadAsync(double target, Func<long, bool> isCached,
            Action<KeyFrameStripFrame> received, CancellationToken token, Action<KeyFrameStripRange>? progress = null, int frameCount = 9)
        {
            var start = Math.Max(0, (int)target - (frameCount - 1) / 2);
            var frames = Enumerable.Range(start, frameCount).Select(pts => Frame(pts, isCached)).ToArray();
            foreach (var frame in frames)
                received(frame);
            return Task.FromResult(new KeyFrameStripRange(frames.Select(frame => frame with { Bitmap = null }).ToArray(), start == 0, false));
        }
        public Task<KeyFrameStripFrame?> ReadNeighborAsync(KeyFrameStripFrame anchor, int direction,
            Func<long, bool> isCached, CancellationToken token)
        {
            SingleRequests.Add(anchor.Pts);
            return Task.FromResult<KeyFrameStripFrame?>(Frame(anchor.Pts + direction, isCached));
        }
        public Task<IReadOnlyList<KeyFrameStripFrame>> ReadNeighborsAsync(KeyFrameStripFrame anchor, int direction, int count,
            Func<long, bool> isCached, CancellationToken token)
        {
            BatchRequests.Add((anchor.Pts, direction, count));
            IReadOnlyList<KeyFrameStripFrame> frames = Enumerable.Range(1, count)
                .Select(offset => anchor.Pts + offset * direction).Where(pts => pts >= 0)
                .Select(pts => Frame(pts, isCached)).ToArray();
            return Task.FromResult(frames);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>打开时一直等到被取消，用于模拟关闭视频时解码实例仍在打开。</summary>
    private sealed class SlowOpenService : IKeyFrameStripService
    {
        public TaskCompletionSource Opening { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }
        public async Task OpenAsync(KeyFrameStripSource source, CancellationToken token)
        {
            Opening.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        }
        public Task<KeyFrameStripRange> ReadAsync(double target, Func<long, bool> isCached,
            Action<KeyFrameStripFrame> received, CancellationToken token, Action<KeyFrameStripRange>? progress = null,
            int frameCount = 9) => throw new InvalidOperationException("The strip must not read before opening.");
        public Task<KeyFrameStripFrame?> ReadNeighborAsync(KeyFrameStripFrame anchor, int direction,
            Func<long, bool> isCached, CancellationToken token) => Task.FromResult<KeyFrameStripFrame?>(null);
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeService : IKeyFrameStripService
    {
        public List<double> Targets { get; } = [];
        public List<(long Pts, int Direction)> NeighborRequests { get; } = [];
        public TaskCompletionSource? Gate { get; set; }
        public TaskCompletionSource? PauseAfterFirst { get; set; }
        public TaskCompletionSource FirstFrameReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }
        public bool FailNextNeighbor { get; set; }
        public bool StartAtTarget { get; set; }
        public long? EndPts { get; init; }
        public int MaximumConcurrency { get; private set; }
        private int concurrency;
        public Task OpenAsync(KeyFrameStripSource source, CancellationToken token) => Task.CompletedTask;
        public async Task<KeyFrameStripRange> ReadAsync(double target, Func<long, bool> isCached,
            Action<KeyFrameStripFrame> received, CancellationToken token, Action<KeyFrameStripRange>? progress = null, int frameCount = 9)
        {
            Targets.Add(target);
            MaximumConcurrency = Math.Max(MaximumConcurrency, ++concurrency);
            try
            {
                // 故意忽略取消，以验证迟到的解码结果也无法覆盖新目标或新文件。
                if (Gate is not null)
                    await Gate.Task;
                var start = Math.Max(0, (int)target - (StartAtTarget ? 0 : (frameCount - 1) / 2));
                var frames = Enumerable.Range(start, frameCount).Where(time => EndPts is null || time <= EndPts).Select(time =>
                    new KeyFrameStripFrame(time, TimeSpan.FromSeconds(time), isCached(time) ? null :
                        new WriteableBitmap(new PixelSize(32, 18), new Vector(96, 96),
                            PixelFormat.Bgra8888, AlphaFormat.Opaque), "CRA")).ToArray();
                var partial = new List<KeyFrameStripFrame>();
                foreach (var frame in frames)
                {
                    received(frame);
                    partial.Add(frame with { Bitmap = null });
                    progress?.Invoke(new(partial.ToArray(), start == 0, false));
                    if (partial.Count == 1 && PauseAfterFirst is { } pause)
                    {
                        FirstFrameReady.TrySetResult();
                        await pause.Task;
                    }
                }
                return new(frames.Select(frame => frame with { Bitmap = null }).ToArray(), start == 0, frames[^1].Pts == EndPts);
            }
            finally { concurrency--; }
        }
        public async Task<KeyFrameStripFrame?> ReadNeighborAsync(KeyFrameStripFrame anchor, int direction,
            Func<long, bool> isCached, CancellationToken token)
        {
            NeighborRequests.Add((anchor.Pts, direction));
            MaximumConcurrency = Math.Max(MaximumConcurrency, ++concurrency);
            try
            {
                if (Gate is not null)
                    await Gate.Task;
                if (FailNextNeighbor)
                {
                    FailNextNeighbor = false;
                    throw new InvalidOperationException("Unable to locate the adjacent keyframe within the scan budget.");
                }
                var pts = anchor.Pts + direction;
                if (pts < 0 || EndPts is { } end && pts > end)
                    return null;
                return new(pts, TimeSpan.FromSeconds(pts), isCached(pts) ? null :
                    new WriteableBitmap(new PixelSize(32, 18), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque), "CRA");
            }
            finally { concurrency--; }
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
