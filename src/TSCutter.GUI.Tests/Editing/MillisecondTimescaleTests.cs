using FFmpeg.AutoGen.Abstractions;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Utils.Media;
using Xunit;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>
/// MKV 的时间戳以毫秒取整，23.976、59.94 帧等视频相邻两帧的间隔会差 1 毫秒。写成 MP4 时刻度也是毫秒，
/// 间隔最多差一格，仍被识别为恒定帧率；刻度被放大时会差十几格。
/// </summary>
public sealed class MillisecondTimescaleTests
{
    private static string Fixture(string name) => Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name);

    [NativeMediaTheory("frameaccurate")]
    [InlineData(24000, "mp4")]
    [InlineData(24000, "m4v")]
    [InlineData(60000, "mp4")]
    public async Task KeepsConstantFrameRateOfMatroskaSources(int rate, string container)
    {
        using var directory = new TemporaryDirectory();
        var source = Path.Combine(directory.Path, "source.mkv");
        var times = WriteMatroska(source, new AVRational { num = rate, den = 1001 });
        var output = Path.Combine(directory.Path, $"out.{container}");

        // h264.mp4 每 60 帧一个关键帧。
        await CutAtKeyframesAsync(source, output, container, times[60], times[180]);
        Check(times[60..181]);
        await SmartCutAsync(source, output, container, (times[40], times[200]));
        Check(times[40..201]);
        await SmartCutAsync(source, output, container, (times[40], times[100]), (times[150], times[210]));
        Check(times[40..101], times[150..211]);
        if (container != "mp4")
            return;
        var media = await new MediaMuxService().ProbeAsync(source);
        await new MediaMuxService().ExportAsync(new(output, container, [new(media, media.Streams[0], "eng", "", 0, true, false)]));
        Check(times);
        JoinerEntry[] entries = [Entry(source, times[40], times[100]), Entry(source, times[150], times[210])];
        var inspection = await JoinerExportService.InspectAsync(entries, JoinerPrecision.FrameAccurate, container);
        await JoinerExportService.ExportAsync(output, entries, JoinerPrecision.FrameAccurate, true, approvedInspection: inspection);
        Check(times[40..101], times[150..211]);

        // 各段的画面依次相接，段内的显示时间与来源逐毫秒相同。
        void Check(params long[][] segments)
        {
            var (timeBase, actual) = Times(output);
            Assert.Equal((1, 1000), (timeBase.num, timeBase.den));
            Assert.Equal(segments.Sum(segment => segment.Length), actual.Count);
            Assert.All(actual.Zip(actual.Skip(1)), pair =>
                Assert.InRange(pair.Second - pair.First, 1001 * 1000 / rate, 1001 * 1000 / rate + 1));
            var first = 0;
            foreach (var segment in segments)
            {
                Assert.Equal(segment.Select(time => time - segment[0]), actual.Skip(first).Take(segment.Length).Select(time => time - actual[first]));
                first += segment.Length;
            }
            File.Delete(output);
        }
    }

    /// <summary>时间码轨的刻度与视频轨相同；每帧 1001/24000 秒用毫秒表示时误差过大，时间码会逐渐偏离画面。</summary>
    [NativeMediaFact("frameaccurate")]
    public async Task TimecodeKeepsAFinerTimescale()
    {
        using var directory = new TemporaryDirectory();
        var source = Path.Combine(directory.Path, "source.mkv");
        var times = WriteMatroska(source, new AVRational { num = 24000, den = 1001 }, timecode: "01:00:00:00");
        var output = Path.Combine(directory.Path, "out.mp4");
        await CutAtKeyframesAsync(source, output, "mp4", times[60], times[180]);
        Assert.True(Times(output).TimeBase.den > 1000);
        await SmartCutAsync(source, output, "mp4", (times[40], times[200]));
        Assert.True(Times(output).TimeBase.den > 1000);
    }

    /// <summary>每秒超过 100 帧时毫秒刻度不能得到恒定的间隔，拼接处也可能放不下后一段预滚的 DTS。</summary>
    [NativeMediaFact("frameaccurate")]
    public async Task HighFrameRatesKeepAFinerTimescale()
    {
        using var directory = new TemporaryDirectory();
        var source = Path.Combine(directory.Path, "source.mkv");
        var times = WriteMatroska(source, new AVRational { num = 120000, den = 1001 });
        var output = Path.Combine(directory.Path, "out.mp4");
        await CutAtKeyframesAsync(source, output, "mp4", times[60], times[180]);
        Assert.True(Times(output).TimeBase.den > 1000);
        await SmartCutAsync(source, output, "mp4", (times[40], times[200]));
        Assert.True(Times(output).TimeBase.den > 1000);
    }

    [NativeMediaFact("frameaccurate")]
    public async Task OtherSourcesKeepTheirTimescale()
    {
        using var directory = new TemporaryDirectory();
        var source = Fixture("h264.mp4");
        var output = Path.Combine(directory.Path, "out.mp4");
        var (expected, times) = Times(source);
        await CutAtKeyframesAsync(source, output, "mp4", times[60], times[180]);
        Assert.Equal((expected.num, expected.den), (Times(output).TimeBase.num, Times(output).TimeBase.den));
        await SmartCutAsync(source, output, "mp4", (times[40], times[200]));
        Assert.Equal((expected.num, expected.den), (Times(output).TimeBase.num, Times(output).TimeBase.den));
    }

    private static async Task CutAtKeyframesAsync(string source, string output, string container, long start, long end)
    {
        using var index = MediaClipIndex.Open(source);
        await new RemuxExportService().ExportAsync(new RemuxExportRequest(output, [new RemuxExportSegment(source,
            index.Seconds(start), index.Seconds(end), new RemuxExportSettings { Container = container, ReferenceVideoIndex = 0, StreamIndices = [0] })]));
    }

    private static async Task SmartCutAsync(string source, string output, string container, params (long Start, long End)[] ranges)
    {
        var settings = FrameAccurateExportTests.Settings(source);
        settings.Container = container;
        await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(output,
            ranges.Select(range => new FrameAccurateExportSegment(source, range.Start, range.End, settings.Snapshot())).ToList()));
    }

    private static JoinerEntry Entry(string source, long start, long end)
    {
        using var index = MediaClipIndex.Open(source);
        return new JoinerEntry(source, [new KeptRange(new(index.Seconds(start), start, -1), new KeptBoundary(index.Seconds(end), end, -1))]);
    }

    /// <summary>把 h264.mp4 的视频改成指定帧率写成 MKV，返回各帧的显示时间（毫秒）。</summary>
    private static unsafe long[] WriteMatroska(string target, AVRational rate, string? timecode = null)
    {
        using var input = FormatContext.OpenInputUrl(Fixture("h264.mp4"));
        input.LoadStreamInfo();
        AVStream* video = input.GetVideoStream();
        var frame = MediaTime.Rescale(1, new AVRational { num = video->avg_frame_rate.den, den = video->avg_frame_rate.num }, video->time_base);
        AVFormatContext* output = null;
        FFmpegException.Check(FF.avformat_alloc_output_context2(&output, null, "matroska", target));
        try
        {
            var stream = FF.avformat_new_stream(output, null);
            FFmpegException.Check(FF.avcodec_parameters_copy(stream->codecpar, video->codecpar));
            stream->codecpar->codec_tag = 0;
            stream->avg_frame_rate = rate;
            if (timecode is not null)
                FFmpegException.Check(FF.av_dict_set(&stream->metadata, "timecode", timecode, 0));
            FFmpegException.Check(FF.avio_open2(&output->pb, target, 2, null, null));
            FFmpegException.Check(FF.avformat_write_header(output, null));
            var period = new AVRational { num = rate.den, den = rate.num };
            foreach (var packet in input.ReadPackets())
            {
                AVPacket* raw = packet;
                if (raw->stream_index != video->index)
                    continue;
                raw->pts = MediaTime.Rescale(raw->pts / frame, period, stream->time_base);
                raw->dts = MediaTime.Rescale(raw->dts / frame, period, stream->time_base);
                raw->duration = MediaTime.Rescale(1, period, stream->time_base);
                raw->stream_index = 0;
                raw->pos = -1;
                FFmpegException.Check(FF.av_interleaved_write_frame(output, raw));
            }
            FFmpegException.Check(FF.av_write_trailer(output));
        }
        finally
        {
            FF.avio_closep(&output->pb);
            FF.avformat_free_context(output);
        }
        return [.. Times(target).Pts];
    }

    /// <summary>视频轨的时间基与按显示顺序排列的时间戳。</summary>
    private static unsafe (AVRational TimeBase, List<long> Pts) Times(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* stream = input.GetVideoStream();
        var result = new List<long>();
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* raw = packet;
            if (raw->stream_index == stream->index)
                result.Add(raw->pts);
        }
        result.Sort();
        return (stream->time_base, result);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tscutter-timescale-test-" + Guid.NewGuid().ToString("N"));
        public TemporaryDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, true);
    }
}
