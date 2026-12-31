using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Transcoding;
using TSCutter.GUI.Tests.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;
using static TSCutter.GUI.Tests.Transcoding.MediaMuxTranscodeTests;

namespace TSCutter.GUI.Tests.Transcoding;

/// <summary>显卡编码：帧数与帧率、音画同步、HDR、不能用时的处理、中途失败后改用软件编码，以及检测。</summary>
public sealed class HardwareTranscodeTests
{
    private const TranscodeVideoEncoder Nvidia = TranscodeVideoEncoder.Nvidia;
    private const TranscodeVideoEncoder Intel = TranscodeVideoEncoder.Intel;
    private const TranscodeVideoEncoder Amd = TranscodeVideoEncoder.Amd;
    private const TranscodeVideoEncoder Apple = TranscodeVideoEncoder.Apple;

    private static VideoTranscodeSettings Hardware(TranscodeVideoEncoder encoder, TranscodeVideoCodec codec) =>
        Video(codec) with { Encoder = encoder };

    [NativeMediaTheory("frameaccurate")]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Hevc, "h264.ts", "mp4")]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.H264, "h264.mkv", "mkv")]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Hevc, "h264.mp4", "ts")]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.H264, "vp9.mp4", "ts")]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Av1, "h264.ts", "mp4")]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Av1, "av1.mkv", "mkv")]
    [HardwareInlineData(Intel, TranscodeVideoCodec.Hevc, "h264.ts", "mp4")]
    [HardwareInlineData(Intel, TranscodeVideoCodec.H264, "h264.mkv", "mkv")]
    [HardwareInlineData(Intel, TranscodeVideoCodec.Hevc, "h264.mp4", "ts")]
    [HardwareInlineData(Intel, TranscodeVideoCodec.H264, "vp9.mp4", "ts")]
    [HardwareInlineData(Intel, TranscodeVideoCodec.Av1, "h264.ts", "mp4")]
    [HardwareInlineData(Amd, TranscodeVideoCodec.Hevc, "h264.ts", "mp4")]
    [HardwareInlineData(Amd, TranscodeVideoCodec.H264, "h264.mkv", "mkv")]
    [HardwareInlineData(Amd, TranscodeVideoCodec.Hevc, "h264.mp4", "ts")]
    [HardwareInlineData(Amd, TranscodeVideoCodec.H264, "vp9.mp4", "ts")]
    [HardwareInlineData(Amd, TranscodeVideoCodec.Av1, "h264.ts", "mp4")]
    [HardwareInlineData(Apple, TranscodeVideoCodec.Hevc, "h264.ts", "mp4")]
    [HardwareInlineData(Apple, TranscodeVideoCodec.H264, "h264.mkv", "mkv")]
    [HardwareInlineData(Apple, TranscodeVideoCodec.Hevc, "h264.mp4", "ts")]
    [HardwareInlineData(Apple, TranscodeVideoCodec.H264, "vp9.mp4", "ts")]
    public async Task EveryPictureKeepsItsPlaceAtAConstantRate(TranscodeVideoEncoder encoder, TranscodeVideoCodec codec, string name,
        string container)
    {
        using var directory = new TemporaryDirectory();
        var expected = FrameAccurateExportTests.DecodeNumbers(Fixture(name));
        var output = await TranscodeAsync(Fixture(name), Path.Combine(directory.Path, "out." + container), Hardware(encoder, codec));
        Assert.Equal(expected, FrameAccurateExportTests.DecodeNumbers(output));
        var (before, after) = (Read(Fixture(name)), Read(output));
        AssertConstantRate(after, expected.Count);
        Assert.Equal(before.Audio.Select(packet => packet.Hash), after.Audio.Select(packet => packet.Hash));
        if (before.Audio.Length > 0)
            Assert.InRange(after.Video[0] - after.Audio[0].Time - (before.Video[0] - before.Audio[0].Time), -0.0015, 0.0015);
    }

    [NativeMediaTheory("frameaccurate")]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Hevc, "mp4", TenBit = true)]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Hevc, "ts", TenBit = true)]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Av1, "mkv", TenBit = true)]
    [HardwareInlineData(Intel, TranscodeVideoCodec.Hevc, "mp4", TenBit = true)]
    [HardwareInlineData(Intel, TranscodeVideoCodec.Hevc, "ts", TenBit = true)]
    [HardwareInlineData(Intel, TranscodeVideoCodec.Av1, "mkv", TenBit = true)]
    [HardwareInlineData(Amd, TranscodeVideoCodec.Hevc, "mp4", TenBit = true)]
    [HardwareInlineData(Amd, TranscodeVideoCodec.Hevc, "ts", TenBit = true)]
    [HardwareInlineData(Amd, TranscodeVideoCodec.Av1, "mkv", TenBit = true)]
    [HardwareInlineData(Apple, TranscodeVideoCodec.Hevc, "mp4", TenBit = true)]
    [HardwareInlineData(Apple, TranscodeVideoCodec.Hevc, "ts", TenBit = true)]
    public async Task HdrKeepsTenBitsAndItsMetadata(TranscodeVideoEncoder encoder, TranscodeVideoCodec codec, string container)
    {
        using var directory = new TemporaryDirectory();
        var output = await TranscodeAsync(Fixture("hevc-hdr10.mp4"), Path.Combine(directory.Path, "out." + container), Hardware(encoder, codec));
        FrameAccurateExportTests.AssertFirstFrameHdr(output, AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084, expectMastering: true);
        Assert.Equal(AVPixelFormat.AV_PIX_FMT_YUV420P10LE, Read(output).PixelFormat);
        Assert.Equal(ColorDescription(Fixture("hevc-hdr10.mp4")), ColorDescription(output));
    }

    [NativeMediaTheory("frameaccurate")]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Hevc, TenBit = true)]
    [HardwareInlineData(Intel, TranscodeVideoCodec.Hevc, TenBit = true)]
    [HardwareInlineData(Amd, TranscodeVideoCodec.Hevc, TenBit = true)]
    [HardwareInlineData(Apple, TranscodeVideoCodec.Hevc, TenBit = true)]
    public async Task HlgDoesNotGainDolbyVision(TranscodeVideoEncoder encoder, TranscodeVideoCodec codec)
    {
        using var directory = new TemporaryDirectory();
        var output = await TranscodeAsync(Fixture("hevc-hlg.ts"), Path.Combine(directory.Path, "out.mp4"), Hardware(encoder, codec));
        Assert.Equal(ColorDescription(Fixture("hevc-hlg.ts")), ColorDescription(output));
        Assert.Null(DolbyVision(output));
        // 62 是杜比视界的逐帧元数据。
        Assert.DoesNotContain(62, HevcNalTypes(output));
    }

    private static unsafe HashSet<int> HevcNalTypes(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* video = input.GetVideoStream();
        var lengthSize = VideoBitstream.ReadParameterSets(
            new ReadOnlySpan<byte>(video->codecpar->extradata, video->codecpar->extradata_size), true, []);
        var types = new HashSet<int>();
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* raw = packet;
            if (raw->stream_index != video->index)
                continue;
            var data = new ReadOnlySpan<byte>(raw->data, raw->size);
            foreach (var range in VideoBitstream.EnumerateNals(data, lengthSize))
                types.Add(VideoBitstream.NalType(data[range], true));
        }
        return types;
    }

    [NativeMediaTheory(sampleVariable: "TSCUTTER_SMART_HDR_TEST_SAMPLES")]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Hevc, "hdr-vivid-hevc.mp4", "mp4", TenBit = true)]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Hevc, "hdr10plus.mkv", "ts", TenBit = true)]
    [HardwareInlineData(Intel, TranscodeVideoCodec.Hevc, "hdr-vivid-hevc.mp4", "mp4", TenBit = true)]
    [HardwareInlineData(Intel, TranscodeVideoCodec.Hevc, "hdr10plus.mkv", "ts", TenBit = true)]
    [HardwareInlineData(Apple, TranscodeVideoCodec.Hevc, "hdr-vivid-hevc.mp4", "mp4", TenBit = true)]
    [HardwareInlineData(Apple, TranscodeVideoCodec.Hevc, "hdr10plus.mkv", "ts", TenBit = true)]
    public async Task DynamicHdrMetadataStaysWithItsPicture(TranscodeVideoEncoder encoder, TranscodeVideoCodec codec, string name, string container)
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(Environment.GetEnvironmentVariable("TSCUTTER_SMART_HDR_TEST_SAMPLES")!, name);
        await CheckDynamicHdrAsync(path, Path.Combine(directory.Path, "out." + container), Hardware(encoder, codec));
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData(Nvidia, "h264.mp4", 40, true)]
    [InlineData(Nvidia, "interlaced.ts", null, false)]
    [InlineData(Intel, "interlaced.ts", null, false)]
    [InlineData(Amd, "interlaced.ts", null, false)]
    [InlineData(Apple, "interlaced.ts", null, false)]
    public async Task OnlyTheAutomaticChoiceFallsBackToSoftware(TranscodeVideoEncoder encoder, string name, int? height, bool deinterlace)
    {
        using var directory = new TemporaryDirectory();
        // 显卡编码器不接受过小的画面，也不能按隔行方式编码；没有显卡时结果相同，所以不要求有显卡。
        var video = Hardware(encoder, TranscodeVideoCodec.H264) with { MaximumHeight = height, Deinterlace = deinterlace };
        var output = Path.Combine(directory.Path, "out.mp4");
        var error = await Assert.ThrowsAsync<TranscodeException>(() => TranscodeAsync(Fixture(name), output, video));
        Assert.Equal(TranscodeError.HardwareEncoderFailed, error.Code);
        Assert.Empty(Directory.GetFiles(directory.Path));

        await TranscodeAsync(Fixture(name), output, video with { Encoder = TranscodeVideoEncoder.Automatic });
        Assert.Equal(FrameAccurateExportTests.DecodeNumbers(Fixture(name)).Count, Read(output).Video.Length);
        Assert.All(FrameAccurateExportTests.Repeats(output), frame => Assert.Equal(!deinterlace, frame.Flags.Interlaced));
    }

    [NativeMediaTheory(sampleVariable: "TSCUTTER_DOVI_P81_TEST_SAMPLE")]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Hevc, TenBit = true)]
    [HardwareInlineData(Intel, TranscodeVideoCodec.Hevc, TenBit = true)]
    [HardwareInlineData(Apple, TranscodeVideoCodec.Hevc, TenBit = true)]
    public async Task OnlySoftwareEncodingKeepsDolbyVision(TranscodeVideoEncoder encoder, TranscodeVideoCodec codec)
    {
        using var directory = new TemporaryDirectory();
        var path = Environment.GetEnvironmentVariable("TSCUTTER_DOVI_P81_TEST_SAMPLE")!;
        var video = Hardware(encoder, codec) with { MaximumHeight = 720 };
        var plain = await TranscodeAsync(path, Path.Combine(directory.Path, "plain.mp4"), video);
        Assert.Null(DolbyVision(plain));
        Assert.DoesNotContain(62, HevcNalTypes(plain));
        FrameAccurateExportTests.AssertFirstFrameHdr(plain, AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084, expectMastering: true);
        Assert.NotNull(DolbyVision(await TranscodeAsync(path, Path.Combine(directory.Path, "kept.mp4"),
            video with { Encoder = TranscodeVideoEncoder.Automatic })));
    }

    [NativeMediaTheory(sampleVariable: "TSCUTTER_DOVI_TEST_SAMPLE")]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Hevc, TenBit = true)]
    [HardwareInlineData(Intel, TranscodeVideoCodec.Hevc, TenBit = true)]
    [HardwareInlineData(Apple, TranscodeVideoCodec.Hevc, TenBit = true)]
    public async Task DolbyVisionProfile5NeedsSoftwareEncoding(TranscodeVideoEncoder encoder, TranscodeVideoCodec codec)
    {
        using var directory = new TemporaryDirectory();
        var path = Environment.GetEnvironmentVariable("TSCUTTER_DOVI_TEST_SAMPLE")!;
        var video = Hardware(encoder, codec) with { MaximumHeight = 720 };
        var error = await Assert.ThrowsAsync<TranscodeException>(() => TranscodeAsync(path, Path.Combine(directory.Path, "out.mp4"), video));
        Assert.Equal(TranscodeError.DolbyVisionBaseLayerIncompatible, error.Code);
        var kept = await TranscodeAsync(path, Path.Combine(directory.Path, "kept.mp4"), video with { Encoder = TranscodeVideoEncoder.Automatic });
        Assert.Equal(5, DolbyVision(kept)!.Value.Profile);
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData(Amd, TranscodeVideoCodec.H264, null)]
    [InlineData(Amd, TranscodeVideoCodec.Hevc, null)]
    [InlineData(Amd, TranscodeVideoCodec.Av1, null)]
    [InlineData(Amd, TranscodeVideoCodec.H264, 4000)]
    [InlineData(Amd, TranscodeVideoCodec.Hevc, 4000)]
    [InlineData(Amd, TranscodeVideoCodec.Av1, 4000)]
    [InlineData(Intel, TranscodeVideoCodec.Av1, null)]
    [InlineData(Apple, TranscodeVideoCodec.H264, null)]
    [InlineData(Apple, TranscodeVideoCodec.Hevc, null)]
    [InlineData(Apple, TranscodeVideoCodec.Av1, null)]
    [InlineData(Apple, TranscodeVideoCodec.H264, 4000)]
    [InlineData(Apple, TranscodeVideoCodec.Hevc, 4000)]
    public async Task EncodersOnlyFailToOpenWhenTheGpuIsMissing(TranscodeVideoEncoder encoder, TranscodeVideoCodec codec, int? bitrate)
    {
        using var directory = new TemporaryDirectory();
        var output = Path.Combine(directory.Path, "out.mkv");
        try
        {
            await TranscodeAsync(Fixture("h264.mkv"), output, Hardware(encoder, codec) with { BitrateKbps = bitrate });
        }
        catch (TranscodeException exception)
        {
            // 运行库不认识的参数会以“名称=值”报告；没有显卡时参数都能设置，只是打不开编码器。
            Assert.Equal(TranscodeError.HardwareEncoderFailed, exception.Code);
            Assert.DoesNotContain("=", exception.Message);
        }
    }

    [Theory]
    [InlineData(TranscodeVideoCodec.H264, new[] { Nvidia, Intel, Apple, TranscodeVideoEncoder.Software })]
    [InlineData(TranscodeVideoCodec.Hevc, new[] { Nvidia, Intel, Apple, TranscodeVideoEncoder.Software })]
    [InlineData(TranscodeVideoCodec.Av1, new[] { Nvidia, TranscodeVideoEncoder.Software })]
    public void TheAutomaticChoiceSkipsExperimentalEncoders(TranscodeVideoCodec codec, TranscodeVideoEncoder[] expected) =>
        Assert.Equal(expected, VideoTranscoder.AutomaticEncoders(new(codec)));

    [Theory]
    [InlineData(TranscodeVideoEncoder.Automatic, TranscodeError.HardwareEncoderFailed, true)]
    [InlineData(Nvidia, TranscodeError.HardwareEncoderFailed, false)]
    [InlineData(Intel, TranscodeError.HardwareEncoderFailed, false)]
    [InlineData(TranscodeVideoEncoder.Automatic, TranscodeError.EncodeFailed, false)]
    public void AFailureMidwayRestartsWithSoftwareOnlyForTheAutomaticChoice(TranscodeVideoEncoder encoder, TranscodeError code, bool restarts)
    {
        var stream = new MediaMuxStream(0, AVMediaType.AVMEDIA_TYPE_VIDEO, AVCodecID.AV_CODEC_ID_H264, "h264", "", "", "", 0, ["mkv"]);
        var source = new MediaMuxSource("in.mkv", 0, default, "matroska", 1, [stream]);
        var video = new VideoTranscodeSettings(TranscodeVideoCodec.Hevc) { Encoder = encoder, Quality = TranscodeQuality.Higher };
        var copied = new MediaMuxTrack(source, stream, "", "", 0, true, false);
        var request = new MediaMuxRequest("out.mkv", "mkv", [copied with { Transcode = video }, copied]);
        var attempts = new List<MediaMuxRequest>();

        MediaMuxResult Run() => MediaMuxService.ExportWithSoftwareFallback(request, attempt =>
        {
            attempts.Add(attempt);
            return attempts.Count == 1 ? throw new TranscodeException(code, "reason") : new(false);
        });

        if (!restarts)
        {
            Assert.Equal(code, Assert.Throws<TranscodeException>(Run).Code);
            Assert.Equal([request], attempts);
            return;
        }
        Assert.Equal("reason", Run().HardwareEncoderFailure);
        Assert.Equal(2, attempts.Count);
        Assert.Equal([video with { Encoder = TranscodeVideoEncoder.Software }, null], attempts[1].Tracks.Select(track => track.Transcode));
    }

    [NativeRuntimeFact]
    public async Task DetectionReportsWhatTheProbeFinds()
    {
        FFmpegNativeBootstrapper.Initialize();
        Assert.Equal(HardwareEncoderProbe.Run(), await HardwareEncoderDetector.Shared.DetectAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AStuckDriverDoesNotHoldBackTheConfirmedEncoders()
    {
        var first = new HardwareEncoderSupport(Nvidia, TranscodeVideoCodec.H264, false);
        var second = first with { Codec = TranscodeVideoCodec.Hevc };
        var stuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var released = new ManualResetEventSlim();
        var runs = 0;
        IEnumerable<HardwareEncoderSupport> Probe()
        {
            runs++;
            yield return first;
            stuck.SetResult();
            released.Wait();
            yield return second;
        }

        var detector = new HardwareEncoderDetector(Probe);
        await detector.DetectAsync(CancellationToken.None, TimeSpan.Zero);
        await stuck.Task;
        Assert.Equal([first], await detector.DetectAsync(CancellationToken.None, TimeSpan.Zero));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => detector.DetectAsync(new CancellationToken(true)));
        released.Set();
        Assert.Equal([first, second], await detector.DetectAsync(CancellationToken.None));
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task DetectionIsRepeatedOnceFFmpegBecomesAvailable()
    {
        var support = new HardwareEncoderSupport(Nvidia, TranscodeVideoCodec.Hevc, true);
        var runs = 0;
        var detector = new HardwareEncoderDetector(() => ++runs == 1
            ? throw new FFmpegRuntimeException(FFmpegRuntimeProblem.NotFound, null, "missing") : [support]);
        Assert.Empty(await detector.DetectAsync(CancellationToken.None));
        Assert.Equal([support], await detector.DetectAsync(CancellationToken.None));
    }
}
