using TSCutter.FFmpeg.Editing.Export;
using Xunit;

namespace TSCutter.CLI.Tests;

/// <summary>
/// cut --missing-tables：片段起点附近缺少节目表时，与桌面端导出前的四个选择相同——原样导出并提示、补充节目表、
/// 仅导出当前节目、停止。素材是 tools/prepare-test-media.py --group frameaccurate 生成的 H.264 TS，
/// 开头 64 KiB 之后的 PAT 与 PMT 包改为空包，剪辑起点附近只能从文件开头找回节目表。
/// </summary>
[Collection(nameof(ConsoleCollection))]
public sealed class MissingTablesTests : IDisposable
{
    private const int PmtPid = 0x1000;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"tscutter-tables-{Guid.NewGuid():N}");

    public MissingTablesTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // 清理失败不覆盖测试断言。
        }
    }

    [FFmpegMediaFact]
    public async Task KeepWritesThePacketsUnchangedAndNamesTheFix()
    {
        foreach (var frameAccurate in new[] { false, true })
        {
            var output = Output($"keep-{frameAccurate}.ts");
            var result = await CutAsync(ExitCodes.Success, output, frameAccurate);
            Assert.Contains("no complete program tables (PAT/PMT) were found near the start of the clip", result.Error);
            Assert.Contains("Use --missing-tables supplement", result.Error);
            Assert.Equal(0, CountPackets(output, 0));
        }
    }

    [FFmpegMediaFact]
    public async Task SupplementAndCurrentProgramWriteTablesAtTheStart()
    {
        foreach (var mode in new[] { "supplement", "current-program" })
        foreach (var frameAccurate in new[] { false, true })
        {
            var output = Output($"{mode}-{frameAccurate}.ts");
            var result = await CutAsync(ExitCodes.Success, output, frameAccurate, "--missing-tables", mode);
            Assert.DoesNotContain("program tables", result.Error);
            var first = FirstPids(output, 4);
            Assert.True(first.IndexOf(0) is >= 0 and < 3 && first.Contains(PmtPid), $"{mode}: {string.Join(',', first)}");
        }
    }

    [FFmpegMediaFact]
    public async Task StopWritesNothing()
    {
        foreach (var frameAccurate in new[] { false, true })
        {
            var output = Output($"stop-{frameAccurate}.ts");
            var result = await CutAsync(ExitCodes.InvalidInput, output, frameAccurate, "--missing-tables", "stop");
            Assert.Contains("--missing-tables stop was given; nothing was written", result.Error);
            Assert.False(File.Exists(output));
        }
    }

    [FFmpegMediaFact]
    public async Task CompleteTablesAreNotReported()
    {
        var output = Output("complete.ts");
        var result = await RunAsync(ExitCodes.Success, "cut", FFmpegMediaFactAttribute.Sample, "--range", "4:6", "-o", output,
            "--missing-tables", "stop");
        Assert.DoesNotContain("program tables", result.Error);
        Assert.True(File.Exists(output));
    }

    /// <summary>
    /// 与桌面端批量导出相同：某一项检查节目表时读取出错，只提示跳过该项的检查并保留原任务，错误留给导出时报告；
    /// 单个导出时照常报告错误。
    /// </summary>
    [Fact]
    public async Task BatchSkipsTheCheckOfAnItemThatCannotBeRead()
    {
        var text = CLIText.For(CLILanguage.English);
        var task = ClipExportTask.TsSingle("missing.ts", Output("missing-source.ts"), Output("missing.ts"), 0, 188 * 10,
            null, 0, null, null, null);
        var error = new StringWriter();
        var previous = Console.Error;
        Console.SetError(error);
        try
        {
            Assert.Same(task, await Commands.ApplyMissingTablesAsync(text, task, MissingTablesMode.Supplement, null,
                CancellationToken.None, batch: true));
            await Assert.ThrowsAsync<FileNotFoundException>(() => Commands.ApplyMissingTablesAsync(text, task,
                MissingTablesMode.Supplement, null, CancellationToken.None));
        }
        finally
        {
            Console.SetError(previous);
        }
        Assert.Contains("missing.ts: the program table check was skipped", error.ToString());
    }

    [Theory]
    [InlineData("Invalid value 'all' for --missing-tables", "out.ts", "all")]
    [InlineData("--missing-tables only applies to TS or M2TS output.", "out.mkv", "supplement")]
    public async Task InvalidUseIsAnArgumentError(string message, string output, string mode)
    {
        var source = Output("source.ts");
        RepairCommandTests.WriteStream(source, 10, _ => true);
        var result = await RunAsync(ExitCodes.InvalidArguments, "cut", source, "--range", "1:2", "-o", Output(output),
            "--missing-tables", mode);
        Assert.Contains(message, result.Error);
        Assert.False(File.Exists(Output(output)));
    }

    private string Output(string name) => Path.Combine(_directory, name);

    private async Task<CLIRun> CutAsync(int expected, string output, bool frameAccurate, params string[] args)
    {
        var source = Output("source.ts");
        if (!File.Exists(source))
            WriteSourceWithoutLaterTables(source);
        return await RunAsync(expected, ["cut", source, "--range", frameAccurate ? "4.2:6" : "4:6", "-o", output,
            .. frameAccurate ? new[] { "--frame-accurate" } : [], .. args]);
    }

    /// <summary>复制素材，开头 64 KiB 之后的 PAT（PID 0）与 PMT 包改为空包，其余包不变。</summary>
    private static void WriteSourceWithoutLaterTables(string path)
    {
        var data = File.ReadAllBytes(FFmpegMediaFactAttribute.Sample);
        for (var offset = 64 * 1024 / 188 * 188; offset + 188 <= data.Length; offset += 188)
        {
            var pid = (data[offset + 1] & 0x1f) << 8 | data[offset + 2];
            if (pid is not (0 or PmtPid))
                continue;
            data.AsSpan(offset, 188).Fill(0xff);
            data[offset] = 0x47;
            data[offset + 1] = 0x1f;
            data[offset + 3] = 0x10;
        }
        File.WriteAllBytes(path, data);
    }

    private static List<int> FirstPids(string path, int count)
    {
        var data = File.ReadAllBytes(path);
        return Enumerable.Range(0, Math.Min(count, data.Length / 188))
            .Select(index => (data[index * 188 + 1] & 0x1f) << 8 | data[index * 188 + 2]).ToList();
    }

    private static int CountPackets(string path, int pid)
    {
        var data = File.ReadAllBytes(path);
        return Enumerable.Range(0, data.Length / 188)
            .Count(index => ((data[index * 188 + 1] & 0x1f) << 8 | data[index * 188 + 2]) == pid);
    }

    private static async Task<CLIRun> RunAsync(int expected, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var (previousOutput, previousError) = (Console.Out, Console.Error);
        Console.SetOut(output);
        Console.SetError(error);
        int code;
        try
        {
            code = await CommandLine.RunAsync([.. args, "--lang", "en-US", "--format", "json"], CancellationToken.None);
        }
        finally
        {
            Console.SetOut(previousOutput);
            Console.SetError(previousError);
        }
        var run = new CLIRun(output.ToString(), error.ToString());
        Assert.True(code == expected, $"exit {code}{Environment.NewLine}{run.Output}{run.Error}");
        return run;
    }

    private sealed record CLIRun(string Output, string Error);
}
