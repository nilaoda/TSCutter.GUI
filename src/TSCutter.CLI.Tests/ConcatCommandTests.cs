using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Processing;
using Xunit;
using static TSCutter.CLI.Tests.TsBinaryMergeServiceTests;

namespace TSCutter.CLI.Tests;

[Collection(nameof(ConsoleCollection))]
public sealed class ConcatCommandTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"tscutter-concat-{Guid.NewGuid():N}");
    private string Output => Path.Combine(_directory, "full.ts");

    public ConcatCommandTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public async Task DirectCommandPreservesArgumentOrderAndRepeatedInputsWithoutAnalyzingOverlaps()
    {
        var laterName = Write("part10.ts", 20, 5);
        var earlierName = Write("part2.ts", 0, 5);
        var report = await RunAsync(0, "concat", laterName, earlierName, laterName, "-o", Output);
        Assert.Equal(File.ReadAllBytes(laterName).Concat(File.ReadAllBytes(earlierName)).Concat(File.ReadAllBytes(laterName)),
            File.ReadAllBytes(Output));
        Assert.Equal("direct", report.Output.Report().Text("mode"));
        Assert.Equal(3, report.Output.Report().Number("sources"));
        Assert.Empty(report.Output.Report().Rows("joins"));
        AssertOnlyFiles("part10.ts", "part2.ts", "full.ts");
    }

    [Fact]
    public async Task DirectJoinCcPreservesAllPacketsWithoutRequiringOverlap()
    {
        var first = Write("live.ts", 3, 5);
        var second = Write("replay.ts", 12, 5);
        await RunAsync(0, "concat", first, second, "-o", Output, "--join-cc");
        var before = File.ReadAllBytes(first).Concat(File.ReadAllBytes(second)).ToArray();
        for (var index = 0; index < 5; index++)
            before[(5 + index) * 188 + 3] = (byte)(0x10 | (8 + index));
        Assert.Equal(before, File.ReadAllBytes(Output));
    }

    [Fact]
    public async Task ExactShortOverlapIsFoundWhenTheBestSignatureAppearsAfterIt()
    {
        var first = Path.Combine(_directory, "first.ts");
        var second = Path.Combine(_directory, "second.ts");
        var quiet = CreatePackets(0, 40);
        for (var index = 0; index < 40; index++)
        {
            quiet[index * 188 + 3] = 0x10;
            Array.Fill(quiet, (byte)0xFF, index * 188 + 4, 184);
        }
        var prefix = CreatePackets(0, 100);
        var suffix = CreatePackets(1000, 100);
        File.WriteAllBytes(first, prefix.Concat(quiet).ToArray());
        File.WriteAllBytes(second, quiet.Concat(suffix).ToArray());
        var report = await RunAsync(0, "concat", first, second, "-o", Output, "--overlap", "exact");
        Assert.Contains(7520, report.Output.Report().Rows("joins").Select(join => join.Number("skipped_bytes")));
        Assert.Equal(prefix.Concat(quiet).Concat(suffix), File.ReadAllBytes(Output));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExactModeDeterminesTheCutBeforeApplyingTheCcChoice(bool joinCc)
    {
        var first = Write("first.ts", 0, 80);
        var second = Write("second.ts", 40, 80);
        var bytes = File.ReadAllBytes(second);
        for (var offset = 40 * 188; offset < bytes.Length; offset += 188)
            bytes[offset + 3] = (byte)((bytes[offset + 3] & 0xF0) | ((bytes[offset + 3] + 5) & 15));
        File.WriteAllBytes(second, bytes);
        string[] args = ["concat", first, second, "-o", Output, "--overlap", "exact"];
        var report = await RunAsync(0, joinCc ? [..args, "--join-cc"] : args);
        Assert.Contains(7520, report.Output.Report().Rows("joins").Select(join => join.Number("skipped_bytes")));
        Assert.Equal(120 * 188, new FileInfo(Output).Length);
        Assert.Equal(joinCc ? 0 : 5, File.ReadAllBytes(Output)[80 * 188 + 3] & 15);
    }

    [Fact]
    public async Task JoinCcDoesNotRelaxExactByteMatching()
    {
        var first = Write("first.ts", 0, 80);
        var second = Write("second.ts", 40, 80);
        var bytes = File.ReadAllBytes(second);
        for (var offset = 0; offset < bytes.Length; offset += 188)
            bytes[offset + 3] = (byte)((bytes[offset + 3] & 0xF0) | ((bytes[offset + 3] + 5) & 15));
        File.WriteAllBytes(second, bytes);
        await RunAsync(3, "concat", first, second, "-o", Output, "--overlap", "exact", "--join-cc");
        AssertOnlyFiles("first.ts", "second.ts");
    }

    [Theory]
    [InlineData("zero")]
    [InlineData("one")]
    [InlineData("job-without-output")]
    [InlineData("missing-output-value")]
    [InlineData("append-without-overlap")]
    [InlineData("invalid-overlap")]
    public async Task InvalidArgumentsFailBeforeReadingOrWriting(string scenario)
    {
        var first = Path.Combine(_directory, "first.ts");
        var second = Path.Combine(_directory, "second.ts");
        string[] args = scenario switch
        {
            "zero" => ["concat", "-o", Output],
            "one" => ["concat", first, "-o", Output],
            "job-without-output" => ["concat", first, second, "--join-cc"],
            "missing-output-value" => ["concat", first, second, "--output"],
            "append-without-overlap" => ["concat", first, second, "-o", Output, "--append-unmatched"],
            _ => ["concat", first, second, "-o", Output, "--overlap", "none"]
        };
        await RunAsync(1, args);
        AssertOnlyFiles();
    }

    [Theory]
    [InlineData("exact", false)]
    [InlineData("exact", true)]
    [InlineData("content", false)]
    [InlineData("content", true)]
    public async Task UnmatchedSeamsFailUnlessExplicitlyAppendedAndMatchedSeamsStillSkip(string mode, bool joinCc)
    {
        var first = Write("first.ts", 0, 200);
        var second = Write("second.ts", 120, 180);
        var third = Write("third.ts", 1000, 80);
        string[] args = ["concat", first, second, third, "-o", Output, "--overlap", mode];
        if (joinCc)
            args = [..args, "--join-cc"];
        var refused = await RunAsync(3, args);
        Assert.Contains(second, refused.Error);
        Assert.Contains(third, refused.Error);
        AssertOnlyFiles("first.ts", "second.ts", "third.ts");

        var report = await RunAsync(0, [..args, "--append-unmatched"]);
        Assert.Contains(80 * 188, report.Output.Report().Rows("joins").Select(join => join.Number("skipped_bytes")));
        Assert.Contains(0, report.Output.Report().Rows("joins").Select(join => join.Number("skipped_bytes")));
        Assert.Equal(1, report.Output.Report().Number("unmatched_joins"));
        Assert.Equal(380 * 188, report.Output.Report().Number("output_bytes"));
        Assert.Equal(380 * 188, new FileInfo(Output).Length);
        var output = File.ReadAllBytes(Output);
        Assert.Equal(joinCc ? 12 : 8, output[300 * 188 + 3] & 15);
    }

    [Fact]
    public async Task SummaryUsesTheEffectiveReferenceAfterAFullyContainedInputAndIsLanguageStable()
    {
        var first = Write("first.ts", 0, 200);
        var contained = Write("contained.ts", 136, 64);
        var third = Write("third.ts", 160, 140);
        string? previous = null;
        foreach (var language in new[] { "en-US", "zh-CN", "zh-TW" })
        {
            var report = await RunAsync(0, "concat", first, contained, third, "--output", Output,
                "--overlap", "exact", "--lang", language);
            var join = report.Output.Report().Rows("joins").Single(item => item.Number("join") == 2);
            Assert.Equal(first, join.Text("reference"));
            Assert.Equal(third, join.Text("current"));
            Assert.Equal(40 * 188, join.Number("skipped_bytes"));
            Assert.Equal(300 * 188, report.Output.Report().Number("output_bytes"));
            if (previous is not null)
                Assert.Equal(previous, report.Output);
            previous = report.Output;
            File.Delete(Output);
        }
        AssertOnlyFiles("first.ts", "contained.ts", "third.ts");
    }

    [Fact]
    public async Task ContentSummaryReportsTheActualAppendOffsetIncludingTheRecordingPrefix()
    {
        var first = Write("first.ts", 0, 15_000);
        var second = Path.Combine(_directory, "second.ts");
        var bytes = CreatePackets(8_000, 13_000);
        for (var index = 0; index < 100; index++)
            bytes[index * 188 + 4] ^= 0x7F;
        for (var offset = 0; offset < bytes.Length; offset += 188)
            bytes[offset + 3] = (byte)((bytes[offset + 3] & 0xF0) | ((bytes[offset + 3] + 5) & 0x0F));
        File.WriteAllBytes(second, bytes);

        var report = await RunAsync(0, "concat", first, second, "-o", Output, "--overlap", "content");
        Assert.Contains(7_000 * 188, report.Output.Report().Rows("joins").Select(join => join.Number("skipped_bytes")));
        Assert.Equal(21_000 * 188, report.Output.Report().Number("output_bytes"));
        Assert.Equal(21_000 * 188, new FileInfo(Output).Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingOutputAndEveryInputAreProtected(bool sameAsSource)
    {
        var first = Write("first.ts", 0, 5);
        var second = Write("second.ts", 5, 5);
        if (!sameAsSource)
            File.WriteAllText(Output, "existing target");
        await RunAsync(2, "concat", first, second, "-o", sameAsSource ? second : Output);
        Assert.Equal(CreatePackets(0, 5), File.ReadAllBytes(first));
        Assert.Equal(CreatePackets(5, 5), File.ReadAllBytes(second));
        if (sameAsSource)
            Assert.False(File.Exists(Output));
        else
            Assert.Equal("existing target", File.ReadAllText(Output));
        AssertOnlyFiles(sameAsSource ? ["first.ts", "second.ts"] : ["first.ts", "second.ts", "full.ts"]);
    }

    [Fact]
    public async Task ATargetClaimedAtPublicationIsKeptAndTheTemporaryFileIsRemoved()
    {
        var first = Write("first.ts", 0, 5);
        var second = Write("second.ts", 5, 5);
        var access = new PublishingAccess((temporary, output) =>
        {
            File.WriteAllText(output, "other process");
            NoOverwriteMediaFileAccess.Instance.PublishOutput(temporary, output, false);
        });
        await CaptureAsync(2, () => Commands.ConcatAsync(CLIText.For(CLILanguage.English), [first, second], Output,
            TsBinaryMergeMode.Direct, false, null, default, access));
        Assert.Equal("other process", File.ReadAllText(Output));
        Assert.Equal(CreatePackets(0, 5), File.ReadAllBytes(first));
        Assert.Equal(CreatePackets(5, 5), File.ReadAllBytes(second));
        AssertOnlyFiles("first.ts", "second.ts", "full.ts");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnsupportedOrInvalidPacketsDoNotPublishOutput(bool m2ts)
    {
        var first = Write("first.ts", 0, 5);
        var second = Path.Combine(_directory, "second.ts");
        var packets = CreatePackets(5, 5);
        File.WriteAllBytes(second, m2ts
            ? Enumerable.Range(0, 5).SelectMany(index => new byte[4].Concat(packets.AsSpan(index * 188, 188).ToArray())).ToArray()
            : new byte[5 * 188]);
        var report = await RunAsync(3, "concat", first, second, "-o", Output);
        if (m2ts)
            Assert.Contains("192", report.Error);
        AssertOnlyFiles("first.ts", "second.ts");
    }

    [Fact]
    public async Task CancellationThroughTheCommandEntryReturns130WithoutOutput()
    {
        var first = Write("first.ts", 0, 5);
        var second = Write("second.ts", 5, 5);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await CaptureAsync(130, () => CommandLine.RunAsync(
            ["concat", first, second, "-o", Output, "--lang", "en-US"], cancellation.Token));
        AssertOnlyFiles("first.ts", "second.ts");
    }

    [Fact]
    public async Task OverwriteReplacesAnExistingTargetButNeverASource()
    {
        var first = Write("part1.ts", 0, 5);
        var second = Write("part2.ts", 5, 5);
        var original = File.ReadAllBytes(first);
        File.WriteAllText(Output, "existing");

        Assert.Contains("add --overwrite", (await RunAsync(ExitCodes.FileError, "concat", first, second, "-o", Output)).Error);
        Assert.Contains("different file",
            (await RunAsync(ExitCodes.FileError, "concat", first, second, "-o", first, "--overwrite")).Error);
        Assert.Equal("existing", File.ReadAllText(Output));

        await RunAsync(0, "concat", first, second, "-o", Output, "--overwrite");
        Assert.Equal(original.Concat(File.ReadAllBytes(second)), File.ReadAllBytes(Output));
        Assert.Equal(original, File.ReadAllBytes(first));
        AssertOnlyFiles("part1.ts", "part2.ts", "full.ts");
    }

    private string Write(string name, int start, int count)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, CreatePackets(start, count));
        return path;
    }

    private static Task<(string Output, string Error)> RunAsync(int expected, params string[] args)
    {
        var localized = args.Contains("--lang") ? args : [..args, "--lang", "en-US"];
        return CaptureAsync(expected, () => CommandLine.RunAsync([..localized, "--format", "json"], default));
    }

    private static async Task<(string Output, string Error)> CaptureAsync(int expected, Func<Task<int>> run)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var (previousOutput, previousError) = (Console.Out, Console.Error);
        Console.SetOut(output);
        Console.SetError(error);
        try
        {
            var code = await run();
            Assert.True(code == expected, $"exit {code}: {output}{error}");
            return (output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(previousOutput);
            Console.SetError(previousError);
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
