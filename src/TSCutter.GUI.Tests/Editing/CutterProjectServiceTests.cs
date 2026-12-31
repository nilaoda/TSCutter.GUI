using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Files;

namespace TSCutter.GUI.Tests.Editing;

[Collection("Media file access")]
public sealed class CutterProjectServiceTests
{
    [Fact]
    public void RemuxExportOptionsAndIndependentQueueSnapshotSurviveProjectRoundTrip()
    {
        using var files = new ProjectTestFiles();
        var project = CreateProject(files.CreateSource());
        project.RemuxSettings = new RemuxExportSettings
        {
            Container = "mkv", ReferenceVideoIndex = 0, TimelineOriginSeconds = 0.021, StreamIndices = [0, 1, 3],
            FastSubtitleSeek = true
        };
        project.Queue[0].RemuxSettings = project.RemuxSettings.Snapshot();
        project.RemuxSettings.StreamIndices.Remove(3);
        project.RemuxSettings.FastSubtitleSeek = false;
        var restored = CutterProjectService.Deserialize(CutterProjectService.Serialize(project));
        Assert.Equal("mkv", restored.RemuxSettings!.Container);
        Assert.Equal(0.021, restored.RemuxSettings.TimelineOriginSeconds);
        Assert.Equal(new[] { 0, 1 }, restored.RemuxSettings.StreamIndices);
        Assert.Equal(new[] { 0, 1, 3 }, restored.Queue[0].RemuxSettings!.StreamIndices);
        Assert.False(restored.RemuxSettings.FastSubtitleSeek);
        Assert.True(restored.Queue[0].RemuxSettings!.FastSubtitleSeek);
    }

    [Fact]
    public void ExportSettingsWithoutSubtitleOptionDefaultToFastSeeking()
    {
        var settings = JsonSerializer.Deserialize<RemuxExportSettings>(
            """{"Container":"mkv","ReferenceVideoIndex":0,"StreamIndices":[0,1]}""");
        Assert.True(settings!.IsValid);
        Assert.True(settings.FastSubtitleSeek);
    }

    [Theory]
    [InlineData("mts")]
    [InlineData("m2ts")]
    [InlineData("bin")]
    public void ProjectClipsAreNotRestrictedToTsSuffix(string extension)
    {
        using var files = new ProjectTestFiles();
        var original = files.CreateSource();
        var path = Path.ChangeExtension(original.Path, extension);
        File.Move(original.Path, path);
        var project = CreateProject(CutterProjectService.Snapshot(path));
        var restored = CutterProjectService.Deserialize(CutterProjectService.Serialize(project));
        Assert.Equal(path, restored.Source!.Path);
        Assert.Equal(2, restored.Clips.Count);
    }

    [Fact]
    public async Task GrowingRecordingCanBeReopenedWithItsSavedClips()
    {
        using var files = new ProjectTestFiles();
        var source = files.CreateSource();
        var project = CreateProject(source);
        var projectPath = Path.Combine(files.DirectoryPath, "session.tscut");

        await CutterProjectService.SaveAsync(projectPath, project);
        await using (var append = new FileStream(source.Path, FileMode.Append, FileAccess.Write))
            await append.WriteAsync(new byte[32_000]);

        var restored = await CutterProjectService.LoadAsync(projectPath);
        Assert.Equal(source.Length, restored.Source!.Length);
        Assert.Equal(-1, restored.Clips[0].EndPosition);
        Assert.Equal(1, restored.SelectedClipIndex);
        Assert.Single(restored.Queue);
    }

    [Fact]
    public void ChangedSavedPrefixOrShorterRecordingIsRejected()
    {
        using var files = new ProjectTestFiles();
        var source = files.CreateSource();
        var json = CutterProjectService.Serialize(CreateProject(source));

        using (var stream = new FileStream(source.Path, FileMode.Open, FileAccess.ReadWrite))
        {
            stream.Position = 30_000;
            var original = stream.ReadByte();
            stream.Position--;
            stream.WriteByte((byte)(original ^ 0xFF));
        }
        Assert.Throws<ProjectSourceChangedException>(() => CutterProjectService.Deserialize(json));

        using (var stream = new FileStream(source.Path, FileMode.Open, FileAccess.Write))
            stream.SetLength(source.Length - 1);
        Assert.Throws<ProjectSourceChangedException>(() => CutterProjectService.Deserialize(json));
    }

    /// <summary>
    /// 关键帧压缩包签名（DVD 导出按画面定位切点）以文本保存在片段与队列中：往返后不变，格式错误的签名被拒绝。
    /// </summary>
    [Fact]
    public void KeyFrameSignaturesSurviveProjectRoundTripAndInvalidTextIsRejected()
    {
        var start = PacketEndSignature.Create(Enumerable.Range(0, 100).Select(i => (byte)i).ToArray());
        var end = PacketEndSignature.Create(Enumerable.Range(0, 80).Select(i => (byte)(255 - i)).ToArray());
        Assert.True(PacketEndSignature.TryParse(start.ToText(), out var parsed));
        Assert.Equal(start, parsed);
        Assert.Null(default(PacketEndSignature).ToTextOrNull());
        foreach (var invalid in new[] { "", "100", "31:" + new string('0', 128), "100:" + new string('0', 127), "100:" + new string('Z', 128) })
            Assert.False(PacketEndSignature.TryParse(invalid, out _));

        using var files = new ProjectTestFiles();
        var project = CreateProject(files.CreateSource());
        project.Clips[1].StartSignature = start.ToText();
        project.Clips[1].EndSignature = end.ToText();
        project.Queue[0].StartSignature = start.ToText();
        project.Queue[0].EndSignature = end.ToText();
        var restored = CutterProjectService.Deserialize(CutterProjectService.Serialize(project));
        Assert.Null(restored.Clips[0].StartSignature);
        Assert.Equal(start.ToText(), restored.Clips[1].StartSignature);
        Assert.Equal(end.ToText(), restored.Clips[1].EndSignature);
        Assert.Equal(start.ToText(), restored.Queue[0].StartSignature);
        Assert.Equal(end.ToText(), restored.Queue[0].EndSignature);

        project.Clips[1].EndSignature = "not a signature";
        Assert.Throws<InvalidDataException>(() => CutterProjectService.Deserialize(
            JsonSerializer.Serialize(project, AppJsonContext.Default.CutterProject)));
        project.Clips[1].EndSignature = end.ToText();
        project.Queue[0].StartSignature = "1:2";
        Assert.Throws<InvalidDataException>(() => CutterProjectService.Deserialize(
            JsonSerializer.Serialize(project, AppJsonContext.Default.CutterProject)));
    }

    [Fact]
    public void InvalidClipBoundaryIsRejectedBeforeRestoringState()
    {
        using var files = new ProjectTestFiles();
        var source = files.CreateSource();
        var project = CreateProject(source);
        project.Clips[0].StartPosition = source.Length + 1;
        var json = JsonSerializer.Serialize(project, AppJsonContext.Default.CutterProject);

        Assert.Throws<InvalidDataException>(() => CutterProjectService.Deserialize(json));
    }

    [Fact]
    public void LargeRecordingChecksSavedClipBoundaries()
    {
        using var files = new ProjectTestFiles();
        var path = Path.Combine(files.DirectoryPath, "long-recording.ts");
        const long boundary = 24 * 1024 * 1024 + 1234;
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            stream.SetLength(32 * 1024 * 1024);
        var source = CutterProjectService.Snapshot(path, [boundary]);
        var json = CutterProjectService.Serialize(CreateProject(source));

        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write))
        {
            stream.Position = boundary;
            stream.WriteByte(1);
        }
        Assert.Throws<ProjectSourceChangedException>(() => CutterProjectService.Deserialize(json));
    }

    [Fact]
    public void RepeatedQueueSourcesShareOneBoundedSnapshot()
    {
        using var files = new ProjectTestFiles();
        var source = files.CreateSource();
        var project = CreateProject(source);
        project.Queue.Clear();
        for (var index = 0; index < 100; index++)
            project.Queue.Add(new ProjectQueueItem
            {
                Source = new ProjectSource { Path = source.Path },
                OutputFilePath = Path.Combine(files.DirectoryPath, $"export-{index}.ts"),
                StartTime = index,
                EndTime = index + 1,
                StartPosition = index * 100,
                EndPosition = index * 100 + 50
            });
        project.Source = new ProjectSource { Path = source.Path };

        CutterProjectService.PopulateSources(project);

        Assert.All(project.Queue, item => Assert.Same(project.Source, item.Source));
        Assert.InRange(project.Source!.AnchorOffsets.Count, 2, 32);
        CutterProjectService.Validate(project);
    }

    /// <summary>队列中的合并项保存各段的边界，须使用版本 10；没有合并项的工程不写出这一项，版本也不变。</summary>
    [Fact]
    public async Task MergedQueueItemsKeepEveryRangeAndFollowAMovedSource()
    {
        using var files = new ProjectTestFiles();
        var project = CreateProject(files.CreateSource());
        Assert.DoesNotContain("\"Merge\"", CutterProjectService.Serialize(project));

        var json = WithMerge(project, 10, "[1, 188, 1880], [3, 3760, null]");
        var restored = CutterProjectService.Deserialize(json);
        Assert.Equal(10, restored.Version);
        CutterProjectService.PopulateSources(restored);
        // 来源的采样位置覆盖每一段的边界，不只是整体的起止。
        Assert.Superset(new HashSet<long> { 188, 1880, 3760 }, restored.Queue[0].Source.AnchorOffsets.ToHashSet());
        var saved = CutterProjectService.Serialize(restored);
        var ranges = JsonNode.Parse(saved)!["Queue"]![0]!["Merge"]!["Ranges"]!.AsArray();
        Assert.Equal([188L, 3760L], ranges.Select(range => (long)range!["Start"]!["Position"]!));
        Assert.Equal(1880, (long)ranges[0]!["End"]!["Position"]!);
        Assert.Null(ranges[1]!["End"]);

        var projectPath = Path.Combine(files.DirectoryPath, "session.tscut");
        await File.WriteAllTextAsync(projectPath, saved);
        var moved = Path.Combine(files.DirectoryPath, "renamed.ts");
        var original = restored.Queue[0].Source.Path;
        File.Move(original, moved);
        var relocated = await CutterProjectService.LoadAsync(projectPath,
            sourceLocations: new Dictionary<string, string> { [original] = moved });
        Assert.Equal(moved, relocated.Queue[0].Source.Path);
        Assert.Contains("3760", CutterProjectService.Serialize(relocated));
    }

    [Theory]
    [InlineData(9, "[1, 188, 1880]")]
    [InlineData(11, "[1, 188, 1880]")]
    [InlineData(10, "")]
    // 起点在终点之后、负的位置与超出文件的位置。
    [InlineData(10, "[1, 1880, 188]")]
    [InlineData(10, "[1, -1, 1880]")]
    [InlineData(10, "[1, 188, 1880], [2, 188, 999999]")]
    public void InvalidMergedQueueItemsAreRejected(int version, string ranges)
    {
        using var files = new ProjectTestFiles();
        var project = CreateProject(files.CreateSource());
        CutterProjectService.Deserialize(WithMerge(project, 10, "[1, 188, 1880]"));
        Assert.Throws<InvalidDataException>(() => CutterProjectService.Deserialize(WithMerge(project, version, ranges)));
    }

    // 每段写成 [起点秒数, 起点位置, 终点位置]，终点位置为 null 表示到文件结尾。
    private static string WithMerge(CutterProject project, int version, string ranges)
    {
        var json = JsonNode.Parse(CutterProjectService.Serialize(project))!;
        json["Version"] = version;
        var item = json["Queue"]![0]!;
        item["Merge"] = new JsonObject
        {
            ["Ranges"] = new JsonArray(JsonNode.Parse($"[{ranges}]")!.AsArray().Select(range => (JsonNode)new JsonObject
            {
                ["Start"] = Boundary((double)range![0]!, (long)range[1]!),
                ["End"] = range[2] is { } end ? Boundary((double)range[0]! + 1, (long)end) : null
            }).ToArray()),
            ["VideoPid"] = 256, ["AudioPids"] = new JsonArray(257)
        };
        return json.ToJsonString();

        static JsonObject Boundary(double time, long position) =>
            new() { ["Time"] = time, ["Pts"] = (long)(time * 90000), ["Position"] = position, ["Signature"] = null };
    }

    [Fact]
    public async Task JoinerOnlyProjectPreservesOriginalRangesAndRelocatesRepeatedSources()
    {
        using var files = new ProjectTestFiles();
        var source = files.CreateSource();
        var other = Path.Combine(files.DirectoryPath, "other.mp4");
        File.WriteAllBytes(other, new byte[1024]);
        var frame = new KeptBoundary(1, 90000, 188);
        var first = new ProjectJoinerItem
        {
            Source = source, ProgramId = 12, VideoStreamIndex = 2, VideoPid = 256,
            PreviewSelection = new(2, 256, 12), ExcludedStreamPids = [257],
            Ranges = [new(frame, frame), new(new KeptBoundary(2, long.MinValue, -1), null)]
        };
        var second = new ProjectJoinerItem
        {
            Source = new ProjectSource { Path = other }, VideoStreamIndex = 0, StreamIndices = [0, 1], TrackPairs = [new(258, 1)],
            Ranges = Enumerable.Range(0, 257).Select(i => new KeptRange(
                new KeptBoundary(i, long.MinValue, -1), new KeptBoundary(i + 0.5, long.MinValue, -1))).ToList()
        };
        var last = new ProjectJoinerItem
        {
            Source = new ProjectSource { Path = source.Path },
            Ranges = [new(frame, new KeptBoundary(3, 270000, 752))]
        };
        var project = new CutterProject
        {
            Version = 7,
            Joiner = new ProjectJoiner { CutMode = ClipCutMode.FrameAccurate, PreferredContainer = "MKV", Entries = [first, second, last] }
        };
        CutterProjectService.PopulateSources(project);
        Assert.Same(first.Source, last.Source);
        Assert.Equal(new long[] { 188, 752 }, first.Source.AnchorOffsets);
        var path = Path.Combine(files.DirectoryPath, "join.tscut");
        await CutterProjectService.SaveAsync(path, project);
        var moved = Path.Combine(files.DirectoryPath, "moved.ts");
        File.Move(source.Path, moved);
        var restored = await CutterProjectService.LoadAsync(path,
            sourceLocations: new Dictionary<string, string> { [source.Path] = moved });

        Assert.Null(restored.Source);
        Assert.Empty(restored.Queue);
        var joiner = Assert.IsType<ProjectJoiner>(restored.Joiner);
        Assert.Equal(ClipCutMode.FrameAccurate, joiner.CutMode);
        Assert.Equal("MKV", joiner.PreferredContainer);
        Assert.Equal(new[] { moved, other, moved }, joiner.Entries.Select(item => item.Source.Path));
        Assert.Equal(first.Ranges, joiner.Entries[0].Ranges);
        Assert.Equal(first.PreviewSelection, joiner.Entries[0].PreviewSelection);
        Assert.Equal(first.ExcludedStreamPids, joiner.Entries[0].ExcludedStreamPids);
        Assert.Equal(second.StreamIndices, joiner.Entries[1].StreamIndices);
        Assert.Equal(second.TrackPairs, joiner.Entries[1].TrackPairs);
        Assert.Null(joiner.Entries[0].TrackPairs);
        Assert.Equal(second.Ranges, joiner.Entries[1].Ranges);
        Assert.Equal(last.Ranges, joiner.Entries[2].Ranges);

        // 序号为负，或一条轨道重复使用的对应关系无效。
        foreach (var pairs in new List<JoinerTrackPair>[] { [new(-1, 1)], [new(1, -1)], [new(1, 2), new(1, 3)], [new(1, 2), new(3, 2)] })
        {
            joiner.Entries[1].TrackPairs = pairs;
            Assert.Throws<InvalidDataException>(() => CutterProjectService.Validate(restored));
        }
    }

    // 旧版程序会忽略换封装设置并按来源格式写出，因此只在版本 8 中有效；取值限于 mp4 与 mkv。
    [Theory]
    [InlineData(8, "mp4", true)]
    [InlineData(8, "mkv", true)]
    [InlineData(8, null, true)]
    [InlineData(8, "ts", false)]
    [InlineData(8, "MP4", false)]
    [InlineData(7, "mp4", false)]
    public void TsExportContainersNeedVersionEight(int version, string? container, bool valid)
    {
        using var files = new ProjectTestFiles();
        foreach (var queue in new[] { false, true })
        {
            var project = CreateProject(files.CreateSource());
            project.Version = version;
            if (queue)
                project.Queue[0].TsExportContainer = container;
            else
                project.TsExportContainer = container;
            if (!valid)
            {
                Assert.Throws<InvalidDataException>(() => CutterProjectService.Validate(project));
                continue;
            }
            var restored = CutterProjectService.Deserialize(CutterProjectService.Serialize(project));
            Assert.Equal(container, queue ? restored.Queue[0].TsExportContainer : restored.TsExportContainer);
        }
    }

    [Fact]
    public void OnlyAnExplicitVersionSevenJoinerMayBeEmpty()
    {
        var project = new CutterProject { Version = 7 };
        Assert.Throws<InvalidDataException>(() => CutterProjectService.Validate(project));
        project.Joiner = new ProjectJoiner();
        var restored = CutterProjectService.Deserialize(CutterProjectFile.Serialize(project));
        Assert.Empty(restored.Joiner!.Entries);
        project.Version = 6;
        Assert.Throws<InvalidDataException>(() => CutterProjectService.Validate(project));
        project.Version = 7;
        project.Joiner.PreferredContainer = "TS";
        Assert.Throws<InvalidDataException>(() => CutterProjectService.Validate(project));
    }

    [Fact]
    public async Task JoinerSourcesAreProtectedFromProjectAndExportWritesAndCheckedAgainstWorkspace()
    {
        using var files = new ProjectTestFiles();
        var project = CreateProject(files.CreateSource());
        var path = Path.Combine(files.DirectoryPath, "media.tscut");
        File.Copy(project.Source!.Path, path);
        var entry = new ProjectJoinerItem
        {
            Source = CutterProjectService.Snapshot(path), Ranges = [new(new KeptBoundary(0, long.MinValue, -1), null)]
        };
        project.Version = 7;
        project.Joiner = new ProjectJoiner { Entries = [entry] };
        CutterProjectService.Validate(project);
        await Assert.ThrowsAsync<InvalidDataException>(() => CutterProjectService.SaveAsync(path, project));
        project.Queue[0].OutputFilePath = path;
        Assert.Throws<InvalidDataException>(() => CutterProjectService.Validate(project));

        using var outside = new ProjectTestFiles();
        entry.Source = outside.CreateSource();
        var joinerOnly = new CutterProject { Version = 7, Joiner = project.Joiner };
        var directory = MediaFileUtil.CanonicalDirectory(files.DirectoryPath);
        var workspace = new MediaWorkspace(directory, directory);
        var previous = MediaFileAccess.Current;
        MediaFileAccess.ConfigureForProcess(new MediaFileAccess(workspace, error => error.ToString()));
        try
        {
            var error = Assert.Throws<InvalidDataException>(() => CutterProjectService.Prepare(joinerOnly));
            Assert.Equal(nameof(MediaFileAccessError.ProjectOutsideWorkspace), error.Message);
        }
        finally { MediaFileAccess.ConfigureForProcess(previous); }
    }

    [Fact]
    public void OpenEndedQueueCanRepresentCurrentFileEnd()
    {
        using var files = new ProjectTestFiles();
        var project = CreateProject(files.CreateSource());
        project.Queue[0].EndPosition = -1;
        project.Queue[0].EndTime = -1;

        var restored = CutterProjectService.Deserialize(CutterProjectService.Serialize(project));

        Assert.Equal(-1, restored.Queue[0].EndTime);
        restored.Queue[0].StartPosition = -1;
        Assert.Throws<InvalidDataException>(() => CutterProjectService.Validate(restored));
    }

    [Fact]
    public void GrowingRecordingInvalidatesOnlyOpenEndedExports()
    {
        var openEnded = new ProjectClip { WasExported = true, EndPosition = -1 };
        var fixedEnd = new ProjectClip { WasExported = true, EndPosition = 200 };

        Assert.True(CutterProjectService.IsSavedExportCurrent(openEnded, 1000, 1000));
        Assert.False(CutterProjectService.IsSavedExportCurrent(openEnded, 1000, 1200));
        Assert.True(CutterProjectService.IsSavedExportCurrent(fixedEnd, 1000, 1200));
    }

    [Fact]
    public void LabelsAndQueueNamingSurviveProjectRoundTrip()
    {
        using var files = new ProjectTestFiles();
        var project = CreateProject(files.CreateSource());
        project.Clips[0].Name = "Opening";
        project.Clips[0].Notes = "First line\nSecond line";
        project.Clips[0].Color = "blue";
        project.Queue[0].Name = "Queued opening";
        project.Queue[0].Notes = "Independent snapshot";
        project.Queue[0].Color = "green";
        project.Queue[0].ClipIndex = 2;
        project.Queue[0].GeneratedFileName = "Recording_002.ts";

        var restored = CutterProjectService.Deserialize(CutterProjectService.Serialize(project));

        Assert.Equal(4, restored.Version);
        Assert.Equal(("Opening", "First line\nSecond line", "blue"),
            (restored.Clips[0].Name, restored.Clips[0].Notes, restored.Clips[0].Color));
        Assert.Equal(("Queued opening", "Independent snapshot", "green", 2, "Recording_002.ts"),
            (restored.Queue[0].Name, restored.Queue[0].Notes, restored.Queue[0].Color,
                restored.Queue[0].ClipIndex, restored.Queue[0].GeneratedFileName));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void OlderProjectsDefaultToEmptyLabels(int version)
    {
        using var files = new ProjectTestFiles();
        var project = CreateProject(files.CreateSource());
        project.Version = version;
        var json = System.Text.Json.Nodes.JsonNode.Parse(CutterProjectService.Serialize(project))!;
        foreach (var item in json["Clips"]!.AsArray().Concat(json["Queue"]!.AsArray()))
            foreach (var property in new[] { "Name", "Notes", "Color", "ClipIndex", "GeneratedFileName" })
                item!.AsObject().Remove(property);

        var restored = CutterProjectService.Deserialize(json.ToJsonString());
        Assert.All(restored.Clips, clip => Assert.Equal(("", "", ""), (clip.Name, clip.Notes, clip.Color)));
        Assert.Equal(1, restored.Queue[0].ClipIndex);
        Assert.Empty(restored.Queue[0].GeneratedFileName);
    }

    [Fact]
    public void InvalidLabelsAreRejectedBeforeRestoringState()
    {
        using var files = new ProjectTestFiles();
        var project = CreateProject(files.CreateSource());
        project.Clips[0].Name = new string('a', ClipLabels.MaximumNameLength + 1);
        Assert.Throws<InvalidDataException>(() => CutterProjectService.Validate(project));
        project.Clips[0].Name = "";
        project.Clips[0].Notes = null!;
        Assert.Throws<InvalidDataException>(() => CutterProjectService.Validate(project));
        project.Clips[0].Notes = "";
        project.Queue[0].Color = "not-a-color";
        Assert.Throws<InvalidDataException>(() => CutterProjectService.Validate(project));
        project.Queue[0].Color = "";
        project.Queue[0].ClipIndex = 0;
        Assert.Throws<InvalidDataException>(() => CutterProjectService.Validate(project));
    }

    [Fact]
    public async Task MovedSourceUpdatesPreviewAndQueueAndCanBeSavedAtItsNewLocation()
    {
        using var files = new ProjectTestFiles();
        var source = files.CreateSource();
        var oldPath = source.Path;
        var project = CreateProject(source);
        var json = CutterProjectService.Serialize(project);
        var projectPath = Path.Combine(files.DirectoryPath, "session.tscut");
        await File.WriteAllTextAsync(projectPath, json);
        var moved = Path.Combine(files.DirectoryPath, "renamed.ts");
        File.Move(oldPath, moved);
        await using (var append = new FileStream(moved, FileMode.Append, FileAccess.Write))
            await append.WriteAsync(new byte[188]);

        var restored = await CutterProjectService.LoadAsync(projectPath,
            sourceLocations: new Dictionary<string, string> { [oldPath] = moved });

        Assert.Equal(moved, restored.Source!.Path);
        Assert.Equal(moved, restored.Queue[0].Source.Path);
        Assert.Equal(source.PrefixFingerprint, restored.Source.PrefixFingerprint);
        Assert.Equal(source.Length, restored.Source.Length);
        Assert.Equal((10d, 20d, 100L, 200L), (restored.Clips[1].StartTime, restored.Clips[1].EndTime,
            restored.Clips[1].StartPosition, restored.Clips[1].EndPosition));
        Assert.Equal(project.Queue[0].OutputFilePath, restored.Queue[0].OutputFilePath);
        Assert.Equal(json, await File.ReadAllTextAsync(projectPath));
        await CutterProjectService.SaveAsync(projectPath, restored);
        Assert.Equal(moved, (await CutterProjectService.LoadAsync(projectPath)).Source!.Path);
    }

    [Fact]
    public async Task ReplacementMustMatchSavedContentsAndMissingFilesReportTheOriginalPath()
    {
        using var files = new ProjectTestFiles();
        var source = files.CreateSource();
        var projectPath = Path.Combine(files.DirectoryPath, "session.tscut");
        await File.WriteAllTextAsync(projectPath, CutterProjectService.Serialize(CreateProject(source)));
        var replacement = Path.Combine(files.DirectoryPath, "replacement.ts");
        File.Move(source.Path, replacement);
        var locations = new Dictionary<string, string> { [source.Path] = replacement };
        var original = File.ReadAllBytes(replacement)[100];
        using (var stream = new FileStream(replacement, FileMode.Open, FileAccess.Write))
        {
            stream.Position = 100;
            stream.WriteByte((byte)(original ^ 255));
        }
        var changed = await Assert.ThrowsAsync<ProjectSourceChangedException>(() =>
            CutterProjectService.LoadAsync(projectPath, sourceLocations: locations));
        Assert.Equal(source.Path, changed.SourcePath);
        using (var stream = new FileStream(replacement, FileMode.Open, FileAccess.Write))
            stream.SetLength(source.Length - 1);
        await Assert.ThrowsAsync<ProjectSourceChangedException>(() =>
            CutterProjectService.LoadAsync(projectPath, sourceLocations: locations));
        File.Delete(replacement);
        var missing = await Assert.ThrowsAsync<FileNotFoundException>(() =>
            CutterProjectService.LoadAsync(projectPath, sourceLocations: locations));
        Assert.Equal(source.Path, missing.FileName);
    }

    [Fact]
    public async Task CrossPlatformProjectRelinksSourcesAndMakesForeignQueueTargetsLocal()
    {
        using var files = new ProjectTestFiles();
        var source = files.CreateSource();
        var currentPath = source.Path;
        // 刻意使用另一种系统的路径，模拟跨平台打开工程。
        var foreignDirectory = OperatingSystem.IsWindows() ? "/missing-recordings/" : @"Z:\missing-recordings\";
        source.Path = foreignDirectory + "recording.ts";
        var project = CreateProject(source);
        project.Queue[0].OutputFilePath = foreignDirectory + "queued.ts";
        project.Clips[1].OutputFilePath = foreignDirectory + "exported.ts";
        project.Clips[1].WasExported = true;
        var projectPath = Path.Combine(files.DirectoryPath, "session.tscut");
        await File.WriteAllTextAsync(projectPath, CutterProjectService.Serialize(project));
        var missing = await Assert.ThrowsAsync<FileNotFoundException>(() => CutterProjectService.LoadAsync(projectPath));
        Assert.Equal(source.Path, missing.FileName);

        var restored = await CutterProjectService.LoadAsync(projectPath,
            sourceLocations: new Dictionary<string, string> { [source.Path] = currentPath });

        Assert.Equal(currentPath, restored.Source!.Path);
        Assert.Equal(currentPath, restored.Queue[0].Source.Path);
        Assert.Equal(Path.Combine(files.DirectoryPath, "queued.ts"), restored.Queue[0].OutputFilePath);
        Assert.Null(restored.Clips[1].OutputFilePath);
        Assert.False(restored.Clips[1].WasExported);
    }

    [Fact]
    public async Task RelocationStillRejectsAnOutputThatWouldOverwriteTheSource()
    {
        using var files = new ProjectTestFiles();
        var source = files.CreateSource();
        var project = CreateProject(source);
        var projectPath = Path.Combine(files.DirectoryPath, "session.tscut");
        await File.WriteAllTextAsync(projectPath, CutterProjectService.Serialize(project));
        File.Move(source.Path, project.Queue[0].OutputFilePath);
        await Assert.ThrowsAsync<InvalidDataException>(() => CutterProjectService.LoadAsync(projectPath,
            sourceLocations: new Dictionary<string, string> { [source.Path] = project.Queue[0].OutputFilePath }));
    }

    private static CutterProject CreateProject(ProjectSource source) => new()
    {
        Source = source,
        SelectedClipIndex = 1,
        Clips =
        [
            new ProjectClip { StartTime = 0, EndTime = 60, StartPosition = 0,
                EndPosition = -1, IsSelected = true },
            new ProjectClip { StartTime = 10, EndTime = 20, StartPosition = 100,
                EndPosition = 200, IsSelected = true }
        ],
        Queue =
        [
            new ProjectQueueItem { Source = source, OutputFilePath =
                Path.Combine(Path.GetDirectoryName(source.Path)!, "export.ts"),
                StartTime = 10, EndTime = 20, StartPosition = 100, EndPosition = 200 }
        ]
    };

    private sealed class ProjectTestFiles : IDisposable
    {
        public string DirectoryPath { get; } = Path.Combine(
            Path.GetTempPath(),
            "tscutter-project-test-" + Guid.NewGuid().ToString("N"));

        public ProjectTestFiles() => Directory.CreateDirectory(DirectoryPath);

        public ProjectSource CreateSource()
        {
            var path = Path.Combine(DirectoryPath, "recording.ts");
            var content = new byte[160_000];
            Random.Shared.NextBytes(content);
            File.WriteAllBytes(path, content);
            return CutterProjectService.Snapshot(path);
        }

        public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
    }
}
