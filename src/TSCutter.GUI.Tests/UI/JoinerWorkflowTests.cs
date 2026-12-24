using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Classic.CommonControls.Dialogs;
using FFmpeg.AutoGen.Abstractions;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Splat;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Tests.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels;
using TSCutter.GUI.ViewModels.Editing;
using TSCutter.GUI.ViewModels.Preview;
using TSCutter.GUI.Views.Editing;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

[Collection("Avalonia UI")]
public sealed class JoinerWorkflowTests
{
    [Fact]
    public async Task NonModalQueueSharesItsOrderAcrossOpens()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(new LocalizationService());
            var first = new JoinerQueueItem(new JoinerEntry("first.ts", [new(new KeptBoundary(0, long.MinValue, -1), null)]));
            var second = new JoinerQueueItem(new JoinerEntry("second.ts", first.Entry.Ranges));
            JoinerQueue shared = [];
            var vm = new JoinerWindowViewModel(null!, shared);
            var window = new JoinerWindow { DataContext = vm };
            try
            {
                window.Show();
                Assert.Null(window.Owner);
                Assert.Equal("TS", vm.Container);
                Assert.False(vm.ExportCommand.CanExecute(null));
                var format = window.FindControl<ComboBox>("OutputContainer")!;
                var mp4 = new JoinerQueueItem(new JoinerEntry("clip.mp4", first.Entry.Ranges));
                shared.Add(mp4, JoinerPrecision.FrameAccurate);
                Dispatcher.UIThread.RunJobs();
                Assert.True(format.IsVisible);
                Assert.Equal("MP4", format.SelectedItem);
                format.SelectedItem = "MKV";
                Assert.Equal("MKV", vm.Container);
                shared.Clear();
                shared.Add(first, JoinerPrecision.KeyFrame);
                shared.Add(second, JoinerPrecision.FrameAccurate);
                Dispatcher.UIThread.RunJobs();

                var list = window.FindControl<ListBox>("EntryList")!;
                Assert.Same(first, list.SelectedItem);
                Assert.Equal("TS", vm.Container);
                Assert.False(vm.MoveUpCommand.CanExecute(null));
                vm.MoveDownCommand.Execute(null);
                Assert.Equal(new[] { second, first }, shared);
                Assert.Same(first, list.SelectedItem);
                Assert.False(vm.MoveDownCommand.CanExecute(null));
                Assert.Equal(new[] { 1, 2 }, shared.Select(item => item.Number));
                Assert.Equal("TS", Assert.Single(vm.Containers));
                Assert.False(format.IsVisible);
                vm.DuplicateSelectedCommand.Execute(null);
                Assert.NotSame(first, vm.SelectedEntry);
                Assert.Equal(first.Entry, vm.SelectedEntry!.Entry);
                Assert.Equal(3, vm.SelectedEntry.Number);
                vm.RemoveEntryCommand.Execute(null);
                shared.Add(mp4, JoinerPrecision.FrameAccurate);
                Assert.True(vm.HasContainerConflict);
                Assert.False(vm.InspectCommand.CanExecute(null));
                Assert.False(vm.ExportCommand.CanExecute(null));
                shared.Remove(mp4);
                Assert.False(vm.HasContainerConflict);
                Assert.Equal("TS", vm.Container);
            }
            finally { window.Close(); }

            var reopened = new JoinerWindowViewModel(null!, shared);
            try
            {
                Assert.Same(second, reopened.SelectedEntry);
                Assert.Equal(JoinerPrecision.KeyFrame, shared.Precision);
                reopened.SelectedEntry = first;
                reopened.RemoveEntryCommand.Execute(null);
                Assert.Same(second, Assert.Single(shared));
                Assert.Equal(JoinerPrecision.KeyFrame, shared.Precision);
                reopened.RemoveEntryCommand.Execute(null);
                shared.Add(second, JoinerPrecision.FrameAccurate);
                Assert.Equal(JoinerPrecision.FrameAccurate, shared.Precision);
            }
            finally { reopened.OnClosed(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task QueueHistoryRestoresSelectionSettingsAndOutputPositions()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            locale.SwitchLanguage("zh-CN");
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            var info = new JoinerSourceInfo("mp4", JoinerPrecision.FrameAccurate, 12, "h264", 1920, 1080, 25, []);
            var first = new JoinerQueueItem(new JoinerEntry("video.mp4", [new(new(0, 0, 0), new(1, 25, 100))]), info: info);
            var second = new JoinerQueueItem(new JoinerEntry("video.mp4", [new(new(10, 250, 900), null)]), info: info);
            JoinerQueue queue = [];
            queue.Add(first, info.DefaultPrecision);
            queue.Add(second, info.DefaultPrecision);
            var vm = new JoinerWindowViewModel(null!, queue);
            var window = new JoinerWindow { DataContext = vm };
            try
            {
                window.Show();
                var list = window.FindControl<ListBox>("EntryList")!;
                list.SelectedItem = second;
                vm.Container = "MKV";
                Assert.EndsWith("00:00:01.040 → 00:00:03.040", second.OutputRangeText);
                vm.MoveUpCommand.Execute(null);
                Assert.EndsWith("00:00:00.000 → 00:00:02.000", second.OutputRangeText);
                list.Focus();
                window.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.Meta);
                Assert.Same(second, queue[1]);
                Assert.Same(second, list.SelectedItem);
                window.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.Control | RawInputModifiers.Shift);
                Assert.Same(second, queue[0]);
                Assert.EndsWith("00:00:02.000 → 00:00:03.040", first.OutputRangeText);

                vm.ConfirmClearAsync = () => Task.FromResult(false);
                await vm.ClearQueueCommand.ExecuteAsync(null);
                Assert.Equal(2, queue.Count);
                vm.ConfirmClearAsync = () => Task.FromResult(true);
                await vm.ClearQueueCommand.ExecuteAsync(null);
                Assert.Empty(queue);
                vm.UndoCommand.Execute(null);
                Assert.Equal(JoinerPrecision.FrameAccurate, queue.Precision);
                Assert.Equal("MKV", vm.Container);
                Assert.Same(second, list.SelectedItem);
                vm.DuplicateSelectedCommand.Execute(null);
                Assert.False(vm.RedoCommand.CanExecute(null));
                Assert.EndsWith("00:00:04.000 → 00:00:05.040", first.OutputRangeText);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [NativeMediaFact("frameaccurate")]
    public async Task ExportCannotOverwriteASourceAddedDuringInspection()
    {
        var root = NativeTestEnvironment.FixtureDirectory("frameaccurate");
        var directory = Directory.CreateTempSubdirectory("tscutter-joiner-target-");
        var target = Path.Combine(directory.FullName, "later.mp4");
        File.Copy(Path.Combine(root, "h264.mp4"), target);
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        try
        {
            await session.Dispatch<bool>(async () =>
            {
                using var resolver = new ModernDependencyResolver();
                using var scope = resolver.WithResolver();
                var locale = new LocalizationService();
                locale.SwitchLanguage("zh-CN");
                Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
                var manager = DispatchProxy.Create<IDialogManager, RemoteExportWorkflowTests.BatchDialogs>();
                var dialogs = (RemoteExportWorkflowTests.BatchDialogs)(object)manager;
                dialogs.SavePath = target;
                var queue = new JoinerQueue();
                var vm = new JoinerWindowViewModel(new DialogService(manager), queue);
                var folderMemory = DialogFolderMemory.Shared;
                DialogFolderMemory.Shared = new DialogFolderMemory(new RemoveModeWorkflowTests.MemoryConfiguration().CurrentConfig);
                try
                {
                    await vm.AddPathsAsync([Path.Combine(directory.FullName, "missing.mp4"), Path.Combine(root, "h264.mp4")]);
                    Assert.True(vm.HasError);
                    var first = Assert.Single(queue);
                    vm.ConfirmInspectionAsync = _ => Task.FromResult(true);
                    var export = vm.ExportCommand.ExecuteAsync(null);
                    queue.Add(new JoinerQueueItem(first.Entry with { SourcePath = target }, info: first.Info), queue.Precision);
                    await export;
                    Assert.Equal(1, dialogs.SaveDialogCount);
                    Assert.True(vm.HasError, vm.StatusText);
                    Assert.Equal(LocalizationManager.Instance.String_MergeClips_OutputMatchesSource, vm.StatusText);
                    Assert.Null(vm.PendingOutput);
                }
                finally
                {
                    vm.OnClosed();
                    DialogFolderMemory.Shared = folderMemory;
                }
                return true;
            }, CancellationToken.None);
        }
        finally { directory.Delete(recursive: true); }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task PreflightShowsActualCutsWithoutApprovingOrChangingTheMarks()
    {
        var path = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.mp4");
        var frames = FrameAccurateExportTests.DecodeFrames(path);
        using var index = MediaClipIndex.Open(path);
        KeptBoundary Mark(int i) => new(index.Seconds(frames[i]), frames[i], -1);
        var range = new KeptRange(Mark(35), Mark(89));
        var entry = new JoinerEntry(path, [range], StreamIndices: [0]);
        var info = await JoinerExportService.ProbeSourceAsync(entry);
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            locale.SwitchLanguage("en-US");
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            JoinerQueue queue = [];
            queue.Add(new JoinerQueueItem(entry, info: info), JoinerPrecision.KeyFrame);
            var vm = new JoinerWindowViewModel(null!, queue);
            var confirmations = 0;
            var inspections = 0;
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(vm.StatusText) && vm.StatusText == LocalizationManager.Instance.String_Joiner_Inspecting)
                    inspections++;
            };
            string? confirmation = null;
            vm.ConfirmInspectionAsync = message =>
            {
                confirmations++;
                confirmation = message;
                return Task.FromResult(false);
            };
            try
            {
                Assert.Equal(new[] { "MP4", "MKV" }, vm.Containers);
                Assert.Equal(55 / info.FrameRate, queue[0].EstimatedDuration!.Value, 4);
                // 第一段入点需要调整；第二段出点正好是下一个 GOP 的起点，不应多报一帧偏移。
                var aligned = entry with { Ranges = [new(Mark(60), Mark(90))] };
                queue.Add(new JoinerQueueItem(aligned, info: info), JoinerPrecision.KeyFrame);
                await vm.InspectCommand.ExecuteAsync(null);
                Assert.False(vm.HasError, vm.StatusText);
                Assert.Contains(LocalizationManager.Instance.String_Joiner_CopyOnly, vm.InspectionSummary);
                Assert.Contains("Adjusted ranges: 1", vm.InspectionSummary);
                Assert.Contains("Marked ", vm.InspectionText);
                Assert.Contains("Item 2, range 1: " + JoinerText.FormatRange(Mark(60).Time, Mark(90).Time), vm.InspectionText);
                Assert.DoesNotContain(" ms", vm.InspectionText);
                Assert.Contains(LocalizationManager.Instance.String_CutMode_KeyFrame, vm.CutModeText);
                queue.Clear();
                Assert.Empty(vm.CutModeText);
                Assert.Empty(vm.InspectionText);
                queue.Add(new JoinerQueueItem(entry, info: info), JoinerPrecision.FrameAccurate);
                Assert.Contains(LocalizationManager.Instance.String_CutMode_FrameAccurate, vm.CutModeText);
                Assert.Equal(range, Assert.Single(queue[0].Entry.Ranges));
                await vm.InspectCommand.ExecuteAsync(null);
                Assert.Contains(LocalizationManager.Instance.String_Joiner_EncodeEdges, vm.InspectionSummary);
                Assert.Equal(0, confirmations);
                await vm.ExportCommand.ExecuteAsync(null);
                Assert.Equal(1, confirmations);
                Assert.StartsWith(LocalizationManager.Instance.String_Joiner_ConfirmTranscode, confirmation);
                Assert.False(vm.HasError, vm.StatusText);
                Assert.False(vm.IsBusy);
                Assert.Equal(LocalizationManager.Instance.String_Joiner_Cancelled, vm.StatusText);
                await vm.ExportCommand.ExecuteAsync(null);
                Assert.Equal(2, confirmations);
                Assert.Equal(2, inspections);
                Assert.True(vm.ShowDetails);
                await vm.InspectCommand.ExecuteAsync(null);
                Assert.Equal(3, inspections);
                vm.Container = "MKV";
                Assert.Empty(vm.InspectionSummary);
                var pending = vm.InspectCommand.ExecuteAsync(null);
                queue.Add(new JoinerQueueItem(entry, info: info), JoinerPrecision.KeyFrame);
                await pending;
                Assert.Empty(vm.InspectionText);
                Assert.Equal(JoinerPrecision.FrameAccurate, queue.Precision);
            }
            finally { vm.OnClosed(); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MainWindowDraftAppliesOnlyToTheQueueAndCanBeCancelled()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            locale.SwitchLanguage("zh-CN");
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            var info = new JoinerSourceInfo("mp4", JoinerPrecision.KeyFrame, 12, "h264", 1920, 1080, 25, []);
            var original = new JoinerQueueItem(new JoinerEntry("source.mp4", [new(new KeptBoundary(0, 0, 0), null)]), info: info);
            var main = RemoveModeWorkflowTests.CreateViewModel(new RemoveModeWorkflowTests.MemoryConfiguration());
            var shared = GetJoinerQueue(main);
            shared.Add(original, JoinerPrecision.KeyFrame);
            Assert.EndsWith("≈ 00:00:12.000", main.JoinerQueueText);
            var existing = new PickedClip { InFileInfo = new FileInfo(original.SourcePath), StartTime = 10, StartPts = 250 };
            main.Clips.Add(existing);
            main.SelectClip(existing);
            var vm = new JoinerWindowViewModel(null!, shared, main.BeginJoinerDraft);
            var editor = new TSCutter.GUI.Views.MainWindow { DataContext = main };
            var window = new JoinerWindow { DataContext = vm };
            try
            {
                editor.Show();
                var tabs = editor.FindControl<TabControl>("RightTabControl")!;
                tabs.SelectedIndex = 1;
                var save = editor.KeyBindings.Single(binding => binding.Gesture?.Key == Key.S);
                window.Show();
                var list = window.FindControl<ListBox>("EntryList")!;
                var editing = vm.EditRangesCommand.ExecuteAsync(null);
                Assert.False(window.IsVisible);
                Assert.False(main.OpenJoinerCommand.CanExecute(null));
                Assert.Contains("#1：source.mp4", main.JoinerEditText);
                Assert.True(main.IsEditingJoinerEntry);
                Assert.False(vm.ExportCommand.CanExecute(null));
                var draft = Assert.Single(main.Clips);
                Assert.NotSame(existing, draft);
                draft.EndTime = 1;
                draft.EndPosition = 20;
                draft.EndPts = 25;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(0, tabs.SelectedIndex);
                Assert.Contains(main.JoinerEditText, editor.Title);
                Assert.Equal("应用修改", main.ClipOutputText);
                Assert.Same(main.ApplyJoinerEditCommand, main.ClipOutputCommand);
                Assert.Same(main.ApplyJoinerEditCommand, save.Command);
                Assert.True(save.Command!.CanExecute(null));
                save.Command.Execute(null);
                await editing;
                Assert.Equal(1, tabs.SelectedIndex);
                Assert.Same(main.SaveIncludedClipCommand, main.ClipOutputCommand);
                Assert.Same(main.ClipOutputCommand, save.Command);

                var updated = Assert.Single(shared);
                Assert.True(window.IsVisible);
                Assert.Same(updated, list.SelectedItem);
                Assert.True(main.OpenJoinerCommand.CanExecute(null));
                Assert.NotSame(original, updated);
                Assert.Equal(25, Assert.Single(updated.Entry.Ranges).End!.Value.Pts);
                Assert.EndsWith("≈ 00:00:01.040", main.JoinerQueueText);
                Assert.EndsWith("00:00:01.040", vm.QueueSummary);
                Assert.Same(existing, Assert.Single(main.Clips));
                Assert.Same(existing, main.SelectedClip);

                editing = vm.EditRangesCommand.ExecuteAsync(null);
                Assert.Single(main.Clips).EndPts = 50;
                // 无头测试环境无法确认更换源文件，必须保留当前草稿。
                Assert.False(await main.ConfirmProjectReplacementAsync());
                Assert.True(main.IsEditingJoinerEntry);
                Assert.Equal(50, Assert.Single(main.Clips).EndPts);
                await main.CancelJoinerEditCommand.ExecuteAsync(null);
                Assert.True(main.IsEditingJoinerEntry);
                Assert.Single(main.Clips).EndPts = 25;
                await main.CancelJoinerEditCommand.ExecuteAsync(null);
                Assert.False(main.IsEditingJoinerEntry);
                await editing;
                Assert.True(window.IsVisible);
                Assert.Same(updated, list.SelectedItem);
                Assert.Same(updated, Assert.Single(shared));
                Assert.Same(existing, Assert.Single(main.Clips));

                vm.DuplicateSelectedCommand.Execute(null);
                Assert.EndsWith("≈ 00:00:02.080", main.JoinerQueueText);
                shared[1] = new JoinerQueueItem(updated.Entry, info: info with { FrameRate = 0 });
                Assert.DoesNotContain("≈", main.JoinerQueueText);
                shared.Move(1, 0);
                Assert.EndsWith("— → —", updated.OutputRangeText);
                shared.RemoveAt(0);
                Assert.EndsWith("00:00:00.000 → 00:00:01.040", updated.OutputRangeText);
                Assert.EndsWith("≈ 00:00:01.040", main.JoinerQueueText);
            }
            finally
            {
                main.CancelJoinerDraft();
                main.Close();
                editor.Close();
                window.Close();
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task DoubleClickRestoresTheSelectedEntryWhenOpeningFails()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(new LocalizationService());
            JoinerQueue queue = [];
            var entry = new JoinerEntry("first.ts", [new(new KeptBoundary(0, long.MinValue, -1), null)]);
            queue.Add(new JoinerQueueItem(entry), JoinerPrecision.KeyFrame);
            queue.Add(new JoinerQueueItem(entry with { SourcePath = "second.ts" }), queue.Precision);
            var opening = new TaskCompletionSource<JoinerQueueItem?>();
            var vm = new JoinerWindowViewModel(null!, queue, _ => opening.Task);
            var window = new JoinerWindow { DataContext = vm };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var list = window.FindControl<ListBox>("EntryList")!;
                var row = list.ContainerFromIndex(1)!;
                var point = row.TranslatePoint(new Point(50, row.Bounds.Height / 2), window)!.Value;
                for (var i = 0; i < 2; i++)
                {
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                }
                Assert.False(window.IsVisible);
                opening.SetException(new FileNotFoundException("second.ts"));
                await vm.EditRangesCommand.ExecutionTask!;
                Assert.True(window.IsVisible);
                Assert.True(vm.HasError);
                Assert.NotEmpty(vm.StatusText);
                Assert.Same(queue[1], list.SelectedItem);
                Assert.True(vm.EditRangesCommand.CanExecute(null));
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task BusyCloseSerializesDialogsAndCancelsOnlyWhenConfirmed()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(new LocalizationService());
            using var cancellation = new CancellationTokenSource();
            var vm = new JoinerWindowViewModel(null!, []) { IsBusy = true };
            typeof(JoinerWindowViewModel).GetField("_operation", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(vm, cancellation);
            var window = new JoinerWindow { DataContext = vm };
            try
            {
                window.Show();
                window.Close();
                var confirm = Assert.IsType<MessageBox>(Assert.Single(window.OwnedWindows).Content);
                var waitingExport = vm.ModalGate.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(waitingExport.IsCompleted);
                confirm.PickOption(MessageBoxResult.No);
                Assert.True(await waitingExport);
                vm.ModalGate.Release();
                Assert.True(window.IsVisible);
                Assert.False(cancellation.IsCancellationRequested);

                window.Close();
                Assert.IsType<MessageBox>(Assert.Single(window.OwnedWindows).Content).PickOption(MessageBoxResult.Yes);
                Dispatcher.UIThread.RunJobs();
                Assert.True(cancellation.IsCancellationRequested);
                Assert.True(window.IsVisible);
                vm.IsBusy = false;
                Dispatcher.UIThread.RunJobs();
                Assert.False(window.IsVisible);
            }
            finally
            {
                vm.IsBusy = false;
                foreach (var owned in window.OwnedWindows.ToArray())
                    owned.Close();
                Dispatcher.UIThread.RunJobs();
                window.Close();
            }
            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("en-US", "Seam verification passed", "Verification passed. The frames at the seam match the originals.")]
    [InlineData("zh-CN", "接缝验证通过", "接缝验证通过，画面与原片一致。")]
    [InlineData("zh-TW", "接縫驗證通過", "接縫驗證通過，畫面與原片一致。")]
    public async Task VerifiedSeamsAreReportedButOnlyChangesNeedConfirmation(string language, string summary, string result)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            locale.SwitchLanguage(language);
            var notice = new JoinerVideoSeamVerifiedNotice("next.ts", "previous.ts", 12, 3, AVCodecID.AV_CODEC_ID_AVS2, "verification-id");
            var inspection = new JoinerExportInspection(false, [notice], []);
            var vm = new JoinerWindowViewModel(null!, []);
            var window = new JoinerWindow { DataContext = vm };
            try
            {
                window.Show();
                var strings = LocalizationManager.Instance;
                Assert.Contains(summary, JoinerText.FormatSummary(inspection, 0));
                var detail = JoinerText.FormatNotice(notice);
                Assert.EndsWith(result, detail);
                Assert.Contains("AVS2", detail);
                Assert.Contains("previous.ts", detail);
                Assert.Contains("next.ts", detail);

                var verified = vm.ConfirmInspectionIfNeededAsync(inspection, []);
                Assert.Empty(window.OwnedWindows);
                Assert.True(await verified);

                const string adjustment = "00:00:01.100 → 00:00:02.000";
                var adjusted = vm.ConfirmInspectionIfNeededAsync(inspection, [adjustment]);
                var box = Assert.IsType<MessageBox>(Assert.Single(window.OwnedWindows).Content);
                var message = Assert.IsType<string>(box.Text);
                Assert.StartsWith(strings.String_Joiner_ConfirmAdjusted, message);
                Assert.Contains(adjustment, message);
                Assert.DoesNotContain("previous.ts", message);
                box.PickOption(MessageBoxResult.Yes);
                Assert.True(await adjusted);
                Assert.Empty(window.OwnedWindows);

                var boundary = new JoinerVideoBoundaryNotice("source.mp4");
                var sourceAudio = new JoinerAudioFormat(AVCodecID.AV_CODEC_ID_AAC, 44100, 2, 3, 1, 1024, "");
                var targetAudio = new JoinerAudioFormat(AVCodecID.AV_CODEC_ID_AC3, 48000, 6, 0x60f, -1, 1536, "");
                var audio = new JoinerAudioPatchNotice("patch.mp4", 1, 0, 1, sourceAudio,
                    new JoinerAudioTarget(1, 0, 1, targetAudio, 384000), 90000);
                var encoding = new JoinerExportInspection(true, [notice, boundary, audio], []);
                var encodingConfirmation = vm.ConfirmInspectionIfNeededAsync(encoding, [adjustment]);
                var encodingBox = Assert.IsType<MessageBox>(Assert.Single(window.OwnedWindows).Content);
                var encodingMessage = Assert.IsType<string>(encodingBox.Text);
                Assert.StartsWith(strings.String_Joiner_ConfirmTranscodeAndAdjusted, encodingMessage);
                Assert.Contains(adjustment, encodingMessage);
                Assert.DoesNotContain("previous.ts", encodingMessage);
                Assert.Contains("source.mp4", encodingMessage);
                Assert.Contains("patch.mp4", encodingMessage);
                Assert.Contains("44100 Hz", encodingMessage);
                Assert.Contains("48000 Hz", encodingMessage);
                Assert.Contains(strings.String_Joiner_Notice_ChannelMap, encodingMessage);
                Assert.Contains("5.1", JoinerText.FormatSummary(encoding, 1));
                var boundaryText = language switch
                {
                    "zh-CN" => "剪辑边界",
                    "zh-TW" => "剪輯邊界",
                    _ => "cut points"
                };
                Assert.Contains(boundaryText, encodingMessage);
                encodingBox.PickOption(MessageBoxResult.No);
                Assert.False(await encodingConfirmation);
            }
            finally
            {
                foreach (var owned in window.OwnedWindows.ToArray())
                    owned.Close();
                window.Close();
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Avs2SeamFailureUsesTheCurrentLanguage()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            var failure = JoinerExportFailure.WithJoinerError(new InvalidDataException("raw decoder diagnostic"),
                JoinerExportError.UnsafeAvs2Splice, "cut2.ts");
            locale.SwitchLanguage("zh-CN");
            var chinese = JoinerText.FormatError(failure);
            Assert.Contains("cut2.ts", chinese);
            Assert.Contains("关键帧", chinese);
            Assert.DoesNotContain("raw decoder diagnostic", chinese);
            locale.SwitchLanguage("zh-TW");
            Assert.Contains("關鍵影格", JoinerText.FormatError(failure));
            locale.SwitchLanguage("en-US");
            Assert.Contains("keyframe", JoinerText.FormatError(failure));
        }, CancellationToken.None);
    }

    private static JoinerQueue GetJoinerQueue(MainWindowViewModel vm) => (JoinerQueue)typeof(MainWindowViewModel)
        .GetField("_joinerEntries", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;

    private static async Task<string> WaitForQueueDurationAsync(MainWindowViewModel vm, int count)
    {
        var status = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(vm.JoinerQueueText) && vm.JoinerQueueCount == count && vm.JoinerQueueText.Contains('≈'))
                status.TrySetResult(vm.JoinerQueueText);
        }

        vm.PropertyChanged += OnChanged;
        try { return await status.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { vm.PropertyChanged -= OnChanged; }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task JoinerOnlyProjectRestoresIntoOpenWindowAndTracksUnsavedChanges()
    {
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.mp4");
        var directory = Directory.CreateTempSubdirectory("tscutter-joiner-project-");
        var path = Path.Combine(directory.FullName, "joiner.tscut");
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        try
        {
            await session.Dispatch<bool>(async () =>
            {
                using var resolver = new ModernDependencyResolver();
                using var scope = resolver.WithResolver();
                Locator.CurrentMutable.RegisterConstant<ILocalizationService>(new LocalizationService());
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var author = RemoveModeWorkflowTests.CreateViewModel(new RemoveModeWorkflowTests.MemoryConfiguration());
                var editor = RemoveModeWorkflowTests.CreateViewModel(new RemoveModeWorkflowTests.MemoryConfiguration());
                var queue = GetJoinerQueue(author);
                var loaded = GetJoinerQueue(editor);
                var joiner = new JoinerWindowViewModel(null!, loaded);
                var window = new JoinerWindow { DataContext = joiner };
                try
                {
                    window.Show();
                    // MP4 比 MKV 多一条字幕轨。只选两者共有的视频轨，验证重新预检时仍沿用工程中保存的选轨设置。
                    var entry = new JoinerEntry(source, [new(new(0, long.MinValue, -1), null)], StreamIndices: [0]);
                    queue.Add(new JoinerQueueItem(entry), JoinerPrecision.KeyFrame);
                    queue.Add(new JoinerQueueItem(entry with { SourcePath = Path.ChangeExtension(source, ".mkv") }), queue.Precision);
                    queue.Add(new JoinerQueueItem(entry), queue.Precision);
                    queue.PreferredContainer = "MKV";
                    Assert.True(author.HasUnsavedProjectChanges);
                    Assert.True(author.SaveProjectCommand.CanExecute(null));
                    typeof(MainWindowViewModel).GetField("_projectPath", flags)!.SetValue(author, path);
                    await author.SaveProjectCommand.ExecuteAsync(null);
                    Assert.False(author.HasUnsavedProjectChanges);

                    var open = typeof(MainWindowViewModel).GetMethod("OpenProjectCoreAsync", flags)!
                        .CreateDelegate<Func<string?, string?, Task<bool>>>(editor);
                    joiner.InspectionText = "previous report";
                    var restoredStatus = WaitForQueueDurationAsync(editor, queue.Count);
                    Assert.True(await open(path, null));
                    var status = await restoredStatus;
                    Assert.EndsWith($"≈ {JoinerQueueItem.FormatDuration(loaded.Sum(item => item.Info!.Duration))}", status);
                    Assert.False(editor.HasUnsavedProjectChanges);
                    await RemoveModeWorkflowTests.Settle();
                    Assert.Equal(queue.Select(item => item.SourcePath), loaded.Select(item => item.SourcePath));
                    Assert.Same(loaded[0], window.FindControl<ListBox>("EntryList")!.SelectedItem);
                    Assert.Equal("MKV", window.FindControl<ComboBox>("OutputContainer")!.SelectedItem);
                    Assert.Equal(JoinerPrecision.KeyFrame, loaded.Precision);
                    Assert.Empty(joiner.InspectionText);
                    await joiner.InspectCommand.ExecuteAsync(null);
                    Assert.False(joiner.HasError, joiner.StatusText);
                    Assert.NotEmpty(joiner.InspectionSummary);
                    Assert.False(editor.HasUnsavedProjectChanges);
                    Assert.False(joiner.UndoCommand.CanExecute(null));
                    joiner.Container = "MP4";
                    Assert.True(editor.HasUnsavedProjectChanges);
                    joiner.UndoCommand.Execute(null);
                    Assert.Equal("MKV", joiner.Container);
                    Assert.False(editor.HasUnsavedProjectChanges);
                    loaded.Move(1, 0);
                    Assert.True(editor.HasUnsavedProjectChanges);
                    Assert.False(await open(path, null)); // 无头测试环境无法确认覆盖操作，必须保留未保存的队列。
                    Assert.Equal(queue[1].SourcePath, loaded[0].SourcePath);
                    loaded.Move(0, 1);
                    Assert.False(editor.HasUnsavedProjectChanges);
                    loaded[0] = new JoinerQueueItem(entry with { Ranges = [new(new(1, long.MinValue, -1), null)] });
                    Assert.True(editor.HasUnsavedProjectChanges);
                    loaded.Clear();
                    Assert.True(editor.SaveProjectCommand.CanExecute(null));
                    await editor.SaveProjectCommand.ExecuteAsync(null);
                    Assert.Empty((await CutterProjectService.LoadAsync(path)).Joiner!.Entries);
                    Assert.False(editor.HasUnsavedProjectChanges);
                }
                finally
                {
                    window.Close();
                    author.Close();
                    editor.Close();
                }
                return true;
            }, CancellationToken.None);
        }
        finally { directory.Delete(recursive: true); }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task MainSelectionIsQueuedOnceAndEditedWithActualFramePts()
    {
        var path = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.mp4");
        var frames = FrameAccurateExportTests.DecodeFrames(path);
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            locale.SwitchLanguage("en-US");
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            var vm = RemoveModeWorkflowTests.CreateViewModel(new RemoveModeWorkflowTests.MemoryConfiguration());
            const BindingFlags privateMembers = BindingFlags.Instance | BindingFlags.NonPublic;
            var entries = GetJoinerQueue(vm);
            try
            {
                vm.VideoPath = path;
                Assert.True(await (Task<bool>)typeof(MainWindowViewModel).GetMethod("LoadVideoAsync", privateMembers)!.Invoke(vm, [null])!);
                typeof(MainWindowViewModel).GetMethod("ApplyCutMode", privateMembers)!.Invoke(vm, [ClipCutMode.FrameAccurate]);
                Assert.False(vm.AddToJoinerCommand.CanExecute(null));
                var later = new PickedClip { InFileInfo = new FileInfo(path), StartTime = 3, StartPts = frames[75] };
                var earlier = new PickedClip { InFileInfo = new FileInfo(path), StartTime = 0, StartPts = frames[0],
                    EndTime = 2, EndPts = frames[50], EndPosition = 300, EndFramePosition = 250 };
                vm.Clips.Add(later);
                vm.Clips.Add(earlier);
                earlier.IsSelected = false;
                vm.SelectClip(later);
                Assert.Equal(LocalizationManager.Instance.String_Joiner_AddOneToQueue, vm.AddToJoinerMenuText);
                await vm.AddToJoinerCommand.ExecuteAsync(null);
                Assert.Single(Assert.Single(entries).Entry.Ranges);
                // 无法弹窗确认时，不应将剪辑模式不同的片段直接加入现有队列。
                typeof(MainWindowViewModel).GetMethod("ApplyCutMode", privateMembers)!.Invoke(vm, [ClipCutMode.KeyFrame]);
                Assert.True(vm.AddToJoinerCommand.CanExecute(null));
                await vm.AddToJoinerCommand.ExecuteAsync(null);
                Assert.Single(entries);
                typeof(MainWindowViewModel).GetMethod("ApplyCutMode", privateMembers)!.Invoke(vm, [ClipCutMode.FrameAccurate]);
                vm.SelectAllClipsCommand.Execute(null);
                Assert.Equal(string.Format(LocalizationManager.Instance.String_Joiner_AddMultipleToQueue, 2), vm.AddToJoinerMenuText);
                // 即使不打开合并窗口，状态栏也应显示两个条目的预计总时长。
                var status = WaitForQueueDurationAsync(vm, 2);
                await vm.AddToJoinerCommand.ExecuteAsync(null);
                Assert.Empty(vm.ExportQueue);
                Assert.Equal(path, vm.VideoPath);
                Assert.Equal(JoinerPrecision.FrameAccurate, entries.Precision);
                var text = await status;
                var info = Assert.IsType<JoinerSourceInfo>(entries[0].Info);
                Assert.Equal(JoinerPrecision.FrameAccurate, info.DefaultPrecision);
                var total = 2 * (info.Duration - 3) + 2 + 1 / info.FrameRate;
                Assert.EndsWith($"≈ {JoinerQueueItem.FormatDuration(total)}", text);

                var prepareSource = typeof(MainWindowViewModel).GetMethod("OpenJoinerEditSourceAsync", privateMembers)!
                    .CreateDelegate<Func<string, PreviewStreamSelection?, Task<bool>>>(vm);
                var missing = Path.Combine(Path.GetDirectoryName(path)!, $"missing-{Guid.NewGuid():N}.ts");
                var otherSource = Path.ChangeExtension(path, ".ts");
                Assert.NotNull(await Record.ExceptionAsync(() => prepareSource(missing, null)));
                // 无法弹窗确认更换源文件时，应保留主窗口中未保存的片段。
                Assert.False(await prepareSource(otherSource, null));
                Assert.Equal(path, vm.VideoPath);
                Assert.Same(earlier, vm.Clips[1]);

                var edit = vm.BeginJoinerDraft(entries[1]);
                var summary = vm.SelectedClipsSummaryStr;
                Assert.Contains(entries[1].DurationText, summary);
                vm.SelectClip(vm.Clips[0]);
                Assert.Equal(summary, vm.SelectedClipsSummaryStr);
                Assert.Empty(vm.SelectedClipEstimatedSizeStr);
                Assert.Same(vm.ApplyJoinerEditCommand, vm.ClipOutputCommand);
                Assert.False(vm.SaveProjectCommand.CanExecute(null));
                Assert.False(vm.AddToQueueCommand.CanExecute(null));
                await (Task)typeof(MainWindowViewModel).GetMethod("JumpToTimeAsync", privateMembers)!.Invoke(vm, [frames[17]])!;
                Assert.True(vm.MarkClipEndCommand.CanExecute(null));
                await vm.MarkClipEndCommand.ExecuteAsync(null);
                Assert.Equal(frames[17], vm.SelectedClip!.EndPts);
                Assert.Equal(frames[50], entries[1].Entry.Ranges[0].End!.Value.Pts);
                Assert.True(vm.UndoCommand.CanExecute(null));
                vm.UndoCommand.Execute(null);
                await vm.CancelJoinerEditCommand.ExecuteAsync(null);
                Assert.False(vm.IsEditingJoinerEntry);
                Assert.Null(await edit);
                Assert.Same(earlier, vm.Clips[1]);
                Assert.False(vm.UndoCommand.CanExecute(null));

                vm.Clips.Clear();
                Assert.True(await prepareSource(otherSource, null));
                Assert.Equal(otherSource, vm.VideoPath);
                Assert.True(vm.IsVideoInitialized);
            }
            finally { vm.Close(); }

            Assert.Equal(2, entries.Count);
            var queued = entries[1];
            Assert.Equal(new[] { frames[0], frames[75] }, queued.Entry.Ranges.Select(range => range.Start.Pts));
            Assert.Equal(250, queued.Entry.Ranges[0].End!.Value.Position);
            Assert.Null(queued.Entry.Ranges[1].End);

            JoinerQueue previewQueue = [];
            previewQueue.Add(queued, entries.Precision);
            previewQueue.Add(entries[0], entries.Precision);
            var joiner = new JoinerWindowViewModel(null!, previewQueue);
            try
            {
                var preview = await joiner.PrepareSeamPreviewAsync();
                Assert.True(preview.HasValue, joiner.StatusText);
                var (seams, initialIndex) = preview.Value;
                Assert.Equal(0, initialIndex);
                Assert.Equal(2, seams.Length);
                Assert.Same(queued, seams[0].BeforeItem);
                Assert.Same(queued, seams[0].AfterItem);
                Assert.Same(entries[0], seams[1].AfterItem);

                using var index = MediaClipIndex.Open(path);
                using var internalSeamReader = new JoinerWindowViewModel.SeamPreview(seams[0], CancellationToken.None);
                var internalSeam = await internalSeamReader.CaptureAsync();
                Assert.Equal(index.Seconds(frames[50]), internalSeam.Before.Seconds);
                Assert.Equal(index.Seconds(frames[75]), internalSeam.After.Seconds);
                Assert.NotEmpty(internalSeam.Before.Data);
                Assert.NotEmpty(internalSeam.After.Data);
                using var crossEntrySeamReader = new JoinerWindowViewModel.SeamPreview(seams[1], CancellationToken.None);
                var crossEntrySeam = await crossEntrySeamReader.CaptureAsync();
                Assert.Equal(index.Seconds(frames[^1]), crossEntrySeam.Before.Seconds);
                Assert.Equal(index.Seconds(frames[75]), crossEntrySeam.After.Seconds);

                joiner.Entries.RemoveAt(1);
                var overlapping = queued.Entry.Ranges[0];
                joiner.Entries[0] = new JoinerQueueItem(queued.Entry with { Ranges = [overlapping, overlapping] });
                Assert.True(joiner.CanPreviewSeam);
                Assert.Null(await joiner.PrepareSeamPreviewAsync());
                Assert.Equal(LocalizationManager.Instance.String_Joiner_NoSeam, joiner.StatusText);
            }
            finally { joiner.OnClosed(); }
            return true;
        }, CancellationToken.None);
    }
}
