using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Headless;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.UI;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>
/// 命令行 cut 与 export 的成品检查：素材每帧顶部带帧序号（h264.ts：29.97 帧/秒，每 30 帧一个关键帧，3 个 B 帧，PTS 起点很大）。
/// 剪辑点文件与工程由桌面端的保存服务生成，命令行以独立进程运行（与用户实际使用相同），按解码出的帧序号核对内容。
/// </summary>
[Collection("Avalonia UI")]
public sealed class CutCommandTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"tscutter-cut-{Guid.NewGuid():N}");

    public CutCommandTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // 临时目录清理失败不覆盖测试结论。
        }
    }

    private static string Fixture(string name) => Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name);

    private static IEnumerable<int> Frames(params (int First, int Last)[] runs) =>
        runs.SelectMany(run => Enumerable.Range(run.First, run.Last - run.First + 1));

    // 2.5–4.5 秒与 7.2–9.3 秒：都不在关键帧上。帧 i 的显示时间为 i × 1001/30000 秒。
    public static TheoryData<bool, bool, string, int[]> Combinations => new()
    {
        // 关键帧保留：起点退到第 60、210 帧，终点关键帧（第 120、270 帧）本身保留。
        { false, false, ".ts", Frames((60, 120), (210, 270)).ToArray() },
        // 关键帧删除：删去 [60, 120) 与 [210, 270)，从终点关键帧恢复。
        { true, false, ".ts", Frames((0, 59), (120, 209), (270, 359)).ToArray() },
        // 帧精确保留：显示时间位于 [2.5, 4.5] 与 [7.2, 9.3] 的帧。
        { false, true, ".ts", Frames((75, 134), (216, 278)).ToArray() },
        // 帧精确删除：恰在起点的帧删除、恰在终点的帧保留。
        { true, true, ".ts", Frames((0, 74), (135, 215), (279, 359)).ToArray() },
        { true, true, ".mkv", Frames((0, 74), (135, 215), (279, 359)).ToArray() },
        { false, false, ".mkv", Frames((60, 120), (210, 270)).ToArray() }
    };

    [NativeMediaTheory("frameaccurate")]
    [MemberData(nameof(Combinations))]
    public async Task KeepOrRemoveWithEitherPrecisionSelectsTheExpectedFrames(bool remove, bool frameAccurate,
        string extension, int[] expected)
    {
        var source = Fixture("h264.ts");
        var output = Path.Combine(_directory, "out" + extension);
        string[] args = ["cut", source, "-o", output, "--range", "2.5:4.5", "--range", "7.2:9.3"];
        if (remove)
            args = [.. args, "--remove"];
        if (frameAccurate)
            args = [.. args, "--frame-accurate"];
        var result = await RunAsync(args);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, FrameAccurateExportTests.DecodeNumbers(output));
        Assert.Equal(frameAccurate ? "frame-accurate" : "keyframe", JsonSerializer.Deserialize<JsonElement>(result.Output).GetProperty("precision").GetString());
        Assert.Equal(remove ? "remove" : "keep", JsonSerializer.Deserialize<JsonElement>(result.Output).GetProperty("mode").GetString());
        if (!frameAccurate && extension == ".ts")
            AssertCopiedVideo(source, output);
        AssertNoTemporaryFiles();
    }

    /// <summary>
    /// 帧精确剪辑的终点恰为某帧的显示时间（第 120 帧 4.004 秒、第 150 帧 5.005 秒）：保留时与桌面端的出点相同，终点画面保留；
    /// 删除时恰在起点的帧删除、恰在终点的帧保留。第 151 帧实际在 5.0383667 秒，桌面端截断显示为 5.038，照显示的时间填写终点
    /// 同样保留这一帧。结果中 kept 的终点是成品中的最后一帧。
    /// </summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("4.004:5.005", false, 120, 150)]
    [InlineData("4.004:5.038", false, 120, 151)]
    [InlineData("4.004:5.005", true, 120, 150)]
    public async Task FrameAccurateRangeEndingExactlyOnAFrameKeepsThatFrame(string range, bool remove, int first, int last)
    {
        var output = Path.Combine(_directory, "exact.ts");
        string[] args = ["cut", Fixture("h264.ts"), "-o", output, "--range", range, "--frame-accurate"];
        var result = await RunAsync(remove ? [.. args, "--remove"] : args);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(remove ? Frames((0, first - 1), (last, 359)) : Frames((first, last)), FrameAccurateExportTests.DecodeNumbers(output));
        if (!remove)
        {
            var kept = Assert.Single(JsonSerializer.Deserialize<JsonElement>(result.Output).GetProperty("kept").EnumerateArray());
            Assert.Equal(last * 1001 / 30000.0, kept.GetProperty("end").GetDouble(), 6);
        }
        AssertNoTemporaryFiles();
    }

    // 单个成品内的保留片段按在素材中的位置排序，重叠或相接的实际区间合并；真正分开的区间仍是两段。
    // 三条路径：TS 关键帧（ts）、帧精确（ts-exact）、MKV 来源的普通重封装（mkv）。帧 i 的显示时间为 i × 1001/30000 秒，
    // 关键帧为第 0、30、60……帧；关键帧剪辑的终点关键帧本身保留，帧精确按显示时间 [起点, 终点] 取舍。
    public static TheoryData<string, string[], int[], int> KeptOrders => new()
    {
        // 乱序：B、A 与 A、B 相同，先播放 A。
        { "ts", ["7.2:9.3", "2.5:4.5"], Frames((60, 120), (210, 270)).ToArray(), 2 },
        { "ts-exact", ["7.2:9.3", "2.5:4.5"], Frames((75, 134), (216, 278)).ToArray(), 2 },
        { "mkv", ["7.2:9.3", "2.5:4.5"], Frames((60, 120), (210, 270)).ToArray(), 2 },
        // 重复：A、A 只输出一次 A。
        { "ts", ["2.5:4.5", "2.5:4.5"], Frames((60, 120)).ToArray(), 1 },
        { "ts-exact", ["2.5:4.5", "2.5:4.5"], Frames((75, 134)).ToArray(), 1 },
        { "mkv", ["2.5:4.5", "2.5:4.5"], Frames((60, 120)).ToArray(), 1 },
        // 部分重叠：只输出并集。关键帧为 [60, 120] 与 [90, 150]。
        { "ts", ["4:6", "2.5:5"], Frames((60, 150)).ToArray(), 1 },
        { "ts-exact", ["4:6", "2.5:5"], Frames((75, 179)).ToArray(), 1 },
        { "mkv", ["4:6", "2.5:5"], Frames((60, 150)).ToArray(), 1 },
        // 相接：帧精确 [2.5, 4) 与 [4, 6) 首尾相接；关键帧对齐后为 [60, 90] 与 [90, 150]，共用第 90 帧。
        { "ts", ["2.5:4", "4:6"], Frames((60, 150)).ToArray(), 1 },
        { "ts-exact", ["2.5:4", "4:6"], Frames((75, 179)).ToArray(), 1 },
        { "mkv", ["2.5:4", "4:6"], Frames((60, 150)).ToArray(), 1 },
        // 开放到结尾的范围吸收其后的范围，合并结果仍到结尾。
        { "ts", ["10:12", "9:"], Frames((240, 359)).ToArray(), 1 },
        { "ts-exact", ["10:12", "9:"], Frames((270, 359)).ToArray(), 1 },
        { "mkv", ["10:12", "9:"], Frames((240, 359)).ToArray(), 1 },
        // 开放到结尾的范围排在后面，前面的范围仍单独成段。
        { "ts", ["11:", "2.5:4.5"], Frames((60, 120), (300, 359)).ToArray(), 2 },
        { "ts-exact", ["11:", "2.5:4.5"], Frames((75, 134), (330, 359)).ToArray(), 2 },
        // 仍有真实间隔：帧精确第 105–155 帧之间不输出；关键帧对齐后为 [60, 90] 与 [150, 180]。
        { "ts", ["5.2:6", "2.5:3.5"], Frames((60, 90), (150, 180)).ToArray(), 2 },
        { "ts-exact", ["5.2:6", "2.5:3.5"], Frames((75, 104), (156, 179)).ToArray(), 2 },
        { "mkv", ["5.2:6", "2.5:3.5"], Frames((60, 90), (150, 180)).ToArray(), 2 }
    };

    [NativeMediaTheory("frameaccurate")]
    [MemberData(nameof(KeptOrders))]
    public async Task KeptRangesAreOrderedBySourcePositionAndMergedOnce(string path, string[] ranges, int[] expected, int segments)
    {
        var output = Path.Combine(_directory, path == "mkv" ? "out.mkv" : "out.ts");
        string[] args = ["cut", Fixture(path == "mkv" ? "h264.mkv" : "h264.ts"), "-o", output,
            .. ranges.SelectMany(range => new[] { "--range", range })];
        if (path == "ts-exact")
            args = [.. args, "--frame-accurate"];
        var result = await RunAsync(args);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, FrameAccurateExportTests.DecodeNumbers(output));

        // requested 保留请求的顺序与数量；kept 与 segments 是实际写出的片段，按成品顺序排列。
        var report = JsonSerializer.Deserialize<JsonElement>(result.Output);
        var requested = report.GetProperty("requested");
        Assert.Equal(ranges.Length, requested.GetArrayLength());
        Assert.Equal(ranges.Select(range => double.Parse(range.Split(':')[0], System.Globalization.CultureInfo.InvariantCulture)),
            requested.EnumerateArray().Select(span => span.GetProperty("start").GetDouble()));
        Assert.Equal(segments, report.GetProperty("segments").GetInt32());
        var kept = report.GetProperty("kept").EnumerateArray().Select(span => span.GetProperty("start").GetDouble()).ToArray();
        Assert.Equal(segments, kept.Length);
        Assert.Equal(kept.Order(), kept);
        AssertNoTemporaryFiles();
    }

    // 删除范围乱序、重叠、相接、从开头开始和开放到结尾时都按并集删除一次。
    public static TheoryData<string[], bool, int[]> RemovalVariants => new()
    {
        { ["7.2:9.3", "4.5:5", "2.5:4.5", "3:4"], true, Frames((0, 74), (150, 215), (279, 359)).ToArray() },
        { ["0:1"], true, Frames((30, 359)).ToArray() },
        { ["9:"], true, Frames((0, 269)).ToArray() },
        // 关键帧：起止落在同一关键帧时终点延到下一个关键帧；开放终点删到结尾。
        { ["0:1"], false, Frames((30, 359)).ToArray() },
        { ["9:"], false, Frames((0, 239)).ToArray() }
    };

    [NativeMediaTheory("frameaccurate")]
    [MemberData(nameof(RemovalVariants))]
    public async Task RemovedRangesAreMergedAndRemovedOnce(string[] ranges, bool frameAccurate, int[] expected)
    {
        var output = Path.Combine(_directory, "out.ts");
        string[] args = ["cut", Fixture("h264.ts"), "-o", output, "--remove", .. ranges.SelectMany(range => new[] { "--range", range })];
        if (frameAccurate)
            args = [.. args, "--frame-accurate"];
        Assert.Equal(0, (await RunAsync(args)).ExitCode);
        Assert.Equal(expected, FrameAccurateExportTests.DecodeNumbers(output));
    }

    [NativeMediaFact("frameaccurate")]
    public async Task RemovingEverythingWritesNothing()
    {
        var output = Path.Combine(_directory, "out.ts");
        var result = await RunAsync(["cut", Fixture("h264.ts"), "-o", output, "--range", "0:", "--remove"]);
        Assert.Equal(3, result.ExitCode);
        Assert.Contains("Nothing is left", result.Error);
        AssertOnlyFiles();
    }

    [NativeMediaFact("frameaccurate")]
    public async Task ClipPointFilesSavedByTheDesktopAppCutWithTheirSavedModes()
    {
        var source = Fixture("h264.ts");
        var keepKeyFrame = await SavePointsAsync(source, ClipCutMode.KeyFrame, ClipListMode.Keep, "keep");
        var removeKeyFrame = await SavePointsAsync(source, ClipCutMode.KeyFrame, ClipListMode.Remove, "remove");
        var keepExact = await SavePointsAsync(source, ClipCutMode.FrameAccurate, ClipListMode.Keep, "keep exact");
        var removeExact = await SavePointsAsync(source, ClipCutMode.FrameAccurate, ClipListMode.Remove, "remove-exact");

        Assert.Equal(0, (await RunAsync(["cut", source, "-o", Out("a.ts"), "--points", keepKeyFrame])).ExitCode);
        Assert.Equal(Frames((60, 120), (210, 270)), FrameAccurateExportTests.DecodeNumbers(Out("a.ts")));
        Assert.Equal(0, (await RunAsync(["cut", source, "-o", Out("b.ts"), "--points", removeKeyFrame])).ExitCode);
        Assert.Equal(Frames((0, 59), (120, 209), (270, 359)), FrameAccurateExportTests.DecodeNumbers(Out("b.ts")));
        // 桌面端帧精确剪辑点的起止是不晚于标记时刻的画面：保留时含终点画面，删除时终点画面是恢复播放的画面。
        var exactOutput = Out("keep exact.ts");
        Assert.Equal(0, (await RunAsync(["cut", source, "-o", exactOutput, "--points", keepExact])).ExitCode);
        Assert.Equal(Frames((74, 134), (215, 278)), FrameAccurateExportTests.DecodeNumbers(exactOutput));
        Assert.Equal(0, (await RunAsync(["cut", source, "-o", Out("d.mkv"), "--points", removeExact])).ExitCode);
        Assert.Equal(Frames((0, 73), (134, 214), (278, 359)), FrameAccurateExportTests.DecodeNumbers(Out("d.mkv")));

        // --remove 与剪辑点同用、其他素材、旧版本缺少恢复位置：都在写出前报告。
        Assert.Equal(1, (await RunAsync(["cut", source, "-o", Out("e.ts"), "--points", keepKeyFrame, "--remove"])).ExitCode);
        Assert.Equal(3, (await RunAsync(["cut", Fixture("h264.m2ts"), "-o", Out("e.m2ts"), "--points", keepKeyFrame])).ExitCode);
        var old = Path.Combine(_directory, "old." + ClipPointService.Extension);
        await File.WriteAllTextAsync(old, WithoutEndFramePositions(await File.ReadAllTextAsync(removeKeyFrame)));
        var oldResult = await RunAsync(["cut", source, "-o", Out("e.ts"), "--points", old]);
        Assert.Equal(3, oldResult.ExitCode);
        Assert.Contains("Mark the end again", oldResult.Error);
        Assert.False(File.Exists(Out("e.ts")));
        Assert.False(File.Exists(Out("e.m2ts")));
    }

    [NativeMediaFact("frameaccurate")]
    public async Task ProjectTimelinesExportLikeTheDesktopAppWithoutChangingTheProject()
    {
        var source = Fixture("h264.ts");
        var keep = await SaveProjectAsync(source, ClipCutMode.KeyFrame, ClipListMode.Keep, "keep");
        var remove = await SaveProjectAsync(source, ClipCutMode.KeyFrame, ClipListMode.Remove, "remove");
        var removeExact = await SaveProjectAsync(source, ClipCutMode.FrameAccurate, ClipListMode.Remove, "remove-exact");
        var before = await File.ReadAllBytesAsync(remove);

        Assert.Equal(0, (await RunAsync(["export", keep, "-o", Out("keep.ts")])).ExitCode);
        Assert.Equal(Frames((60, 120), (210, 270)), FrameAccurateExportTests.DecodeNumbers(Out("keep.ts")));
        Assert.Equal(0, (await RunAsync(["export", remove, "-o", Out("remove.ts")])).ExitCode);
        Assert.Equal(Frames((0, 59), (120, 209), (270, 359)), FrameAccurateExportTests.DecodeNumbers(Out("remove.ts")));
        Assert.Equal(before, await File.ReadAllBytesAsync(remove));
        Assert.Equal(0, (await RunAsync(["export", removeExact, "-o", Out("exact.mkv")])).ExitCode);
        Assert.Equal(Frames((0, 73), (134, 214), (278, 359)), FrameAccurateExportTests.DecodeNumbers(Out("exact.mkv")));

        // 排除音轨的工程：输出中没有该 PID 的包。
        var audioPid = AudioPid(source);
        var excluded = await SaveProjectAsync(source, ClipCutMode.KeyFrame, ClipListMode.Remove, "excluded",
            project => project.ExcludedTsPids = [audioPid]);
        Assert.Equal(0, (await RunAsync(["export", excluded, "-o", Out("no-audio.ts")])).ExitCode);
        Assert.DoesNotContain(audioPid, Pids(Out("no-audio.ts")));
        Assert.Contains(audioPid, Pids(Out("remove.ts")));

        // 旧工程（版本 5）没有记录删除终点画面所在包的位置：TS 关键帧删除需在桌面端重新标记终点。
        var old = Path.Combine(_directory, "old.tscut");
        await File.WriteAllTextAsync(old, WithoutEndFramePositions(await File.ReadAllTextAsync(remove), version: 5));
        var oldResult = await RunAsync(["export", old, "-o", Out("old.ts")]);
        Assert.Equal(3, oldResult.ExitCode);
        Assert.False(File.Exists(Out("old.ts")));

        // 输出扩展名与工程需要的容器不符时报错。
        Assert.Equal(1, (await RunAsync(["export", keep, "-o", Out("keep.m2ts")])).ExitCode);
    }

    // 工程中换了封装：写成多个文件与导出队列都按所选容器写出，不留中间文件。
    [NativeMediaFact("frameaccurate")]
    public async Task SavedContainersApplyToFilesAndQueues()
    {
        var item = await QueueItemAsync(Fixture("h264.ts"), ClipCutMode.FrameAccurate, Out("queued.mkv"));
        item.TsExportContainer = "mkv";
        var project = await SaveProjectAsync(Fixture("h264.ts"), ClipCutMode.KeyFrame, ClipListMode.Keep, "container", value =>
        {
            value.Version = 8;
            value.TsExportContainer = "mp4";
            value.Queue = [item];
        });
        var folder = Directory.CreateDirectory(Path.Combine(_directory, "files")).FullName;
        Assert.Equal(0, (await RunAsync(["export", project, "--separate", "--output-dir", folder])).ExitCode);
        var files = Directory.GetFiles(folder).Order(StringComparer.Ordinal).ToArray();
        Assert.All(files, path => Assert.Equal(".mp4", Path.GetExtension(path)));
        Assert.Equal([Frames((60, 120)), Frames((210, 270))], files.Select(FrameAccurateExportTests.DecodeNumbers));
        Assert.Equal(0, (await RunAsync(["export", project, "--queue"])).ExitCode);
        Assert.Equal(Frames((74, 134)), FrameAccurateExportTests.DecodeNumbers(Out("queued.mkv")));
        AssertNoTemporaryFiles();
    }

    // 工程与导出队列中为音轨指定的语言写入输出，TS 原包、换封装与智能剪辑都一样。
    [NativeMediaFact("frameaccurate")]
    public async Task SavedAudioLanguagesApplyToFilesAndQueues()
    {
        var source = Fixture("h264.ts");
        var languages = new Dictionary<int, string> { [AudioPid(source)] = "yue" };
        var item = await QueueItemAsync(source, ClipCutMode.FrameAccurate, Out("queued.ts"));
        item.AudioLanguages = languages;
        var keyFrame = await SaveProjectAsync(source, ClipCutMode.KeyFrame, ClipListMode.Keep, "language", value =>
        {
            value.TsAudioLanguages = languages;
            value.Queue = [item];
        });
        var smart = await SaveProjectAsync(source, ClipCutMode.FrameAccurate, ClipListMode.Keep, "language-smart",
            value => value.TsAudioLanguages = languages);
        var other = await SaveProjectAsync(Fixture("h264.mkv"), ClipCutMode.FrameAccurate, ClipListMode.Keep, "language-mkv", value =>
        {
            using var input = FormatContext.OpenInputUrl(Fixture("h264.mkv"));
            input.LoadStreamInfo();
            var video = input.GetVideoStream();
            value.RemuxSettings = ClipExportSettings.CreateRemux(input, video.Index, 0, video.TimeBase, "mkv");
            value.RemuxSettings.AudioLanguages = new() { [input.GetAudioStream().Index] = "yue" };
        });
        foreach (var (project, name) in new[] { (keyFrame, "out.ts"), (keyFrame, "out.mp4"), (smart, "smart.ts"), (smart, "smart.mkv"), (other, "other.mkv") })
        {
            Assert.Equal(0, (await RunAsync(["export", project, "-o", Out(name)])).ExitCode);
            Assert.Equal("yue", AudioLanguage(Out(name)));
        }
        Assert.Equal(0, (await RunAsync(["export", keyFrame, "--queue"])).ExitCode);
        Assert.Equal("yue", AudioLanguage(Out("queued.ts")));
    }

    // cut --audio-language 与桌面端导出设置中的音轨语言相同：TS 来源按 PID，其他来源按流序号，各种精度与输出格式都生效。
    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts", "ts")]
    [InlineData("h264.ts", "mp4")]
    [InlineData("h264.mkv", "mkv")]
    [InlineData("h264.mkv", "ts")]
    public async Task CutWritesTheGivenAudioLanguage(string fixture, string container)
    {
        var source = Fixture(fixture);
        int track;
        using (var input = FormatContext.OpenInputUrl(source))
        {
            input.LoadStreamInfo();
            track = fixture.EndsWith(".ts", StringComparison.Ordinal) ? AudioPid(source) : input.GetAudioStream().Index;
        }
        var points = await SavePointsAsync(source, ClipCutMode.KeyFrame, ClipListMode.Keep, "language");
        var smartPoints = await SavePointsAsync(source, ClipCutMode.FrameAccurate, ClipListMode.Keep, "language-smart");
        string[][] modes = [["--range", "1:3"], ["--range", "1:3", "--range", "5:7"], ["--range", "1:3", "--frame-accurate"],
            ["--range", "1:3", "--remove"], ["--range", "1:3", "--remove", "--frame-accurate"], ["--points", points], ["--points", smartPoints]];
        for (var i = 0; i < modes.Length; i++)
        {
            var output = Out($"language-{i}.{container}");
            var result = await RunAsync(["cut", source, "-o", output, .. modes[i], "--audio-language", $"{track}=YUE"]);
            Assert.True(result.ExitCode == 0, result.Error);
            Assert.Equal("yue", AudioLanguage(output));
            var entry = JsonSerializer.Deserialize<JsonElement>(result.Output).GetProperty("audio_languages").EnumerateArray().Single();
            Assert.Equal((track, "yue"), (entry.GetProperty("track").GetInt32(), entry.GetProperty("language").GetString()));
        }
    }

    // cut --subtitle-language：TS 的 DVB 字幕与其他来源的文字字幕，各种精度与输出格式都写入语言，字幕数据不变，摘要与音轨分开列出。
    [NativeMediaTheory("subtitles")]
    [InlineData("ts")]
    [InlineData("mkv")]
    public Task CutWritesTheLanguageOfBroadcastSubtitles(string container) => CutSubtitleLanguageAsync("subtitles", "bitmap.ts", container);

    [NativeMediaTheory("remux")]
    [InlineData("multi.mkv", "mkv")]
    [InlineData("multi.mp4", "mp4")]
    [InlineData("multi.mp4", "mov")]
    public Task CutWritesTheLanguageOfTextSubtitles(string fixture, string container) => CutSubtitleLanguageAsync("remux", fixture, container);

    // PGS 字幕可以写入 MKV，两种剪辑精度都能指定语言。MP4 放不下，智能剪辑时说明这条轨道不输出、指定的语言没有写入，摘要不列出。
    [NativeMediaFact("subtitles")]
    public async Task LanguagesOfTracksLeftOutArePointedOut()
    {
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("subtitles"), "bitmap.mkv");
        Task<(int ExitCode, string Output, string Error)> Cut(string output, params string[] precision) =>
            RunAsync(["cut", source, "-o", output, "--overwrite", "--range", "1:4", "--subtitle-language", "1=yue", .. precision]);
        foreach (string[] precision in new string[][] { [], ["--frame-accurate"] })
        {
            var written = await Cut(Out("bitmap.mkv"), precision);
            Assert.Equal(0, written.ExitCode);
            Assert.DoesNotContain("--subtitle-language", written.Error);
            using var input = FormatContext.OpenInputUrl(Out("bitmap.mkv"));
            input.LoadStreamInfo();
            Assert.True(Subtitle(input).Metadata.TryGetValue("language", out var language) && language == "yue");
        }
        var result = await Cut(Out("left-out.mp4"), "--frame-accurate");
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("hdmv_pgs", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--subtitle-language 1", result.Error);
        Assert.Empty(JsonNode.Parse(result.Output)!["subtitle_languages"]!.AsArray());
    }

    private static MediaStream Subtitle(FormatContext input) =>
        input.Streams.First(stream => stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_SUBTITLE);

    private async Task CutSubtitleLanguageAsync(string group, string fixture, string container)
    {
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory(group), fixture);
        int track;
        using (var input = FormatContext.OpenInputUrl(source))
        {
            input.LoadStreamInfo();
            var subtitle = Subtitle(input);
            track = fixture.EndsWith(".ts", StringComparison.Ordinal) ? subtitle.Id : subtitle.Index;
        }
        string[][] modes = [["--range", "1:4"], ["--range", "1:4", "--frame-accurate"], ["--range", "2:4", "--remove"]];
        for (var i = 0; i < modes.Length; i++)
        {
            var (plain, changed) = (Out($"plain-{i}.{container}"), Out($"changed-{i}.{container}"));
            Assert.Equal(0, (await RunAsync(["cut", source, "-o", plain, .. modes[i]])).ExitCode);
            var result = await RunAsync(["cut", source, "-o", changed, .. modes[i], "--subtitle-language", $"{track}=YUE"]);
            Assert.True(result.ExitCode == 0, result.Error);
            Assert.Equal("yue", Read(changed).Language);
            Assert.NotEqual("yue", Read(plain).Language);
            Assert.NotEmpty(Read(plain).Packets);
            Assert.Equal(Read(plain).Packets, Read(changed).Packets);
            var report = JsonSerializer.Deserialize<JsonElement>(result.Output);
            Assert.Empty(report.GetProperty("audio_languages").EnumerateArray());
            var entry = report.GetProperty("subtitle_languages").EnumerateArray().Single();
            Assert.Equal((track, "yue"), (entry.GetProperty("track").GetInt32(), entry.GetProperty("language").GetString()));
        }

        static unsafe int Size(Packet packet) => ((AVPacket*)packet)->size;

        static (string Language, (long, int)[] Packets) Read(string path)
        {
            using var input = FormatContext.OpenInputUrl(path);
            input.LoadStreamInfo();
            var subtitle = Subtitle(input);
            return (subtitle.Metadata.TryGetValue("language", out var language) ? language : "",
                input.ReadPackets().Where(packet => packet.StreamIndex == subtitle.Index).Select(packet => (packet.Pts, Size(packet))).ToArray());
        }
    }

    // 工程中为字幕指定的语言写入输出，报告中列在字幕语言下。
    [NativeMediaFact("subtitles")]
    public async Task SavedLanguagesOfBroadcastSubtitlesAreWrittenAndListed()
    {
        var project = await SaveProjectAsync(Path.Combine(NativeTestEnvironment.FixtureDirectory("subtitles"), "bitmap.ts"),
            ClipCutMode.KeyFrame, ClipListMode.Keep, "subtitle-ts",
            value => value.TsAudioLanguages = new Dictionary<int, string> { [0x101] = "yue" }, (1, 4));
        await ExportSubtitleLanguageAsync(project, "subtitle.ts", "[]", """[{"track":257,"language":"yue"}]""");
    }

    [NativeMediaFact("remux")]
    public async Task SavedLanguagesOfTextSubtitlesAreWrittenAndListed()
    {
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "multi.mkv");
        var project = await SaveProjectAsync(source, ClipCutMode.KeyFrame, ClipListMode.Keep, "subtitle-mkv", value =>
        {
            using var input = FormatContext.OpenInputUrl(source);
            input.LoadStreamInfo();
            var video = input.GetVideoStream();
            value.RemuxSettings = ClipExportSettings.CreateRemux(input, video.Index, 0, video.TimeBase, "mkv");
            value.RemuxSettings.AudioLanguages = new() { [2] = "cmn", [3] = "yue" };
        }, (1, 4));
        await ExportSubtitleLanguageAsync(project, "subtitle.mkv", """[{"track":2,"language":"cmn"}]""",
            """[{"track":3,"language":"yue"}]""");
    }

    private async Task ExportSubtitleLanguageAsync(string project, string name, string audio, string subtitles)
    {
        var result = await RunAsync(["export", project, "-o", Out(name)]);
        Assert.True(result.ExitCode == 0, result.Error);
        var report = JsonNode.Parse(result.Output)!;
        Assert.Equal((audio, subtitles), (report["audio_languages"]!.ToJsonString(), report["subtitle_languages"]!.ToJsonString()));
        using var input = FormatContext.OpenInputUrl(Out(name));
        input.LoadStreamInfo();
        Assert.Equal("yue", input.Streams.First(stream => stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_SUBTITLE)
            .Metadata.TryGetValue("language", out var language) ? language : "");
    }

    // MKV 不记录解码时间，定位后由其后的包推算。关键帧剪辑的输出以关键帧结尾：起止点落在末尾这一帧时，后面没有包可用。
    [NativeMediaTheory("frameaccurate")]
    [InlineData(".mkv")]
    [InlineData(".mp4")]
    public async Task ClipsEndingOnAKeyframeCanBeCutAgain(string extension)
    {
        var source = Out("first.mkv");
        await CutAsync(source, Fixture("h264.mkv"), Frames((0, 90)), "0:3.1");
        var output = Out("again" + extension);
        await CutAsync(output, source, Frames((0, 90)), "0:3.003");
        await CutAsync(output, source, Frames((60, 90)), "2.1:2.5");
        await CutAsync(output, source, [90], "3.003:");
        await CutAsync(output, source, Frames((0, 30), (60, 90)), "0:1", "2.1:2.5");

        async Task CutAsync(string target, string input, IEnumerable<int> expected, params string[] ranges)
        {
            var result = await RunAsync(["cut", input, "-o", target, "--overwrite", .. ranges.SelectMany(range => new[] { "--range", range })]);
            Assert.True(result.ExitCode == 0, $"{string.Join(' ', ranges)}: {result.Error}");
            Assert.Equal(expected, FrameAccurateExportTests.DecodeNumbers(target));
        }
    }

    [NativeMediaFact("remux")]
    public async Task UnusableStartsAreExplainedWithNearbyKeyframes()
    {
        var pyramid = Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "open-gop-h264-pyramid.mkv");
        var source = Out("damaged.mkv");
        RemuxExportServiceTests.ClearReference(pyramid, source, 12);
        var result = await RunAsync(["cut", source, "-o", Out("start.mkv"), "--range", "2:4"]);
        Assert.Equal(3, result.ExitCode);
        Assert.Contains("--frame-accurate", result.Error);
        Assert.Contains("0:00:00.000", result.Error);
        Assert.DoesNotContain("UnsafeGop", result.Error);
        Assert.False(File.Exists(Out("start.mkv")));
        Assert.Equal(0, (await RunAsync(["cut", pyramid, "-o", Out("start.mkv"), "--range", "2:4"])).ExitCode);
    }

    // AAC 每个 PES 的帧数不同，任意接缝处的音频都不能与上一段重叠，否则 MP4 无法写出。
    [NativeMediaTheory("frameaccurate")]
    [InlineData("--remove", "2:4")]
    [InlineData("--remove", "2.5:4.2")]
    [InlineData("--remove", "1:3", "5:7")]
    [InlineData("", "0:2", "4:6", "8:10")]
    [InlineData("", "1:4", "6:9")]
    public async Task JoinedAudioNeverOverlaps(string mode, params string[] ranges)
    {
        string[] arguments = [.. ranges.SelectMany(range => new[] { "--range", range }), .. mode.Length > 0 ? new[] { mode } : []];
        foreach (var name in new[] { "joined.mp4", "joined.ts" })
        {
            var result = await RunAsync(["cut", Fixture("h264.ts"), "-o", Out(name), .. arguments]);
            Assert.True(result.ExitCode == 0, result.Error);
            using var input = FormatContext.OpenInputUrl(Out(name));
            input.LoadStreamInfo();
            var audio = input.GetAudioStream();
            var frame = 1024d / audio.Codecpar!.SampleRate;
            double? previous = null;
            foreach (var packet in input.ReadPackets().Where(packet => packet.StreamIndex == audio.Index))
            {
                var time = packet.Pts * audio.TimeBase.num / (double)audio.TimeBase.den;
                Assert.True(previous is null || time - previous > frame * 0.9, $"{name}: {previous} {time}");
                previous = time;
            }
        }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task AudioLanguagesThatCannotApplyAreRefusedBeforeWriting()
    {
        var ts = Fixture("h264.ts");
        var pid = AudioPid(ts);
        var output = Out("refused.ts");
        // 不是音轨、不存在、同时被排除、两种语言、代码不是三个字母。
        foreach (var arguments in new string[][]
                 {
                     ["--audio-language", "0x0100=yue"], ["--audio-language", "0x0999=yue"],
                     ["--audio-language", $"{pid}=yue", "--exclude-pid", $"{pid}"],
                     ["--audio-language", $"{pid}=yue", "--audio-language", $"0x{pid:X}=cmn"],
                     ["--audio-language", $"{pid}=zh"], ["--audio-language", $"{pid}="]
                 })
        {
            Assert.NotEqual(0, (await RunAsync(["cut", ts, "-o", output, "--range", "1:3", .. arguments])).ExitCode);
            Assert.False(File.Exists(output));
        }
        Assert.NotEqual(0, (await RunAsync(["cut", Fixture("h264.mkv"), "-o", Out("refused.mkv"), "--range", "1:3",
            "--audio-language", "0=yue"])).ExitCode);
        // 两个选项各用于自己的轨道。
        foreach (var (source, option) in new[]
                 {
                     (ts, $"--subtitle-language={pid}=yue"), (ts, "--subtitle-language=0x0999=yue"),
                     (Fixture("h264.mkv"), "--subtitle-language=1=yue"), (Fixture("h264.mkv"), "--subtitle-language=99=yue")
                 })
            Assert.NotEqual(0, (await RunAsync(["cut", source, "-o", Out("refused.mkv"), "--range", "1:3", option])).ExitCode);
        Assert.False(File.Exists(Out("refused.mkv")));
        // 同一语言写两次只算一次。
        Assert.Equal(0, (await RunAsync(["cut", ts, "-o", output, "--range", "1:3", "--audio-language", $"{pid}=yue",
            "--audio-language", $"0x{pid:X}=yue"])).ExitCode);
    }

    private static string AudioLanguage(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        return input.GetAudioStream().Metadata.TryGetValue("language", out var language) ? language : "";
    }

    // 工程选择 MP4 时，放不下的 DVB 字幕自动排除并说明；没有在工程中选择的容器仍要求保留全部轨道。
    [NativeMediaFact("subtitles")]
    public async Task TracksTheSavedContainerCannotHoldAreLeftOut()
    {
        var subtitles = Path.Combine(NativeTestEnvironment.FixtureDirectory("subtitles"), "bitmap.ts");
        var bitmap = await SaveProjectAsync(subtitles, ClipCutMode.KeyFrame, ClipListMode.Keep, "bitmap", value =>
        {
            value.Version = 8;
            value.TsExportContainer = "mp4";
        }, (1, 4), (5, 7));
        var exported = await RunAsync(["export", bitmap, "-o", Out("bitmap.mp4")]);
        Assert.Equal(0, exported.ExitCode);
        Assert.Contains("0x0101 DVB_SUBTITLE", exported.Error);
        // MKV 能保留这条字幕，不需要说明。
        Assert.NotEqual(0, (await RunAsync(["cut", subtitles, "-o", Out("strict.mp4"), "--range", "1:4"])).ExitCode);
        var kept = await RunAsync(["export", bitmap, "-o", Out("bitmap.mkv")]);
        Assert.Equal(0, kept.ExitCode);
        Assert.DoesNotContain("DVB_SUBTITLE", kept.Error);
    }

    // 工程时间线中片段的保存顺序为 B、A、A：requested 原样列出 3 段，成品与 kept 只有按位置排列的 A、B 两段。
    [NativeMediaTheory("frameaccurate")]
    [InlineData(ClipCutMode.KeyFrame, "out.ts")]
    [InlineData(ClipCutMode.FrameAccurate, "out.mkv")]
    public async Task ProjectClipsInAnyOrderExportOnceInSourceOrder(ClipCutMode mode, string name)
    {
        var project = await SaveProjectAsync(Fixture("h264.ts"), mode, ClipListMode.Keep, "unordered",
            project => project.Clips = [project.Clips[1], project.Clips[0], ClipPointService.Copy(project.Clips[0])]);
        string[] args = ["export", project, "-o", Out(name)];
        var result = await RunAsync(args);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(mode == ClipCutMode.FrameAccurate ? Frames((74, 134), (215, 278)) : Frames((60, 120), (210, 270)),
            FrameAccurateExportTests.DecodeNumbers(Out(name)));
        var report = JsonSerializer.Deserialize<JsonElement>(result.Output);
        Assert.Equal(3, report.GetProperty("requested").GetArrayLength());
        Assert.Equal(2, report.GetProperty("kept").GetArrayLength());
        Assert.Equal(2, report.GetProperty("segments").GetInt32());
    }

    [NativeMediaFact("frameaccurate")]
    public async Task QueuesUseSavedModesAndCheckTargetsBeforeWritingAnything()
    {
        var ts = Fixture("h264.ts");
        var m2ts = Fixture("h264.m2ts");
        var keyFrameItem = await QueueItemAsync(ts, ClipCutMode.KeyFrame, Out("first.ts"));
        var exactItem = await QueueItemAsync(m2ts, ClipCutMode.FrameAccurate, Out("second.m2ts"));
        // 只有队列、没有时间线来源的工程；删除模式不影响队列中已展开的片段。
        var project = new CutterProject { Version = 6, ClipMode = ClipListMode.Remove, Queue = [keyFrameItem, exactItem] };
        CutterProjectService.PopulateSources(project);
        var path = Path.Combine(_directory, "queue.tscut");
        await CutterProjectService.SaveAsync(path, project);
        var before = await File.ReadAllBytesAsync(path);

        await File.WriteAllTextAsync(Out("second.m2ts"), "kept");
        Assert.Equal(2, (await RunAsync(["export", path, "--queue"])).ExitCode);
        Assert.False(File.Exists(Out("first.ts")));
        Assert.Equal("kept", await File.ReadAllTextAsync(Out("second.m2ts")));
        File.Delete(Out("second.m2ts"));

        var result = await RunAsync(["export", path, "--queue"]);
        Assert.Equal(0, result.ExitCode);
        // 第 1 项仍按关键帧剪辑：从第 60 帧的关键帧开始，含终点关键帧（第 120 帧）。
        Assert.Equal(Frames((60, 120)), FrameAccurateExportTests.DecodeNumbers(Out("first.ts")));
        Assert.Equal(Frames((74, 134)), FrameAccurateExportTests.DecodeNumbers(Out("second.m2ts")));
        Assert.Equal(before, await File.ReadAllBytesAsync(path));

        // --output-dir 保留各项文件名；两个项目的文件名相同时整次拒绝。
        var exports = Directory.CreateDirectory(Path.Combine(_directory, "exports")).FullName;
        Assert.Equal(0, (await RunAsync(["export", path, "--queue", "--output-dir", exports])).ExitCode);
        Assert.True(File.Exists(Path.Combine(exports, "first.ts")));
        var duplicate = await QueueItemAsync(ts, ClipCutMode.KeyFrame, Path.Combine(_directory, "sub", "first.ts"));
        Directory.CreateDirectory(Path.Combine(_directory, "sub"));
        var clash = new CutterProject { Version = 6, Queue = [keyFrameItem, duplicate] };
        CutterProjectService.PopulateSources(clash);
        var clashPath = Path.Combine(_directory, "clash.tscut");
        await CutterProjectService.SaveAsync(clashPath, clash);
        var other = Directory.CreateDirectory(Path.Combine(_directory, "other")).FullName;
        Assert.Equal(1, (await RunAsync(["export", clashPath, "--queue", "--output-dir", other])).ExitCode);
        Assert.Empty(Directory.EnumerateFileSystemEntries(other));
    }

    // 时间戳跨过 33 位回绕的素材（第 69、70 帧之间）：画面与相对时间不变，剪辑结果与原素材相同。
    [NativeMediaTheory("frameaccurate")]
    [MemberData(nameof(Combinations))]
    public async Task TimestampWrapDoesNotChangeTheCutFrames(bool remove, bool frameAccurate, string extension, int[] expected)
    {
        var source = WrappedSource();
        var output = Out("out" + extension);
        string[] args = ["cut", source, "-o", output, "--range", "2.5:4.5", "--range", "7.2:9.3"];
        if (remove)
            args = [.. args, "--remove"];
        if (frameAccurate)
            args = [.. args, "--frame-accurate"];
        Assert.Equal(0, (await RunAsync(args)).ExitCode);
        Assert.Equal(expected, FrameAccurateExportTests.DecodeNumbers(output));
        if (!frameAccurate && extension == ".ts")
            AssertCopiedVideo(source, output);
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData(false, ".ts")]
    [InlineData(false, ".mkv")]
    [InlineData(true, ".ts")]
    [InlineData(true, ".mkv")]
    public async Task RangesBeforeAndAcrossTheTimestampWrapKeepTheirFrames(bool frameAccurate, string extension)
    {
        // 0–1 秒全在回绕之前；1.5–3 秒跨过回绕。关键帧剪辑为 [0, 30] 与 [30, 60]，相接合并为一段。
        var output = Out("out" + extension);
        string[] args = ["cut", WrappedSource(), "-o", output, "--range", "0:1", "--range", "1.5:3"];
        if (frameAccurate)
            args = [.. args, "--frame-accurate"];
        var result = await RunAsync(args);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(frameAccurate ? Frames((0, 29), (45, 89)) : Frames((0, 60)), FrameAccurateExportTests.DecodeNumbers(output));
        var kept = JsonSerializer.Deserialize<JsonElement>(result.Output).GetProperty("kept").EnumerateArray()
            .Select(span => span.GetProperty("start").GetDouble()).ToArray();
        Assert.Equal(0, kept[0]);
    }

    [NativeMediaFact("frameaccurate")]
    public async Task SnapshotsOfAWrappedSourceShowTheFramesAtTheirTimes()
    {
        // 第 69 帧（2.302 秒）是回绕前的最后一帧，第 70 帧（2.336 秒）是回绕后的第一帧；--keyframe 取第 60 帧。
        var source = WrappedSource();
        var folder = Out("shots");
        var result = await RunAsync(["snapshot", source, "-o", folder, "--image-format", "jpg",
            "--at", "0", "--at", "1", "--at", "2.3", "--at", "2.33", "--at", "5"]);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(new[] { 0, 30, 69, 70, 150 }, SnapshotNumbers(result.Output));
        result = await RunAsync(["snapshot", source, "-o", Out("key.jpg"), "--at", "2.9", "--keyframe"]);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(new[] { 60 }, SnapshotNumbers(result.Output));
    }

    [NativeMediaFact("frameaccurate")]
    public async Task DesktopTimelineOfAWrappedSourceMatchesTheCommandLine()
    {
        var source = WrappedSource();
        long origin;
        using (var index = MediaClipIndex.Open(source))
            origin = index.OriginPts;
        // 时间轴从文件第一帧（回绕前，时间戳为负）开始；按时间定位取不早于该时刻的关键帧，回绕前后都能取到。
        Assert.Equal(-(69 * 3003 + 1500), origin);
        var located = await OnUiAsync(async () =>
        {
            using var video = new VideoInstance(source, false, null);
            await video.InitVideoAsync();
            var frames = new[] { 0, 0.5, 2.5 }.Select(seconds =>
                Release(VideoInstance.DecodeAtTimeSync(video, TimeSpan.FromSeconds(seconds)))).ToList();
            // 逐帧定位取不早于目标的帧；步进跨过回绕点时上一帧、下一帧都相邻。
            foreach (var target in new[] { origin + 1, origin + 69 * 3003 - 1, origin + 70 * 3003 - 1 })
                frames.Add(Release(await video.DecodeFrameFromPtsAsync(target)));
            frames.Add(Release(await video.DecodeAdjacentFrameAsync(origin + 70 * 3003, -1)));
            frames.Add(Release(await video.DecodeAdjacentFrameAsync(origin + 69 * 3003, 1)));
            return (video.FirstFramePts, frames);
        });
        Assert.Equal(origin, located.FirstFramePts);
        Assert.Equal(new[] { 0, 30, 90, 1, 69, 70, 69, 70 }.Select(frame => origin + frame * 3003L), located.frames);

        // 桌面端在同一素材上保存的剪辑点与队列，命令行按相同的时间轴剪辑。
        var keep = await SavePointsAsync(source, ClipCutMode.KeyFrame, ClipListMode.Keep, "keep");
        var keepExact = await SavePointsAsync(source, ClipCutMode.FrameAccurate, ClipListMode.Keep, "keep-exact");
        Assert.Equal(0, (await RunAsync(["cut", source, "-o", Out("a.ts"), "--points", keep])).ExitCode);
        Assert.Equal(Frames((60, 120), (210, 270)), FrameAccurateExportTests.DecodeNumbers(Out("a.ts")));
        Assert.Equal(0, (await RunAsync(["cut", source, "-o", Out("b.mkv"), "--points", keepExact])).ExitCode);
        Assert.Equal(Frames((74, 134), (215, 278)), FrameAccurateExportTests.DecodeNumbers(Out("b.mkv")));

        // 同一文件、时间轴原点记为回绕后第一个关键帧（第 90 帧）的剪辑点：关键帧 TS 剪辑点按字节位置导出，不比对时间轴；
        // 帧精确剪辑点按时间定位，提示时间轴起点不同，而不是来自其他文件。
        async Task<string> ShiftedAsync(string path, string name)
        {
            var node = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
            node["FirstFramePts"] = origin + 90 * 3003;
            var shiftedPath = Path.Combine(_directory, name + "." + ClipPointService.Extension);
            await File.WriteAllTextAsync(shiftedPath, node.ToJsonString());
            return shiftedPath;
        }
        Assert.Equal(0, (await RunAsync(["cut", source, "-o", Out("c.ts"), "--points", await ShiftedAsync(keep, "shifted")])).ExitCode);
        Assert.Equal(Frames((60, 120), (210, 270)), FrameAccurateExportTests.DecodeNumbers(Out("c.ts")));
        var rejected = await RunAsync(["cut", source, "-o", Out("d.mkv"), "--points", await ShiftedAsync(keepExact, "shifted-exact")]);
        Assert.Equal(3, rejected.ExitCode);
        Assert.Contains("its timeline now starts at a different frame", rejected.Error);
        Assert.False(File.Exists(Out("d.mkv")));

        var project = new CutterProject
        {
            Version = 6,
            Queue = [await QueueItemAsync(source, ClipCutMode.KeyFrame, Out("first.ts")),
                await QueueItemAsync(source, ClipCutMode.FrameAccurate, Out("second.ts"))]
        };
        CutterProjectService.PopulateSources(project);
        var path = Path.Combine(_directory, "queue.tscut");
        await CutterProjectService.SaveAsync(path, project);
        Assert.Equal(0, (await RunAsync(["export", path, "--queue"])).ExitCode);
        Assert.Equal(Frames((60, 120)), FrameAccurateExportTests.DecodeNumbers(Out("first.ts")));
        Assert.Equal(Frames((74, 134)), FrameAccurateExportTests.DecodeNumbers(Out("second.ts")));
    }

    /// <summary>h264.ts 的回绕副本：第 69 帧在回绕前 1500、第 70 帧在回绕后 1503（约 2.3 秒处）。</summary>
    private string WrappedSource()
    {
        var path = Out("wrapped.ts");
        WrappedTimestampSample.Write(Fixture("h264.ts"), path, 69 * 3003 + 1500);
        return path;
    }

    /// <summary>释放预览解码结果的画面，返回其时间戳；没有结果时为 long.MinValue。</summary>
    private static long Release(DecodeResult? result)
    {
        if (result is null)
            return long.MinValue;
        result.BitmapLease?.Dispose();
        if (result.BitmapLease is null)
            result.Bitmap?.Dispose();
        result.GpuFrame?.Dispose();
        return result.FramePts;
    }

    /// <summary>snapshot 写出的 JPG 按顺序读出顶部编码的帧号。</summary>
    private static int[] SnapshotNumbers(string output) =>
        JsonSerializer.Deserialize<JsonElement>(output).GetProperty("images").EnumerateArray()
            .Select(image => Assert.Single(FrameAccurateExportTests.DecodeNumbers(image.GetProperty("output").GetString()!)))
            .ToArray();

    private string Out(string name) => Path.Combine(_directory, name);

    private void AssertOnlyFiles(params string[] names) =>
        Assert.Equal(names.Order(StringComparer.Ordinal),
            Directory.EnumerateFiles(_directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));

    private void AssertNoTemporaryFiles() =>
        Assert.Empty(Directory.EnumerateFiles(_directory, ".tscutter-*"));

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(params string[] args)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "tscutter.exe" : "tscutter");
        var info = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, InheritedHandles = []
        };
        foreach (var arg in args.Concat(["--format", "json", "--lang", "en-US"]))
            info.ArgumentList.Add(arg);
        if (NativeTestEnvironment.RuntimeDirectory is { } runtime)
            info.Environment["TSCUTTER_FFMPEG_ROOT"] = runtime;
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await output, await error);
    }

    /// <summary>与桌面端导入剪辑点时相同：按时间区间（2.5–4.5 秒、7.2–9.3 秒）在素材中定位片段边界。</summary>
    private static async Task<List<ProjectClip>> LocateClipsAsync(string source, ClipCutMode mode, params (double Start, double End)[] ranges)
    {
        using var video = new VideoInstance(source, false, null);
        await video.InitVideoAsync();
        var clips = await ClipPointService.RelocateAsync(source, video.StreamSelection,
            ranges.Select(range => new ClipPointRange(new ProjectClip(), range.Start, range.End, true)).ToArray(), mode, null,
            CancellationToken.None);
        return clips.ToList();
    }

    /// <summary>在无头界面会话中运行：桌面端定位边界时会把解出的画面生成缩略图。</summary>
    private static async Task<T> OnUiAsync<T>(Func<Task<T>> action)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        return await session.Dispatch(action, CancellationToken.None);
    }

    private Task<string> SavePointsAsync(string source, ClipCutMode mode, ClipListMode clipMode, string name) =>
        OnUiAsync(() => SavePointsCoreAsync(source, mode, clipMode, name));

    private async Task<string> SavePointsCoreAsync(string source, ClipCutMode mode, ClipListMode clipMode, string name)
    {
        using var video = new VideoInstance(source, false, null);
        await video.InitVideoAsync();
        var file = new ClipPointFile
        {
            Source = new ProjectSource { Path = source }, PreviewSelection = video.StreamSelection,
            Duration = video.GetVideoDurationInSeconds(), FirstFramePts = video.FirstFramePts,
            TimeBaseNumerator = video.TimeBaseNumerator, TimeBaseDenominator = video.TimeBaseDenominator,
            TimeBasedSource = video.CanRemuxClip || mode == ClipCutMode.FrameAccurate,
            CutMode = mode, ClipMode = clipMode,
            Clips = (await LocateClipsAsync(source, mode, (2.5, 4.5), (7.2, 9.3))).Select(ClipPointService.Copy).ToList()
        };
        var holder = new CutterProject { Source = file.Source, Clips = file.Clips };
        CutterProjectService.PopulateSources(holder);
        file.Source = holder.Source!;
        var path = Path.Combine(_directory, name + "." + ClipPointService.Extension);
        await ClipPointService.SaveAsync(path, file);
        return path;
    }

    private Task<string> SaveProjectAsync(string source, ClipCutMode mode, ClipListMode clipMode, string name,
        Action<CutterProject>? configure = null, params (double Start, double End)[] ranges) =>
        OnUiAsync(() => SaveProjectCoreAsync(source, mode, clipMode, name, configure, ranges));

    private async Task<string> SaveProjectCoreAsync(string source, ClipCutMode mode, ClipListMode clipMode, string name,
        Action<CutterProject>? configure, (double Start, double End)[] ranges)
    {
        using var video = new VideoInstance(source, false, null);
        await video.InitVideoAsync();
        var clips = await LocateClipsAsync(source, mode, ranges.Length > 0 ? ranges : [(2.5, 4.5), (7.2, 9.3)]);
        foreach (var clip in clips)
            clip.IsSelected = true;
        var project = new CutterProject
        {
            Version = 6, Source = new ProjectSource { Path = source }, PreviewSelection = video.StreamSelection,
            CutMode = mode, ClipMode = clipMode, Clips = clips
        };
        configure?.Invoke(project);
        CutterProjectService.PopulateSources(project);
        var path = Path.Combine(_directory, name + ".tscut");
        await CutterProjectService.SaveAsync(path, project);
        return path;
    }

    /// <summary>与桌面端加入队列时相同的队列项：关键帧项保存字节范围，帧精确项保存设置快照与起止 PTS。</summary>
    private static Task<ProjectQueueItem> QueueItemAsync(string source, ClipCutMode mode, string output) =>
        OnUiAsync(() => QueueItemCoreAsync(source, mode, output));

    private static async Task<ProjectQueueItem> QueueItemCoreAsync(string source, ClipCutMode mode, string output)
    {
        using var video = new VideoInstance(source, false, null);
        await video.InitVideoAsync();
        var clip = (await LocateClipsAsync(source, mode, (2.5, 4.5)))[0];
        var frameAccurate = mode == ClipCutMode.FrameAccurate;
        return new ProjectQueueItem
        {
            ClipIndex = 1, GeneratedFileName = Path.GetFileName(output), Source = new ProjectSource { Path = source },
            FrameAccurate = frameAccurate ? video.CreateFrameAccurateSettings(null) : null,
            StartPts = frameAccurate ? Math.Max(clip.StartPts, video.FirstFramePts) : 0,
            EndPts = frameAccurate ? clip.EndPts : null,
            OutputFilePath = output, StartTime = clip.StartTime, EndTime = clip.EndTime,
            StartPosition = clip.StartPosition, EndPosition = clip.EndPosition,
            StartSignature = clip.StartSignature, EndSignature = clip.EndSignature
        };
    }

    /// <summary>模拟旧版本保存的文件：片段没有 EndFramePosition 字段。</summary>
    private static string WithoutEndFramePositions(string json, int? version = null)
    {
        var root = JsonNode.Parse(json)!.AsObject();
        foreach (var clip in root["Clips"]!.AsArray())
            clip!.AsObject().Remove("EndFramePosition");
        if (version is { } value)
            root["Version"] = value;
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static int AudioPid(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        return input.GetAudioStream().Id;
    }

    private static List<int> Pids(string path)
    {
        var data = File.ReadAllBytes(path);
        var size = TsPacketLayout.Detect(new MemoryStream(data)).PacketSize;
        var offset = size - TsPacket.Size;
        var result = new List<int>();
        for (var position = offset; position + TsPacket.Size <= data.Length; position += size)
            result.Add((data[position + 1] & 0x1F) << 8 | data[position + 2]);
        return result;
    }

    /// <summary>关键帧剪辑不重新编码：输出视频包中不含 PES 起始的包，负载与来源中的包逐字节相同。</summary>
    private static void AssertCopiedVideo(string source, string output)
    {
        var videoPid = Pids(source).Where(pid => pid is >= 0x20 and < 0x1FFF).GroupBy(pid => pid)
            .OrderByDescending(group => group.Count()).First().Key;
        var sourcePayloads = VideoPayloads(source, videoPid).ToHashSet();
        var outputPayloads = VideoPayloads(output, videoPid).ToList();
        Assert.NotEmpty(outputPayloads);
        Assert.All(outputPayloads, payload => Assert.Contains(payload, sourcePayloads));
    }

    private static IEnumerable<string> VideoPayloads(string path, int pid)
    {
        var data = File.ReadAllBytes(path);
        for (var position = 0; position + TsPacket.Size <= data.Length; position += TsPacket.Size)
        {
            var packet = data.AsSpan(position, TsPacket.Size);
            if (packet[0] != 0x47 || ((packet[1] & 0x1F) << 8 | packet[2]) != pid || (packet[1] & 0x40) != 0)
                continue;
            var start = (packet[3] & 0x20) != 0 ? 5 + packet[4] : 4;
            if (start < TsPacket.Size)
                yield return Convert.ToHexString(packet[start..]);
        }
    }
}
