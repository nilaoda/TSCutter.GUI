using Avalonia.Headless;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.UI;
using Xunit;

namespace TSCutter.GUI.Tests.Preview;

/// <summary>
/// 时间戳跨过 33 位回绕的 TS：回绕前的画面时间戳为负，预览的关键帧扫描与原素材逐一对应。
/// </summary>
[Collection("Avalonia UI")]
public sealed class TimestampWrapPreviewTests
{
    [NativeMediaFact("frameaccurate")]
    public async Task SearchScanFallingBackToFullDecodingKeepsTheFramesBeforeTheWrap()
    {
        // 隔行 4:2:2 H.264 只送关键包时出不了画面，扫描改为完整解码，并从首个失败的关键包之前重新读取。
        // 回绕放在第 10、11 个关键帧之间（每秒一个关键帧），重新读取的位置在回绕之前，时间戳为负。
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264-422-interlaced.ts");
        var wrapped = Path.Combine(Path.GetTempPath(), $"tscutter-wrap-scan-{Guid.NewGuid():N}.ts");
        try
        {
            WrappedTimestampSample.Write(source, wrapped, 10 * 90_000 + 45_000);
            using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
            var (expected, actual) = await session.Dispatch(async () =>
                (await ScanAsync(source), await ScanAsync(wrapped)), CancellationToken.None);
            Assert.InRange(expected.Count, 10, 12);
            Assert.Equal(expected, actual);
        }
        finally
        {
            File.Delete(wrapped);
        }
    }

    /// <summary>从片头扫描全部关键帧，返回各帧相对时间轴原点的时间戳。</summary>
    private static async Task<List<long>> ScanAsync(string path)
    {
        using var video = new VideoInstance(path, false, null);
        await video.InitVideoAsync();
        var result = new List<long>();
        while (await video.DecodeNextSearchFrameAsync(0, 0, CancellationToken.None) is { } frame)
        {
            result.Add(frame.FramePts - video.FirstFramePts);
            frame.BitmapLease?.Dispose();
            if (frame.BitmapLease is null)
                frame.Bitmap?.Dispose();
            frame.GpuFrame?.Dispose();
        }
        return result;
    }
}
