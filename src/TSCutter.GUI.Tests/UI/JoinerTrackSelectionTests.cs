using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Splat;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.ViewModels.Editing;
using TSCutter.GUI.Views.Editing;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

/// <summary>片段拼接窗口中手动选择轨道：出错后的入口、选择窗口、撤销与工程保存。</summary>
[Collection("Avalonia UI")]
public sealed class JoinerTrackSelectionTests
{
    private static readonly KeptRange[] WholeFile = [new(new KeptBoundary(0, long.MinValue, -1), null)];

    [NativeMediaFact("remux")]
    public Task ChoiceAppliesToEveryClipOfTheFile() => RunAsync(async (source, copy, queue, joiner, window, dialogs) =>
    {
        queue.Add(new JoinerQueueItem(new(source, WholeFile, ExcludedStreamPids: [0x103])), JoinerPrecision.KeyFrame);
        queue.Add(new JoinerQueueItem(new(copy, WholeFile, ExcludedStreamPids: [0x101])), JoinerPrecision.KeyFrame);
        queue.Add(new JoinerQueueItem(new(copy, WholeFile, ExcludedStreamPids: [0x101])), JoinerPrecision.KeyFrame);
        joiner.SelectedEntry = queue[0];
        Assert.False(joiner.ChooseTracksCommand.CanExecute(null));
        var button = window.FindControl<Button>("ChooseUnmatchedTracks")!;
        Assert.False(button.IsVisible);
        await joiner.InspectCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(joiner.HasError);
        Assert.Same(queue[1], joiner.SelectedEntry);
        Assert.Same(queue[1], joiner.UnmatchedEntry);
        Assert.True(button.IsVisible);

        // 取消选择时队列和错误提示都不变。
        var before = queue.ToArray();
        dialogs.OnShown = dialog => dialog.CancelCommand.Execute(null);
        button.Command!.Execute(button.CommandParameter);
        await WaitAsync(() => dialogs.Shown == 1 && !queue.IsEditing);
        Assert.Equal(before, queue);
        Assert.True(button.IsVisible);

        dialogs.OnShown = dialog =>
        {
            Assert.Equal(2, dialog.Rows.Count);
            Assert.All(dialog.Rows, row => Assert.Null(row.Selected));
            Assert.Contains("PID 0x0101", dialog.Rows[0].OutputText);
            Assert.Equal([0x102, 0x103, null], dialog.Rows[0].Choices.Select(choice => choice.Id));
            Assert.False(dialog.ConfirmCommand.CanExecute(null));
            dialog.Rows[0].Selected = dialog.Rows[0].Choices[0];
            dialog.Rows[1].Selected = dialog.Rows[1].Choices[0];
            // 同一条轨道只能选一次，先选的一行清空。
            Assert.Null(dialog.Rows[0].Selected);
            Assert.False(dialog.IsComplete);
            Assert.False(dialog.ConfirmCommand.CanExecute(null));
            Assert.Empty(dialog.UnusedText);
            dialog.Rows[0].Selected = dialog.Rows[0].Choices[1];
            Assert.Empty(dialog.UnusedText);
            Assert.True(dialog.IsComplete);
            Assert.False(dialog.OmitsOutput);
            dialog.ConfirmCommand.Execute(null);
        };
        await joiner.ChooseTracksCommand.ExecuteAsync(joiner.UnmatchedEntry);
        Dispatcher.UIThread.RunJobs();
        Assert.False(joiner.HasError, joiner.StatusText);
        Assert.False(button.IsVisible);
        Assert.Same(before[0], queue[0]);
        Assert.Same(queue[1], joiner.SelectedEntry);
        Assert.All(queue.Skip(1), item => Assert.Equal([new(0x101, 0x103), new(0x102, 0x102)], item.Entry.TrackPairing!.Pairs));
        await joiner.InspectCommand.ExecuteAsync(null);
        Assert.False(joiner.HasError, joiner.StatusText);

        // 工程保存后重新打开，选择仍然有效；移动首个条目后不再适用，不写入工程。
        var saved = queue.Capture()!;
        JoinerQueue restored = [];
        restored.Restore(saved);
        Assert.Null(restored[0].Entry.TrackPairing);
        Assert.Equal(queue[1].Entry.TrackPairing!.Pairs, restored[1].Entry.TrackPairing!.Pairs);
        await JoinerExportService.InspectAsync(restored.Select(item => item.Entry).ToArray(), JoinerPrecision.KeyFrame, "ts");
        restored.StopProbing();
        queue.Move(0, 2);
        Assert.All(queue.Capture()!.Entries, item => Assert.Null(item.TrackPairs));
        joiner.UndoCommand.Execute(null);

        // 一次撤销恢复两个条目。
        joiner.UndoCommand.Execute(null);
        Assert.Equal(before, queue);
    });

    [NativeMediaFact("remux")]
    public Task OmittedOutputIsLeftOutOfEveryFile() => RunAsync(async (source, copy, queue, joiner, _, dialogs) =>
    {
        // 首个文件与其重复条目有三条音轨，最后一个文件只有两条。
        queue.Add(new JoinerQueueItem(new(source, WholeFile)), JoinerPrecision.KeyFrame);
        queue.Add(new JoinerQueueItem(new(source, WholeFile)), JoinerPrecision.KeyFrame);
        queue.Add(new JoinerQueueItem(new(copy, WholeFile, ExcludedStreamPids: [0x101])), JoinerPrecision.KeyFrame);
        var before = queue.ToArray();
        await joiner.InspectCommand.ExecuteAsync(null);
        Assert.Same(queue[2], joiner.UnmatchedEntry);
        dialogs.OnShown = dialog =>
        {
            Assert.Equal(3, dialog.Rows.Count);
            dialog.Rows[0].Selected = dialog.Rows[0].Choices[^1];
            Assert.True(dialog.OmitsOutput);
            dialog.Rows[1].Selected = dialog.Rows[1].Choices[0];
            dialog.Rows[2].Selected = dialog.Rows[2].Choices[1];
            dialog.ConfirmCommand.Execute(null);
        };
        await joiner.ChooseTracksCommand.ExecuteAsync(joiner.UnmatchedEntry);
        Assert.False(joiner.HasError, joiner.StatusText);
        Assert.Equal([0x101], queue[0].Entry.ExcludedStreamPids!);
        Assert.Equal(2, queue[0].Info!.Audio.Length);
        await joiner.InspectCommand.ExecuteAsync(null);
        Assert.False(joiner.HasError, joiner.StatusText);
        joiner.UndoCommand.Execute(null);
        Assert.Equal(before, queue);
    });

    [NativeMediaFact("remux")]
    public Task OmittedOutputOfOrdinaryFilesIsRecordedByStreamIndex() => RunAsync(async (source, copy, queue, joiner, _, dialogs) =>
    {
        // 首个文件有两条音轨和一条字幕，第二个文件缺少第一条音轨。
        queue.Add(new JoinerQueueItem(new(source, WholeFile)), JoinerPrecision.KeyFrame);
        queue.Add(new JoinerQueueItem(new(copy, WholeFile, StreamIndices: [0, 2, 3])), JoinerPrecision.KeyFrame);
        await joiner.InspectCommand.ExecuteAsync(null);
        Assert.Same(queue[1], joiner.UnmatchedEntry);
        dialogs.OnShown = dialog =>
        {
            Assert.Equal([null, 2, 3], dialog.Rows.Select(row => row.Selected?.Id));
            dialog.Rows[0].Selected = dialog.Rows[0].Choices[^1];
            dialog.ConfirmCommand.Execute(null);
        };
        await joiner.ChooseTracksCommand.ExecuteAsync(joiner.UnmatchedEntry);
        Assert.False(joiner.HasError, joiner.StatusText);
        Assert.Equal([2, 3], queue[0].Entry.StreamIndices!);
        await joiner.InspectCommand.ExecuteAsync(null);
        Assert.False(joiner.HasError, joiner.StatusText);

        JoinerQueue restored = [];
        restored.Restore(queue.Capture()!);
        await JoinerExportService.InspectAsync(restored.Select(item => item.Entry).ToArray(), JoinerPrecision.KeyFrame, "mkv");
        restored.StopProbing();
    }, "multi.mkv");

    [NativeMediaFact("remux")]
    public Task FirstFileWithoutAudioNeedsOnlyAConfirmation() => RunAsync(async (source, copy, queue, joiner, _, dialogs) =>
    {
        queue.Add(new JoinerQueueItem(new(source, WholeFile, ExcludedStreamPids: [0x101, 0x102, 0x103])), JoinerPrecision.KeyFrame);
        queue.Add(new JoinerQueueItem(new(copy, WholeFile)), JoinerPrecision.KeyFrame);
        joiner.SelectedEntry = queue[1];
        dialogs.OnShown = dialog =>
        {
            Assert.False(dialog.HasRows);
            Assert.Contains("0x0103", dialog.UnusedText);
            dialog.ConfirmCommand.Execute(null);
        };
        await joiner.ChooseTracksCommand.ExecuteAsync(null);
        await joiner.InspectCommand.ExecuteAsync(null);
        Assert.False(joiner.HasError, joiner.StatusText);
    });

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
            await Task.Delay(20);
        Assert.True(condition());
    }

    private static async Task RunAsync(Func<string, string, JoinerQueue, JoinerWindowViewModel, JoinerWindow, TrackDialogManager, Task> action,
        string fixture = "channel-merge.ts")
    {
        var directory = Directory.CreateTempSubdirectory("tscutter-joiner-choice-");
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        try
        {
            await session.Dispatch<bool>(async () =>
            {
                using var resolver = new ModernDependencyResolver();
                using var scope = resolver.WithResolver();
                new App().Initialize();
                var locale = new LocalizationService();
                locale.SwitchLanguage("en-US");
                Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
                var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), fixture);
                var copy = Path.Combine(directory.FullName, "copy" + Path.GetExtension(fixture));
                File.Copy(source, copy);
                var manager = DispatchProxy.Create<IDialogManager, TrackDialogManager>();
                JoinerQueue queue = [];
                var joiner = new JoinerWindowViewModel(
                    new DialogService(manager, viewModelFactory: type => Locator.Current.GetService(type)), queue);
                var window = new JoinerWindow { DataContext = joiner };
                try
                {
                    window.Show();
                    await action(source, copy, queue, joiner, window, (TrackDialogManager)(object)manager);
                }
                finally
                {
                    queue.StopProbing();
                    window.Close();
                }
                return true;
            }, CancellationToken.None);
        }
        finally { directory.Delete(recursive: true); }
    }

    public class TrackDialogManager : DispatchProxy
    {
        public int Shown { get; private set; }
        public Action<JoinerTracksViewModel>? OnShown { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name != "ShowDialogAsync" || args![1] is not JoinerTracksViewModel dialog)
                throw new NotSupportedException(method.ToString());
            // 建立真实窗口，确认界面能按数据显示。
            var view = new JoinerTracksView { DataContext = dialog };
            view.Show();
            Dispatcher.UIThread.RunJobs();
            OnShown?.Invoke(dialog);
            view.Close();
            Shown++;
            return Task.FromResult(dialog.DialogResult);
        }
    }
}
