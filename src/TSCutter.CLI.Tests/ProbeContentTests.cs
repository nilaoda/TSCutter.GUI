using System.Diagnostics;
using System.Globalization;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Muxing;
using Xunit;

namespace TSCutter.CLI.Tests;

[Collection(nameof(ConsoleCollection))]
public sealed class ProbeContentTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"tscutter-probe-{Guid.NewGuid():N}");

    public ProbeContentTests() => Directory.CreateDirectory(_directory);
    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [FFmpegMediaFact]
    public async Task RenamingMediaDoesNotChangeItsFormatIncludingWithoutNativeLibraries()
    {
        var ts = FFmpegMediaFactAttribute.Sample;
        var samples = Path.GetDirectoryName(Path.GetDirectoryName(ts))!;
        var fec = Path.Combine(_directory, "fec204");
        var bytes = File.ReadAllBytes(ts);
        using (var output = File.Create(fec))
            for (var offset = 0; offset + 188 <= bytes.Length; offset += 188)
            {
                output.Write(bytes, offset, 188);
                output.Write(new byte[16]);
            }
        (string Source, string Name, int Size, string Format)[] cases =
        [
            (ts, "transport.mp4", 188, "MPEG-TS"),
            (ts, "transport", 188, "MPEG-TS"),
            (Path.ChangeExtension(ts, ".m2ts"), "m2ts.mp4", 192, "MPEG-TS"),
            (Path.Combine(samples, "remux", "multi.mkv"), "matroska.ts", 0, "Matroska"),
            (Path.Combine(samples, "remux", "multi.mp4"), "mp4.ts", 0, "MP4 / MOV"),
            (fec, "fec.ts", 204, "")
        ];
        var empty = Directory.CreateDirectory(Path.Combine(_directory, "empty-runtime")).FullName;
        foreach (var (source, name, size, format) in cases)
        {
            var renamed = Path.Combine(_directory, name);
            File.Copy(source, renamed);
            foreach (var available in new[] { false, true })
            {
                var expected = size == 204 ? 3 : size != 0 || available ? 0 : 5;
                var result = await ProcessProbeAsync(renamed, available ? Environment.GetEnvironmentVariable("TSCUTTER_FFMPEG_ROOT")! : empty);
                Assert.True(expected == result.Code, $"{name}, native={available}: {result}");
                if (size != 0)
                {
                    Assert.Equal(size, result.Output.Report().Number("packet_size"));
                    Assert.Equal(size == 192 ? 4 : 0, result.Output.Report().Number("sync_offset"));
                    Assert.Equal(size == 204 ? "unsupported" : "supported", result.Output.Report().Text("support"));
                    Assert.False(result.Output.Report().Flag("scrambled_packets"));
                    if (size == 204)
                        Assert.False(result.Output.Report().Has("tracks"));
                    else if (available)
                        Assert.NotEmpty(result.Output.Report().Rows("tracks"));
                    else
                        Assert.Contains("Track details unavailable", result.Error);
                }
                else
                {
                    if (available)
                    {
                        var report = result.Output.Report();
                        Assert.False(report.Has("packet_size"));
                        Assert.False(report.Has("scrambled_packets"));
                        Assert.Equal(format, report.Text("input_format"));
                        Assert.NotEmpty(report.Rows("tracks"));
                    }
                    else
                    {
                        Assert.Empty(result.Output);
                        Assert.Contains("FFmpeg 9", result.Error);
                    }
                }
            }
        }
    }

    [FFmpegMediaFact]
    public async Task Mp3FallbackUsesContentEvenWithTransportStreamSuffixes()
    {
        var root = Environment.GetEnvironmentVariable("TSCUTTER_FFMPEG_ROOT")!;
        var asset = Path.Combine(AppContext.BaseDirectory, "TestAssets", "probe.mp3");
        string? expected = null;
        foreach (var extension in new[] { ".mp3", ".ts", ".mts", ".m2ts" })
        {
            var path = Path.Combine(_directory, "audio" + extension);
            File.Copy(asset, path);
            var result = await ProcessProbeAsync(path, root);
            Assert.True(result.Code == 0, result.ToString());
            Assert.Equal("MP3", result.Output.Report().Text("input_format"));
            var track = Assert.Single(result.Output.Report().Rows("tracks"));
            Assert.Equal("audio", track.Text("type"));
            Assert.Equal("MP3", track.Text("codec"));
            Assert.True(track.Has("stream_index"));
            Assert.False(result.Output.Report().Has("packet_size"));
            Assert.False(result.Output.Report().Has("sync_offset"));
            Assert.False(result.Output.Report().Has("packet_offset"));
            Assert.False(result.Output.Report().Has("support"));
            Assert.DoesNotContain(result.Output.Report().EnumerateObject(), field => field.Name.StartsWith("scrambled_", StringComparison.Ordinal));
            if (expected is not null)
                Assert.Equal(expected, result.Output);
            expected = result.Output;
        }
        var renamed = Path.Combine(_directory, "audio.ts");
        var empty = Directory.CreateDirectory(Path.Combine(_directory, "empty-runtime")).FullName;
        var missing = await ProcessProbeAsync(renamed, empty);
        Assert.Equal(5, missing.Code);
        Assert.Empty(missing.Output);
        Assert.Contains("FFmpeg 9", missing.Error);
        // --programs 只接受 TS 节目表，不走通用媒体回退。
        var programs = await ProcessProbeAsync(renamed, root, "--programs");
        Assert.Equal(3, programs.Code);
        Assert.Equal("no-sync", programs.Output.Report().Text("support"));
        Assert.False(programs.Output.Report().Has("tracks"));
    }

    [FFmpegMediaFact]
    public async Task UnrecognizedContentDistinguishesMissingRuntimeFromInvalidMedia()
    {
        var root = Environment.GetEnvironmentVariable("TSCUTTER_FFMPEG_ROOT")!;
        var empty = Directory.CreateDirectory(Path.Combine(_directory, "empty-runtime")).FullName;
        foreach (var extension in new[] { ".ts", ".bin" })
        {
            var path = Path.Combine(_directory, "invalid" + extension);
            File.WriteAllText(path, "not a transport stream or media file");
            var invalid = await ProcessProbeAsync(path, root);
            Assert.Equal(3, invalid.Code);
            Assert.Empty(invalid.Output);
            Assert.Contains("The input cannot be read as media:", invalid.Error);
            var missing = await ProcessProbeAsync(path, empty);
            Assert.Equal(5, missing.Code);
            Assert.Empty(missing.Output);
            Assert.Contains("FFmpeg 9", missing.Error);
        }
    }

    [FFmpegMediaFact]
    public async Task MixedScramblingReportsTheOriginalClearIndexWhichRemuxCanCopy()
    {
        FFmpegNativeBootstrapper.Configure(Environment.GetEnvironmentVariable("TSCUTTER_FFMPEG_ROOT"));
        FFmpegNativeBootstrapper.Initialize();
        var original = FFmpegMediaFactAttribute.Sample;
        var service = new MediaMuxService();
        var source = await service.ProbeAsync(original);
        var video = source.Streams.Single(stream => stream.Type == AVMediaType.AVMEDIA_TYPE_VIDEO);
        var audio = source.Streams.Single(stream => stream.Type == AVMediaType.AVMEDIA_TYPE_AUDIO);
        var table = TsMediaInfoProbe.Read(original)!.Programs.Single();
        var data = File.ReadAllBytes(original);
        for (var offset = 0; offset + 188 <= data.Length; offset += 188)
        {
            var packet = data.AsSpan(offset, 188);
            var info = TsPacketParser.Parse(packet);
            // 音频先列在 PMT 中，保证隐藏它以后，视频索引不能重新从 0 开始编号。
            if (info.Pid == table.Value.PmtPid)
                FilterTestPackets.Section(info.Pid, FilterTestPackets.Pmt(table.Key, 0, video.Pid!.Value,
                    (0x0F, audio.Pid!.Value), (0x1B, video.Pid.Value)), info.ContinuityCounter).CopyTo(packet);
            if (info.Pid == audio.Pid && info.HasPayload)
            {
                packet[3] |= 0x80;
                packet[info.PayloadOffset..].Fill(0xA5);
            }
        }
        var mixed = Path.Combine(_directory, "mixed.mp4");
        File.WriteAllBytes(mixed, data);
        var raw = await service.ProbeAsync(mixed);
        var originalVideoIndex = raw.Streams.Single(stream => stream.Type == AVMediaType.AVMEDIA_TYPE_VIDEO).Index;
        Assert.NotEqual(0, originalVideoIndex);
        var summary = await RunAsync(0, "probe", mixed);
        Assert.True(summary.Output.Report().Flag("scrambled_packets"));
        Assert.True(summary.Output.Report().Flag("scrambled_program_streams"));
        var trackReport = Assert.Single(summary.Output.Report().Rows("tracks"));
        var index = (int)trackReport.Number("stream_index");
        Assert.Equal(originalVideoIndex, index);
        Assert.Equal(video.Pid!.Value, trackReport.Number("pid"));
        Assert.NotEqual("audio", trackReport.Text("type"));

        var output = Path.Combine(_directory, "video.mp4");
        await RunAsync(0, "remux", "-i", mixed, "-o", output, "--track", index.ToString(CultureInfo.InvariantCulture));
        var actual = await service.ProbeAsync(output);
        var track = Assert.Single(actual.Streams);
        Assert.Equal(video.Type, track.Type);
        Assert.Equal(video.CodecId, track.CodecId);
        Assert.Empty(Directory.GetFiles(_directory, ".tscutter-*"));

        // 同一录制的所有基本流都加扰时，仍返回轻量信息，不通过 PMT 编码声明编造可选轨道。
        for (var offset = 0; offset + 188 <= data.Length; offset += 188)
        {
            var packet = data.AsSpan(offset, 188);
            var info = TsPacketParser.Parse(packet);
            if (info.Pid == video.Pid && info.HasPayload)
            {
                packet[3] |= 0x80;
                packet[info.PayloadOffset..].Fill(0xA5);
            }
        }
        File.WriteAllBytes(mixed, data);
        var encrypted = await RunAsync(0, "probe", mixed);
        Assert.True(encrypted.Output.Report().Flag("scrambled_program_streams"));
        Assert.False(encrypted.Output.Report().Has("tracks"));
        Assert.NotEmpty(encrypted.Error);
        var programs = await RunAsync(0, "probe", mixed, "--programs");
        Assert.Single(programs.Output.Report().Rows("programs"));
        Assert.True(Assert.Single(programs.Output.Report().Rows("programs")).Has("audio_pids"));
        Assert.False(programs.Output.Report().Has("tracks"));
    }

    private static async Task<(int Code, string Output, string Error)> ProcessProbeAsync(string path, string root, params string[] options)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,
            OperatingSystem.IsWindows() ? "tscutter.exe" : "tscutter"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "probe", path, "--ffmpeg-root", root, "--format", "json", "--lang", "en-US" }.Concat(options))
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        return (process.ExitCode, await output, await error);
    }

    private static async Task<(string Output, string Error)> RunAsync(int expected, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var previous = (Console.Out, Console.Error);
        try
        {
            Console.SetOut(output);
            Console.SetError(error);
            var code = await CommandLine.RunAsync([.. args, "--lang", "en-US", "--format", "json"], CancellationToken.None);
            Assert.True(expected == code, $"exit {code}: {error} {output}");
            return (output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(previous.Out);
            Console.SetError(previous.Error);
        }
    }
}
