using System.Text;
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
        progress.Report("Copying", 50);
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
        progress.Report("Copying", 10);
        clock.Now = 50;
        progress.Report("Copying", 20);
        Assert.Single(Frames(output));

        clock.Now = 60;
        progress.Report("Writing", 20);
        clock.Now = 70;
        progress.Report("Writing", 100);
        clock.Now = 200;
        progress.Report("Writing", 100);

        var frames = Frames(output);
        Assert.Equal(4, frames.Length);
        Assert.StartsWith("Writing", frames[1]);
        Assert.Contains("100.0%", frames[2]);
    }

    [Fact]
    public void ShorterFramesOverwriteTheRestOfThePreviousLine()
    {
        var (progress, output, _) = Progress();
        progress.Report("Analyzing source 1/3 with a longer label", 10);
        progress.Report("Writing", 10);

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
        progress.Report("正在分析来源 1/3，这是一段需要截断的很长的阶段说明", 25);

        var frame = Assert.Single(Frames(output));
        Assert.Contains('…', frame);
        Assert.True(CLICommands.DisplayWidth(frame) <= width, frame);
        Assert.Contains(" 25.0%", frame);
    }

    [Fact]
    public void TruncationKeepsSurrogatePairsWhole()
    {
        var (progress, output, _) = Progress(width: 24);
        progress.Report("ab😀😀😀😀😀😀😀😀", 25);

        var frame = Assert.Single(Frames(output));
        Assert.Contains('…', frame);
        Assert.StartsWith("ab😀😀😀…", frame);
        Assert.All(frame.EnumerateRunes(), rune => Assert.NotEqual(Rune.ReplacementChar, rune));
    }

    [Fact]
    public void RemainingTimeAppearsAfterTheFirstSecond()
    {
        var (progress, output, clock) = Progress();
        progress.Report("Copying", 0);
        clock.Now = 500;
        progress.Report("Copying", 40);
        clock.Now = 10_000;
        progress.Report("Copying", 50);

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
        progress.Report("Copying", 30);
        clock.Now = 5_000;
        progress.End();
        progress.End();
        progress.Report("Copying", 10);

        var frames = Frames(output);
        Assert.Equal(1, output.ToString().Split(Environment.NewLine).Length - 1);
        Assert.Contains("00:05", frames[1]);
        Assert.Contains("00:00", frames[2]);
    }

    [Fact]
    public void ColoredProgressPaintsTheBarAndTail()
    {
        var (progress, output, _) = Progress(color: true);
        progress.Report("Copying", 50);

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
