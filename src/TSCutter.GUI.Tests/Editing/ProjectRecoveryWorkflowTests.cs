using System.Reflection;
using Avalonia.Headless;
using Splat;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.UI;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels;
using TSCutter.GUI.ViewModels.Editing;
using TSCutter.GUI.Views;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>
/// 主窗口的自动保存与恢复：标记片段后写入恢复文件，另一个实例按遗留文件恢复出相同的片段并标记为未保存；
/// 已打开的工程只在有修改时写入，恢复后仍指向原工程；关闭视频后若仍有未保存的合并队列，则保留恢复文件。
/// </summary>
[Collection("Avalonia UI")]
public sealed class ProjectRecoveryWorkflowTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly AppInstanceIdentity Crashed = new(5100, 638_100_000_000_000_000);
    private static readonly AppInstanceIdentity Restarted = new(5200, 638_100_000_100_000_000);

    [NativeMediaFact("frameaccurate")]
    public async Task ClipsMarkedOnAVideoAreRecoveredInTheNextInstance()
    {
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.ts");
        var frames = FrameAccurateExportTests.DecodeFrames(source);
        var directory = Path.Combine(Path.GetTempPath(), "tscutter-recovery-ui-" + Guid.NewGuid().ToString("N"));
        using var headless = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        try
        {
            await headless.Dispatch<bool>(async () =>
            {
                using var resolver = new ModernDependencyResolver();
                using var scope = resolver.WithResolver();
                Locator.CurrentMutable.RegisterConstant<ILocalizationService>(new LocalizationService());
                var crashedStore = new ProjectRecoveryStore(directory, Crashed, _ => false);
                var restartedStore = new ProjectRecoveryStore(directory, Restarted, _ => false);

                var first = RemoveModeWorkflowTests.CreateViewModel(new RemoveModeWorkflowTests.MemoryConfiguration());
                first.Project.Recovery.Store = crashedStore;
                first.VideoPath = source;
                Assert.True(await LoadVideoAsync(first));
                // 刚打开、还没有片段：没有需要恢复的内容。
                await first.Project.Recovery.SaveAsync();
                Assert.False(File.Exists(crashedStore.OwnFilePath));

                await first.AddClipCommand.ExecuteAsync(null);
                await RemoveModeWorkflowTests.Settle();
                await first.Preview.SeekToKeyFrameAndDrawFrameAsync(frames[120]);
                await RemoveModeWorkflowTests.Settle();
                await first.MarkClipEndShortcutCommand.ExecuteAsync(null);
                await RemoveModeWorkflowTests.Settle();
                var marked = Assert.Single(first.Clips);

                await first.Project.Recovery.SaveAsync();
                var written = ProjectRecoveryStore.Read(crashedStore.OwnFilePath);
                Assert.Null(written.ProjectPath);
                Assert.Equal(marked.EndPosition, Assert.Single(written.Project.Clips).EndPosition);
                Assert.Equal(marked.StartThumbnail is not null, written.Project.Clips[0].StartThumbnailJpeg is not null);
                // 内容没有变化时不重写。
                var writeTime = File.GetLastWriteTimeUtc(crashedStore.OwnFilePath);
                await Task.Delay(50);
                await first.Project.Recovery.SaveAsync();
                Assert.Equal(writeTime, File.GetLastWriteTimeUtc(crashedStore.OwnFilePath));

                // 第一个实例“崩溃”：恢复文件留在原处，下一个实例启动时认领并恢复。
                var configuration = new RemoveModeWorkflowTests.MemoryConfiguration();
                var second = RemoveModeWorkflowTests.CreateViewModel(configuration);
                second.Project.Recovery.Store = restartedStore;
                var entry = Assert.Single(restartedStore.FindOrphans());
                Assert.True(restartedStore.Claim(entry));
                Assert.True(await RestoreAsync(second, entry.ProjectPath, restartedStore.OwnFilePath));
                await RemoveModeWorkflowTests.Settle();
                var recovered = Assert.Single(second.Clips);
                Assert.Equal(1, recovered.DisplayNumber);
                Assert.Equal(marked.StartPosition, recovered.StartPosition);
                Assert.Equal(marked.EndPosition, recovered.EndPosition);
                Assert.Equal(marked.StartThumbnail is not null, recovered.StartThumbnail is not null);
                Assert.True(second.Project.HasUnsavedChanges);
                Assert.EndsWith($"({LocalizationManager.Instance.String_Recovery_TitleMarker})", second.WindowTitle);
                // 恢复后仍是未保存内容，继续写入本实例的恢复文件。
                await second.Project.Recovery.SaveAsync();
                Assert.True(File.Exists(restartedStore.OwnFilePath));

                // 关闭自动保存：恢复文件随之删除。
                second.Project.Recovery.Start();
                configuration.CurrentConfig.AutoSaveRecovery = false;
                await RecoveryChain(second);
                Assert.False(File.Exists(restartedStore.OwnFilePath));
                second.Project.Recovery.DiscardOnExit();

                // 关闭视频（没有未保存的工程）：恢复文件删除。
                await first.CloseVideoClickCommand.ExecuteAsync(null);
                await RecoveryChain(first);
                Assert.False(File.Exists(crashedStore.OwnFilePath));
                first.Close();
                second.Close();
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task OpenProjectsAreRecoveredOnlyWhenChangedAndKeepTheirPath()
    {
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.ts");
        var frames = FrameAccurateExportTests.DecodeFrames(source);
        var directory = Path.Combine(Path.GetTempPath(), "tscutter-recovery-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var projectPath = Path.Combine(directory, "project.tscut");
        using var headless = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        try
        {
            await headless.Dispatch<bool>(async () =>
            {
                using var resolver = new ModernDependencyResolver();
                using var scope = resolver.WithResolver();
                Locator.CurrentMutable.RegisterConstant<ILocalizationService>(new LocalizationService());
                var recoveryDirectory = Path.Combine(directory, "Recovery");
                var crashedStore = new ProjectRecoveryStore(recoveryDirectory, Crashed, _ => false);
                var restartedStore = new ProjectRecoveryStore(recoveryDirectory, Restarted, _ => false);

                // 准备一个含一个片段的工程文件。
                var author = RemoveModeWorkflowTests.CreateViewModel(new RemoveModeWorkflowTests.MemoryConfiguration());
                author.VideoPath = source;
                Assert.True(await LoadVideoAsync(author));
                await author.AddClipCommand.ExecuteAsync(null);
                await RemoveModeWorkflowTests.Settle();
                var project = author.Project.Capture(includeNavigation: false);
                CutterProjectService.PopulateSources(project);
                await CutterProjectService.SaveAsync(projectPath, project);
                var previousId = Assert.Single(author.Clips).ClipID;
                var otherSource = Path.Combine(directory, "other.ts");
                File.Copy(source, otherSource);
                author.VideoPath = otherSource;
                Assert.True(await LoadVideoAsync(author));
                Assert.Empty(author.Clips);
                await author.AddClipCommand.ExecuteAsync(null);
                Assert.Equal("#1", Assert.Single(author.Clips).DisplayName);
                Assert.True(author.Clips[0].ClipID > previousId);
                author.Close();

                var editor = RemoveModeWorkflowTests.CreateViewModel(new RemoveModeWorkflowTests.MemoryConfiguration());
                editor.Project.Recovery.Store = crashedStore;
                await editor.Project.OpenPathAsync(projectPath);
                await RemoveModeWorkflowTests.Settle();
                Assert.Equal(1, Assert.Single(editor.Clips).DisplayNumber);
                Assert.False(editor.Project.HasUnsavedChanges);
                // 工程没有修改：不写恢复文件。
                await editor.Project.Recovery.SaveAsync();
                Assert.False(File.Exists(crashedStore.OwnFilePath));

                await editor.Preview.SeekToKeyFrameAndDrawFrameAsync(frames[200]);
                await RemoveModeWorkflowTests.Settle();
                await editor.AddClipCommand.ExecuteAsync(null);
                await RemoveModeWorkflowTests.Settle();
                Assert.Equal(2, editor.Clips.Count);
                await editor.Project.Recovery.SaveAsync();
                var written = ProjectRecoveryStore.Read(crashedStore.OwnFilePath);
                Assert.Equal(Path.GetFullPath(projectPath), Path.GetFullPath(written.ProjectPath!));
                Assert.Equal(2, written.Project.Clips.Count);

                var restarted = RemoveModeWorkflowTests.CreateViewModel(new RemoveModeWorkflowTests.MemoryConfiguration());
                restarted.Project.Recovery.Store = restartedStore;
                var entry = Assert.Single(restartedStore.FindOrphans());
                Assert.True(restartedStore.Claim(entry));
                Assert.True(await RestoreAsync(restarted, entry.ProjectPath, restartedStore.OwnFilePath));
                await RemoveModeWorkflowTests.Settle();
                Assert.Equal(new[] { 1, 2 }, restarted.Clips.Select(clip => clip.DisplayNumber));
                Assert.True(restarted.Project.HasUnsavedChanges);
                Assert.Contains("[project.tscut] (", restarted.WindowTitle);
                // 工程文件本身没有被改写。
                Assert.Single((await CutterProjectService.LoadAsync(projectPath)).Clips);

                restarted.Project.Recovery.DiscardOnExit();
                editor.Project.Recovery.DiscardOnExit();
                editor.Close();
                restarted.Close();
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task ClosingVideoKeepsUnsavedJoinerForRecovery()
    {
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.mp4");
        var directory = Directory.CreateTempSubdirectory("tscutter-joiner-recovery-");
        using var headless = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        try
        {
            await headless.Dispatch<bool>(async () =>
            {
                using var resolver = new ModernDependencyResolver();
                using var scope = resolver.WithResolver();
                Locator.CurrentMutable.RegisterConstant<ILocalizationService>(new LocalizationService());
                var first = RemoveModeWorkflowTests.CreateViewModel(new RemoveModeWorkflowTests.MemoryConfiguration());
                first.Project.Recovery.Store = new ProjectRecoveryStore(directory.FullName, Crashed, _ => false);
                first.VideoPath = source;
                Assert.True(await LoadVideoAsync(first));
                await first.AddClipCommand.ExecuteAsync(null);
                await RemoveModeWorkflowTests.Settle();
                await first.AddToJoinerCommand.ExecuteAsync(null);
                Assert.True(first.Project.HasUnsavedChanges);

                // 即使删掉草稿中唯一的片段，恢复文件也应保留编辑前的片段和合并队列。
                var entries = (JoinerQueue)typeof(MainWindowViewModel).GetField("_joinerEntries", Private)!.GetValue(first)!;
                entries.IsEditing = true;
                var edit = first.BeginJoinerDraft(Assert.Single(entries));
                first.RemoveClipCommand.Execute(null);
                Assert.Empty(first.Clips);
                await first.Project.Recovery.SaveAsync();
                var snapshot = ProjectRecoveryStore.Read(first.Project.Recovery.Store.OwnFilePath).Project;
                Assert.Single(snapshot.Clips);
                Assert.Single(Assert.Single(snapshot.Joiner!.Entries).Ranges);
                first.CancelJoinerDraft();
                Assert.Null(await edit);
                entries.IsEditing = false;

                // 主窗口打开的是光盘标题时，恢复文件同样保存来源、标题和片段。
                typeof(MainWindowViewModel).GetField("_discInput", Private)!.SetValue(first,
                    new DiscInput(DiscKind.Dvd, "disc", 1, 1, TimeSpan.FromMinutes(1), []));
                await first.Project.Recovery.SaveAsync();
                snapshot = ProjectRecoveryStore.Read(first.Project.Recovery.Store.OwnFilePath).Project;
                Assert.Equal((DiscKind.Dvd, 1), (snapshot.Source!.Disc!.Kind, snapshot.Source.Disc.Title));
                Assert.Single(snapshot.Clips);
                Assert.Single(snapshot.Joiner!.Entries);

                await first.CloseVideoClickCommand.ExecuteAsync(null);
                Assert.False(first.IsVideoInitialized);
                Assert.True(first.Project.HasUnsavedChanges);
                await first.Project.Recovery.SaveAsync();
                first.Close();

                var next = RemoveModeWorkflowTests.CreateViewModel(new RemoveModeWorkflowTests.MemoryConfiguration());
                next.Project.Recovery.Store = new ProjectRecoveryStore(directory.FullName, Restarted, _ => false);
                var orphan = Assert.Single(next.Project.Recovery.Store.FindOrphans());
                Assert.Equal(source, orphan.SourcePath);
                Assert.Equal(1, orphan.JoinerCount);
                Assert.True(next.Project.Recovery.Store.Claim(orphan));
                Assert.True(await RestoreAsync(next, null, next.Project.Recovery.Store.OwnFilePath));
                var queue = (JoinerQueue)typeof(MainWindowViewModel).GetField("_joinerEntries", Private)!.GetValue(next)!;
                Assert.Equal(source, Assert.Single(queue).SourcePath);
                Assert.True(next.Project.HasUnsavedChanges);
                Assert.True(next.Project.SaveCommand.CanExecute(null));
                next.Project.Recovery.DiscardOnExit();
                next.Close();
                return true;
            }, CancellationToken.None);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task ClosingTheWindowIsANormalExitAndRemovesTheRecoveryFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), "tscutter-recovery-ui-" + Guid.NewGuid().ToString("N"));
        using var headless = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        try
        {
            await headless.Dispatch<bool>(async () =>
            {
                using var resolver = new ModernDependencyResolver();
                using var scope = resolver.WithResolver();
                Locator.CurrentMutable.RegisterConstant<ILocalizationService>(new LocalizationService());
                var store = new ProjectRecoveryStore(directory, Crashed, _ => false);
                var vm = RemoveModeWorkflowTests.CreateViewModel(new RemoveModeWorkflowTests.MemoryConfiguration());
                vm.Project.Recovery.Store = store;
                store.Write(ProjectRecoveryStore.Serialize(new ProjectRecoveryFile { SavedUtc = DateTime.UtcNow }));
                var window = new MainWindow { DataContext = vm };
                window.Show();
                await RemoveModeWorkflowTests.Settle();
                // 关闭按钮、Alt+F4 与系统退出（关闭所有窗口）都经过窗口的关闭事件。
                window.Close();
                await RemoveModeWorkflowTests.Settle();
                Assert.False(window.IsVisible);
                Assert.False(File.Exists(store.OwnFilePath));
                Assert.Empty(new ProjectRecoveryStore(directory, Restarted, _ => false).FindOrphans());
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static Task<bool> LoadVideoAsync(MainWindowViewModel vm) =>
        (Task<bool>)typeof(MainWindowViewModel).GetMethod("LoadVideoAsync", Private)!.Invoke(vm, [null])!;

    private static Task<bool> RestoreAsync(MainWindowViewModel vm, string? projectPath, string recoveryPath) =>
        vm.Project.OpenCoreAsync(projectPath, recoveryPath);

    private static Task RecoveryChain(MainWindowViewModel vm) =>
        vm.Project.Recovery.PendingWork;
}
