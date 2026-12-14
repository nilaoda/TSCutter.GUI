using System.CommandLine;
using Xunit;

namespace TSCutter.CLI.Tests;

public sealed class MergeArgumentTests
{
    [Fact]
    public void SegmentsKeepOccurrenceOrderAndHaveNoAlias()
    {
        var commands = new CLICommands(CLIText.For(CLILanguage.English));
        var merge = commands.Root.Subcommands.Single(command => command.Name == "merge");
        var segment = Assert.IsType<Option<string[]>>(merge.Options.Single(option => option.Name == "--segment"));
        Assert.Empty(segment.Aliases);
        const string later = "752:1128:2:3", earlier = "0:376:0:1";
        var parsed = commands.Root.Parse(["merge", "in.ts", "-o", "out.ts", "--segment", later, "--segment", earlier]);
        Assert.Empty(commands.Validate(parsed));
        Assert.Equal([later, earlier], parsed.GetValue(segment)!);
        Assert.Contains(commands.Validate(commands.Root.Parse(["merge", "in.ts", "-o", "out.ts", "--range", later])),
            error => error.Contains("--range"));
    }

    [Theory]
    [InlineData("-5000", -5000)]
    [InlineData("5000", 5000)]
    [InlineData("+120", 120)]
    [InlineData("0", 0)]
    public void AudioDelayAcceptsValuesWithinTheRange(string value, int expected)
    {
        Assert.True(CLICommands.TryParseAudioDelay(value, out var milliseconds));
        Assert.Equal(expected, milliseconds);
    }

    [Theory]
    [InlineData("-5001")]
    [InlineData("5001")]
    [InlineData("-2147483648")]
    [InlineData("2147483647")]
    [InlineData("2147483648")]
    [InlineData("1.5")]
    [InlineData("")]
    public void AudioDelayRejectsValuesOutsideTheRange(string value) =>
        Assert.False(CLICommands.TryParseAudioDelay(value, out _));
}
