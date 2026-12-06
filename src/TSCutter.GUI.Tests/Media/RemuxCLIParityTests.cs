using FFmpeg.AutoGen.Abstractions;
using TSCutter.GUI.ViewModels.Media;
using Xunit;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.GUI.Tests.Media;

/// <summary>命令行 remux 与桌面端混流窗口使用同一混流引擎：相同来源和等价的默认轨道设置下输出逐字节一致，读回的轨道与来源对应。</summary>
[Collection("Media file access")]
public sealed class RemuxCLIParityTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"remux-cli-{Guid.NewGuid():N}");

    public RemuxCLIParityTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [FFmpeg.NativeMediaTheory("frameaccurate")]
    [InlineData("frameaccurate", "h264.ts", "mp4")]
    [InlineData("frameaccurate", "two-programs.ts", "mkv")]
    [InlineData("remux", "multi.mp4", "mp4")]
    [InlineData("remux", "multi.mkv", "mkv")]
    [InlineData("remux", "cover.mp4", "mp4")]
    [InlineData("remux", "animated.mkv", "mkv")]
    public async Task CLIRemuxMatchesTheDesktopMuxTool(string group, string name, string container)
    {
        var source = Path.Combine(FFmpeg.NativeTestEnvironment.FixtureDirectory(group), name);
        if (!File.Exists(source))
            return;
        var service = new MediaMuxService();
        var probe = await service.ProbeAsync(source);
        // 桌面端加入文件时的默认设置：全部选中，每种类型只保留第一个默认标记。
        var rows = new List<MediaMuxTrackItem>();
        foreach (var stream in probe.Streams)
        {
            var row = new MediaMuxTrackItem(probe, stream);
            if (rows.Any(item => item.Stream.Type == stream.Type && item.IsDefault))
                row.IsDefault = false;
            rows.Add(row);
        }
        var desktop = Path.Combine(_directory, "desktop." + container);
        await service.ExportAsync(new MediaMuxRequest(desktop, container, rows.Select(row => row.Snapshot()).ToArray()));

        var cli = Path.Combine(_directory, "cli." + container);
        Assert.Equal(0, await RunCLIAsync(["remux", "-i", source, "-o", cli]));
        // Matroska 每次写入随机的 SegmentUID，逐包比较；MP4 输出是确定的，逐字节比较。
        if (container == "mp4")
            Assert.Equal(await File.ReadAllBytesAsync(desktop), await File.ReadAllBytesAsync(cli));
        Assert.Equal(PacketDigest(desktop), PacketDigest(cli));
        Assert.Empty(Directory.GetFiles(_directory, ".tscutter-*"));

        // 读回输出：两份输出的轨道元数据相同；轨道数、类型、编码（文字字幕可转换）、语言与来源对应，
        // 每条轨道都有数据包、时间戳递增且时长不变。
        var expected = ReadTracks(source);
        var actual = ReadTracks(cli);
        Assert.Equal(ReadTracks(desktop), actual);
        Assert.Equal(expected.Count, actual.Count);
        for (var index = 0; index < expected.Count; index++)
        {
            Assert.Equal(expected[index].Type, actual[index].Type);
            if (expected[index].Type != AVMediaType.AVMEDIA_TYPE_SUBTITLE)
                Assert.Equal(expected[index].Codec, actual[index].Codec);
            Assert.Equal(Language(expected[index].Language), Language(actual[index].Language));
            if (expected[index].Packets > 0 && !expected[index].Cover)
            {
                Assert.True(actual[index].Packets > 0, $"track {index} has no packets");
                Assert.True(actual[index].Monotonic, $"track {index} timestamps go backwards");
                // 音视频时长按秒比较：重封装不改变它们覆盖的时间范围（转换后的字幕不再包含填补间隙的空样本）。
                if (expected[index].Type is AVMediaType.AVMEDIA_TYPE_VIDEO or AVMediaType.AVMEDIA_TYPE_AUDIO)
                    Assert.InRange(actual[index].DurationSeconds, expected[index].DurationSeconds - 0.1, expected[index].DurationSeconds + 0.1);
            }
        }
    }

    [FFmpeg.NativeMediaFact("frameaccurate")]
    public async Task ArgumentsAndOutputsAreCheckedBeforeAnythingIsWritten()
    {
        var source = Path.Combine(FFmpeg.NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.mp4");
        var output = Path.Combine(_directory, "out.avi");
        Assert.Equal(1, await RunCLIAsync(["remux", "-i", source, "-o", output]));
        Assert.False(File.Exists(output));

        // 来源的 mov_text 字幕不能不经重编码写进 TS：报告轨道并且不创建输出。
        var ts = Path.Combine(_directory, "out.ts");
        Assert.Equal(3, await RunCLIAsync(["remux", "-i", source, "-o", ts]));
        Assert.False(File.Exists(ts));

        var existing = Path.Combine(_directory, "existing.mkv");
        await File.WriteAllTextAsync(existing, "keep");
        Assert.Equal(2, await RunCLIAsync(["remux", "-i", source, "-o", existing]));
        Assert.Equal("keep", await File.ReadAllTextAsync(existing));
        Assert.Empty(Directory.GetFiles(_directory, ".tscutter-*"));
    }

    [FFmpeg.NativeMediaFact("remux")]
    public async Task CLIOptInMatchesDesktopSubtitleConversion()
    {
        // ASS 输出到 MP4 时需要转换为 mov_text。
        var source = Path.Combine(FFmpeg.NativeTestEnvironment.FixtureDirectory("remux"), "animated.mkv");
        var service = new MediaMuxService();
        var probe = await service.ProbeAsync(source);
        var subtitle = probe.Streams.Single(stream => stream.Type == AVMediaType.AVMEDIA_TYPE_SUBTITLE);
        Assert.Contains("mp4", subtitle.Containers);
        Assert.False(subtitle.CanCopyTo("mp4"));
        Assert.True(subtitle.CanCopyTo("mkv"));

        var desktop = Path.Combine(_directory, "desktop.mp4");
        await service.ExportAsync(new MediaMuxRequest(desktop, "mp4", MediaMuxDefaults.WholeFile(probe)));
        Assert.Contains(ReadTracks(desktop), track => track.Codec == AVCodecID.AV_CODEC_ID_MOV_TEXT);

        var copyOnly = Path.Combine(_directory, "copy-only.mp4");
        var error = await Assert.ThrowsAsync<MediaMuxException>(() => service.ExportAsync(
            new MediaMuxRequest(copyOnly, "mp4", MediaMuxDefaults.WholeFile(probe), CopyOnly: true)));
        Assert.Equal(MediaMuxError.UnsupportedTrack, error.Code);
        var cli = Path.Combine(_directory, "cli.mp4");
        Assert.Equal(3, await RunCLIAsync(["remux", "-i", source, "-o", cli]));
        Assert.False(File.Exists(copyOnly));
        Assert.False(File.Exists(cli));
        Assert.Empty(Directory.GetFiles(_directory, ".tscutter-*"));

        Assert.Equal(0, await RunCLIAsync(["remux", "-i", source, "-o", cli, "--convert-subtitles"]));
        Assert.Equal(await File.ReadAllBytesAsync(desktop), await File.ReadAllBytesAsync(cli));

        var mkv = Path.Combine(_directory, "cli.mkv");
        Assert.Equal(0, await RunCLIAsync(["remux", "-i", source, "-o", mkv, "--convert-subtitles"]));
        Assert.Contains(ReadTracks(mkv), track => track.Codec == AVCodecID.AV_CODEC_ID_ASS);
        Assert.Empty(Directory.GetFiles(_directory, ".tscutter-*"));
    }

    [FFmpeg.NativeMediaFact("frameaccurate")]
    public async Task CancellationRemovesOnlyTheTemporaryOutput()
    {
        var source = Path.Combine(FFmpeg.NativeTestEnvironment.FixtureDirectory("frameaccurate"), "mpeg2-422-hl.ts");
        var service = new MediaMuxService(NoOverwriteMediaFileAccess.Instance);
        var probe = await service.ProbeAsync(source);
        var output = Path.Combine(_directory, "cancelled.mkv");
        using var cancellation = new CancellationTokenSource();
        // 第一次进度在写完容器头、开始复制数据包之前报告，此时临时文件已经创建。
        var progress = new SynchronousProgress(_ => cancellation.Cancel());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ExportAsync(new MediaMuxRequest(output, "mkv", MediaMuxDefaults.WholeFile(probe)), progress, cancellation.Token));
        Assert.False(File.Exists(output));
        Assert.Empty(Directory.GetFiles(_directory));
    }

    private sealed class SynchronousProgress(Action<MediaMuxProgress> report) : IProgress<MediaMuxProgress>
    {
        public void Report(MediaMuxProgress value) => report(value);
    }

    private sealed record TrackSummary(AVMediaType Type, AVCodecID Codec, string Language, string Title, bool Cover,
        int Packets, bool Monotonic, double DurationSeconds);

    private static unsafe List<TrackSummary> ReadTracks(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        var tracks = new List<TrackSummary>();
        var counts = new int[input.Streams.Count];
        var monotonic = Enumerable.Repeat(true, input.Streams.Count).ToArray();
        var lastDts = Enumerable.Repeat(long.MinValue, input.Streams.Count).ToArray();
        var first = Enumerable.Repeat(long.MaxValue, input.Streams.Count).ToArray();
        var last = Enumerable.Repeat(long.MinValue, input.Streams.Count).ToArray();
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* raw = packet;
            var index = packet.StreamIndex;
            counts[index]++;
            if (raw->dts != FF.AV_NOPTS_VALUE)
            {
                if (raw->dts < lastDts[index])
                    monotonic[index] = false;
                lastDts[index] = raw->dts;
            }
            if (raw->pts != FF.AV_NOPTS_VALUE)
            {
                first[index] = Math.Min(first[index], raw->pts);
                last[index] = Math.Max(last[index], raw->pts + raw->duration);
            }
        }
        foreach (var stream in input.Streams)
        {
            AVStream* raw = stream;
            stream.Metadata.TryGetValue("language", out var language);
            stream.Metadata.TryGetValue("title", out var title);
            var timeBase = raw->time_base;
            var duration = first[stream.Index] == long.MaxValue ? 0
                : (last[stream.Index] - first[stream.Index]) * timeBase.num / (double)timeBase.den;
            tracks.Add(new TrackSummary(raw->codecpar->codec_type, raw->codecpar->codec_id, language ?? "", title ?? "",
                stream.IsAttachedPicture, counts[stream.Index], monotonic[stream.Index], duration));
        }
        // 来源中混流不复制的轨道类型（数据流等）不参与比较。
        return tracks.Where(track => track.Type is AVMediaType.AVMEDIA_TYPE_VIDEO or AVMediaType.AVMEDIA_TYPE_AUDIO or
            AVMediaType.AVMEDIA_TYPE_SUBTITLE or AVMediaType.AVMEDIA_TYPE_ATTACHMENT).ToList();
    }

    // MP4 把未设置的语言写成 und。
    private static string Language(string value) => MediaMuxDefaults.NormalizeLanguage(value) is "und" ? "" : MediaMuxDefaults.NormalizeLanguage(value);

    /// <summary>每条轨道的编码参数和每个数据包的流序号、时间戳、标志与内容摘要。</summary>
    private static unsafe List<string> PacketDigest(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        var digest = new List<string>();
        foreach (var stream in input.Streams)
        {
            AVStream* raw = stream;
            var extradata = raw->codecpar->extradata == null ? "" : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                new ReadOnlySpan<byte>(raw->codecpar->extradata, raw->codecpar->extradata_size)));
            digest.Add($"stream {stream.Index} {raw->codecpar->codec_id} {raw->time_base.num}/{raw->time_base.den} {raw->disposition} {extradata}");
        }
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* raw = packet;
            var data = raw->data == null ? "" : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                new ReadOnlySpan<byte>(raw->data, raw->size)));
            digest.Add($"{raw->stream_index} {raw->pts} {raw->dts} {raw->duration} {raw->flags} {data}");
        }
        return digest;
    }

    private static Task<int> RunCLIAsync(string[] args) =>
        TSCutter.CLI.CommandLine.RunAsync([.. args, "--format", "json", "--lang", "en-US"], CancellationToken.None);
}
