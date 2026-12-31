using System.ComponentModel;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Classic.CommonControls.Dialogs;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using HanumanInstitute.MvvmDialogs.FileSystem;
using HanumanInstitute.MvvmDialogs.FrameworkDialogs;
using Splat;
using TSCutter.Core.Editing;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Tests.Editing;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels;
using TSCutter.GUI.ViewModels.Editing;
using TSCutter.GUI.Views;
using TSCutter.GUI.Views.Editing;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

/// <summary>导出队列窗口：调整条目、改保存位置、导出全部或选中的条目，导出期间主窗口仍可操作。</summary>
[Collection("Avalonia UI")]
public sealed class ExportQueueWindowTests
{
    [Fact]
    public Task WindowOpensOnceAndShowsTheQueueOfTheMainWindow() => RunAsync((fixture, main) =>
    {
        fixture.Add("first.ts", "second.ts");
        var queue = fixture.Open();
        var window = fixture.Window(queue);
        Assert.Equal(1, fixture.Dialogs.ShowCount);
        Assert.Null(window.Owner);
        Assert.Equal("Export Queue", window.Title);
        Assert.Equal(2, List(window).ItemCount);

        // 已打开时只切换到这个窗口；关闭后再打开，队列仍在。
        Assert.Same(queue, fixture.Open());
        Assert.Equal(1, fixture.Dialogs.ShowCount);
        window.Close();
        Assert.True(queue.IsClosed);
        fixture.Add("third.ts");
        var reopened = fixture.Open();
        Assert.NotSame(queue, reopened);
        Assert.Equal(["first.ts", "second.ts", "third.ts"], List(fixture.Window(reopened)).Items.Cast<ExportQueueItem>().Select(item => item.OutputFileName));
        Assert.Equal(3, main.ExportQueue.Count);
        return Task.CompletedTask;
    });

    [Fact]
    public Task ItemsCanBeReorderedRemovedAndCleared() => RunAsync(async (fixture, main) =>
    {
        var items = fixture.Add("1.ts", "2.ts", "3.ts", "4.ts");
        main.Project.SetPath(Path.Combine(fixture.Folder, "queue.tscut"));
        main.Project.MarkSaved();
        var queue = fixture.Open();
        var window = fixture.Window(queue);
        var list = List(window);
        Assert.Equal([false, false, false, false], new[] { queue.MoveUpCommand, queue.MoveDownCommand, queue.RemoveCommand, queue.ExportSelectedCommand }
            .Select(command => command.CanExecute(null)));
        Assert.True(queue.ExportCommand.CanExecute(null) && queue.ClearCommand.CanExecute(null));

        Select(list, items[2]);
        queue.MoveUpCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([items[0], items[2], items[1], items[3]], main.ExportQueue.Items);
        Assert.Equal([items[2]], list.SelectedItems!.Cast<ExportQueueItem>());
        Assert.True(main.Project.HasUnsavedChanges);
        queue.MoveUpCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(queue.MoveUpCommand.CanExecute(null));
        Assert.True(queue.MoveDownCommand.CanExecute(null));
        queue.MoveDownCommand.Execute(null);
        queue.MoveDownCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(items, main.ExportQueue.Items);

        // 选中多项时不能移动，可以一起移除；移除后选中相邻的一项，按键也可以移除。
        Select(list, items[1], items[2]);
        Assert.False(queue.MoveUpCommand.CanExecute(null) || queue.MoveDownCommand.CanExecute(null));
        queue.RemoveCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([items[0], items[3]], main.ExportQueue.Items);
        Assert.Equal([items[3]], queue.SelectedItems);
        window.UpdateLayout();
        list.ContainerFromIndex(1)!.Focus();
        window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([items[0]], main.ExportQueue.Items);

        // 清空前确认；确认期间在主窗口新加入的条目保留。
        var clearing = queue.ClearCommand.ExecuteAsync(null);
        fixture.Answer(window, MessageBoxResult.No);
        await clearing;
        Assert.Single(main.ExportQueue.Items);
        clearing = queue.ClearCommand.ExecuteAsync(null);
        var added = Assert.Single(fixture.Add("later.ts"));
        fixture.Answer(window, MessageBoxResult.Yes);
        await clearing;
        Assert.Equal([added], main.ExportQueue.Items);
        main.ExportQueue.Items.Clear();
        Assert.False(queue.ExportCommand.CanExecute(null) || queue.ClearCommand.CanExecute(null));
    });

    [Fact]
    public Task OutputLocationCanBeChanged() => RunAsync(async (fixture, main) =>
    {
        var items = fixture.Add("1.ts", "2.ts", "3.mkv");
        var other = Directory.CreateDirectory(Path.Combine(fixture.Folder, "other")).FullName;
        File.WriteAllText(Path.Combine(other, "2.ts"), "existing");
        main.Project.SetPath(Path.Combine(fixture.Folder, "queue.tscut"));
        main.Project.MarkSaved();
        var queue = fixture.Open();
        var window = fixture.Window(queue);
        var list = List(window);
        Assert.False(queue.ChangeOutputCommand.CanExecute(null));

        // 一项：从现在的文件夹和文件名开始选择，按这一项的格式过滤。
        items[0].Status = ClipExportStatus.Failed;
        Select(list, items[0]);
        fixture.Dialogs.SavePath = Path.Combine(other, "renamed.ts");
        await queue.ChangeOutputCommand.ExecuteAsync(null);
        var settings = Assert.IsType<SaveFileDialogSettings>(fixture.Dialogs.LastPicker);
        Assert.Same(queue, fixture.Dialogs.LastPickerOwner);
        Assert.Equal(("1.ts", "ts", fixture.Folder), (settings.SuggestedFileName, settings.DefaultExtension, settings.SuggestedStartLocation!.LocalPath));
        Assert.Equal(Path.Combine(other, "renamed.ts"), items[0].OutputFilePath);
        Assert.Equal(ClipExportStatus.Pending, items[0].Status);
        Assert.True(main.Project.HasUnsavedChanges);
        Assert.Contains(Texts(window), text => text.Contains("renamed.ts"));

        // 取消、与来源相同或与其他条目重复时保持原来的位置；重新选中自己现在的位置不算重复。
        fixture.Dialogs.SavePath = null;
        await queue.ChangeOutputCommand.ExecuteAsync(null);
        foreach (var conflict in new[] { fixture.Source, items[1].OutputFilePath })
        {
            fixture.Dialogs.SavePath = conflict;
            var changing = queue.ChangeOutputCommand.ExecuteAsync(null);
            fixture.Answer(window, MessageBoxResult.Ok);
            await changing;
        }
        fixture.Dialogs.SavePath = items[0].OutputFilePath;
        await queue.ChangeOutputCommand.ExecuteAsync(null);
        Assert.Equal(Path.Combine(other, "renamed.ts"), items[0].OutputFilePath);

        // 多项：选择文件夹，文件名不变，避开已有的文件和队列中其他条目的文件名。
        items[2].OutputFilePath = Path.Combine(fixture.Folder, "renamed.ts");
        Select(list, items[1], items[2]);
        fixture.Dialogs.FolderPath = other;
        await queue.ChangeOutputCommand.ExecuteAsync(null);
        Assert.IsType<OpenFolderDialogSettings>(fixture.Dialogs.LastPicker);
        Assert.Equal(["renamed.ts", "2_2.ts", "renamed_2.ts"], main.ExportQueue.Items.Select(item => item.OutputFileName));
        Assert.All(items, item => Assert.Equal(other, Path.GetDirectoryName(item.OutputFilePath)));
        Assert.Equal("existing", File.ReadAllText(Path.Combine(other, "2.ts")));
        // 已经在这个文件夹里的条目保持原名。
        await queue.ChangeOutputCommand.ExecuteAsync(null);
        Assert.Equal(["renamed.ts", "2_2.ts", "renamed_2.ts"], main.ExportQueue.Items.Select(item => item.OutputFileName));
        Assert.Equal(main.ExportQueue.Items.Select(item => item.OutputFilePath), main.Project.Capture(includeNavigation: false).Queue.Select(item => item.OutputFilePath));
    });

    [Fact]
    public Task SelectedItemsExportInQueueOrderAndFailuresCanBeRetried() => RunAsync(async (fixture, main) =>
    {
        var items = fixture.Add("1.ts", "2.ts", "3.ts", "4.ts");
        var queue = fixture.Open();
        var window = fixture.Window(queue);
        var exported = new List<string>();
        var broken = true;
        fixture.Dialogs.RunTask = task =>
        {
            exported.Add(Path.GetFileName(task.DestinationPath));
            return broken && task.DestinationPath == items[2].OutputFilePath ? Task.FromException(new IOException("The disk is offline.")) : Task.CompletedTask;
        };

        Select(List(window), items[2], items[0]);
        Assert.Equal("Export Selected (2)", queue.ExportSelectedText);
        await queue.ExportSelectedCommand.ExecuteAsync(null);
        Assert.Equal(["1.ts", "3.ts"], exported);
        // 进度窗口与结果窗口都属于队列窗口。
        Assert.Equal([typeof(OutputWindowViewModel), typeof(BatchExportResultWindowViewModel)], fixture.Dialogs.Shown.Select(item => item.Dialog.GetType()));
        Assert.All(fixture.Dialogs.Shown, item => Assert.Same(queue, item.Owner));
        Assert.Equal([items[1], items[2], items[3]], main.ExportQueue.Items);
        Assert.Equal(["Waiting", "Failed", "Waiting"], main.ExportQueue.Items.Select(item => item.StatusText));
        Assert.Equal("The disk is offline.", items[2].ErrorText);
        Dispatcher.UIThread.RunJobs();
        Assert.Contains("The disk is offline.", Texts(window));
        Assert.False(queue.IsExporting || !queue.CanEdit);

        broken = false;
        exported.Clear();
        await queue.ExportCommand.ExecuteAsync(null);
        Assert.Equal(["2.ts", "3.ts", "4.ts"], exported);
        Assert.Empty(main.ExportQueue.Items);
        Assert.Equal(("", ClipExportStatus.Done), (items[2].ErrorText, items[2].Status));
    });

    [Fact]
    public Task MainWindowCanAddItemsOrReplaceTheProjectWhileTheQueueExports() => RunAsync(async (fixture, main) =>
    {
        var submitted = fixture.Add("1.ts", "2.ts");
        var queue = fixture.Open();
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        fixture.Dialogs.RunTask = _ => { started.TrySetResult(); return release.Task; };
        var exporting = queue.ExportCommand.ExecuteAsync(null);
        await started.Task;
        Assert.True(queue.IsExporting && main.IsExportingQueue);
        Assert.False(queue.CanEdit || queue.ExportCommand.CanExecute(null) || queue.ClearCommand.CanExecute(null));

        // 新加入的条目不参与这次导出，导出后仍在队列中。
        var added = Assert.Single(fixture.Add("later.ts"));
        release.SetResult();
        await exporting;
        Assert.Equal([added], main.ExportQueue.Items);
        Assert.False(main.IsExportingQueue);

        // 导出期间换成另一份工程的队列：当前任务照常写完，不影响新队列。
        (release, started) = (new TaskCompletionSource(), new TaskCompletionSource());
        exporting = queue.ExportCommand.ExecuteAsync(null);
        await started.Task;
        main.ExportQueue.Restore([Saved(fixture, "other.ts")]);
        release.SetResult();
        await exporting;
        Assert.Equal(["other.ts"], main.ExportQueue.Items.Select(item => item.OutputFileName));
        Assert.Equal(ClipExportStatus.Pending, main.ExportQueue.Items[0].Status);
        Assert.Equal(ClipExportStatus.Done, added.Status);
        Assert.All(submitted, item => Assert.Equal(ClipExportStatus.Done, item.Status));
        Assert.Equal(1, List(fixture.Window(queue)).ItemCount);
    });

    [Fact]
    public Task ProjectsSavedDuringAnExportLeaveOutFinishedItems() => RunAsync(async (fixture, main) =>
    {
        fixture.Add("1.ts", "2.ts", "3.ts");
        var queue = fixture.Open();
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        fixture.Dialogs.RunTask = task =>
        {
            if (Path.GetFileName(task.DestinationPath) == "1.ts") return Task.CompletedTask;
            started.TrySetResult();
            return release.Task;
        };
        var exporting = queue.ExportCommand.ExecuteAsync(null);
        await started.Task;

        Assert.Equal(3, main.ExportQueue.Items.Count);
        Assert.Equal(["2.ts", "3.ts"], main.ExportQueue.Capture().Select(item => Path.GetFileName(item.OutputFilePath)));
        release.SetResult();
        await exporting;
        Assert.Empty(main.ExportQueue.Capture());
    });

    [Fact]
    public Task ClosingTheProgressWindowStopsTheExport() => RunAsync(async (fixture, main) =>
    {
        var items = fixture.Add("1.ts", "2.ts");
        var queue = fixture.Open();
        var window = fixture.Window(queue);
        var started = new TaskCompletionSource();
        var stopping = new TaskCompletionSource();
        var cleaned = new TaskCompletionSource();
        fixture.Dialogs.RunTaskWithToken = async (_, token) =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { stopping.TrySetResult(); await cleaned.Task; }
        };
        var exporting = queue.ExportCommand.ExecuteAsync(null);
        await started.Task;

        // 没有写完的文件清理完才关闭，期间不能开始下一次导出。
        var progress = Assert.IsType<OutputWindow>(Assert.Single(window.OwnedWindows));
        progress.Close();
        Assert.True(stopping.Task.IsCompleted || await Task.WhenAny(stopping.Task, Task.Delay(2000)) == stopping.Task);
        Dispatcher.UIThread.RunJobs();
        Assert.True(progress.IsVisible && queue.IsExporting && !queue.ExportCommand.CanExecute(null));
        cleaned.SetResult();
        await exporting;
        Assert.False(progress.IsVisible || queue.IsExporting);
        Assert.Equal(items, main.ExportQueue.Items);
        Assert.All(items, item => Assert.Equal(ClipExportStatus.Pending, item.Status));
    });

    [Fact]
    public Task ExitingWhileTheQueueExportsAsksFirstAndWaitsForTheTaskToStop() => RunAsync(async (fixture, main) =>
    {
        var items = fixture.Add("1.ts", "2.ts");
        var queue = fixture.Open();
        var window = fixture.Window(queue);
        var editor = fixture.Editor;
        var started = new TaskCompletionSource();
        var stopping = new TaskCompletionSource();
        var cleaned = new TaskCompletionSource();
        fixture.Dialogs.RunTaskWithToken = async (_, token) =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { stopping.TrySetResult(); await cleaned.Task; }
        };
        var exporting = queue.ExportCommand.ExecuteAsync(null);
        await started.Task;

        // 关闭主窗口与退出整个程序都先询问，拒绝后导出继续。
        foreach (var exit in new Action[] { editor.Close, () => Assert.False(fixture.Lifetime.TryShutdown()) })
        {
            exit();
            Dispatcher.UIThread.RunJobs();
            Assert.False(stopping.Task.IsCompleted);
            fixture.Answer(editor, false);
            await RemoveModeWorkflowTests.Settle();
            Assert.True(editor.IsVisible && window.IsVisible && queue.IsExporting);
            Assert.False(stopping.Task.IsCompleted);
        }

        editor.Close();
        fixture.Answer(editor, true);
        await stopping.Task;
        await RemoveModeWorkflowTests.Settle();
        // 等当前任务清理完才关闭。
        Assert.True(editor.IsVisible && window.IsVisible);
        cleaned.SetResult();
        await exporting;
        await RemoveModeWorkflowTests.Settle();
        Assert.False(editor.IsVisible || window.IsVisible);
        Assert.Equal(items, main.ExportQueue.Items);
        Assert.DoesNotContain(fixture.Dialogs.Shown, item => item.Dialog is BatchExportResultWindowViewModel);
    });

    [Fact]
    public Task UpdatingWaitsForTheQueueExportToStop() => RunAsync(async (fixture, main) =>
    {
        var items = fixture.Add("1.ts", "2.ts");
        var queue = fixture.Open();
        var started = new TaskCompletionSource();
        var stopping = new TaskCompletionSource();
        var cleaned = new TaskCompletionSource();
        fixture.Dialogs.RunTaskWithToken = async (_, token) =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { stopping.TrySetResult(); await cleaned.Task; }
        };
        var exited = false;
        fixture.Lifetime.Exit += (_, _) => exited = true;
        var exporting = queue.ExportCommand.ExecuteAsync(null);
        await started.Task;

        // 更新后的重启不询问，但要等没有写完的文件清理完。
        var shutdown = App.ShutdownForUpdateAsync();
        await stopping.Task;
        await RemoveModeWorkflowTests.Settle();
        Assert.False(exited);
        cleaned.SetResult();
        await shutdown;
        await exporting;
        Assert.True(exited);
        Assert.Equal(items, main.ExportQueue.Items);
    });

    [Fact]
    public Task ExitingClosesAnIdleQueueWindow() => RunAsync((fixture, _) =>
    {
        fixture.Add("1.ts");
        var window = fixture.Window(fixture.Open());
        fixture.Editor.Close();
        Dispatcher.UIThread.RunJobs();
        Assert.False(fixture.Editor.IsVisible || window.IsVisible);
        return Task.CompletedTask;
    });

    [Fact]
    public Task CheckErrorsAreShownInTheQueueWindow() => RunAsync(async (fixture, main) =>
    {
        // 来源无法识别为 TS，检查时出错，不开始导出。
        var item = new ExportQueueItem
        {
            SourceFilePath = fixture.Source, OutputFilePath = Path.Combine(fixture.Folder, "copy.ts"), StartPosition = 0, EndPosition = 188
        };
        main.ExportQueue.Items.Add(item);
        var queue = fixture.Open();
        var exporting = queue.ExportCommand.ExecuteAsync(null);
        while (fixture.Window(queue).OwnedWindows.Count == 0)
            await Task.Delay(10);
        Assert.True(queue.IsExporting);
        fixture.Answer(fixture.Window(queue), MessageBoxResult.Ok);
        await exporting;
        Assert.False(queue.IsExporting);
        Assert.Empty(fixture.Dialogs.Shown);
        Assert.Equal([item], main.ExportQueue.Items);
        Assert.Equal(ClipExportStatus.Pending, item.Status);
    });

    [Fact]
    public Task TimestampCheckShowsItsProgressInTheQueueWindow() => RunAsync(async (fixture, main) =>
    {
        fixture.Add("1.ts");
        var queue = fixture.Open();
        var window = fixture.Window(queue);
        using var cancellation = new CancellationTokenSource();
        CancellationToken observed = default;
        var checking = queue.Preparation.CheckTimestampsAsync(async token =>
        {
            observed = token;
            await Task.Delay(Timeout.Infinite, token);
            return [];
        }, cancellation.Token);
        await Task.Delay(400);
        Dispatcher.UIThread.RunJobs();
        // 进度显示在队列窗口中，主窗口的状态不变。
        Assert.True(queue.Preparation.ShowProgress && !main.ExportPreparation.ShowProgress && !main.ExportPreparation.IsCheckingTimestamps);
        Assert.Contains(window.GetVisualDescendants().OfType<Button>(), button => button.IsEffectivelyVisible && ReferenceEquals(button.Command, queue.Preparation.CancelCommand));
        Assert.True(observed.CanBeCanceled);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => checking);
        Dispatcher.UIThread.RunJobs();
        Assert.False(queue.Preparation.ShowProgress);
    });

    [Fact]
    public Task AddingItemsShowsAShortMessageInTheStatusBar() => RunAsync(async (fixture, main) =>
    {
        fixture.Add("1.ts");
        Assert.Equal("Export Queue (1)", main.ExportQueue.StatusText);
        main.ExportQueue.ShowAdded();
        Assert.Equal("Added to Export Queue (1)", main.ExportQueue.StatusText);
        await Task.Delay(3200);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Export Queue (1)", main.ExportQueue.StatusText);
    });

    [Fact]
    public Task RowsNameTheSegmentsOfMergedItems() => RunAsync((fixture, main) =>
    {
        KeptRange Range(double start, double? end) => new(new KeptBoundary(start, 0, 100), end is { } value ? new KeptBoundary(value, 0, 200) : null);
        var single = fixture.Add("single.ts")[0];
        var merged = new ExportQueueItem
        {
            SourceFilePath = fixture.Source, SourceFileName = "source.ts", OutputFilePath = Path.Combine(fixture.Folder, "merged.ts"),
            StartTimeSeconds = 0, EndTimeSeconds = -1, EndPosition = -1, Merge = new QueueMerge { Ranges = [Range(0, 1), Range(4, 5.5), Range(9, null)] }
        };
        var many = new ExportQueueItem
        {
            SourceFilePath = fixture.Source, SourceFileName = "source.ts", OutputFilePath = Path.Combine(fixture.Folder, "many.ts"),
            Merge = new QueueMerge { Ranges = Enumerable.Range(0, 60).Select(index => Range(index * 2, index * 2 + 1)).ToList() }
        };
        main.ExportQueue.Items.Add(merged);
        main.ExportQueue.Items.Add(many);
        Assert.Equal("00:00:01.000 – 00:00:02.000", single.RangeText);
        Assert.Equal("3 segments: 00:00:00.000 – 00:00:01.000; 00:00:04.000 – 00:00:05.500; 00:00:09.000 – File end", merged.RangeText);
        Assert.StartsWith("60 segments: 00:00:00.000 – 00:00:01.000; ", many.RangeText);
        Assert.EndsWith("; …", many.RangeText);
        var window = fixture.Window(fixture.Open());
        window.UpdateLayout();
        Assert.Contains(merged.RangeText, Texts(window));
        return Task.CompletedTask;
    });

    private static ProjectQueueItem Saved(Fixture fixture, string name) => new()
    {
        Source = new ProjectSource { Path = fixture.Source }, OutputFilePath = Path.Combine(fixture.Folder, name),
        StartPosition = 0, EndPosition = 188, StartTime = 0, EndTime = 1
    };

    private static ListBox List(ExportQueueWindow window) => window.FindControl<ListBox>("ItemList")!;

    private static void Select(ListBox list, params ExportQueueItem[] items)
    {
        list.SelectedItems!.Clear();
        foreach (var item in items)
            list.SelectedItems.Add(item);
        Dispatcher.UIThread.RunJobs();
    }

    private static string[] Texts(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        return window.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible).Select(text => text.Text ?? "").ToArray();
    }

    /// <summary>主窗口与队列窗口都是真实窗口，导出任务与文件选择由测试代替。</summary>
    private sealed class Fixture(string folder, MainWindowViewModel main, MainWindow editor, QueueWindowDialogs dialogs,
        ClassicDesktopStyleApplicationLifetime lifetime)
    {
        public ClassicDesktopStyleApplicationLifetime Lifetime => lifetime;
        public string Folder => folder;
        public string Source => Path.Combine(folder, "source.ts");
        public MainWindow Editor => editor;
        public QueueWindowDialogs Dialogs => dialogs;

        public ExportQueueItem[] Add(params string[] names)
        {
            var items = names.Select(name => new ExportQueueItem
            {
                SourceFilePath = Source, SourceFileName = "source.ts", OutputFilePath = Path.Combine(folder, name), GeneratedFileName = name,
                StartTimeSeconds = 1, EndTimeSeconds = 2, StartPosition = 0, EndPosition = 188,
                // 来源不是真正的视频，换封装的条目不检查节目表。
                RemuxSettings = new RemuxExportSettings { Container = Path.GetExtension(name)[1..] }
            }).ToArray();
            foreach (var item in items)
                main.ExportQueue.Items.Add(item);
            return items;
        }

        public ExportQueueWindowViewModel Open()
        {
            main.OpenExportQueueCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            return main.ExportQueueWindow!;
        }

        public ExportQueueWindow Window(ExportQueueWindowViewModel queue) => (ExportQueueWindow)dialogs.Windows[queue];

        // 关掉指定窗口上的提示框；提示框属于其他窗口时失败。
        public void Answer(Window owner, object result)
        {
            Dispatcher.UIThread.RunJobs();
            owner.OwnedWindows.Single(window => window.IsVisible).Close(result);
        }
    }

    private static async Task RunAsync(Func<Fixture, MainWindowViewModel, Task> action)
    {
        var root = Directory.CreateTempSubdirectory("tscutter-queue-window-");
        try
        {
            File.WriteAllBytes(Path.Combine(root.FullName, "source.ts"), new byte[188]);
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
                // 与正常启动一样登记打开的窗口，提示框才能找到所属窗口。
                typeof(ClassicDesktopStyleApplicationLifetime).GetMethod("SubscribeGlobalEvents", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(lifetime, null);
                using var trackedWindows = lifetime;
                locale.SwitchLanguage("en-US");
                var manager = DispatchProxy.Create<IDialogManager, QueueWindowDialogs>();
                var dialogs = (QueueWindowDialogs)(object)manager;
                var main = new MainWindowViewModel(new DialogService(manager, viewModelFactory: type => Activator.CreateInstance(type)!),
                    new RemoveModeWorkflowTests.MemoryConfiguration())
                {
                    Project = { Recovery = { Store = new ProjectRecoveryStore(Path.Combine(root.FullName, "recovery"), AppInstanceIdentity.Current, _ => false) } }
                };
                var editor = new MainWindow { DataContext = main };
                dialogs.Windows[main] = editor;
                lifetime.MainWindow = editor;
                editor.Show();
                try { await action(new Fixture(root.FullName, main, editor, dialogs, lifetime), main); }
                finally
                {
                    lifetime.MainWindow = null;
                    main.ExportQueue.Items.Clear();
                    main.Project.SetPath(null);
                    foreach (var window in dialogs.Windows.Values.Reverse())
                        window.Close();
                }
                return true;
            }, CancellationToken.None);
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>用真实窗口显示队列和导出进度，记录每个对话框的所属窗口。</summary>
    public class QueueWindowDialogs : DispatchProxy
    {
        public Dictionary<INotifyPropertyChanged, Window> Windows { get; } = [];
        public List<(INotifyPropertyChanged? Owner, object Dialog)> Shown { get; } = [];
        public int ShowCount { get; private set; }
        public string? SavePath { get; set; }
        public string? FolderPath { get; set; }
        public object? LastPicker { get; private set; }
        public object? LastPickerOwner { get; private set; }
        internal Func<BatchTask, Task>? RunTask { get; set; }
        internal Func<BatchTask, CancellationToken, Task>? RunTaskWithToken { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "Show" when args![1] is ExportQueueWindowViewModel queue:
                    ShowCount++;
                    Assert.Null(args[0]);
                    Windows[queue] = new ExportQueueWindow { DataContext = queue };
                    Windows[queue].Show();
                    return null;
                case "FindViewByViewModel":
                    if (!Windows.TryGetValue((INotifyPropertyChanged)args![0]!, out var found))
                        return null;
                    var view = new ViewWrapper();
                    view.InitializeExisting((INotifyPropertyChanged)args[0]!, found);
                    return view;
                case "ShowFrameworkDialogAsync":
                    (LastPickerOwner, LastPicker) = (args![0], args[1]);
                    return Task.FromResult<object?>(args[1] is OpenFolderDialogSettings
                        ? FolderPath is null ? Array.Empty<IDialogStorageFolder>() : new IDialogStorageFolder[] { new DesktopDialogStorageFolder(FolderPath) }
                        : SavePath is null ? null : new DesktopDialogStorageFile(SavePath));
                case "ShowDialogAsync" when args![1] is OutputWindowViewModel output:
                    Shown.Add(((INotifyPropertyChanged?)args[0], output));
                    return ExportAsync(Windows[(INotifyPropertyChanged)args[0]!], output);
                case "ShowDialogAsync" when args![1] is BatchExportResultWindowViewModel result:
                    Shown.Add(((INotifyPropertyChanged?)args[0], result));
                    return Task.FromResult<bool?>(true);
                case "ShowDialogAsync" when args![1] is ExportPreparationWindowViewModel preparation:
                    return PreparationDialogManager.ObserveAsync(preparation);
                case "ShowDialogAsync" when args![1] is TsExportWarningViewModel warning:
                    Shown.Add(((INotifyPropertyChanged?)args[0], warning));
                    warning.Select(ProgramTablesChoice.Keep);
                    return Task.FromResult(warning.DialogResult);
                case "get_Logger":
                    return null;
                default:
                    throw new NotSupportedException(method.ToString());
            }
        }

        private async Task<bool?> ExportAsync(Window owner, OutputWindowViewModel output)
        {
            var token = ((CancellationTokenSource)typeof(OutputWindowViewModel).GetField("_cts", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(output)!).Token;
            output.RunBatchTaskAsync = task => RunTaskWithToken?.Invoke(task, token) ?? RunTask!(task);
            var window = new OutputWindow { DataContext = output };
            await window.ShowDialog(owner);
            return output.DialogResult;
        }
    }
}
