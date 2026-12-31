using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Classic.CommonControls;
using Splat;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Tests.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Themes;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels;
using TSCutter.GUI.Views;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

/// <summary>“导出”菜单中导出队列与片段拼接各自成组，加入队列的三种方式在子菜单中，文字写明勾选的数量与结果。</summary>
[Collection("Avalonia UI")]
public sealed class ExportMenuTests
{
    [NativeMediaTheory("frameaccurate")]
    [InlineData("en-US", "Add to Export Queue", "Current Clip...", "Checked Clips ({0}), One File Each",
        "Checked Clips ({0}), Merged into One File...", "Video without Checked Ranges ({0})...",
        "Open Export Queue...", "Open Export Queue ({0})...", "Export Queue ({0})",
        "Add to Video Joiner (Join with Other Videos into One File)", "Open Video Joiner...")]
    [InlineData("zh-CN", "加入导出队列", "当前片段...", "勾选的 {0} 个片段，各一个文件", "勾选的 {0} 个片段，合并为一个文件...",
        "删除勾选的 {0} 段后的视频...", "打开导出队列...", "打开导出队列（{0}）...", "导出队列（{0}）",
        "加入片段拼接（与其他视频接成一个文件）", "打开片段拼接...")]
    [InlineData("zh-TW", "加入匯出佇列", "目前片段...", "勾選的 {0} 個片段，各一個檔案", "勾選的 {0} 個片段，合併為一個檔案...",
        "刪除勾選的 {0} 段後的影片...", "開啟匯出佇列...", "開啟匯出佇列（{0}）...", "匯出佇列（{0}）",
        "加入片段拼接（與其他影片接成一個檔案）", "開啟片段拼接...")]
    public async Task QueueChoicesNameTheCheckedClipsAndTheirResult(string language, string add, string current, string separate,
        string merged, string removed, string openQueue, string openCountedQueue, string status, string addToJoiner, string openJoiner)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            locale.SwitchLanguage(language);
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            var vm = RemoveModeWorkflowTests.CreateViewModel(new RemoveModeWorkflowTests.MemoryConfiguration());
            var window = new MainWindow { DataContext = vm };
            window.Show();
            try
            {
                var path = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.mp4");
                vm.VideoPath = path;
                Assert.True(await (Task<bool>)typeof(MainWindowViewModel).GetMethod("LoadVideoAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, [null])!);
                foreach (var start in new[] { 0, 2 })
                    vm.Clips.Add(new PickedClip { InFileInfo = new FileInfo(path), StartTime = start, EndTime = start + 1 });
                vm.SelectClip(vm.Clips[0]);
                Dispatcher.UIThread.RunJobs();
                var source = window.FindControl<Menu>("AppMenu")!;
                var menu = source.Items.OfType<MenuItem>()
                    .Single(item => item.Header?.ToString() == LocalizationManager.Instance.String_Menu_Export);
                using var projection = new MacOSMenuBar.MenuProjection(source);
                var native = projection.Menu.Items.Cast<NativeMenuItem>().Select(item => item.Menu!)
                    .Single(items => items.Items.OfType<NativeMenuItem>().Any(item => item.Header == add));

                var group = Group(menu, add);
                Assert.Equal([add, openQueue], group.Select(Text));
                Assert.Equal([addToJoiner, openJoiner], Group(menu, addToJoiner).Select(Text));
                var choices = group[0].Items.Cast<MenuItem>().ToArray();
                var nativeChoices = native.Items.OfType<NativeMenuItem>().Single(item => item.Header == add).Menu!.Items
                    .Cast<NativeMenuItem>().ToArray();

                // 勾选数量变化后，文字与可用状态随之更新，原生菜单栏同步。
                foreach (var count in new[] { 2, 1, 0 })
                {
                    if (count == 1)
                        vm.SelectClip(vm.Clips[1], KeyModifiers.Control);
                    else if (count == 0)
                        vm.SelectNoClipsCommand.Execute(null);
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(count, vm.SelectedClipCount);
                    var expected = new[] { current, string.Format(separate, count), string.Format(merged, count) };
                    var enabled = new[] { true, count > 0, count > 1 };
                    Assert.Equal(expected, choices.Select(Text));
                    Assert.Equal(expected, nativeChoices.Select(item => item.Header));
                    Assert.Equal(enabled, choices.Select(item => item.Command!.CanExecute(null)));
                    Assert.Equal(enabled, nativeChoices.Select(item => item.IsEnabled));
                    Assert.All(nativeChoices, item => Assert.True(item.IsVisible));
                }

                // 队列中的条目数写在菜单与状态栏上，两处都打开队列窗口；队列为空时状态栏不显示。
                Button? FindEntry() => window.FindControl<StatusBar>("EditorStatusBar")!.GetVisualDescendants().OfType<Button>()
                    .SingleOrDefault(button => button.IsEffectivelyVisible && ReferenceEquals(button.Command, group[1].Command));
                Assert.Null(FindEntry());
                for (var count = 1; count <= 2; count++)
                {
                    vm.ExportQueue.Items.Add(new ExportQueueItem { SourceFilePath = path, OutputFilePath = $"{path}.{count}.mp4" });
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(string.Format(openCountedQueue, count), Text(group[1]));
                    Assert.Equal(string.Format(openCountedQueue, count),
                        native.Items.OfType<NativeMenuItem>().SkipWhile(item => item.Header != add).ElementAt(1).Header);
                    window.UpdateLayout();
                    Assert.Equal(string.Format(status, count), FindEntry()?.Content);
                }
                vm.ExportQueue.Items.Clear();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(openQueue, Text(group[1]));
                Assert.Null(FindEntry());

                // 右侧只有片段列表，不再分标签页。
                Assert.Empty(window.GetVisualDescendants().OfType<TabControl>());

                // 删除模式下片段是要删除的范围，只能加入删除后的视频。
                vm.SelectAllClipsCommand.Execute(null);
                vm.IsRemoveMode = true;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(string.Format(removed, 2), Text(choices[2]));
                Assert.Equal(string.Format(removed, 2), nativeChoices[2].Header);
                Assert.Equal([false, false, true], choices.Select(item => item.Command!.CanExecute(null)));
                vm.IsRemoveMode = false;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(string.Format(merged, 2), Text(choices[2]));

                // 编辑拼接条目时两组都隐藏，不留下多余的分隔线。
                await vm.AddToJoinerCommand.ExecuteAsync(null);
                var edit = vm.BeginJoinerDraft(Assert.Single(JoinerWorkflowTests.GetJoinerQueue(vm)));
                Assert.True(vm.IsEditingJoinerEntry);
                Dispatcher.UIThread.RunJobs();
                var visible = menu.Items.OfType<Control>().Where(item => item.IsVisible).ToArray();
                Assert.Equal(vm.ClipExport.Command, Assert.IsType<MenuItem>(visible[0]).Command);
                Assert.IsType<Separator>(visible[1]);
                Assert.All(visible[2..], item => Assert.IsType<MenuItem>(item));
                Assert.False(native.Items.OfType<NativeMenuItem>().Single(item => item.Header == add).IsVisible);
                vm.CancelJoinerEditCommand.Execute(null);
                await edit;
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    /// <summary>界面上只有导出队列叫“队列”，片段拼接的状态栏、提示与菜单都用窗口的名字。</summary>
    [Theory]
    [InlineData("en-US", "Join Queue", "Joiner Queue")]
    [InlineData("zh-CN", "合并队列", "拼接队列")]
    [InlineData("zh-TW", "合併佇列", "拼接佇列")]
    public async Task OnlyTheExportQueueIsCalledAQueue(string language, string first, string second)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            locale.SwitchLanguage(language);
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            var strings = LocalizationManager.Instance;
            foreach (var property in typeof(LocalizationManager).GetProperties().Where(item => item.PropertyType == typeof(string) && item.CanRead))
            {
                var text = (string?)property.GetValue(strings) ?? "";
                Assert.False(text.Contains(first, StringComparison.OrdinalIgnoreCase) || text.Contains(second, StringComparison.OrdinalIgnoreCase),
                    $"{property.Name}: {text}");
            }
            return true;
        }, CancellationToken.None);
    }

    private static string Text(MenuItem item) => item.Header!.ToString()!;

    // 两条分隔线之间、包含指定文字的菜单项。
    private static MenuItem[] Group(MenuItem menu, string header)
    {
        var items = menu.Items.OfType<Control>().Where(item => item.IsVisible).ToArray();
        var index = Array.FindIndex(items, item => item is MenuItem entry && Text(entry) == header);
        Assert.True(index >= 0, header);
        var first = Array.FindLastIndex(items, index, item => item is Separator) + 1;
        return items.Skip(first).TakeWhile(item => item is not Separator).Cast<MenuItem>().ToArray();
    }
}
