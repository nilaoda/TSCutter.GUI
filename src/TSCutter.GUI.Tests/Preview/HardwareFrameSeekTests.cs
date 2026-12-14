using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Headless;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.UI;
using Xunit;

namespace TSCutter.GUI.Tests.Preview;

/// <summary>
/// 帧精确模式按 PTS 精确定位（跳到剪辑点、导航条点击某一帧）。TS 按时间定位常落在 GOP 中间，
/// 开放 GOP 的关键帧之后还跟着显示在它之前、引用上一 GOP 的前导画面；这些画面缺参考，硬解（如 D3D11VA）会拒绝解码。
/// 定位须与播放相同地从关键帧开始、不送入前导画面：每一帧都用硬解解出，帧号正确，硬解不因此改用软解。
/// 没有硬件解码时只检查软解。
/// </summary>
[Collection("Avalonia UI")]
public sealed class HardwareFrameSeekTests
{
    [NativeMediaFact("frameaccurate")]
    public async Task EveryOpenGopFrameIsDecodedExactlyWithAndWithoutHardware()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            foreach (var name in new[] { "open-gop-mbaff.ts", "open-gop-cavlc.ts" })
            {
                var path = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name);
                Assert.True(File.Exists(path), $"缺少 {name}；请重新运行 python tools/prepare-test-media.py --group frameaccurate。");
                foreach (var hardware in new[] { false, true })
                {
                    using var video = new VideoInstance(path, hardware) { IsMainPreview = true };
                    await video.InitVideoAsync();
                    // VideoToolbox 等设备可能到首帧才报告不支持当前素材。
                    Dispose(await video.DecodeAtTimeAsync(TimeSpan.Zero));
                    if (hardware && !video.IsHardwareDecoding)
                        break;
                    // 两个素材都是 25 帧每秒，帧号从首帧 0 开始。
                    var frames = (int)Math.Round(video.GetVideoDurationInSeconds() * 25);
                    Assert.InRange(frames, 150, 250);
                    for (var index = 0; index < frames; index++)
                    {
                        var pts = video.SecondsToPts(index / 25.0);
                        var result = await video.DecodeFrameAtPtsAsync(pts);
                        Assert.NotNull(result);
                        Assert.Equal(pts, result.FramePts);
                        Assert.Equal(index, FrameNumber(result));
                        Dispose(result);
                    }
                    Assert.Equal(hardware, video.IsHardwareDecoding);
                }
            }
            return true;
        }, CancellationToken.None);
    }

    /// <summary>素材顶部 16 行按位编码帧号：第 n 位在横向 16n 到 16n+15 像素，亮为 1、暗为 0。</summary>
    private static int FrameNumber(DecodeResult result)
    {
        var bitmap = result.BitmapLease?.Bitmap ?? result.Bitmap;
        Assert.NotNull(bitmap);
        var size = bitmap.PixelSize;
        var stride = size.Width * 4;
        var row = new byte[stride];
        var handle = GCHandle.Alloc(row, GCHandleType.Pinned);
        try { bitmap.CopyPixels(new PixelRect(0, 8, size.Width, 1), handle.AddrOfPinnedObject(), row.Length, stride); }
        finally { handle.Free(); }
        var number = 0;
        for (var bit = 0; bit < size.Width / 16; bit++)
        {
            var sum = 0;
            for (var x = bit * 16 + 4; x < bit * 16 + 12; x++)
                sum += row[x * 4 + 1];
            if (sum / 8 > 128)
                number |= 1 << bit;
        }
        return number;
    }

    private static void Dispose(DecodeResult? result)
    {
        if (result is null)
            return;
        result.BitmapLease?.Dispose();
        if (result.BitmapLease is null)
            result.Bitmap?.Dispose();
        result.GpuFrame?.Dispose();
    }
}
