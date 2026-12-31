using System.Text;
using System.Text.RegularExpressions;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Media;
using TSCutter.FFmpeg.Transcoding;
using TSCutter.GUI.Tests.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;
using static TSCutter.GUI.Tests.Transcoding.MediaMuxTranscodeTests;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.GUI.Tests.Transcoding;

/// <summary>只转码来源中的几段：起止精确到画面，各段首尾相接，声音与字幕对应各自的画面。</summary>
public sealed class MediaMuxRangeTests
{
    private static async Task<MediaMuxResult> TranscodeAsync(string path, string output, IReadOnlyList<MediaMuxRange> ranges,
        AudioTranscodeSettings? audio = null, Func<VideoTranscodeSettings, VideoTranscodeSettings>? configure = null,
        double? sample = null, decimal audioOffset = 0, IProgress<MediaMuxProgress>? progress = null)
    {
        var service = new MediaMuxService();
        var source = await service.ProbeAsync(path);
        var container = Path.GetExtension(output)[1..];
        var video = Video(TranscodeVideoCodec.H264);
        var tracks = MediaMuxDefaults.WholeFile(source).Where(track => track.Stream.Type == AVMediaType.AVMEDIA_TYPE_VIDEO ||
            track.Stream.Containers.Contains(container) || audio is not null).Select(track => track with
        {
            Transcode = track.Stream.Type == AVMediaType.AVMEDIA_TYPE_VIDEO ? configure?.Invoke(video) ?? video
                : track.Stream.Type == AVMediaType.AVMEDIA_TYPE_AUDIO ? audio : null,
            OffsetMilliseconds = track.Stream.Type == AVMediaType.AVMEDIA_TYPE_AUDIO ? audioOffset : 0
        }).ToArray();
        return await service.ExportAsync(new(output, container, tracks) { Ranges = ranges, SampleSeconds = sample }, progress);
    }

    private static unsafe Dictionary<long, long> Positions(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        var video = input.GetVideoStream().Index;
        var positions = new Dictionary<long, long>();
        foreach (var packet in input.ReadPackets())
            if (packet.StreamIndex == video && ((AVPacket*)packet)->pts is var pts && pts != ffmpeg.AV_NOPTS_VALUE)
                positions.TryAdd(pts, ((AVPacket*)packet)->pos);
        return positions;
    }

    private static unsafe double VideoSeconds(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* video = input.GetVideoStream();
        return (double)video->time_base.num / video->time_base.den;
    }

    /// <param name="first">从第几个画面起选择片段：逐行刷新的录像开头还不能完整解码。</param>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts", "mp4")]
    [InlineData("h264.mkv", "mkv")]
    [InlineData("h264.mp4", "ts")]
    [InlineData("h264.m2ts", "mkv")]
    [InlineData("hevc-cra.ts", "mp4")]
    [InlineData("hevc-cra.mkv", "ts")]
    [InlineData("hevc-cra.mp4", "mkv")]
    [InlineData("av1.mkv", "mp4")]
    [InlineData("vp9.mp4", "mkv")]
    [InlineData("mpeg2.ts", "mp4", 2)]
    [InlineData("interlaced.ts", "ts", 2)]
    [InlineData("open-gop.ts", "mp4")]
    [InlineData("open-gop-cavlc.ts", "mkv")]
    [InlineData("open-gop-flat.mp4", "mkv")]
    [InlineData("open-gop-mbaff.ts", "mkv", 2)]
    [InlineData("gradual-refresh.ts", "mp4", 1, 310)]
    [InlineData("gradual-refresh-mbaff.ts", "mkv", 2, 310)]
    [InlineData("wrap.ts", "mp4")]
    [InlineData("coarse-timebase.mov", "mp4")]
    [InlineData("field-pair-pes.ts", "mkv", 2)]
    [InlineData("mpeg2-pulldown.ts", "mkv")]
    public async Task EveryRangeStartsAndEndsOnItsOwnPicture(string name, string container, int fields = 1, int first = 1)
    {
        using var directory = new TemporaryDirectory();
        var pictures = FrameAccurateExportTests.Decode(Fixture(name), out _);
        var positions = Positions(Fixture(name));
        var count = pictures.Count;
        var random = new Random(7);
        for (var round = 0; round < 4; round++)
        {
            var cuts = Enumerable.Range(0, 5).Select(_ => random.Next(first, count - 1)).Order().ToArray();
            MediaMuxRange Range(int start, int? end, bool exclusive) => new(pictures[start].Pts, end is { } last ? pictures[last].Pts : null, exclusive,
                round % 2 == 0 ? -1 : positions.GetValueOrDefault(pictures[start].Pts, -1));
            var ranges = new List<(int Start, int End, MediaMuxRange Range)>();
            ranges.Add((cuts[0], cuts[1] + 1, Range(cuts[0], cuts[1], false)));
            if (cuts[3] > cuts[2])
                ranges.Add((cuts[2], cuts[3], Range(cuts[2], cuts[3], true)));
            ranges.Add(round < 2 ? (cuts[4], count, Range(cuts[4], null, false)) : (first - 1, cuts[4], Range(first - 1, cuts[4], true)));
            var output = Path.Combine(directory.Path, $"{round}.{container}");
            var result = await TranscodeAsync(Fixture(name), output, ranges.Select(range => range.Range).ToArray());
            var expected = ranges.SelectMany(range => pictures[range.Start..range.End]).SelectMany(picture => Enumerable.Repeat(picture.Number, fields)).ToArray();
            Assert.Equal(expected, FrameAccurateExportTests.DecodeNumbers(output));
            var after = Read(output);
            AssertConstantRate(after, expected.Length);
            Assert.Equal(expected.Length / after.Rate, result.EncodedSeconds, 2);
            AssertAudioFollowsPictures(Fixture(name), after, ranges.Select(range => (pictures[range.Start].Pts * VideoSeconds(Fixture(name)),
                (range.End - range.Start) * fields / after.Rate)).ToArray());
        }
    }

    /// <summary>录像中途重新计时，同样的时间出现两次：按记录的位置区分，跨过重新计时处的一段画面与声音保持连续。</summary>
    [NativeMediaFact("frameaccurate")]
    public async Task RangesAreFoundAfterTheClockRestarts()
    {
        using var directory = new TemporaryDirectory();
        var source = Path.Combine(directory.Path, "source.ts");
        var data = await File.ReadAllBytesAsync(Fixture("h264.ts"));
        await File.WriteAllBytesAsync(source, [.. data, .. data]);
        var pictures = FrameAccurateExportTests.Decode(Fixture("h264.ts"), out _);
        var positions = Positions(Fixture("h264.ts"));
        MediaMuxRange Range(int copy, int start, int end) =>
            new(pictures[start].Pts, pictures[end].Pts, false, positions[pictures[start].Pts] + (long)copy * data.Length);
        foreach (var (ranges, expected) in new (MediaMuxRange[], int[])[]
                 {
                     ([Range(1, 50, 90)], [.. Enumerable.Range(50, 41)]),
                     ([Range(1, 140, 170), Range(0, 60, 95)], [.. Enumerable.Range(140, 31), .. Enumerable.Range(60, 36)]),
                     ([Range(0, pictures.Count - 40, 30)], [.. Enumerable.Range(pictures.Count - 40, 40), .. Enumerable.Range(0, 31)])
                 })
        {
            var output = Path.Combine(directory.Path, "out.mkv");
            File.Delete(output);
            await TranscodeAsync(source, output, ranges);
            Assert.Equal(expected, FrameAccurateExportTests.DecodeNumbers(output));
            var after = Read(output);
            AssertConstantRate(after, expected.Length);
            Assert.InRange(after.Audio[^1].Time - after.Video[0], expected.Length / after.Rate - 0.25, expected.Length / after.Rate + 0.04);
        }
    }

    /// <summary>试转取中间的一段，从关键帧附近开始；内容不够长时全部输出，指定了片段时只在片段内取样。</summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts")]
    [InlineData("h264.mkv")]
    [InlineData("hevc-cra.mp4")]
    [InlineData("mpeg2-pulldown.ts")]
    public async Task ATrialUsesTheMiddle(string name)
    {
        using var directory = new TemporaryDirectory();
        var pictures = FrameAccurateExportTests.Decode(Fixture(name), out _);
        var numbers = pictures.Select(picture => picture.Number).ToArray();
        async Task<int[]> Trial(double seconds, params MediaMuxRange[] ranges)
        {
            var output = Path.Combine(directory.Path, "trial.mkv");
            File.Delete(output);
            var result = await TranscodeAsync(Fixture(name), output, ranges, sample: seconds);
            var after = Read(output);
            Assert.Equal(after.Video.Length / after.Rate, result.EncodedSeconds, 2);
            Assert.InRange(result.EncodedSeconds, 0, seconds + 0.05);
            return [.. FrameAccurateExportTests.DecodeNumbers(output)];
        }

        var middle = await Trial(2);
        var first = Array.IndexOf(numbers, middle[0]);
        Assert.Equal(numbers[first..(first + middle.Length)], middle);
        Assert.InRange(first, numbers.Length / 4, numbers.Length * 3 / 4);
        var whole = await Trial(60);
        Assert.Equal(numbers, whole);

        // 最长的一段在 100 之后，取样不越过它的起止。
        MediaMuxRange[] ranges = [new(pictures[20].Pts, pictures[40].Pts), new(pictures[100].Pts, pictures[numbers.Length - 20].Pts, true)];
        var part = await Trial(1, ranges);
        first = Array.IndexOf(numbers, part[0]);
        Assert.Equal(numbers[first..(first + part.Length)], part);
        Assert.InRange(first, 100, numbers.Length - 20 - part.Length);
        int[] all = [.. numbers[20..41], .. numbers[100..(numbers.Length - 20)]];
        Assert.Equal(all, await Trial(30, ranges));
    }

    /// <summary>两遍编码只分析选中的各段，平均码率以实际输出的时长计算。</summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData(TranscodeVideoCodec.H264)]
    [InlineData(TranscodeVideoCodec.Hevc)]
    public async Task TwoPassesAnalyzeTheSelectedRanges(TranscodeVideoCodec codec)
    {
        using var directory = new TemporaryDirectory();
        var pictures = FrameAccurateExportTests.Decode(Fixture("h264.ts"), out _);
        var output = Path.Combine(directory.Path, "out.mp4");
        var progress = new List<MediaMuxProgress>();
        await TranscodeAsync(Fixture("h264.ts"), output, [new(pictures[33].Pts, pictures[120].Pts), new(pictures[150].Pts, pictures[210].Pts)],
            configure: _ => Video(codec) with { BitrateKbps = 600, TwoPass = true }, progress: new ProgressRecorder(progress));
        Assert.Equal([.. Enumerable.Range(33, 88), .. Enumerable.Range(150, 61)], FrameAccurateExportTests.DecodeNumbers(output));
        Assert.Equal([true, false], progress.Select(item => item.IsFirstPass).Distinct());
        Assert.Equal([output], Directory.GetFileSystemEntries(directory.Path));
    }

    private sealed class ProgressRecorder(List<MediaMuxProgress> items) : IProgress<MediaMuxProgress>
    {
        public void Report(MediaMuxProgress value) => items.Add(value);
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts")]
    [InlineData("h264.mp4")]
    public async Task AStartOutsideTheVideoIsReportedBeforeEncoding(string name)
    {
        using var directory = new TemporaryDirectory();
        var pictures = FrameAccurateExportTests.Decode(Fixture(name), out _);
        var error = await Assert.ThrowsAsync<TranscodeException>(() => TranscodeAsync(Fixture(name), Path.Combine(directory.Path, "out.mkv"),
            [new(pictures[10].Pts, pictures[20].Pts), new(pictures[^1].Pts + (long)(5 / VideoSeconds(Fixture(name))), null)]));
        Assert.Equal(TranscodeError.RangeNotFound, error.Code);
        Assert.Empty(Directory.GetFileSystemEntries(directory.Path));
    }

    [NativeMediaFact("frameaccurate")]
    public async Task UnsupportedRangeRequestsAreRejected()
    {
        using var directory = new TemporaryDirectory();
        var service = new MediaMuxService();
        var source = await service.ProbeAsync(Fixture("h264.mp4"));
        var tracks = MediaMuxDefaults.WholeFile(source);
        var transcoded = tracks.Select(track => track with { Transcode = track.Stream.Type == AVMediaType.AVMEDIA_TYPE_VIDEO ? Video(TranscodeVideoCodec.H264) : null }).ToArray();
        MediaMuxRange[] ranges = [new(0, null)];
        var output = Path.Combine(directory.Path, "out.mkv");
        foreach (var request in new MediaMuxRequest[]
                 {
                     // 画面原样复制时不能从任意画面开始。
                     new(output, "mkv", tracks) { Ranges = ranges },
                     new(output, "mkv", transcoded) { Ranges = ranges, Shortest = true },
                     new(output, "mkv", transcoded) { SampleSeconds = 0 },
                     new(output, "mkv", [.. transcoded.Select(track => track with { OffsetMilliseconds = 100 })]) { Ranges = ranges }
                 })
            Assert.Equal(MediaMuxError.InvalidRequest, (await Assert.ThrowsAsync<MediaMuxException>(() => service.ExportAsync(request))).Code);
        Assert.Empty(Directory.GetFileSystemEntries(directory.Path));
    }

    /// <summary>转换的声音按样本裁剪：各段的每个样本都与来源同一时刻的样本相同，接缝处没有多出或缺少。</summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts", 0)]
    [InlineData("h264.mkv", 0)]
    [InlineData("h264.mp4", 0)]
    [InlineData("h264.mp4", 400)]
    [InlineData("h264.ts", -400)]
    [InlineData("h264.ts", -5500)]
    [InlineData("h264.mp4", -5000)]
    [InlineData("mpeg2.ts", 0)]
    public async Task ConvertedAudioIsCutToTheSample(string name, int delay)
    {
        using var directory = new TemporaryDirectory();
        var pictures = FrameAccurateExportTests.Decode(Fixture(name), out _);
        var output = Path.Combine(directory.Path, "out.mkv");
        MediaMuxRange[] ranges = [new(pictures[37].Pts, pictures[90].Pts), new(pictures[121].Pts, pictures[160].Pts, true), new(pictures[20].Pts, pictures[36].Pts)];
        await TranscodeAsync(Fixture(name), output, ranges, new(AudioOutputCodec.Flac), audioOffset: delay);
        var (before, after) = (DecodeAudio(Fixture(name)), DecodeAudio(output));
        var content = Read(output);
        var interval = 1 / content.Rate;
        var position = 0.0;
        foreach (var (first, count) in new[] { (37, 54), (121, 39), (20, 17) })
        {
            var start = pictures[first].Pts * VideoSeconds(Fixture(name)) - delay / 1000d;
            var length = content.Video.Length / 110 * count * interval;
            // 容器的时间按毫秒取整，允许相差几个样本，但一段之内必须始终相同。
            var origin = (int)Math.Round((position + content.Video[0] - after.Start) * after.Rate);
            var source = (int)Math.Round((start - before.Start) * before.Rate);
            var samples = (int)(length * after.Rate);
            var shift = Enumerable.Range(-60, 121).MinBy(shift => Difference(before.Samples, source + shift, after.Samples, origin, samples));
            Assert.True(Difference(before.Samples, source + shift, after.Samples, origin, samples) < 0.002, $"{first}: {shift}");
            position += length;
        }
        // 编码器把最后一帧补足到固定的长度。
        Assert.InRange(after.Samples.Length / (double)after.Rate, position - 0.002, position + 0.1);
    }

    private static double Difference(float[] left, int leftOffset, float[] right, int rightOffset, int count)
    {
        // 首尾各略去几个样本，不受时间取整影响。
        var largest = 0f;
        for (var index = 100; index < count - 100; index++)
            largest = Math.Max(largest, Math.Abs((leftOffset + index is var from && from >= 0 && from < left.Length ? left[from] : 0) - right[rightOffset + index]));
        return largest;
    }

    /// <summary>首个声道的全部样本，以及首个样本的时间。</summary>
    private static unsafe (double Start, int Rate, float[] Samples) DecodeAudio(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* stream = input.GetAudioStream();
        using var decoder = new CodecContext(Codec.FindDecoderById(stream->codecpar->codec_id));
        decoder.FillParameters(new CodecParameters(stream->codecpar));
        decoder.PacketTimeBase = stream->time_base;
        decoder.Open();
        var samples = new List<float>();
        double? start = null;
        using var frame = new Frame();
        foreach (var packet in input.ReadPackets())
        {
            if (packet.StreamIndex != stream->index)
                continue;
            FF.avcodec_send_packet(decoder, packet);
            while (FF.avcodec_receive_frame(decoder, frame) >= 0)
            {
                AVFrame* raw = frame;
                start ??= raw->pts * (double)stream->time_base.num / stream->time_base.den;
                var channels = raw->ch_layout.nb_channels;
                for (var index = 0; index < raw->nb_samples; index++)
                    samples.Add((AVSampleFormat)raw->format switch
                    {
                        AVSampleFormat.AV_SAMPLE_FMT_FLTP => ((float*)raw->data[0])[index],
                        AVSampleFormat.AV_SAMPLE_FMT_S16P => ((short*)raw->data[0])[index] / 32768f,
                        AVSampleFormat.AV_SAMPLE_FMT_S32 => ((int*)raw->data[0])[index * channels] / 2147483648f,
                        AVSampleFormat.AV_SAMPLE_FMT_S16 => ((short*)raw->data[0])[index * channels] / 32768f,
                        var format => throw new NotSupportedException(format.ToString())
                    });
                frame.Unref();
            }
        }
        return (start!.Value, stream->codecpar->sample_rate, [.. samples]);
    }

    /// <summary>段内的字幕与画面一起平移：起点之前开始、仍在显示的字幕从起点显示，段结束时消失。</summary>
    [NativeMediaTheory("subtitles")]
    [InlineData("bitmap.mkv", "mkv")]
    [InlineData("bitmap.ts", "ts")]
    [InlineData("bitmap.ts", "mkv")]
    [InlineData("text.mp4", "mp4")]
    [InlineData("text.mp4", "mkv")]
    [InlineData("animated.mkv", "mkv")]
    [InlineData("windowed.mkv", "mkv")]
    public async Task SubtitlesFollowTheirPictures(string name, string container)
    {
        using var directory = new TemporaryDirectory();
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("subtitles"), name);
        var before = Read(source);
        var timeBase = VideoSeconds(source);
        var output = Path.Combine(directory.Path, "out." + container);
        int Nearest(double seconds) => Array.IndexOf(before.Video, before.Video.MinBy(time => Math.Abs(time - before.Video[0] - seconds)));
        (int First, int End)[] ranges = [(Nearest(1.6), Nearest(4.6)), (Nearest(5.4), Nearest(6.4)), (Nearest(3.2), Nearest(3.8)), (Nearest(2.4), Nearest(5.6))];
        await TranscodeAsync(source, output, ranges.Select(range => new MediaMuxRange(
            (long)Math.Round(before.Video[range.First] / timeBase), (long)Math.Round(before.Video[range.End] / timeBase), true)).ToArray());
        var after = Read(output);
        Assert.Equal(ranges.Sum(range => range.End - range.First), after.Video.Length);
        var (expected, actual) = (ReadSubtitles(source), ReadSubtitles(output));
        Assert.Equal(expected.Length, actual.Length);
        var shown = 0;
        for (var track = 0; track < expected.Length; track++)
        {
            var position = 0;
            foreach (var (first, end) in ranges)
            {
                for (var index = first; index < end; index++)
                {
                    var text = expected[track](before.Video[index] + 0.011);
                    Assert.Equal(text, actual[track](after.Video[position + index - first] + 0.011));
                    shown += text.Length > 0 ? 1 : 0;
                }
                position += end - first;
            }
        }
        Assert.InRange(shown, 10, int.MaxValue);
    }

    /// <summary>各条字幕轨在给定时间显示的内容；图形字幕只区分是否显示。</summary>
    private static unsafe Func<double, string>[] ReadSubtitles(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        var tracks = new List<(AVCodecID Codec, List<(double Start, double End, byte[] Data)> Packets)>();
        var slots = new Dictionary<int, int>();
        foreach (var stream in input.Streams)
            if (stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_SUBTITLE)
            {
                slots[stream.Index] = tracks.Count;
                tracks.Add((((AVStream*)stream)->codecpar->codec_id, []));
            }
        foreach (var packet in input.ReadPackets())
        {
            if (!slots.TryGetValue(packet.StreamIndex, out var slot))
                continue;
            AVPacket* raw = packet;
            var timeBase = ((AVFormatContext*)input)->streams[raw->stream_index]->time_base;
            var start = raw->pts * (double)timeBase.num / timeBase.den;
            tracks[slot].Packets.Add((start, start + raw->duration * (double)timeBase.num / timeBase.den, new ReadOnlySpan<byte>(raw->data, raw->size).ToArray()));
        }
        return tracks.Select(track => (Func<double, string>)(time =>
        {
            var packets = track.Packets.Where(packet => packet.Start <= time).ToArray();
            switch (track.Codec)
            {
                case AVCodecID.AV_CODEC_ID_HDMV_PGS_SUBTITLE:
                    var pgs = new PgsSubtitleState();
                    foreach (var packet in packets)
                        pgs.Read(packet.Data);
                    return pgs.IsVisible ? "PGS" : "";
                case AVCodecID.AV_CODEC_ID_DVB_SUBTITLE:
                    var dvb = new DvbSubtitleState();
                    foreach (var packet in packets)
                        dvb.Read(packet.Data, packet.Start);
                    return dvb.CreateStart(time).Length > 0 ? "DVB" : "";
                default:
                    return string.Join('\n', packets.Where(packet => packet.End > time).Select(packet => Text(track.Codec, packet.Data)).Order(StringComparer.Ordinal));
            }
        })).ToArray();

        // 动画字幕裁剪后标签中的时间会改变，只比较文字。
        static string Text(AVCodecID codec, byte[] data)
        {
            var text = Encoding.UTF8.GetString(codec == AVCodecID.AV_CODEC_ID_MOV_TEXT ? data[2..(2 + (data[0] << 8 | data[1]))] : data);
            if (codec is AVCodecID.AV_CODEC_ID_ASS or AVCodecID.AV_CODEC_ID_SSA)
                text = text.Split(',', 9)[^1];
            return Regex.Replace(text, @"\{[^}]*\}|<[^>]*>", "");
        }
    }

    // 复制的每一帧声音都来自各段之内，并与画面保持来源中的时间关系。
    private static void AssertAudioFollowsPictures(string source, MediaContent after, (double Start, double Length)[] ranges)
    {
        var before = Read(source).Audio.GroupBy(packet => packet.Hash).ToDictionary(group => group.Key, group => group.Select(packet => packet.Time).ToArray());
        if (before.Count == 0)
            return;
        var total = ranges.Sum(range => range.Length);
        foreach (var (time, hash) in after.Audio)
        {
            var seconds = time - after.Video[0];
            var offset = 0.0;
            var errors = new List<double>();
            foreach (var (start, length) in ranges)
            {
                if (seconds > offset - 0.04 && seconds < offset + length + 0.04)
                    errors.AddRange(before[hash].Select(value => Math.Abs(value - start + offset - seconds)));
                offset += length;
            }
            Assert.InRange(errors.Min(), 0, 0.003);
        }
        var steps = after.Audio.Zip(after.Audio.Skip(1), (left, right) => right.Time - left.Time).ToArray();
        Assert.All(steps, step => Assert.InRange(step, 0.0001, 0.05));
        Assert.InRange(after.Audio[0].Time - after.Video[0], -0.001, 0.04);
        Assert.InRange(after.Audio[^1].Time - after.Video[0], total - 0.25, total + 0.04);
    }
}
