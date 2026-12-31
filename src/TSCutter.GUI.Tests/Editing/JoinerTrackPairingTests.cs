using System.Security.Cryptography;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>用户为拼接条目指定轨道对应关系时的配对与导出。</summary>
public sealed class JoinerTrackPairingTests : IDisposable
{
    private static readonly KeptRange[] WholeFile = [new(new KeptBoundary(0, long.MinValue, -1), null)];
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("tscutter-joiner-tracks-");

    public void Dispose() => _directory.Delete(recursive: true);

    [NativeMediaTheory("remux")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChosenTransportTracksContinueTheFirstFile(bool smart)
    {
        var precision = smart ? JoinerPrecision.FrameAccurate : JoinerPrecision.KeyFrame;
        var source = Fixture("channel-merge.ts");
        var copy = Copy(source, "copy.ts");
        var output = Output("joined.ts");
        // 三条音轨都没有标语言，格式也相同。首个文件只留两条，另一个文件三条都在，且交换顺序选择。
        var first = new JoinerEntry(source, WholeFile, ExcludedStreamPids: [0x103]);
        var other = new JoinerEntry(copy, WholeFile);
        var count = await Assert.ThrowsAsync<InvalidDataException>(() => JoinerExportService.InspectAsync([first, other], precision, "ts"));
        Assert.Equal((JoinerExportError.TrackCount, 1), Failure(count));

        var paired = other with { TrackPairing = new(source, [new(0x101, 0x103), new(0x102, 0x101)]) };
        await JoinerExportService.ExportAsync(output, [first, paired], precision, allowTranscode: false);
        var original = AudioFrames(source, stream => stream.Id);
        var joined = AudioFrames(output, stream => stream.Id);
        Assert.Equal([0x101, 0x102], joined.Keys.Order());
        AssertJoined(joined[0x101], original[0x101], original[0x103]);
        AssertJoined(joined[0x102], original[0x102], original[0x101]);
    }

    [NativeMediaTheory("remux")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChosenTransportTracksMayHaveAnotherLanguage(bool smart)
    {
        var precision = smart ? JoinerPrecision.FrameAccurate : JoinerPrecision.KeyFrame;
        var source = Fixture("channel-merge.ts");
        var service = new MediaMuxService();
        var probe = await service.ProbeAsync(source);
        string[] files = [Output("first.ts"), Output("other.ts")];
        foreach (var (path, language) in files.Zip(["yue", "eng"]))
        {
            await service.ExportAsync(new MediaMuxRequest(path, "ts",
                probe.Streams.Select(stream => new MediaMuxTrack(probe, stream, language, "", 0, false, false)).ToArray()));
        }
        var before = AudioFrames(files[0], stream => stream.Id);
        var after = AudioFrames(files[1], stream => stream.Id);
        var pids = before.Keys.Order().ToArray();
        Assert.Equal(pids, after.Keys.Order());
        var first = new JoinerEntry(files[0], WholeFile);
        var other = new JoinerEntry(files[1], WholeFile);
        var mismatch = await Assert.ThrowsAsync<InvalidDataException>(() => JoinerExportService.InspectAsync([first, other], precision, "ts"));
        Assert.Equal((JoinerExportError.TrackMatch, 1), Failure(mismatch));

        var output = Output("joined.ts");
        var paired = other with { TrackPairing = new(files[0], [new(pids[0], pids[1]), new(pids[1], pids[0]), new(pids[2], pids[2])]) };
        await JoinerExportService.ExportAsync(output, [first, paired], precision, allowTranscode: false);
        var joined = AudioFrames(output, stream => stream.Id);
        AssertJoined(joined[pids[0]], before[pids[0]], after[pids[1]]);
        AssertJoined(joined[pids[1]], before[pids[1]], after[pids[0]]);
        using var result = FormatContext.OpenInputUrl(output);
        result.LoadStreamInfo();
        // 语言沿用首个文件。
        Assert.All(result.Streams.Where(stream => stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO),
            stream => Assert.Equal("yue", stream.Metadata.TryGetValue("language", out var language) ? language : ""));
    }

    [NativeMediaTheory("remux")]
    [InlineData("multi.mp4", "mp4", false)]
    [InlineData("multi.mp4", "mkv", true)]
    [InlineData("multi.mkv", "mkv", false)]
    public async Task ChosenTracksOfOrdinaryFilesUseStreamIndices(string fixture, string container, bool smart)
    {
        var precision = smart ? JoinerPrecision.FrameAccurate : JoinerPrecision.KeyFrame;
        var source = Fixture(fixture);
        var copy = Copy(source, "copy" + Path.GetExtension(fixture));
        var first = new JoinerEntry(source, WholeFile, StreamIndices: [0, 1]);
        var other = new JoinerEntry(copy, WholeFile, StreamIndices: [0, 1, 2]) { TrackPairing = new(source, [new(1, 2)]) };
        var inspection = await JoinerExportService.InspectAsync([first, other], precision, container);
        var output = Output("joined." + container);
        await JoinerExportService.ExportAsync(output, [first, other], precision, inspection.RequiresTranscode);
        var original = AudioFrames(source, stream => stream.Index);
        var joined = Assert.Single(AudioFrames(output, stream => stream.Index)).Value;
        AssertJoined(joined, original[1], original[2]);

        // 首个条目换成别的文件，或所选轨道不完整时，改为自动配对，不沿用原来的选择。
        foreach (var stale in new JoinerTrackPairing[] { new("another" + Path.GetExtension(fixture), [new(1, 2)]), new(source, [new(3, 2)]),
            new(source, [new(1, 9)]), new(source, []) })
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => JoinerExportService.InspectAsync(
                [first, other with { TrackPairing = stale }], precision, container));
            Assert.Equal((JoinerExportError.TrackCount, 1), Failure(error));
        }
        // 音轨不能对应字幕轨。
        var subtitle = other with { StreamIndices = null, TrackPairing = new(source, [new(1, 3)]) };
        await Assert.ThrowsAsync<InvalidDataException>(() => JoinerExportService.InspectAsync([first, subtitle], precision, container));
        // 预检之后改了选择，不能沿用预检结果。
        Assert.True(JoinerExportService.CanReuseInspection(inspection, [first, other], precision, container));
        Assert.False(JoinerExportService.CanReuseInspection(inspection,
            [first, other with { TrackPairing = new(source, [new(1, 1)]) }], precision, container));
    }

    [NativeMediaFact("remux")]
    public async Task OptionsListEveryTrackAndTheKnownMatches()
    {
        var source = Fixture("multi.mp4");
        var copy = Copy(source, "copy.mp4");
        var first = new JoinerEntry(source, WholeFile);
        var options = await JoinerExportService.ReadTrackOptionsAsync(first, new JoinerEntry(copy, WholeFile, StreamIndices: [0, 1]));
        Assert.False(options.Transport);
        Assert.Equal([1, 2, 3], options.Outputs.Select(track => track.Id));
        Assert.Equal([1], options.Sources.Select(track => track.Id));
        Assert.Equal([1, null, null], options.Suggested);

        var chosen = new JoinerEntry(copy, WholeFile) { TrackPairing = new(source, [new(1, 2), new(2, 1), new(3, 3)]) };
        Assert.Equal([2, 1, 3], (await JoinerExportService.ReadTrackOptionsAsync(first, chosen)).Suggested);

        var pairings = await JoinerExportService.ResolvePairingsAsync([first, new(copy, WholeFile), chosen, new(copy, WholeFile, StreamIndices: [0, 1])]);
        Assert.Null(pairings[0]);
        Assert.Equal([new(1, 1), new(2, 2), new(3, 3)], pairings[1]!.Pairs);
        Assert.Equal(chosen.TrackPairing.Pairs, pairings[2]!.Pairs);
        Assert.Null(pairings[3]);
    }

    private static (JoinerExportError, int?) Failure(Exception error)
    {
        var failure = Assert.IsType<JoinerExportFailure>(JoinerExportFailure.From(error));
        return (failure.Code, failure.UnmatchedEntry);
    }

    // 片段首尾可能各去掉几帧；其余各帧先连续来自首个文件的轨道，再连续来自选中的轨道。
    private static void AssertJoined(List<string> joined, List<string> before, List<string> after)
    {
        var seam = joined.FindIndex(frame => !before.Contains(frame));
        Assert.True(seam > 0);
        AssertContinuous(joined[..seam], before);
        AssertContinuous(joined[seam..], after);

        static void AssertContinuous(List<string> frames, List<string> source)
        {
            Assert.InRange(frames.Count, source.Count - 4, source.Count);
            Assert.Equal(source.Skip(source.IndexOf(frames[0])).Take(frames.Count), frames);
        }
    }

    private static Dictionary<int, List<string>> AudioFrames(string path, Func<MediaStream, int> key)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        var keys = input.Streams.Where(stream => stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO)
            .ToDictionary(stream => stream.Index, key);
        var frames = keys.Values.ToDictionary(item => item, _ => new List<string>());
        foreach (var packet in input.ReadPackets())
        {
            if (keys.TryGetValue(packet.StreamIndex, out var track))
                frames[track].Add(Hash(packet));
        }
        return frames;

        static unsafe string Hash(Packet packet)
        {
            AVPacket* raw = packet;
            return Convert.ToHexString(SHA256.HashData(new ReadOnlySpan<byte>(raw->data, raw->size)));
        }
    }

    private static string Fixture(string name) => Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), name);
    private string Output(string name) => Path.Combine(_directory.FullName, name);

    private string Copy(string source, string name)
    {
        var path = Output(name);
        File.Copy(source, path);
        return path;
    }
}
