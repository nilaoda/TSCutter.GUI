using System.Text.Json;
using ModelContextProtocol.Protocol;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.Mcp;
using Xunit;

namespace TSCutter.CLI.Tests;

/// <summary>
/// cut --missing-tables：片段起点附近缺少节目表时，与桌面端导出前的四个选择相同——原样导出并提示、补充节目表、
/// 仅导出当前节目、停止；默认 auto 与提示的默认按钮相同，这份素材能补充，所以补充节目表。素材是 tools/prepare-test-media.py --group frameaccurate 生成的 H.264 TS，
/// 开头 64 KiB 之后的 PAT 与 PMT 包改为空包，剪辑起点附近只能从文件开头找回节目表。
/// MCP 的 export 工具用 missing_tables 参数提供同样的选择。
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
    public async Task DefaultSupplementsTheTablesAndSaysSo()
    {
        foreach (var frameAccurate in new[] { false, true })
        {
            var output = Output($"auto-{frameAccurate}.ts");
            var result = await CutAsync(ExitCodes.Success, output, frameAccurate);
            Assert.Contains("the PAT/PMT found near the cut are added to the start of the output", result.Error);
            var first = FirstPids(output, 4);
            Assert.True(first.IndexOf(0) is >= 0 and < 3 && first.Contains(PmtPid), string.Join(',', first));
        }
    }

    [FFmpegMediaFact]
    public async Task KeepWritesThePacketsUnchangedAndNamesTheFix()
    {
        foreach (var frameAccurate in new[] { false, true })
        {
            var output = Output($"keep-{frameAccurate}.ts");
            var result = await CutAsync(ExitCodes.Success, output, frameAccurate, "--missing-tables", "keep");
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

        // 节目表完整时默认处理不做任何改动，与原样导出逐字节相同。
        var automatic = Output("complete-auto.ts");
        var kept = Output("complete-keep.ts");
        await RunAsync(ExitCodes.Success, "cut", FFmpegMediaFactAttribute.Sample, "--range", "4:6", "-o", automatic);
        await RunAsync(ExitCodes.Success, "cut", FFmpegMediaFactAttribute.Sample, "--range", "4:6", "-o", kept,
            "--missing-tables", "keep");
        Assert.Equal(File.ReadAllBytes(kept), File.ReadAllBytes(automatic));
    }

    /// <summary>
    /// 节目表在起点之后约 2 MiB 才出现：智能剪辑直接补在开头，不提示；指定 keep 时原样写出。
    /// 关键帧单段导出不论怎样设置都逐字节复制。
    /// </summary>
    [FFmpegMediaFact]
    public async Task LateTablesAreAddedUnlessTheSourceTablesAreKept()
    {
        LoadFFmpeg();
        var source = Output("late.ts");
        WriteSourceWithLateTables(source);
        foreach (var frameAccurate in new[] { false, true })
        {
            var outputs = new List<string>();
            foreach (var mode in new[] { "auto", "keep" })
            {
                var output = Output($"late-{mode}-{frameAccurate}.ts");
                var result = await RunAsync(ExitCodes.Success, ["cut", source, "--range", frameAccurate ? "4.2:" : "4:", "-o", output,
                    .. frameAccurate ? new[] { "--frame-accurate" } : [], "--missing-tables", mode]);
                Assert.DoesNotContain("program tables", result.Error);
                outputs.Add(output);

                var points = Output($"late-{frameAccurate}.tscutpoints");
                var written = await CallAsync("write_clip_points", new
                {
                    path = source, output = points, precision = frameAccurate ? "frame" : "keyframe",
                    clips = new[] { new { start = frameAccurate ? 4.2 : 4 } }, overwrite = true
                });
                Assert.True(written.IsError != true, Text(written));
                output = Output($"late-mcp-{mode}-{frameAccurate}.ts");
                var exported = await CallAsync("export", new { file = points, output, missing_tables = mode });
                Assert.True(exported.IsError != true, Text(exported));
                Assert.DoesNotContain("program tables", Text(exported));
                outputs.Add(output);
            }
            foreach (var output in outputs)
            {
                var first = FirstPids(output, 4);
                Assert.Equal(frameAccurate && output.Contains("auto"), first.Contains(0) && first.Contains(PmtPid));
            }
            if (!frameAccurate)
                Assert.All(outputs, output => Assert.Equal(File.ReadAllBytes(outputs[0]), File.ReadAllBytes(output)));
        }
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

    /// <summary>
    /// MCP 导出：默认补充节目表并说明；keep 原样导出并说明可用的参数；补充或仅导出当前节目时开头写入节目表；
    /// 停止时不写出文件。
    /// </summary>
    [FFmpegMediaFact]
    public async Task McpExportFollowsMissingTables()
    {
        LoadFFmpeg();
        var source = Output("source.ts");
        WriteSourceWithoutLaterTables(source);
        foreach (var precision in new[] { "keyframe", "frame" })
        {
            var points = Output($"{precision}.tscutpoints");
            var written = await CallAsync("write_clip_points", new
            {
                path = source, output = points, precision,
                clips = new[] { new { start = precision == "frame" ? 4.2 : 4, end = 6 } }
            });
            Assert.True(written.IsError != true, Text(written));

            var automatic = Output($"mcp-auto-{precision}.ts");
            var result = await CallAsync("export", new { file = points, output = automatic });
            Assert.True(result.IsError != true, Text(result));
            Assert.Contains("the PAT/PMT found near the cut are added to the start of the output", Text(result));
            var start = FirstPids(automatic, 4);
            Assert.True(start.IndexOf(0) is >= 0 and < 3 && start.Contains(PmtPid), string.Join(',', start));

            var kept = Output($"mcp-keep-{precision}.ts");
            result = await CallAsync("export", new { file = points, output = kept, missing_tables = "keep" });
            Assert.True(result.IsError != true, Text(result));
            Assert.Contains("no complete program tables (PAT/PMT) were found near the start of the clip", Text(result));
            Assert.Contains("missing_tables supplement adds the PAT/PMT", Text(result));
            Assert.Equal(0, CountPackets(kept, 0));

            foreach (var mode in new[] { "supplement", "current-program" })
            {
                var output = Output($"mcp-{mode}-{precision}.ts");
                result = await CallAsync("export", new { file = points, output, missing_tables = mode });
                Assert.True(result.IsError != true, Text(result));
                var first = FirstPids(output, 4);
                Assert.True(first.IndexOf(0) is >= 0 and < 3 && first.Contains(PmtPid), $"{mode}: {string.Join(',', first)}");
            }

            var stopped = Output($"mcp-stop-{precision}.ts");
            result = await CallAsync("export", new { file = points, output = stopped, missing_tables = "stop" });
            Assert.True(result.IsError);
            Assert.Contains("missing_tables is stop; nothing was written", Text(result));
            Assert.False(File.Exists(stopped));
        }

        var mkv = Output("mcp-supplement.mkv");
        var invalid = await CallAsync("export",
            new { file = Output("keyframe.tscutpoints"), output = mkv, missing_tables = "supplement" });
        Assert.True(invalid.IsError);
        Assert.Equal("missing_tables other than auto and keep only applies to TS or M2TS output.", Text(invalid));
        Assert.False(File.Exists(mkv));

        // 默认处理不限制输出格式：TS 来源导出 MKV 照常写出。
        var automaticMkv = Output("mcp-auto.mkv");
        var exported = await CallAsync("export", new { file = Output("keyframe.tscutpoints"), output = automaticMkv });
        Assert.True(exported.IsError != true, Text(exported));
        Assert.True(File.Exists(automaticMkv));
    }

    private string Output(string name) => Path.Combine(_directory, name);

    private static Task<CallToolResult> CallAsync(string tool, object arguments) =>
        McpTools.CallToolAsync(tool, JsonSerializer.SerializeToElement(arguments).EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value.Clone()), CancellationToken.None);

    private static string Text(CallToolResult result) => string.Join('\n',
        result.Content.OfType<TextContentBlock>().Select(block => block.Text));

    private static void LoadFFmpeg()
    {
        FFmpegNativeBootstrapper.Configure(null, exclusive: false);
        try
        {
            FFmpegNativeBootstrapper.Initialize();
        }
        catch (FFmpegRuntimeException)
        {
        }
        Assert.Null(FFmpegNativeBootstrapper.Failure);
    }

    private async Task<CLIRun> CutAsync(int expected, string output, bool frameAccurate, params string[] args)
    {
        var source = Output("source.ts");
        if (!File.Exists(source))
            WriteSourceWithoutLaterTables(source);
        return await RunAsync(expected, ["cut", source, "--range", frameAccurate ? "4.2:6" : "4:6", "-o", output,
            .. frameAccurate ? new[] { "--frame-accurate" } : [], .. args]);
    }

    /// <summary>
    /// 切点前面紧挨着节目表、下一组很远：关键帧单段从前面的节目表开始复制，仍是来源中连续的一段；
    /// 不论怎样设置都不提示，也不补充。
    /// </summary>
    [FFmpegMediaFact]
    public async Task TablesRightBeforeTheCutAreCopiedInsteadOfAdded()
    {
        LoadFFmpeg();
        var plain = Output("plain.ts");
        await RunAsync(ExitCodes.Success, "cut", FFmpegMediaFactAttribute.Sample, "--range", "4:", "-o", plain);
        var original = File.ReadAllBytes(FFmpegMediaFactAttribute.Sample);
        var cut = original.AsSpan().IndexOf(File.ReadAllBytes(plain).AsSpan(0, 188 * 8));
        var source = Output("before.ts");
        WriteSourceWithLateTables(source, 3 * 1024 * 1024);
        var late = File.ReadAllBytes(source);
        var tables = Enumerable.Range(0, original.Length / 188).Select(index => original.AsSpan(index * 188, 188).ToArray())
            .Where(packet => ((packet[1] & 0x1f) << 8 | packet[2]) is 0 or PmtPid).Take(2).SelectMany(packet => packet).ToArray();
        byte[] data = [.. late[..cut], .. tables, .. late[cut..]];
        File.WriteAllBytes(source, data);
        var points = Output("before.tscutpoints");
        var written = await CallAsync("write_clip_points", new
        {
            path = source, output = points, precision = "keyframe", clips = new[] { new { start = 4 } }
        });
        Assert.True(written.IsError != true, Text(written));
        foreach (var mode in new[] { "auto", "keep", "stop" })
        {
            var output = Output($"before-{mode}.ts");
            var result = await RunAsync(ExitCodes.Success, "cut", source, "--range", "4:", "-o", output, "--missing-tables", mode);
            Assert.DoesNotContain("program tables", result.Error);
            Assert.Equal(data[cut..], File.ReadAllBytes(output));

            output = Output($"before-mcp-{mode}.ts");
            var exported = await CallAsync("export", new { file = points, output, missing_tables = mode });
            Assert.True(exported.IsError != true, Text(exported));
            Assert.DoesNotContain("program tables", Text(exported));
            Assert.Equal(data[cut..], File.ReadAllBytes(output));
        }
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

    /// <summary>开头 64 KiB 到约 5.5 秒之间没有 PAT 与 PMT，其后先是 <paramref name="gapBytes"/> 字节的空包，再恢复原来的节目表。</summary>
    private static void WriteSourceWithLateTables(string path, int gapBytes = 2 * 1024 * 1024)
    {
        WriteSourceWithoutLaterTables(path);
        var sparse = File.ReadAllBytes(path);
        var original = File.ReadAllBytes(FFmpegMediaFactAttribute.Sample);
        const int middle = 1700 * 188;
        var padding = new byte[188];
        padding.AsSpan().Fill(0xff);
        (padding[0], padding[1], padding[3]) = (0x47, 0x1f, 0x10);
        using var output = File.Create(path);
        output.Write(sparse.AsSpan(0, middle));
        for (var count = 0; count < gapBytes / 188; count++)
            output.Write(padding);
        output.Write(original.AsSpan(middle));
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
