using Avalonia.Headless;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Services.Discs;
using TSCutter.GUI.Tests.Discs;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.UI;
using Xunit;

namespace TSCutter.GUI.Tests.Preview;

/// <summary>往后跳到片尾：逐个关键帧走到最后一个后停住，跳转或定位到最后一个关键帧之后也停在它上面，不报错。</summary>
[Collection("Avalonia UI")]
public sealed class ForwardNavigationEndTests
{
    [NativeMediaTheory("keyframes")]
    [InlineData("fixed.mp4")]
    [InlineData("fixed.ts")]
    [InlineData("hevc.mp4")]
    [InlineData("hevc-mixed-irap.ts")]
    [InlineData("interlaced.ts")]
    [InlineData("single.mp4")]
    public Task StopsAtTheLastKeyframe(string name) => VerifyAsync(Fixture("keyframes", name));

    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.mkv")]
    [InlineData("h264.m2ts")]
    [InlineData("av1.mkv")]
    [InlineData("mpeg2.ts")]
    [InlineData("field-pair-pes.ts")]
    [InlineData("gradual-refresh.ts")]
    public Task StopsAtTheLastKeyframeOfOtherFormats(string name) => VerifyAsync(Fixture("frameaccurate", name));

    [NativeMediaTheory("avi")]
    [InlineData("h264.avi")]
    [InlineData("divx.avi")]
    public Task StopsAtTheLastKeyframeOfAvi(string name) => VerifyAsync(Fixture("avi", name));

    /// <summary>FLV 不能定位到第一个关键帧之前：打开时从片头开始，之后与其他格式相同。</summary>
    [NativeMediaFact("keyframes")]
    public async Task OpensFlvAndStopsAtTheLastKeyframe()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tscutter-end-{Guid.NewGuid():N}.flv");
        try
        {
            FlvTestFile.Write(Fixture("keyframes", "fixed.mp4"), path);
            await VerifyAsync(path);
        }
        finally { File.Delete(path); }
    }

    /// <summary>光盘标题：DVD 不能定位到结尾之后，结尾附近也找不到之后的关键帧，仍要能走到并停在最后一个关键帧。</summary>
    [NativeMediaFact(sampleVariable: "TSCUTTER_DISC_PROJECT_SAMPLE")]
    public async Task RealDiscTitleStopsAtTheLastKeyframe()
    {
        var scan = await DiscScanService.ScanAsync(Environment.GetEnvironmentVariable("TSCUTTER_DISC_PROJECT_SAMPLE")!,
            CancellationToken.None);
        var input = scan.Inputs[scan.RecommendedIndex];
        await DiscIntegrationTests.RunUiAsync(async () =>
        {
            using var video = new VideoInstance(input.SourcePath, discInput: input);
            await video.InitVideoAsync();
            var end = video.GetVideoDurationInSeconds();
            var start = Release(await video.DecodeAtTimeAsync(TimeSpan.FromSeconds(end - 4)));
            var last = start;
            for (var next = Release(await video.DecodeNextFrameAsync()); next != last; next = Release(await video.DecodeNextFrameAsync()))
            {
                Assert.True(next > last);
                last = next;
            }
            Assert.True(last > start);
            foreach (var count in new[] { 10, 20 })
                Assert.Equal(last, Release(await video.DecodeNextFrameAsync(count)));
            Assert.InRange(Release(await video.DecodeNextFrameAsync(-1)), start, last - 1);
            Release(await video.DecodeAtTimeAsync(TimeSpan.FromSeconds(end - 4)));
            Assert.Equal(last, Release(await video.DecodeNextFrameAsync(20)));
            foreach (var seconds in new[] { end - 0.2, end, end + 1 })
                Assert.InRange(Release(await video.DecodeAtTimeAsync(TimeSpan.FromSeconds(seconds))), start, last);
            return true;
        });
    }

    private static async Task VerifyAsync(string path)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var keys = new List<long>();
            using (var reference = new VideoInstance(path))
            {
                await reference.InitVideoAsync();
                while (await reference.DecodeNextSearchFrameAsync(32, 18, CancellationToken.None) is { } frame)
                    keys.Add(Release(frame));
            }
            Assert.NotEmpty(keys);
            var last = keys.Count - 1;

            using var video = new VideoInstance(path);
            await video.InitVideoAsync();
            Assert.Equal(keys[0], Release(await video.DecodeNextFrameAsync()));
            for (var index = 1; index <= last + 2; index++)
                Assert.Equal(keys[Math.Min(index, last)], Release(await video.DecodeNextFrameAsync()));

            for (var from = Math.Max(0, last - 2); from <= last; from++)
            foreach (var count in new[] { 1, 10, 20 })
            {
                Release(await video.DecodeKeyFrameAtPtsAsync(keys[from]));
                Assert.Equal(keys[Math.Min(from + count, last)], Release(await video.DecodeNextFrameAsync(count)));
                Assert.Equal(keys[Math.Min(from + count, last)], video.CurrentPts);
            }
            // 当前是最后一个关键帧之后的普通画面时，同样停在最后一个关键帧。
            if (video.FrameAccurateSupport == FrameAccurateSupport.Supported)
                foreach (var count in new[] { 1, 10 })
                {
                    var pts = Release(await video.DecodeKeyFrameAtPtsAsync(keys[^1]));
                    for (var step = 0; step < 3; step++)
                        if (await video.DecodeAdjacentFrameAsync(pts, 1) is { } next)
                            pts = Release(next);
                    Assert.Equal(keys[^1], Release(await video.DecodeNextFrameAsync(count)));
                }
            // 停住之后仍能往回走。
            Assert.Equal(keys[Math.Max(0, last - 1)], Release(await video.DecodeNextFrameAsync(-1)));

            var end = video.GetVideoDurationInSeconds();
            foreach (var seconds in new[] { (video.PtsToTimeSpan(keys[^1]).TotalSeconds + end) / 2, end, end + 1 })
                Assert.Equal(keys[^1], Release(await video.DecodeAtTimeAsync(TimeSpan.FromSeconds(seconds))));
            return true;
        }, CancellationToken.None);
    }

    private static string Fixture(string group, string name) => Path.Combine(NativeTestEnvironment.FixtureDirectory(group), name);

    private static long Release(DecodeResult? result)
    {
        Assert.NotNull(result);
        result.BitmapLease?.Dispose();
        if (result.BitmapLease is null)
            result.Bitmap?.Dispose();
        result.GpuFrame?.Dispose();
        return result.FramePts;
    }
}
