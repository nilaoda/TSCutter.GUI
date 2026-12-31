using System.Diagnostics;
using System.Globalization;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;

namespace TSCutter.GUI.Tests.Preview;

public sealed class MediaInfoCLIParityTests
{
    [NativeMediaTheory("remux")]
    [InlineData("multi.mkv")]
    [InlineData("hdr.mp4")]
    public async Task RedirectedCLIReportMatchesSharedDesktopReport(string name)
    {
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), name);
        var previous = CultureInfo.CurrentCulture;
        string expected;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            expected = MediaInfoBuilder.Build(source) + Environment.NewLine;
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,
            OperatingSystem.IsWindows() ? "tscutter.exe" : "tscutter"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new System.Text.UTF8Encoding(false),
            InheritedHandles = []
        };
        foreach (var argument in new[] { "mediainfo", source, "--ffmpeg-root", NativeTestEnvironment.RuntimeDirectory!, "--lang", "zh-CN" })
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
        Assert.True(process.ExitCode == 0, await error);
        Assert.Equal(expected, await output);
    }
}
