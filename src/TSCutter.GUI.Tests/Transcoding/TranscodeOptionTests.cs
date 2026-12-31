using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Transcoding;
using TSCutter.GUI.Tests.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;
using static TSCutter.GUI.Tests.Transcoding.MediaMuxTranscodeTests;

namespace TSCutter.GUI.Tests.Transcoding;

/// <summary>编码选项：两遍编码、码率上限、位深、编码速度与内容优化、关键帧间隔、帧率，以及各编码器不支持的组合。</summary>
public sealed class TranscodeOptionTests
{
    private const TranscodeVideoEncoder Nvidia = TranscodeVideoEncoder.Nvidia;
    private const TranscodeVideoEncoder Intel = TranscodeVideoEncoder.Intel;
    private const TranscodeVideoEncoder Amd = TranscodeVideoEncoder.Amd;
    private const TranscodeVideoEncoder Apple = TranscodeVideoEncoder.Apple;
    private const TranscodeVideoEncoder Software = TranscodeVideoEncoder.Software;

    private sealed class ProgressList : IProgress<MediaMuxProgress>
    {
        public List<MediaMuxProgress> Items { get; } = [];
        public Action<MediaMuxProgress>? Reported { get; init; }

        public void Report(MediaMuxProgress value)
        {
            Items.Add(value);
            Reported?.Invoke(value);
        }
    }

    private static async Task ExportAsync(string path, string output, VideoTranscodeSettings video, IProgress<MediaMuxProgress>? progress,
        CancellationToken token = default)
    {
        var service = new MediaMuxService();
        var source = await service.ProbeAsync(path);
        var tracks = MediaMuxDefaults.WholeFile(source).Select(track =>
            track.Stream.Video is null ? track : track with { Transcode = video }).ToArray();
        await service.ExportAsync(new(output, Path.GetExtension(output)[1..], tracks), progress, token);
    }

    private static double Kbps(string path) => new FileInfo(path).Length * 8 / 1000d / (Read(path).Video.Length / Read(path).Rate);

    private static unsafe int[] KeyFrames(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* video = input.GetVideoStream();
        var keys = new List<int>();
        var index = 0;
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* raw = packet;
            if (raw->stream_index != video->index)
                continue;
            if ((raw->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0)
                keys.Add(index);
            index++;
        }
        return [.. keys];
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData(TranscodeVideoCodec.H264, "h264.ts", "mp4")]
    [InlineData(TranscodeVideoCodec.Hevc, "h264.ts", "mkv")]
    [InlineData(TranscodeVideoCodec.Hevc, "hevc-hdr10.mp4", "ts")]
    [InlineData(TranscodeVideoCodec.Av1, "h264.mkv", "mp4")]
    public async Task TwoPassesAnalyzeTheWholeVideoFirst(TranscodeVideoCodec codec, string name, string container)
    {
        using var directory = new TemporaryDirectory();
        // 统计文件与输出放在一起，路径可以含有中文和空格。
        var folder = Directory.CreateDirectory(Path.Combine(directory.Path, "输出 文件夹")).FullName;
        var output = Path.Combine(folder, "out." + container);
        var statistics = new HashSet<string>();
        var progress = new ProgressList
        {
            Reported = value => statistics.UnionWith(value.IsFirstPass
                ? Directory.GetDirectories(folder).SelectMany(path => Directory.GetFiles(path)).Select(path => Path.GetFileName(path)) : [])
        };
        await ExportAsync(Fixture(name), output, Video(codec) with { BitrateKbps = 600, TwoPass = true }, progress);
        AssertConstantRate(Read(output), Read(Fixture(name)).Video.Length);
        if (codec != TranscodeVideoCodec.Av1 && name != "hevc-hdr10.mp4")
            Assert.Equal(FrameAccurateExportTests.DecodeNumbers(Fixture(name)), FrameAccurateExportTests.DecodeNumbers(output));
        // 先报告第一遍，正式输出重新从 0 开始；结束后只剩成品。
        var first = progress.Items.TakeWhile(item => item.IsFirstPass).ToArray();
        Assert.NotEmpty(first);
        Assert.Equal(0, progress.Items[first.Length].Percent);
        Assert.All(progress.Items.Skip(first.Length), item => Assert.False(item.IsFirstPass));
        Assert.All(statistics, file => Assert.StartsWith(".tscutter-", file));
        Assert.Equal([output], Directory.GetFileSystemEntries(folder));
    }

    [Fact]
    public async Task StatisticsOpenedByAnotherProgramAreStillUsedAndDeleted()
    {
        using var directory = new TemporaryDirectory();
        var statistics = new TwoPassStatistics(directory.Path, TranscodeVideoCodec.Hevc);
        var unfinished = statistics.FilePath + ".cutree.temp";
        File.WriteAllText(unfinished, "data");
        await HoldAsync(unfinished, statistics.Publish);
        Assert.Equal("data", File.ReadAllText(statistics.FilePath + ".cutree"));
        await HoldAsync(statistics.FilePath + ".cutree", statistics.Dispose);
        Assert.Empty(Directory.GetFileSystemEntries(directory.Path));

        static async Task HoldAsync(string path, Action action)
        {
            var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var release = Task.Run(async () =>
            {
                await Task.Delay(300);
                reader.Dispose();
            });
            action();
            await release;
        }
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData(TranscodeVideoCodec.H264)]
    [InlineData(TranscodeVideoCodec.Hevc)]
    [InlineData(TranscodeVideoCodec.Av1)]
    public async Task StoppingInTheFirstPassLeavesNothing(TranscodeVideoCodec codec)
    {
        using var directory = new TemporaryDirectory();
        using var cancellation = new CancellationTokenSource();
        var progress = new ProgressList { Reported = _ => cancellation.Cancel() };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExportAsync(Fixture("h264.ts"), Path.Combine(directory.Path, "out.mkv"),
            Video(codec) with { BitrateKbps = 600, TwoPass = true }, progress, cancellation.Token));
        Assert.True(Assert.Single(progress.Items).IsFirstPass);
        Assert.Empty(Directory.GetFileSystemEntries(directory.Path));
    }

    [NativeMediaTheory("frameaccurate")]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.H264)]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Hevc)]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Av1)]
    public async Task NvidiaEncodesEachPictureTwiceInsteadOfReadingTheFileTwice(TranscodeVideoEncoder encoder, TranscodeVideoCodec codec)
    {
        using var directory = new TemporaryDirectory();
        var output = Path.Combine(directory.Path, "out.mkv");
        var progress = new ProgressList();
        await ExportAsync(Fixture("h264.mkv"), output, Video(codec) with { Encoder = encoder, BitrateKbps = 600, TwoPass = true }, progress);
        AssertConstantRate(Read(output), Read(Fixture("h264.mkv")).Video.Length);
        Assert.All(progress.Items, item => Assert.False(item.IsFirstPass));
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData(TranscodeVideoCodec.H264, "h264.ts", TranscodeBitDepth.Ten)]
    [InlineData(TranscodeVideoCodec.Hevc, "h264.ts", TranscodeBitDepth.Ten)]
    [InlineData(TranscodeVideoCodec.Av1, "h264.ts", TranscodeBitDepth.Ten)]
    [InlineData(TranscodeVideoCodec.Hevc, "h264-422-10bit.ts", TranscodeBitDepth.Eight)]
    [InlineData(TranscodeVideoCodec.Av1, "h264-422-10bit.ts", TranscodeBitDepth.Eight)]
    [InlineData(TranscodeVideoCodec.Hevc, "h264-422-10bit.ts", TranscodeBitDepth.Automatic)]
    public Task TheBitDepthCanBeChosen(TranscodeVideoCodec codec, string name, TranscodeBitDepth depth) =>
        CheckBitDepthAsync(Software, codec, name, depth, depth != TranscodeBitDepth.Eight);

    [NativeMediaTheory("frameaccurate")]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Hevc, "h264.ts", TenBit = true)]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Av1, "h264.ts", TenBit = true)]
    [HardwareInlineData(Intel, TranscodeVideoCodec.Hevc, "h264.ts", TenBit = true)]
    [HardwareInlineData(Intel, TranscodeVideoCodec.Av1, "h264.ts", TenBit = true)]
    [HardwareInlineData(Amd, TranscodeVideoCodec.Hevc, "h264.ts", TenBit = true)]
    [HardwareInlineData(Apple, TranscodeVideoCodec.Hevc, "h264.ts", TenBit = true)]
    public Task GpusCanWriteTenBitsFromEightBitVideo(TranscodeVideoEncoder encoder, TranscodeVideoCodec codec, string name) =>
        CheckBitDepthAsync(encoder, codec, name, TranscodeBitDepth.Ten, true);

    private static async Task CheckBitDepthAsync(TranscodeVideoEncoder encoder, TranscodeVideoCodec codec, string name, TranscodeBitDepth depth, bool tenBit)
    {
        using var directory = new TemporaryDirectory();
        var output = await TranscodeAsync(Fixture(name), Path.Combine(directory.Path, "out.mkv"),
            Video(codec) with { Encoder = encoder, BitDepth = depth });
        var content = Read(output);
        Assert.Equal(tenBit ? AVPixelFormat.AV_PIX_FMT_YUV420P10LE : AVPixelFormat.AV_PIX_FMT_YUV420P, content.PixelFormat);
        // 来源没有写明取值范围时，输出写明为有限范围。
        var ((primaries, transfer, matrix, _), actual) = (ColorDescription(Fixture(name)), ColorDescription(output));
        Assert.Equal((primaries, transfer, matrix), (actual.Item1, actual.Item2, actual.Item3));
        if (codec != TranscodeVideoCodec.Av1 && name == "h264.ts")
            Assert.Equal(FrameAccurateExportTests.DecodeNumbers(Fixture(name)), FrameAccurateExportTests.DecodeNumbers(output));
    }

    [NativeMediaFact("frameaccurate")]
    public async Task HdrStaysTenBitWhateverIsChosen()
    {
        using var directory = new TemporaryDirectory();
        var output = await TranscodeAsync(Fixture("hevc-hdr10.mp4"), Path.Combine(directory.Path, "out.mp4"),
            Video(TranscodeVideoCodec.Hevc) with { BitDepth = TranscodeBitDepth.Eight });
        Assert.Equal(AVPixelFormat.AV_PIX_FMT_YUV420P10LE, Read(output).PixelFormat);
        FrameAccurateExportTests.AssertFirstFrameHdr(output, AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084, expectMastering: true);
    }

    [NativeMediaTheory("frameaccurate")]
    [HardwareInlineData(Software, TranscodeVideoCodec.H264, null!)]
    [HardwareInlineData(Software, TranscodeVideoCodec.Hevc, null!)]
    [HardwareInlineData(Software, TranscodeVideoCodec.H264, 200)]
    [HardwareInlineData(Software, TranscodeVideoCodec.Hevc, 200)]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.H264, null!)]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Hevc, null!)]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Av1, null!)]
    [HardwareInlineData(Intel, TranscodeVideoCodec.H264, 200)]
    [HardwareInlineData(Intel, TranscodeVideoCodec.Hevc, 200)]
    [HardwareInlineData(Apple, TranscodeVideoCodec.H264, 200)]
    [HardwareInlineData(Apple, TranscodeVideoCodec.Hevc, 200)]
    public async Task TheMaximumBitrateLimitsEveryRateControl(TranscodeVideoEncoder encoder, TranscodeVideoCodec codec, int? bitrate)
    {
        using var directory = new TemporaryDirectory();
        var video = Video(codec) with { Encoder = encoder, ConstantQuality = 1, BitrateKbps = bitrate };
        // NVIDIA 按画质编码时的上限不能更低，来源的码率只比它高一些。
        var maximum = encoder == Nvidia ? VideoTranscodeSettings.LowestNvidiaMaximumKbps : 200;
        const string name = "h264.mkv";
        var limited = await TranscodeAsync(Fixture(name), Path.Combine(directory.Path, "limited.mkv"), video with { MaximumBitrateKbps = maximum });
        AssertConstantRate(Read(limited), Read(Fixture(name)).Video.Length);
        if (bitrate is not null)
            return;
        var free = await TranscodeAsync(Fixture(name), Path.Combine(directory.Path, "free.mkv"), video);
        Assert.True(Kbps(limited) < Kbps(free) * (encoder == Nvidia ? 1 : 0.8), $"{Kbps(limited):0} / {Kbps(free):0}");
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts", 60d)]
    [InlineData("h264.ts", 25d)]
    [InlineData("h264.mkv", 24d)]
    [InlineData("h264.mkv", 15d)]
    [InlineData("h264.mp4", 23.976)]
    [InlineData("interlaced.ts", 25d)]
    public async Task TheFrameRateChangesWithoutMovingPictures(string name, double rate)
    {
        using var directory = new TemporaryDirectory();
        var numbers = FrameAccurateExportTests.DecodeNumbers(Fixture(name));
        var output = await TranscodeAsync(Fixture(name), Path.Combine(directory.Path, "out.mp4"), Video(TranscodeVideoCodec.H264) with { FrameRate = rate });
        var (before, after) = (Read(Fixture(name)), Read(output));
        var actual = FrameAccurateExportTests.DecodeNumbers(output);
        Assert.Equal(rate, after.Rate, 2);
        AssertConstantRate(after, actual.Count);
        Assert.InRange(actual.Count / after.Rate - numbers.Count / before.Rate, -1.01 / rate, 1.01 / rate);
        // 每个位置是来源中当时正在显示或时间最接近的画面。
        for (var index = 0; index < actual.Count; index++)
        {
            var position = Math.Min(index / after.Rate * before.Rate, numbers.Count - 1);
            Assert.Contains(actual[index], numbers.Where((_, source) => source - position is > -1.05 and < 0.55));
        }
        if (before.Audio.Length > 0)
            Assert.InRange(after.Video[0] - after.Audio[0].Time - (before.Video[0] - before.Audio[0].Time), -0.0015, 0.0015);
    }

    [NativeMediaTheory("frameaccurate")]
    [HardwareInlineData(Software, TranscodeVideoCodec.H264)]
    [HardwareInlineData(Software, TranscodeVideoCodec.Hevc)]
    [HardwareInlineData(Software, TranscodeVideoCodec.Av1)]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.H264)]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Hevc)]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Av1)]
    [HardwareInlineData(Intel, TranscodeVideoCodec.H264)]
    [HardwareInlineData(Intel, TranscodeVideoCodec.Hevc)]
    [HardwareInlineData(Apple, TranscodeVideoCodec.H264)]
    [HardwareInlineData(Apple, TranscodeVideoCodec.Hevc)]
    public async Task KeyFramesAreNoFurtherApartThanChosen(TranscodeVideoEncoder encoder, TranscodeVideoCodec codec)
    {
        using var directory = new TemporaryDirectory();
        var output = await TranscodeAsync(Fixture("h264.mkv"), Path.Combine(directory.Path, "out.mkv"),
            Video(codec) with { Encoder = encoder, KeyFrameSeconds = 1 });
        var content = Read(output);
        var keys = KeyFrames(output);
        Assert.Equal(0, keys[0]);
        Assert.All(keys.Append(content.Video.Length).Zip(keys.Skip(1).Append(content.Video.Length), (left, right) => right - left),
            distance => Assert.InRange(distance, 0, (int)Math.Ceiling(content.Rate)));
    }

    [NativeMediaTheory("frameaccurate")]
    [HardwareInlineData(Software, TranscodeVideoCodec.H264, TranscodeSpeed.Slowest, TranscodeTune.Film)]
    [HardwareInlineData(Software, TranscodeVideoCodec.H264, TranscodeSpeed.Fastest, TranscodeTune.Animation)]
    [HardwareInlineData(Software, TranscodeVideoCodec.H264, TranscodeSpeed.Slow, TranscodeTune.Grain)]
    [HardwareInlineData(Software, TranscodeVideoCodec.Hevc, TranscodeSpeed.Slowest, TranscodeTune.Animation)]
    [HardwareInlineData(Software, TranscodeVideoCodec.Hevc, TranscodeSpeed.Fastest, TranscodeTune.Grain)]
    [HardwareInlineData(Software, TranscodeVideoCodec.Av1, TranscodeSpeed.Slowest, TranscodeTune.None)]
    [HardwareInlineData(Software, TranscodeVideoCodec.Av1, TranscodeSpeed.Fastest, TranscodeTune.None)]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.H264, TranscodeSpeed.Slowest, TranscodeTune.None)]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Hevc, TranscodeSpeed.Fastest, TranscodeTune.None)]
    [HardwareInlineData(Intel, TranscodeVideoCodec.H264, TranscodeSpeed.Slow, TranscodeTune.None)]
    [HardwareInlineData(Intel, TranscodeVideoCodec.Hevc, TranscodeSpeed.Fast, TranscodeTune.None)]
    [HardwareInlineData(Apple, TranscodeVideoCodec.H264, TranscodeSpeed.Slowest, TranscodeTune.None)]
    [HardwareInlineData(Apple, TranscodeVideoCodec.Hevc, TranscodeSpeed.Fastest, TranscodeTune.None)]
    public async Task EverySpeedAndTuningIsAccepted(TranscodeVideoEncoder encoder, TranscodeVideoCodec codec, TranscodeSpeed speed, TranscodeTune tune)
    {
        using var directory = new TemporaryDirectory();
        var output = await TranscodeAsync(Fixture("h264.mkv"), Path.Combine(directory.Path, "out.mkv"),
            new(codec) { Encoder = encoder, Speed = speed, Tune = tune });
        AssertConstantRate(Read(output), Read(Fixture("h264.mkv")).Video.Length);
    }

    [Fact]
    public void EncodersOnlyAcceptTheOptionsTheySupport()
    {
        var hevc = new VideoTranscodeSettings(TranscodeVideoCodec.Hevc);
        var twoPass = hevc with { TwoPass = true, BitrateKbps = 5000 };
        Assert.True(twoPass.IsSupportedBy(Software) && twoPass.IsSupportedBy(Nvidia));
        Assert.False(twoPass.IsSupportedBy(Intel) || twoPass.IsSupportedBy(Amd));
        // 不按平均码率编码时不会编码两遍。
        Assert.True((hevc with { TwoPass = true }).IsSupportedBy(Intel));
        var limited = hevc with { MaximumBitrateKbps = 9000 };
        Assert.True(limited.IsSupportedBy(Nvidia) && (limited with { BitrateKbps = 5000 }).IsSupportedBy(Intel));
        Assert.False(limited.IsSupportedBy(Intel) || limited.IsSupportedBy(Amd));
        var low = hevc with { MaximumBitrateKbps = VideoTranscodeSettings.LowestNvidiaMaximumKbps - 1 };
        Assert.False(low.IsSupportedBy(Nvidia));
        Assert.True(low.IsSupportedBy(Software) && (low with { BitrateKbps = 500 }).IsSupportedBy(Nvidia));
        Assert.True((hevc with { Tune = TranscodeTune.Grain }).IsSupportedBy(Software));
        Assert.False((hevc with { Tune = TranscodeTune.Grain }).IsSupportedBy(Nvidia) || (hevc with { Tune = TranscodeTune.Film }).IsSupportedBy(Software));
        var av1 = new VideoTranscodeSettings(TranscodeVideoCodec.Av1);
        Assert.False((av1 with { Tune = TranscodeTune.Grain }).IsSupportedBy(Software));
        Assert.False((av1 with { MaximumBitrateKbps = 9000 }).IsSupportedBy(Software));
        Assert.True((av1 with { MaximumBitrateKbps = 9000 }).IsSupportedBy(Nvidia) && (av1 with { TwoPass = true, BitrateKbps = 5000 }).IsSupportedBy(Software));
        var tenBit = new VideoTranscodeSettings(TranscodeVideoCodec.H264) { BitDepth = TranscodeBitDepth.Ten };
        Assert.True(tenBit.IsSupportedBy(Software));
        Assert.False(tenBit.IsSupportedBy(Nvidia));
        Assert.True(hevc.IsSupportedBy(Apple) && (limited with { BitrateKbps = 5000 }).IsSupportedBy(Apple));
        Assert.False(av1.IsSupportedBy(Apple) || twoPass.IsSupportedBy(Apple) || limited.IsSupportedBy(Apple));

        Assert.Equal([Nvidia, Software], VideoTranscoder.AutomaticEncoders(twoPass));
        Assert.Equal([Nvidia, Software], VideoTranscoder.AutomaticEncoders(limited));
        Assert.Equal([Software], VideoTranscoder.AutomaticEncoders(tenBit));
        Assert.Equal([Nvidia, Intel, Apple, Software], VideoTranscoder.AutomaticEncoders(hevc with { BitrateKbps = 5000 }));
        // Apple 芯片的画质数值方向相反，填写了数值时不自动选用。
        Assert.Equal([Nvidia, Intel, Software], VideoTranscoder.AutomaticEncoders(hevc with { ConstantQuality = 22 }));
    }

    [NativeMediaFact("frameaccurate")]
    public async Task AnUnsupportedOptionIsRejectedInsteadOfIgnored()
    {
        using var directory = new TemporaryDirectory();
        var video = Video(TranscodeVideoCodec.Hevc) with { Encoder = Intel, BitrateKbps = 600, TwoPass = true };
        var error = await Assert.ThrowsAsync<TranscodeException>(() =>
            TranscodeAsync(Fixture("h264.mkv"), Path.Combine(directory.Path, "out.mkv"), video));
        Assert.Equal(TranscodeError.HardwareEncoderFailed, error.Code);
        Assert.Empty(Directory.GetFileSystemEntries(directory.Path));
    }
}
