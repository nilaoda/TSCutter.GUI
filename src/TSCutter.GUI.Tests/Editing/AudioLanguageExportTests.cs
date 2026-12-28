using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FFmpeg.AutoGen.Abstractions;
using Splat;
using TSCutter.Core.TransportStream.Processing;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.GUI.Controls;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.UI;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Media;
using TSCutter.GUI.ViewModels;
using TSCutter.GUI.ViewModels.Editing;
using TSCutter.GUI.Views.Editing;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>导出时为音轨指定语言：各导出路径写入指定的语言，未指定时输出不变；设置随工程保存，换文件时恢复默认。</summary>
[Collection("Avalonia UI")]
public sealed class AudioLanguageExportTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("tscutter-language-").FullName;

    public void Dispose() => Directory.Delete(_directory, true);

    private static string Fixture(string name) => Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name);

    private string Output(string name) => Path.Combine(_directory, name);

    [Theory]
    // 没有语言描述符时在末尾添加。
    [InlineData("0504 41432D33", "0504 41432D33 0A04 79756500")]
    // 替换语言，保留音频类型；双语言只留指定的一个。
    [InlineData("0A04 63686903 6A0100", "0A04 79756503 6A0100")]
    [InlineData("0A08 63686900 656E6700", "0A04 79756500")]
    // 补充音频描述符中的语言一并改写，没有语言时不动。
    [InlineData("7F05 06016368 69", "7F05 06017975 65 0A04 79756500")]
    [InlineData("7F02 0600", "7F02 0600 0A04 79756500")]
    // 末尾不完整的数据留在最后。
    [InlineData("0A04 63686900 05FF41", "0A04 79756500 05FF41")]
    // DVB 字幕与图文电视改写每一页的语言，保留类型与页号，不另加语言描述符。
    [InlineData("5201 01 5910 656E6710 00010001 656E6720 00020002", "5201 01 5910 79756510 00010001 79756520 00020002")]
    [InlineData("560A 656E670900 656E671088", "560A 7975650900 7975651088")]
    public void DescriptorsKeepEverythingButTheLanguage(string before, string expected) =>
        Assert.Equal(expected.Replace(" ", ""),
            Convert.ToHexString(TsTrackLanguageDescriptor.Set(Convert.FromHexString(before.Replace(" ", "")), "yue")));

    /// <summary>字幕轨按页包含多种语言时不能改成一种；各页语言相同，或没有语言时可以。</summary>
    [Theory]
    [InlineData("5910 656E6710 00010001 66726510 00020002", "eng,fre", false)]
    [InlineData("560A 656E670900 6672651088", "eng,fre", false)]
    [InlineData("5201 01 560A 656E670900 656E671088", "eng,eng", true)]
    [InlineData("5908 656E6710 00010001", "eng", true)]
    [InlineData("", "", true)]
    public void SubtitlesWithSeveralLanguagesAreLeftAlone(string descriptors, string language, bool settable)
    {
        Assert.Equal(!settable, TsTrackLanguageDescriptor.HasSeveralLanguages(Convert.FromHexString(descriptors.Replace(" ", ""))));
        Assert.Equal(settable, new RemuxExportTrack(1, "", AVMediaType.AVMEDIA_TYPE_SUBTITLE, language, "", 0).CanSetLanguage);
        Assert.False(new RemuxExportTrack(1, "", AVMediaType.AVMEDIA_TYPE_VIDEO, language, "", 0).CanSetLanguage);
    }

    /// <summary>
    /// TS 来源的每条导出路径都写入指定的语言。写出 TS 时只有节目表与未指定语言的输出不同；导出记录标明改动，不再称为字节复制。
    /// </summary>
    [NativeMediaFact("frameaccurate")]
    public async Task EveryTransportRouteWritesTheLanguage()
    {
        var source = Fixture("h264.ts");
        int videoIndex, audioIndex, audioPid;
        long startPts, endPts;
        using (var input = Open(source))
        {
            videoIndex = input.GetVideoStream().Index;
            var audio = input.Streams.First(stream => stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO);
            (audioIndex, audioPid) = (audio.Index, audio.Id);
            var pts = input.ReadPackets().Where(packet => packet.StreamIndex == videoIndex).Select(packet => packet.Pts).Order().ToList();
            (startPts, endPts) = (pts[pts.Count / 4 + 3], pts[pts.Count * 3 / 4]);
        }
        Assert.Equal("", AudioLanguage(source));
        var length = new FileInfo(source).Length / 188 * 188;
        var half = length / 188 / 2 * 188;

        BatchTask[] Tasks(string prefix, IReadOnlyDictionary<int, string>? languages)
        {
            string Target(string name) => Output($"{prefix}-{name}");
            var settings = new FrameAccurateExportSettings
            {
                Container = "ts", VideoIndex = videoIndex, StreamIndices = [videoIndex, audioIndex]
            };
            BatchMerge Merge(string name) => new(new TsClipMergeRequest
            {
                SourcePath = source, OutputPath = Target(name), Ranges = [new(0, half, 0, 1), new(half, length, 1, 2)]
            }, null, null, null, "");
            return
            [
                new(source, Target("copy.ts"), 0, length) { AudioLanguages = languages },
                new(source, Target("program.ts"), 0, length, ProgramId: 1) { AudioLanguages = languages },
                new(source, Target("merged.ts"), 0, length) { Merge = Merge("merged.ts"), AudioLanguages = languages },
                new(source, Target("smart.ts"), 0, -1, FrameAccurate: settings, StartPts: startPts, EndPts: endPts)
                    { AudioLanguages = languages },
                new(source, Target("copy.mp4"), 0, length) { RemuxContainer = "mp4", AudioLanguages = languages },
                new(source, Target("smart.mkv"), 0, -1, FrameAccurate: settings, StartPts: startPts, EndPts: endPts)
                    { RemuxContainer = "mkv", AudioLanguages = languages }
            ];
        }

        var plain = Tasks("plain", null);
        var changed = Tasks("yue", new Dictionary<int, string> { [audioPid] = "yue" });
        List<ExportTaskOutcome> outcomes = [];
        var registry = new ExportRecordRegistry();
        await RunAsync(async _ =>
        {
            Locator.CurrentMutable.RegisterConstant(registry);
            var output = new OutputWindowViewModel();
            output.SetBatchTasks([.. plain, .. changed]);
            output.ConfirmProgramTableWarningAsync = (_, _) => Task.FromResult(ProgramTablesChoice.Keep);
            await output.OutputCommand.ExecuteAsync(null);
            Assert.Null(output.Exception);
            Assert.Equal(plain.Length + changed.Length, output.CompletedTaskIndices.Count);
            outcomes = output.Outcomes;
        });

        for (var index = 0; index < plain.Length; index++)
        {
            var (before, after) = (plain[index].DestinationPath, changed[index].DestinationPath);
            // 来源没有语言，封装器写成“未指定”。
            Assert.Contains(AudioLanguage(before), new[] { "", "und" });
            Assert.Equal("yue", AudioLanguage(after));
            Assert.Equal((false, true), (Outcome(before).Modifiers.HasFlag(ExportModifiers.AudioLanguageSet),
                Outcome(after).Modifiers.HasFlag(ExportModifiers.AudioLanguageSet)));
            Assert.Equal(TsExportCheckState.Completed, registry.Find(Outcome(after).RecordId!.Value)!.CheckState);
            if (Path.GetExtension(after) == ".ts")
            {
                Assert.Equal(TrackPackets(before), TrackPackets(after));
                Assert.Equal(new FileInfo(before).Length, new FileInfo(after).Length);
            }
        }
        Assert.Equal(File.ReadAllBytes(source).AsSpan(0, (int)length).ToArray(), File.ReadAllBytes(plain[0].DestinationPath));
        Assert.Equal((ExportKind.TsCopy, ExportKind.TsPacket),
            (Outcome(plain[0].DestinationPath).Kind, Outcome(changed[0].DestinationPath).Kind));

        ExportTaskOutcome Outcome(string path) => outcomes.Single(outcome => outcome.OutputPath == path);
    }

    /// <summary>MP4、MKV 来源在封装设置中指定语言，关键帧剪辑与智能剪辑、输出各种封装时都写入。</summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.mp4", "mp4")]
    [InlineData("h264.mp4", "mov")]
    [InlineData("h264.mp4", "ts")]
    [InlineData("h264.mkv", "mkv")]
    [InlineData("h264.mkv", "mp4")]
    public async Task OtherSourcesWriteTheLanguage(string fixture, string container)
    {
        var source = Fixture(fixture);
        RemuxExportSettings settings;
        FrameAccurateExportSettings smart;
        long startPts, endPts;
        using (var input = Open(source))
        {
            var video = input.GetVideoStream();
            settings = new RemuxExportSettings
            {
                Container = container, ReferenceVideoIndex = video.Index,
                StreamIndices = RemuxExportService.DescribeTracks(input)
                    .Where(track => track.CopyContainers!.Contains(container)).Select(track => track.Index).ToList()
            };
            settings.AudioLanguages = new Dictionary<int, string>
            {
                [input.Streams.First(stream => stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO).Index] = "yue"
            };
            smart = ClipExportSettings.CreateFrameAccurate(input, video.Index, settings, container);
            var pts = input.ReadPackets().Where(packet => packet.StreamIndex == video.Index).Select(packet => packet.Pts).Order().ToList();
            (startPts, endPts) = (pts[0], pts[pts.Count / 2]);
        }
        Assert.Equal(settings.AudioLanguages, smart.AudioLanguages);
        Assert.Equal(settings.AudioLanguages, smart.Snapshot().AudioLanguages);
        var jobs = new[]
        {
            ClipExportJob.Create(new RemuxExportRequest(Output("keyframe." + container),
                [new RemuxExportSegment(source, 0.03, 3.03, settings.Snapshot())]), new ClipExportOptions([])),
            ClipExportJob.Create(new FrameAccurateExportRequest(Output("smart." + container),
                [new FrameAccurateExportSegment(source, startPts, endPts, smart)]), new ClipExportOptions([]))
        };
        foreach (var job in jobs)
        {
            var modifiers = await job.ExecuteAsync(new ClipExportProgress(), CancellationToken.None);
            Assert.True(modifiers.HasFlag(ExportModifiers.AudioLanguageSet));
            Assert.Equal("yue", AudioLanguage(job.OutputPath));
        }
    }

    /// <summary>MOV 中没有 Macintosh 编号的语言写成三字母代码：各音轨互不影响，再次导出时也保留。</summary>
    [NativeMediaFact("remux")]
    public async Task MovKeepsLanguagesWithoutMacintoshCodes()
    {
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "multi.mkv");
        var first = await ExportAsync(source, "first.mov", new Dictionary<int, string> { [2] = "yue" });
        Assert.Equal(["eng", "yue"], Languages(first));
        var second = await ExportAsync(first, "second.mov", null);
        Assert.Equal(["eng", "yue"], Languages(second));

        async Task<string> ExportAsync(string input, string name, Dictionary<int, string>? languages)
        {
            RemuxExportSettings settings;
            using (var opened = Open(input))
                settings = new RemuxExportSettings
                {
                    Container = "mov", ReferenceVideoIndex = opened.GetVideoStream().Index, AudioLanguages = languages,
                    StreamIndices = opened.Streams.Where(stream => stream.Codecpar!.CodecType is AVMediaType.AVMEDIA_TYPE_VIDEO
                        or AVMediaType.AVMEDIA_TYPE_AUDIO).Select(stream => stream.Index).ToList()
                };
            await new RemuxExportService().ExportAsync(new RemuxExportRequest(Output(name), [new RemuxExportSegment(input, 0, null, settings)]));
            return Output(name);
        }

        static string[] Languages(string path)
        {
            using var input = Open(path);
            return input.Streams.Where(stream => stream.Codecpar!.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO)
                .Select(stream => stream.Metadata.TryGetValue("language", out var language) ? language : "").ToArray();
        }
    }

    /// <summary>由新音轨取代的来源不再指定语言：新音轨可能沿用它的 PID，语言以重建设置为准。</summary>
    [Fact]
    public void ReplacedSourcesKeepTheRebuiltLanguage()
    {
        var merge = new ChannelMergeSettings
        {
            Merge = true, Sources = [new() { Pid = 0x101 }, new() { Pid = 0x102 }, new() { Pid = 0x103 }], Outputs = [new AudioOutput { Enabled = true }]
        };
        var plan = AudioRebuildPlan.Create([], [merge]);
        Assert.NotNull(plan);
        var request = new TsClipMergeRequest { SourcePath = "in.ts", OutputPath = "out.ts", Ranges = [new(0, 188, 0, 1)] };
        ClipExportOptions Options(params int[] pids) => new([])
        {
            AudioRebuild = plan, AudioLanguages = pids.ToDictionary(pid => pid, _ => "yue")
        };
        Assert.Contains(0x101, plan.ReplacedPids);
        Assert.Equal([0x110], ClipExportPlanner.Plan(request, Options(0x101, 0x110)).AudioLanguages!.Keys);
        Assert.Null(ClipExportPlanner.Plan(request, Options(0x101)).AudioLanguages);
    }

    /// <summary>输出 VOB 时不标记已设语言，保留的选择不算写入；没有输出的音轨也不算。</summary>
    [Theory]
    [InlineData("vob", 1, false)]
    [InlineData("mkv", 1, true)]
    [InlineData("mkv", 2, false)]
    public void TheRecordMarksWrittenLanguagesOnly(string container, int track, bool marked)
    {
        var languages = new Dictionary<int, string> { [track] = "yue" };
        var expected = marked ? ExportModifiers.AudioLanguageSet : ExportModifiers.None;
        var remux = new RemuxExportSettings { Container = container, StreamIndices = [0, 1], AudioLanguages = languages };
        var smart = new FrameAccurateExportSettings { Container = container, StreamIndices = [0, 1], AudioLanguages = languages };
        Assert.Equal(expected, ClipExportPlanner.Plan(new RemuxExportRequest("out",
            [new RemuxExportSegment("in", 0, 1, remux)]), new ClipExportOptions([])).LanguageModifier);
        Assert.Equal(expected, ClipExportPlanner.Plan(new FrameAccurateExportRequest("out",
            [new FrameAccurateExportSegment("in", 0, 1, smart)]), new ClipExportOptions([])).LanguageModifier);
    }

    /// <summary>主窗口：语言随工程与导出任务保存，未勾选的音轨不带入任务；重新打开同一文件时保留，换文件时恢复默认。</summary>
    [NativeMediaFact("frameaccurate")]
    public async Task TheLanguageFollowsTheFileAndProject()
    {
        var source = Fixture("h264.ts");
        await RunAsync(async configuration =>
        {
            var main = new MainWindowViewModel(null!, configuration) { VideoPath = source };
            var format = main.ExportSettings.Format;
            try
            {
                Assert.True(await (Task<bool>)typeof(MainWindowViewModel).GetMethod("LoadVideoAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, [null])!);
                var audioPid = main.Preview.Video!.TsExportTracks
                    .First(track => track.Track.Type == AVMediaType.AVMEDIA_TYPE_AUDIO).Pid;
                var clip = new PickedClip
                {
                    InFileInfo = new FileInfo(source), StartPosition = 0, EndPosition = 1880, StartTime = 0, EndTime = 1, IsSelected = true
                };
                main.Clips.Add(clip);
                Assert.Null(main.ClipTasks.CreateSeparateTask(clip, "out.ts").AudioLanguages);
                Assert.DoesNotContain("AudioLanguages", CutterProjectService.Serialize(Capture()));

                // 当前文件中没有的 PID 不恢复。
                format.RestoreTracks(null, null, new Dictionary<int, string> { [audioPid] = "yue", [0x1ABC] = "eng" });
                Assert.True(format.HasCustomTs && !format.HasTrackSelection);
                Assert.Contains(string.Format(LocalizationManager.Instance.String_TsTracks_SummaryLanguages, 1), format.TrackSummary);
                Assert.Equal((audioPid, "yue"), Single(main.ClipTasks.CreateSeparateTask(clip, "out.ts").AudioLanguages));
                var restored = CutterProjectService.Deserialize(CutterProjectService.Serialize(Capture()));
                Assert.Equal((audioPid, "yue"), Single(restored.TsAudioLanguages));

                // 不输出的音轨不带入任务，工程中仍保留选择。
                format.RestoreTracks([audioPid], null, restored.TsAudioLanguages);
                Assert.Null(format.AudioLanguages);
                Assert.Equal((audioPid, "yue"), Single(Capture().TsAudioLanguages));

                format.RestoreTracks(null, null, restored.TsAudioLanguages);
                format.ResetTracks();
                Assert.NotNull(format.AudioLanguages);
                main.VideoPath = "another.ts";
                format.ResetTracks();
                Assert.Null(format.AudioLanguages);
            }
            finally
            {
                main.Close();
                await main.Strip.KeyFrames.IdleTask;
                await main.Preview.DisposalTask;
            }

            CutterProject Capture()
            {
                var project = main.Project.Capture(includeNavigation: false);
                CutterProjectService.PopulateSources(project);
                return project;
            }
        });

        static (int, string) Single(IReadOnlyDictionary<int, string>? languages)
        {
            var (pid, language) = Assert.Single(languages!);
            return (pid, language);
        }
    }

    [Theory]
    [InlineData("yue", true)]
    [InlineData("", false)]
    [InlineData("YUE", false)]
    [InlineData("zh", false)]
    [InlineData(null, false)]
    public void OnlyThreeLetterCodesAreValid(string? code, bool valid)
    {
        var languages = new Dictionary<int, string> { [1] = code! };
        Assert.Equal(valid, AudioTrackLanguages.IsValid(languages));
        Assert.Equal(valid, new RemuxExportSettings { Container = "mp4", StreamIndices = [0, 1], AudioLanguages = languages }.IsValid);
        Assert.Equal(valid, new FrameAccurateExportSettings
        {
            Container = "mp4", StreamIndices = [0, 1], AudioLanguages = languages
        }.IsValid);
        Assert.False(AudioTrackLanguages.IsValid(new Dictionary<int, string> { [-1] = "yue" }));
    }

    /// <summary>导出设置窗口：能指定语言的轨道显示语言，默认保持原样；输出 VOB 时不显示，来源中少见的语言也列出。</summary>
    [Fact]
    public Task TheDialogOffersLanguagesWhereTheyCanBeWritten() => RunAsync(_ =>
    {
        var video = new RemuxExportTrackChoice { Index = 0, IsSelected = true, CanChange = false, Description = "video" };
        var first = new RemuxExportTrackChoice { Index = 1, IsSelected = true, Description = "first", AudioStreamIndex = 1 };
        var second = new RemuxExportTrackChoice { Index = 2, IsSelected = false, Description = "second", AudioStreamIndex = 2 };
        first.EnableLanguage(["chi", "qaa"], null);
        second.EnableLanguage(["chi", "qaa"], "jpn");
        var settings = new RemuxExportSettings { Container = "vob", Disc = new DiscInput(DiscKind.Dvd, "disc", 1, 1, TimeSpan.FromMinutes(1), []) };
        var dialog = new RemuxExportOptionsViewModel();
        dialog.Initialize(settings, [video, first, second], "vob", matchesFile: true);
        var view = new RemuxExportOptionsView { DataContext = dialog };
        view.Show();
        try
        {
            LanguagePicker[] Selectors()
            {
                Dispatcher.UIThread.RunJobs();
                return view.GetVisualDescendants().OfType<LanguagePicker>().Where(picker => picker.IsEffectivelyVisible).ToArray();
            }
            Assert.Empty(Selectors());
            dialog.Container = "mkv";
            var selectors = Selectors();
            Assert.Equal([first, second], selectors.Select(box => box.DataContext));
            Assert.Equal([true, false], selectors.Select(box => box.IsEffectivelyEnabled));
            Assert.Equal(["", "jpn"], selectors.Select(picker => picker.Language));
            Assert.All(selectors, picker => Assert.Equal(LocalizationManager.Instance.String_RemuxExport_LanguageKeep, picker.EmptyText));
            // 语言框与上方的封装框左右对齐，轨道多到出现滚动条时也一样。
            void AssertAligned()
            {
                view.UpdateLayout();
                var container = view.GetVisualDescendants().OfType<ComboBox>().First();
                foreach (var picker in Selectors())
                    Assert.Equal((container.TranslatePoint(default, view)!.Value.X, container.Bounds.Width),
                        (picker.TranslatePoint(default, view)!.Value.X, picker.Bounds.Width));
            }
            AssertAligned();
            for (var index = 3; index < 14; index++)
            {
                var more = new RemuxExportTrackChoice { Index = index, IsSelected = true, Description = "more", AudioStreamIndex = index };
                more.EnableLanguage([], null);
                dialog.Tracks.Add(more);
            }
            AssertAligned();
            second.Language = "";
            Assert.Null(dialog.Apply(settings).AudioLanguages);
            selectors[0].Language = "yue";
            Assert.Equal(new Dictionary<int, string> { [1] = "yue" }, dialog.Apply(settings).AudioLanguages);
        }
        finally
        {
            view.Close();
        }
        // 窗口关闭后仍保留选择。
        Assert.Equal("yue", first.Language);
        // 蓝光字幕写成 M2TS 时不带语言，不提供选择，也不带入设置；改回 MKV 时恢复。
        var subtitle = new RemuxExportTrackChoice { Index = 1, IsSelected = true, IsDiscSubtitle = true };
        subtitle.EnableLanguage([], "yue");
        var discDialog = new RemuxExportOptionsViewModel();
        discDialog.Initialize(settings, [subtitle], "m2ts", matchesFile: true);
        discDialog.Container = "m2ts";
        Assert.False(subtitle.CanSetLanguage);
        Assert.Null(discDialog.Apply(settings).AudioLanguages);
        discDialog.Container = "mkv";
        Assert.True(subtitle.CanSetLanguage);
        Assert.Equal(new Dictionary<int, string> { [1] = "yue" }, discDialog.Apply(settings).AudioLanguages);
        return Task.CompletedTask;
    });

    private static FormatContext Open(string path)
    {
        var input = InterruptibleInputFormatContext.Open(path, static () => false);
        input.LoadStreamInfo();
        return input;
    }

    private static string AudioLanguage(string path)
    {
        using var input = Open(path);
        return input.Streams.First(stream => stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO)
            .Metadata.TryGetValue("language", out var language) ? language : "";
    }

    /// <summary>各轨道的包，按文件中的顺序连成一串；不含节目表等其他包。</summary>
    private static byte[] TrackPackets(string path)
    {
        HashSet<int> pids;
        using (var input = Open(path))
            pids = input.Streams.Select(stream => stream.Id).ToHashSet();
        var data = File.ReadAllBytes(path);
        return Enumerable.Range(0, data.Length / 188).Select(index => index * 188)
            .Where(offset => pids.Contains((data[offset + 1] & 0x1F) << 8 | data[offset + 2]))
            .SelectMany(offset => data[offset..(offset + 188)]).ToArray();
    }

    private static async Task RunAsync(Func<RemoveModeWorkflowTests.MemoryConfiguration, Task> action)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            locale.SwitchLanguage("zh-CN");
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            var configuration = new RemoveModeWorkflowTests.MemoryConfiguration();
            Locator.CurrentMutable.RegisterConstant<IConfigurationService>(configuration);
            await action(configuration);
            return true;
        }, CancellationToken.None);
    }
}
