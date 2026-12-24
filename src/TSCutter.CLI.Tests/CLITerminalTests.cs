using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Xunit;

namespace TSCutter.CLI.Tests;

/// <summary>着色判定、进度条绘制和 --color 参数；命令行会替换标准输出，因此本组测试不与其他测试并行。</summary>
[Collection(nameof(ConsoleCollection))]
public sealed class CLITerminalTests
{
    private static readonly CLIText English = CLIText.For(CLILanguage.English);

    [Theory]
    [InlineData("Never", false, null, null, true, false, false)]
    [InlineData("Always", true, null, null, false, true, false)]
    [InlineData("Always", false, "1", "dumb", false, true, true)]
    [InlineData("Auto", true, null, null, true, false, false)]
    [InlineData("Auto", false, "1", null, true, false, false)]
    [InlineData("Auto", false, null, "dumb", true, false, false)]
    [InlineData("Auto", false, "", "xterm-256color", true, true, true)]
    [InlineData("Auto", false, null, null, false, false, true)]
    public void ColorFollowsModeTerminalAndEnvironment(string mode, bool redirected, string? noColor, string? term,
        bool terminalSupports, bool expected, bool terminalQueried)
    {
        var queried = false;
        var enabled = CLIStyle.Resolve(Enum.Parse<ColorMode>(mode), redirected, noColor, term, () =>
        {
            queried = true;
            return terminalSupports;
        });

        Assert.Equal(expected, enabled);
        Assert.Equal(terminalQueried, queried);
    }

    [Fact]
    public void PaintLeavesTextUnchangedWhenColorIsOff()
    {
        Assert.Equal("text", CLIStyle.Paint("text", Tone.Error));
        Assert.Equal("a\nb", CLIStyle.Paint("a\nb", Tone.Heading, error: true));
    }

    [Fact]
    public void DisabledProgressWritesNothing()
    {
        var (progress, output, _) = Progress(enabled: false);
        progress.Report("stage", "Copying", 50);
        progress.End();

        Assert.False(progress.Enabled);
        Assert.Empty(output.ToString());
    }

    [Fact]
    public void EndWithoutProgressWritesNothing()
    {
        var (progress, output, _) = Progress();
        progress.End();

        Assert.Empty(output.ToString());
    }

    [Fact]
    public void RedrawsAreThrottledExceptForNewStagesAndCompletion()
    {
        var (progress, output, clock) = Progress();
        progress.Report("stage", "Copying", 10);
        clock.Now = 50;
        progress.Report("stage", "Copying", 20);
        Assert.Single(Frames(output));

        clock.Now = 60;
        progress.Report("stage", "Writing", 20);
        clock.Now = 70;
        progress.Report("stage", "Writing", 100);
        clock.Now = 200;
        progress.Report("stage", "Writing", 100);

        var frames = Frames(output);
        Assert.Equal(4, frames.Length);
        Assert.StartsWith("Writing", frames[1]);
        Assert.Contains("100.0%", frames[2]);
    }

    [Fact]
    public void ShorterFramesOverwriteTheRestOfThePreviousLine()
    {
        var (progress, output, _) = Progress();
        progress.Report("stage", "Analyzing source 1/3 with a longer label", 10);
        progress.Report("stage", "Writing", 10);

        var frames = Frames(output);
        Assert.Equal(CLICommands.DisplayWidth(frames[0]), CLICommands.DisplayWidth(frames[1]));
        Assert.EndsWith(" ", frames[1]);
    }

    [Theory]
    [InlineData(40)]
    [InlineData(24)]
    public void LongLabelsAreTruncatedToTheTerminalWidth(int width)
    {
        var (progress, output, _) = Progress(width: width);
        progress.Report("stage", "正在分析来源 1/3，这是一段需要截断的很长的阶段说明", 25);

        var frame = Assert.Single(Frames(output));
        Assert.Contains('…', frame);
        Assert.True(CLICommands.DisplayWidth(frame) <= width, frame);
        Assert.Contains(" 25.0%", frame);
    }

    [Fact]
    public void TruncationKeepsSurrogatePairsWhole()
    {
        var (progress, output, _) = Progress(width: 24);
        progress.Report("stage", "ab😀😀😀😀😀😀😀😀", 25);

        var frame = Assert.Single(Frames(output));
        Assert.Contains('…', frame);
        Assert.StartsWith("ab😀😀😀…", frame);
        Assert.All(frame.EnumerateRunes(), rune => Assert.NotEqual(Rune.ReplacementChar, rune));
    }

    [Fact]
    public void RemainingTimeAppearsAfterTheFirstSecond()
    {
        var (progress, output, clock) = Progress();
        progress.Report("stage", "Copying", 0);
        clock.Now = 500;
        progress.Report("stage", "Copying", 40);
        clock.Now = 10_000;
        progress.Report("stage", "Copying", 50);

        var frames = Frames(output);
        Assert.DoesNotContain("left", frames[1]);
        Assert.Contains("50.0%  00:10  " + English.String_Progress_Remaining("00:10"), frames[2]);
        Assert.Contains("█", frames[2]);
        Assert.Contains("░", frames[2]);
        Assert.DoesNotContain('\e', output.ToString());
    }

    [Fact]
    public void EndFinishesTheLineAndTheNextStageStartsANewTimer()
    {
        var (progress, output, clock) = Progress();
        progress.Report("stage", "Copying", 30);
        clock.Now = 5_000;
        progress.End();
        progress.End();
        progress.Report("stage", "Copying", 10);

        var frames = Frames(output);
        Assert.Equal(1, output.ToString().Split(Environment.NewLine).Length - 1);
        Assert.Contains("00:05", frames[1]);
        Assert.Contains("00:00", frames[2]);
    }

    [Fact]
    public void ColoredProgressPaintsTheBarAndTail()
    {
        var (progress, output, _) = Progress(color: true);
        progress.Report("stage", "Copying", 50);

        Assert.Contains("\e[36m", output.ToString());
        Assert.Contains("\e[90m", output.ToString());
    }

    [Fact]
    public async Task ColorOptionControlsDiagnosticsAndHelp()
    {
        var always = await RunAsync("probe", "missing.ts", "--color", "always", "--lang", "en-US");
        Assert.Equal(ExitCodes.FileError, always.Code);
        Assert.StartsWith("\e[31m", always.Error);

        var never = await RunAsync("probe", "missing.ts", "--color", "never", "--lang", "en-US");
        Assert.Equal(ExitCodes.FileError, never.Code);
        Assert.DoesNotContain('\e', never.Error);

        var help = await RunAsync("probe", "--help", "--color", "always", "--lang", "en-US");
        Assert.Equal(ExitCodes.Success, help.Code);
        Assert.Contains("\e[1;36m", help.Output);
        Assert.Contains("--color", help.Output);

        var invalid = await RunAsync("probe", "missing.ts", "--color", "rainbow", "--lang", "en-US");
        Assert.Equal(ExitCodes.InvalidArguments, invalid.Code);
        Assert.Contains("--color", invalid.Error.Split('\n')[0]);
    }

    [Fact]
    public void PlainProgressWritesWholeLinesAtMostOncePerSecond()
    {
        var (progress, output, clock) = Lines(ProgressMode.Plain);
        progress.Report("copy", "Copying", 10);
        clock.Now = 500;
        progress.Report("copy", "Copying", 20);
        clock.Now = 1_000;
        progress.Report("copy", "Copying", 40);
        clock.Now = 1_200;
        progress.Report("copy", "Copying", 50);
        progress.End();
        progress.End();

        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Equal("Copying  10.0%  00:00", lines[0]);
        Assert.Equal("Copying  40.0%  00:01  " + English.String_Progress_Remaining("00:01"), lines[1]);
        Assert.StartsWith("Copying  50.0%", lines[2]);
        Assert.DoesNotContain('\r', output.ToString());
    }

    [Fact]
    public void ProgressNoteReplacesTheRemainingTimeAndIsWrittenAtOnce()
    {
        var (progress, output, clock) = Lines(ProgressMode.Plain);
        progress.Report("export", "Exporting", 40);
        clock.Now = 2_000;
        progress.Report("export", "Exporting", 40, "reading");
        clock.Now = 2_100;
        progress.Report("export", "Exporting", 40, "reading");
        progress.Report("export", "Exporting", 40);
        progress.End();
        Assert.Equal(["Exporting  40.0%  00:00", "Exporting  40.0%  00:02  reading",
            "Exporting  40.0%  00:02  " + English.String_Progress_Remaining("00:03")],
            output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));

        var (json, lines, jsonClock) = Lines(ProgressMode.Json);
        json.Report("export", "Exporting", 40);
        jsonClock.Now = 100;
        json.Report("export", "Exporting", 40, "reading");
        Assert.Single(lines.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void PlainProgressWritesCompletionOnceAndSkipsRepeatsAtTheEnd()
    {
        var (progress, output, clock) = Lines(ProgressMode.Plain);
        progress.Report("copy", "Copying", 0);
        clock.Now = 100;
        progress.Report("copy", "Copying", 100);
        progress.Report("copy", "Copying", 100);
        progress.End();
        progress.Report("write", "Writing", 5);
        progress.Report("write", "Writing", 6);
        progress.End();

        Assert.Equal(["Copying   0.0%  00:00", "Copying 100.0%  00:00", "Writing   5.0%  00:00", "Writing   6.0%  00:00"],
            output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void JsonProgressMarksEachStageEnd()
    {
        var (progress, output, clock) = Lines(ProgressMode.Json);
        progress.Report("analyze", "正在分析", 0);
        clock.Now = 100;
        progress.Report("analyze", "正在分析", 30);
        clock.Now = 2_000;
        progress.Report("analyze", "正在分析", 50);
        progress.Report("write", "Writing", 100);
        clock.Now = 3_000;
        progress.End();
        progress.End();

        var records = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement).ToArray();
        Assert.All(records, record => Assert.Equal("progress", record.GetProperty("type").GetString()));
        Assert.Equal(["analyze:running:0", "analyze:running:50", "analyze:end:50", "write:running:100", "write:end:100"],
            records.Select(record => string.Join(':', record.GetProperty("stage").GetString(),
                record.GetProperty("state").GetString(), record.GetProperty("percent").GetDouble())));
        Assert.Equal("正在分析", records[1].GetProperty("label").GetString());
        Assert.Contains("正在分析", output.ToString());
        Assert.Equal(2, records[1].GetProperty("elapsed_seconds").GetDouble());
        Assert.Equal(2, records[1].GetProperty("remaining_seconds").GetDouble());
        Assert.Equal(JsonValueKind.Null, records[2].GetProperty("remaining_seconds").ValueKind);
        Assert.Equal(1, records[4].GetProperty("elapsed_seconds").GetDouble());
    }

    [Fact]
    public void JsonProgressRepeatsALabelOnlyAfterAQuarterSecond()
    {
        var (progress, output, clock) = Lines(ProgressMode.Json);
        progress.Report("copy", "Copying", 1);
        clock.Now = 200;
        progress.Report("copy", "Copying", 2);
        clock.Now = 250;
        progress.Report("copy", "Copying", 3);

        Assert.Equal(2, output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public async Task ProgressOptionWritesJsonLinesAndDiagnosticsToStandardError()
    {
        var directory = Directory.CreateTempSubdirectory("tscutter-progress-");
        try
        {
            var source = Path.Combine(directory.FullName, "source.ts");
            RepairCommandTests.WriteStream(source, 20, _ => true);
            var output = Path.Combine(directory.FullName, "out.ts");
            string[] copy = ["copy-range", source, "-o", output, "--start-byte", "0", "--end-byte", "940", "--lang", "en-US"];

            var json = await RunAsync([.. copy, "--progress", "json"]);
            Assert.Equal(ExitCodes.Success, json.Code);
            var records = JsonLines(json.Error);
            Assert.Equal(("progress", "copy", "end"), (records[^1].GetProperty("type").GetString(),
                records[^1].GetProperty("stage").GetString(), records[^1].GetProperty("state").GetString()));

            var failed = await RunAsync([.. copy, "--progress", "json"]);
            Assert.Equal(ExitCodes.FileError, failed.Code);
            var error = Assert.Single(JsonLines(failed.Error));
            Assert.Equal("error", error.GetProperty("type").GetString());
            Assert.Contains("--overwrite", error.GetProperty("message").GetString());

            var plain = await RunAsync([.. copy, "--progress", "plain", "--overwrite"]);
            Assert.Equal(ExitCodes.Success, plain.Code);
            Assert.Contains(" 100.0%", plain.Error);
            Assert.DoesNotContain('\r', plain.Error.Replace(Environment.NewLine, "\n"));

            var silent = await RunAsync([.. copy, "--overwrite"]);
            Assert.Equal(ExitCodes.Success, silent.Code);
            Assert.Empty(silent.Error);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ProgressOutputGetsJsonWhileStandardErrorKeepsText()
    {
        var directory = Directory.CreateTempSubdirectory("tscutter-progress-");
        try
        {
            var source = Path.Combine(directory.FullName, "source.ts");
            RepairCommandTests.WriteStream(source, 20, _ => true);
            var output = Path.Combine(directory.FullName, "out.ts");
            var progress = Path.Combine(directory.FullName, "progress.jsonl");
            File.WriteAllText(progress, "stale content that is longer than anything written later\n".PadRight(10_000, 'x'));
            string[] copy = ["copy-range", source, "-o", output, "--start-byte", "0", "--end-byte", "940", "--lang", "en-US",
                "--progress-output", progress];

            var written = await RunAsync(copy);
            Assert.Equal(ExitCodes.Success, written.Code);
            Assert.Empty(written.Error);
            Assert.Equal("end", JsonLines(File.ReadAllText(progress))[^1].GetProperty("state").GetString());

            var failed = await RunAsync(copy);
            Assert.Equal(ExitCodes.FileError, failed.Code);
            Assert.StartsWith("The output already exists", failed.Error);
            Assert.Empty(File.ReadAllText(progress));

            var plain = await RunAsync([.. copy, "--progress", "plain", "--overwrite"]);
            Assert.Equal(ExitCodes.Success, plain.Code);
            Assert.Contains(" 100.0%", File.ReadAllText(progress));

            var never = await RunAsync([.. copy, "--progress", "never"]);
            Assert.Equal(ExitCodes.InvalidArguments, never.Code);
            Assert.Contains("--progress-output cannot be used with --progress never.", never.Error);

            var missing = await RunAsync([.. copy[..^1], Path.Combine(directory.FullName, "missing", "progress.jsonl"), "--overwrite"]);
            Assert.Equal(ExitCodes.FileError, missing.Code);
            Assert.Contains("Cannot open the progress output", missing.Error);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(null, null, false, "Auto")]
    [InlineData(null, null, true, "Json")]
    [InlineData("plain", null, false, "Plain")]
    [InlineData("rainbow", null, false, "Auto")]
    [InlineData("never", "json", false, "Json")]
    [InlineData("json", "auto", false, "Auto")]
    [InlineData("plain", "auto", true, "Json")]
    [InlineData("plain", null, true, "Plain")]
    [InlineData("never", null, true, "Json")]
    [InlineData("json", null, true, "Json")]
    [InlineData(null, "never", false, "Never")]
    [InlineData("plain", "never", true, "Never")]
    public void ProgressOptionOverridesTheEnvironment(string? environment, string? option, bool output, string expected)
    {
        var previous = Environment.GetEnvironmentVariable(CLIProgress.EnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(CLIProgress.EnvironmentVariable, environment);
            var commands = new CLICommands(English);
            List<string> args = ["probe", "x.ts"];
            if (option is not null)
                args.AddRange(["--progress", option]);
            if (output)
                args.AddRange(["--progress-output", "p.jsonl"]);
            Assert.Equal(Enum.Parse<ProgressMode>(expected), commands.ReadProgressMode(commands.Root.Parse(args)));
        }
        finally
        {
            Environment.SetEnvironmentVariable(CLIProgress.EnvironmentVariable, previous);
        }
    }

    [Fact]
    public async Task ProgressOutputCannotBeAFileTheCommandUses()
    {
        var directory = Directory.CreateTempSubdirectory("tscutter-progress-");
        try
        {
            var source = Path.Combine(directory.FullName, "source.ts");
            RepairCommandTests.WriteStream(source, 20, _ => true);
            var input = File.ReadAllBytes(source);
            var output = Path.Combine(directory.FullName, "out.ts");
            File.WriteAllText(output, "existing");
            string[] copy = ["copy-range", source, "-o", output, "--start-byte", "0", "--end-byte", "940", "--lang", "en-US",
                "--overwrite"];

            foreach (var target in new[] { source, output, Path.Combine(directory.FullName, ".", "SOURCE.ts") })
            {
                if (!OperatingSystem.IsWindows() && target.EndsWith("SOURCE.ts", StringComparison.Ordinal))
                    continue;
                var rejected = await RunAsync([.. copy, "--progress-output", target]);
                Assert.Equal(ExitCodes.InvalidArguments, rejected.Code);
                Assert.Contains("--progress-output cannot be a file that the command reads or writes", rejected.Error);
            }
            Assert.Equal(input, File.ReadAllBytes(source));
            Assert.Equal("existing", File.ReadAllText(output));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ProgressOutputCanBeAWindowsNamedPipe()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var directory = Directory.CreateTempSubdirectory("tscutter-progress-");
        try
        {
            var source = Path.Combine(directory.FullName, "source.ts");
            RepairCommandTests.WriteStream(source, 20, _ => true);
            var name = $"tscutter-progress-{Guid.NewGuid():N}";
            // 只有一个管道实例：检查路径时若占用了它，随后打开就会失败。
            await using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var connected = pipe.WaitForConnectionAsync();
            var run = RunAsync("copy-range", source, "-o", Path.Combine(directory.FullName, "out.ts"), "--start-byte", "0",
                "--end-byte", "940", "--progress-output", $@"\\.\pipe\{name}", "--lang", "en-US");
            await connected.WaitAsync(TimeSpan.FromSeconds(30));
            using var reader = new StreamReader(pipe);
            var progress = await reader.ReadToEndAsync();
            var result = await run;
            Assert.Equal(ExitCodes.Success, result.Code);
            Assert.Empty(result.Error);
            Assert.Equal("end", JsonLines(progress)[^1].GetProperty("state").GetString());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task JsonProgressOnStandardErrorAlsoReportsUsageErrorsAsJson()
    {
        var misspelled = await RunAsync("probe", "x.ts", "--progres-output", "p.txt", "--progress", "json", "--lang", "en-US");
        Assert.Equal(ExitCodes.InvalidArguments, misspelled.Code);
        var lines = JsonLines(misspelled.Error);
        Assert.Equal(["error", "notice"], lines.Select(line => line.GetProperty("type").GetString()));
        Assert.Contains("--progres-output", lines[0].GetProperty("message").GetString());
        Assert.Contains("tscutter probe --help", lines[1].GetProperty("message").GetString());

        var noCommand = await RunAsync("--progress", "json", "--lang", "en-US");
        Assert.Equal(ExitCodes.InvalidArguments, noCommand.Code);
        Assert.Equal("error", Assert.Single(JsonLines(noCommand.Error)).GetProperty("type").GetString());

        var folder = Path.Combine(Path.GetTempPath(), $"tscutter-missing-{Guid.NewGuid():N}", "out.ts");
        var missing = await RunAsync("cut", "x.ts", "-o", folder, "--range", "1:2", "--progress", "json", "--lang", "en-US");
        Assert.Equal(ExitCodes.FileError, missing.Code);
        Assert.StartsWith("The output folder does not exist",
            Assert.Single(JsonLines(missing.Error)).GetProperty("message").GetString());

        var file = await RunAsync("probe", "x.ts", "--progres", "json", "--progress-output", "p.txt", "--lang", "en-US");
        Assert.Equal(ExitCodes.InvalidArguments, file.Code);
        Assert.DoesNotContain("{", file.Error);
    }

    [Fact]
    public async Task ProgressOutputOverridesNeverFromTheEnvironment()
    {
        var previous = Environment.GetEnvironmentVariable(CLIProgress.EnvironmentVariable);
        var directory = Directory.CreateTempSubdirectory("tscutter-progress-");
        try
        {
            Environment.SetEnvironmentVariable(CLIProgress.EnvironmentVariable, "never");
            var source = Path.Combine(directory.FullName, "source.ts");
            RepairCommandTests.WriteStream(source, 20, _ => true);
            var progress = Path.Combine(directory.FullName, "progress.jsonl");
            var result = await RunAsync("copy-range", source, "-o", Path.Combine(directory.FullName, "out.ts"),
                "--start-byte", "0", "--end-byte", "940", "--progress-output", progress, "--lang", "en-US");
            Assert.Equal(ExitCodes.Success, result.Code);
            Assert.Equal("end", JsonLines(File.ReadAllText(progress))[^1].GetProperty("state").GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable(CLIProgress.EnvironmentVariable, previous);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task InvalidProgressModeIsAUsageError()
    {
        var invalid = await RunAsync("probe", "missing.ts", "--progress", "bar", "--lang", "en-US");
        Assert.Equal(ExitCodes.InvalidArguments, invalid.Code);
        Assert.Contains("--progress", invalid.Error.Split('\n')[0]);
    }

    private static JsonElement[] JsonLines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();

    private static (ProgressLine Progress, StringWriter Output, FakeClock Clock) Lines(ProgressMode mode)
    {
        var output = new StringWriter { NewLine = "\n" };
        var clock = new FakeClock();
        return (new ProgressLine(English, output, mode, () => clock.Now), output, clock);
    }

    private static (ProgressLine Progress, StringWriter Output, FakeClock Clock) Progress(bool enabled = true,
        int width = 80, bool color = false)
    {
        var output = new StringWriter();
        var clock = new FakeClock();
        return (new ProgressLine(English, output, enabled, () => width, () => clock.Now, color), output, clock);
    }

    /// <summary>每次刷新以回车开头；去掉回车和换行后得到各帧的可见内容。</summary>
    private static string[] Frames(StringWriter output) =>
        output.ToString().Replace(Environment.NewLine, "\n").Split('\r', StringSplitOptions.RemoveEmptyEntries)
            .Select(frame => frame.TrimEnd('\n')).Where(frame => frame.Length > 0).ToArray();

    private static async Task<(int Code, string Output, string Error)> RunAsync(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var previous = (Console.Out, Console.Error);
        try
        {
            Console.SetOut(output);
            Console.SetError(error);
            var code = await CommandLine.RunAsync(args, CancellationToken.None);
            return (code, output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(previous.Out);
            Console.SetError(previous.Error);
        }
    }

    private sealed class FakeClock
    {
        public long Now { get; set; }
    }
}
