using System.Text.Json;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Editing;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>光盘来源的工程：标题随来源保存，按光盘内容核对，移动后可重新定位；不需要能播放的光盘。</summary>
[Collection("Media file access")]
public sealed class DiscProjectTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("tscutter-disc-project-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    private string CreateDvd(string name = "movie.disc")
    {
        var folder = Path.Combine(root, name);
        var structure = Directory.CreateDirectory(Path.Combine(folder, "VIDEO_TS")).FullName;
        foreach (var (file, length) in new[] { ("VIDEO_TS.IFO", 4096), ("VTS_01_0.IFO", 9000), ("VTS_01_0.BUP", 9000), ("VTS_01_1.VOB", 60_000) })
            File.WriteAllBytes(Path.Combine(structure, file), Enumerable.Range(0, length).Select(value => (byte)(value * 7 + length)).ToArray());
        return folder;
    }

    private static DiscInput Dvd(string path, int title) => new(DiscKind.Dvd, path, title, 1, TimeSpan.FromSeconds(120), []);

    private CutterProject CreateProject(string path)
    {
        var project = new CutterProject
        {
            Version = 9, CutMode = ClipCutMode.FrameAccurate,
            Source = new ProjectSource { Path = path, Disc = ProjectDisc.From(Dvd(path, 1), 0.04, 3600) },
            RemuxSettings = new RemuxExportSettings { Container = "vob", StreamIndices = [0, 1] },
            // 标题内的位置可以超过文件夹的总长度。
            Clips = [new ProjectClip { StartTime = 1, EndTime = 5, StartPosition = 500_000, EndPosition = 900_000, IsSelected = true }],
            Queue =
            [
                new ProjectQueueItem
                {
                    Source = new ProjectSource { Path = path, Disc = ProjectDisc.From(Dvd(path, 3)) },
                    FrameAccurate = new FrameAccurateExportSettings { Container = "vob", StreamIndices = [0] },
                    StartTime = 2, EndTime = 3, StartPosition = 700_000, EndPosition = 700_000,
                    OutputFilePath = Path.Combine(root, "queued.vob")
                },
                new ProjectQueueItem
                {
                    Source = new ProjectSource { Path = path, Disc = ProjectDisc.From(Dvd(path, 1)) },
                    RemuxSettings = new RemuxExportSettings { Container = "vob", StreamIndices = [0] },
                    StartTime = 2, EndTime = 3, StartPosition = 700_000, EndPosition = 800_000,
                    OutputFilePath = Path.Combine(root, "queued-2.vob")
                }
            ]
        };
        CutterProjectService.PopulateSources(project);
        return project;
    }

    private string Save(CutterProject project)
    {
        var path = Path.Combine(root, "session.tscut");
        File.WriteAllText(path, CutterProjectService.Serialize(project));
        return path;
    }

    [Fact]
    public async Task TitlesAreRestoredIntoTheExportSettings()
    {
        var folder = CreateDvd();
        var restored = await CutterProjectService.LoadAsync(Save(CreateProject(folder)));

        var disc = restored.RemuxSettings!.Disc!;
        Assert.Equal((DiscKind.Dvd, folder, 1, 1, TimeSpan.FromSeconds(120)),
            (disc.Kind, disc.SourcePath, disc.TitleNumber, disc.Angle, disc.Duration));
        Assert.Equal(3, restored.Queue[0].FrameAccurate!.Disc!.TitleNumber);
        // 同一标题共用一个实例，导出时才会当作同一来源。
        Assert.Same(disc, restored.Queue[1].RemuxSettings!.Disc);
        Assert.True(restored.Source!.Disc!.IsFolder);
        Assert.Equal((0.04, 3600L), (restored.Source.Disc.FirstFrameTime, restored.Source.Disc.FirstFramePts));
        Assert.Equal(restored.Source.PrefixFingerprint, restored.Queue[0].Source.PrefixFingerprint);
        Assert.Equal(4096 + 9000 + 60_000, restored.Source.Length);
    }

    [Fact]
    public void BoundariesBetweenKeyFramesKeepTheirOffsets()
    {
        var project = CreateProject(CreateDvd());
        var key = "32:" + new string('A', 128);
        project.Clips[0].StartSignature = key + "|-45045";
        project.Clips[0].EndSignature = key;
        var restored = CutterProjectService.Deserialize(CutterProjectService.Serialize(project));
        Assert.Equal((key + "|-45045", key), (restored.Clips[0].StartSignature, restored.Clips[0].EndSignature));

        project.Clips[0].StartSignature = key + "|x";
        Assert.Throws<InvalidDataException>(() => CutterProjectService.Deserialize(CutterProjectService.Serialize(project)));
    }

    [Fact]
    public async Task ImagesAreCheckedAsFilesOfAFixedLength()
    {
        var image = Path.Combine(root, "movie.iso");
        File.WriteAllBytes(image, new byte[50_000]);
        var path = Save(CreateProject(image));
        Assert.False((await CutterProjectService.LoadAsync(path)).Source!.Disc!.IsFolder);

        File.AppendAllText(image, "more");
        var changed = await Assert.ThrowsAsync<ProjectSourceChangedException>(() => CutterProjectService.LoadAsync(path));
        Assert.False(changed.IsDiscFolder);
    }

    [Theory]
    [InlineData("VTS_01_0.IFO", true)]
    [InlineData("VTS_01_1.VOB", true)]
    [InlineData("VTS_01_0.BUP", false)]
    public async Task OnlyFilesOfTheTitlesCountAsChanges(string file, bool rejected)
    {
        var folder = CreateDvd();
        var path = Save(CreateProject(folder));
        var target = Path.Combine(folder, "VIDEO_TS", file);
        var content = File.ReadAllBytes(target);
        content[^1] ^= 255;
        File.WriteAllBytes(target, content);
        if (rejected)
            Assert.True((await Assert.ThrowsAsync<ProjectSourceChangedException>(() => CutterProjectService.LoadAsync(path))).IsDiscFolder);
        else
            await CutterProjectService.LoadAsync(path);
    }

    [Fact]
    public async Task MovedFoldersAreFoundAgainForEveryTitle()
    {
        var folder = CreateDvd();
        var path = Save(CreateProject(folder));
        var moved = Path.Combine(root, "elsewhere");
        Directory.Move(folder, moved);

        var missing = await Assert.ThrowsAsync<ProjectDiscFolderMissingException>(() => CutterProjectService.LoadAsync(path));
        Assert.Equal(folder, missing.FileName);
        var locations = new Dictionary<string, string> { [folder] = moved };
        var restored = await CutterProjectService.LoadAsync(path, sourceLocations: locations);
        Assert.Equal(moved, restored.RemuxSettings!.Disc!.SourcePath);
        Assert.All(restored.Queue, item => Assert.Equal(moved, (item.FrameAccurate?.Disc ?? item.RemuxSettings!.Disc)!.SourcePath));

        // 选择的文件夹不是光盘时报告内容不符，而不是读取失败。
        locations[folder] = root;
        Assert.True((await Assert.ThrowsAsync<ProjectSourceChangedException>(() =>
            CutterProjectService.LoadAsync(path, sourceLocations: locations))).IsDiscFolder);
    }

    [Fact]
    public void FoldersNextToTheProjectReplaceMissingDiscs()
    {
        var folder = CreateDvd();
        var project = CreateProject(folder);
        var elsewhere = Directory.CreateDirectory(Path.Combine(root, "projects")).FullName;
        var path = Path.Combine(elsewhere, "session.tscut");
        File.WriteAllText(path, CutterProjectService.Serialize(project));
        var moved = Path.Combine(elsewhere, Path.GetFileName(folder));
        Directory.Move(folder, moved);

        Assert.Equal(moved, CutterProjectFile.LoadNearSources(path, out var relocated).Source!.Path);
        Assert.Equal(folder, Assert.Single(relocated).Key);
        // 光驱根目录没有名称，不能对应到工程所在的文件夹。
        Assert.Null(CutterProjectFile.FindNearby(elsewhere, OperatingSystem.IsWindows() ? @"X:\" : "/", isDiscFolder: true));
    }

    [Fact]
    public void BlurayPlaylistsKeepTheirSegments()
    {
        var folder = Path.Combine(root, "bluray");
        var playlists = Directory.CreateDirectory(Path.Combine(folder, "BDMV", "PLAYLIST")).FullName;
        var backup = Directory.CreateDirectory(Path.Combine(folder, "BDMV", "BACKUP")).FullName;
        File.WriteAllText(Path.Combine(playlists, "00800.mpls"), "playlist");
        File.WriteAllText(Path.Combine(backup, "index.bdmv"), "backup");
        DiscSegment[] segments = [new(1000, 91_000, 0, 0, 1920), new(1000, 91_000, 90_000, 1920, 3840)];
        var input = new DiscInput(DiscKind.BluRay, folder, 800, 0, TimeSpan.FromSeconds(2), segments);
        var project = new CutterProject
        {
            Version = 9, Source = new ProjectSource { Path = folder, Disc = ProjectDisc.From(input) },
            RemuxSettings = new RemuxExportSettings { Container = "m2ts", StreamIndices = [0] }
        };
        CutterProjectService.PopulateSources(project);
        Assert.Equal("playlist".Length, project.Source!.Length);
        var restored = CutterProjectService.Deserialize(CutterProjectService.Serialize(project));
        Assert.Equal(segments, restored.RemuxSettings!.Disc!.Segments);
        Assert.Equal(800, restored.RemuxSettings.Disc.TitleNumber);
    }

    [Fact]
    public void InvalidDiscEntriesAreRejected()
    {
        var folder = CreateDvd();
        Reject(project => project.Version = 8);
        Reject(project => project.RemuxSettings = null);
        Reject(project => project.Source!.Disc!.Duration = -1);
        Reject(project => project.Source!.Disc!.Title = -1);
        Reject(project => project.Source!.Disc!.Segments = [new DiscSegment(2, 1, 0)]);
        Reject(project => project.Source!.Disc!.Segments = null!);
        Reject(project => project.Queue[1].RemuxSettings = null);
        Reject(project => project.Queue[1].TsExportContainer = "mkv");
        Reject(project => project.Source!.Disc = null);
        Reject(project => project.Joiner = new ProjectJoiner
        {
            Entries = [new ProjectJoinerItem { Source = project.Source!, Ranges = [new KeptRange(new KeptBoundary(0, 0, 0), null)] }]
        });

        void Reject(Action<CutterProject> change)
        {
            var project = CreateProject(folder);
            change(project);
            Assert.Throws<InvalidDataException>(() => CutterProjectService.Deserialize(CutterProjectService.Serialize(project)));
        }
    }

    [Fact]
    public void OrdinaryProjectsDoNotMentionDiscs()
    {
        var path = Path.Combine(root, "recording.ts");
        File.WriteAllBytes(path, new byte[1880]);
        var project = new CutterProject { Source = CutterProjectService.Snapshot(path) };
        using var json = JsonDocument.Parse(CutterProjectService.Serialize(project));
        Assert.False(json.RootElement.GetProperty("Source").TryGetProperty("Disc", out _));
    }
}
