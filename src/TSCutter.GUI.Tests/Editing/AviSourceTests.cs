using System.Security.Cryptography;
using Avalonia.Headless;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Player;
using TSCutter.GUI.Player.Video;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.UI;
using TSCutter.Mcp;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>
/// AVI 来源：数据包没有显示时间，或把两帧放在一个包里。按画面中的帧序号核对显示时间、定位、预览和导出，
/// 按音频包内容核对音画同步。素材由 tools/prepare-test-media.py --group avi 生成，每个文件 200 帧、25 fps。
/// </summary>
[Collection("Avalonia UI")]
public sealed class AviSourceTests : IDisposable
{
    private const double FrameSeconds = 0.04;
    private readonly string _directory = Directory.CreateTempSubdirectory("tscutter-avi-").FullName;

    public static TheoryData<string> Sources =>
        ["h264.avi", "h264-no-b.avi", "h264-open.avi", "hevc.avi", "xvid.avi", "divx.avi", "divx-packed.avi", "mpeg2.avi"];

    public void Dispose() => Directory.Delete(_directory, true);

    private static string Fixture(string name) => Path.Combine(NativeTestEnvironment.FixtureDirectory("avi"), name);

    private static FormatContext Open(string path)
    {
        var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        return input;
    }

    [NativeMediaTheory("avi")]
    [MemberData(nameof(Sources))]
    public void TimestampsFollowTheDisplayOrder(string name)
    {
        var frames = FrameAccurateExportTests.Decode(Fixture(name), out var errors);
        Assert.Equal(0, errors);
        Assert.Equal(Enumerable.Range(0, 200), frames.Select(frame => frame.Number));
        Assert.Equal(Enumerable.Range(0, 200).Select(index => frames[0].Pts + index), frames.Select(frame => frame.Pts));
    }

    /// <summary>
    /// 文件头没有说明是否使用 B 帧：数据包的时间与画面相同、有说明的文件一致。解码器遇到第一个 B 帧才改为重排序，
    /// 开头会提前多输出一帧，因此不按解码结果核对。
    /// </summary>
    [NativeMediaTheory("avi")]
    [InlineData(null)]
    [InlineData("mkv")]
    [InlineData("mp4")]
    public async Task BFramesAreFoundWhenTheHeaderDoesNotMentionThem(string? container)
    {
        Assert.Equal(await TimesAsync("divx-packed.avi"), await TimesAsync("divx-unmarked.avi"));

        async Task<List<(long Pts, bool Key)>> TimesAsync(string name)
        {
            var path = Fixture(name);
            if (container is not null)
            {
                RemuxExportSettings settings;
                using (var source = Open(path))
                    settings = new RemuxExportSettings
                    {
                        Container = container, ReferenceVideoIndex = source.GetVideoStream().Index, StreamIndices = [0, 1],
                        TimelineOriginSeconds = source.GetVideoStream().StartTime * FrameSeconds
                    };
                var output = Path.Combine(_directory, Path.ChangeExtension(name, container));
                await new RemuxExportService().ExportAsync(new RemuxExportRequest(output,
                    [new RemuxExportSegment(path, 2.1, 4.9, settings), new RemuxExportSegment(path, 6.3, null, settings)]));
                path = output;
            }
            using var input = Open(path);
            var times = ReadVideo(input, int.MaxValue);
            Assert.Equal(container is null ? 200 : 126, times.Count);
            // MKV 不保存解码时间，读取时按文件头推算，这里只比较显示时间。
            return times.Select(packet => (packet.Pts, packet.Key)).ToList();
        }
    }

    private static unsafe List<(long Dts, long Pts, bool Key)> ReadVideo(FormatContext input, int count)
    {
        var index = input.GetVideoStream().Index;
        var result = new List<(long, long, bool)>();
        foreach (var packet in input.ReadPackets())
        {
            if (packet.StreamIndex != index)
                continue;
            result.Add((((AVPacket*)packet)->dts, packet.Pts, (packet.Flags & 1) != 0));
            if (result.Count == count)
                break;
        }
        return result;
    }

    /// <summary>定位后读到的时间与从头读取相同；目标早于第一帧时从第一帧开始。</summary>
    [NativeMediaTheory("avi")]
    [MemberData(nameof(Sources))]
    [InlineData("divx-unmarked.avi")]
    public void SeekingKeepsTheSameTimestamps(string name)
    {
        using var input = Open(Fixture(name));
        var index = input.GetVideoStream().Index;
        var all = ReadVideo(input, int.MaxValue);
        Assert.Equal(200, all.Count);
        Assert.All(all, packet => Assert.True(packet.Pts >= packet.Dts));
        var keys = all.Where(packet => packet.Key).ToList();
        Assert.InRange(keys.Count, 8, 9);
        foreach (var target in new[] { -50, 0, keys[1].Pts - 1, keys[1].Pts, keys[1].Pts + 1, keys[4].Pts + 13, keys[^1].Pts, 220 })
        {
            input.SeekFrame(target, index);
            var read = ReadVideo(input, 40);
            // 索引按解码时间排列：关键帧带有先显示的画面时，目标在这些画面之间就落在这个关键帧上，与 MP4 相同。
            var expected = keys.LastOrDefault(key => key.Dts + all[0].Pts - all[0].Dts <= target, keys[0]);
            var first = all.FindIndex(packet => packet.Dts == expected.Dts);
            Assert.Equal(all.Skip(first).Take(40), read);
        }
    }

    [NativeMediaTheory("avi")]
    [MemberData(nameof(Sources))]
    public async Task KeyframeCutsKeepEveryFrameAndTheSound(string name)
    {
        var source = Fixture(name);
        var original = FrameAccurateExportTests.Decode(source, out _);
        var keys = KeyFrameNumbers(source);
        int Before(double seconds) => keys.Last(number => number * FrameSeconds <= seconds);
        int After(double seconds) => keys.First(number => number * FrameSeconds >= seconds);
        foreach (var container in new[] { "mkv", "mp4" })
        {
            var output = Path.Combine(_directory, "cut." + container);
            RemuxExportSettings settings;
            using (var input = Open(source))
            {
                Assert.Equal("mkv", RemuxExportService.SourceContainer(input, source));
                settings = new RemuxExportSettings
                {
                    Container = container, ReferenceVideoIndex = input.GetVideoStream().Index, StreamIndices = [0, 1],
                    TimelineOriginSeconds = original[0].Pts * FrameSeconds
                };
            }
            // 起点取前一个关键帧，终点取后一个关键帧。
            await new RemuxExportService().ExportAsync(new RemuxExportRequest(output,
                [new RemuxExportSegment(source, 2.1, 4.9, settings), new RemuxExportSegment(source, 6.3, null, settings)]));
            var frames = FrameAccurateExportTests.Decode(output, out var errors);
            // 开放 GOP 的 H.264 在接缝处没有 IDR，严格按画面顺序输出的解码器会乱序：只核对第一段。
            var length = After(4.9) - Before(2.1) + 1;
            var expected = Enumerable.Range(Before(2.1), length).Concat(Enumerable.Range(Before(6.3), 200 - Before(6.3)));
            if (name == "h264-open.avi")
            {
                expected = expected.Take(length - 1);
                frames = frames.Take(length - 1).ToList();
            }
            else
                Assert.Equal(0, errors);
            Assert.Equal(expected, frames.Select(frame => frame.Number));
            AssertEvenlySpaced(output, frames);
            AssertSoundInSync(source, original, output, frames.Take(length - 1).ToList());
            File.Delete(output);
        }
    }

    [NativeMediaTheory("avi")]
    [InlineData("h264.avi")]
    [InlineData("h264-no-b.avi")]
    [InlineData("h264-open.avi")]
    [InlineData("hevc.avi")]
    [InlineData("mpeg2.avi")]
    public async Task SmartCutsStartAndEndOnTheChosenFrame(string name)
    {
        var source = Fixture(name);
        var original = FrameAccurateExportTests.Decode(source, out _);
        foreach (var container in new[] { "mkv", "mp4", "ts" })
        {
            var output = Path.Combine(_directory, "smart." + container);
            var settings = FrameAccurateExportTests.Settings(source);
            settings.Container = container;
            await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(output,
                [
                    new FrameAccurateExportSegment(source, original[37].Pts, original[141].Pts, settings),
                    new FrameAccurateExportSegment(source, original[160].Pts, original[190].Pts, settings)
                ]));
            var frames = FrameAccurateExportTests.Decode(output, out var errors);
            Assert.Equal(0, errors);
            Assert.Equal(Enumerable.Range(37, 105).Concat(Enumerable.Range(160, 31)), frames.Select(frame => frame.Number));
            AssertEvenlySpaced(output, frames);
            AssertSoundInSync(source, original, output, frames.Take(105).ToList());
            File.Delete(output);
        }
    }

    /// <summary>混流整个文件，以及在关键帧处拼接两个 AVI：画面完整、顺序和间隔不变。</summary>
    [NativeMediaTheory("avi")]
    [MemberData(nameof(Sources))]
    public async Task MuxesAndJoinsWithoutEncoding(string name)
    {
        var source = Fixture(name);
        foreach (var container in new[] { "mkv", "mp4", "ts" })
        {
            var output = Path.Combine(_directory, "mux." + container);
            var service = new MediaMuxService();
            await service.ExportAsync(new MediaMuxRequest(output, container,
                MediaMuxDefaults.WholeFile(await service.ProbeAsync(source), [])));
            var frames = FrameAccurateExportTests.Decode(output, out var errors);
            Assert.Equal(0, errors);
            Assert.Equal(Enumerable.Range(0, 200), frames.Select(frame => frame.Number));
            AssertEvenlySpaced(output, frames);
        }

        // 终点之前的画面依赖下一个关键帧时不能在那里拼接，这几种只核对混流。
        if (name is "h264-open.avi" or "divx.avi" or "mpeg2.avi")
            return;
        var original = FrameAccurateExportTests.Decode(source, out _);
        using var index = MediaClipIndex.Open(source);
        KeptRange Range(int first, int last) => new(
            new(index.Seconds(original[first].Pts), original[first].Pts, -1),
            new KeptBoundary(index.Seconds(original[last].Pts), original[last].Pts, -1));
        JoinerEntry[] entries = [new(source, [Range(50, 99)]), new(source, [Range(0, 74)])];
        var info = await JoinerExportService.ProbeSourceAsync(entries[0]);
        Assert.Equal(("mkv", "avi", JoinerPrecision.KeyFrame), (info.Container, info.SourceFormat, info.DefaultPrecision));
        var joined = Path.Combine(_directory, "joined.mkv");
        var inspection = await JoinerExportService.InspectAsync(entries, JoinerPrecision.KeyFrame, "mkv");
        Assert.False(inspection.RequiresTranscode);
        await JoinerExportService.ExportAsync(joined, entries, JoinerPrecision.KeyFrame, allowTranscode: false,
            approvedInspection: inspection);
        var result = FrameAccurateExportTests.Decode(joined, out var joinErrors);
        Assert.Equal(0, joinErrors);
        Assert.Equal(Enumerable.Range(50, 50).Concat(Enumerable.Range(0, 75)), result.Select(frame => frame.Number));
        AssertEvenlySpaced(joined, result);
    }

    /// <summary>桌面端：打开、逐个关键帧前进、定位到各处和片尾、逐帧查找，以及连续播放。</summary>
    [NativeMediaTheory("avi")]
    [MemberData(nameof(Sources))]
    [InlineData("divx-unmarked.avi")]
    public async Task TheDesktopOpensNavigatesAndPlays(string name)
    {
        var path = Fixture(name);
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var video = new VideoInstance(path);
            await video.InitVideoAsync();
            Assert.True(video.CanRemuxClip);
            Assert.Equal("mkv", video.ClipExtension);
            Assert.Equal(8, video.GetVideoDurationInSeconds(), 3);
            var keys = KeyFrameNumbers(path);
            // 开放 GOP 的 H.264 只核对逐帧查找和播放：单独解关键帧时，任何容器都拿不到它的画面顺序。
            if (name != "h264-open.avi")
            {
                Check(await video.DecodeAtTimeAsync(TimeSpan.Zero), 0);
                for (var index = 1; index < 7; index++)
                    Check(await video.DecodeNextFrameAsync(), keys[index]);
                Check(await video.DecodeNextFrameAsync(-3), keys[3]);
                // 按时间定位停在目标附近的关键帧，前后不超过一个间隔。
                foreach (var target in new[] { 150, 62, 25 })
                {
                    var result = await video.DecodeAtTimeAsync(TimeSpan.FromSeconds(target * FrameSeconds));
                    var number = (int)Math.Round(result.FrameTimestamp.TotalSeconds / FrameSeconds);
                    Release(result);
                    Assert.Contains(number, keys);
                    Assert.InRange(number - target, -25, 25);
                }
            }

            long origin;
            using (var input = Open(path))
            {
                var index = input.GetVideoStream().Index;
                origin = input.ReadPackets().Where(packet => packet.StreamIndex == index).Select(packet => packet.Pts).First();
            }
            foreach (var direction in new[] { 1, -1 })
                for (var number = 88; number is > 60 and < 115; number += direction)
                {
                    var next = await video.DecodeAdjacentFrameAsync(origin + number, direction);
                    Assert.NotNull(next);
                    Assert.Equal(origin + number + direction, next.FramePts);
                    Release(next);
                }

            using var queue = new VideoFrameQueue(4);
            await using var engine = new VideoPlaybackEngine(new PlaybackOptions
            {
                FilePath = path, StartSeconds = 2.52, TimelineOriginSeconds = video.TimelineOriginSeconds,
                EstimatedKeyFrameIntervalSeconds = video.EstimatedKeyFrameIntervalSeconds
            }, queue);
            var run = engine.RunAsync();
            var times = new List<double>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                while (true)
                {
                    using var frame = await queue.DequeueAsync(timeout.Token);
                    times.Add(frame.TimelineSeconds);
                }
            }
            catch (System.Threading.Channels.ChannelClosedException)
            {
                await run;
            }
            Assert.Equal(137, times.Count);
            for (var index = 0; index < times.Count; index++)
                Assert.Equal(2.52 + index * FrameSeconds, times[index], 4);
            return true;
        }, CancellationToken.None);

        static void Check(DecodeResult result, int number)
        {
            Assert.Equal(number * FrameSeconds, result.FrameTimestamp.TotalSeconds, 4);
            Release(result);
        }
    }

    /// <summary>没有合适输出格式的编码：可以预览，不能剪辑，也不能加入拼接。</summary>
    [NativeMediaFact("avi")]
    public async Task CodecsWithoutAnOutputFormatCanOnlyBePreviewed()
    {
        var path = Fixture("wmv2.avi");
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var video = new VideoInstance(path);
            await video.InitVideoAsync();
            Assert.False(video.CanClip);
            Assert.NotEqual(FrameAccurateSupport.Supported, video.FrameAccurateSupport);
            var result = await video.DecodeAtTimeAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(3, result.FrameTimestamp.TotalSeconds, 1);
            Release(result);
            return true;
        }, CancellationToken.None);

        using var index = MediaClipIndex.Open(path);
        Assert.Null(McpTools.ClipSourceOf(path, index, CancellationToken.None).Container);
        using var normal = MediaClipIndex.Open(Fixture("xvid.avi"));
        Assert.Equal("mkv", McpTools.ClipSourceOf(Fixture("xvid.avi"), normal, CancellationToken.None).Container);

        JoinerEntry[] entries = [new(path, [new(new(0, 0, -1), new KeptBoundary(2, 50, -1))])];
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            JoinerExportService.InspectAsync(entries, JoinerPrecision.KeyFrame, "mkv"));
    }

    /// <summary>关键帧的帧序号：显示时间与首帧相差的帧数。</summary>
    private static List<int> KeyFrameNumbers(string path)
    {
        using var input = Open(path);
        var index = input.GetVideoStream().Index;
        var times = new List<long>();
        foreach (var packet in input.ReadPackets())
            if (packet.StreamIndex == index && (packet.Flags & 1) != 0)
                times.Add(packet.Pts);
        return times.Select(time => (int)(time - times[0])).ToList();
    }

    private static void Release(DecodeResult result)
    {
        result.GpuFrame?.Dispose();
        result.BitmapLease?.Dispose();
    }

    private static double TimeBase(string path)
    {
        using var input = Open(path);
        var unit = input.GetVideoStream().TimeBase;
        return unit.num / (double)unit.den;
    }

    private static void AssertEvenlySpaced(string path, List<(int Number, long Pts)> frames)
    {
        var unit = TimeBase(path);
        // MKV 的时间取整到毫秒。
        for (var index = 1; index < frames.Count; index++)
            Assert.InRange((frames[index].Pts - frames[0].Pts) * unit - index * FrameSeconds, -0.0011, 0.0011);
    }

    /// <summary>同一帧画面与同一个音频包之间的时间差，在输出与来源中相同。</summary>
    private static void AssertSoundInSync(string source, List<(int Number, long Pts)> original, string output,
        List<(int Number, long Pts)> frames)
    {
        var before = SoundTimes(source);
        var after = SoundTimes(output);
        var shift = frames[0].Pts * TimeBase(output) - original[frames[0].Number].Pts * FrameSeconds;
        var end = frames[^1].Pts * TimeBase(output);
        var matched = 0;
        foreach (var (content, time) in after)
        {
            if (time > end || !before.TryGetValue(content, out var expected))
                continue;
            Assert.InRange(time - expected - shift, -0.0021, 0.0021);
            matched++;
        }
        Assert.True(matched > frames.Count * FrameSeconds / 0.024 * 0.9, $"只配对到 {matched} 个音频包");
    }

    private static unsafe Dictionary<string, double> SoundTimes(string path)
    {
        using var input = Open(path);
        AVStream* stream = input.GetAudioStream();
        var times = new Dictionary<string, double>();
        foreach (var packet in input.ReadPackets())
        {
            if (packet.StreamIndex != stream->index || packet.Pts == NativeMethods.AV_NOPTS_VALUE)
                continue;
            AVPacket* raw = packet;
            times.TryAdd(Convert.ToHexString(SHA256.HashData(new ReadOnlySpan<byte>(raw->data, raw->size))),
                packet.Pts * stream->time_base.num / (double)stream->time_base.den);
        }
        return times;
    }
}
