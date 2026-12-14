using System.Security.Cryptography;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

public sealed class FrameAccurateJoinedExportTests
{
    [NativeMediaTheory("frameaccurate")]
    [InlineData("mp4")]
    [InlineData("mkv")]
    public async Task JoinsExactFramesAcrossDifferentInputTimeBases(string container)
    {
        var mp4 = Fixture("h264.mp4");
        var mkv = Fixture("h264.mkv");
        var mp4Frames = FrameAccurateExportTests.Decode(mp4, out _);
        var mkvFrames = FrameAccurateExportTests.Decode(mkv, out _);
        Assert.NotEqual(mp4Frames[0].Pts, mkvFrames[0].Pts);
        Assert.NotEqual(mp4Frames[1].Pts - mp4Frames[0].Pts, mkvFrames[1].Pts - mkvFrames[0].Pts);
        var output = Temporary(container);
        try
        {
            var service = new FrameAccurateExportService();
            var progress = new List<FrameAccurateExportProgress>();
            await service.ExportAsync(new FrameAccurateExportRequest(output,
            [
                new(mp4, mp4Frames[40].Pts, mp4Frames[200].Pts, Settings(container), EndExclusive: true),
                new(mkv, mkvFrames[313].Pts, null, Settings(container)),
                new(mp4, mp4Frames[5].Pts, mp4Frames[10].Pts, Settings(container))
            ]), new SynchronousProgress(progress.Add));

            var frames = FrameAccurateExportTests.Decode(output, out var errors);
            Assert.Equal(0, errors);
            var expected = mp4Frames.Skip(40).Take(160).Concat(mkvFrames.Skip(313)).Concat(mp4Frames.Skip(5).Take(6));
            Assert.Equal(expected.Select(frame => frame.Number), frames.Select(frame => frame.Number));
            Assert.All(frames.Zip(frames.Skip(1)), pair => Assert.True(pair.First.Pts < pair.Second.Pts));
            Assert.Equal(3, service.Reports.Count);
            Assert.All(service.Reports.Take(2), report =>
            {
                Assert.True(report.CopiedPackets > 0);
                Assert.True(report.EncodedFrames > 0);
            });
            Assert.Equal(100, progress[^1].Percent);
            Assert.Equal(3, progress[^1].SegmentCount);
            Assert.Equal(progress[^1].TotalSeconds, progress[^1].Plan.Sum(part => part.Duration), 6);
        }
        finally { File.Delete(output); }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task MapsReorderedInputTracksAndCopiesOnlyCompleteAudioPackets()
    {
        var input = Fixture("h264.mp4");
        var reordered = Temporary("mp4");
        var output = Temporary("mp4");
        try
        {
            await new RemuxExportService().ExportAsync(new RemuxExportRequest(reordered,
            [new(input, 0, null, new RemuxExportSettings { Container = "mp4", ReferenceVideoIndex = 0, StreamIndices = [1, 0] })]));
            var first = FrameAccurateExportTests.Decode(input, out _);
            var second = FrameAccurateExportTests.Decode(reordered, out _);
            var firstSettings = new FrameAccurateExportSettings { Container = "mp4", VideoIndex = 0, StreamIndices = [0, 1] };
            var secondSettings = new FrameAccurateExportSettings { Container = "mp4", VideoIndex = 1, StreamIndices = [1, 0] };
            await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(output,
            [new(input, first[40].Pts, first[105].Pts, firstSettings), new(reordered, second[110].Pts, second[176].Pts, secondSettings)]));

            var frames = FrameAccurateExportTests.Decode(output, out var errors);
            Assert.Equal(0, errors);
            var expected = first.Skip(40).Take(66).Concat(second.Skip(110).Take(67));
            Assert.Equal(expected.Select(frame => frame.Number), frames.Select(frame => frame.Number));
            using var result = FormatContext.OpenInputUrl(output);
            result.LoadStreamInfo();
            Assert.Equal(0, result.GetVideoStream().Index);
            Assert.Equal(1, result.GetAudioStream().Index);
            var expectedAudio = CompleteAudio(input, first[40].Pts, first[106].Pts, expectCrossing: true)
                .Concat(CompleteAudio(reordered, second[110].Pts, second[177].Pts, expectCrossing: false));
            Assert.Equal(expectedAudio, ReadAudio(result).Select(packet => packet.Payload));
        }
        finally
        {
            File.Delete(output);
            File.Delete(reordered);
        }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task RepeatedJoinerSourceStillCutsAtCompleteAudioPackets()
    {
        var input = Fixture("h264.mp4");
        var frames = FrameAccurateExportTests.Decode(input, out _);
        var settings = new FrameAccurateExportSettings { Container = "mp4", VideoIndex = 0, StreamIndices = [0, 1] };
        var segment = new FrameAccurateExportSegment(input, frames[40].Pts, frames[105].Pts, settings);
        var output = Temporary("mp4");
        try
        {
            var service = new FrameAccurateExportService();
            var request = new FrameAccurateExportRequest(output, [segment, segment]) { IsOrdinaryJoiner = true };
            Assert.Equal(input, Assert.Single(service.InspectJoinedEncoding(request, default)));
            Assert.False(File.Exists(output));
            await service.ExportAsync(request);
            var expected = CompleteAudio(input, frames[40].Pts, frames[106].Pts, expectCrossing: true);
            using var result = FormatContext.OpenInputUrl(output);
            result.LoadStreamInfo();
            Assert.Equal(expected.Concat(expected), ReadAudio(result).Select(packet => packet.Payload));
        }
        finally { File.Delete(output); }
    }

    private static string[] CompleteAudio(string path, long startPts, long endPts, bool expectCrossing)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        var timeBase = input.GetVideoStream().TimeBase;
        var start = startPts * (double)timeBase.num / timeBase.den;
        var end = endPts * (double)timeBase.num / timeBase.den;
        var packets = ReadAudio(input);
        if (expectCrossing)
            Assert.Contains(packets, packet => packet.Start >= start && packet.Start < end && packet.End > end);
        return packets.Where(packet => packet.Start >= start && packet.End <= end).Select(packet => packet.Payload).ToArray();
    }

    private static unsafe List<(double Start, double End, string Payload)> ReadAudio(FormatContext input)
    {
        var audio = input.GetAudioStream();
        var scale = (double)audio.TimeBase.num / audio.TimeBase.den;
        var result = new List<(double, double, string)>();
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* raw = packet;
            if (raw->stream_index == audio.Index)
                result.Add((raw->pts * scale, (raw->pts + raw->duration) * scale,
                    Convert.ToHexString(SHA256.HashData(new ReadOnlySpan<byte>(raw->data, raw->size)))));
        }
        return result;
    }

    [Fact]
    public void AllowsDistinctInputPathsDifferingOnlyInCaseToUseTheirOwnTrackIndices()
    {
        var upper = Path.Combine(Path.GetTempPath(), "A.mp4");
        var lower = Path.Combine(Path.GetTempPath(), "a.mp4");
        var otherSettings = new FrameAccurateExportSettings { Container = "mp4", VideoIndex = 1, StreamIndices = [1] };
        FrameAccurateExportService.Validate(new FrameAccurateExportRequest(Temporary("mp4"),
            [new(upper, 0, 10, Settings("mp4")), new(lower, 0, 10, otherSettings)]));
    }

    [NativeMediaFact("frameaccurate")]
    public async Task JoinsHevcCopyAndReencodedBoundariesInOneHvc1Track()
    {
        var input = Fixture("hevc-hdr10.mp4");
        var second = Temporary("mp4");
        var output = Temporary("mp4");
        try
        {
            File.Copy(input, second);
            var original = FrameAccurateExportTests.Decode(input, out _);
            var service = new FrameAccurateExportService();
            var request = new FrameAccurateExportRequest(output,
                [new(input, original[0].Pts, null, Settings("mp4")), new(second, original[40].Pts, original[160].Pts, Settings("mp4"))]);
            Assert.Equal(second, Assert.Single(service.InspectJoinedEncoding(request, default)));
            await service.ExportAsync(request);

            var frames = FrameAccurateExportTests.Decode(output, out var errors);
            Assert.Equal(0, errors);
            Assert.Equal(original.Concat(original.Skip(40).Take(121)).Select(frame => frame.Number), frames.Select(frame => frame.Number));
            Assert.Equal(0, service.Reports[0].EncodedFrames);
            Assert.True(service.Reports[1].EncodedFrames > 0);
            Assert.True(service.Reports[1].CopiedPackets > 0);
            using var result = FormatContext.OpenInputUrl(output);
            result.LoadStreamInfo();
            Assert.Equal(0x31637668u, result.GetVideoStream().Codecpar!.CodecTag); // 视频编码标签为 hvc1。
        }
        finally
        {
            File.Delete(output);
            File.Delete(second);
        }
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData("mp4")]
    [InlineData("mkv")]
    public async Task HevcCopiedIdrKeepsPendingPicturesFromThePreviousSource(string container)
    {
        var input = Fixture("hevc-hdr10.mp4");
        var second = Temporary("mp4");
        var output = Temporary(container);
        try
        {
            File.Copy(input, second);
            var original = FrameAccurateExportTests.Decode(input, out _);
            var start = original[0].Pts;
            SetFirstHevcIdrNoOutputFlag(second, start);
            var service = new FrameAccurateExportService();
            await service.ExportAsync(new FrameAccurateExportRequest(output,
            [new(input, start, null, Settings(container)), new(second, start, start, Settings(container))]));

            var frames = FrameAccurateExportTests.Decode(output, out var errors);
            Assert.Equal(0, errors);
            Assert.Equal(original.Append(original[0]).Select(frame => frame.Number), frames.Select(frame => frame.Number));
            Assert.Equal(0, service.Reports[1].EncodedFrames);
            Assert.Equal(1, service.Reports[1].CopiedPackets);
        }
        finally
        {
            File.Delete(output);
            File.Delete(second);
        }
    }

    private static void SetFirstHevcIdrNoOutputFlag(string path, long pts)
    {
        var (position, value) = FirstHevcIdrFlags(path, pts);
        Assert.Equal(0x80, value & 0xC0); // 首个切片段的“禁止输出先前画面”标志原为 0，置 1 不影响防竞争字节。
        using (var file = File.OpenWrite(path))
        {
            file.Position = position;
            file.WriteByte((byte)(value | 0x40));
        }
        Assert.Equal(0xC0, FirstHevcIdrFlags(path, pts).Flags & 0xC0);
    }

    private static unsafe (long Position, byte Flags) FirstHevcIdrFlags(string path, long pts)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* video = input.GetVideoStream();
        var lengthSize = VideoBitstream.ReadParameterSets(new ReadOnlySpan<byte>(video->codecpar->extradata,
            video->codecpar->extradata_size), true, []);
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* raw = packet;
            if (raw->stream_index != video->index || raw->pts != pts)
                continue;
            var bytes = new ReadOnlySpan<byte>(raw->data, raw->size);
            foreach (var range in VideoBitstream.EnumerateNals(bytes, lengthSize))
            {
                var nal = bytes[range];
                if (VideoBitstream.NalType(nal, true) is 19 or 20)
                {
                    Assert.True(raw->pos >= 0);
                    return (raw->pos + range.Start.Value + 2, nal[2]);
                }
            }
        }
        throw new InvalidDataException("Fixture's first frame is not a closed HEVC IDR.");
    }

    [NativeMediaFact("frameaccurate")]
    public async Task RejectsCodecConfigurationMismatchWithoutPublishing()
    {
        var first = Fixture("h264.mp4");
        var other = Fixture("open-gop-flat.mp4");
        var firstPts = FrameAccurateExportTests.Decode(first, out _)[0].Pts;
        var otherPts = FrameAccurateExportTests.Decode(other, out _)[0].Pts;
        var output = Temporary("mp4");
        try
        {
            var exception = await Assert.ThrowsAsync<FrameAccurateExportException>(() =>
                new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(output,
                [new(first, firstPts, firstPts, Settings("mp4")), new(other, otherPts, otherPts, Settings("mp4"))])));
            Assert.Equal(FrameAccurateExportError.IncompatibleStream, exception.Code);
            Assert.Contains(other, exception.Detail);
            Assert.Contains("codec parameters", exception.Detail);
            Assert.False(File.Exists(output));
        }
        finally { File.Delete(output); }
    }

    [NativeMediaFact("remux")]
    public async Task RejectsUnsafeMatroskaTextSubtitleCutsBeforePublishing()
    {
        var first = Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "seek-subtitles.mkv");
        var second = Temporary("mkv");
        var output = Temporary("mkv");
        try
        {
            File.Copy(first, second);
            using var input = FormatContext.OpenInputUrl(first);
            input.LoadStreamInfo();
            var video = input.GetVideoStream();
            var start = input.ReadPackets().Where(packet => packet.StreamIndex == video.Index && packet.Pts > video.StartTime)
                .Select(packet => packet.Pts).First();
            var settings = new FrameAccurateExportSettings { Container = "mkv", VideoIndex = video.Index, StreamIndices = [video.Index, 1] };
            var exception = await Assert.ThrowsAsync<FrameAccurateExportException>(() =>
                new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(output,
                    [new(first, start, start, settings), new(second, start, start, settings)])));
            Assert.Equal(FrameAccurateExportError.UnsupportedTrack, exception.Code);
            Assert.Contains("Matroska text subtitle", exception.Detail);
            Assert.False(File.Exists(output));
        }
        finally
        {
            File.Delete(output);
            File.Delete(second);
        }
    }

    private static FrameAccurateExportSettings Settings(string container) => new()
        { Container = container, VideoIndex = 0, StreamIndices = [0] };

    private static string Fixture(string name) => Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name);

    private static string Temporary(string container) => Path.Combine(Path.GetTempPath(), $"tscutter-joined-{Guid.NewGuid():N}.{container}");

    private sealed class SynchronousProgress(Action<FrameAccurateExportProgress> report) : IProgress<FrameAccurateExportProgress>
    {
        public void Report(FrameAccurateExportProgress value) => report(value);
    }
}
