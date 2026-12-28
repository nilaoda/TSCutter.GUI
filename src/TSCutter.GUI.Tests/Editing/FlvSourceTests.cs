using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Headless;
using FFmpeg.AutoGen.Abstractions;
using ModelContextProtocol.Protocol;
using TSCutter.Core.Media;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.UI;
using TSCutter.Mcp;
using Xunit;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>
/// FLV 来源：与同内容的 MP4 在相同位置剪辑，画面、声音和时间应当一致；时间戳中途重新开始的录像不能剪辑，不写出文件。
/// </summary>
[Collection("Avalonia UI")]
public sealed class FlvSourceTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("tscutter-flv-").FullName;

    public void Dispose() => Directory.Delete(_directory, true);

    private static string Fixture(string name) => Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name);

    private string Flv(string source, params long[] offsets)
    {
        var path = Path.Combine(_directory, $"{Path.GetFileNameWithoutExtension(source)}-{string.Join('-', offsets)}.flv");
        FlvTestFile.Write(Fixture(source), path, offsets.Length == 0 ? null : offsets);
        return path;
    }

    private static FormatContext Open(string path)
    {
        var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        return input;
    }

    /// <summary>两种来源都只取视频与 AAC 音轨；FLV 写不下其他轨道。</summary>
    private static (RemuxExportSettings Remux, FrameAccurateExportSettings Smart) Settings(string path, string container)
    {
        using var input = Open(path);
        var video = input.GetVideoStream();
        List<int> streams = [video.Index];
        streams.AddRange(input.Streams.Where(stream => stream.Codecpar?.CodecId == AVCodecID.AV_CODEC_ID_AAC).Select(stream => stream.Index));
        var origin = input.ReadPackets().Where(packet => packet.StreamIndex == video.Index).Select(packet => packet.Pts).First();
        return (new RemuxExportSettings
        {
            Container = container, ReferenceVideoIndex = video.Index, StreamIndices = streams,
            TimelineOriginSeconds = origin * video.TimeBase.num / (double)video.TimeBase.den
        }, new FrameAccurateExportSettings { Container = container, VideoIndex = video.Index, StreamIndices = streams });
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.mp4", "mkv")]
    [InlineData("h264.mp4", "mp4")]
    [InlineData("h264.mp4", "ts")]
    [InlineData("hevc-hdr10.mp4", "mkv")]
    [InlineData("hevc-hdr10.mp4", "mp4")]
    [InlineData("hevc-hdr10.mp4", "ts")]
    [InlineData("hevc-422-8bit.mp4", "mp4")]
    [InlineData("av1.mp4", "mkv")]
    [InlineData("av1.mp4", "mp4")]
    public async Task CutsMatchTheSameContentInMp4(string name, string container)
    {
        var source = Fixture(name);
        // 第二个文件的时间从一小时开始：末尾标签的时间戳不能当成时长。
        foreach (var flv in new[] { Flv(name), Flv(name, 3_600_000) })
        {
            // 两段合并，第二段保留到文件末尾。
            await Compare(async (path, output) =>
            {
                var settings = Settings(path, container).Remux;
                await new RemuxExportService().ExportAsync(new RemuxExportRequest(output,
                    [new RemuxExportSegment(path, 2.1, 4.4, settings), new RemuxExportSegment(path, 5.3, null, settings)]));
            }, "key");
            await Compare(async (path, output) =>
            {
                var settings = Settings(path, container).Smart;
                var frames = FrameAccurateExportTests.Decode(path, out _);
                await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(output,
                    [
                        new FrameAccurateExportSegment(path, frames[37].Pts, frames[141].Pts, settings),
                        new FrameAccurateExportSegment(path, frames[160].Pts, null, settings)
                    ]));
            }, "smart");

            async Task Compare(Func<string, string, Task> export, string kind)
            {
                var expected = Path.Combine(_directory, $"mp4-{kind}.{container}");
                var actual = Path.Combine(_directory, $"flv-{kind}.{container}");
                await export(source, expected);
                await export(flv, actual);
                AssertSame(expected, actual, exactSound: kind == "key");
            }
        }
    }

    /// <summary>画面序号相同，每一帧和每个音频包相对首帧的时间相差不超过毫秒取整。</summary>
    private static void AssertSame(string expected, string actual, bool exactSound)
    {
        var (frames, sound) = Read(expected);
        var (otherFrames, otherSound) = Read(actual);
        Assert.Equal(frames.Select(frame => frame.Number), otherFrames.Select(frame => frame.Number));
        Assert.Equal(Matrices(expected), Matrices(actual));
        for (var index = 0; index < frames.Count; index++)
            Assert.InRange(otherFrames[index].Seconds - frames[index].Seconds, -0.0021, 0.0021);
        // 切口取整到毫秒后，边缘的音频包可能多一个或少一个。
        Assert.InRange(otherSound.Count - sound.Count, exactSound ? -2 : -4, exactSound ? 2 : 4);
        var matched = otherSound.Where(item => sound.ContainsKey(item.Key)).ToList();
        Assert.True(matched.Count >= sound.Count - 4);
        Assert.All(matched, item => Assert.InRange(item.Value - sound[item.Key], -0.0021, 0.0021));
    }

    /// <summary>解码画面实际带的颜色矩阵；重新编码的画面与复制的画面应当相同。</summary>
    private static unsafe List<AVColorSpace> Matrices(string path)
    {
        using var input = Open(path);
        AVStream* stream = input.GetVideoStream();
        using var decoder = new CodecContext(Codec.FindDecoderById(stream->codecpar->codec_id));
        decoder.FillParameters(new CodecParameters(stream->codecpar));
        FFmpegException.Check(FF.avcodec_open2(decoder, FF.avcodec_find_decoder(stream->codecpar->codec_id), null));
        var found = new HashSet<AVColorSpace>();
        using var frame = new Frame();
        void Receive()
        {
            while (FF.avcodec_receive_frame(decoder, frame) >= 0)
                found.Add(((AVFrame*)frame)->colorspace);
        }
        foreach (var packet in input.ReadPackets())
            if (packet.StreamIndex == stream->index)
            {
                FF.avcodec_send_packet(decoder, packet);
                Receive();
            }
        FF.avcodec_send_packet(decoder, null);
        Receive();
        return found.Order().ToList();
    }

    private static unsafe (List<(int Number, double Seconds)> Frames, Dictionary<string, double> Sound) Read(string path)
    {
        var decoded = FrameAccurateExportTests.Decode(path, out var errors);
        Assert.Equal(0, errors);
        using var input = Open(path);
        var unit = input.GetVideoStream().TimeBase;
        var origin = decoded[0].Pts * unit.num / (double)unit.den;
        var frames = decoded.Select(frame => (frame.Number, frame.Pts * unit.num / (double)unit.den - origin)).ToList();
        var sound = new Dictionary<string, double>();
        if (input.Streams.FirstOrDefault(stream => stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO) is { IsValid: true } audio)
            foreach (var packet in input.ReadPackets())
            {
                AVPacket* raw = packet;
                if (raw->stream_index == audio.Index)
                    // TS 的音频带 ADTS 头，长度也写在头里；内容相同的包在两个输出中写法相同。
                    sound.TryAdd(Convert.ToHexString(SHA256.HashData(new ReadOnlySpan<byte>(raw->data, raw->size))),
                        raw->pts * audio.TimeBase.num / (double)audio.TimeBase.den - origin);
            }
        return (frames, sound);
    }

    /// <summary>时间戳从头开始，或退回一段：两种剪辑都停止并说明原因，不留下文件。</summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData(0L)]
    [InlineData(6_000L)]
    [InlineData(3_600_000L, 3_600_000L)]
    public async Task RestartedTimestampsAreRefused(long second, long first = 0)
    {
        var path = Flv("h264.mp4", first, second);
        var restart = FlvTimestampUtil.FindRestart(path, () => { });
        Assert.NotNull(restart);
        Assert.InRange(restart.Value, 11, 12.3);
        await AssertRefusedAsync(path, 3, 8);
        // MCP 查看文件时就说明不能导出，不必等到导出才发现。
        Assert.Contains("start over", await MediaInfoAsync(path));
        Assert.DoesNotContain("start over", await MediaInfoAsync(Flv("h264.mp4")));
    }

    private static async Task<string> MediaInfoAsync(string path)
    {
        var arguments = new Dictionary<string, JsonElement> { ["path"] = JsonSerializer.SerializeToElement(path) };
        var result = await McpTools.CallToolAsync("media_info", arguments, CancellationToken.None, null);
        return string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));
    }

    /// <summary>退回的幅度很小，抽查发现不了：读到那里时停止；没有跨过那里的片段照常导出。</summary>
    [NativeMediaFact("frameaccurate")]
    public async Task ASmallStepBackStopsTheExportThatCrossesIt()
    {
        var path = Flv("h264.mp4", 0, 11_700);
        Assert.Null(FlvTimestampUtil.FindRestart(path, () => { }));
        await AssertRefusedAsync(path, 8.5, 15);
        var output = Path.Combine(_directory, "before.mkv");
        await new RemuxExportService().ExportAsync(new RemuxExportRequest(output,
            [new RemuxExportSegment(path, 2, 5, Settings(path, "mkv").Remux)]));
        Assert.True(File.Exists(output));
    }

    private async Task AssertRefusedAsync(string path, double start, double end)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_directory, "refused")).FullName;
        var output = Path.Combine(folder, "cut.mkv");
        var (remux, smart) = Settings(path, "mkv");
        var error = await Assert.ThrowsAsync<SourceTimestampException>(() => new RemuxExportService().ExportAsync(
            new RemuxExportRequest(output, [new RemuxExportSegment(path, start, end, remux)])));
        Assert.InRange(error.Seconds, 11, 12.3);
        var origin = (long)Math.Round(remux.TimelineOriginSeconds * 1000);
        // 起止取实际的画面。
        var frames = PicturesBeforeTheRestart(path);
        long Near(double seconds) => frames.MinBy(pts => Math.Abs(pts - origin - seconds * 1000));
        await Assert.ThrowsAsync<SourceTimestampException>(() => new FrameAccurateExportService().ExportAsync(
            new FrameAccurateExportRequest(output, [new FrameAccurateExportSegment(path, Near(start), end > 12 ? null : Near(end), smart)])));
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
    }

    private static List<long> PicturesBeforeTheRestart(string path)
    {
        using var input = Open(path);
        var index = input.GetVideoStream().Index;
        return input.ReadPackets().Where(packet => packet.StreamIndex == index).Select(packet => packet.Pts).Take(300).ToList();
    }

    /// <summary>直播录像会反复写入相同的编码配置：跨过它的片段照常剪辑，MKV 的文件头不被改写。</summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("mkv")]
    [InlineData("mp4")]
    public async Task RepeatedConfigurationIsIgnored(string container)
    {
        var path = Flv("h264.mp4", 0, 12_012);
        var (remux, smart) = Settings(path, container);
        var frames = FrameAccurateExportTests.Decode(path, out _);
        var (key, accurate) = (Path.Combine(_directory, "key." + container), Path.Combine(_directory, "smart." + container));
        await new RemuxExportService().ExportAsync(new RemuxExportRequest(key, [new RemuxExportSegment(path, 9.5, 14.5, remux)]));
        await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(accurate,
            [new FrameAccurateExportSegment(path, frames[285].Pts, frames[435].Pts, smart)]));
        foreach (var output in new[] { key, accurate })
        {
            using var input = Open(output);
            Assert.Equal([AVMediaType.AVMEDIA_TYPE_VIDEO, AVMediaType.AVMEDIA_TYPE_AUDIO],
                input.Streams.Select(stream => stream.Codecpar!.CodecType));
            var numbers = FrameAccurateExportTests.DecodeNumbers(output);
            Assert.Equal(Enumerable.Range(numbers[0], 360 - numbers[0]).Concat(Enumerable.Range(0, numbers[^1] + 1)), numbers);
        }
    }

    /// <summary>画面参数中途改变：不能跨过那里剪辑，之前的部分照常导出。</summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("mkv")]
    [InlineData("mp4")]
    public async Task ClipsCannotSpanAConfigurationChange(string container)
    {
        var path = Flv("h264.mp4");
        FlvTestFile.Write(Fixture("joiner-main.mp4"), path, [12_012], append: true);
        var (remux, smart) = Settings(path, container);
        var folder = Directory.CreateDirectory(Path.Combine(_directory, "change")).FullName;
        var output = Path.Combine(folder, "cut." + container);
        var frames = PicturesBeforeTheRestart(path);
        Task Key(double start, double end) => new RemuxExportService().ExportAsync(
            new RemuxExportRequest(output, [new RemuxExportSegment(path, start, end, remux)]));
        Task Smart(int start, long? end) => new FrameAccurateExportService().ExportAsync(
            new FrameAccurateExportRequest(output, [new FrameAccurateExportSegment(path, frames[start], end, smart)]));

        var error = await Assert.ThrowsAsync<SourceConfigurationException>(() => Key(8.5, 15));
        Assert.InRange(error.Seconds, 11.9, 12.4);
        await Assert.ThrowsAsync<SourceConfigurationException>(() => Smart(250, null));
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
        await Key(2.5, 6.5);
        Assert.NotEmpty(FrameAccurateExportTests.DecodeNumbers(output));
        await Smart(70, frames[190]);
        Assert.NotEmpty(FrameAccurateExportTests.DecodeNumbers(output));
    }

    /// <summary>录制被中断时，末尾只写了一半的画面不导出，前面的内容不受影响。</summary>
    [NativeMediaFact("frameaccurate")]
    public async Task TheUnfinishedLastPictureIsLeftOut()
    {
        var (path, folder) = (Flv("h264.mp4"), _directory);
        var (remux, smart) = Settings(path, "mkv");
        var start = FrameAccurateExportTests.Decode(path, out _)[250].Pts;
        await CutAsync("whole");
        await using (var file = new FileStream(path, FileMode.Append))
        {
            // 标签写明有 5000 字节，实际只写入了开头。
            file.Write([9, 0, 0x13, 0x88, 0, 0x32, 0xC8, 0, 0, 0, 0, 0x27, 1, 0, 0, 0, 0, 0, 0x10, 0, 0x41]);
            file.Write(new byte[100]);
        }
        await CutAsync("unfinished");
        AssertSame(Path.Combine(folder, "whole-key.mkv"), Path.Combine(folder, "unfinished-key.mkv"), exactSound: true);
        AssertSame(Path.Combine(folder, "whole-smart.mkv"), Path.Combine(folder, "unfinished-smart.mkv"), exactSound: true);

        async Task CutAsync(string name)
        {
            await new RemuxExportService().ExportAsync(new RemuxExportRequest(Path.Combine(folder, name + "-key.mkv"),
                [new RemuxExportSegment(path, 8.5, null, remux)]));
            await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(Path.Combine(folder, name + "-smart.mkv"),
                [new FrameAccurateExportSegment(path, start, null, smart)]));
        }
    }

    /// <summary>声音比画面晚几秒写入文件，不是时间戳重新开始。</summary>
    [NativeMediaFact("frameaccurate")]
    public async Task LateAudioIsNotARestart()
    {
        var path = Path.Combine(_directory, "late-audio.flv");
        FlvTestFile.Write(Fixture("h264.mp4"), path, audioLag: 3_000);
        Assert.Null(FlvTimestampUtil.FindRestart(path, () => { }));
        var output = Path.Combine(_directory, "late-audio.mkv");
        var plain = Path.Combine(_directory, "plain.mkv");
        await Cut(path, output);
        await Cut(Flv("h264.mp4"), plain);
        AssertSame(plain, output, exactSound: true);
        // 中途重新开始时仍能发现。
        FlvTestFile.Write(Fixture("h264.mp4"), path, [0, 0], audioLag: 3_000);
        Assert.NotNull(FlvTimestampUtil.FindRestart(path, () => { }));

        static Task Cut(string source, string target) => new RemuxExportService().ExportAsync(
            new RemuxExportRequest(target, [new RemuxExportSegment(source, 2.5, 8, Settings(source, "mkv").Remux)]));
    }

    /// <summary>录制中断留下的空档不影响剪辑：终点在空档内时停在空档之前的最后一帧。</summary>
    [NativeMediaFact("frameaccurate")]
    public async Task GapsAreKept()
    {
        var path = Flv("h264.mp4", 0, 100_000);
        Assert.Null(FlvTimestampUtil.FindRestart(path, () => { }));
        var settings = Settings(path, "mkv").Smart;
        var output = Path.Combine(_directory, "gap.mkv");
        var frames = FrameAccurateExportTests.Decode(path, out _);
        await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(output,
            [new FrameAccurateExportSegment(path, frames[330].Pts, frames[360].Pts, settings) { EndExclusive = true }]));
        Assert.Equal(Enumerable.Range(330, 30), FrameAccurateExportTests.Decode(output, out _).Select(frame => frame.Number));
    }

    [NativeMediaFact("frameaccurate")]
    public void OtherFormatsAreNotChecked()
    {
        foreach (var name in new[] { "h264.mp4", "h264.mkv", "h264.ts" })
            Assert.Null(FlvTimestampUtil.FindRestart(Fixture(name), () => { }));
        Assert.Null(FlvTimestampUtil.FindRestart(Path.Combine(_directory, "missing.flv"), () => { }));
        Assert.Null(FlvTimestampUtil.FindRestart(Flv("h264.mp4"), () => { }));
        Assert.Null(FlvTimestampUtil.FindRestart(Flv("h264.mp4", 3_600_000), () => { }));
    }

    /// <summary>混流整个文件，以及与 AVI 相同只在关键帧处拼接。</summary>
    [NativeMediaFact("frameaccurate")]
    public async Task MuxesAndJoinsAtKeyframes()
    {
        var path = Flv("h264.mp4");
        var service = new MediaMuxService();
        var frames = FrameAccurateExportTests.Decode(path, out _);
        foreach (var container in new[] { "mkv", "mp4", "ts" })
        {
            var output = Path.Combine(_directory, "mux." + container);
            await service.ExportAsync(new MediaMuxRequest(output, container, MediaMuxDefaults.WholeFile(await service.ProbeAsync(path), [])));
            Assert.Equal(Enumerable.Range(0, 360), FrameAccurateExportTests.Decode(output, out var errors).Select(frame => frame.Number));
            Assert.Equal(0, errors);
        }

        using var index = MediaClipIndex.Open(path);
        var keys = KeyFrameNumbers(path);
        KeptRange Range(int first, int last) => new(
            new(index.Seconds(frames[first].Pts), frames[first].Pts, -1),
            new KeptBoundary(index.Seconds(frames[last].Pts), frames[last].Pts, -1));
        JoinerEntry[] entries = [new(path, [Range(keys[2], keys[4] - 1)]), new(path, [Range(0, keys[3] - 1)])];
        var info = await JoinerExportService.ProbeSourceAsync(entries[0]);
        Assert.Equal(("mkv", "flv", JoinerPrecision.KeyFrame), (info.Container, info.SourceFormat, info.DefaultPrecision));
        var joined = Path.Combine(_directory, "joined.mkv");
        var inspection = await JoinerExportService.InspectAsync(entries, JoinerPrecision.KeyFrame, "mkv");
        await JoinerExportService.ExportAsync(joined, entries, JoinerPrecision.KeyFrame, allowTranscode: false,
            approvedInspection: inspection);
        Assert.Equal(Enumerable.Range(keys[2], keys[4] - keys[2]).Concat(Enumerable.Range(0, keys[3])),
            FrameAccurateExportTests.Decode(joined, out _).Select(frame => frame.Number));
    }

    private static List<int> KeyFrameNumbers(string path)
    {
        using var input = Open(path);
        var index = input.GetVideoStream().Index;
        var keys = input.ReadPackets().Where(packet => packet.StreamIndex == index && (packet.Flags & 1) != 0)
            .Select(packet => packet.Pts).ToHashSet();
        return FrameAccurateExportTests.Decode(path, out _).Where(frame => keys.Contains(frame.Pts)).Select(frame => frame.Number).ToList();
    }

    [NativeMediaFact("frameaccurate")]
    public async Task TheDesktopAndMcpCanCutExceptForOldCodecs()
    {
        var path = Flv("h264.mp4", 3_600_000);
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var video = new VideoInstance(path);
            await video.InitVideoAsync();
            Assert.True(video.CanClip);
            Assert.Equal("mkv", video.ClipExtension);
            Assert.Equal(FrameAccurateSupport.Supported, video.FrameAccurateSupport);
            Assert.InRange(video.GetVideoDurationInSeconds(), 11.9, 12.1);
            return true;
        }, CancellationToken.None);
        using (var index = MediaClipIndex.Open(path))
            Assert.Equal("mkv", McpTools.ClipSourceOf(path, index, CancellationToken.None).Container);

        // Sorenson H.263 与 VP6：MKV、MP4、TS 都放不下，只能预览。
        foreach (var (number, codec) in new[] { (2, AVCodecID.AV_CODEC_ID_FLV1), (4, AVCodecID.AV_CODEC_ID_VP6F) })
        {
            var old = Path.Combine(_directory, $"old-{number}.flv");
            FlvTestFile.Write(Fixture("h264.mp4"), old, videoCodec: number);
            using var input = Open(old);
            Assert.Equal(codec, input.GetVideoStream().Codecpar!.CodecId);
            Assert.False(RemuxExportService.CanExport(input));
        }
    }
}
