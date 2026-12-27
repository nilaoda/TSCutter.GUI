using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Splat;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Tests.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.UI;
using TSCutter.GUI.Utils;
using TSCutter.GUI.Utils.Media;
using TSCutter.GUI.ViewModels;
using TSCutter.GUI.ViewModels.Preview;
using Xunit;

namespace TSCutter.GUI.Tests.Preview;

/// <summary>
/// 带 B 帧时关键帧的解码时间早于显示时间：按时间定位须停在显示时间不早于目标的第一个关键帧，
/// 关键帧总览与图集标出的时间须与画面一致。
/// </summary>
[Collection("Avalonia UI")]
public sealed class KeyFrameTimeTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts")]
    [InlineData("h264.m2ts")]
    [InlineData("h264-422-interlaced.ts")]
    [InlineData("open-gop.ts")]
    [InlineData("hevc-cra.ts")]
    [InlineData("mpeg2-pulldown.ts")]
    [InlineData("wrap.ts")]
    [InlineData("hevc-cra.mp4")]
    [InlineData("open-gop-flat.mp4")]
    public Task SeekingToAKeyFrameTimeShowsThatKeyFrame(string name) => AssertKeyFrameTimesAsync(Fixture("frameaccurate", name));

    [NativeMediaTheory("avi")]
    [InlineData("divx.avi")]
    [InlineData("h264-open.avi")]
    [InlineData("mpeg2.avi")]
    public Task SeekingInAviToAKeyFrameTimeShowsThatKeyFrame(string name) => AssertKeyFrameTimesAsync(Fixture("avi", name));

    [NativeMediaTheory("remux")]
    [InlineData("open-gop.mp4")]
    [InlineData("vfr.mp4")]
    public Task SeekingInMp4ToAKeyFrameTimeShowsThatKeyFrame(string name) => AssertKeyFrameTimesAsync(Fixture("remux", name));

    private static Task AssertKeyFrameTimesAsync(string path) => RunAsync(async () =>
    {
        using var video = new VideoInstance(path, false);
        await video.InitVideoAsync();
        var keys = new List<(long Pts, TimeSpan Time)> { Release(await video.DecodeNextFrameAsync()) };
        while (keys.Count < 25 && Release(await video.DecodeNextFrameAsync()) is var next && next.Pts > keys[^1].Pts)
            keys.Add(next);
        Assert.True(keys.Count >= 3);

        // 倒序定位，避免顺序读取掩盖定位偏差。
        foreach (var key in Enumerable.Reverse(keys))
            Assert.Equal(key, Release(await video.DecodeAtTimeAsync(key.Time)));
        for (var index = 1; index < keys.Count; index++)
        {
            var middle = (keys[index - 1].Time + keys[index].Time) / 2;
            Assert.Equal(keys[index], Release(await video.DecodeAtTimeAsync(middle)));
        }
    });

    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts")]
    [InlineData("hevc-cra.ts")]
    [InlineData("hevc-cra.mp4")]
    public Task OverviewTimesMatchThePicturesAndTheJump(string name) => RunAsync(async () =>
    {
        var path = Fixture("frameaccurate", name);
        var overview = new KeyFrameOverviewWindowViewModel { FilePath = path };
        var main = new MainWindowViewModel(
            new DialogService(DispatchProxy.Create<IDialogManager, ExportDialogManager>()), new RemoveModeWorkflowTests.MemoryConfiguration()) { VideoPath = path };
        try
        {
            await overview.InitializeAsync();
            overview.RequestVisibleRange(0, overview.Tiles.Count);
            await WaitAsync(() => overview.Tiles.All(tile => tile.Thumbnail is not null));
            Assert.True(await (Task<bool>)typeof(MainWindowViewModel).GetMethod("LoadVideoAsync", Private)!.Invoke(main, [null])!);

            using var video = new VideoInstance(path, false);
            await video.InitVideoAsync();
            Assert.True(overview.Tiles.Count >= 4);
            foreach (var tile in Enumerable.Reverse(overview.Tiles))
            {
                Assert.Equal(CommonUtil.FormatSeconds(tile.Timestamp.TotalSeconds, true), tile.TimestampText);
                var picture = await video.DecodeAtTimeAsync(tile.Timestamp, overview.ThumbnailWidth, overview.ThumbnailHeight);
                using (var expected = ImageUtil.CreateThumbnail(picture.Bitmap!, overview.ThumbnailWidth, overview.ThumbnailHeight, 0))
                    Assert.Equal(Pixels(expected), Pixels(tile.Thumbnail!));
                Assert.Equal(tile.Timestamp, Release(picture).Time);

                await (Task)typeof(MainWindowViewModel).GetMethod("OnOverviewTimeSelected", Private)!.Invoke(main, [tile.Timestamp])!;
                Assert.Equal(tile.Timestamp.TotalSeconds, main.Preview.CurrentTime, 3);
            }
            var selected = overview.Tiles[2];
            overview.SelectTile(selected);
            Assert.Equal(selected.Timestamp, overview.SelectedTime);
        }
        finally
        {
            await overview.OnClosedAsync();
            main.Close();
            await main.Strip.KeyFrames.IdleTask;
            await main.Strip.Waveform.IdleTask;
            Dispatcher.UIThread.RunJobs();
        }
    });

    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts")]
    [InlineData("mpeg2-pulldown.ts")]
    public Task ContactSheetCellsShowThePictureTime(string name) => RunAsync(async () =>
    {
        var path = Fixture("frameaccurate", name);
        var sheet = new ThumbnailSheetWindowViewModel(new RemoveModeWorkflowTests.MemoryConfiguration()) { FilePath = path };
        try
        {
            await sheet.InitializeAsync();
            Assert.True(sheet.HasPreview, sheet.StatusText);
            var cells = (IReadOnlyList<ThumbnailSheetCell>)typeof(ThumbnailSheetWindowViewModel)
                .GetField("previewCells", Private)!.GetValue(sheet)!;
            using var video = new VideoInstance(path, false);
            await video.InitVideoAsync();
            Assert.True(cells.Count >= 4);
            foreach (var cell in cells)
            {
                var (_, time) = Release(await video.DecodeAtTimeAsync(cell.Timestamp));
                Assert.Equal(CommonUtil.FormatSeconds(time.TotalSeconds, true), cell.TimestampText);
            }
        }
        finally
        {
            await sheet.OnClosedAsync();
        }
    });

    private static async Task RunAsync(Func<Task> test)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(new LocalizationService());
            await test();
            return true;
        }, CancellationToken.None);
    }

    private static async Task WaitAsync(Func<bool> done)
    {
        for (var attempt = 0; attempt < 400 && !done(); attempt++)
            await Task.Delay(25);
        Assert.True(done());
    }

    private static string Fixture(string group, string name)
    {
        var path = Path.Combine(NativeTestEnvironment.FixtureDirectory(group), name);
        Assert.True(File.Exists(path), $"缺少 {name}；请重新运行 python tools/prepare-test-media.py --group {group}。");
        return path;
    }

    private static byte[] Pixels(Bitmap bitmap)
    {
        var size = bitmap.PixelSize;
        var pixels = new byte[size.Width * size.Height * 4];
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try { bitmap.CopyPixels(new PixelRect(size), handle.AddrOfPinnedObject(), pixels.Length, size.Width * 4); }
        finally { handle.Free(); }
        return pixels;
    }

    private static (long Pts, TimeSpan Time) Release(DecodeResult? result)
    {
        Assert.NotNull(result);
        result.BitmapLease?.Dispose();
        if (result.BitmapLease is null)
            result.Bitmap?.Dispose();
        result.GpuFrame?.Dispose();
        return (result.FramePts, result.FrameTimestamp);
    }
}
