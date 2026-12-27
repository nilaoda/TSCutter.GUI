using System.Buffers.Binary;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.CLI;
using TSCutter.Core.Editing;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.FFmpeg.Editing.Joiner;
using TSCutter.FFmpeg.Muxing;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>TS 来源剪辑时补写片段起点的 DVB 字幕，并在接缝处清除上一片段的画面；单段剪出的 TS 仍与来源逐字节相同。</summary>
[Collection("Media file access")]
public sealed class DvbSubtitleLookbackTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("tscutter-dvb-").FullName;

    public void Dispose() => Directory.Delete(directory, true);

    [NativeMediaTheory("subtitles")]
    [InlineData("ts", "ts", false)]
    [InlineData("ts", "ts", true)]
    [InlineData("ts", "mkv", false)]
    [InlineData("ts", "mkv", true)]
    [InlineData("m2ts", "m2ts", false)]
    [InlineData("m2ts", "m2ts", true)]
    public async Task ClipsShowTheSubtitleOfTheirFirstPicture(string sourceKind, string container, bool smart)
    {
        // 来源中显示字幕的时间（秒）：1.5～3.5、4.5～5.5、5.5～7.5。第二段开始时没有字幕，清除上一段留下的画面。
        var source = CreateSource(sourceKind, 0.5);
        var output = await CutAsync(source, container, smart, "2:2.9", "4:4.9", "6:6.9");
        // 关键帧剪辑的每一段还包含终点的关键帧画面（0.1 秒）。
        Assert.Equal(smart ? ["0.0 #0", "1.0 clear", "1.5 #2", "2.0 #4"] : ["0.0 #0", "1.1 clear", "1.6 #2", "2.2 #4"],
            Subtitles(output, source));

        // 删除 3～6 秒：两侧都有字幕。
        output = await CutAsync(source, container, smart, "--remove", "3:6");
        Assert.Equal(["1.5 #0", "3.0 #4", "4.5 #5"], Subtitles(output, source));
    }

    [NativeMediaTheory("subtitles")]
    [InlineData("ts", false)]
    [InlineData("ts", true)]
    [InlineData("mkv", false)]
    [InlineData("mkv", true)]
    public async Task SubtitlesSentBeforeTheyAreShownFollowTheirDisplayTime(string container, bool smart)
    {
        // 字幕提前 1.2 秒发出：显示时间为 2.2～4.2、5.2～6.2、6.2～。
        var source = CreateSource("ts", 1.2);
        // 起点之前发出、之后才显示的字幕保留；终点之前发出、之后才显示的不写出。
        var output = await CutAsync(source, container, smart, "2:2.9", "6:6.9");
        Assert.Equal(smart ? ["0.2 #0", "1.0 #2", "1.2 #3", "1.2 #4"] : ["0.2 #0", "1.1 #2", "1.3 #3", "1.3 #4"],
            Subtitles(output, source));
        output = await CutAsync(source, container, smart, "0:1.9", "3:3.9");
        Assert.Equal([smart ? "2.0 #0" : "1.1 #0"], Subtitles(output, source));
    }

    [NativeMediaFact("subtitles")]
    public async Task SingleClipsKeepTheSourceBytesInTsAndRestoreTheSubtitleInMkv()
    {
        var source = CreateSource("ts", 0);
        var output = await CutAsync(source, "ts", false, "2:4.1");
        var bytes = await File.ReadAllBytesAsync(output);
        Assert.NotEqual(-1, (await File.ReadAllBytesAsync(source)).AsSpan().IndexOf(bytes));

        output = await CutAsync(source, "mkv", false, "2:4.1");
        Assert.Equal(["0.0 #0", "1.0 #1"], Subtitles(output, source));
    }

    /// <summary>MKV 拼接与剪辑共用同一套流程，文件之间的接缝同样处理。</summary>
    [NativeMediaTheory("subtitles")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MatroskaJoinsRestoreAndClearSubtitlesBetweenFiles(bool smart)
    {
        var broadcast = CreateSource("ts", 0.5);
        var source = Path.Combine(directory, "source.mkv");
        var service = new MediaMuxService();
        await service.ExportAsync(new MediaMuxRequest(source, "mkv", MediaMuxDefaults.WholeFile(await service.ProbeAsync(broadcast), [])));
        var second = Path.Combine(directory, "second.mkv");
        File.Copy(source, second);
        var frames = FrameAccurateExportTests.Decode(source, out _).OrderBy(frame => frame.Pts).ToList();
        using var index = MediaClipIndex.Open(source);
        JoinerEntry Entry(string path, int first, int last) => new(path,
            [new(new(index.Seconds(frames[first].Pts), frames[first].Pts, -1), new KeptBoundary(index.Seconds(frames[last].Pts), frames[last].Pts, -1))]);
        var output = Path.Combine(directory, "joined.mkv");
        // 第二段开始时没有字幕，第三段开始时有。
        await JoinerExportService.ExportAsync(output, [Entry(source, 20, 29), Entry(second, 40, 49), Entry(source, 60, 69)],
            smart ? JoinerPrecision.FrameAccurate : JoinerPrecision.KeyFrame, allowTranscode: true);
        Assert.Equal(["0.0 #0", "1.0 clear", "1.5 #2", "2.0 #4"], Subtitles(output, broadcast));
    }

    /// <summary>补写字幕后，片段内原有的传输错误标志与连续计数跳号保持不变。</summary>
    [NativeMediaTheory("subtitles")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransportErrorsInTheClipsAreKept(bool smart)
    {
        var source = CreateSource("ts", 0);
        var data = await File.ReadAllBytesAsync(source);
        // 第 6 秒的关键帧之后丢掉一个包，再让一个包带有错误标志。
        var packets = data.Chunk(TsPacket.Size).ToList();
        var key = 43428 / TsPacket.Size;
        var lost = packets.FindIndex(key + 1, packet => Pid(packet) == 0x100);
        packets.RemoveAt(lost);
        var damaged = packets.FindIndex(lost + 3, packet => Pid(packet) == 0x100);
        packets[damaged][1] |= 0x80;
        await File.WriteAllBytesAsync(source, packets.SelectMany(packet => packet).ToArray());

        var output = await CutAsync(source, "ts", smart, "2:2.9", "6:7.9");
        var written = (await File.ReadAllBytesAsync(output)).Chunk(TsPacket.Size).ToList();
        Assert.Single(written, packet => (packet[1] & 0x80) != 0);
        foreach (var (pid, expected) in new[] { (0x100, 1), (0x101, 0) })
        {
            var last = -1;
            var jumps = 0;
            foreach (var packet in written.Where(packet => Pid(packet) == pid && (packet[3] & 0x10) != 0))
            {
                if (last >= 0 && (last + 1 & 15) != (packet[3] & 15))
                    jumps++;
                last = packet[3] & 15;
            }
            Assert.Equal(expected, jumps);
        }
    }

    [Fact]
    public void SeamsNeverRepeatThePageVersionOfThePreviousClip()
    {
        var shown = State(3, visible: true);
        // 同一个版本号的页面会被解码器忽略：先用别的版本号清除，再写出页面。
        var start = shown.CreateStart(1, State(3, visible: true));
        Assert.Equal([11, 3], Versions(start));
        Assert.Equal([3], Versions(shown.CreateStart(1, State(2, visible: true))));
        // 没有字幕：只在上一片段仍有画面，或来源的下一个版本号会重复时才写。
        var hidden = State(5, visible: false);
        Assert.Equal([5], Versions(hidden.CreateStart(1, State(3, visible: true))));
        Assert.Equal([13], Versions(hidden.CreateStart(1, State(5, visible: true))));
        Assert.Equal([5], Versions(hidden.CreateStart(1, State(6, visible: false))));
        Assert.Empty(hidden.CreateStart(1, State(3, visible: false)));
        Assert.Empty(hidden.CreateStart(1));
        // 多个页面合起来放不进一个 PES 时，写出能放下的页面。
        var large = new DvbSubtitleState();
        foreach (byte id in new byte[] { 1, 2, 3 })
        {
            byte[] objects = [0x0F, 0x13, 0, id, 0x75, 0x30, .. new byte[30_000]];
            large.Read([0x0F, 0x10, 0, id, 0, 8, 10, 0x0B, 0, 0, 0, 0, 0, 0, .. objects, 0x0F, 0x80, 0, id, 0, 0], 0);
        }
        Assert.Equal([0, 0], Versions(large.CreateStart(1)));
        Assert.NotEmpty(TsSubtitlePes.CreateDvb(large.CreateStart(1), 0));
        // 页面超时后不再显示。
        Assert.Empty(shown.CreateStart(30));
        Assert.Equal([11], Versions(new DvbSubtitleState().CreateStart(1, State(3, visible: true))));
        var expired = State(3, visible: true);
        expired.Finish(30);
        Assert.Empty(hidden.CreateStart(1, expired));
    }

    private static DvbSubtitleState State(int version, bool visible)
    {
        var state = new DvbSubtitleState();
        byte[] page = [10, (byte)(version << 4 | 2 << 2 | 3), .. visible ? new byte[] { 0, 0, 0, 0, 0, 0 } : []];
        state.Read([0x0F, 0x10, 0, 1, 0, (byte)page.Length, .. page, 0x0F, 0x80, 0, 1, 0, 0], 0);
        return state;
    }

    private static List<int> Versions(byte[] data)
    {
        var result = new List<int>();
        for (var offset = 0; offset < data.Length; offset += 6 + BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset + 4)))
            if (data[offset + 1] == 0x10)
                result.Add(data[offset + 7] >> 4);
        return result;
    }

    private static int Pid(byte[] packet) => (packet[1] & 0x1F) << 8 | packet[2];

    /// <summary>复制素材并把字幕的显示时间推后 <paramref name="delay"/> 秒；M2TS 在每个包前加上到达时间。</summary>
    private string CreateSource(string kind, double delay)
    {
        var data = File.ReadAllBytes(Path.Combine(NativeTestEnvironment.FixtureDirectory("subtitles"), "bitmap.ts"));
        using var output = new MemoryStream();
        for (var offset = 0; offset < data.Length; offset += TsPacket.Size)
        {
            var packet = data.AsSpan(offset, TsPacket.Size);
            if (delay > 0 && Pid(packet.ToArray()) == 0x101 && TsTimestampFieldCodec.TryLocatePesTimestamps(packet, out var pts, out _))
                TsTimestampFieldCodec.WritePesTimestamp(packet.Slice(pts, 5),
                    TsTimestampFieldCodec.ReadPesTimestamp(packet.Slice(pts, 5)) + (long)(delay * 90_000), preserveFirstMarkerBit: false);
            if (kind == "m2ts")
            {
                Span<byte> arrival = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(arrival, (uint)(offset * 4_000L & 0x3FFFFFFF));
                output.Write(arrival);
            }
            output.Write(packet);
        }
        var path = Path.Combine(directory, "source." + kind);
        File.WriteAllBytes(path, output.ToArray());
        return path;
    }

    private async Task<string> CutAsync(string source, string container, bool smart, params string[] ranges)
    {
        var output = Path.Combine(directory, "output." + container);
        List<string> args = ["cut", source, "-o", output, "--overwrite", "--format", "json"];
        foreach (var range in ranges)
            args.AddRange(range.StartsWith("--", StringComparison.Ordinal) ? [range] : ["--range", range]);
        if (smart)
            args.Add("--frame-accurate");
        Assert.Equal(0, await CommandLine.RunAsync([.. args], CancellationToken.None));
        return output;
    }

    /// <summary>成品中的字幕：相对首个画面的时间（秒），以及它是来源中的第几条；补写的清除记为 clear。</summary>
    private static List<string> Subtitles(string path, string source)
    {
        var expected = Read(source).Select(item => WithoutTimeout(item.Data)).ToList();
        return Read(path).Select(item =>
        {
            var index = expected.FindIndex(data => data.AsSpan().SequenceEqual(WithoutTimeout(item.Data)));
            return FormattableString.Invariant($"{item.Time:0.0} {(index < 0 ? "clear" : "#" + index)}");
        }).ToList();
    }

    private static byte[] WithoutTimeout(byte[] data)
    {
        var copy = data.ToArray();
        for (var offset = 0; offset + 6 < copy.Length && copy[offset] == 0x0F; offset += 6 + BinaryPrimitives.ReadUInt16BigEndian(copy.AsSpan(offset + 4)))
            if (copy[offset + 1] == 0x10)
                copy[offset + 6] = 0;
        return copy;
    }

    private static unsafe List<(double Time, byte[] Data)> Read(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        var video = input.GetVideoStream().Index;
        var first = double.MaxValue;
        var result = new List<(double, byte[])>();
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* raw = packet;
            if (raw->pts == FF.AV_NOPTS_VALUE)
                continue;
            AVStream* stream = input.Streams[raw->stream_index];
            var time = raw->pts * (double)stream->time_base.num / stream->time_base.den;
            if (raw->stream_index == video)
                first = Math.Min(first, time);
            else if (stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_SUBTITLE)
                result.Add((time, new ReadOnlySpan<byte>(raw->data, raw->size).ToArray()));
        }
        return result.Select(item => (item.Item1 - first, item.Item2)).ToList();
    }
}
