using System.Text.Json;
using System.Text.Json.Nodes;
using TSCutter.Core.Editing;
using TSCutter.Core.Media;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.Mcp;
using Xunit;

namespace TSCutter.CLI.Tests;

/// <summary>
/// 按工程导出为一个文件时，报告列出实际采用的轨道、音轨语言与音轨重建设置，与 cut 用相应选项剪同一范围的报告相同。
/// </summary>
[Collection(nameof(ConsoleCollection))]
public sealed class ProjectExportReportTests : IDisposable
{
    private const double Start = 1, End = 3;
    private static readonly string[] Fields =
    [
        "excluded_pids", "audio_languages", "subtitle_languages", "dolby_e_pids", "dolby_e_output", "dolby_e_keep", "merge_stereo", "merge_output",
        "merge_keep", "audio_delay_seconds", "audio_delay_program"
    ];
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"tscutter-report-{Guid.NewGuid():N}");

    public ProjectExportReportTests() => Directory.CreateDirectory(_directory);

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

    /// <summary>工程中保存的语言可以包含已排除的音轨，报告不列出它。</summary>
    [ChannelMergeMediaTheory]
    [InlineData(false, ".ts")]
    [InlineData(true, ".ts")]
    [InlineData(false, ".mkv")]
    [InlineData(true, ".mkv")]
    public async Task TrackAndLanguageSettingsMatchCut(bool frameAccurate, string extension)
    {
        var (report, text) = await CompareAsync(frameAccurate, extension, project =>
        {
            project.ExcludedTsPids = [0x103];
            project.TsAudioLanguages = new Dictionary<int, string> { [0x101] = "jpn", [0x103] = "deu" };
        }, "--exclude-pid", "0x103", "--audio-language", "0x101=jpn");
        Assert.Equal("[259]", report["excluded_pids"]!.ToJsonString());
        Assert.Equal("""[{"track":257,"language":"jpn"}]""", report["audio_languages"]!.ToJsonString());
        Assert.Null(report["merge_stereo"]);
        Assert.Contains("0x0103", text);
        Assert.Contains("0x0101=jpn", text);
    }

    /// <summary>
    /// 工程中的映射由用户确定，没有经过分析，因此不说明是否确认。被合并取代的来源不再输出，不列出它的语言。
    /// </summary>
    [ChannelMergeMediaTheory]
    [InlineData(false, ".ts")]
    [InlineData(true, ".mkv")]
    public async Task MergeSettingsMatchCut(bool frameAccurate, string extension)
    {
        var (report, text) = await CompareAsync(frameAccurate, extension, project =>
        {
            project.ChannelMerge = [Merge(true), Merge(false)];
            project.TsAudioLanguages = new Dictionary<int, string> { [0x101] = "jpn" };
        }, "--merge-stereo", "0x101,0x102s,0x103", "--merge-unverified", "--merge-output", "aac,original,384,eng");
        Assert.Equal("""[{"program":1,"pid":257,"swap":false},{"program":1,"pid":258,"swap":true},{"program":1,"pid":259,"swap":false}]""",
            report["merge_stereo"]!.ToJsonString());
        Assert.Single(report["merge_output"]!.AsArray());
        Assert.Null(report["merge_verified"]);
        Assert.Contains("0x0101,0x0102s,0x0103", text);

        static ChannelMergeSettings Merge(bool enabled) => new()
        {
            ProgramId = 1, Merge = enabled,
            Sources = [new() { Pid = 0x101 }, new() { Pid = 0x102, Swap = true }, new() { Pid = 0x103 }],
            Outputs = [new AudioOutput { Codec = AudioOutputCodec.Aac, BitrateKbps = 384, Language = "eng" }]
        };
    }

    /// <summary>工程保存了两个节目的设置：只写出一个节目时，报告只列出该节目的；写出全部节目时都列出。</summary>
    [Fact]
    public void OnlySettingsOfTheWrittenProgramAreReported()
    {
        var catalog = new TsCheckResult { FilePath = "in.ts", FileSize = 0 };
        foreach (var (number, first) in new[] { (1, 0x100), (2, 0x200) })
        {
            var program = new TsCheckProgramSummary { ProgramNumber = number, PmtPid = 0x1000 + number };
            for (var pid = first; pid < first + 5; pid++)
                program.StreamDefinitions[pid] = new TsStreamDefinition { StreamType = 0x04, Descriptors = [] };
            catalog.Programs[number] = program;
        }
        var plan = new ClipExportPlan(ClipExportRoute.Merge, "in.ts", "out.ts", true)
        {
            ExcludedPids = [0x204, 0x104],
            AudioLanguages = new Dictionary<int, string> { [0x104] = "deu", [0x101] = "jpn", [0x201] = "fra" },
            AudioRebuild = AudioRebuildPlan.Create([DolbyE(0x101), DolbyE(0x104), DolbyE(0x201)], [Merge(1, 0x101), Merge(2, 0x201)])
        };

        var one = ProjectExportPlanner.AppliedSettings(plan, 1, catalog);
        Assert.Equal([0x104], one.ExcludedPids);
        Assert.Equal([0x101], one.AudioLanguages!.Keys);
        Assert.Equal([0x101], one.AudioRebuild!.Tracks.Select(track => track.Pid));
        Assert.Equal([1], one.AudioRebuild.Merges.Select(merge => merge.ProgramId));

        var all = ProjectExportPlanner.AppliedSettings(plan, null, null);
        Assert.Equal([0x104, 0x204], all.ExcludedPids);
        Assert.Equal([0x101, 0x201], all.AudioLanguages!.Keys.Order());
        Assert.Equal([0x101, 0x201], all.AudioRebuild!.Tracks.Select(track => track.Pid));
        Assert.Equal(2, all.AudioRebuild.Merges.Count);

        // 排除了合并的前置来源时不输出新音轨，由它取代的来源也不输出。
        var dropped = ProjectExportPlanner.AppliedSettings(plan with
        {
            ExcludedPids = [0x101], AudioLanguages = null, AudioRebuild = AudioRebuildPlan.Create([], [Merge(1, 0x101)])
        }, 1, catalog);
        Assert.Equal([0x101, 0x102, 0x103], dropped.ExcludedPids);
        Assert.Null(dropped.AudioRebuild);

        static DolbyETrackSettings DolbyE(int pid) => new() { Pid = pid, Transcode = true, Outputs = [new DolbyEOutput()] };

        static ChannelMergeSettings Merge(int program, int first) => new()
        {
            ProgramId = program, Merge = true, Sources = [new() { Pid = first }, new() { Pid = first + 1 }, new() { Pid = first + 2 }],
            Outputs = [new AudioOutput()]
        };
    }

    /// <summary>导出的范围中没有要转码的杜比 E 轨时照常写出，并与 cut 一样在标准错误中说明。</summary>
    [ChannelMergeMediaTheory]
    [InlineData(".ts")]
    [InlineData(".mkv")]
    public async Task RebuildingThatDidNotApplyIsPointedOut(string extension)
    {
        var project = await WriteProjectAsync(ChannelMergeMediaFactAttribute.Sample, false, project => project.DolbyE =
        [
            new DolbyETrackSettings { Pid = 0x1F0, Transcode = true, Outputs = [new DolbyEOutput { Program = 1 }] }
        ]);
        var (output, error) = await RunAsync("export", project, "-o", Path.Combine(_directory, "out" + extension), "--format", "json");
        Assert.Contains("No Dolby E track was transcoded", error);
        Assert.Equal("[496]", JsonNode.Parse(output)!["dolby_e_pids"]!.ToJsonString());
    }

    /// <summary>其他来源的音轨按流序号列出语言，不输出的音轨不列出。</summary>
    [ChannelMergeMediaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OtherSourcesListLanguagesByStream(bool frameAccurate)
    {
        var source = Path.Combine(_directory, "source.mp4");
        await RunAsync("remux", "-i", ChannelMergeMediaFactAttribute.Sample, "-o", source);
        var project = await WriteProjectAsync(source, frameAccurate, project => project.RemuxSettings = new RemuxExportSettings
        {
            Container = "mp4", ReferenceVideoIndex = 0, StreamIndices = [0, 1, 2],
            AudioLanguages = new Dictionary<int, string> { [2] = "jpn", [3] = "deu" }
        });
        var (output, _) = await RunAsync("export", project, "-o", Path.Combine(_directory, "out.mp4"), "--format", "json");
        Assert.Equal("""[{"track":2,"language":"jpn"}]""", JsonNode.Parse(output)!["audio_languages"]!.ToJsonString());
        (output, _) = await RunAsync("export", project, "-o", Path.Combine(_directory, "text.mp4"));
        Assert.Contains("2=jpn", output);
    }

    private async Task<(JsonNode Report, string Text)> CompareAsync(bool frameAccurate, string extension,
        Action<CutterProject> change, params string[] cutOptions)
    {
        var source = ChannelMergeMediaFactAttribute.Sample;
        var project = await WriteProjectAsync(source, frameAccurate, change);
        var (cut, exported) = (Path.Combine(_directory, "cut" + extension), Path.Combine(_directory, "export" + extension));
        var expected = JsonNode.Parse((await RunAsync(["cut", source, "--range", FormattableString.Invariant($"{Start}:{End}"),
            "-o", cut, .. cutOptions, .. frameAccurate ? new[] { "--frame-accurate" } : [], "--format", "json"])).Output)!;
        var report = JsonNode.Parse((await RunAsync("export", project, "-o", exported, "--format", "json")).Output)!;
        foreach (var field in Fields)
            Assert.True(JsonNode.DeepEquals(expected[field], report[field]), $"{field}: {expected[field]} / {report[field]}");
        if (extension == ".ts")
            Assert.Equal(File.ReadAllBytes(cut), File.ReadAllBytes(exported));
        return (report, (await RunAsync("export", project, "-o", exported, "--overwrite")).Output);
    }

    private async Task<string> WriteProjectAsync(string source, bool frameAccurate, Action<CutterProject> change)
    {
        var path = Path.Combine(_directory, "clips.tscut");
        var result = await McpTools.CallToolAsync("write_project", JsonSerializer.SerializeToElement(new
        {
            path = source, output = path, precision = frameAccurate ? "frame" : "keyframe", clips = new[] { new { start = Start, end = End } }
        }).EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone()), CancellationToken.None);
        Assert.True(result.IsError != true);
        var project = CutterProjectFile.Deserialize(File.ReadAllText(path), out _);
        change(project);
        File.WriteAllText(path, CutterProjectFile.Serialize(project));
        return path;
    }

    private static async Task<(string Output, string Error)> RunAsync(params string[] args)
    {
        var (output, error) = (new StringWriter(), new StringWriter());
        var (previousOutput, previousError) = (Console.Out, Console.Error);
        Console.SetOut(output);
        Console.SetError(error);
        int code;
        try
        {
            code = await CommandLine.RunAsync([.. args, "--lang", "en-US"], CancellationToken.None);
        }
        finally
        {
            Console.SetOut(previousOutput);
            Console.SetError(previousError);
        }
        Assert.True(code == ExitCodes.Success, $"exit {code}{Environment.NewLine}{output}{error}");
        return (output.ToString(), error.ToString());
    }
}

/// <summary>与 <see cref="ChannelMergeMediaFactAttribute"/> 的条件相同，用于带数据的用例。</summary>
public sealed class ChannelMergeMediaTheoryAttribute : TheoryAttribute
{
    public ChannelMergeMediaTheoryAttribute() => Skip = new ChannelMergeMediaFactAttribute().Skip;
}
