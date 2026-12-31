using TSCutter.Core.Media;
using Xunit;

namespace TSCutter.CLI.Tests;

/// <summary>
/// 正式命令行语法：单主输入用位置参数，单文件输出只用 -o/--output，concat 的位置参数按顺序都是输入，
/// repair 的辅助源用 --donor，remux 的每个输入都用 -i。给了作业参数却缺少输出、多出的裸路径都在读取任何文件之前报告。
/// </summary>
[Collection(nameof(ConsoleCollection))]
public sealed class CommandSyntaxTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"tscutter-syntax-{Guid.NewGuid():N}");

    public CommandSyntaxTests() => Directory.CreateDirectory(_directory);
    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData("copy-range", "--start-byte", "0", "--end-byte", "188")]
    [InlineData("merge", "--segment", "0:188:0:1")]
    [InlineData("filter", "--keep-pid", "256")]
    [InlineData("edit", "--map-pid", "256=512")]
    [InlineData("edit", "--codec", "256=ac3")]
    [InlineData("edit", "--fix-codecs")]
    [InlineData("cut", "--range", "10:20")]
    [InlineData("transcode", "--range", "10:20")]
    [InlineData("transcode", "--codec", "hevc")]
    public async Task OutputIsOnlyTheOptionAndJobOptionsNeedIt(string command, params string[] options)
    {
        var source = Path.Combine(_directory, "missing.ts");
        var output = Path.Combine(_directory, "existing.ts");
        File.WriteAllText(output, "keep");
        // -o 与 --output 等价：都检查到输入不存在（文件错误），不碰已有的目标。
        var shortForm = await RunAsync(2, [command, source, "-o", output, .. options]);
        Assert.Equal(shortForm, await RunAsync(2, [command, source, "--output", output, .. options]));
        // 旧的位置输出不再接受：多出的裸路径是未知参数。
        Assert.Contains(output, await RunAsync(1, [command, source, output, .. options]));
        // 给了作业参数却没有 -o：执行前按参数错误报告。
        Assert.Contains("needs -o/--output", await RunAsync(1, [command, source, .. options]));
        Assert.Equal("keep", File.ReadAllText(output));
        Assert.Equal([output], Directory.GetFiles(_directory));
    }

    [Theory]
    [InlineData("probe")]
    [InlineData("mediainfo")]
    [InlineData("audio")]
    [InlineData("check")]
    [InlineData("copy-range")]
    [InlineData("merge")]
    [InlineData("extract")]
    [InlineData("filter")]
    [InlineData("edit")]
    [InlineData("timeline")]
    [InlineData("cut")]
    [InlineData("transcode")]
    [InlineData("export")]
    public async Task SingleInputCommandsTakeThePositionalInputOnly(string command)
    {
        var source = Path.Combine(_directory, "missing.ts");
        // 主输入是位置参数：不存在时是文件错误；-i 不是这些命令的选项。
        Assert.Contains("missing.ts", await RunAsync(2, command, source));
        Assert.Contains("-i", await RunAsync(1, command, "-i", source));
        Assert.Contains("<", await RunAsync(1, command));
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Theory]
    [InlineData("Specify at least one edit or output policy")]
    [InlineData("--map-pid specifies input identifier 0x0101 more than once", "--map-pid", "257=513", "--map-pid", "0x101=514")]
    [InlineData("--pmt-pid cannot use reserved PID 0x0011", "--pmt-pid", "1=0x11")]
    [InlineData("Invalid value for --codec", "--codec", "0x101=unknown")]
    [InlineData("--codec specifies input identifier 0x0101 more than once", "--codec", "257=ac3", "--codec", "0x101=aac")]
    [InlineData("Invalid value for --language", "--language", "0x101=english")]
    public async Task InvalidEditOptionsAreRejectedBeforeReadingTheInput(string diagnostic, params string[] options)
    {
        var output = Path.Combine(_directory, "edited.ts");
        var error = await RunAsync(1, ["edit", Path.Combine(_directory, "missing.ts"), "-o", output, .. options]);
        Assert.Contains(diagnostic, error);
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [FFmpegMediaFact]
    public async Task EditDetectsWrongAudioAndHonoursManualOverridesBySourcePid()
    {
        var source = FFmpegMediaFactAttribute.Sample;
        var wrong = Path.Combine(_directory, "wrong.ts");
        var fixedPath = Path.Combine(_directory, "fixed.ts");
        var manual = Path.Combine(_directory, "manual.ts");
        await RunAsync(0, "edit", source, "--codec", "0x101=AC3", "-o", wrong);
        var report = await RunOutputAsync(0, "edit", wrong, "--detect-codecs");
        var audio = report.Report().Rows("codecs").Single(row => row.Number("pid") == 257);
        Assert.Equal("ac3", audio.Text("declared"));
        Assert.Equal("aac", audio.Text("detected"));
        Assert.Equal("mismatch", audio.Text("status"));
        Assert.Null(audio.Text("output_codec"));
        Assert.Single(Directory.GetFiles(_directory));

        await RunAsync(0, "edit", wrong, "--fix-codecs", "-o", fixedPath);
        report = await RunOutputAsync(0, "edit", fixedPath, "--detect-codecs");
        Assert.Equal("match", report.Report().Rows("codecs").Single(row => row.Number("pid") == 257).Text("status"));

        await RunAsync(0, "edit", wrong, "--fix-codecs", "--codec", "257=av3a", "--map-pid", "257=513", "-o", manual);
        report = await RunOutputAsync(0, "edit", manual, "--detect-codecs");
        audio = report.Report().Rows("codecs").Single(row => row.Number("pid") == 513);
        Assert.Equal("av3a", audio.Text("declared"));
        Assert.Equal("aac", audio.Text("detected"));
    }

    [Fact]
    public async Task ConcatListsItsInputsInTheGivenOrder()
    {
        string[] names = ["c.ts", "a.ts", "b.ts"];
        foreach (var (name, index) in names.Select((name, index) => (name, index)))
            File.WriteAllBytes(Path.Combine(_directory, name), new byte[188 * (index + 1)]);
        var report = await RunOutputAsync(0, ["concat", .. names.Select(name => Path.Combine(_directory, name))]);
        var paths = report.Report().Rows("inputs").Select(input => Path.GetFileName(input.Text("path"))).ToArray();
        Assert.Equal(names, paths);
        Assert.Equal(3, report.Report().Rows("inputs").Count());
        Assert.Contains(564, report.Report().Rows("inputs").Select(input => input.Number("size_bytes")));
        Assert.Equal(names.Order(), Directory.GetFiles(_directory).Select(Path.GetFileName).Order());
    }

    [Fact]
    public async Task CopyRangeShowsTheByteRangeOfAnyFile()
    {
        var path = Path.Combine(_directory, "data.bin");
        File.WriteAllBytes(path, new byte[1000]);
        var report = await RunOutputAsync(0, "copy-range", path);
        Assert.Equal(1000, report.Report().Number("size_bytes"));
        Assert.Equal(0, report.Report().Number("first_byte"));
        Assert.Equal(1000, report.Report().Number("end_byte"));
        Assert.Equal(System.Text.Json.JsonValueKind.Null, report.Report().GetProperty("packet_size").ValueKind);
        Assert.Equal([path], Directory.GetFiles(_directory));
    }

    [Theory]
    [InlineData("is not an option. Give each remux input with -i", "remux", "a.mkv", "-o", "out.mkv")]
    [InlineData("is not an option. Give each remux input with -i", "remux", "-i", "a.mkv", "b.mkv")]
    [InlineData("Missing required option --input", "remux", "-o", "out.mkv")]
    [InlineData("Option --output requires a value.", "remux", "-i", "a.mkv", "-o")]
    [InlineData("Option --output requires a value.", "remux", "-i", "a.mkv", "-o", "-o", "out.mkv")]
    [InlineData("Option --output requires a value.", "remux", "-i", "a.mkv", "-o", "--output", "out.mkv")]
    [InlineData("Option --output accepts only one value.", "remux", "-i", "a.mkv", "--output", "out.mkv", "-o", "other.mkv")]
    [InlineData("'2:0' refers to a source that was not given", "remux", "-i", "a.mkv", "--input", "b.mkv", "--track", "2:0")]
    [InlineData("'1' has no source number", "remux", "-i", "a.mkv", "-i", "b.mkv", "--track", "1")]
    [InlineData("Track 1:0 was selected more than once", "remux", "-i", "a.mkv", "-i", "b.mkv", "--track", "1:0", "--track", "1:00")]
    [InlineData("--track-language sets track 1:0, which is not in the mapping", "remux", "-i", "a.mkv", "-i", "b.mkv",
        "--track", "0:0", "--track-language", "1:0=eng")]
    [InlineData("--track-language sets track 1:0, which is not in the mapping", "remux", "-i", "a.mkv", "-i", "b.mkv",
        "--track-language", "1:0=eng")]
    [InlineData("--track-delay-ms is given more than once for track 0:1", "remux", "-i", "a.mkv", "--track-delay-ms", "1=10",
        "--track-delay-ms", "0:1=20")]
    [InlineData("Invalid --track-default '0:1=true'", "remux", "-i", "a.mkv", "--track-default", "0:1=true")]
    [InlineData("Invalid --track-language '0:1=english'", "remux", "-i", "a.mkv", "--track-language", "0:1=english")]
    [InlineData("Invalid --track-delay-ms '0:1=86400001'", "remux", "-i", "a.mkv", "--track-delay-ms", "0:1=86400001")]
    public async Task RemuxSelectionIsCheckedBeforeReadingAnySource(string message, params string[] args)
    {
        var error = await RunAsync(1, args.Select(arg => arg.EndsWith(".mkv", StringComparison.Ordinal)
            ? Path.Combine(_directory, arg) : arg).ToArray());
        Assert.Contains(message, error);
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Theory]
    [InlineData("Use either --quality or --bitrate", "--quality", "higher", "--bitrate", "5000")]
    [InlineData("--two-pass needs --bitrate", "--two-pass")]
    [InlineData("Use either --range or --points", "--range", "1:2", "--points", "a.tscutpoints")]
    [InlineData("--remove only applies to --range", "--remove")]
    [InlineData("Allowed values: h264, hevc, av1", "--codec", "vp9")]
    [InlineData("Allowed values: highest, higher, balanced, smaller, smallest, N", "--quality", "best")]
    [InlineData("take 1 to 51", "--quality", "60")]
    [InlineData("take 1 to 63", "--quality", "64", "--codec", "av1", "--encoder", "software")]
    [InlineData("whole kbps from 100 to 200000", "--bitrate", "99")]
    [InlineData("must be at least 5000 kbps", "--bitrate", "5000", "--max-bitrate", "4000")]
    [InlineData("must be at least 2000 kbps", "--encoder", "nvidia", "--max-bitrate", "1500")]
    [InlineData("--codec with this value cannot be used with --codec av1 and --encoder apple", "--codec", "av1", "--encoder", "apple")]
    [InlineData("--bit-depth with this value cannot be used with --codec h264 and --encoder nvidia", "--codec", "h264", "--encoder", "nvidia", "--bit-depth", "10")]
    [InlineData("--tune with this value cannot be used with --codec av1", "--codec", "av1", "--tune", "film")]
    [InlineData("Invalid --audio 'pcm'", "--audio", "pcm")]
    [InlineData("Invalid --audio 'flac,256'", "--audio", "flac,256")]
    [InlineData("Invalid --audio 'aac,,,eng'", "--audio", "aac,,,eng")]
    [InlineData("Invalid --track '0:1'", "--track", "0:1")]
    [InlineData("Invalid --track-language '1=english'", "--track-language", "1=english")]
    [InlineData("--track-language gives one track several languages: eng, chi", "--track-language", "1=eng", "--track-language", "1=chi")]
    public async Task TranscodeOptionsAreCheckedBeforeReadingTheSource(string message, params string[] options)
    {
        Assert.Contains(message, await RunAsync(1, ["transcode", "missing.ts", "-o", Path.Combine(_directory, "out.mkv"), .. options]));
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Theory]
    [InlineData("copy", null, AudioOutputLayout.Original, null)]
    [InlineData("aac", AudioOutputCodec.Aac, AudioOutputLayout.Original, null)]
    [InlineData("ac3,stereo,192", AudioOutputCodec.Ac3, AudioOutputLayout.Stereo, 192)]
    [InlineData("flac,mono", AudioOutputCodec.Flac, AudioOutputLayout.Mono, null)]
    public void TranscodeAudioIsReadLikeOtherAudioOutputs(string value, AudioOutputCodec? codec, AudioOutputLayout layout, int? bitrate)
    {
        Assert.True(CLICommands.TryParseAudio(value, out var spec));
        Assert.Equal(codec, spec?.Codec);
        Assert.Equal(layout, spec?.Layout ?? AudioOutputLayout.Original);
        Assert.Equal(bitrate, spec?.BitrateKbps);
    }

    [Fact]
    public void TrackSettingsSplitAtTheFirstEqualsSign()
    {
        Assert.True(CLICommands.TryParseTrackSetting("1:2=Title = with equals", TrackProperty.Title, out var track, out var value));
        Assert.Equal(((int?)1, 2), track);
        Assert.Equal("Title = with equals", value);
        Assert.True(CLICommands.TryParseTrackSetting("3=ENG", TrackProperty.Language, out track, out value));
        Assert.Equal(((int?)null, 3), track);
        Assert.Equal("eng", value);
        Assert.True(CLICommands.TryParseTrackSetting("0:1=", TrackProperty.Language, out _, out value));
        Assert.Equal("", value);
        Assert.True(CLICommands.TryParseTrackSetting("0:1=-120.500", TrackProperty.Delay, out _, out value));
        Assert.Equal("-120.5", value);
        Assert.False(CLICommands.TryParseTrackSetting("0:1=1.2345", TrackProperty.Delay, out _, out _));
        Assert.False(CLICommands.TryParseTrackSetting("=eng", TrackProperty.Language, out _, out _));
        Assert.False(CLICommands.TryParseTrackSetting("0:1=maybe", TrackProperty.Forced, out _, out _));
    }

    [FFmpegMediaFact]
    public async Task ShortAndLongOptionsWriteIdenticalBytes()
    {
        var source = FFmpegMediaFactAttribute.Sample;
        var size = new FileInfo(source).Length;
        (string[] Short, string[] Long, string Extension)[] commands =
        [
            (["copy-range", source, "--start-byte", "0", "--end-byte", "1880"], ["copy-range", source, "--start-byte", "0", "--end-byte", "1880"], "ts"),
            (["merge", source, "--segment", $"0:{size}:0:12"], ["merge", source, "--segment", $"0:{size}:0:12"], "ts"),
            (["filter", source, "--program", "1"], ["filter", source, "--program", "1"], "ts"),
            (["cut", source, "--range", "1:3"], ["cut", source, "--range", "1:3"], "ts"),
            (["remux", "-i", source], ["remux", "--input", source], "mp4")
        ];
        foreach (var (shortArgs, longArgs, extension) in commands)
        {
            var first = Path.Combine(_directory, shortArgs[0] + "-short." + extension);
            var second = Path.Combine(_directory, shortArgs[0] + "-long." + extension);
            await RunAsync(0, [.. shortArgs, "-o", first]);
            await RunAsync(0, [.. longArgs, "--output", second]);
            Assert.Equal(File.ReadAllBytes(first), File.ReadAllBytes(second));
        }
        Assert.Empty(Directory.GetFiles(_directory, ".tscutter-*"));
    }

    private static async Task<string> RunAsync(int expected, params string[] args) =>
        (await RunCoreAsync(expected, args)).Error;

    private static async Task<string> RunOutputAsync(int expected, params string[] args) =>
        (await RunCoreAsync(expected, args)).Output;

    private static async Task<(string Output, string Error)> RunCoreAsync(int expected, string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var previous = (Console.Out, Console.Error);
        try
        {
            Console.SetOut(output);
            Console.SetError(error);
            string[] format = args is ["mediainfo", ..] ? [] : ["--format", "json"];
            var code = await CommandLine.RunAsync([.. args, "--lang", "en-US", .. format], CancellationToken.None);
            Assert.True(code == expected, $"exit {code}: {error} {output}");
            return (output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(previous.Out);
            Console.SetError(previous.Error);
        }
    }
}
