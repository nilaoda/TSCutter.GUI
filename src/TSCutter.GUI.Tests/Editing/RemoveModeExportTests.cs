using System.Security.Cryptography;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.TransportStream.Processing;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>
/// 删除模式的保留段：止于删除起点之前（终点画面本身不输出），从删除终点（恢复播放的画面）开始。
/// 三条导出路径（TS 按字节合并、MP4 重新封装、智能剪辑）删除第 60–119 帧后，输出画面依次为 0–59 与 120 至结尾。
/// 素材每 30 帧一个关键帧，第 60、120 帧都是关键帧。
/// </summary>
public sealed class RemoveModeExportTests
{
    private static string Fixture(string name) => Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name);

    private static string Temporary(string extension) =>
        Path.Combine(Path.GetTempPath(), $"tscutter-remove-{Guid.NewGuid():N}{extension}");

    private static IEnumerable<int> Expected(int count) => Enumerable.Range(0, 60).Concat(Enumerable.Range(120, count - 120));

    [NativeMediaFact("frameaccurate")]
    public async Task SmartCutKeepsTheFramesAroundTheRemovedRange()
    {
        var source = Fixture("h264.ts");
        var frames = FrameAccurateExportTests.DecodeFrames(source);
        var output = Temporary(".ts");
        try
        {
            var settings = FrameAccurateExportTests.Settings(source);
            await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(output,
            [
                new FrameAccurateExportSegment(source, frames[0], frames[60], settings, EndExclusive: true),
                new FrameAccurateExportSegment(source, frames[120], null, settings)
            ]));
            Assert.Equal(Expected(frames.Count), FrameAccurateExportTests.DecodeNumbers(output));
        }
        finally { File.Delete(output); }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task RemuxStopsBeforeTheRemovalStartKeyFrame()
    {
        var source = Fixture("h264.mp4");
        var frames = FrameAccurateExportTests.DecodeFrames(source);
        var output = Temporary(".mp4");
        try
        {
            double origin;
            AVRational timeBase;
            using (var input = FormatContext.OpenInputUrl(source))
            {
                input.LoadStreamInfo();
                var video = input.GetVideoStream();
                timeBase = video.TimeBase;
                origin = frames[0] * timeBase.num / (double)timeBase.den;
            }
            double Time(int index) => frames[index] * timeBase.num / (double)timeBase.den - origin;
            var settings = new RemuxExportSettings
            {
                Container = "mp4", ReferenceVideoIndex = 0, TimelineOriginSeconds = origin, StreamIndices = [0, 1]
            };
            await new RemuxExportService().ExportAsync(new RemuxExportRequest(output,
            [
                new RemuxExportSegment(source, 0, Time(60), settings, EndExclusive: true),
                new RemuxExportSegment(source, Time(120), null, settings)
            ]));
            Assert.Equal(Expected(frames.Count), FrameAccurateExportTests.DecodeNumbers(output));
        }
        finally { File.Delete(output); }
    }

    /// <summary>
    /// 开放 GOP：删除起点关键帧之前显示的前导画面存放在它之后，随它一起删除。后面的画面与声音提前接上，
    /// 接缝处的画面间隔与别处相同，声音相对画面的位置不变。
    /// </summary>
    [NativeMediaTheory("remux")]
    [InlineData("remux", "open-gop-h264-flat.mkv", "mkv", 48, 96)]
    [InlineData("remux", "open-gop-h264-flat.mkv", "mp4", 48, 96)]
    [InlineData("remux", "open-gop.mp4", "mp4", 50, 100)]
    [InlineData("frameaccurate", "open-gop-flat.mp4", "mp4", 50, 125)]
    public async Task OpenGopPicturesLostBeforeTheRemovalLeaveNoGap(string group, string name, string container, int removed, int resumed)
    {
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory(group), name);
        var frames = RemuxExportServiceTests.DecodeVideoFrames(source);
        var output = Temporary("." + container);
        try
        {
            var sound = Audio(source);
            var settings = new RemuxExportSettings
            {
                Container = container, ReferenceVideoIndex = 0, TimelineOriginSeconds = 0,
                StreamIndices = sound.Count > 0 ? [0, 1] : [0]
            };
            await new RemuxExportService().ExportAsync(new RemuxExportRequest(output,
            [
                new RemuxExportSegment(source, frames[0].Time, frames[removed].Time, settings, EndExclusive: true),
                new RemuxExportSegment(source, frames[resumed].Time, null, settings)
            ]));
            var written = RemuxExportServiceTests.DecodeVideoFrames(output);
            var kept = written.Count - (frames.Count - resumed);
            Assert.InRange(kept, removed - 4, removed - 1);
            Assert.Equal(frames.Take(kept).Concat(frames.Skip(resumed)).Select(frame => frame.Hash), written.Select(frame => frame.Hash));
            var interval = frames[1].Time - frames[0].Time;
            Assert.All(written.Zip(written.Skip(1)), pair => Assert.InRange(pair.Second.Time - pair.First.Time, interval - 0.0015, interval + 0.0015));

            // 声音：前一段不晚于接缝，后一段与恢复播放的画面平移相同的时间。
            var join = written[kept].Time;
            var shift = frames[resumed].Time - join;
            var times = sound.ToLookup(packet => packet.Hash, packet => packet.Time);
            foreach (var (time, hash) in Audio(output))
                Assert.Contains(times[hash], from => Math.Abs(from - (time < join - 0.002 ? frames[0].Time - written[0].Time : shift) - time) < 0.002);
        }
        finally { File.Delete(output); }
    }

    private static List<(double Time, string Hash)> Audio(string path)
    {
        var packets = new List<(double, string)>();
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        foreach (var packet in input.ReadPackets())
            unsafe
            {
                AVPacket* raw = packet;
                var stream = input.Streams[raw->stream_index];
                if (stream.Codecpar!.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO)
                    packets.Add((raw->pts * (double)stream.TimeBase.num / stream.TimeBase.den,
                        Convert.ToHexString(SHA256.HashData(new ReadOnlySpan<byte>(raw->data, raw->size)))));
            }
        return packets;
    }

    [NativeMediaFact("frameaccurate")]
    public async Task TsByteMergeEndsAtTheRemovalStartPacket()
    {
        var source = Fixture("h264.ts");
        var frames = FrameAccurateExportTests.DecodeFrames(source);
        var positions = new Dictionary<long, long>();
        using (var input = FormatContext.OpenInputUrl(source))
        {
            input.LoadStreamInfo();
            var video = input.GetVideoStream();
            foreach (var packet in input.ReadPackets())
                unsafe
                {
                    AVPacket* raw = packet;
                    if (raw->stream_index == video.Index && (raw->flags & 1) != 0)
                        positions[raw->pts] = raw->pos;
                }
        }
        var output = Temporary(".ts");
        try
        {
            await new TsClipMergeService().MergeAsync(new TsClipMergeRequest
            {
                SourcePath = source, OutputPath = output,
                Ranges = [new(0, positions[frames[60]], 0, 2), new(positions[frames[120]], -1, 4, 12)]
            });
            Assert.Equal(Expected(frames.Count), FrameAccurateExportTests.DecodeNumbers(output));
        }
        finally { File.Delete(output); }
    }
}
