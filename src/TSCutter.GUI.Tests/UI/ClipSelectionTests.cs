using System.ComponentModel;
using System.Reflection;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Classic.Avalonia.Theme;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Splat;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Themes;
using TSCutter.GUI.ViewModels;
using TSCutter.GUI.Views;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

[Collection("Avalonia UI")]
public sealed class ClipSelectionTests
{
    [Fact]
    public async Task CheckboxesAndCurrentEditorKeepSelectionAndLayoutAcrossThemes()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            locale.SwitchLanguage("zh-CN");
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            Avalonia.Application.Current!.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://TSCutterGUI/"))
            { Source = new Uri("avares://TSCutterGUI/Themes/StatusColors.axaml") });
            var vm = new MainWindowViewModel(
                new DialogService(DispatchProxy.Create<IDialogManager, UnusedDialogs>()), new MemoryConfiguration());
            var clips = Enumerable.Range(1, 3).Select(index => new PickedClip
            {
                Name = "片段 " + index, InFileInfo = new FileInfo(typeof(ClipSelectionTests).Assembly.Location),
                StartTime = index * 10, EndTime = index * 10 + index * 5, EndPosition = 188
            }).ToArray();
            foreach (var clip in clips)
            {
                clip.ReplaceStartThumbnail(new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize(2, 2)));
                vm.Clips.Add(clip);
            }
            clips[1].Color = "purple";
            var window = new MainWindow { DataContext = vm, Width = 1000, Height = 760 };
            try
            {
                window.Show();
                void Flush()
                {
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
                }
                void Click(Control control, RawInputModifiers modifiers = RawInputModifiers.None)
                {
                    var point = control.TranslatePoint(new Point(4, control.Bounds.Height / 2), window)!.Value;
                    window.MouseDown(point, MouseButton.Left, modifiers);
                    window.MouseUp(point, MouseButton.Left, modifiers);
                    Flush();
                }
                vm.SelectClip(clips[2]);
                Flush();
                var timeline = window.GetVisualDescendants().OfType<TSCutter.GUI.Controls.TimelineControl>().Single();
                // 时间轴列出全部片段，当前编辑的片段单独标出。
                Assert.Equal(3, timeline.Ranges!.Count);
                Assert.Equal("#3 · 片段 3", Assert.Single(timeline.Ranges!, range => range.IsActive).Name);
                vm.Clips.Move(2, 0);
                Flush();
                Assert.Equal("#1 · 片段 3", Assert.Single(timeline.Ranges!, range => range.IsActive).Name);
                vm.Clips.Move(0, 2);
                foreach (var theme in new[]
                         {
                             ClassicTheme.Standard, CustomTheme.DarkStandard,
                             CustomTheme.LunaBlue, CustomTheme.LunaDark,
                             CustomTheme.Aero, CustomTheme.AeroDark,
                             CustomTheme.Windows8, CustomTheme.Windows8Dark,
                             CustomTheme.Windows10, CustomTheme.Windows10Dark,
                             CustomTheme.Windows11, CustomTheme.Windows11Dark,
                             CustomTheme.MacOS, CustomTheme.MacOSDark
                         })
                {
                    Avalonia.Application.Current!.RequestedThemeVariant = theme;
                    clips[0].IsSelected = clips[2].IsSelected = true;
                    clips[1].IsSelected = false;
                    vm.SelectClip(clips[0]);
                    Flush();
                    var cards = window.GetVisualDescendants().OfType<Border>()
                        .Where(border => border.Classes.Contains("clip-card")).ToArray();
                    Assert.Equal(3, cards.Length);
                    var checks = cards.Select(card => card.GetVisualDescendants().OfType<CheckBox>().Single()).ToArray();
                    var sizes = cards.Select(card => card.Bounds.Size).ToArray();
                    var names = cards.Select((card, index) => card.GetVisualDescendants().OfType<TextBlock>()
                        .Single(text => text.Text == clips[index].DisplayName)).ToArray();
                    var gap = names[0].TranslatePoint(default, cards[0])!.Value.X
                        - checks[0].TranslatePoint(new Point(checks[0].Bounds.Width, 0), cards[0])!.Value.X;
                    Assert.InRange(gap, 0, 10);
                    Assert.Equal([true, false, true], checks.Select(check => check.IsChecked == true));
                    Assert.NotEqual(((ISolidColorBrush)cards[0].BorderBrush!).Color,
                        ((ISolidColorBrush)cards[1].BorderBrush!).Color);
                    if (theme == ClassicTheme.Standard || theme == CustomTheme.Windows11Dark)
                    {
                        // 传统和现代控件各验证一次事件路由，其他主题只检查布局。
                        // 取消全部勾选后仍在编辑原来的片段，只是没有可导出的内容。
                        Click(checks[0]);
                        Click(checks[2]);
                        Assert.Equal(0, vm.SelectedClipCount);
                        Assert.Same(clips[0], vm.SelectedClip);
                        Assert.Empty(vm.SelectedClipsSummaryStr);
                        Assert.Empty(vm.SelectedClipEstimatedSizeStr);
                        Click(checks[2]);
                        Assert.Same(clips[0], vm.SelectedClip);
                        Assert.Same(vm.ClipExport.SaveIncludedCommand, vm.ClipExport.Command);
                        Assert.Contains(clips[2].DisplayName, vm.ClipExport.ToolTip);
                        // 点击卡片只切换当前编辑的片段，不改变勾选。
                        Click(names[1]);
                        Assert.Same(clips[1], vm.SelectedClip);
                        Assert.Equal([false, false, true], checks.Select(check => check.IsChecked == true));
                        Click(names[0], RawInputModifiers.Control);
                        Assert.Same(clips[1], vm.SelectedClip);
                        Assert.Equal([true, false, true], checks.Select(check => check.IsChecked == true));
                        Assert.Same(vm.ClipExport.MergeCommand, vm.ClipExport.Command);
                        // Shift 把上次点击的片段到这里都设为相同的勾选状态。
                        Click(names[2], RawInputModifiers.Shift);
                        Assert.All(checks, check => Assert.True(check.IsChecked));
                        Click(names[0], RawInputModifiers.Meta);
                        Assert.Equal([false, true, true], checks.Select(check => check.IsChecked == true));
                        Click(checks[1], RawInputModifiers.Shift);
                        Assert.Equal([false, false, true], checks.Select(check => check.IsChecked == true));
                        // 缩略图里的修饰键点击不能触发跳转命令。
                        var thumbnail = cards[2].GetVisualDescendants().OfType<Button>()
                            .Single(button => ReferenceEquals(button.Command, vm.JumpToStartTimeCommand) && !button.Classes.Contains("hyperlink"));
                        Click(thumbnail, RawInputModifiers.Control);
                        Assert.All(checks, check => Assert.False(check.IsChecked));
                        Assert.Same(clips[1], vm.SelectedClip);
                        Assert.Equal(sizes, cards.Select(card => card.Bounds.Size));
                    }
                    Button Footer(ICommand command) => window.GetVisualDescendants().OfType<Button>()
                        .Single(button => ReferenceEquals(button.Command, command));
                    var current = vm.SelectedClip;
                    Click(Footer(vm.SelectAllClipsCommand));
                    Assert.All(checks, check => Assert.True(check.IsChecked));
                    Assert.False(vm.SelectAllClipsCommand.CanExecute(null));
                    Click(Footer(vm.SelectNoClipsCommand));
                    Assert.All(checks, check => Assert.False(check.IsChecked));
                    Assert.False(vm.SelectNoClipsCommand.CanExecute(null));
                    Click(Footer(vm.SelectAllClipsCommand));
                    Assert.Same(current, vm.SelectedClip);
                    clips[0].ExportStatus = ClipExportStatus.Done;
                    clips[0].OutputFileInfo = new FileInfo("output.ts");
                    Flush();
                    Assert.Equal(sizes, cards.Select(card => card.Bounds.Size));
                    clips[0].OutputFileInfo = null;
                    clips[0].ExportStatus = ClipExportStatus.Pending;
                    vm.IsRemoveMode = true;
                    Flush();
                    Assert.All(clips, clip => Assert.True(clip.IsRemoval));
                    Assert.NotNull(cards[0].BorderBrush);
                    Assert.Equal(sizes, cards.Select(card => card.Bounds.Size));
                    vm.IsRemoveMode = false;
                    window.Width = 670;
                    Flush();
                    Assert.All(checks, check => Assert.True(check.Bounds.Width > 0));
                    foreach (var card in cards)
                    {
                        var marker = card.GetVisualDescendants().OfType<TextBlock>()
                            .Single(text => text.Classes.Contains("clip-current-editor"));
                        Assert.True(marker.TranslatePoint(new Point(marker.Bounds.Width, 0), card)!.Value.X <= card.Bounds.Width);
                    }
                    window.Width = 1000;
                }
            }
            finally { vm.Close(); window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    /// <summary>导出按钮按勾选数量与导出方式写明结果，方式写入设置；删除模式与只勾选一个时没有可选方式。</summary>
    [Fact]
    public async Task OutputButtonStatesWhatItExportsAndRemembersTheMode()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            locale.SwitchLanguage("zh-CN");
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            var configuration = new MemoryConfiguration();
            var vm = new MainWindowViewModel(new DialogService(DispatchProxy.Create<IDialogManager, UnusedDialogs>()), configuration);
            for (var index = 0; index < 3; index++)
                vm.Clips.Add(new PickedClip { InFileInfo = new FileInfo("source.ts"), StartTime = index, EndTime = index + 1 });
            try
            {
                Assert.Equal("合并导出 3 段", vm.ClipExport.Text);
                Assert.Same(vm.ClipExport.MergeCommand, vm.ClipExport.Command);
                Assert.True(vm.ClipExport.CanChooseMode && vm.ClipExport.IsMerge);

                vm.ClipExport.IsSeparate = true;
                Assert.Equal("分别导出 3 段", vm.ClipExport.Text);
                Assert.Same(vm.ClipExport.ExportSeparatelyCommand, vm.ClipExport.Command);
                // 单选菜单先取消旧项时不改变方式。
                vm.ClipExport.IsSeparate = false;
                Assert.Equal(ClipOutputMode.Separate, vm.ClipExport.Mode);

                vm.ClipExport.IsByName = true;
                Assert.Equal("按名称导出 3 段", vm.ClipExport.Text);
                Assert.Same(vm.ClipExport.ExportByNameCommand, vm.ClipExport.Command);
                Assert.False(vm.ClipExport.IsMerge || vm.ClipExport.IsSeparate);
                Assert.Equal(ClipOutputMode.ByName, configuration.CurrentConfig.ClipOutputMode);

                vm.SelectClip(vm.Clips[0], KeyModifiers.Control);
                vm.SelectClip(vm.Clips[1], KeyModifiers.Control);
                // 只勾选一个时写明编号，它不是正在编辑的片段。
                vm.SelectClip(vm.Clips[0]);
                Assert.Equal("保存片段 #3", vm.ClipExport.Text);
                Assert.Equal("保存片段 #3(_S)...", vm.ClipExport.MenuText);
                Assert.Equal("只导出当前片段 #1(_C)...", vm.ClipExport.CurrentClipMenuText);

                // 片段移动后编号改变，文字随之刷新。
                var renumbered = new List<string?>();
                void OnRenumbered(object? sender, PropertyChangedEventArgs e) => renumbered.Add(e.PropertyName);
                vm.ClipExport.PropertyChanged += OnRenumbered;
                vm.Clips.Move(2, 0);
                vm.ClipExport.PropertyChanged -= OnRenumbered;
                Assert.Equal("保存片段 #1", vm.ClipExport.Text);
                Assert.Equal("只导出当前片段 #2(_C)...", vm.ClipExport.CurrentClipMenuText);
                Assert.Contains(nameof(vm.ClipExport.Text), renumbered);
                Assert.Contains(nameof(vm.ClipExport.MenuText), renumbered);
                Assert.Contains(nameof(vm.ClipExport.CurrentClipMenuText), renumbered);
                vm.Clips.Move(0, 2);
                Assert.Same(vm.ClipExport.SaveIncludedCommand, vm.ClipExport.Command);
                Assert.False(vm.ClipExport.CanChooseMode);

                var changed = new List<string?>();
                vm.ClipExport.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
                vm.IsRemoveMode = true;
                Assert.Contains(nameof(vm.ClipExport.MenuText), changed);
                Assert.Contains(nameof(vm.ClipExport.Text), changed);
                Assert.Equal("删除片段 #3 并导出", vm.ClipExport.Text);
                Assert.Equal("删除片段 #3 并导出(_S)...", vm.ClipExport.MenuText);
                Assert.Same(vm.ClipExport.RemoveRangesCommand, vm.ClipExport.Command);
                vm.SelectAllClipsCommand.Execute(null);
                Assert.Equal("删除 3 段并导出", vm.ClipExport.Text);
                Assert.False(vm.ClipExport.CanChooseMode);
                vm.SelectNoClipsCommand.Execute(null);
                Assert.Equal("导出删除后的视频", vm.ClipExport.Text);

                changed.Clear();
                locale.SwitchLanguage("en-US");
                Assert.Contains(nameof(vm.ClipExport.Text), changed);
                Assert.Contains(nameof(vm.ClipExport.MenuText), changed);
                Assert.Contains(nameof(vm.ClipExport.ToolTip), changed);
                Assert.Contains(nameof(vm.ClipExport.CurrentClipMenuText), changed);

                // 列表中只有一个片段时不需要编号。
                locale.SwitchLanguage("zh-CN");
                vm.IsRemoveMode = false;
                vm.Clips.RemoveAt(2);
                vm.Clips.RemoveAt(1);
                vm.SelectAllClipsCommand.Execute(null);
                Assert.Equal("保存片段", vm.ClipExport.Text);
            }
            finally { vm.Close(); }
        }, CancellationToken.None);
    }

    [NativeMediaFact("keyframes")]
    public async Task UncheckingKeepsEditingAndOnlyDisablesTheOutput()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(new LocalizationService());
            var vm = new MainWindowViewModel(
                new DialogService(DispatchProxy.Create<IDialogManager, UnusedDialogs>()), new MemoryConfiguration())
            { VideoPath = Path.Combine(NativeTestEnvironment.FixtureDirectory("keyframes"), "fixed.mp4") };
            var window = new MainWindow { DataContext = vm };
            try
            {
                Assert.True(await (Task<bool>)typeof(MainWindowViewModel)
                    .GetMethod("LoadVideoAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, [null])!);
                vm.AddClipCommand.Execute(null);
                vm.AddClipCommand.Execute(null);
                var clips = vm.Clips.ToArray();
                // 新增片段不取消已有片段的勾选。
                Assert.All(clips, clip => Assert.True(clip.IsSelected));
                Assert.Same(clips[1], vm.SelectedClip);
                window.Show();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var check = window.GetVisualDescendants().OfType<CheckBox>()
                    .Single(control => ReferenceEquals(control.DataContext, clips[0]));
                check.Focus();
                window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
                Assert.False(clips[0].IsSelected);
                Assert.False(vm.Playback.IsActive);
                vm.SelectClip(clips[1], KeyModifiers.Control);
                Assert.Equal(0, vm.SelectedClipCount);
                Assert.Same(clips[1], vm.SelectedClip);
                Assert.All(new[] { vm.RemoveClipCommand, vm.ExportQueue.AddCommand,
                    vm.MarkClipStartCommand, vm.MarkClipEndCommand }, command => Assert.True(command.CanExecute(null)));
                Assert.All(new[] { vm.ClipExport.Command, vm.ClipExport.MergeCommand, vm.ClipExport.ExportSeparatelyCommand, vm.ClipExport.ExportByNameCommand },
                    command => Assert.False(command.CanExecute(null)));
                Assert.Empty(vm.SelectedClipsSummaryStr);
                vm.SelectClip(clips[0], KeyModifiers.Control);
                Assert.Same(vm.ClipExport.SaveIncludedCommand, vm.ClipExport.Command);
                Assert.True(vm.ClipExport.Command.CanExecute(null));
                Assert.True(vm.ClipExport.ExportSeparatelyCommand.CanExecute(null));

                // Ctrl+S 与导出按钮始终执行同一个命令。
                var save = window.KeyBindings.Single(binding => binding.Gesture?.Key == Key.S);
                foreach (var select in new[] { vm.SelectAllClipsCommand, vm.SelectNoClipsCommand })
                {
                    select.Execute(null);
                    Assert.Same(vm.ClipExport.Command, save.Command);
                    vm.ClipExport.Mode = ClipOutputMode.Separate;
                    Assert.Same(vm.ClipExport.Command, save.Command);
                    vm.ClipExport.Mode = ClipOutputMode.Merge;
                }
                vm.SelectClip(clips[0], KeyModifiers.Control);

                // 右键菜单对应被点的卡片，不改变当前片段与勾选；删除模式下不显示。
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var card = window.GetVisualDescendants().OfType<Border>()
                    .Single(border => border.Classes.Contains("clip-card") && ReferenceEquals(border.DataContext, clips[0]));
                var point = card.TranslatePoint(new Point(card.Bounds.Width / 2, 4), window)!.Value;
                void RightClick()
                {
                    window.MouseDown(point, MouseButton.Right);
                    window.MouseUp(point, MouseButton.Right);
                    Dispatcher.UIThread.RunJobs();
                }
                RightClick();
                Assert.True(card.ContextMenu!.IsOpen);
                Assert.Same(clips[0], Assert.Single(card.ContextMenu.Items.OfType<MenuItem>()).DataContext);
                Assert.Same(clips[1], vm.SelectedClip);
                Assert.Equal([true, false], clips.Select(clip => clip.IsSelected));
                card.ContextMenu.Close();

                // 卡片上的保存图标对应该卡片，不论是否勾选；快捷键和菜单对应当前编辑的片段。
                var export = window.GetVisualDescendants().OfType<Button>()
                    .Where(button => ReferenceEquals(button.Command, vm.ClipExport.ExportOnlyCommand)).ToArray();
                Assert.Equal(clips, export.Select(button => button.CommandParameter));
                Assert.All(export, button => Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled));
                // 状态文字再长也不挤走保存图标。
                double IconRight() => export[0].TranslatePoint(new Point(export[0].Bounds.Width, 0), window)!.Value.X;
                var iconRight = IconRight();
                clips[0].ExportStatus = ClipExportStatus.Done;
                foreach (var status in window.GetVisualDescendants().OfType<Button>()
                             .Where(button => ReferenceEquals(button.Command, vm.ExportResults.OpenClipRecordCommand)))
                    status.Content = new string('X', 100);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.Equal(iconRight, IconRight());
                var current = window.KeyBindings.Single(binding => binding.Gesture?.Key == Key.E);
                Assert.Same(vm.ClipExport.ExportCurrentCommand, current.Command);
                Assert.True(vm.ClipExport.ExportCurrentCommand.CanExecute(null));
                vm.SelectedClip = null;
                Assert.False(vm.ClipExport.ExportCurrentCommand.CanExecute(null));
                vm.SelectClip(clips[1]);
                vm.IsRemoveMode = true;
                Assert.False(vm.ClipExport.ExportCurrentCommand.CanExecute(null));
                Dispatcher.UIThread.RunJobs();
                Assert.All(export, button => Assert.False(button.IsEffectivelyVisible));
                RightClick();
                Assert.False(card.ContextMenu.IsOpen);
            }
            finally { vm.Close(); window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [NativeMediaTheory("keyframes")]
    [InlineData("zh-CN")]
    [InlineData("zh-TW")]
    [InlineData("en-US")]
    public async Task ClipSummaryShowsTheWholeDurationAtTheDefaultWindowSize(string language)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            locale.SwitchLanguage(language);
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            // MP4 的大小要导出后才能确定，对应的文字最长。
            var vm = new MainWindowViewModel(
                new DialogService(DispatchProxy.Create<IDialogManager, UnusedDialogs>()), new MemoryConfiguration())
            { VideoPath = Path.Combine(NativeTestEnvironment.FixtureDirectory("keyframes"), "fixed.mp4") };
            var window = new MainWindow { DataContext = vm };
            try
            {
                Assert.True(await (Task<bool>)typeof(MainWindowViewModel)
                    .GetMethod("LoadVideoAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, [null])!);
                for (var index = 0; index < 3; index++)
                {
                    vm.AddClipCommand.Execute(null);
                    vm.SelectedClip!.StartTime = index * 3;
                    vm.SelectedClip.EndTime = index * 3 + 2;
                }
                window.Show();
                var summary = window.FindControl<TextBlock>("ClipSummaryText")!;
                var navigation = window.FindControl<StackPanel>("PlaybackNavigationControls")!;
                bool IsTrimmed()
                {
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    Assert.NotEmpty(summary.Text!);
                    // 窗口再窄也不与播放操作重叠。
                    Assert.True(summary.TranslatePoint(default, window)!.Value.X >=
                                navigation.TranslatePoint(new Point(navigation.Bounds.Width, 0), window)!.Value.X);
                    return summary.TextLayout.TextLines.Any(line => line.HasCollapsed);
                }
                foreach (var (remove, smart) in new[] { (false, false), (true, false), (false, true), (true, true) })
                {
                    vm.IsRemoveMode = remove;
                    vm.ExportSettings.CutMode.IsFrameAccurateMode = smart;
                    Assert.False(IsTrimmed(), $"{remove} {smart} {summary.Text}");
                }
                window.Width = window.MinWidth;
                IsTrimmed();
            }
            finally { vm.Close(); window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    public class UnusedDialogs : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => null;
    }

    private sealed class MemoryConfiguration : IConfigurationService
    {
        public AppConfig CurrentConfig { get; } = new();
        public void Load() { }
        public void Save() { }
        public void ApplyTheme(string theme) { }
        public void ApplyLanguage(string language) { }
    }
}
