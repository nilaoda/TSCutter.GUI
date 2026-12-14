using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Processing;
using Xunit;
using static TSCutter.CLI.Tests.TsEsExtractorServiceTests;
using static TSCutter.CLI.Tests.FilterTestPackets;

namespace TSCutter.CLI.Tests;

[Collection(nameof(ConsoleCollection))]
public sealed class ExtractCommandTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"tscutter-extract-{Guid.NewGuid():N}");
    private static readonly CLIText Text = CLIText.For(CLILanguage.English);
    private string Source => Path.Combine(_directory, "source.ts");
    private string Video => Path.Combine(_directory, "video.h264");
    private string Audio => Path.Combine(_directory, "audio=main track.aac");

    public ExtractCommandTests() => Directory.CreateDirectory(_directory);

    [Theory]
    [InlineData("0x0101=D:\\Exports\\audio=main track.aac", 257, "D:\\Exports\\audio=main track.aac")]
    [InlineData("257=audio.aac", 257, "audio.aac")]
    [InlineData("0X0000= leading = trailing ", 0, " leading = trailing ")]
    public void TrackSplitsOnlyAtTheFirstEquals(string value, int pid, string path)
    {
        Assert.True(CLICommands.TryParseExtractionTrack(value, out var track));
        Assert.Equal(pid, track!.Pid);
        Assert.Equal(path, track.OutputPath);
    }

    [Theory]
    [InlineData("--pid")]
    [InlineData("257")]
    [InlineData("=audio.aac")]
    [InlineData("257= ")]
    [InlineData("8191=audio.aac")]
    [InlineData("0x2000=audio.aac")]
    public async Task InvalidTrackArgumentsWriteNothing(string value)
    {
        string[] options = value == "--pid" ? ["--pid"] : ["--pid", value];
        await RunAsync(ExitCodes.InvalidArguments, ["extract", Source, ..options]);
        AssertOnlyFiles();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NormalEntryExtractsBothTracksWithLeadingOffset(bool m2ts)
    {
        WriteSource(m2ts);
        string? previous = null;
        foreach (var language in new[] { "en-US", "zh-CN", "zh-TW" })
        {
            var report = await RunAsync(ExitCodes.Success, "extract", Source, "--pid", $"0x0100={Video}",
                "--pid", $"257={Audio}", "--lang", language);
            Assert.Equal(new byte[] { 1, 2, 4, 5 }, File.ReadAllBytes(Video));
            Assert.Equal(new byte[] { 3, 6 }, File.ReadAllBytes(Audio));
            var video = report.Output.Report().Rows("tracks").Single(track => track.Number("track") == 0x100);
            Assert.Equal(Video, video.Text("output"));
            Assert.Equal(4, video.Number("bytes_written"));
            Assert.Equal(1, video.Number("duplicate_packets"));
            Assert.Equal(6, report.Output.Report().Number("bytes_written"));
            Assert.Equal(0, report.Output.Report().Number("anomalies"));
            if (previous is not null)
                Assert.Equal(previous, report.Output);
            previous = report.Output;
            File.Delete(Video);
            File.Delete(Audio);
        }
        AssertOnlyFiles("source.ts");
    }

    [Theory]
    [InlineData("duplicate-pid", ExitCodes.InvalidArguments)]
    [InlineData("duplicate-path", ExitCodes.InvalidArguments)]
    [InlineData("source", ExitCodes.FileError)]
    [InlineData("existing", ExitCodes.FileError)]
    [InlineData("directory", ExitCodes.FileError)]
    public async Task BatchValidationPrecedesAnyWriting(string scenario, int expected)
    {
        WriteSource();
        var secondPid = scenario == "duplicate-pid" ? "256" : "257";
        var secondPath = scenario switch
        {
            "duplicate-path" => Path.Combine(_directory, ".", "video.h264"),
            "source" => Source,
            "directory" => _directory,
            _ => Audio
        };
        if (scenario == "existing")
            File.WriteAllText(Audio, "user file");
        var input = File.ReadAllBytes(Source);
        await RunAsync(expected, "extract", Source, "--pid", $"0x0100={Video}", "--pid", $"{secondPid}={secondPath}");
        Assert.Equal(input, File.ReadAllBytes(Source));
        Assert.False(File.Exists(Video));
        if (scenario == "existing")
            Assert.Equal("user file", File.ReadAllText(Audio));
        AssertOnlyFiles(scenario == "existing" ? ["source.ts", Path.GetFileName(Audio)] : ["source.ts"]);
    }

    [Fact]
    public async Task OverwriteReplacesExistingTracksButNeverTheSourceOrAFolder()
    {
        WriteSource();
        var input = File.ReadAllBytes(Source);
        File.WriteAllText(Video, "old video");
        File.WriteAllText(Audio, "old audio");
        var folder = Path.Combine(_directory, "folder");
        Directory.CreateDirectory(folder);

        Assert.Contains("add --overwrite", (await RunAsync(ExitCodes.FileError, "extract", Source,
            "--pid", $"0x0100={Video}", "--pid", $"257={Audio}")).Error);
        Assert.Contains("different file", (await RunAsync(ExitCodes.FileError, "extract", Source,
            "--pid", $"0x0100={Video}", "--pid", $"257={Source}", "--overwrite")).Error);
        Assert.Contains("is a folder", (await RunAsync(ExitCodes.FileError, "extract", Source,
            "--pid", $"0x0100={Video}", "--pid", $"257={folder}", "--overwrite")).Error);
        Assert.Contains("--overwrite only applies to the outputs given with --pid.",
            (await RunAsync(ExitCodes.InvalidArguments, "extract", Source, "--overwrite")).Error);
        Assert.Equal("old video", File.ReadAllText(Video));
        Assert.Equal("old audio", File.ReadAllText(Audio));

        await RunAsync(ExitCodes.Success, "extract", Source, "--pid", $"0x0100={Video}", "--pid", $"257={Audio}", "--overwrite");
        Assert.Equal(new byte[] { 1, 2, 4, 5 }, File.ReadAllBytes(Video));
        Assert.Equal(new byte[] { 3, 6 }, File.ReadAllBytes(Audio));
        Assert.Equal(input, File.ReadAllBytes(Source));
        AssertOnlyFiles("source.ts", "folder", Path.GetFileName(Video), Path.GetFileName(Audio));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEmptyTrackFailsTheWholeBatch(bool headerOnly)
    {
        WriteSource();
        if (headerOnly)
        {
            using var input = File.Open(Source, FileMode.Append);
            input.Write(BuildPacket(258, 0, true, BuildPes([])));
        }
        var result = await RunAsync(ExitCodes.InvalidInput, "extract", Source, "--pid", $"256={Video}",
            "--pid", $"258={Audio}");
        Assert.Contains("0x0102", result.Error);
        Assert.Empty(result.Output);
        Assert.False(File.Exists(Video));
        Assert.False(File.Exists(Audio));
        AssertBatchCleanUp(result.Error, ["source.ts"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailureDuringPublishingRollsBackTheBatch(bool cancel)
    {
        WriteSource();
        using var cancellation = new CancellationTokenSource();
        var published = 0;
        var access = new PublishingAccess((temporary, output) =>
        {
            if (published == 1 && !cancel)
                File.WriteAllText(output, "other process");
            NoOverwriteMediaFileAccess.Instance.PublishOutput(temporary, output, false);
            published++;
            if (cancel)
                cancellation.Cancel();
        });
        Task<int> Extract() => Commands.ExtractAsync(Text, Source,
            [new() { Pid = 256, OutputPath = Video }, new() { Pid = 257, OutputPath = Audio }],
            null, cancellation.Token, access);
        using var errors = new StringWriter();
        var previousError = Console.Error;
        Console.SetError(errors);
        try
        {
            if (cancel)
                Assert.Equal(cancellation.Token,
                    (await Assert.ThrowsAnyAsync<OperationCanceledException>(Extract)).CancellationToken);
            else
                Assert.Equal(ExitCodes.FileError, await Extract());
        }
        finally
        {
            Console.SetError(previousError);
        }
        Assert.Equal(1, published);
        if (!cancel)
            Assert.Equal("other process", File.ReadAllText(Audio));
        else
            Assert.False(File.Exists(Audio));
        if (OperatingSystem.IsWindows())
            Assert.False(File.Exists(Video));
        else if (File.Exists(Video))
            Assert.Equal(new byte[] { 1, 2, 4, 5 }, File.ReadAllBytes(Video));
        AssertBatchCleanUp(errors.ToString(), cancel ? ["source.ts"] : ["source.ts", Path.GetFileName(Audio)], Video);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReplacedPublishedTrackSurvivesBatchFailureOrCancellation(bool cancel)
    {
        WriteSource();
        var moved = Path.Combine(_directory, "moved.h264");
        using var cancellation = new CancellationTokenSource();
        var published = 0;
        var access = new PublishingAccess((temporary, output) =>
        {
            if (published > 0)
                throw new IOException("simulated second publish failure");
            NoOverwriteMediaFileAccess.Instance.PublishOutput(temporary, output, false);
            published++;
            var modified = File.GetLastWriteTimeUtc(output);
            File.Move(output, moved);
            File.WriteAllBytes(output, [9, 8, 7, 6]);
            File.SetLastWriteTimeUtc(output, modified);
            if (cancel)
                cancellation.Cancel();
        });
        using var errors = new StringWriter();
        var previousError = Console.Error;
        Console.SetError(errors);
        try
        {
            Task<int> Extract() => Commands.ExtractAsync(Text, Source,
                [new() { Pid = 256, OutputPath = Video }, new() { Pid = 257, OutputPath = Audio }],
                null, cancellation.Token, access);
            if (cancel)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(Extract);
            else
                Assert.Equal("simulated second publish failure", (await Assert.ThrowsAsync<IOException>(Extract)).Message);
        }
        finally
        {
            Console.SetError(previousError);
        }
        Assert.Equal(1, published);
        Assert.Equal(new byte[] { 9, 8, 7, 6 }, File.ReadAllBytes(Video));
        Assert.Equal(new byte[] { 1, 2, 4, 5 }, File.ReadAllBytes(moved));
        Assert.False(File.Exists(Audio));
        Assert.Contains(Video, errors.ToString());
        AssertBatchCleanUp(errors.ToString(), ["source.ts", "video.h264", "moved.h264"]);
    }

    [Fact]
    public async Task ExplicitPidContinuesAfterItsProgramMembershipChanges()
    {
        File.WriteAllBytes(Source, Concat(
            Section(0, Pat((1, 0x1000), (2, 0x1001)), 0),
            Section(0x1000, Pmt(1, 0, 256, (0x1B, 256)), 0),
            BuildPacket(256, 0, true, BuildPes([1])),
            Section(0x1000, Pmt(1, 1, 257, (0x0F, 257)), 1),
            Section(0x1001, Pmt(2, 1, 256, (0x1B, 256)), 0),
            BuildPacket(256, 1, true, BuildPes([2]))));
        await RunAsync(ExitCodes.Success, "extract", Source, "--pid", $"256={Video}");
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(Video));
    }

    [Fact]
    public async Task PidOrderSetsTheSummaryOrderAndTheOldAliasIsRejected()
    {
        WriteSource();
        var report = await RunAsync(0, "extract", Source, "--pid", $"257={Audio}", "--pid", $"0x0100={Video}");
        Assert.Equal(new byte[] { 3, 6 }, File.ReadAllBytes(Audio));
        Assert.Equal(new byte[] { 1, 2, 4, 5 }, File.ReadAllBytes(Video));
        Assert.Equal([0x101L, 0x100L], report.Output.Report().Rows("tracks").Select(track => track.Number("track")));
        File.Delete(Video);
        File.Delete(Audio);
        // 十进制与十六进制写法的同一 PID 算重复；--track 不是 extract 的选项。
        Assert.Contains("0x0100", (await RunAsync(1, "extract", Source, "--pid", $"0x0100={Video}", "--pid", $"256={Audio}")).Error);
        Assert.Contains("--track", (await RunAsync(1, "extract", Source, "--track", $"0x0100={Video}")).Error);
        AssertOnlyFiles("source.ts");
    }

    [Fact]
    public async Task OnlyTheInputShowsTheLayoutAndProgramsWithoutWriting()
    {
        // 样本没有节目表：只给输入时照常列出包结构，节目数为 0，不写任何文件。
        WriteSource();
        var report = await RunAsync(0, "extract", Source);
        Assert.Equal(Source, report.Output.Report().Text("file"));
        Assert.Equal(188, report.Output.Report().Number("packet_size"));
        Assert.Empty(report.Output.Report().Rows("programs"));
        AssertOnlyFiles("source.ts");
    }

    private void WriteSource(bool m2ts = false)
    {
        var video = BuildPacket(256, 0, true, BuildPes([1, 2]));
        byte[][] packets = [video, BuildPacket(257, 0, true, BuildPes([3])), video,
            BuildPacket(256, 1, true, BuildPes([4, 5])), BuildPacket(257, 1, true, BuildPes([6]))];
        File.WriteAllBytes(Source, Concat([new byte[] { 8, 7, 6, 5, 4, 3, 2 },
            ..packets.Select(packet => m2ts ? Concat([0, 1, 2, 3], packet) : packet)]));
    }

    private static async Task<(string Output, string Error)> RunAsync(int expected, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var (previousOutput, previousError) = (Console.Out, Console.Error);
        Console.SetOut(output);
        Console.SetError(error);
        try
        {
            var localized = args.Contains("--lang") ? args : [..args, "--lang", "en-US"];
            var code = await CommandLine.RunAsync([..localized, "--format", "json"], default);
            Assert.True(code == expected, $"exit {code}: {output}{error}");
            return (output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(previousOutput);
            Console.SetError(previousError);
        }
    }

    private void AssertBatchCleanUp(string errors, string[] keptNames, params string[] rollbackOutputs)
    {
        foreach (var name in keptNames)
            Assert.True(File.Exists(Path.Combine(_directory, name)), name);
        if (OperatingSystem.IsWindows())
        {
            AssertOnlyFiles(keptNames);
            return;
        }
        var kept = keptNames.Select(name => Path.Combine(_directory, name)).ToHashSet();
        foreach (var path in Directory.EnumerateFileSystemEntries(_directory).Where(path => !kept.Contains(path)))
        {
            var name = Path.GetFileName(path);
            Assert.True(rollbackOutputs.Contains(path) ||
                name.StartsWith(".tscutter-extract-", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal), path);
            Assert.Contains(path, errors);
        }
    }

    private void AssertOnlyFiles(params string[] names) =>
        Assert.Equal(names.Order(), Directory.EnumerateFileSystemEntries(_directory).Select(Path.GetFileName).Order());

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private sealed class PublishingAccess(Action<string, string> publish) : IMediaFileAccess
    {
        public bool IsRestricted => false;
        public void DemandReadable(string path) { }
        public void DemandOutput(string path) { }
        public void BeginMediaOutput(string path, IEnumerable<string> sources) =>
            NoOverwriteMediaFileAccess.Instance.BeginMediaOutput(path, sources);
        public void PublishOutput(string temporaryPath, string outputPath, bool overwrite) => publish(temporaryPath, outputPath);
    }
}
