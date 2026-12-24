using Avalonia;
using Avalonia.Headless;
using System.IO.Compression;
using System.Security.Cryptography;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Services.Preview;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.UI;
using TSCutter.GUI.Utils.Media;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

[Collection("Avalonia UI")]
public sealed class RemuxPgsTests
{
    [RemuxExportFact]
    public async Task PgsClipsPreserveActivePicturesPaletteUpdatesAndClears()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "bitmap.mkv");
            using var originalVideo = OpenVideo(source);
            using var original = Load(source, originalVideo);
            var settings = new RemuxExportSettings
            {
                Container = "mkv", ReferenceVideoIndex = 0, StreamIndices = [0, 1, 2],
                TimelineOriginSeconds = originalVideo.TimelineOriginSeconds
            };
            foreach (var (start, end) in new (double, double?)[] { (0, 2), (2, 4), (4, 6), (6, null) })
            {
                var output = Path.Combine(Path.GetTempPath(), $"tscutter-pgs-{Guid.NewGuid():N}.mkv");
                try
                {
                    await new RemuxExportService().ExportAsync(new(output, [new(source, start, end, settings)]));
                    using var video = OpenVideo(output);
                    using var subtitles = Load(output, video);
                    foreach (var time in new[] { 0d, 0.5, 1.5, 2.02 })
                    {
                        if (time >= video.GetVideoDurationInSeconds() - 0.002)
                            continue;
                        using var expected = original.Render(start + time, new PixelSize(320, 180));
                        using var actual = subtitles.Render(time, new PixelSize(320, 180));
                        Assert.Equal(Signature(expected), Signature(actual));
                    }
                    Assert.Null(subtitles.Render(video.GetVideoDurationInSeconds() + 0.1, new PixelSize(320, 180)));
                }
                finally { File.Delete(output); }
            }
            return true;
        }, CancellationToken.None);
    }

    /// <summary>
    /// 拼接时刻正好落在两个毫秒之间时，前一段的清屏与后一段的起点状态须取整到同一毫秒。
    /// 改写素材的时间刻度，使第二段与第三段的接缝在 5.9145 秒。
    /// </summary>
    [RemuxExportFact]
    public async Task PgsMergeKeepsTheClearAndTheNextStateInOrderBetweenMilliseconds()
    {
        const int scale = 985_750;
        var source = Path.Combine(Path.GetTempPath(), $"tscutter-pgs-{Guid.NewGuid():N}-source.mkv");
        var output = Path.Combine(Path.GetTempPath(), $"tscutter-pgs-{Guid.NewGuid():N}.mkv");
        try
        {
            var data = File.ReadAllBytes(Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "bitmap.mkv"));
            // TimestampScale：默认 1,000,000 纳秒。
            var position = data.AsSpan().IndexOf<byte>([0x2A, 0xD7, 0xB1, 0x83, 0x0F, 0x42, 0x40]);
            Assert.True(position >= 0);
            data[position + 4] = scale >> 16;
            data[position + 5] = (scale >> 8) & 0xFF;
            data[position + 6] = scale & 0xFF;
            File.WriteAllBytes(source, data);
            var settings = new RemuxExportSettings { Container = "mkv", ReferenceVideoIndex = 0, StreamIndices = [0, 2] };
            // 关键帧间隔 2000 个刻度。
            const double interval = 2000 * scale / 1e9;
            RemuxExportSegment Clip(int start, int end) =>
                new(source, start * interval, end * interval, settings, EndExclusive: true);
            await new RemuxExportService().ExportAsync(new(output, [Clip(1, 3), Clip(1, 2), Clip(1, 2)]));
            using var input = FormatContext.OpenInputUrl(output);
            input.LoadStreamInfo();
            var times = input.ReadPackets().Where(packet => packet.StreamIndex == 1).Select(packet => packet.Pts).ToArray();
            Assert.Equal(times.Order(), times);
            // 接缝处依次是清屏与起点状态。
            Assert.Equal(2, times.Count(time => Math.Abs(time - 5914.5) < 1));
        }
        finally { File.Delete(source); File.Delete(output); }
    }

    [RemuxExportFact]
    public async Task PgsMergeStartsTheNextPictureAtTheSpliceAndMp4StillRejectsPgs()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "bitmap.mkv");
            using var originalVideo = OpenVideo(source);
            using var original = Load(source, originalVideo);
            var settings = new RemuxExportSettings
            {
                Container = "mkv", ReferenceVideoIndex = 0, StreamIndices = [0, 2],
                TimelineOriginSeconds = originalVideo.TimelineOriginSeconds
            };
            var output = Path.Combine(Path.GetTempPath(), $"tscutter-pgs-{Guid.NewGuid():N}.mkv");
            var mp4 = Path.ChangeExtension(output, ".mp4");
            try
            {
                await new RemuxExportService().ExportAsync(new(output,
                    [new(source, 0, 2, settings), new(source, 6, null, settings)]));
                using var video = OpenVideo(output);
                using var subtitles = Load(output, video);
                using var expected = original.Render(6.5, new PixelSize(320, 180));
                using var actual = subtitles.Render(2.54, new PixelSize(320, 180));
                Assert.Equal(Signature(expected), Signature(actual));
                Assert.Null(subtitles.Render(3.54, new PixelSize(320, 180)));
                settings.Container = "mp4";
                var error = await Assert.ThrowsAsync<RemuxExportException>(() => new RemuxExportService()
                    .ExportAsync(new(mp4, [new(source, 0, 2, settings)])));
                Assert.Equal(RemuxExportError.UnsupportedTrack, error.Code);
                Assert.False(File.Exists(mp4));
            }
            finally { File.Delete(output); File.Delete(mp4); }
            return true;
        }, CancellationToken.None);
    }

    /// <summary>
    /// M2TS 来源剪辑后封装为 MKV：每段起点显示当时的字幕，接缝处不延续上一段的字幕，
    /// 起点之前的显示集合不写入。素材每 2 秒一个关键帧。
    /// </summary>
    [RemuxExportFact]
    public async Task TransportStreamClipsStartWithTheActivePicture()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("tscutter-pgs-clips-").FullName;
            try
            {
                var source = Path.Combine(directory, "source.m2ts");
                var muxer = new MediaMuxService();
                var media = await muxer.ProbeAsync(Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "bitmap.mkv"));
                await muxer.ExportAsync(new(source, "m2ts", media.Streams
                    .Where(stream => stream.Type is AVMediaType.AVMEDIA_TYPE_VIDEO or AVMediaType.AVMEDIA_TYPE_SUBTITLE)
                    .Select(stream => new MediaMuxTrack(media, stream, "", "", 0, false, false)).ToArray()));
                using var originalVideo = OpenVideo(source);
                using var original = Load(source, originalVideo);
                using var index = MediaClipIndex.Open(source);

                foreach (var ranges in new (double Start, double End)[][]
                         {
                             [(2, 4)], [(4, 6)], [(2, 4), (6, 8)], [(0, 2), (4, 6)], [(0, 4), (6, 8)]
                         })
                {
                    var keyFrames = Path.Combine(directory, "keyframes.mkv");
                    // 从头保留时从文件开头开始，第一个包不是画面。
                    long Position(double seconds) => seconds <= 0 ? 0 :
                        seconds >= 8 ? new FileInfo(source).Length : index.KeyFrameAtOrBefore(index.ToPts(seconds + 0.01)).Position;
                    var merge = new TsClipMergeRequest
                    {
                        SourcePath = source, OutputPath = ClipExportTask.TemporaryCutPath(keyFrames, "m2ts"),
                        Ranges = ranges.Select(range => new TsClipMergeRange(Position(range.Start), Position(range.End),
                            range.Start, range.End)).ToArray()
                    };
                    await ExportAsync(ClipExportTask.TsMerge("cut", merge, null, null), keyFrames, ranges);
                }
                foreach (var ranges in new (double Start, double End)[][]
                         {
                             [(2.2, 2.8)], [(3.52, 4.6)], [(0, 2.88), (3.52, 5.6)], [(0, 4), (6, 7.6)], [(2.2, 2.8), (6.2, 7.4), (3.2, 3.8)]
                         })
                {
                    var smart = Path.Combine(directory, "smart.mkv");
                    var settings = new FrameAccurateExportSettings
                    {
                        Container = "m2ts", VideoIndex = index.VideoIndex, StreamIndices = [index.VideoIndex]
                    };
                    var request = new FrameAccurateExportRequest(ClipExportTask.TemporaryCutPath(smart, "m2ts"),
                        ranges.Select(range => new FrameAccurateExportSegment(source, index.ToPts(range.Start),
                            index.ToPts(range.End), settings, EndExclusive: true)).ToArray());
                    await ExportAsync(ClipExportTask.FrameAccurate("smart", request, null, null), smart, ranges);
                }

                async Task ExportAsync(ClipExportTask task, string output, (double Start, double End)[] ranges)
                {
                    await task.ThenRemux(output, "mkv").Run(new AudioRebuildSideFiles(output), null, CancellationToken.None);
                    using var video = OpenVideo(output);
                    using var subtitles = Load(output, video);
                    var position = 0d;
                    foreach (var (start, end) in ranges)
                    {
                        for (var time = 0.02; time < end - start; time += 0.2)
                        {
                            using var expected = original.Render(start + time, new PixelSize(320, 180));
                            using var actual = subtitles.Render(position + time, new PixelSize(320, 180));
                            Assert.True(Signature(expected) == Signature(actual),
                                $"{Path.GetFileName(output)} {string.Join(" ", ranges)}: {start + time:F2}");
                        }
                        position += end - start;
                    }
                }
            }
            finally { Directory.Delete(directory, recursive: true); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public void ZlibPgsRestoresTheSameDisplaySetWithoutChangingGraphics()
    {
        byte[] displaySet = [0x16, 0, 11, 1, 64, 0, 180, 0x10, 0, 0, 0x80, 0, 0, 0, 0x80, 0, 0];
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            zlib.Write(displaySet);
        var compressed = output.ToArray();
        Assert.Equal(displaySet, PgsSubtitlePacket.Decompress(compressed));
        Assert.Null(PgsSubtitlePacket.Decompress(displaySet));
        var original = new PgsSubtitleState();
        var restored = new PgsSubtitleState();
        original.Read(displaySet.AsSpan(0, displaySet.Length - 3));
        Assert.Null(original.CreateEpoch(false));
        original.Read(displaySet.AsSpan(displaySet.Length - 3));
        Assert.Equal(displaySet, original.CreateEpoch(false));
        restored.Read(compressed);
        Assert.Equal(original.CreateEpoch(false), restored.CreateEpoch(false));
    }

    /// <summary>
    /// 光盘的显示集合按段分包：PCS 在前且显示时间最晚，其后的段更早，只有 DTS 单调。
    /// 集合按 PCS 识别；输出沿用源时间戳，只在补齐的状态或清屏之后把更早的 DTS 抬到上一包的 DTS，
    /// 此时早于该 DTS 的段 PTS 一并抬高（集合在拼接时刻之后不久开始时，PCS 之后的段会早于拼接时刻）。
    /// </summary>
    [Fact]
    public void DiscDisplaySetSegmentsKeepTheirDecodeOrder()
    {
        Assert.True(PgsSubtitlePacket.StartsDisplaySet([0x16, 0, 11]));
        Assert.False(PgsSubtitlePacket.StartsDisplaySet([0x17, 0, 1]));
        Assert.False(PgsSubtitlePacket.StartsDisplaySet([]));

        const long none = long.MinValue;
        // PCS、WDS、PDS、ODS、END：PTS 先降后升，DTS 单调不减，原样沿用。
        (long Pts, long Dts)[] segments = [(5_990, 5_984), (5_989, 5_984), (5_984, 5_984), (5_985, 5_984), (5_985, 5_985)];
        var last = none;
        foreach (var (pts, dts) in segments)
        {
            Assert.Equal((pts, dts), RemuxExportService.PgsTimestamps(pts, dts, last));
            last = dts;
        }
        // 起点补齐的状态写在拼接时刻 5_986，集合的 PCS 在 5_986 之后：各段 DTS 抬到 5_986，
        // PCS 与 WDS 的 PTS 不变，早于 5_986 的 PDS、ODS 与 END 的 PTS 也抬到 5_986。
        last = 5_986;
        (long Pts, long Dts)[] expected = [(5_990, 5_986), (5_989, 5_986), (5_986, 5_986), (5_986, 5_986), (5_986, 5_986)];
        for (var i = 0; i < segments.Length; i++)
        {
            var output = RemuxExportService.PgsTimestamps(segments[i].Pts, segments[i].Dts, last);
            Assert.Equal(expected[i], output);
            Assert.True(output.Dts >= last && output.Dts <= output.Pts);
            last = output.Dts;
        }
    }

    /// <summary>相邻片段在拼接时刻各写一个集合，只抹平取整造成的一个刻度，不掩盖更大的倒退。</summary>
    [Theory]
    [InlineData(5_041, 5_042, 5_042)]
    [InlineData(5_042, 5_042, 5_042)]
    [InlineData(5_043, 5_042, 5_043)]
    [InlineData(5_040, 5_042, 5_040)]
    [InlineData(0, long.MinValue, 0)]
    public void SpliceDisplaySetsOnlyAbsorbRounding(long time, long last, long expected) =>
        Assert.Equal(expected, RemuxExportService.PgsSpliceTime(time, last));

    [Fact]
    public void TruncatedPgsIsRejectedBeforeRebuildingAFrame()
    {
        var state = new PgsSubtitleState();
        Assert.Throws<RemuxExportException>(() => state.Read(new byte[] { 0x16, 0, 11 }));
    }

    private static VideoInstance OpenVideo(string path)
    {
        var video = new VideoInstance(path, enableHardwareDecoding: false);
        try { video.InitVideo(); return video; }
        catch { video.Dispose(); throw; }
    }

    private static SubtitlePreviewService Load(string path, VideoInstance video) => SubtitlePreviewService.Load(path,
        Assert.Single(video.PreviewSubtitleTracks).Selection!, video.CodedVideoSize, video.TimelineOriginSeconds,
        video.GetVideoDurationInSeconds(), video.TsSyncOffset, CancellationToken.None);

    private static unsafe string? Signature(SubtitleOverlay? overlay)
    {
        if (overlay is null)
            return null;
        using var bytes = new MemoryStream();
        foreach (var part in overlay.Parts)
        {
            var size = part.Bitmap.PixelSize;
            var pixels = new byte[size.Width * size.Height * 4];
            fixed (byte* data = pixels)
                part.Bitmap.CopyPixels(new PixelRect(0, 0, size.Width, size.Height), (nint)data, pixels.Length, size.Width * 4);
            bytes.Write(BitConverter.GetBytes(part.X));
            bytes.Write(BitConverter.GetBytes(part.Y));
            bytes.Write(pixels);
        }
        return Convert.ToHexString(SHA256.HashData(bytes.ToArray()));
    }
}
