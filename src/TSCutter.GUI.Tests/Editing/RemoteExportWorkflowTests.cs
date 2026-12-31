using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using HanumanInstitute.MvvmDialogs.FrameworkDialogs;
using Avalonia.VisualTree;
using Classic.Avalonia.Theme;
using Classic.CommonControls.Dialogs;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using HanumanInstitute.MvvmDialogs.FileSystem;
using Splat;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.UI;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Files;
using TSCutter.GUI.ViewModels;
using TSCutter.GUI.ViewModels.Editing;
using TSCutter.GUI.ViewModels.Media;
using TSCutter.GUI.ViewModels.TransportStream.Processing;
using TSCutter.GUI.ViewModels.TransportStream.Repair;
using TSCutter.GUI.Web;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

[Collection("Avalonia UI")]
public sealed class RemoteExportWorkflowTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [NativeMediaTheory("keyframes")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeparateExportsUseTheAssignedFolderAndAvoidExistingNames(bool restricted)
    {
        // 受限模式按规范路径比对；临时目录的上级可能是符号链接，先取得实际路径。
        var root = new DirectoryInfo(MediaFileUtil.CanonicalDirectory(
            Directory.CreateTempSubdirectory("tscutter-remote-exports-").FullName));
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        var access = MediaFileAccess.Current;
        try
        {
            var input = root.CreateSubdirectory("media").FullName;
            var output = root.CreateSubdirectory("account-output").FullName;
            var source = Path.Combine(input, "source.ts");
            File.Copy(Path.Combine(NativeTestEnvironment.FixtureDirectory("keyframes"), "fixed.ts"), source);
            var original = File.ReadAllBytes(source);
            await session.Dispatch<bool>(async () =>
            {
                using var resolver = new ModernDependencyResolver();
                using var scope = resolver.WithResolver();
                var locale = new LocalizationService();
                Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
                if (restricted)
                    MediaFileAccess.ConfigureForProcess(new MediaFileAccess(new MediaWorkspace(input, output), error => error.ToString()));
                var lifetime = new ClassicDesktopStyleApplicationLifetime { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var app = new ThemeTestApplication { ApplicationLifetime = lifetime };
                using var applicationScope = BindApplication(app);
                app.RegisterServices();
                app.Initialize();
                locale.SwitchLanguage("en-US");
                var owner = new ClassicWindow();
                lifetime.MainWindow = owner;
                owner.Show();
                var manager = DispatchProxy.Create<IDialogManager, BatchDialogs>();
                var dialogs = new DialogService(manager, viewModelFactory: type => Activator.CreateInstance(type)!);
                var config = new RemoveModeWorkflowTests.MemoryConfiguration();
                var folderMemory = DialogFolderMemory.Shared;
                DialogFolderMemory.Shared = new DialogFolderMemory(config.CurrentConfig);
                var recovery = new ProjectRecoveryStore(Path.Combine(root.FullName, "recovery"), AppInstanceIdentity.Current, _ => false);
                var main = new MainWindowViewModel(dialogs, config)
                {
                    VideoPath = source, Project = { Recovery = { Store = recovery } }
                };
                var filter = new TsServiceFilterWindowViewModel(dialogs) { FilePath = source };
                var extractor = new TsEsExtractorWindowViewModel(dialogs) { FilePath = source };
                var mux = new MediaMuxWindowViewModel(dialogs);
                try
                {
                    Assert.True(await (Task<bool>)typeof(MainWindowViewModel).GetMethod("LoadVideoAsync", Private)!.Invoke(main, [null])!);
                    var directory = restricted ? output : input;
                    foreach (var _ in new[] { 1, 2 })
                        main.Clips.Add(new PickedClip
                        {
                            InFileInfo = new FileInfo(source), StartPosition = 0, EndPosition = original.Length,
                            StartTime = 0, EndTime = main.Preview.DurationMax
                        });
                    var name = ClipOutputNaming.Generate(config.CurrentConfig.ClipOutputTemplate, source, "", 1, 0, main.Preview.DurationMax, "ts");
                    var existing = Path.Combine(directory, name);
                    File.WriteAllText(existing, "existing");
                    var exporting = main.ClipExport.ExportSeparatelyCommand.ExecuteAsync(null);
                    var confirmation = owner.OwnedWindows.Single(window => window.IsVisible);
                    Assert.Contains(directory, string.Join("\n", confirmation.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text)));
                    confirmation.Close(MessageBoxResult.Yes);
                    await exporting.WaitAsync(TimeSpan.FromSeconds(15));
                    Assert.All(main.Clips, clip =>
                    {
                        Assert.Equal(ClipExportStatus.Done, clip.ExportStatus);
                        Assert.Equal(directory, clip.OutputFileInfo!.DirectoryName);
                        Assert.True(clip.OutputFileInfo.Length > 0);
                    });
                    Assert.Equal(2, main.Clips.Select(clip => clip.OutputFilePathStr).Distinct().Count());
                    // 分别导出结束后显示汇总，逐项对应写出的文件。
                    var summary = ((BatchDialogs)(object)manager).BatchResult!;
                    Assert.Equal(2, summary.CompletedCount);
                    Assert.False(summary.HasFailures);
                    Assert.Equal(main.Clips.Select(clip => clip.OutputFilePathStr).Order(),
                        summary.Items.Select(item => (string?)item.OutputPath).Order());
                    Assert.Equal("existing", File.ReadAllText(existing));
                    Assert.Equal(original, File.ReadAllBytes(source));
                    await filter.ProbeCommand.ExecuteAsync(null);
                    await extractor.ProbeCommand.ExecuteAsync(null);
                    await mux.AddPathsAsync([source]);
                    Assert.Equal(directory, filter.OutputFolder);
                    Assert.Equal(directory, extractor.OutputFolder);
                    Assert.Equal(directory, Path.GetDirectoryName(mux.OutputPath));
                    var timelinePath = (string)typeof(TsTimelineRepairWindowViewModel)
                        .GetMethod("BuildDefaultOutputPath", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [source])!;
                    Assert.Equal(directory, Path.GetDirectoryName(timelinePath));
                    File.WriteAllText(timelinePath, "existing repair");
                    var nextTimelinePath = (string)typeof(TsTimelineRepairWindowViewModel)
                        .GetMethod("BuildDefaultOutputPath", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [source])!;
                    Assert.Equal(Path.Combine(directory, "source_timeline_fixed_2.ts"), nextTimelinePath);
                    var mergePath = (string)typeof(TsBinaryMergeWindowViewModel)
                        .GetMethod("BuildDefaultOutputPath", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [source])!;
                    Assert.Equal(directory, Path.GetDirectoryName(mergePath));
                    if (restricted)
                    {
                        var catalog = await new TsStreamAnalyzer().AnalyzeAsync(source);
                        var program = catalog.Programs.Values.First();
                        await Assert.ThrowsAsync<TsFilterException>(() => new TsServiceFilterService().FilterAsync(source, catalog,
                            [new TsServiceFilterOutput { ServiceId = program.ProgramNumber, OutputPath = existing }]));
                        await Assert.ThrowsAsync<TsEsExtractionException>(() => new TsEsExtractorService().ExtractAsync(source,
                            [new TsEsExtractionOutput { Pid = program.Streams.Keys.First(), OutputPath = existing }], catalog.SyncOffset));
                        Assert.Equal("existing", File.ReadAllText(existing));
                        var exported = Assert.IsType<string>(main.Clips[0].OutputFilePathStr);
                        await CloseAsync(main);
                        main = new MainWindowViewModel(dialogs, config) { Project = { Recovery = { Store = recovery } } };
                        await (Task)typeof(MainWindowViewModel).GetMethod("OpenVideoPathAsync", Private)!.Invoke(main, [exported])!;
                        Assert.Equal(exported, main.VideoPath);
                        Assert.True(main.Preview.DurationMax > 0);
                        foreach (var _ in new[] { 1, 2 })
                            main.Clips.Add(new PickedClip
                            {
                                InFileInfo = new FileInfo(exported), StartPosition = 0, EndPosition = new FileInfo(exported).Length,
                                StartTime = 0, EndTime = main.Preview.DurationMax
                            });
                        var stub = (BatchDialogs)(object)manager;
                        var queuedPath = Path.Combine(output, "queued.ts");
                        File.WriteAllText(queuedPath, "old queue output");
                        stub.SavePath = queuedPath;
                        stub.ConfirmOverwrite = true;
                        main.SelectedClip = main.Clips[0];
                        await main.ExportQueue.AddCommand.ExecuteAsync(null);
                        var queued = Assert.Single(main.ExportQueue.Items);
                        Assert.True(queued.OverwriteApproval!.Allows(queuedPath));
                        Assert.False(MediaFileAccess.Current.CanOverwrite(queuedPath));
                        var view = new ViewWrapper();
                        view.InitializeExisting(main, owner);
                        var unusedSave = new WebUiDialogFactory(new MediaWorkspace(input, output)).ShowDialogAsync(view,
                            new SaveFileDialogSettings { SuggestedFileName = "unused.ts", DefaultExtension = "ts" });
                        owner.OwnedWindows.Single(window => window.IsVisible).Close();
                        await unusedSave;
                        Assert.True(queued.OverwriteApproval.Allows(queuedPath));
                        await ExportQueueAsync(main).WaitAsync(TimeSpan.FromSeconds(15));
                        Assert.Equal(ClipExportStatus.Done, queued.Status);
                        Assert.True(new FileInfo(queuedPath).Length > "old queue output".Length);
                        Assert.False(queued.OverwriteApproval.Allows(queuedPath));
                        Assert.False(MediaFileAccess.Current.CanOverwrite(queuedPath));
                        Assert.Empty(main.ExportQueue.Items);
                        var queueDialogCount = stub.SaveDialogCount;
                        var project = main.Project.Capture(includeNavigation: false);
                        CutterProjectService.PopulateSources(project);
                        var imported = Path.Combine(input, "imported.tscut");
                        var originalProject = CutterProjectService.Serialize(project);
                        File.WriteAllText(imported, originalProject);
                        await CloseAsync(main);
                        main = new MainWindowViewModel(dialogs, config) { Project = { Recovery = { Store = recovery } } };
                        await main.Project.OpenPathAsync(imported);
                        var saved = Path.Combine(output, "editable.tscut");
                        stub.SavePath = saved;
                        main.UpdateClipDetails(main.Clips[0], "Saved in media folder", "", "");
                        await main.Project.SaveCommand.ExecuteAsync(null);
                        Assert.Equal(queueDialogCount, stub.SaveDialogCount);
                        Assert.Equal("Saved in media folder", (await CutterProjectService.LoadAsync(imported)).Clips[0].Name);
                        var updatedProject = File.ReadAllText(imported);
                        await main.Project.SaveAsCommand.ExecuteAsync(null);
                        Assert.Equal(queueDialogCount + 1, stub.SaveDialogCount);
                        await CloseAsync(main);
                        main = new MainWindowViewModel(dialogs, config) { Project = { Recovery = { Store = recovery } } };
                        await main.Project.OpenPathAsync(saved);
                        Assert.Equal(2, main.Clips.Count);
                        main.UpdateClipDetails(main.Clips[0], "Edited after reopening", "", "");
                        await main.Project.SaveCommand.ExecuteAsync(null);
                        Assert.Equal(queueDialogCount + 1, stub.SaveDialogCount);
                        Assert.Equal("Edited after reopening", (await CutterProjectService.LoadAsync(saved)).Clips[0].Name);
                        Assert.Equal(updatedProject, File.ReadAllText(imported));
                    }
                }
                finally
                {
                    filter.OnClosed();
                    extractor.OnClosed();
                    mux.OnClosed();
                    await CloseAsync(main);
                    DialogFolderMemory.Shared = folderMemory;
                    lifetime.MainWindow = null;
                    owner.Close();
                }
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            MediaFileAccess.ConfigureForProcess(access);
            root.Delete(recursive: true);
        }
    }

    [NativeMediaTheory("remux")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExportAllAndSingleExportKeepTheSameTracks(bool frameAccurate)
    {
        var root = Directory.CreateTempSubdirectory("tscutter-track-selection-");
        try
        {
            var source = Path.Combine(root.FullName, "source.ts");
            File.Copy(Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "channel-merge.ts"), source);
            var single = Path.Combine(root.FullName, "single.ts");
            using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
            await session.Dispatch<bool>(async () =>
            {
                using var resolver = new ModernDependencyResolver();
                using var scope = resolver.WithResolver();
                var locale = new LocalizationService();
                Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
                var lifetime = new ClassicDesktopStyleApplicationLifetime { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var app = new ThemeTestApplication { ApplicationLifetime = lifetime };
                using var applicationScope = BindApplication(app);
                app.RegisterServices();
                app.Initialize();
                locale.SwitchLanguage("en-US");
                var owner = new ClassicWindow();
                lifetime.MainWindow = owner;
                owner.Show();

                var manager = DispatchProxy.Create<IDialogManager, BatchDialogs>();
                ((BatchDialogs)(object)manager).SavePath = single;
                var dialogs = new DialogService(manager, viewModelFactory: type => Activator.CreateInstance(type)!);
                var config = new RemoveModeWorkflowTests.MemoryConfiguration();
                config.CurrentConfig.ClipCutMode = frameAccurate ? ClipCutMode.FrameAccurate : ClipCutMode.KeyFrame;
                config.CurrentConfig.ShowExportResult = false;
                var recovery = new ProjectRecoveryStore(Path.Combine(root.FullName, "recovery"), AppInstanceIdentity.Current, _ => false);
                var main = new MainWindowViewModel(dialogs, config) { VideoPath = source, Project = { Recovery = { Store = recovery } } };
                try
                {
                    Assert.True(await (Task<bool>)typeof(MainWindowViewModel).GetMethod("LoadVideoAsync", Private)!.Invoke(main, [null])!);
                    Assert.Equal(frameAccurate, main.ExportSettings.CutMode.UsesFrameAccurate);
                    main.ExportSettings.Format.RestoreTracks([0x102], null);
                    Assert.True(main.ExportSettings.Format.HasTrackSelection);
                    var clip = new PickedClip
                    {
                        InFileInfo = new FileInfo(source), StartPosition = 0, EndPosition = -1, StartTime = 0, EndTime = main.Preview.DurationMax
                    };
                    main.Clips.Add(clip);
                    main.SelectedClip = clip;
                    await main.ClipExport.SaveIncludedCommand.ExecuteAsync(null);
                    Assert.Equal(ClipExportStatus.Done, clip.ExportStatus);
                    var expected = await TrackPidsAsync(single);
                    Assert.Contains(0x102, await TrackPidsAsync(source));
                    Assert.DoesNotContain(0x102, expected);

                    var exporting = main.ClipExport.ExportSeparatelyCommand.ExecuteAsync(null);
                    owner.OwnedWindows.Single(window => window.IsVisible).Close(MessageBoxResult.Yes);
                    await exporting.WaitAsync(TimeSpan.FromSeconds(20));
                    Assert.Equal(ClipExportStatus.Done, clip.ExportStatus);
                    Assert.NotEqual(single, clip.OutputFilePathStr);
                    Assert.Equal(expected, await TrackPidsAsync(clip.OutputFilePathStr!));
                }
                finally
                {
                    await CloseAsync(main);
                    lifetime.MainWindow = null;
                    owner.Close();
                }
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            root.Delete(recursive: true);
        }

        static async Task<int[]> TrackPidsAsync(string path)
        {
            using var analyzer = new TsStreamAnalyzer();
            var catalog = await analyzer.AnalyzeAsync(path);
            return catalog.Programs.Values.SelectMany(program => program.StreamDefinitions.Keys).Distinct().Order().ToArray();
        }
    }

    [NativeMediaFact("keyframes")]
    public async Task ExportByNameMergesSameNamedClipsLikeMergingThemAndExportsOthersSeparately()
    {
        var root = Directory.CreateTempSubdirectory("tscutter-export-by-name-");
        try
        {
            var source = Path.Combine(root.FullName, "source.ts");
            File.Copy(Path.Combine(NativeTestEnvironment.FixtureDirectory("keyframes"), "fixed.ts"), source);
            var reference = Path.Combine(root.FullName, "reference.ts");
            using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
            await session.Dispatch<bool>(async () =>
            {
                using var resolver = new ModernDependencyResolver();
                using var scope = resolver.WithResolver();
                var locale = new LocalizationService();
                Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
                var lifetime = new ClassicDesktopStyleApplicationLifetime { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var app = new ThemeTestApplication { ApplicationLifetime = lifetime };
                using var applicationScope = BindApplication(app);
                app.RegisterServices();
                app.Initialize();
                locale.SwitchLanguage("en-US");
                var owner = new ClassicWindow();
                lifetime.MainWindow = owner;
                owner.Show();

                var manager = DispatchProxy.Create<IDialogManager, BatchDialogs>();
                ((BatchDialogs)(object)manager).SavePath = reference;
                var dialogs = new DialogService(manager, viewModelFactory: type => Activator.CreateInstance(type)!);
                var config = new RemoveModeWorkflowTests.MemoryConfiguration();
                config.CurrentConfig.ShowExportResult = false;
                var recovery = new ProjectRecoveryStore(Path.Combine(root.FullName, "recovery"), AppInstanceIdentity.Current, _ => false);
                var main = new MainWindowViewModel(dialogs, config) { VideoPath = source, Project = { Recovery = { Store = recovery } } };
                try
                {
                    Assert.True(await (Task<bool>)typeof(MainWindowViewModel).GetMethod("LoadVideoAsync", Private)!.Invoke(main, [null])!);
                    var length = new FileInfo(source).Length;
                    var third = length / 3 / 188 * 188;
                    var duration = main.Preview.DurationMax;
                    PickedClip Clip(string name, long start, long end, double startTime, double endTime) => new()
                    {
                        InFileInfo = new FileInfo(source), Name = name, StartPosition = start, EndPosition = end,
                        StartTime = startTime, EndTime = endTime
                    };
                    // 同名片段之间隔着一个未命名的片段，名称两端的空白不影响分组。
                    var opening = Clip("Ep", 0, third, 0, duration / 3);
                    var unnamed = Clip("", third, third * 2, duration / 3, duration * 2 / 3);
                    var closing = Clip(" Ep ", third * 2, -1, duration * 2 / 3, duration);
                    main.Clips.Add(opening);
                    main.Clips.Add(unnamed);
                    main.Clips.Add(closing);

                    unnamed.IsSelected = false;
                    await main.ClipExport.MergeCommand.ExecuteAsync(null);
                    Assert.True(File.Exists(reference));
                    unnamed.IsSelected = true;

                    Assert.True(main.ClipExport.ExportByNameCommand.CanExecute(null));
                    var exporting = main.ClipExport.ExportByNameCommand.ExecuteAsync(null);
                    var confirmation = owner.OwnedWindows.Single(window => window.IsVisible);
                    var text = string.Join("\n", confirmation.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text));
                    Assert.Contains("3 checked clips as 2 files", text);
                    confirmation.Close(MessageBoxResult.Yes);
                    await exporting.WaitAsync(TimeSpan.FromSeconds(20));

                    var named = Path.Combine(root.FullName, "Ep.ts");
                    Assert.Equal(File.ReadAllBytes(reference), File.ReadAllBytes(named));
                    Assert.All(new[] { opening, closing }, clip =>
                    {
                        Assert.Equal(ClipExportStatus.Done, clip.ExportStatus);
                        Assert.Equal(named, clip.OutputFilePathStr);
                    });
                    Assert.NotNull(opening.MergedOutput);
                    Assert.Same(opening.MergedOutput, closing.MergedOutput);
                    var separate = Path.Combine(root.FullName, ClipOutputNaming.Generate(config.CurrentConfig.ClipOutputTemplate,
                        source, "", 2, unnamed.StartTime, unnamed.EndTime, "ts"));
                    Assert.Equal(ClipExportStatus.Done, unnamed.ExportStatus);
                    Assert.Null(unnamed.MergedOutput);
                    Assert.Equal(separate, unnamed.OutputFilePathStr);
                    Assert.True(new FileInfo(separate).Length > 0);
                    Assert.Equal(4, Directory.GetFiles(root.FullName).Length);
                }
                finally
                {
                    await CloseAsync(main);
                    lifetime.MainWindow = null;
                    owner.Close();
                }
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    internal static async Task CloseAsync(MainWindowViewModel main)
    {
        main.Project.Recovery.DiscardOnExit();
        main.Close();
        await main.Strip.KeyFrames.IdleTask;
        await main.Preview.DisposalTask;
    }

    internal static IDisposable BindApplication(Avalonia.Application app)
    {
        var type = typeof(AvaloniaObject).Assembly.GetType("Avalonia.AvaloniaLocator")!;
        var scope = (IDisposable)type.GetMethod("EnterScope")!.Invoke(null, null)!;
        var locator = type.GetProperty("CurrentMutable")!.GetValue(null)!;
        var binding = locator.GetType().GetMethod("Bind")!.MakeGenericMethod(typeof(Avalonia.Application)).Invoke(locator, null)!;
        var bind = binding.GetType().GetMethod("ToConstant")!;
        if (bind.IsGenericMethodDefinition)
            bind = bind.MakeGenericMethod(typeof(Avalonia.Application));
        bind.Invoke(binding, [app]);
        return scope;
    }

    /// <summary>打开队列窗口，导出全部条目。</summary>
    internal static Task ExportQueueAsync(MainWindowViewModel main)
    {
        main.OpenExportQueueCommand.Execute(null);
        Assert.True(main.ExportQueueWindow!.ExportCommand.CanExecute(null));
        return main.ExportQueueWindow.ExportCommand.ExecuteAsync(null);
    }

    public class BatchDialogs : DispatchProxy
    {
        public string SavePath { get; set; } = "";
        public int SaveDialogCount { get; private set; }
        public bool ConfirmOverwrite { get; set; }
        public BatchExportResultWindowViewModel? BatchResult { get; private set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == "ShowFrameworkDialogAsync")
            {
                SaveDialogCount++;
                MediaFileAccess.Current.ClearOverwriteGrants();
                if (ConfirmOverwrite)
                    MediaFileAccess.Current.GrantOverwrite(SavePath);
                ConfirmOverwrite = false;
                return Task.FromResult<object?>(new DesktopDialogStorageFile(SavePath));
            }
            if (method.Name == "ShowDialogAsync" && args![1] is OutputWindowViewModel output)
                return ExportAsync(output);
            if (method.Name == "ShowDialogAsync" && args![1] is TsExportWarningViewModel warning)
            {
                warning.Select(ProgramTablesChoice.Keep);
                return Task.FromResult(warning.DialogResult);
            }
            if (method.Name == "ShowDialogAsync" && args![1] is ExportPreparationWindowViewModel preparation)
                return PreparationDialogManager.ObserveAsync(preparation);
            if (method.Name == "ShowDialogAsync" && args![1] is BatchExportResultWindowViewModel batchResult)
            {
                BatchResult = batchResult;
                return Task.FromResult<bool?>(true);
            }
            if (method.Name is "Show" or "FindViewByViewModel")
                return null;
            throw new NotSupportedException(method.ToString());
        }

        private static async Task<bool?> ExportAsync(OutputWindowViewModel output)
        {
            await output.OutputCommand.ExecuteAsync(null);
            Assert.Null(output.Exception);
            Assert.True(output.DialogResult);
            return output.DialogResult;
        }
    }
}
