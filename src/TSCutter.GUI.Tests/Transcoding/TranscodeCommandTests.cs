using System.Diagnostics;
using System.Text.Json;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.CLI;
using TSCutter.Core.Editing;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.FFmpeg.Media;
using TSCutter.FFmpeg.Transcoding;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Tests.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;

namespace TSCutter.GUI.Tests.Transcoding;

/// <summary>
/// 命令行 transcode 的成品检查：素材每帧顶部带帧序号，按解码出的序号核对内容；命令行以独立进程运行，结果与桌面端用同样设置转码的相同。
/// </summary>
[Collection("Media file access")]
public sealed class TranscodeCommandTests : IDisposable
{
    private static readonly string[] Fast = ["--codec", "h264", "--encoder", "software", "--quality", "higher"];
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"tscutter-transcode-{Guid.NewGuid():N}");

    public TranscodeCommandTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // 临时目录清理失败不覆盖测试结论。
        }
    }

    private static string Fixture(string name) => Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name);

    private string Output(string name) => Path.Combine(_directory, name);

    private static int[] Frames(params (int First, int Last)[] runs) =>
        [.. runs.SelectMany(run => Enumerable.Range(run.First, run.Last - run.First + 1))];

    // 29.97 帧/秒，帧 i 的显示时间为 i × 1001/30000 秒；区间都不在关键帧上，第二组的区间重叠且顺序颠倒。
    public static TheoryData<string, string, string[], int[]> Selections => new()
    {
        { "h264.ts", "mkv", [], Frames((0, 359)) },
        { "h264.ts", "mp4", ["--range", "2.5:4.5", "--range", "7.2:9.3"], Frames((75, 134), (216, 278)) },
        { "h264.mp4", "ts", ["--range", "7.2:9.3", "--range", "2.5:4.5", "--range", "4:5.005"], Frames((75, 150), (216, 278)) },
        { "h264.mkv", "mkv", ["--range", "2.5:4.5", "--range", "7.2:", "--remove"], Frames((0, 74), (135, 215)) },
        { "h264.ts", "mkv", ["--range", "11:"], Frames((330, 359)) }
    };

    [NativeMediaTheory("frameaccurate")]
    [MemberData(nameof(Selections))]
    public async Task RangesAreExactToTheFrame(string name, string container, string[] ranges, int[] expected)
    {
        var output = Output("out." + container);
        var result = await RunAsync(0, ["transcode", Fixture(name), "-o", output, .. ranges, .. Fast]);
        Assert.Equal(expected, FrameAccurateExportTests.DecodeNumbers(output));
        var report = JsonSerializer.Deserialize<JsonElement>(result.Output);
        Assert.Equal(container, report.GetProperty("container").GetString());
        Assert.Equal("software", report.GetProperty("encoder").GetString());
        Assert.Equal(output, report.GetProperty("output").GetString());
        Assert.Equal([output], Directory.GetFileSystemEntries(_directory));
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData(ClipListMode.Keep)]
    [InlineData(ClipListMode.Remove)]
    public async Task ClipPointFilesAreExactToTheFrameWhateverTheirPrecision(ClipListMode mode)
    {
        var source = Fixture("h264.ts");
        var points = Output("clips.tscutpoints");
        using (var index = ClipCutPlanning.OpenIndex(source, null, null, null, CancellationToken.None))
        {
            ProjectClip Clip(int first, int last)
            {
                ClipFrame At(int number) => index.FrameAtOrAfter(index.OriginPts + number * 3003L)!.Value;
                return new ProjectClip
                {
                    StartPts = At(first).Pts, StartTime = index.Seconds(At(first).Pts), StartPosition = At(first).Position,
                    EndPts = At(last).Pts, EndTime = index.Seconds(At(last).Pts), EndPosition = At(last).Position, EndFramePosition = At(last).Position
                };
            }

            await ClipPointService.SaveAsync(points, new ClipPointFile
            {
                Source = CutterProjectFile.Snapshot(source, [0, new FileInfo(source).Length]),
                PreviewSelection = new PreviewStreamSelection(index.VideoIndex, index.VideoPid, null),
                Duration = index.Duration, FirstFramePts = index.OriginPts, TimeBaseNumerator = index.TimeBase.num,
                TimeBaseDenominator = index.TimeBase.den, CutMode = ClipCutMode.KeyFrame, ClipMode = mode,
                Clips = [Clip(200, 260), Clip(40, 100), Clip(90, 120)]
            });
        }

        var output = Output("out.mkv");
        await RunAsync(0, ["transcode", source, "-o", output, "--points", points, .. Fast]);
        Assert.Equal(mode == ClipListMode.Keep ? Frames((40, 120), (200, 260)) : Frames((0, 39), (120, 199), (260, 359)),
            FrameAccurateExportTests.DecodeNumbers(output));
    }

    [NativeMediaFact("frameaccurate")]
    public async Task TheOutputMatchesTheDesktopTranscoder()
    {
        var source = Fixture("h264.ts");
        var service = new MediaMuxService();
        var media = await service.ProbeAsync(source);
        var settings = new TranscodeTaskSettings
        {
            Container = "mp4", VideoCodec = TranscodeVideoCodec.H264, Encoder = TranscodeVideoEncoder.Software, BitrateKbps = 700,
            TwoPass = true, Speed = TranscodeSpeed.Fast, MaximumHeight = 480, AudioCodec = AudioOutputCodec.Aac, AudioBitrateKbps = 96
        };
        var desktop = Output("desktop.mp4");
        await service.ExportAsync(TranscodePlan.CreateRequest(media,
            media.Streams.Where(stream => TranscodePlan.IsIncludedByDefault(media, stream)).Select(stream => stream.Index), settings, desktop));

        var output = Output("cli.mp4");
        await RunAsync(0, "transcode", source, "-o", output, "--codec", "h264", "--encoder", "software", "--bitrate", "700", "--two-pass",
            "--speed", "fast", "--height", "480", "--audio", "aac,96");
        Assert.Equal(await File.ReadAllBytesAsync(desktop), await File.ReadAllBytesAsync(output));
    }

    [NativeMediaFact("frameaccurate")]
    public async Task TracksLanguagesAndAudioDelayApply()
    {
        var source = Fixture("h264.mp4");
        var output = Output("out.mkv");
        await RunAsync(0, ["transcode", source, "-o", output, "--track", "0", "--track", "1", "--track-language", "1=jpn",
            "--audio-delay-ms", "500", "--range", "2:4", .. Fast]);
        using var context = FormatContext.OpenInputUrl(output);
        context.LoadStreamInfo();
        Assert.Equal([AVMediaType.AVMEDIA_TYPE_VIDEO, AVMediaType.AVMEDIA_TYPE_AUDIO], context.Streams.Select(stream => stream.Codecpar!.CodecType));
        var media = await new MediaMuxService().ProbeAsync(output);
        Assert.Equal("jpn", media.Streams[1].Language);
        // 片段开头的空档用起点之前的声音补上，因此按内容核对：同一个包推后 500 毫秒。
        var undelayed = Output("undelayed.mkv");
        await RunAsync(0, ["transcode", source, "-o", undelayed, "--range", "2:4", .. Fast]);
        var expected = AudioTimes(undelayed);
        var shifts = AudioTimes(output).Where(entry => expected.ContainsKey(entry.Key)).Select(entry => entry.Value - expected[entry.Key]).ToArray();
        Assert.True(shifts.Length > 50);
        Assert.All(shifts, shift => Assert.InRange(shift, 0.498, 0.502));

        var error = (await RunAsync(1, ["transcode", source, "-o", Output("bad.mkv"), "--track", "1"])).Error;
        Assert.Contains("must include the video", error);
        error = (await RunAsync(1, ["transcode", source, "-o", Output("bad.mkv"), "--track", "0", "--track", "9"])).Error;
        Assert.Contains("Track 9 does not exist", error);
        error = (await RunAsync(1, ["transcode", source, "-o", Output("bad.mkv"), "--track", "0", "--track-language", "1=jpn"])).Error;
        Assert.Contains("--track-language sets track 1", error);
        Assert.False(File.Exists(Output("bad.mkv")));
    }

    [NativeMediaFact("frameaccurate")]
    public async Task UnusableRequestsWriteNothing()
    {
        var output = Output("out.mp4");
        Assert.Contains("HDR video cannot be saved as H.264",
            (await RunAsync(3, "transcode", Fixture("hevc-hdr10.mp4"), "-o", output, "--codec", "h264")).Error);
        Assert.Contains("begins after the end",
            (await RunAsync(3, "transcode", Fixture("h264.ts"), "-o", output, "--range", "60:70")).Error);
        Assert.Contains("Nothing is left",
            (await RunAsync(3, "transcode", Fixture("h264.ts"), "-o", output, "--range", "0:", "--remove")).Error);
        Assert.Contains("TS cannot hold AV1",
            (await RunAsync(1, "transcode", Fixture("h264.ts"), "-o", Output("out.ts"), "--codec", "av1")).Error);
        Assert.Contains("Use one of: mp4, mkv, ts",
            (await RunAsync(1, "transcode", Fixture("h264.ts"), "-o", Output("out.webm"))).Error);
        await RunAsync(0, "remux", "-i", Fixture("h264.ts"), "-o", Output("audio.mka.mkv"), "--track", "1");
        Assert.Contains("no video track", (await RunAsync(3, "transcode", Output("audio.mka.mkv"), "-o", output)).Error);
        Assert.Equal([Output("audio.mka.mkv")], Directory.GetFileSystemEntries(_directory));
    }

    [NativeMediaFact("frameaccurate")]
    public async Task ExistingFilesAreReplacedOnlyWhenAsked()
    {
        var output = Output("out.mkv");
        await File.WriteAllTextAsync(output, "keep");
        string[] args = ["transcode", Fixture("h264.ts"), "-o", output, "--range", "1:2", .. Fast];
        await RunAsync(2, args);
        Assert.Equal("keep", await File.ReadAllTextAsync(output));
        await RunAsync(0, [.. args, "--overwrite"]);
        Assert.Equal(Frames((30, 59)), FrameAccurateExportTests.DecodeNumbers(output));
        Assert.Contains("must be a different file", (await RunAsync(2, "transcode", output, "-o", output, "--overwrite")).Error);
        Assert.Equal([output], Directory.GetFileSystemEntries(_directory));
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingLeavesNoFiles(bool twoPass)
    {
        using var cancellation = new CancellationTokenSource();
        string[] options = twoPass ? ["--bitrate", "800", "--two-pass"] : [];
        var transcoding = CommandLine.RunAsync(["transcode", Fixture("h264.ts"), "-o", Output("out.mkv"), "--encoder", "software", "--speed", "slowest",
            "--progress", "never", "--ffmpeg-root", NativeTestEnvironment.RuntimeDirectory!, .. options], cancellation.Token);
        var timer = Stopwatch.StartNew();
        while (!transcoding.IsCompleted && Directory.GetFileSystemEntries(_directory).Length == 0 && timer.Elapsed < TimeSpan.FromSeconds(30))
            await Task.Delay(5);
        await cancellation.CancelAsync();
        Assert.Equal(130, await transcoding);
        Assert.Empty(Directory.GetFileSystemEntries(_directory));
    }

    /// <summary>轨道 1 中内容各不相同的包及其显示时间（秒）。</summary>
    private static unsafe Dictionary<string, double> AudioTimes(string path)
    {
        using var context = FormatContext.OpenInputUrl(path);
        context.LoadStreamInfo();
        var packets = new List<(string Content, double Time)>();
        foreach (var packet in context.ReadPackets())
        {
            AVPacket* raw = packet;
            if (raw->stream_index == 1)
                packets.Add((Convert.ToHexString(new ReadOnlySpan<byte>(raw->data, raw->size)), raw->pts * context.Streams[1].TimeBase.ToDouble()));
        }
        return packets.GroupBy(packet => packet.Content).Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single().Time);
    }

    private static async Task<(string Output, string Error)> RunAsync(int expected, params string[] args)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "tscutter.exe" : "tscutter");
        var info = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, InheritedHandles = []
        };
        foreach (var arg in args.Concat(["--format", "json", "--lang", "en-US"]))
            info.ArgumentList.Add(arg);
        if (NativeTestEnvironment.RuntimeDirectory is { } runtime)
            info.Environment["TSCUTTER_FFMPEG_ROOT"] = runtime;
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(expected == process.ExitCode, $"{process.ExitCode}: {await error}");
        return (await output, await error);
    }
}
