using System.Reflection;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Input;
using Classic.Avalonia.Theme;
using Classic.CommonControls.Dialogs;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Splat;
using TSCutter.Core.Editing;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Tests.Discs;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.UI;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Files;
using TSCutter.GUI.ViewModels;
using TSCutter.GUI.ViewModels.Editing;
using TSCutter.GUI.ViewModels.Editing.Export;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>导出队列混合单个片段与合并项：加入时保存全部设置，切换视频、保存工程重开后导出，成品与直接导出和命令行一致。</summary>
[Collection("Avalonia UI")]
public sealed class ExportQueueMergeTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts", false, null)]
    [InlineData("h264.ts", true, null)]
    [InlineData("h264.ts", false, "mkv")]
    [InlineData("h264.ts", true, "mp4")]
    [InlineData("h264.m2ts", false, null)]
    [InlineData("h264.m2ts", true, null)]
    [InlineData("h264.mp4", false, null)]
    [InlineData("h264.mp4", true, null)]
    [InlineData("h264.mkv", false, null)]
    [InlineData("h264.mkv", true, null)]
    public Task MixedItemsMatchDirectExports(string name, bool smart, string? container) => RunAsync(async (root, owner, dialogs, configuration) =>
    {
        var source = Path.Combine(root, "source" + Path.GetExtension(name));
        File.Copy(Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name), source);
        var other = Path.Combine(root, "other.mp4");
        File.Copy(Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.mp4"), other);
        var project = Path.Combine(root, "queue.tscut");
        var main = CreateViewModel(dialogs, configuration, root);
        var reopened = CreateViewModel(dialogs, configuration, root);
        try
        {
            await LoadAsync(main, source);
            main.ExportSettings.CutMode.IsFrameAccurateMode = smart;
            if (container is not null)
                main.ExportSettings.Format.RestoreTracks(null, container);
            // 没有声音的素材不能设置音频延迟。
            main.ExportSettings.AudioDelay.Restore(120, enabled: name != "h264.m2ts");
            // 第二、三段重叠，最后一段到文件结尾；第一段不勾选，单独加入队列。
            var shift = smart ? 7 : 0; // 智能剪辑的切点不在关键帧上。
            await MarkAsync(main, source, [(shift, 60 + shift), (90 + shift, 180 + shift), (150 + shift, 210 + shift), (240 + shift, -1)]);
            main.SelectClip(main.Clips[0]);
            main.SelectClip(main.Clips[0], KeyModifiers.Control);
            Assert.Equal([false, true, true, true], main.Clips.Select(clip => clip.IsSelected));
            var extension = "." + main.ExportSettings.Format.Extension;
            string Output(string file) => Path.Combine(root, file + extension);

            dialogs.SavePath = Output("direct-single");
            await main.ClipExport.ExportCurrentCommand.ExecuteAsync(null);
            dialogs.SavePath = Output("direct-merged");
            await main.ClipExport.MergeCommand.ExecuteAsync(null);
            await ConfirmAsync(owner, main.ClipExport.ExportSeparatelyCommand.ExecuteAsync(null));
            var separate = main.Clips.Skip(1).Select(clip => clip.OutputFilePathStr!).ToArray();
            Assert.Equal(3, separate.Distinct().Count());

            dialogs.SavePath = Output("queued-single");
            await main.ExportQueue.AddCommand.ExecuteAsync(null);
            dialogs.SavePath = Output("queued-merged");
            await main.ExportQueue.AddMergedCommand.ExecuteAsync(null);
            var asked = dialogs.SaveDialogCount;
            await main.ExportQueue.AddSeparatelyCommand.ExecuteAsync(null);
            Assert.Equal(asked, dialogs.SaveDialogCount);
            var expected = new[] { Output("direct-single"), Output("direct-merged"), separate[0], separate[1], separate[2] };
            Assert.Equal(5, main.ExportQueue.Count);
            Assert.Equal([null, 3, null, null, null], main.ExportQueue.Items.Select(item => item.Merge?.Ranges.Count));
            Assert.All(main.ExportQueue.Items, item => Assert.False(File.Exists(item.OutputFilePath)));
            var targets = main.ExportQueue.Items.Select(item => item.OutputFilePath).ToArray();
            Assert.Equal(5, targets.Distinct(StringComparer.OrdinalIgnoreCase).Count());

            // 打开另一个视频，修改设置后保存工程：队列各项保留加入时的内容。
            await LoadAsync(main, other);
            main.ExportSettings.AudioDelay.Restore(0, enabled: false);
            main.ExportSettings.CutMode.IsFrameAccurateMode = !smart;
            Assert.Equal(targets, main.ExportQueue.Items.Select(item => item.OutputFilePath));
            main.Project.SetPath(project);
            await main.Project.SaveCommand.ExecuteAsync(null);
            Assert.Equal(10, CutterProjectFile.Load(project).Version);

            await ExportQueueAsync(main);
            Verify();
            foreach (var target in targets) File.Delete(target);

            // 重新打开工程后导出。
            Assert.True(await reopened.Project.OpenCoreAsync(project, null));
            Assert.False(reopened.Project.HasUnsavedChanges);
            Assert.Equal(targets, reopened.ExportQueue.Items.Select(item => item.OutputFilePath));
            Assert.Equal([null, 3, null, null, null], reopened.ExportQueue.Items.Select(item => item.Merge?.Ranges.Count));
            await ExportQueueAsync(reopened);
            Verify();
            foreach (var target in targets) File.Delete(target);

            // 命令行按同一份工程导出。
            var tasks = await ProjectExportPlanner.PlanQueueAsync(CutterProjectFile.Load(project), null, new ProjectExportOptions(), CancellationToken.None);
            var result = await ClipExportRunner.RunAsync(tasks, new ClipExportRunOptions(), CancellationToken.None);
            Assert.True(result.Succeeded == 5, result.PrimaryError?.ToString());
            Verify();

            void Verify()
            {
                foreach (var (direct, target) in expected.Zip(targets))
                    AssertSameContent(direct, target);
            }
        }
        finally
        {
            await RemoteExportWorkflowTests.CloseAsync(main);
            await RemoteExportWorkflowTests.CloseAsync(reopened);
        }
    });

    /// <summary>删除模式只能加入删除后的视频，成品与直接删除范围相同；只剩一段时也是如此。</summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts", false, new[] { 60, 120, 210, 240 })]
    [InlineData("h264.ts", true, new[] { 17, 45, 101, 250 })]
    [InlineData("h264.mp4", false, new[] { 60, 120, 210, -1 })]
    [InlineData("h264.mkv", true, new[] { 0, 45 })]
    public Task RemainingVideoMatchesRemovingTheRangesDirectly(string name, bool smart, int[] marks) => RunAsync(async (root, owner, dialogs, configuration) =>
    {
        var source = Path.Combine(root, "source" + Path.GetExtension(name));
        File.Copy(Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name), source);
        var main = CreateViewModel(dialogs, configuration, root);
        try
        {
            await LoadAsync(main, source);
            main.ExportSettings.CutMode.IsFrameAccurateMode = smart;
            await MarkAsync(main, source, marks.Chunk(2).Select(pair => (pair[0], pair[1])).ToArray());
            main.IsRemoveMode = true;
            await RemoveModeWorkflowTests.Settle();
            Assert.False(main.ExportQueue.AddCommand.CanExecute(null));
            Assert.False(main.ExportQueue.AddSeparatelyCommand.CanExecute(null));
            var extension = Path.GetExtension(name);
            dialogs.SavePath = Path.Combine(root, "direct" + extension);
            await main.ClipExport.RemoveRangesCommand.ExecuteAsync(null);
            dialogs.SavePath = Path.Combine(root, "queued" + extension);
            await main.ExportQueue.AddMergedCommand.ExecuteAsync(null);
            var item = Assert.Single(main.ExportQueue.Items);
            Assert.True(item.Merge!.EndExclusive);
            Assert.Equal("source_cut" + extension, item.GeneratedFileName);

            // 加入后退出删除模式并改动标记，不影响队列中的内容。
            main.IsRemoveMode = false;
            main.Clips.RemoveAt(0);
            var project = Path.Combine(root, "remove.tscut");
            main.Project.SetPath(project);
            await main.Project.SaveCommand.ExecuteAsync(null);
            await ExportQueueAsync(main);
            var direct = Path.Combine(root, "direct" + extension);
            AssertSameContent(direct, dialogs.SavePath);
            File.Delete(dialogs.SavePath);

            var tasks = await ProjectExportPlanner.PlanQueueAsync(CutterProjectFile.Load(project), null, new ProjectExportOptions(), CancellationToken.None);
            var result = await ClipExportRunner.RunAsync(tasks, new ClipExportRunOptions(), CancellationToken.None);
            Assert.True(result.Succeeded == 1, result.PrimaryError?.ToString());
            AssertSameContent(direct, dialogs.SavePath);
        }
        finally { await RemoteExportWorkflowTests.CloseAsync(main); }
    });

    /// <summary>各一个文件不询问保存位置，避开已有文件与队列中还没有写出的目标；合并项的默认名称不与队列重复。</summary>
    [NativeMediaFact("frameaccurate")]
    public Task AddedNamesAvoidExistingFilesAndQueuedTargets() => RunAsync(async (root, owner, dialogs, configuration) =>
    {
        var source = Path.Combine(root, "source.ts");
        File.Copy(Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.ts"), source);
        var main = CreateViewModel(dialogs, configuration, root);
        try
        {
            await LoadAsync(main, source);
            await MarkAsync(main, source, [(0, 60), (120, 180)]);
            main.Clips[0].Name = "Opening";
            main.Clips[0].Notes = "Checked";
            configuration.CurrentConfig.ClipOutputTemplate = "{name}";
            File.WriteAllText(Path.Combine(root, "Opening.ts"), "");
            await main.ExportQueue.AddSeparatelyCommand.ExecuteAsync(null);
            await main.ExportQueue.AddSeparatelyCommand.ExecuteAsync(null);
            Assert.Equal(0, dialogs.SaveDialogCount);
            var names = main.ExportQueue.Items.Select(item => item.OutputFileName).ToArray();
            Assert.Equal(["Opening_2.ts", names[1], "Opening_3.ts", names[3]], names);
            Assert.Equal(4, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.Equal(names, main.ExportQueue.Items.Select(item => item.GeneratedFileName));
            Assert.All(main.ExportQueue.Items, item => Assert.Equal(root, Path.GetDirectoryName(item.OutputFilePath)));
            Assert.Equal(["Checked", "", "Checked", ""], main.ExportQueue.Items.Select(item => item.Notes));

            dialogs.SavePath = Path.Combine(root, "source_merged.ts");
            await main.ExportQueue.AddMergedCommand.ExecuteAsync(null);
            Assert.Equal("source_merged.ts", main.ExportQueue.Items[4].GeneratedFileName);
            Assert.Equal("", main.ExportQueue.Items[4].Notes);
            dialogs.SavePath = Path.Combine(root, "second.ts");
            await main.ExportQueue.AddMergedCommand.ExecuteAsync(null);
            Assert.Equal("source_merged_2.ts", main.ExportQueue.Items[5].GeneratedFileName);

            // 目标是来源文件，或与队列中的目标重复时不加入。
            foreach (var conflict in new[] { source, dialogs.SavePath })
            {
                dialogs.SavePath = conflict;
                var adding = main.ExportQueue.AddMergedCommand.ExecuteAsync(null);
                await RemoveModeWorkflowTests.Settle();
                owner.OwnedWindows.Single(window => window.IsVisible).Close(MessageBoxResult.Yes);
                await adding;
                Assert.Equal(6, main.ExportQueue.Count);
            }

            // 只有单个片段的工程沿用原来的版本，不写合并内容。
            foreach (var item in main.ExportQueue.Items.Where(item => item.Merge is not null).ToArray())
                main.ExportQueue.Remove([item]);
            var project = main.Project.Capture(includeNavigation: false);
            Assert.True(project.Version < 10);
            Assert.All(project.Queue, item => Assert.Null(item.Merge));
        }
        finally { await RemoteExportWorkflowTests.CloseAsync(main); }
    });

    internal static MainWindowViewModel CreateViewModel(RemoteExportWorkflowTests.BatchDialogs manager,
        RemoveModeWorkflowTests.MemoryConfiguration configuration, string root) =>
        new(new DialogService((IDialogManager)(object)manager, viewModelFactory: type => Activator.CreateInstance(type)!), configuration)
        {
            Project = { Recovery = { Store = new ProjectRecoveryStore(Path.Combine(root, "recovery"), AppInstanceIdentity.Current, _ => false) } }
        };

    internal static async Task LoadAsync(MainWindowViewModel main, string path)
    {
        main.VideoPath = path;
        Assert.True(await (Task<bool>)typeof(MainWindowViewModel).GetMethod("LoadVideoAsync", Private)!.Invoke(main, [null])!);
        await RemoveModeWorkflowTests.Settle();
    }

    internal static async Task MarkAsync(MainWindowViewModel main, string source, (int Start, int End)[] marks)
    {
        var frames = FrameAccurateExportTests.DecodeFrames(source);
        foreach (var (start, end) in marks)
        {
            await main.Preview.SeekToKeyFrameAndDrawFrameAsync(frames[start]);
            await RemoveModeWorkflowTests.Settle();
            await main.AddClipCommand.ExecuteAsync(null);
            await main.MarkClipStartShortcutCommand.ExecuteAsync(null);
            await RemoveModeWorkflowTests.Settle();
            if (end < 0) continue;
            await main.Preview.SeekToKeyFrameAndDrawFrameAsync(frames[end]);
            await RemoveModeWorkflowTests.Settle();
            await main.MarkClipEndShortcutCommand.ExecuteAsync(null);
            await RemoveModeWorkflowTests.Settle();
        }
        Assert.Equal(marks.Length, main.Clips.Count);
    }

    // MKV 的文件标识每次随机生成，比较全部数据包与文件大小；其他格式逐字节比较。
    private static void AssertSameContent(string expected, string actual)
    {
        Assert.Equal(new FileInfo(expected).Length, new FileInfo(actual).Length);
        if (Path.GetExtension(expected) == ".mkv")
            Assert.Equal(DiscProjectWorkflowTests.Packets(expected), DiscProjectWorkflowTests.Packets(actual));
        else
            Assert.True(File.ReadAllBytes(expected).AsSpan().SequenceEqual(File.ReadAllBytes(actual)),
                $"{Path.GetFileName(expected)} != {Path.GetFileName(actual)}");
    }

    private static Task ExportQueueAsync(MainWindowViewModel main) =>
        RemoteExportWorkflowTests.ExportQueueAsync(main).WaitAsync(TimeSpan.FromSeconds(60));

    private static Task ConfirmAsync(Window owner, Task exporting)
    {
        owner.OwnedWindows.Single(window => window.IsVisible).Close(MessageBoxResult.Yes);
        return exporting.WaitAsync(TimeSpan.FromSeconds(60));
    }

    internal static async Task RunAsync(Func<string, Window, RemoteExportWorkflowTests.BatchDialogs, RemoveModeWorkflowTests.MemoryConfiguration, Task> action)
    {
        var root = Directory.CreateTempSubdirectory("tscutter-queue-merge-");
        try
        {
            using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
            await session.Dispatch<bool>(async () =>
            {
                using var resolver = new ModernDependencyResolver();
                using var scope = resolver.WithResolver();
                var locale = new LocalizationService();
                Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
                var lifetime = new ClassicDesktopStyleApplicationLifetime { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var app = new ThemeTestApplication { ApplicationLifetime = lifetime };
                using var applicationScope = RemoteExportWorkflowTests.BindApplication(app);
                app.RegisterServices();
                app.Initialize();
                locale.SwitchLanguage("en-US");
                var owner = new ClassicWindow();
                lifetime.MainWindow = owner;
                owner.Show();
                var manager = DispatchProxy.Create<IDialogManager, RemoteExportWorkflowTests.BatchDialogs>();
                var configuration = new RemoveModeWorkflowTests.MemoryConfiguration();
                configuration.CurrentConfig.ShowExportResult = false;
                try { await action(root.FullName, owner, (RemoteExportWorkflowTests.BatchDialogs)(object)manager, configuration); }
                finally
                {
                    lifetime.MainWindow = null;
                    owner.Close();
                }
                return true;
            }, CancellationToken.None);
        }
        finally { root.Delete(recursive: true); }
    }
}
