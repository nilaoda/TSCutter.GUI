using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Headless;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.UI;
using Xunit;

namespace TSCutter.GUI.Tests.Preview;

/// <summary>
/// 场编码的 H.264 TS 中，关键帧的第二场是不带关键帧标记的 P 场。跳关键帧时两个场须一起解码：
/// 首次定位从第一个关键帧开始，画面的两个场都有内容。没有硬件解码时只检查软解。
/// </summary>
[Collection("Avalonia UI")]
public sealed class FieldCodedKeyFrameTests
{
    [NativeMediaFact("frameaccurate")]
    public async Task KeyFramesShowBothFieldsWithAndWithoutHardware()
    {
        var path = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "field-pair-pes.ts");
        Assert.True(File.Exists(path), "缺少 field-pair-pes.ts；请重新运行 python tools/prepare-test-media.py --group frameaccurate。");
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            foreach (var hardware in new[] { false, true })
            {
                using var video = new VideoInstance(path, hardware);
                await video.InitVideoAsync();
                var result = await video.DecodeAtTimeAsync(TimeSpan.Zero);
                if (hardware && !video.IsHardwareDecoding)
                {
                    Dispose(result);
                    break;
                }
                Check(result, 0);
                Check(await video.DecodeNextFrameAsync(), 1);
                Check(await video.DecodeNextFrameAsync(), 2);
                Check(await video.DecodeNextFrameAsync(-1), 1);
                Check(await video.DecodeAtTimeAsync(TimeSpan.Zero), 0);
                Assert.Equal(hardware, video.IsHardwareDecoding);
            }
            return true;
        }, CancellationToken.None);
    }

    /// <summary>
    /// 拼接过的录像可能在关键帧的第一场中间断开，后面直接是下一段的关键帧：向后读第二场时读到的这个关键帧不能丢。
    /// </summary>
    [NativeMediaFact("frameaccurate")]
    public async Task KeyFrameAfterAnUnpairedFieldIsNotSkipped()
    {
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "field-pair-pes.ts");
        var path = Path.Combine(Path.GetTempPath(), $"tscutter-field-{Guid.NewGuid():N}.ts");
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            try
            {
                long second, third;
                using (var video = new VideoInstance(source, false))
                {
                    await video.InitVideoAsync();
                    Dispose(await video.DecodeAtTimeAsync(TimeSpan.Zero));
                    var result = await video.DecodeNextFrameAsync();
                    second = result.FramePosition;
                    Dispose(result);
                    result = await video.DecodeNextFrameAsync();
                    third = result.FramePosition;
                    Dispose(result);
                }
                // 第二个关键帧只留下第一场开头的几个 TS 包，之后接上第三个关键帧。
                var data = File.ReadAllBytes(source);
                File.WriteAllBytes(path, [.. data[..(int)(second + 188 * 4)], .. data[(int)third..]]);
                foreach (var hardware in new[] { false, true })
                {
                    using var video = new VideoInstance(path, hardware);
                    await video.InitVideoAsync();
                    var times = new List<double>();
                    var result = await video.DecodeAtTimeAsync(TimeSpan.Zero);
                    var available = !hardware || video.IsHardwareDecoding;
                    times.Add(result.FrameTimestamp.TotalSeconds);
                    Dispose(result);
                    if (!available)
                        break;
                    for (var step = 0; step < 3 && times[^1] < 2; step++)
                    {
                        result = await video.DecodeNextFrameAsync();
                        times.Add(result.FrameTimestamp.TotalSeconds);
                        Dispose(result);
                    }
                    Assert.Equal(2, times[^1], 3);
                }
            }
            finally { File.Delete(path); }
            return true;
        }, CancellationToken.None);
    }

    /// <summary>素材每秒一个关键帧，两个场画的是同一画面，平均亮度应当接近。</summary>
    private static void Check(DecodeResult result, double seconds)
    {
        try
        {
            Assert.Equal(seconds, result.FrameTimestamp.TotalSeconds, 3);
            var bitmap = result.BitmapLease?.Bitmap ?? result.Bitmap;
            Assert.NotNull(bitmap);
            var size = bitmap.PixelSize;
            var pixels = new byte[size.Width * size.Height * 4];
            var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try { bitmap.CopyPixels(new PixelRect(size), handle.AddrOfPinnedObject(), pixels.Length, size.Width * 4); }
            finally { handle.Free(); }
            var fields = new double[2];
            for (var index = 0; index < pixels.Length; index += 4)
                fields[index / 4 / size.Width % 2] += pixels[index + 1] / (pixels.Length / 8.0);
            Assert.InRange(fields[0], 60, 140);
            Assert.InRange(fields[1] - fields[0], -5, 5);
        }
        finally { Dispose(result); }
    }

    private static void Dispose(DecodeResult result)
    {
        result.BitmapLease?.Dispose();
        if (result.BitmapLease is null)
            result.Bitmap?.Dispose();
        result.GpuFrame?.Dispose();
    }
}
