using FFmpeg.AutoGen.Abstractions;
using TSCutter.CLI;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.FFmpeg.Muxing;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>M2TS 剪辑输出 M2TS 时补写片段起点的 PGS 字幕，并在接缝处清除上一片段的画面；片段内的字幕与传输错误保持不变。</summary>
[Collection("Media file access")]
public sealed class PgsSubtitleLookbackTests : IDisposable
{
    private const int PacketSize = TsPacket.Size + 4;
    private const int EventCount = 5;
    private readonly string directory = Directory.CreateTempSubdirectory("tscutter-pgs-").FullName;

    public void Dispose() => Directory.Delete(directory, true);

    // 来源在 1、4、5 秒显示字幕，3、7 秒清除；每秒一个关键帧。
    [NativeMediaTheory("subtitles")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClipsRestoreAndClearSubtitlesAtSeams(bool smart)
    {
        var source = await CreateSourceAsync();
        // 三段依次为：显示第 0 条、没有字幕、显示第 3 条（5 秒的画面沿用之前发出的图形）。
        var sets = Sets(await CutAsync(source, smart, "2:2.5", "3.2:3.5", "6:6.5"));
        // 智能剪辑在片段结束时清除仍在显示的字幕，最后一段也一样。
        Assert.Equal(smart ? [true, false, true, false] : [true, false, true], Seams(sets));
        Assert.All(sets.Zip(sets.Skip(1)), pair => Assert.True(pair.First.Time < pair.Second.Time));

        // 删除 2～6 秒：前一段的字幕换成后一段正在显示的字幕，其余集合与来源相同。
        sets = Sets(await CutAsync(source, smart, "--remove", "2:6"));
        var original = Sets(source);
        Assert.Equal(original[0].Data, sets[0].Data);
        Assert.Equal(original[^1].Data, sets[^1].Data);
        Assert.True(Shown(sets[^2].Data));
        Assert.False(Shown(sets[^1].Data));
    }

    [NativeMediaFact("subtitles")]
    public async Task SingleKeyFrameClipsKeepTheSourceBytes()
    {
        var source = await CreateSourceAsync();
        var bytes = await File.ReadAllBytesAsync(await CutAsync(source, false, "2:4.5"));
        Assert.NotEqual(-1, (await File.ReadAllBytesAsync(source)).AsSpan().IndexOf(bytes));
    }

    [NativeMediaTheory("subtitles")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DamagedSubtitlesAreKeptWithoutStoppingTheExport(bool smart)
    {
        var source = await CreateSourceAsync();
        var data = await File.ReadAllBytesAsync(source);
        var pid = SubtitlePid(data);
        // 4 秒的显示集合（第 2 条）改坏图形段的长度，1 秒的保持完整。
        var starts = Enumerable.Range(0, data.Length / PacketSize).Select(index => index * PacketSize + 4)
            .Where(offset => Pid(data, offset) == pid && (data[offset + 1] & 0x40) != 0).ToList();
        var presentations = starts.Where(offset => data[Payload(data, offset)] == 0x16).ToList();
        Assert.Equal(EventCount, presentations.Count);
        var damaged = starts[starts.IndexOf(presentations[2]) + 1];
        data[Payload(data, damaged) + 1] ^= 0x7F;
        data[damaged + 1] |= 0x80;
        await File.WriteAllBytesAsync(source, data);

        var output = await File.ReadAllBytesAsync(await CutAsync(source, smart, "2:2.5", "3.5:6.5"));
        Assert.Single(Enumerable.Range(0, output.Length / PacketSize), index =>
            Pid(output, index * PacketSize + 4) == pid && (output[index * PacketSize + 5] & 0x80) != 0);
    }

    /// <summary>字幕依次的显示状态，连续相同的只计一次。</summary>
    private static bool[] Seams(List<(double Time, byte[] Data)> sets)
    {
        var result = new List<bool>();
        foreach (var (_, data) in sets)
            if (result.Count == 0 || result[^1] != Shown(data))
                result.Add(Shown(data));
        return [.. result];
    }

    private static bool Shown(byte[] data) => data[3 + 10] > 0;

    private static int Pid(byte[] data, int offset) => (data[offset + 1] & 0x1F) << 8 | data[offset + 2];

    private static int Payload(byte[] data, int offset)
    {
        var pes = offset + ((data[offset + 3] & 0x20) != 0 ? 5 + data[offset + 4] : 4);
        return pes + 9 + data[pes + 8];
    }

    private static int SubtitlePid(byte[] data)
    {
        for (var offset = 4; offset < data.Length; offset += PacketSize)
            if ((data[offset + 1] & 0x40) != 0 && (data[offset + 3] & 0x10) != 0)
            {
                var pes = offset + ((data[offset + 3] & 0x20) != 0 ? 5 + data[offset + 4] : 4);
                if (data.AsSpan(pes, 4).SequenceEqual((ReadOnlySpan<byte>)[0, 0, 1, 0xBD]))
                    return Pid(data, offset);
            }
        throw new InvalidDataException("No PGS subtitle track");
    }

    private async Task<string> CreateSourceAsync()
    {
        var path = Path.Combine(directory, "source.m2ts");
        var service = new MediaMuxService();
        var media = await service.ProbeAsync(Path.Combine(NativeTestEnvironment.FixtureDirectory("subtitles"), "bitmap.mkv"));
        await service.ExportAsync(new(path, "m2ts", media.Streams
            .Where(stream => stream.Type is AVMediaType.AVMEDIA_TYPE_VIDEO or AVMediaType.AVMEDIA_TYPE_SUBTITLE)
            .Select(stream => new MediaMuxTrack(media, stream, "", "", 0, false, false)).ToArray()));
        return path;
    }

    private async Task<string> CutAsync(string source, bool smart, params string[] ranges)
    {
        var output = Path.Combine(directory, "output.m2ts");
        List<string> args = ["cut", source, "-o", output, "--overwrite", "--format", "json"];
        foreach (var range in ranges)
            args.AddRange(range.StartsWith("--", StringComparison.Ordinal) ? [range] : ["--range", range]);
        if (smart)
            args.Add("--frame-accurate");
        Assert.Equal(0, await CommandLine.RunAsync([.. args], CancellationToken.None));
        return output;
    }

    /// <summary>文件中的各个显示集合：相对首个画面的时间（秒）与完整内容。</summary>
    private static unsafe List<(double Time, byte[] Data)> Sets(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        var video = input.GetVideoStream().Index;
        var first = double.MaxValue;
        var result = new List<(double Time, List<byte> Data)>();
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* raw = packet;
            if (raw->pts == FF.AV_NOPTS_VALUE)
                continue;
            AVStream* stream = input.Streams[raw->stream_index];
            var time = raw->pts * (double)stream->time_base.num / stream->time_base.den;
            if (raw->stream_index == video)
                first = Math.Min(first, time);
            else if (stream->codecpar->codec_id == AVCodecID.AV_CODEC_ID_HDMV_PGS_SUBTITLE)
            {
                var data = new ReadOnlySpan<byte>(raw->data, raw->size);
                if (data[0] == 0x16)
                    result.Add((time, []));
                result[^1].Data.AddRange(data);
            }
        }
        return result.Select(item => (item.Time - first, item.Data.ToArray())).ToList();
    }
}
