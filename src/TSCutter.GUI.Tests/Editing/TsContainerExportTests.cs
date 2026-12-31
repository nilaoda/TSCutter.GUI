using System.Collections.Concurrent;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FFmpeg.AutoGen.Abstractions;
using Splat;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.UI;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels;
using TSCutter.GUI.ViewModels.Editing;
using TSCutter.GUI.Views.Editing;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>TS 来源在导出设置中换成 MP4 或 MKV：导出结果、检测与记录、轨道的自动排除、工程的保存与恢复。</summary>
[Collection("Avalonia UI")]
public sealed class TsContainerExportTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    /// <summary>
    /// 关键帧、节目、合并、智能剪辑与排除音轨的导出换封装后，画面与同样设置写出的 TS 相同；检测发现的错误数也相同，
    /// 记录标明检测的是封装前的数据。整个过程不产生中间 TS 文件，结束后只留下输出文件。
    /// </summary>
    [NativeMediaFact("frameaccurate")]
    public async Task RemuxedExportsMatchTheTransportStreamAndLeaveNoIntermediateFile()
    {
        var directory = Directory.CreateTempSubdirectory("tscutter-ts-container-").FullName;
        try
        {
            var source = Path.Combine(directory, "source.ts");
            File.Copy(Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.ts"), source);
            int videoIndex, audioPid;
            long startPts, endPts;
            using (var input = InterruptibleInputFormatContext.Open(source, static () => false))
            {
                input.LoadStreamInfo();
                videoIndex = input.GetVideoStream().Index;
                audioPid = input.Streams.First(stream => stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO).Id;
                var pts = input.ReadPackets().Where(packet => packet.StreamIndex == videoIndex).Select(packet => packet.Pts).Order().ToList();
                (startPts, endPts) = (pts[pts.Count / 4 + 3], pts[pts.Count * 3 / 4]);
            }
            var length = MarkTransportErrors(source, audioPid, 5);
            var half = length / 188 / 2 * 188;

            BatchTask[] Tasks(string prefix, Func<string, string?> container)
            {
                string Target(string name) => Path.Combine(directory, $"{prefix}-{name}.{container(name) ?? "ts"}");
                BatchTask Task(string name, int? program = null, IReadOnlyList<int>? excluded = null) =>
                    new(source, Target(name), 0, length, program, ExcludedPids: excluded) { RemuxContainer = container(name) };
                var settings = new FrameAccurateExportSettings { Container = "ts", VideoIndex = videoIndex, StreamIndices = [videoIndex] };
                var merged = new TsClipMergeRequest
                {
                    SourcePath = source, OutputPath = Target("merged"), Ranges = [new(0, half, 0, 1), new(half, length, 1, 2)]
                };
                return
                [
                    Task("copy"), Task("program", program: 1), Task("excluded", excluded: [audioPid]),
                    new(source, Target("smart"), 0, -1, FrameAccurate: settings, StartPts: startPts, EndPts: endPts)
                        { RemuxContainer = container("smart") },
                    new(source, Target("merged"), 0, length)
                        { Merge = new BatchMerge(merged, null, null, null, ""), RemuxContainer = container("merged") }
                ];
            }

            var plain = Tasks("ts", _ => null);
            var remuxed = Tasks("remuxed", name => name is "program" or "merged" ? "mkv" : "mp4");
            var created = new ConcurrentBag<string>();
            var registry = new ExportRecordRegistry();
            List<ExportTaskOutcome> outcomes = [];
            await RunAsync(new RemoveModeWorkflowTests.MemoryConfiguration(), async unused =>
            {
                Locator.CurrentMutable.RegisterConstant(registry);
                async Task ExportAsync(BatchTask[] tasks)
                {
                    var output = new OutputWindowViewModel();
                    output.SetBatchTasks([.. tasks]);
                    output.ConfirmProgramTableWarningAsync = (_, _) => Task.FromResult(ProgramTablesChoice.Keep);
                    await output.OutputCommand.ExecuteAsync(null);
                    Assert.Null(output.Exception);
                    Assert.Equal(tasks.Length, output.CompletedTaskIndices.Count);
                    outcomes.AddRange(output.Outcomes);
                }
                await ExportAsync(plain);
                // macOS 的目录监视可能在开始后补送之前已存在文件的创建事件，只记录监视开始后新出现的路径。
                var existingBeforeWatcher = Directory.EnumerateFileSystemEntries(directory).ToHashSet(StringComparer.Ordinal);
                using var watcher = new FileSystemWatcher(directory) { IncludeSubdirectories = true };
                watcher.Created += (_, args) =>
                {
                    if (!existingBeforeWatcher.Contains(args.FullPath))
                        created.Add(args.FullPath);
                };
                watcher.EnableRaisingEvents = true;
                await ExportAsync(remuxed);
                // 目录变化异步通知：放一个标记文件，收到它时之前的通知都已送达。
                var marker = Path.Combine(directory, "marker");
                await File.WriteAllTextAsync(marker, "");
                for (var attempt = 0; attempt < 100 && !created.Contains(marker); attempt++)
                    await Task.Delay(50);
                Assert.Contains(marker, created);
                File.Delete(marker);
                foreach (var record in registry.Records.Where(record => record.CheckedBeforeRemux))
                {
                    ExportRecordView.BuildCheckStatus(record, LocalizationManager.Instance, out var detail, out var canView);
                    Assert.False(canView);
                    Assert.Contains(LocalizationManager.Instance.String_Export_Check_BeforeRemux, detail);
                }
            });

            Assert.DoesNotContain(created, path => path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(plain.Concat(remuxed).Select(task => task.DestinationPath).Append(source).Order(StringComparer.Ordinal),
                Directory.EnumerateFileSystemEntries(directory).Order(StringComparer.Ordinal));
            for (var index = 0; index < plain.Length; index++)
            {
                var (before, after) = (plain[index].DestinationPath, remuxed[index].DestinationPath);
                Assert.Equal(FrameAccurateExportTests.DecodeNumbers(before), FrameAccurateExportTests.DecodeNumbers(after));
                var (reference, record) = (Record(before), Record(after));
                Assert.True(record.CheckApplicable && record.CheckedBeforeRemux);
                Assert.False(reference.CheckedBeforeRemux);
                Assert.Equal(TsExportCheckState.Completed, record.CheckState);
                Assert.Equal((reference.ErrorCount, reference.WarningCount), (record.ErrorCount, record.WarningCount));
            }
            Assert.True(Record(remuxed[0].DestinationPath).ErrorCount >= 5);
            Assert.Equal([ExportKind.Mp4Remux, ExportKind.MkvRemux, ExportKind.Mp4Remux, ExportKind.FrameAccurate, ExportKind.MkvRemux],
                remuxed.Select(task => Record(task.DestinationPath).Kind));
            Assert.Equal(ExportModifiers.ProgramOnly, Record(remuxed[1].DestinationPath).Modifiers);
            Assert.Equal(ExportModifiers.TracksSelected, Record(remuxed[2].DestinationPath).Modifiers);
            using var excludedOutput = InterruptibleInputFormatContext.Open(remuxed[2].DestinationPath, static () => false);
            excludedOutput.LoadStreamInfo();
            Assert.DoesNotContain(excludedOutput.Streams, stream => stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO);

            ExportRecord Record(string path) =>
                registry.Find(outcomes.Single(outcome => outcome.OutputPath == path).RecordId!.Value)!;
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// 剪辑范围内没有节目表时，先补上切点附近找到的节目表再封装：只靠内容猜测轨道会漏掉出现较晚的字幕，也得不到只写在节目表里的字幕页号。
    /// 桌面端的任务与命令行先剪辑再封装的任务结果相同，都不需要确认。
    /// </summary>
    [NativeMediaFact("subtitles")]
    public async Task TracksAreKeptWhenTheCutHasNoProgramTables()
    {
        var directory = Directory.CreateTempSubdirectory("tscutter-ts-container-tables-").FullName;
        try
        {
            var source = Path.Combine(directory, "source.ts");
            var original = Path.Combine(NativeTestEnvironment.FixtureDirectory("subtitles"), "bitmap.ts");
            var expected = SubtitlePages(original);
            Assert.NotEmpty(expected);
            var data = File.ReadAllBytes(original);
            int Pid(int offset) => (data[offset + 1] & 0x1F) << 8 | data[offset + 2];
            var offsets = Enumerable.Range(0, data.Length / 188).Select(index => index * 188).ToArray();
            var pat = offsets.First(offset => Pid(offset) == 0);
            var pmtPid = (data[pat + 15] & 0x1F) << 8 | data[pat + 16];
            var start = offsets.First(offset => Pid(offset) == pmtPid) + 188;
            foreach (var offset in offsets.Where(offset => offset >= start && (Pid(offset) == 0 || Pid(offset) == pmtPid)))
                (data[offset + 1], data[offset + 2]) = (0x1F, 0xFF);
            File.WriteAllBytes(source, data);

            var desktop = Path.Combine(directory, "desktop.mkv");
            await RunAsync(new RemoveModeWorkflowTests.MemoryConfiguration(), async _ =>
            {
                Locator.CurrentMutable.RegisterConstant(new ExportRecordRegistry());
                var output = new OutputWindowViewModel();
                output.SetBatchTasks([new(source, desktop, start, data.Length) { RemuxContainer = "mkv" }]);
                output.ConfirmProgramTableWarningAsync = (_, _) => throw new InvalidOperationException("No choice is needed.");
                await output.OutputCommand.ExecuteAsync(null);
                Assert.Null(output.Exception);
                Assert.Single(output.CompletedTaskIndices);
            });
            var command = Path.Combine(directory, "command.mkv");
            await ClipExportTask.TsSingle("command", source, ClipExportTask.TemporaryCutPath(command, "ts"), start, data.Length,
                    null, 0, null, null, null).ThenRemux(command, "mkv")
                .Run(new AudioRebuildSideFiles(command), null, CancellationToken.None);

            Assert.Equal(expected, SubtitlePages(desktop));
            Assert.Equal(expected, SubtitlePages(command));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        static unsafe byte[] SubtitlePages(string path)
        {
            using var input = InterruptibleInputFormatContext.Open(path, static () => false);
            input.LoadStreamInfo();
            var subtitle = input.Streams.Single(stream => stream.Codecpar?.CodecId == AVCodecID.AV_CODEC_ID_DVB_SUBTITLE);
            AVStream* raw = subtitle;
            return new ReadOnlySpan<byte>(raw->codecpar->extradata, raw->codecpar->extradata_size).ToArray();
        }
    }

    /// <summary>
    /// 主窗口：换封装后文件名、大小、摘要与任务随之改变，MP4 无法保留的 DVB 字幕自动排除而不算用户的选择；
    /// 工程以版本 8 保存并恢复，换一个文件时恢复为来源格式。
    /// </summary>
    [NativeMediaFact("subtitles")]
    public async Task TheContainerFollowsTheFileAndProject()
    {
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("subtitles"), "bitmap.ts");
        await RunAsync(new RemoveModeWorkflowTests.MemoryConfiguration(), async configuration =>
        {
            var main = new MainWindowViewModel(null!, configuration) { VideoPath = source };
            var format = main.ExportSettings.Format;
            object? Call(string name, params object?[] arguments) =>
                typeof(MainWindowViewModel).GetMethod(name, Private)!.Invoke(main, arguments);
            try
            {
                Assert.True(await (Task<bool>)Call("LoadVideoAsync", [null])!);
                Assert.True(format.IsTsTrackExport);
                var clip = new PickedClip
                {
                    InFileInfo = new FileInfo(source), StartPosition = 0, EndPosition = 1880, StartTime = 0, EndTime = 1, IsSelected = true
                };
                main.Clips.Add(clip);
                Assert.Equal("ts", format.Extension);
                Assert.False(format.HasCustomTs);
                Assert.True(main.Project.Capture(includeNavigation: false).Version < 8);

                format.RestoreTracks(null, "mp4");
                Assert.Equal("mp4", format.Extension);
                Assert.Equal([0x101], format.ExcludedPids);
                Assert.Null(format.UncheckedPids);
                Assert.True(format.HasCustomTs);
                Assert.True(clip.SizeIsUpperBound);
                Assert.Equal(string.Format(LocalizationManager.Instance.String_TsTracks_SummaryRemux, "MP4", 1, 2), format.TrackSummary);
                // 切换语言后，界面重新读取摘要。
                var summaries = new List<string>();
                format.PropertyChanged += (_, change) =>
                {
                    if (change.PropertyName == nameof(format.TrackSummary))
                        summaries.Add(format.TrackSummary);
                };
                foreach (var language in new[] { "en-US", "zh-CN" })
                {
                    Locator.Current.GetService<ILocalizationService>()!.SwitchLanguage(language);
                    Assert.Equal(string.Format(LocalizationManager.Instance.String_TsTracks_SummaryRemux, "MP4", 1, 2), summaries.LastOrDefault());
                }
                Assert.Equal(2, summaries.Distinct().Count());
                var task = main.ClipTasks.CreateSeparateTask(clip, "out.mp4");
                Assert.Equal(("mp4", 0x101), (task.RemuxContainer, Assert.Single(task.ExcludedPids!)));

                main.ExportQueue.Items.Add(new ExportQueueItem
                {
                    SourceFilePath = source, OutputFilePath = Path.Combine(Path.GetTempPath(), "queued.mkv"), EndPosition = 1880,
                    EndTimeSeconds = 1, TsExportContainer = "mkv"
                });
                Assert.True(main.ExportQueue.Items[0].SizeIsUpperBound);
                var project = main.Project.Capture(includeNavigation: false);
                Assert.Equal((8, "mp4", "mkv"), (project.Version, project.TsExportContainer, project.Queue[0].TsExportContainer));
                Assert.Null(project.ExcludedTsPids);
                CutterProjectService.PopulateSources(project);
                var restored = CutterProjectService.Deserialize(CutterProjectService.Serialize(project));
                Assert.Equal(("mp4", "mkv"), (restored.TsExportContainer, restored.Queue[0].TsExportContainer));

                // MKV 能保留 DVB 字幕。
                format.RestoreTracks(null, "mkv");
                Assert.Null(format.ExcludedPids);
                Assert.Equal("mkv", format.Extension);

                // 重新打开同一文件时保留，换成另一个文件时恢复为来源格式。
                format.ResetTracks();
                Assert.Equal("mkv", format.Extension);
                main.VideoPath = "another.ts";
                format.ResetTracks();
                Assert.Equal("ts", format.Extension);
            }
            finally
            {
                main.Close();
                await main.Strip.KeyFrames.IdleTask;
                await main.Preview.DisposalTask;
            }
        });
    }

    /// <summary>导出设置窗口：换封装后显示异常标记不再保留的说明，不能保留的轨道取消并禁用，换回后恢复用户原来的勾选。</summary>
    [Fact]
    public Task TheDialogMarksTracksTheContainerCannotHold() => RunAsync(new RemoveModeWorkflowTests.MemoryConfiguration(), _ =>
    {
        RemuxExportTrackChoice Track(int pid, bool selected, params string[] containers) => new()
        {
            Index = pid, IsSelected = selected, Description = $"0x{pid:X4}", CopyContainers = containers
        };
        var video = new RemuxExportTrackChoice { Index = 0x100, IsSelected = true, CanChange = false, Description = "video" };
        var subtitle = Track(0x101, true, "mkv");
        var unchecked_ = Track(0x102, false, "mkv");
        var audio = Track(0x103, true, "mp4", "mkv");
        var dialog = new RemuxExportOptionsViewModel();
        dialog.InitializeTs("ts", [video, subtitle, unchecked_, audio], false, "", ["mp4", "mkv"]);
        Assert.Equal(["ts", "mp4", "mkv"], dialog.Containers);
        Assert.True(dialog is { IsTsOutput: true, IsTsRemux: false, TsExportContainer: null, ShowsProcessingAvailableHint: true });

        var view = new RemuxExportOptionsView { DataContext = dialog };
        view.Show();
        try
        {
            dialog.Container = "mp4";
            Assert.True(dialog is { IsTsOutput: false, IsTsRemux: true, TsExportContainer: "mp4", ShowsProcessingAvailableHint: false });
            Assert.True(subtitle is { CanSelect: false, IsSelected: false, IsUnsupported: true, IsWanted: true });
            Assert.True(unchecked_ is { CanSelect: false, IsSelected: false, IsWanted: false });
            Assert.True(audio is { CanSelect: true, IsSelected: true } && video.IsSelected);

            // 底部左侧直接显示不再保留错误标记的警告，悬停时有完整说明。
            Dispatcher.UIThread.RunJobs();
            var warning = view.GetVisualDescendants().OfType<TextBlock>().Single(block => block.IsEffectivelyVisible &&
                block.Text == LocalizationManager.Instance.String_TsTracks_RemuxWarning);
            Assert.Contains("TEI", warning.Text);
            ToolTip.SetIsOpen(warning, true);
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(Assert.IsType<StackPanel>(ToolTip.GetTip(warning)).Children.OfType<TextBlock>(),
                block => block.Text == LocalizationManager.Instance.String_TsTracks_RemuxWarningTip);
            ToolTip.SetIsOpen(warning, false);

            dialog.Container = "mkv";
            Assert.True(subtitle is { CanSelect: true, IsSelected: true, IsUnsupported: false });
            Assert.False(unchecked_.IsSelected);
            dialog.Container = "mp4";
            dialog.Container = "ts";
            Assert.True(subtitle.IsSelected && dialog.IsTsOutput);

            // 静音检测在轨道因封装未输出时取消它，换回后保持取消。
            dialog.Container = "mp4";
            subtitle.Deselect();
            dialog.Container = "ts";
            Assert.False(subtitle.IsSelected || subtitle.IsWanted);
        }
        finally
        {
            view.Close();
        }

        // 重新打开时按已保存的封装显示；MP4、MKV 来源使用同一规则。
        var reopened = new RemuxExportOptionsViewModel();
        var again = Track(0x101, true, "mkv");
        reopened.InitializeTs("m2ts", [again], false, "", ["mp4", "mkv"], "mp4");
        Assert.True(reopened.TsExportContainer == "mp4" && again.IsUnsupported);
        var remux = new RemuxExportOptionsViewModel();
        var attachment = Track(3, true, "mkv");
        remux.Initialize(new RemuxExportSettings { Container = "mkv" }, [attachment], "mkv", matchesFile: true);
        Assert.True(attachment.IsSelected);
        remux.Container = "mp4";
        Assert.Empty(remux.Apply(new RemuxExportSettings()).StreamIndices);
        return Task.CompletedTask;
    });

    /// <summary>格式列表：来源默认的格式在前，其余依次为 MP4、MKV、TS，光盘标题没有 TS；只有所选格式就是源文件格式时才标为与源文件相同。</summary>
    [Theory]
    [InlineData("mp4", true, null, "mp4,mkv,ts")]
    [InlineData("mkv", true, null, "mkv,mp4,ts")]
    [InlineData("mp4", false, null, "mp4,mkv,ts")]
    [InlineData("mkv", false, null, "mkv,mp4,ts")]
    [InlineData("mov", true, null, "mov,mp4,mkv,ts")]
    [InlineData("m4v", true, null, "m4v,mp4,mkv,ts")]
    [InlineData("webm", true, null, "webm,mp4,mkv,ts")]
    [InlineData("vob", true, DiscKind.Dvd, "vob,mp4,mkv")]
    [InlineData("m2ts", true, DiscKind.BluRay, "m2ts,mp4,mkv")]
    public void TheSourceFormatComesFirst(string source, bool matchesFile, DiscKind? disc, string expected)
    {
        var dialog = new RemuxExportOptionsViewModel();
        var settings = new RemuxExportSettings
        {
            Container = source,
            Disc = disc is { } kind ? new DiscInput(kind, "disc", 1, 1, TimeSpan.FromMinutes(1), []) : null
        };
        dialog.Initialize(settings, [], source, matchesFile);
        Assert.Equal(expected.Split(','), dialog.Containers);
        Assert.Equal(matchesFile, dialog.IsSourceFormat);
        dialog.Container = dialog.Containers[^1];
        Assert.False(dialog.IsSourceFormat);
    }

    /// <summary>TS 来源的格式列表：来源扩展名是 TP、TRP 时默认保持，并可改为 TS；其他来源不列出它们。</summary>
    [Theory]
    [InlineData("tp", "tp,ts,mp4,mkv")]
    [InlineData("trp", "trp,ts,mp4,mkv")]
    [InlineData("ts", "ts,mp4,mkv")]
    [InlineData("m2ts", "m2ts,mp4,mkv")]
    public void OnlyTpSourcesListTheirExtension(string source, string expected)
    {
        var dialog = new RemuxExportOptionsViewModel();
        dialog.InitializeTs(source, [], false, "", ["mp4", "mkv"]);
        Assert.Equal(expected.Split(','), dialog.Containers);
        Assert.True(dialog is { IsSourceFormat: true, IsTsOutput: true, TsExportContainer: null } && dialog.Container == source);
        if (source is not ("tp" or "trp"))
            return;
        // 改为 TS 只换扩展名，仍是原包导出。
        dialog.Container = "ts";
        Assert.True(dialog is { IsSourceFormat: false, IsTsOutput: true, IsTsRemux: false, TsExportContainer: null });
        dialog.Container = "mkv";
        Assert.True(dialog is { IsTsOutput: false, TsExportContainer: "mkv" });
    }

    /// <summary>给指定 PID 的若干个包加上传输错误标志，返回按整包计的长度。</summary>
    private static long MarkTransportErrors(string path, int pid, int count)
    {
        var data = File.ReadAllBytes(path);
        var packets = Enumerable.Range(0, data.Length / 188).Select(index => index * 188)
            .Where(offset => ((data[offset + 1] & 0x1F) << 8 | data[offset + 2]) == pid && (data[offset + 1] & 0x40) == 0).Skip(20).ToArray();
        for (var index = 0; index < count; index++)
            data[packets[index * (packets.Length / count)] + 1] |= 0x80;
        File.WriteAllBytes(path, data);
        return data.Length / 188 * 188;
    }

    internal static async Task RunAsync(RemoveModeWorkflowTests.MemoryConfiguration configuration,
        Func<RemoveModeWorkflowTests.MemoryConfiguration, Task> action)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            locale.SwitchLanguage("zh-CN");
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            Locator.CurrentMutable.RegisterConstant<IConfigurationService>(configuration);
            await action(configuration);
            return true;
        }, CancellationToken.None);
    }
}
