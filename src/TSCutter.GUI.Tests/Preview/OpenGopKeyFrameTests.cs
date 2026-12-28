using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Headless;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Media;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Services.Preview;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.UI;
using Xunit;

namespace TSCutter.GUI.Tests.Preview;

/// <summary>
/// 开放 GOP 的 H.264 中，关键帧不是 IDR，显示序号的低位又可能很短：只解关键帧时仍须按显示顺序逐个输出，不漏、不乱，
/// 也不因此放弃硬件解码。没有硬件解码时只检查软解。
/// </summary>
[Collection("Avalonia UI")]
public sealed class OpenGopKeyFrameTests
{
    [NativeMediaTheory("frameaccurate")]
    [InlineData("open-gop.ts")]
    [InlineData("open-gop-flat.ts")]
    [InlineData("open-gop-flat.mp4")]
    [InlineData("open-gop-cavlc.ts")]
    [InlineData("open-gop-mbaff.ts")]
    [InlineData("h264-422-10bit.ts")]
    public async Task KeyFramesAreShownInOrder(string name)
    {
        var path = Fixture(name);
        var keys = KeyFrames(path);
        Assert.True(keys.Count >= 6);
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            foreach (var hardware in new[] { false, true })
            {
                using var video = new VideoInstance(path, hardware) { IsMainPreview = true };
                await video.InitVideoAsync();
                var shown = new List<long> { Release(await video.DecodeNextFrameAsync()) };
                if (hardware && !video.IsHardwareDecoding)
                    break;
                while (shown.Count < keys.Count)
                    shown.Add(Release(await video.DecodeNextFrameAsync()));
                Assert.Equal(keys, shown);
                for (var index = keys.Count - 2; index >= 0; index--)
                    Assert.Equal(keys[index], Release(await video.DecodeNextFrameAsync(-1)));

                await video.SeekBeforeTimeAsync(TimeSpan.Zero, CancellationToken.None);
                var scanned = new List<long>();
                while (await video.DecodeNextSearchFrameAsync(64, 36, CancellationToken.None) is { } result)
                    scanned.Add(Release(result));
                Assert.Equal(keys, scanned);
                Assert.Equal(hardware, video.IsHardwareDecoding);
            }
            return true;
        }, CancellationToken.None);
    }

    /// <summary>单独解出的关键帧与完整解码到同一帧的画面相同。</summary>
    [NativeMediaFact("frameaccurate")]
    public async Task KeyFramePicturesMatchFullDecoding()
    {
        var path = Fixture("open-gop.ts");
        var keys = KeyFrames(path);
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var video = new VideoInstance(path, false) { IsMainPreview = true };
            await video.InitVideoAsync();
            var pictures = new List<byte[]>();
            foreach (var _ in keys)
                pictures.Add(Pixels(await video.DecodeNextFrameAsync()));
            for (var index = 0; index < keys.Count; index++)
                Assert.Equal(Pixels(await video.DecodeFrameFromPtsAsync(keys[index])), pictures[index]);
            return true;
        }, CancellationToken.None);
    }

    /// <summary>扫描随时可能停止：停止时已经读到的每个关键帧都能取出画面。</summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("open-gop.ts")]
    [InlineData("open-gop-flat.mp4")]
    public async Task StoppedScanReturnsEveryKeyFrameItRead(string name)
    {
        var path = Fixture(name);
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var video = new VideoInstance(path, false);
            await video.InitVideoAsync();
            for (var count = 1; count <= 5; count++)
            {
                await video.SeekBeforeTimeAsync(TimeSpan.Zero, CancellationToken.None);
                var read = new List<long>();
                var shown = new List<long>();
                for (var index = 0; index < count; index++)
                    shown.Add(Release(await video.DecodeNextSearchFrameAsync(64, 36, CancellationToken.None, pts =>
                    {
                        if (!read.Contains(pts))
                            read.Add(pts);
                        return KeyPacketDecision.Decode;
                    })));
                foreach (var result in await video.DrainSearchFramesAsync(64, 36, CancellationToken.None))
                    shown.Add(Release(result));
                Assert.Equal(read, shown);
            }
            return true;
        }, CancellationToken.None);
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData(1)]
    [InlineData(3)]
    public async Task KeyFrameStripListsEveryKeyFrame(int instances)
    {
        var path = Fixture("open-gop-mbaff.ts");
        var keys = KeyFrames(path);
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            await using var service = new KeyFrameStripService { ScanInstanceCount = instances };
            await service.OpenAsync(new KeyFrameStripSource(path, null, false), CancellationToken.None);
            foreach (var index in new[] { 0, keys.Count / 2, keys.Count - 1 })
            {
                var target = (keys[index] - keys[0]) / 90000.0;
                var range = await service.ReadAsync(target, _ => false, frame => frame.Bitmap?.Dispose(),
                    CancellationToken.None, frameCount: 5);
                var frames = range.Frames.Select(frame => frame.Pts).ToList();
                Assert.Equal(5, frames.Count);
                Assert.Contains(keys[index], frames);
                Assert.Equal(keys.Skip(keys.IndexOf(frames[0])).Take(5), frames);
            }
            return true;
        }, CancellationToken.None);
    }

    /// <summary>只有会排错次序的关键帧才重新开始排序；封闭 GOP 和场编码录像照常连续解码。</summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("open-gop.ts", true)]
    [InlineData("h264.ts", false)]
    [InlineData("h264.mp4", false)]
    [InlineData("field-pair-pes.ts", false)]
    public unsafe void OnlyMisorderedKeyFramesRestartTheOrder(string name, bool expected)
    {
        using var input = FormatContext.OpenInputUrl(Fixture(name));
        input.LoadStreamInfo();
        var video = VideoStream(input);
        using var reader = H264KeyPacketReader.Create(input.Streams[video].Codecpar!)!;
        var results = new List<bool>();
        foreach (var packet in input.ReadPackets())
        {
            if (packet.StreamIndex != video || (packet.Flags & ffmpeg.AV_PKT_FLAG_KEY) == 0)
                continue;
            results.Add(reader.AppearsEarlier(packet));
            reader.Join(packet, input);
        }
        Assert.True(results.Count >= 3);
        Assert.False(results[0]);
        Assert.All(results.Skip(1), result => Assert.Equal(expected, result));
    }

    private static string Fixture(string name)
    {
        var path = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name);
        Assert.True(File.Exists(path), $"缺少 {name}；请重新运行 python tools/prepare-test-media.py --group frameaccurate。");
        return path;
    }

    private static int VideoStream(FormatContext input) => Enumerable.Range(0, 8)
        .First(index => input.Streams[index].Codecpar!.CodecType == AVMediaType.AVMEDIA_TYPE_VIDEO);

    private static List<long> KeyFrames(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        var video = VideoStream(input);
        return [.. input.ReadPackets()
            .Where(packet => packet.StreamIndex == video && (packet.Flags & ffmpeg.AV_PKT_FLAG_KEY) != 0)
            .Select(packet => packet.Pts).Order()];
    }

    private static byte[] Pixels(DecodeResult? result)
    {
        Assert.NotNull(result);
        var bitmap = result.BitmapLease?.Bitmap ?? result.Bitmap;
        Assert.NotNull(bitmap);
        var size = bitmap.PixelSize;
        var pixels = new byte[size.Width * size.Height * 4];
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try { bitmap.CopyPixels(new PixelRect(size), handle.AddrOfPinnedObject(), pixels.Length, size.Width * 4); }
        finally { handle.Free(); }
        Release(result);
        return pixels;
    }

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
