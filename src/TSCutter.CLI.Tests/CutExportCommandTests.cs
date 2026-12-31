using System.Text.Json;
using System.Text.Json.Nodes;
using TSCutter.Core.Discs;
using TSCutter.Core.Editing;
using Xunit;

namespace TSCutter.CLI.Tests;

/// <summary>
/// 在进程内运行 cut 与 export：参数错误在读取输入之前报告且不创建文件；队列导出中途取消时保留已完成的项目，
/// 只清理当前项目的半成品，工程文件不变。素材为生成的单视频轨 TS，关键帧 TS 队列不需要 FFmpeg。
/// </summary>
[Collection(nameof(ConsoleCollection))]
public sealed class CutExportCommandTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"tscutter-cutexport-{Guid.NewGuid():N}");

    public CutExportCommandTests() => Directory.CreateDirectory(_directory);

    private string Source => Path.Combine(_directory, "source.ts");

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

    [Theory]
    [InlineData("-1:5")]
    [InlineData("5:3")]
    [InlineData("3:3")]
    [InlineData(":5")]
    [InlineData("NaN:5")]
    [InlineData("1:Infinity")]
    [InlineData("1,5:3")]
    [InlineData("1:2:3")]
    [InlineData("abc")]
    public async Task InvalidRangesAreRejectedBeforeReadingTheInput(string range)
    {
        RepairCommandTests.WriteStream(Source, 10, _ => true);
        var result = await RunAsync(ExitCodes.InvalidArguments, "cut", Source, Output("out.ts"), "--range", "1:2",
            "--range=" + range, "--remove");
        Assert.Contains("Invalid range", result.Error);
        AssertOnlyFiles("source.ts");
    }

    [Theory]
    [InlineData("Use either --range or --points.", "cut", "{source}", "-o", "{out}")]
    [InlineData("Use either --range or --points.", "cut", "{source}", "-o", "{out}", "--range", "1:2", "--points", "{points}")]
    [InlineData("Use either --range or --points.", "cut", "{source}", "-o", "{out}", "--remove")]
    [InlineData("--remove only applies to --range", "cut", "{source}", "-o", "{out}", "--points", "{points}", "--remove")]
    [InlineData("--range needs -o/--output.", "cut", "{source}", "--range", "1:2")]
    [InlineData("Use only one of -o/--output, --queue, --separate and --by-name.", "export", "{project}", "-o", "{out}", "--queue")]
    [InlineData("--output-dir only applies to --queue, --separate and --by-name.", "export", "{project}", "-o", "{out}", "--output-dir", "{dir}")]
    [InlineData("--remove", "export", "{project}", "-o", "{out}", "--remove")]
    [InlineData("--remove-null-packets needs -o/--output.", "cut", "{source}", "--remove-null-packets")]
    [InlineData("--zero-start-time needs -o/--output, --queue, --separate or --by-name.", "export", "{project}", "--zero-start-time")]
    [InlineData("--zero-start-time only applies to TS and M2TS output.", "cut", "{source}", "-o", "{out}.mkv", "--range", "1:2",
        "--zero-start-time", "--remove-null-packets")]
    [InlineData("--remove-stuffing-packets only applies to 188-byte TS output", "cut", "{source}", "-o", "{out}.m2ts",
        "--range", "1:2", "--remove-stuffing-packets")]
    [InlineData("sources other than TS can also use .mov, .m4v or .webm.", "cut", "{source}", "-o", "{out}.mov", "--range", "1:2")]
    [InlineData("--frame-accurate only applies to --range", "cut", "{source}", "-o", "{out}", "--points", "{points}",
        "--frame-accurate")]
    [InlineData("Unrecognized command or argument: --frame-accurate", "export", "{project}", "-o", "{out}", "--frame-accurate")]
    public async Task ConflictingModesAreRejectedWithoutWritingAnything(string message, params string[] args)
    {
        RepairCommandTests.WriteStream(Source, 10, _ => true);
        File.WriteAllText(Output("points.tscutpoints"), "{}");
        File.WriteAllText(Output("project.tscut"), "{}");
        var result = await RunAsync(ExitCodes.InvalidArguments, args.Select(arg => arg
            .Replace("{source}", Source).Replace("{out}", Output("out.ts"))
            .Replace("{points}", Output("points.tscutpoints")).Replace("{project}", Output("project.tscut"))
            .Replace("{dir}", _directory)).ToArray());
        Assert.Contains(message, result.Error);
        AssertOnlyFiles("source.ts", "points.tscutpoints", "project.tscut");
    }

    [Fact]
    public async Task OfflineSummaryCountsJoinerEntriesSeparatelyFromQueuedExports()
    {
        RepairCommandTests.WriteStream(Source, 100, _ => true);
        var legacyPath = QueueProject(Source, new FileInfo(Source).Length);
        var projectPath = Output("joiner.tscut");
        var project = new CutterProject { Version = 7, Joiner = JoinerWithSource(Source) };
        File.WriteAllText(projectPath, CutterProjectFile.Serialize(project));
        await RunAsync(ExitCodes.InvalidInput, "export", projectPath, "--queue");

        File.Delete(Source);
        var legacy = (await RunAsync(ExitCodes.Success, "export", legacyPath)).Output.Report();
        Assert.Equal(0, legacy.Number("joiner_entries"));
        Assert.Single(legacy.Rows("queue"));
        var summary = (await RunAsync(ExitCodes.Success, "export", projectPath)).Output.Report();
        Assert.Equal(1, summary.Number("joiner_entries"));
        Assert.Empty(summary.Rows("queue"));
    }

    [Fact]
    public async Task DiscProjectsShowTheirTitleAndKeepTheirFormat()
    {
        var disc = Output("movie");
        var project = Output("disc.tscut");
        WriteDiscProject(project, disc);
        var report = (await RunAsync(ExitCodes.Success, "project", project)).Output.Report();
        Assert.Equal(("dvd", 2), (report.GetProperty("disc").GetProperty("type").GetString(), report.GetProperty("disc").GetProperty("title").GetInt32()));
        Assert.True(report.GetProperty("source_available").GetBoolean());
        Assert.Contains(".vob", (await RunAsync(ExitCodes.InvalidArguments, "export", project, "-o", Output("a.mkv"))).Error);

        Directory.Delete(disc, recursive: true);
        report = (await RunAsync(ExitCodes.Success, "project", project)).Output.Report();
        Assert.False(report.GetProperty("source_available").GetBoolean());
        Assert.Contains(disc, (await RunAsync(ExitCodes.FileError, "export", project, "-o", Output("a.vob"))).Error);
        AssertOnlyFiles("disc.tscut");
    }

    /// <summary>写出来源为 DVD 文件夹的工程；文件夹只有结构，不能播放。</summary>
    internal static void WriteDiscProject(string path, string disc)
    {
        var structure = Directory.CreateDirectory(Path.Combine(disc, "VIDEO_TS")).FullName;
        File.WriteAllBytes(Path.Combine(structure, "VIDEO_TS.IFO"), new byte[2048]);
        File.WriteAllBytes(Path.Combine(structure, "VTS_01_1.VOB"), new byte[20_000]);
        var project = new CutterProject
        {
            Version = 9,
            Source = new ProjectSource
            {
                Path = disc, Disc = ProjectDisc.From(new DiscInput(DiscKind.Dvd, disc, 2, 1, TimeSpan.FromSeconds(60), []))
            },
            RemuxSettings = new RemuxExportSettings { Container = "vob", StreamIndices = [0] },
            Clips = [new ProjectClip { StartTime = 1, EndTime = 5, StartPosition = 14, EndPosition = 14, IsSelected = true }]
        };
        CutterProjectFile.PopulateSources(project);
        project.AttachDiscs();
        File.WriteAllText(path, CutterProjectFile.Serialize(project));
    }

    [Fact]
    public async Task TimelineAndRedirectedQueueCannotOverwriteAJoinerSource()
    {
        RepairCommandTests.WriteStream(Source, 100, _ => true);
        var folder = Directory.CreateDirectory(Output("inputs")).FullName;
        var joinerSource = Path.Combine(folder, "a.ts");
        RepairCommandTests.WriteStream(joinerSource, 50, _ => true);
        var original = File.ReadAllBytes(joinerSource);
        var projectPath = QueueProject(Source, new FileInfo(Source).Length);
        var project = CutterProjectFile.Deserialize(File.ReadAllText(projectPath), out _);
        project.Version = 7;
        project.Source = project.Queue[0].Source;
        project.Clips = [new ProjectClip { EndPosition = 188 * 20, EndTime = 1, IsSelected = true }];
        project.Joiner = JoinerWithSource(joinerSource);
        File.WriteAllText(projectPath, CutterProjectFile.Serialize(project));

        var timeline = await RunAsync(ExitCodes.FileError, "export", projectPath, "-o", joinerSource, "--overwrite");
        Assert.Contains("different file", timeline.Error);
        var queue = await RunAsync(ExitCodes.FileError, "export", projectPath, "--queue", "--output-dir", folder, "--overwrite");
        Assert.Contains("different file", queue.Error);
        Assert.Equal(original, File.ReadAllBytes(joinerSource));

        var result = await RunAsync(ExitCodes.Success, "export", projectPath, "--queue");
        Assert.Equal(Output("a.ts"), Assert.Single(result.Output.Report().Rows("items")).Text("output"));
    }

    private static ProjectJoiner JoinerWithSource(string path) => new()
    {
        Entries =
        [
            new ProjectJoinerItem
            {
                Source = CutterProjectFile.Snapshot(path),
                Ranges =
                [
                    new KeptRange(new KeptBoundary(0, 0, 0), new KeptBoundary(0.4, 36_000, 188 * 10)),
                    new KeptRange(new KeptBoundary(0.8, 72_000, 188 * 20), null)
                ]
            }
        ]
    };

    [Fact]
    public async Task OverwriteReplacesAnExistingQueueTarget()
    {
        RepairCommandTests.WriteStream(Source, 2000, _ => true);
        var project = new CutterProject
        {
            Version = 6,
            Queue =
            [
                new ProjectQueueItem
                {
                    ClipIndex = 1, GeneratedFileName = "first.ts", OutputFilePath = Output("first.ts"),
                    StartPosition = 0, EndPosition = 188 * 1000, StartTime = 1, EndTime = 2
                }
            ]
        };
        project.Queue[0].Source = CutterProjectFile.Snapshot(Source, [0, 188 * 1000]);
        var projectPath = Output("queue.tscut");
        File.WriteAllText(projectPath, JsonSerializer.Serialize(project, CutterJsonContext.Default.CutterProject));
        File.WriteAllText(Output("first.ts"), "existing");

        Assert.Contains("add --overwrite", (await RunAsync(ExitCodes.FileError, "export", projectPath, "--queue")).Error);
        Assert.Equal("existing", File.ReadAllText(Output("first.ts")));

        await RunAsync(ExitCodes.Success, "export", projectPath, "--queue", "--overwrite");
        Assert.Equal(File.ReadAllBytes(Source).AsSpan(0, 188 * 1000).ToArray(), File.ReadAllBytes(Output("first.ts")));
        AssertOnlyFiles("source.ts", "queue.tscut", "first.ts");
    }

    [Fact]
    public async Task OverwriteReplacesAnExistingByteRangeTargetButNeverTheInputOrAFolder()
    {
        RepairCommandTests.WriteStream(Source, 20, _ => true);
        var input = File.ReadAllBytes(Source);
        File.WriteAllText(Output("out.ts"), "existing");
        Directory.CreateDirectory(Output("folder"));
        string[] range = ["--start-byte", "0", "--end-byte", "940"];

        Assert.Contains("add --overwrite", (await RunAsync(ExitCodes.FileError,
            ["copy-range", Source, "-o", Output("out.ts"), .. range])).Error);
        Assert.Contains("different file", (await RunAsync(ExitCodes.FileError,
            ["copy-range", Source, "-o", Source, .. range, "--overwrite"])).Error);
        Assert.Contains("is a folder", (await RunAsync(ExitCodes.FileError,
            ["copy-range", Source, "-o", Output("folder"), .. range, "--overwrite"])).Error);
        Assert.Equal("existing", File.ReadAllText(Output("out.ts")));

        await RunAsync(ExitCodes.Success, ["copy-range", Source, "-o", Output("out.ts"), .. range, "--overwrite"]);
        Assert.Equal(input.AsSpan(0, 940).ToArray(), File.ReadAllBytes(Output("out.ts")));
        Assert.Equal(input, File.ReadAllBytes(Source));
        AssertOnlyFiles("source.ts", "out.ts", "folder");
    }

    [Theory]
    [InlineData("--overwrite needs -o/--output.", "cut", "{source}", "--overwrite")]
    [InlineData("--overwrite needs -o/--output.", "copy-range", "{source}", "--overwrite")]
    [InlineData("--overwrite needs -o/--output, --queue, --separate or --by-name.", "export", "{project}", "--overwrite")]
    [InlineData("--overwrite only applies to -o/--output.", "remux", "-i", "{source}", "--overwrite")]
    public async Task OverwriteWithoutAnOutputIsRejected(string message, params string[] args)
    {
        RepairCommandTests.WriteStream(Source, 10, _ => true);
        File.WriteAllText(Output("project.tscut"), "{}");
        var result = await RunAsync(ExitCodes.InvalidArguments, args.Select(arg => arg
            .Replace("{source}", Source).Replace("{project}", Output("project.tscut"))).ToArray());
        Assert.Contains(message, result.Error);
        AssertOnlyFiles("source.ts", "project.tscut");
    }

    [Fact]
    public async Task OverwriteReplacesAnExistingEditTarget()
    {
        RepairCommandTests.WriteStream(Source, 20, _ => true);
        File.WriteAllText(Output("out.ts"), "existing");
        string[] edit = ["edit", Source, "-o", Output("out.ts"), "--map-pid", "0x0101=0x0201"];

        Assert.Contains("add --overwrite", (await RunAsync(ExitCodes.FileError, edit)).Error);
        Assert.Equal("existing", File.ReadAllText(Output("out.ts")));
        await RunAsync(ExitCodes.Success, [.. edit, "--overwrite"]);
        Assert.Equal(0x47, File.ReadAllBytes(Output("out.ts"))[0]);
        AssertOnlyFiles("source.ts", "out.ts");
    }

    [Fact]
    public async Task CancellingAQueueKeepsFinishedItemsAndRemovesOnlyThePartialOne()
    {
        // 第 2 项复制整个大文件，使写出持续到观察到目标文件之后。
        RepairCommandTests.WriteStream(Source, 500_000, _ => true);
        var length = new FileInfo(Source).Length;
        var project = new CutterProject
        {
            Version = 6,
            Queue = [Item(1, "first.ts", 0, 188 * 1000), Item(2, "second.ts", 0, length)]
        };
        var snapshot = CutterProjectFile.Snapshot(Source,
            project.Queue.SelectMany(item => new[] { item.StartPosition, item.EndPosition }));
        foreach (var item in project.Queue)
            item.Source = snapshot;
        var projectPath = Output("queue.tscut");
        File.WriteAllText(projectPath, JsonSerializer.Serialize(project, CutterJsonContext.Default.CutterProject));
        var saved = File.ReadAllBytes(projectPath);

        using var cancellation = new CancellationTokenSource();
        using var watcher = new FileSystemWatcher(_directory, "second.ts");
        watcher.Created += (_, _) => cancellation.Cancel();
        watcher.EnableRaisingEvents = true;
        var result = await RunAsync(ExitCodes.Cancelled, cancellation.Token, "export", projectPath, "--queue");

        Assert.True(cancellation.IsCancellationRequested);
        Assert.Contains("Cancelled.", result.Error);
        var items = result.Output.Report().Rows("items").ToArray();
        Assert.Contains(items, item => item.Number("index") == 1 && item.Text("state") == "done" &&
            item.Text("output") == Output("first.ts"));
        Assert.Contains(items, item => item.Number("index") == 2 && item.Text("state") == "failed" &&
            item.Text("output") == Output("second.ts"));
        Assert.Equal(File.ReadAllBytes(Source).AsSpan(0, 188 * 1000).ToArray(), File.ReadAllBytes(Output("first.ts")));
        Assert.Equal(saved, File.ReadAllBytes(projectPath));
        if (OperatingSystem.IsWindows())
            AssertOnlyFiles("source.ts", "queue.tscut", "first.ts");
        else
        {
            Assert.Contains(Output("second.ts"), result.Error);
            AssertOnlyFiles("source.ts", "queue.tscut", "first.ts", "second.ts");
        }

        ProjectQueueItem Item(int index, string name, long start, long end) => new()
        {
            ClipIndex = index, GeneratedFileName = name, OutputFilePath = Output(name),
            StartPosition = start, EndPosition = end, StartTime = index, EndTime = index + 1
        };
    }

    [Fact]
    public async Task QueuedTargetsThatExistOrCollideStopTheWholeQueue()
    {
        RepairCommandTests.WriteStream(Source, 100, _ => true);
        var nested = Path.Combine(Directory.CreateDirectory(Output("sub")).FullName, "a.ts");
        var project = new CutterProject
        {
            Version = 6,
            Queue =
            [
                new ProjectQueueItem
                {
                    ClipIndex = 1, GeneratedFileName = "a.ts", OutputFilePath = Output("a.ts"),
                    StartPosition = 0, EndPosition = 188 * 20, EndTime = 1
                },
                new ProjectQueueItem
                {
                    ClipIndex = 2, GeneratedFileName = "a.ts", OutputFilePath = nested,
                    StartPosition = 188 * 20, EndPosition = 188 * 40, StartTime = 1, EndTime = 2
                }
            ]
        };
        var snapshot = CutterProjectFile.Snapshot(Source, [0, 188 * 20, 188 * 40]);
        foreach (var item in project.Queue)
            item.Source = snapshot;
        var projectPath = Output("queue.tscut");
        File.WriteAllText(projectPath, JsonSerializer.Serialize(project, CutterJsonContext.Default.CutterProject));

        // 两项写到同一文件夹时文件名相同：整次拒绝。
        var exports = Directory.CreateDirectory(Output("exports")).FullName;
        var collision = await RunAsync(ExitCodes.InvalidArguments, "export", projectPath, "--queue", "--output-dir", exports);
        Assert.Contains("a.ts", collision.Error);
        Assert.Empty(Directory.EnumerateFileSystemEntries(exports));

        // 第 2 项的目标已存在：第 1 项也不写出，已有文件不变。
        File.WriteAllText(nested, "existing");
        var existing = await RunAsync(ExitCodes.FileError, "export", projectPath, "--queue");
        Assert.Contains(nested, existing.Error);
        Assert.False(File.Exists(Output("a.ts")));
        Assert.Equal("existing", File.ReadAllText(nested));

        File.Delete(nested);
        // 合成素材只在开头有节目表，第 2 项原样导出才能与源字节对比。
        var done = await RunAsync(ExitCodes.Success, "export", projectPath, "--queue", "--missing-tables", "keep");
        var source = File.ReadAllBytes(Source);
        Assert.Equal(source.AsSpan(0, 188 * 20).ToArray(), File.ReadAllBytes(Output("a.ts")));
        Assert.Equal(source.AsSpan(188 * 20, 188 * 20).ToArray(), File.ReadAllBytes(nested));
        Assert.Contains(done.Output.Report().Rows("items"), item => item.Number("index") == 2 && item.Text("state") == "done");
    }

    [Fact]
    public async Task QueuedTsItemsApplyTheRequestedOutputProcessing()
    {
        // 跳过前 5 帧，使首帧 PTS 为 18,000；每 4 个 TS 包后插入一个空包。
        RepairCommandTests.WriteStream(Source, 40, frame => frame >= 5);
        var packets = File.ReadAllBytes(Source).Chunk(188).ToArray();
        var withNulls = packets.SelectMany((packet, index) => index % 4 == 3 ? [packet, NullPacket()] : new[] { packet })
            .SelectMany(packet => packet).ToArray();
        File.WriteAllBytes(Source, withNulls);
        var projectPath = QueueProject(Source, withNulls.Length);

        var result = await RunAsync(ExitCodes.Success, "export", projectPath, "--queue", "--zero-start-time",
            "--remove-null-packets");
        var item = Assert.Single(result.Output.Report().Rows("items"));
        Assert.Equal(["zero_start_time", "remove_null_packets"], item.Rows("output_processing").Select(value => value.GetString()));
        var output = File.ReadAllBytes(Output("a.ts")).Chunk(188).ToArray();
        Assert.Equal(packets.Length, output.Length);
        Assert.DoesNotContain(output, packet => Pid(packet) == 0x1FFF);
        Assert.Equal(0, FirstPts(output));
        Assert.Equal(18_000, FirstPts(packets));
    }

    /// <summary>合并项写成一个文件，与合并同样的几段相同；同一队列中的单段项照常逐字节复制。摘要列出每一段。</summary>
    [Fact]
    public async Task MergedQueueItemsAreListedAndWrittenAsOneFile()
    {
        RepairCommandTests.WriteStream(Source, 200, _ => true);
        var length = new FileInfo(Source).Length;
        var projectPath = QueueProject(Source, length);
        var json = JsonNode.Parse(File.ReadAllText(projectPath))!;
        json["Version"] = 10;
        var merged = json["Queue"]![0]!.DeepClone();
        merged["OutputFilePath"] = Output("merged.ts");
        // 前两段相接，写出时并成一段；最后一段到文件结尾。
        merged["Merge"] = new JsonObject
        {
            ["Ranges"] = new JsonArray(Range(0, 40), Range(40, 60), Range(120, null)),
            ["VideoPid"] = 0x100, ["AudioPids"] = new JsonArray()
        };
        json["Queue"]!.AsArray().Add(merged);
        File.WriteAllText(projectPath, json.ToJsonString());

        var summary = (await RunAsync(ExitCodes.Success, "export", projectPath)).Output.Report().Rows("queue").ToArray();
        Assert.Single(summary[0].Rows("ranges"));
        var ranges = summary[1].Rows("ranges").ToArray();
        Assert.Equal([0, 1.6, 4.8], ranges.Select(range => range.GetProperty("start").GetDouble()));
        Assert.Equal(1.6, ranges[0].GetProperty("end").GetDouble());
        Assert.Equal(JsonValueKind.Null, ranges[2].GetProperty("end").ValueKind);
        var text = (await RunAsync(ExitCodes.Success, "export", projectPath, "--format", "text")).Output;
        Assert.Contains("00:00:01.600 – 00:00:02.400", text);

        await RunAsync(ExitCodes.Success, "export", projectPath, "--queue", "--missing-tables", "keep");
        await RunAsync(ExitCodes.Success, "merge", Source, "-o", Output("expected.ts"),
            "--segment", $"0:{Position(60)}:0:2.4", "--segment", $"{Position(120)}:{length}:4.8:8");
        Assert.Equal(File.ReadAllBytes(Output("expected.ts")), File.ReadAllBytes(Output("merged.ts")));
        Assert.Equal(File.ReadAllBytes(Source), File.ReadAllBytes(Output("a.ts")));

        // 素材开头有两个节目表包，每帧一个视频包，每秒 25 帧。
        static long Position(int frame) => frame == 0 ? 0 : 188L * (frame + 2);
        static JsonObject Range(int start, int? end) =>
            new() { ["Start"] = Boundary(start), ["End"] = end is { } frame ? Boundary(frame) : null };
        static JsonObject Boundary(int frame) =>
            new() { ["Time"] = frame / 25.0, ["Pts"] = frame * 3600, ["Position"] = Position(frame), ["Signature"] = null };
    }

    [Fact]
    public async Task ProcessingThatNoQueuedItemCanUseIsRejected()
    {
        // M2TS 来源的关键帧剪辑保持 192 字节包，不去除纯填充包。
        RepairCommandTests.WriteStream(Source, 10, _ => true);
        var m2ts = Output("source.m2ts");
        File.WriteAllBytes(m2ts, File.ReadAllBytes(Source).Chunk(188).SelectMany(packet => new byte[4].Concat(packet)).ToArray());
        var projectPath = QueueProject(m2ts, new FileInfo(m2ts).Length);

        var result = await RunAsync(ExitCodes.InvalidArguments, "export", projectPath, "--queue", "--remove-stuffing-packets");
        Assert.Contains("No item in the queue writes output that --remove-stuffing-packets applies to.", result.Error);
        Assert.False(File.Exists(Output("a.ts")));
    }

    private string QueueProject(string source, long length)
    {
        var project = new CutterProject
        {
            Version = 6,
            Queue =
            [
                new ProjectQueueItem
                {
                    ClipIndex = 1, GeneratedFileName = "a.ts", OutputFilePath = Output("a.ts"),
                    StartPosition = 0, EndPosition = length, EndTime = 1,
                    Source = CutterProjectFile.Snapshot(source, [0, length])
                }
            ]
        };
        var projectPath = Output("queue.tscut");
        File.WriteAllText(projectPath, JsonSerializer.Serialize(project, CutterJsonContext.Default.CutterProject));
        return projectPath;
    }

    private static byte[] NullPacket()
    {
        var packet = new byte[188];
        Array.Fill(packet, (byte)0xFF);
        packet[0] = 0x47;
        packet[1] = 0x1F;
        packet[2] = 0xFF;
        packet[3] = 0x10;
        return packet;
    }

    private static int Pid(byte[] packet) => (packet[1] & 0x1F) << 8 | packet[2];

    /// <summary>第一个带 PTS 的 PES 包头（无适配字段）中的 PTS。</summary>
    private static long FirstPts(IEnumerable<byte[]> packets)
    {
        var packet = packets.First(packet => (packet[1] & 0x40) != 0 && packet[4] == 0 && packet[5] == 0 && packet[6] == 1 &&
                                             (packet[11] & 0x80) != 0);
        var pts = packet.AsSpan(13, 5);
        return (long)((pts[0] >> 1) & 7) << 30 | (long)pts[1] << 22 | (long)(pts[2] >> 1) << 15 | (long)pts[3] << 7 |
               (long)(pts[4] >> 1);
    }

    private string Output(string name) => Path.Combine(_directory, name);

    private void AssertOnlyFiles(params string[] names) =>
        Assert.Equal(names.Order(StringComparer.Ordinal),
            Directory.EnumerateFileSystemEntries(_directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));

    private static Task<CLIRun> RunAsync(int expected, params string[] args) =>
        RunAsync(expected, CancellationToken.None, args);

    private static async Task<CLIRun> RunAsync(int expected, CancellationToken token, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var (previousOutput, previousError) = (Console.Out, Console.Error);
        Console.SetOut(output);
        Console.SetError(error);
        int code;
        try
        {
            code = await CommandLine.RunAsync([.. args, "--lang", "en-US", .. args.Contains("--format") ? [] : new[] { "--format", "json" }], token);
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

    /// <summary>一次命令运行的标准输出与标准错误。</summary>
    private sealed class CLIRun(string output, string error)
    {
        public string Output { get; } = output;
        public string Error { get; } = error;
    }
}
