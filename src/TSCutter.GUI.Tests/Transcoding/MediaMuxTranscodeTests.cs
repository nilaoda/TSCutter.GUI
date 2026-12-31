using System.Security.Cryptography;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Transcoding;
using TSCutter.GUI.Tests.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;

namespace TSCutter.GUI.Tests.Transcoding;

/// <summary>转码整个文件：帧数与帧率、音画同步、HDR、音频转换、损坏的来源、取消与不支持的组合。</summary>
public sealed class MediaMuxTranscodeTests
{
    internal static string Fixture(string name) => Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name);

    internal static VideoTranscodeSettings Video(TranscodeVideoCodec codec) => new(codec) { Speed = TranscodeSpeed.Fast };

    internal static async Task<string> TranscodeAsync(string path, string output, VideoTranscodeSettings? video,
        AudioTranscodeSettings? audio = null, CancellationToken token = default)
    {
        var service = new MediaMuxService();
        var source = await service.ProbeAsync(path);
        var container = Path.GetExtension(output)[1..];
        var tracks = MediaMuxDefaults.WholeFile(source).Where(track => track.Stream.Type != AVMediaType.AVMEDIA_TYPE_SUBTITLE ||
            track.Stream.Containers.Contains(container)).Select(track => track with
        {
            Transcode = track.Stream.Type == AVMediaType.AVMEDIA_TYPE_VIDEO ? video
                : track.Stream.Type == AVMediaType.AVMEDIA_TYPE_AUDIO ? audio : null
        }).ToArray();
        await service.ExportAsync(new(output, container, tracks), null, token);
        return output;
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts", TranscodeVideoCodec.Hevc, "mp4")]
    [InlineData("h264.mkv", TranscodeVideoCodec.H264, "mkv")]
    [InlineData("h264.mp4", TranscodeVideoCodec.Hevc, "ts")]
    [InlineData("hevc-cra.mp4", TranscodeVideoCodec.H264, "mp4")]
    [InlineData("av1.mkv", TranscodeVideoCodec.H264, "ts")]
    [InlineData("vp9.mp4", TranscodeVideoCodec.Hevc, "mkv")]
    [InlineData("h264.ts", TranscodeVideoCodec.Av1, "mp4")]
    [InlineData("coarse-timebase.mov", TranscodeVideoCodec.H264, "mp4")]
    public async Task EveryPictureKeepsItsPlaceAtAConstantRate(string name, TranscodeVideoCodec codec, string container)
    {
        using var directory = new TemporaryDirectory();
        var expected = FrameAccurateExportTests.DecodeNumbers(Fixture(name));
        var output = await TranscodeAsync(Fixture(name), Path.Combine(directory.Path, "out." + container), Video(codec));
        var actual = codec == TranscodeVideoCodec.Av1 ? expected : FrameAccurateExportTests.DecodeNumbers(output);
        Assert.Equal(expected, actual);
        var (before, after) = (Read(Fixture(name)), Read(output));
        AssertConstantRate(after, expected.Count);
        // 画面与复制的音频相对来源的时间不变。
        Assert.Equal(before.Audio.Select(packet => packet.Hash), after.Audio.Select(packet => packet.Hash));
        if (before.Audio.Length > 0)
            Assert.InRange(after.Video[0] - after.Audio[0].Time - (before.Video[0] - before.Audio[0].Time), -0.0015, 0.0015);
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData("interlaced.ts", TranscodeVideoCodec.H264, "mkv")]
    [InlineData("mpeg2.ts", TranscodeVideoCodec.Hevc, "mp4")]
    [InlineData("h264-422-interlaced.ts", TranscodeVideoCodec.H264, "ts")]
    public async Task InterlacedPicturesBecomeOnePerField(string name, TranscodeVideoCodec codec, string container)
    {
        using var directory = new TemporaryDirectory();
        var expected = FrameAccurateExportTests.DecodeNumbers(Fixture(name));
        var output = await TranscodeAsync(Fixture(name), Path.Combine(directory.Path, "out." + container), Video(codec));
        Assert.Equal(expected.SelectMany(number => new[] { number, number }), FrameAccurateExportTests.DecodeNumbers(output));
        var (before, after) = (Read(Fixture(name)), Read(output));
        AssertConstantRate(after, expected.Count * 2);
        Assert.Equal(before.Rate * 2, after.Rate, 3);
        Assert.All(FrameAccurateExportTests.Repeats(output), frame => Assert.False(frame.Flags.Interlaced));
    }

    [NativeMediaFact("frameaccurate")]
    public async Task InterlacedPicturesStayInterlacedWithoutDeinterlacing()
    {
        using var directory = new TemporaryDirectory();
        var source = Fixture("interlaced.ts");
        var output = await TranscodeAsync(source, Path.Combine(directory.Path, "out.mp4"),
            Video(TranscodeVideoCodec.H264) with { Deinterlace = false });
        Assert.Equal(FrameAccurateExportTests.DecodeNumbers(source), FrameAccurateExportTests.DecodeNumbers(output));
        var top = FrameAccurateExportTests.Repeats(source)[0].Flags.TopFirst;
        Assert.All(FrameAccurateExportTests.Repeats(output), frame => Assert.Equal((true, top), (frame.Flags.Interlaced, frame.Flags.TopFirst)));
    }

    [NativeMediaFact("frameaccurate")]
    public async Task SoftPulldownReturnsToTheFilmRate()
    {
        using var directory = new TemporaryDirectory();
        var expected = FrameAccurateExportTests.Decode(Fixture("mpeg2-pulldown.ts"), out _).Select(frame => frame.Number).ToArray();
        var output = await TranscodeAsync(Fixture("mpeg2-pulldown.ts"), Path.Combine(directory.Path, "out.mp4"), Video(TranscodeVideoCodec.H264));
        Assert.Equal(expected, FrameAccurateExportTests.DecodeNumbers(output));
        var after = Read(output);
        AssertConstantRate(after, expected.Length);
        Assert.Equal(24000 / 1001d, after.Rate, 3);
    }

    /// <summary>录像中丢失一段数据：缺少的位置重复前一个画面，之后的画面仍在原来的时间。</summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostDataDoesNotShiftLaterPictures(bool convertAudio)
    {
        using var directory = new TemporaryDirectory();
        var data = File.ReadAllBytes(Fixture("h264.ts"));
        var packets = data.Length / 188;
        var damaged = Path.Combine(directory.Path, "damaged.ts");
        File.WriteAllBytes(damaged, [.. data.AsSpan(0, packets * 2 / 5 * 188), .. data.AsSpan(packets * 3 / 5 * 188)]);
        var output = await TranscodeAsync(damaged, Path.Combine(directory.Path, "out.mp4"), Video(TranscodeVideoCodec.H264),
            convertAudio ? new(AudioOutputCodec.Aac) : null);
        var numbers = FrameAccurateExportTests.DecodeNumbers(output);
        var whole = FrameAccurateExportTests.DecodeNumbers(Fixture("h264.ts"));
        var after = Read(output);
        AssertConstantRate(after, numbers.Count);
        Assert.InRange(numbers.Count, whole.Count - 1, whole.Count);
        Assert.Equal(whole[^1], numbers[^1]);
        Assert.Contains(numbers.Select((number, index) => (number, index)), item => item.number != whole[item.index]);
        for (var index = 0; index < numbers.Count; index++)
            Assert.True(numbers[index] <= whole[index]);
        if (!convertAudio)
            return;
        // 转换的音频缺少的时段补静音，帧间隔不变。
        var steps = after.Audio.Zip(after.Audio.Skip(1), (left, right) => right.Time - left.Time).ToArray();
        Assert.All(steps, step => Assert.InRange(step, 1023 / 48000d, 1025 / 48000d));
        Assert.InRange(after.Audio[^1].Time, 11.5, 12.5);
    }

    /// <summary>录像中个别 PES 的时间戳损坏：只影响所在的画面，之后的画面与声音仍在原来的时间。</summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData(8, false)]
    [InlineData(-8, true)]
    [InlineData(20_000, true)]
    public async Task DamagedTimestampsDoNotMoveTheRest(int seconds, bool convertAudio)
    {
        using var directory = new TemporaryDirectory();
        var data = File.ReadAllBytes(Fixture("h264.ts"));
        var seen = new Dictionary<int, int>();
        for (var offset = 0; offset < data.Length; offset += 188)
        {
            var packet = data.AsSpan(offset, 188);
            var start = 4 + ((packet[3] & 0x20) != 0 ? packet[4] + 1 : 0);
            if ((packet[1] & 0x40) == 0 || start > 160 || packet[start] != 0 || packet[start + 1] != 0 || packet[start + 2] != 1)
                continue;
            var pid = (packet[1] & 0x1F) << 8 | packet[2];
            seen[pid] = seen.GetValueOrDefault(pid) + 1;
            // 视频与音频各改一个 PES，位置错开。
            if (seen[pid] != (packet[start + 3] >= 0xE0 ? 120 : 15))
                continue;
            for (var field = start + 9; field < start + 9 + ((packet[start + 7] & 0x40) != 0 ? 10 : 5); field += 5)
                Shift(packet.Slice(field, 5), seconds * 90_000L);
        }
        var damaged = Path.Combine(directory.Path, "damaged.ts");
        File.WriteAllBytes(damaged, data);
        var output = await TranscodeAsync(damaged, Path.Combine(directory.Path, "out.mp4"), Video(TranscodeVideoCodec.H264),
            convertAudio ? new(AudioOutputCodec.Aac) : null);
        var expected = FrameAccurateExportTests.DecodeNumbers(Fixture("h264.ts"));
        var actual = FrameAccurateExportTests.DecodeNumbers(output);
        Assert.Equal(expected.Count, actual.Count);
        Assert.InRange(expected.Zip(actual).Count(pair => pair.First != pair.Second), 0, 2);
        var (before, after) = (Read(Fixture("h264.ts")), Read(output));
        Assert.InRange(after.Audio[^1].Time - after.Video[^1] - (before.Audio[^1].Time - before.Video[^1]), -0.05, 0.05);
        Assert.All(after.Audio.Zip(after.Audio.Skip(1)), pair => Assert.InRange(pair.Second.Time - pair.First.Time, 0.0001, 0.05));

        static void Shift(Span<byte> field, long ticks)
        {
            var time = (long)(field[0] & 0x0E) << 29 | (long)field[1] << 22 | (long)(field[2] & 0xFE) << 14 | (long)field[3] << 7 | (long)field[4] >> 1;
            time = (time + ticks) & 0x1_FFFF_FFFF;
            field[0] = (byte)(field[0] & 0xF1 | (int)(time >> 29) & 0x0E);
            field[1] = (byte)(time >> 22);
            field[2] = (byte)((int)(time >> 14) & 0xFE | 1);
            field[3] = (byte)(time >> 7);
            field[4] = (byte)((int)(time << 1) & 0xFE | 1);
        }
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData(TranscodeVideoCodec.Hevc, "mp4")]
    [InlineData(TranscodeVideoCodec.Av1, "mkv")]
    public async Task HdrKeepsTenBitsAndItsMetadata(TranscodeVideoCodec codec, string container)
    {
        using var directory = new TemporaryDirectory();
        var output = await TranscodeAsync(Fixture("hevc-hdr10.mp4"), Path.Combine(directory.Path, "out." + container),
            Video(codec) with { MaximumHeight = 90 });
        FrameAccurateExportTests.AssertFirstFrameHdr(output, AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084, expectMastering: true);
        Assert.Equal(AVPixelFormat.AV_PIX_FMT_YUV420P10LE, Read(output).PixelFormat);
        var error = await Assert.ThrowsAsync<TranscodeException>(() => TranscodeAsync(Fixture("hevc-hdr10.mp4"),
            Path.Combine(directory.Path, "sdr.mp4"), Video(TranscodeVideoCodec.H264)));
        Assert.Equal(TranscodeError.HdrRequiresTenBit, error.Code);
        Assert.Equal([output], Directory.GetFiles(directory.Path));
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData(AudioOutputCodec.Aac, "mp4", AVCodecID.AV_CODEC_ID_AAC)]
    [InlineData(AudioOutputCodec.Aac, "ts", AVCodecID.AV_CODEC_ID_AAC)]
    [InlineData(AudioOutputCodec.Ac3, "mkv", AVCodecID.AV_CODEC_ID_AC3)]
    [InlineData(AudioOutputCodec.Eac3, "ts", AVCodecID.AV_CODEC_ID_EAC3)]
    [InlineData(AudioOutputCodec.Flac, "mkv", AVCodecID.AV_CODEC_ID_FLAC)]
    [InlineData(AudioOutputCodec.Flac, "mp4", AVCodecID.AV_CODEC_ID_FLAC)]
    public async Task AudioConversionCoversTheSourceAndKeepsCopiedVideo(AudioOutputCodec codec, string container, AVCodecID expected)
    {
        using var directory = new TemporaryDirectory();
        var output = await TranscodeAsync(Fixture("h264.ts"), Path.Combine(directory.Path, "out." + container), null, new(codec));
        Assert.Equal(FrameAccurateExportTests.DecodeNumbers(Fixture("h264.ts")), FrameAccurateExportTests.DecodeNumbers(output));
        var (before, after) = (Read(Fixture("h264.ts")), Read(output));
        Assert.Equal(expected, after.AudioCodec);
        // 编码器的起始延迟不超过两帧；复制的画面与声音起点的关系不变。
        Assert.InRange(after.Audio[0].Time - after.Video[0] - (before.Audio[0].Time - before.Video[0]), -0.05, 0.002);
        Assert.InRange(after.Audio[^1].Time - after.Video[0] - (before.Audio[^1].Time - before.Video[0]), -0.05, 0.05);
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData(500)]
    [InlineData(-500)]
    public async Task DelaysApplyToConvertedTracksFromSeveralSources(int milliseconds)
    {
        using var directory = new TemporaryDirectory();
        var service = new MediaMuxService();
        var pictures = await service.ProbeAsync(Fixture("h264.mp4"));
        var sounds = await service.ProbeAsync(Fixture("joiner-main.mkv"));
        var video = MediaMuxDefaults.WholeFile(pictures).First(track => track.Stream.Type == AVMediaType.AVMEDIA_TYPE_VIDEO);
        var audio = MediaMuxDefaults.WholeFile(sounds).First(track => track.Stream.Type == AVMediaType.AVMEDIA_TYPE_AUDIO);
        var (plain, delayed) = (await ExportAsync("plain.mkv", 0), await ExportAsync("delayed.mkv", milliseconds));
        Assert.Equal(plain.Video.Length, delayed.Video.Length);
        Assert.InRange(delayed.Audio[^1].Time - delayed.Video[^1] - (plain.Audio[^1].Time - plain.Video[^1]) - milliseconds / 1000d, -0.002, 0.002);

        async Task<MediaContent> ExportAsync(string name, int delay)
        {
            var output = Path.Combine(directory.Path, name);
            await service.ExportAsync(new(output, "mkv",
            [
                video with { Transcode = Video(TranscodeVideoCodec.H264) },
                audio with { Transcode = new AudioTranscodeSettings(AudioOutputCodec.Ac3), OffsetMilliseconds = delay }
            ]));
            return Read(output);
        }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task CancellingLeavesNoFiles()
    {
        using var directory = new TemporaryDirectory();
        using var cancellation = new CancellationTokenSource();
        var service = new MediaMuxService();
        var source = await service.ProbeAsync(Fixture("h264.ts"));
        var tracks = MediaMuxDefaults.WholeFile(source).Select(track => track.Stream.Type == AVMediaType.AVMEDIA_TYPE_VIDEO
            ? track with { Transcode = Video(TranscodeVideoCodec.Hevc) } : track).ToArray();
        var output = Path.Combine(directory.Path, "out.mkv");
        var progress = new ImmediateProgress(_ => cancellation.Cancel());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ExportAsync(new(output, "mkv", tracks), progress, cancellation.Token));
        Assert.Empty(Directory.GetFiles(directory.Path));
    }

    [NativeMediaFact("frameaccurate")]
    public async Task RejectsUnsupportedCombinations()
    {
        var service = new MediaMuxService();
        var source = await service.ProbeAsync(Fixture("h264.ts"));
        var tracks = MediaMuxDefaults.WholeFile(source);
        var video = tracks.First(track => track.Stream.Type == AVMediaType.AVMEDIA_TYPE_VIDEO);
        var audio = tracks.First(track => track.Stream.Type == AVMediaType.AVMEDIA_TYPE_AUDIO);
        Check(MediaMuxError.UnsupportedTrack, "ts", video with { Transcode = Video(TranscodeVideoCodec.Av1) });
        Check(MediaMuxError.UnsupportedTrack, "ts", audio with { Transcode = new AudioTranscodeSettings(AudioOutputCodec.Flac) });
        Check(MediaMuxError.UnsupportedTrack, "m2ts", video with { Transcode = Video(TranscodeVideoCodec.H264) });
        Check(MediaMuxError.UnsupportedTrack, "mkv", audio with { Transcode = new AudioTranscodeSettings(AudioOutputCodec.Pcm) });
        Check(MediaMuxError.InvalidRequest, "mkv", audio with { Transcode = Video(TranscodeVideoCodec.H264) });
        Check(MediaMuxError.InvalidRequest, "mkv", video with { Transcode = new AudioTranscodeSettings(AudioOutputCodec.Aac) });

        static void Check(MediaMuxError expected, string container, MediaMuxTrack track) => Assert.Equal(expected,
            Assert.Throws<MediaMuxException>(() => MediaMuxService.Validate(new("output." + container, container, [track]))).Code);
    }

    [NativeMediaTheory(sampleVariable: "TSCUTTER_SMART_HDR_TEST_SAMPLES")]
    [InlineData("hdr-vivid-hevc.mp4", "mp4")]
    [InlineData("hdr10plus.mkv", "ts")]
    public async Task DynamicHdrMetadataStaysWithItsPicture(string name, string container)
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(Environment.GetEnvironmentVariable("TSCUTTER_SMART_HDR_TEST_SAMPLES")!, name);
        await CheckDynamicHdrAsync(path, Path.Combine(directory.Path, "out." + container), Video(TranscodeVideoCodec.Hevc));
    }

    internal static async Task CheckDynamicHdrAsync(string path, string output, VideoTranscodeSettings video)
    {
        await TranscodeAsync(path, output, video with { MaximumHeight = 720 });
        var expected = DynamicMetadata(path);
        var actual = DynamicMetadata(output);
        Assert.NotEmpty(expected);
        var first = expected.Keys.Min();
        // 来源缺少的位置重复前一个画面，其余位置的元数据与来源逐字节相同。
        foreach (var (index, metadata) in expected)
            Assert.Equal(metadata, actual[index - first + actual.Keys.Min()]);
    }

    [NativeMediaFact(sampleVariable: "TSCUTTER_DOVI_TEST_SAMPLE")]
    public Task DolbyVisionProfile5KeepsItsProfile() => CheckDolbyVisionAsync("TSCUTTER_DOVI_TEST_SAMPLE");

    [NativeMediaFact(sampleVariable: "TSCUTTER_DOVI_P81_TEST_SAMPLE")]
    public Task DolbyVisionProfile81KeepsItsProfile() => CheckDolbyVisionAsync("TSCUTTER_DOVI_P81_TEST_SAMPLE");

    [NativeMediaFact(sampleVariable: "TSCUTTER_DOVI_P84_TEST_SAMPLE")]
    public Task DolbyVisionProfile84KeepsItsProfile() => CheckDolbyVisionAsync("TSCUTTER_DOVI_P84_TEST_SAMPLE");

    private static async Task CheckDolbyVisionAsync(string variable)
    {
        var path = Environment.GetEnvironmentVariable(variable)!;
        using var directory = new TemporaryDirectory();
        var output = await TranscodeAsync(path, Path.Combine(directory.Path, "out.mp4"),
            Video(TranscodeVideoCodec.Hevc) with { MaximumHeight = 720 });
        var (before, after) = (DolbyVision(path), DolbyVision(output));
        Assert.Equal((before!.Value.Profile, before.Value.Compatibility), (after!.Value.Profile, after.Value.Compatibility));
        Assert.Equal(ColorDescription(path), ColorDescription(output));
        // 再次缩小仍保留原来的配置。
        var again = DolbyVision(await TranscodeAsync(output, Path.Combine(directory.Path, "again.mp4"),
            Video(TranscodeVideoCodec.Hevc) with { MaximumHeight = 360 }));
        Assert.Equal((before.Value.Profile, before.Value.Compatibility), (again!.Value.Profile, again.Value.Compatibility));
        // 没有兼容基础层的 Profile 5 只能输出为 HEVC，其他配置去掉杜比视界后按 HDR 输出。
        var av1 = TranscodeAsync(path, Path.Combine(directory.Path, "out.mkv"), Video(TranscodeVideoCodec.Av1) with { MaximumHeight = 720 });
        if (before.Value.Compatibility == 0)
            Assert.Equal(TranscodeError.DolbyVisionBaseLayerIncompatible, (await Assert.ThrowsAsync<TranscodeException>(() => av1)).Code);
        else
            Assert.Null(DolbyVision(await av1));
    }

    private sealed class ImmediateProgress(Action<MediaMuxProgress> report) : IProgress<MediaMuxProgress>
    {
        public void Report(MediaMuxProgress value) => report(value);
    }

    internal sealed record MediaContent(double[] Video, (double Time, string Hash)[] Audio, double Rate, AVPixelFormat PixelFormat,
        AVCodecID AudioCodec);

    internal static void AssertConstantRate(MediaContent content, int count)
    {
        Assert.Equal(count, content.Video.Length);
        // 时间按容器的刻度取整，最粗的 MKV 为 1 毫秒。
        for (var index = 0; index < count; index++)
            Assert.InRange(content.Video[index] - content.Video[0] - index / content.Rate, -0.0011, 0.0011);
    }

    internal static unsafe MediaContent Read(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* video = input.GetVideoStream();
        AVStream* audio = null;
        foreach (var stream in input.Streams)
            if (audio == null && stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO)
                audio = stream;
        var times = new List<double>();
        var sounds = new List<(double, string)>();
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* raw = packet;
            if (raw->stream_index == video->index && raw->pts != ffmpeg.AV_NOPTS_VALUE)
                times.Add((double)raw->pts * video->time_base.num / video->time_base.den);
            else if (audio != null && raw->stream_index == audio->index && raw->size > 0)
                sounds.Add(((double)raw->pts * audio->time_base.num / audio->time_base.den,
                    Convert.ToHexString(MD5.HashData(AudioFrame(new ReadOnlySpan<byte>(raw->data, raw->size))))));
        }
        times.Sort();
        return new([.. times], [.. sounds], (double)video->avg_frame_rate.num / video->avg_frame_rate.den,
            (AVPixelFormat)video->codecpar->format, audio == null ? AVCodecID.AV_CODEC_ID_NONE : audio->codecpar->codec_id);
    }

    // TS 中的 AAC 带 ADTS 头，MP4 中没有，比较时去掉。
    private static ReadOnlySpan<byte> AudioFrame(ReadOnlySpan<byte> data) =>
        data.Length > 7 && data[0] == 0xFF && (data[1] & 0xF6) == 0xF0 ? data[((data[1] & 1) != 0 ? 7 : 9)..] : data;

    /// <summary>按画面位置（以帧间隔计）取出每帧的动态 HDR 消息。</summary>
    private static unsafe Dictionary<int, byte[]> DynamicMetadata(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* video = input.GetVideoStream();
        var lengthSize = VideoBitstream.ReadParameterSets(
            new ReadOnlySpan<byte>(video->codecpar->extradata, video->codecpar->extradata_size), true, []);
        var frames = new List<(double Time, byte[] Metadata)>();
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* raw = packet;
            if (raw->stream_index != video->index)
                continue;
            var data = new ReadOnlySpan<byte>(raw->data, raw->size);
            // 随机访问点之前的前导画面解码不了，不参与比较。
            var skipped = false;
            foreach (var range in VideoBitstream.EnumerateNals(data, lengthSize))
                skipped |= VideoBitstream.NalType(data[range], true) is 8 or 9;
            if (skipped)
                continue;
            frames.Add(((double)raw->pts * video->time_base.num / video->time_base.den, HevcDynamicHdrMetadata.Read(data, lengthSize)?.Sei ?? []));
        }
        var rate = (double)video->avg_frame_rate.num / video->avg_frame_rate.den;
        return frames.ToDictionary(frame => (int)Math.Round((frame.Time - frames.Min(item => item.Time)) * rate), frame => frame.Metadata);
    }

    internal static unsafe DolbyVisionRecord? DolbyVision(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* video = input.GetVideoStream();
        return FrameAccurateVideoEncoder.DolbyVisionConfiguration(video->codecpar);
    }

    internal static unsafe (AVColorPrimaries, AVColorTransferCharacteristic, AVColorSpace, AVColorRange) ColorDescription(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* video = input.GetVideoStream();
        var parameters = video->codecpar;
        return (parameters->color_primaries, parameters->color_trc, parameters->color_space, parameters->color_range);
    }

    internal sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("tscutter-transcode-").FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }
}
