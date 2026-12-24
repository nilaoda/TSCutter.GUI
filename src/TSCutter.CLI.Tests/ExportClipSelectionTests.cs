using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol.Protocol;
using TSCutter.Core.Editing;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.Mcp;
using Xunit;

namespace TSCutter.CLI.Tests;

/// <summary>
/// 查看工程与按序号、名称选择片段导出：project 列出时间线上每个片段；export 的 --clip、--name 取代保存的选择，
/// --clip all 选择全部片段，--separate 每个片段、--by-name 每个名称各写一个文件，未选择时使用工程中勾选的片段，出错时一个文件都不写；MCP 的 read_project 与 export 共用同一套规则。
/// 素材为生成的单视频轨 TS，每帧一个包，关键帧剪辑不需要 FFmpeg。
/// </summary>
[Collection(nameof(ConsoleCollection))]
public sealed class ExportClipSelectionTests : IDisposable
{
    private const int FrameCount = 100;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"tscutter-clipselect-{Guid.NewGuid():N}");

    public ExportClipSelectionTests()
    {
        Directory.CreateDirectory(_directory);
        RepairCommandTests.WriteStream(Source, FrameCount, _ => true);
    }

    private string Source => Path.Combine(_directory, "source.ts");

    private string OutputFolder => Directory.CreateDirectory(Path.Combine(_directory, "out")).FullName;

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

    /// <summary>四个片段（以帧计，含起点不含终点）：两个“Ep2”、一个“Ep1”和一个没有名称的片段；工程中只选中第 2 个。</summary>
    private static readonly (string Name, int First, int End)[] Clips = [("Ep2", 60, 70), ("Ep1", 10, 20), ("Ep2", 80, 90), ("", 30, 40)];

    private string WriteProject(ClipListMode mode = ClipListMode.Keep, ClipCutMode cut = ClipCutMode.KeyFrame)
    {
        var project = new CutterProject
        {
            Version = 7,
            ClipMode = mode,
            CutMode = cut,
            Source = CutterProjectFile.Snapshot(Source, [0, new FileInfo(Source).Length]),
            Clips = [.. Clips.Select((clip, index) => new ProjectClip
            {
                Name = clip.Name, Notes = index == 0 ? "opening" : "",
                StartTime = clip.First / 25.0, EndTime = (clip.End - 1) / 25.0,
                StartPts = clip.First * 3600, EndPts = (clip.End - 1) * 3600,
                StartPosition = Position(clip.First), EndPosition = Position(clip.End),
                IsSelected = index == 1, NeedsBoundaryReview = index == 0
            })]
        };
        var path = Path.Combine(_directory, "night.tscut");
        File.WriteAllText(path, CutterProjectFile.Serialize(project));
        return path;
    }

    // 开头是 PAT 和 PMT 两个包，之后第 n 帧在第 n + 2 个包。
    private static long Position(int frame) => 188L * (frame + 2);

    private static int[] Frames(params int[] clips) =>
        [.. clips.SelectMany(clip => Enumerable.Range(Clips[clip - 1].First, Clips[clip - 1].End - Clips[clip - 1].First)).Order()];

    /// <summary>输出中各视频包写入的帧号。</summary>
    private static int[] FramesIn(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var frames = new List<int>();
        for (var offset = 0; offset + 188 <= bytes.Length; offset += 188)
        {
            var packet = bytes.AsSpan(offset, 188);
            if ((packet[1] & 0x40) != 0 && packet[4] == 0 && packet[5] == 0 && packet[6] == 1 && packet[7] == 0xE0)
                frames.Add(BinaryPrimitives.ReadInt32BigEndian(packet.Slice(4 + 14, sizeof(int))));
        }
        return [.. frames.Order()];
    }

    [Theory]
    [InlineData("3", 3, 3)]
    [InlineData(" 2 - 5 ", 2, 5)]
    [InlineData("1,3-4", 1, 4)]
    public void ClipNumbersAcceptNumbersListsAndRanges(string value, int first, int last)
    {
        Assert.True(ProjectExportPlanner.TryParseClipNumbers(value, out var ranges));
        Assert.Equal(first, ranges[0].First);
        Assert.Equal(last, ranges[^1].Last);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("3-2")]
    [InlineData("1,,2")]
    [InlineData("1-")]
    [InlineData("-2")]
    [InlineData("a")]
    [InlineData("+1")]
    public void InvalidClipNumbersAreRejected(string value) => Assert.False(ProjectExportPlanner.TryParseClipNumbers(value, out _));

    [Fact]
    public async Task ProjectListsEveryTimelineClipWithItsNumber()
    {
        var project = WriteProject();
        foreach (var args in new[] { new[] { "project", project }, ["export", project] })
        {
            var rows = (await RunAsync(ExitCodes.Success, args)).Output.Report().Rows("timeline_clips").ToArray();
            Assert.Equal([1, 2, 3, 4], rows.Select(row => (int)row.Number("clip")));
            Assert.Equal(["Ep2", "Ep1", "Ep2", ""], rows.Select(row => row.Text("name")));
            Assert.Equal([false, true, false, false], rows.Select(row => row.GetProperty("selected").GetBoolean()));
            Assert.Equal([true, false, false, false], rows.Select(row => row.GetProperty("needs_review").GetBoolean()));
            Assert.Equal("opening", rows[0].Text("notes"));
            Assert.Equal(2.4, rows[0].GetProperty("start").GetDouble(), 6);
            Assert.Equal(2.76, rows[0].GetProperty("end").GetDouble(), 6);
            Assert.Equal(60 * 3600, rows[0].GetProperty("start_pts").GetInt64());
            Assert.Equal(69 * 3600, rows[0].GetProperty("end_pts").GetInt64());
        }
    }

    [Fact]
    public async Task ByNameWritesOneFilePerNameInSourceOrder()
    {
        var project = WriteProject();
        var folder = OutputFolder;
        var items = (await RunAsync(ExitCodes.Success, "export", project, "--by-name", "--clip", "all", "--output-dir", folder))
            .Output.Report().Rows("items").ToArray();

        var unnamed = ClipOutputNaming.Generate(ClipOutputNaming.DefaultTemplate, Source, "", 4, 30 / 25.0, 39 / 25.0, "ts");
        Assert.Equal(["Ep1.ts", unnamed, "Ep2.ts"], items.Select(item => Path.GetFileName(item.Text("output"))));
        Assert.Equal([[2], [4], [1, 3]], items.Select(item => item.Rows("clips").Select(clip => clip.GetInt32()).ToArray()));
        Assert.Equal(Frames(2), FramesIn(Path.Combine(folder, "Ep1.ts")));
        Assert.Equal(Frames(4), FramesIn(Path.Combine(folder, unnamed)));
        Assert.Equal(Frames(1, 3), FramesIn(Path.Combine(folder, "Ep2.ts")));

        // 按名称写出的文件与用 -o --name 合并导出同一名称的结果相同。
        var merged = Path.Combine(_directory, "merged.ts");
        await RunAsync(ExitCodes.Success, "export", project, "-o", merged, "--name", "Ep2");
        Assert.Equal(File.ReadAllBytes(merged), File.ReadAllBytes(Path.Combine(folder, "Ep2.ts")));
    }

    [Fact]
    public async Task SeparateNamesEachFileLikeTheDesktopApp()
    {
        var project = WriteProject();
        var folder = OutputFolder;
        var items = (await RunAsync(ExitCodes.Success, "export", project, "--separate", "--clip", "2,4", "--output-dir", folder))
            .Output.Report().Rows("items").ToArray();
        var names = new[] { (Clip: 2, Name: "Ep1"), (Clip: 4, Name: "") }.Select(entry => ClipOutputNaming.Generate(
            ClipOutputNaming.DefaultTemplate, Source, entry.Name, entry.Clip, Clips[entry.Clip - 1].First / 25.0,
            (Clips[entry.Clip - 1].End - 1) / 25.0, "ts")).ToArray();
        Assert.Equal(names, items.Select(item => Path.GetFileName(item.Text("output"))));
        Assert.Equal(Frames(2), FramesIn(Path.Combine(folder, names[0])));
        Assert.Equal(Frames(4), FramesIn(Path.Combine(folder, names[1])));
    }

    [Fact]
    public async Task ClipsAndNamesReplaceTheSavedSelection()
    {
        var project = WriteProject();
        var selected = Path.Combine(_directory, "selected.ts");
        await RunAsync(ExitCodes.Success, "export", project, "-o", selected);
        Assert.Equal(Frames(2), FramesIn(selected));

        var chosen = Path.Combine(_directory, "chosen.ts");
        var report = (await RunAsync(ExitCodes.Success, "export", project, "-o", chosen, "--clip", "4", "--name", "Ep2"))
            .Output.Report();
        Assert.Equal(3, report.Rows("requested").Count());
        Assert.Equal(Frames(1, 3, 4), FramesIn(chosen));
    }

    /// <summary>三种写出方式未选择片段时都只使用工程中勾选的片段，--clip all 使用全部片段。</summary>
    [Theory]
    [InlineData("--separate")]
    [InlineData("--by-name")]
    public async Task FilesUseTheCheckedClipsUnlessAllAreChosen(string mode)
    {
        var project = WriteProject();
        var folder = OutputFolder;
        var items = (await RunAsync(ExitCodes.Success, "export", project, mode, "--output-dir", folder))
            .Output.Report().Rows("items").ToArray();
        Assert.Equal(Frames(2), FramesIn(Assert.Single(items).Text("output")));

        var all = Path.Combine(_directory, "all.ts");
        await RunAsync(ExitCodes.Success, "export", project, "-o", all, "--clip", "ALL");
        Assert.Equal(Frames(1, 2, 3, 4), FramesIn(all));
    }

    /// <summary>没有注明勾选含义的旧工程：只选中一个时改为全部参与导出，选中多个时保持不变。</summary>
    [Fact]
    public void OlderProjectsWithOneSelectedClipExportEveryClip()
    {
        var saved = File.ReadAllText(WriteProject());
        Assert.Contains("\"SelectionMeansExport\": true", saved);
        Assert.Equal([false, true, false, false], Selected(saved));

        var older = saved.Replace("\"SelectionMeansExport\": true", "\"SelectionMeansExport\": false");
        Assert.All(Selected(older), Assert.True);
        older = new Regex("\"IsSelected\": false").Replace(older, "\"IsSelected\": true", 1);
        Assert.Equal([true, true, false, false], Selected(older));

        static bool[] Selected(string json) => [.. CutterProjectFile.Deserialize(json, out _).Clips.Select(clip => clip.IsSelected)];
    }

    [Theory]
    [InlineData(ExitCodes.InvalidArguments, "There is no clip 5; the project has 4 clips.", "-o", "{out}", "--clip", "2,5")]
    [InlineData(ExitCodes.InvalidArguments, "No clip is named \"Ep9\". Clip names in the project: Ep2, Ep1", "-o", "{out}",
        "--name", "Ep9")]
    [InlineData(ExitCodes.InvalidArguments, "Use only one of -o/--output, --queue, --separate and --by-name.", "-o", "{out}",
        "--by-name", "--output-dir", "{dir}")]
    [InlineData(ExitCodes.InvalidArguments, "--separate and --by-name need --output-dir.", "--separate")]
    [InlineData(ExitCodes.InvalidArguments, "--clip and --name choose timeline clips and do not apply to --queue.", "--queue",
        "--clip", "1")]
    [InlineData(ExitCodes.InvalidArguments, "--name needs -o/--output, --queue, --separate or --by-name.", "--name", "Ep1")]
    [InlineData(ExitCodes.InvalidArguments, "Invalid clip number \"0\"", "-o", "{out}", "--clip", "0")]
    [InlineData(ExitCodes.InvalidArguments, "--name needs a clip name.", "-o", "{out}", "--name", " ")]
    public async Task InvalidChoicesWriteNothing(int code, string message, params string[] args)
    {
        var project = WriteProject();
        var result = await RunAsync(code, ["export", project, .. args.Select(arg =>
            arg.Replace("{out}", Path.Combine(_directory, "out.ts")).Replace("{dir}", _directory))]);
        Assert.Contains(message, result.Error);
        Assert.Equal(["night.tscut", "source.ts"], Directory.EnumerateFileSystemEntries(_directory).Select(Path.GetFileName).Order());
    }

    [Fact]
    public async Task FilesNeedKeepModeAndFreeTargets()
    {
        var remove = WriteProject(ClipListMode.Remove);
        var folder = OutputFolder;
        var result = await RunAsync(ExitCodes.InvalidArguments, "export", remove, "--by-name", "--output-dir", folder);
        Assert.Contains("only apply to projects that keep their clips", result.Error);

        // 任何一个目标已存在时一个文件都不写；--overwrite 时全部写出。
        var project = WriteProject();
        File.WriteAllText(Path.Combine(folder, "Ep2.ts"), "existing");
        await RunAsync(ExitCodes.FileError, "export", project, "--by-name", "--clip", "all", "--output-dir", folder);
        Assert.Equal(["Ep2.ts"], Directory.EnumerateFiles(folder).Select(Path.GetFileName));
        await RunAsync(ExitCodes.Success, "export", project, "--by-name", "--clip", "all", "--output-dir", folder, "--overwrite");
        Assert.Equal(3, Directory.EnumerateFiles(folder).Count());
        Assert.Equal(Frames(1, 3), FramesIn(Path.Combine(folder, "Ep2.ts")));
    }

    /// <summary>
    /// 帧精确导出需要 FFmpeg：加载不了时报告原因并以运行库错误退出，不写出文件。另起进程运行，避免影响本进程已加载的 FFmpeg。
    /// </summary>
    [Fact]
    public async Task ExportWithoutFFmpegReportsTheRuntimeError()
    {
        var project = WriteProject(cut: ClipCutMode.FrameAccurate);
        var output = Path.Combine(_directory, "exact.ts");
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,
            OperatingSystem.IsWindows() ? "tscutter.exe" : "tscutter"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "export", project, "-o", output, "--ffmpeg-root", OutputFolder, "--lang", "en-US" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardOutput.ReadToEndAsync();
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

        Assert.Equal(ExitCodes.FFmpegRuntimeError, process.ExitCode);
        Assert.StartsWith("No FFmpeg 9 runtime in", (await error).TrimStart());
        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task McpReadsProjectsAndExportsByName()
    {
        var project = WriteProject();
        var listed = await CallAsync("read_project", new { file = project });
        Assert.True(listed.IsError != true, Text(listed));
        Assert.Contains("Timeline clips", Text(listed));
        Assert.Matches(@"  2\. Ep1  00:00:00\.400 \(pts 36000\) – 00:00:00\.760 \(pts 68400\) \[selected\]", Text(listed));
        Assert.Contains("  4. (no name)", Text(listed));
        Assert.Contains("Notes: opening", Text(listed));

        var folder = OutputFolder;
        var exported = await CallAsync("export", new { file = project, output = folder, mode = "by_name", names = new[] { "Ep2" } });
        Assert.True(exported.IsError != true, Text(exported));
        Assert.StartsWith($"Exported 1 file(s) to {folder}.", Text(exported));
        Assert.Equal(Frames(1, 3), FramesIn(Path.Combine(folder, "Ep2.ts")));

        var single = Path.Combine(_directory, "one.ts");
        var merged = await CallAsync("export", new { file = project, output = single, clips = "2-3" });
        Assert.True(merged.IsError != true, Text(merged));
        Assert.Equal(Frames(2, 3), FramesIn(single));

        // 未指定片段时只写出勾选的片段，并说明漏下几个；all 写出全部。
        var part = Directory.CreateDirectory(Path.Combine(_directory, "part")).FullName;
        var left = await CallAsync("export", new { file = project, output = part, mode = "by_name" });
        Assert.Contains("3 clips are not selected for export", Text(left));
        Assert.Equal(["Ep1.ts"], Directory.EnumerateFiles(part).Select(Path.GetFileName));
        var every = await CallAsync("export", new { file = project, output = part, mode = "by_name", clips = "all", overwrite = true });
        Assert.StartsWith($"Exported 3 file(s) to {part}.", Text(every));
        Assert.DoesNotContain("not selected for export", Text(every));

        (object Arguments, string Message)[] cases =
        [
            (new { file = project, output = folder, mode = "all" }, "mode must be merge, separate or by_name"),
            (new { file = project, output = single, mode = "separate" }, "output must be an existing folder"),
            (new { file = project, output = single, clips = "0" }, "clips must be numbers from 1"),
            (new { file = project, output = single, names = "Ep1" }, "names must be an array of strings."),
            (new { file = project, output = single, names = new[] { " " } }, "names must not contain an empty name."),
            (new { file = project, output = folder, mode = "separate", clips = "7" }, "There is no clip 7"),
            (new { file = Source, output = single }, "file must be a project")
        ];
        foreach (var (arguments, message) in cases)
        {
            var result = await CallAsync(arguments == cases[^1].Arguments ? "read_project" : "export", arguments);
            Assert.True(result.IsError, Text(result));
            Assert.Contains(message, Text(result));
        }
    }

    private static Task<CallToolResult> CallAsync(string tool, object arguments) =>
        McpTools.CallToolAsync(tool, JsonSerializer.SerializeToElement(arguments).EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value.Clone()), CancellationToken.None);

    private static string Text(CallToolResult result) => string.Join('\n',
        result.Content.OfType<TextContentBlock>().Select(block => block.Text));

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
