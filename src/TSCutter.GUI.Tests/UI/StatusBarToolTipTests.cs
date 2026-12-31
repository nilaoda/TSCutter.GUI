using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Classic.CommonControls;
using Splat;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Tests.Editing;
using TSCutter.GUI.Views;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

/// <summary>状态栏贴着窗口底部，提示放不到下方时会盖住按钮并收走点击，所以只能没有提示或放在上方；整个按钮都要能点到。</summary>
[Collection("Avalonia UI")]
public sealed class StatusBarToolTipTests
{
    [Fact]
    public async Task ButtonsStayClickable()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            locale.SwitchLanguage("en-US");
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            var vm = RemoveModeWorkflowTests.CreateViewModel(new RemoveModeWorkflowTests.MemoryConfiguration());
            var window = new MainWindow { DataContext = vm };
            window.Show();
            try
            {
                var bar = window.FindControl<StatusBar>("EditorStatusBar")!;
                foreach (var item in bar.GetVisualDescendants().OfType<StatusBarItem>())
                    item.SetCurrentValue(Visual.IsVisibleProperty, true);
                window.UpdateLayout();
                var buttons = bar.GetVisualDescendants().OfType<Button>().ToArray();
                // 两个入口的文字已经写明打开哪个窗口。
                Assert.Null(ToolTip.GetTip(buttons.Single(button => button.Command == vm.OpenExportQueueCommand)));
                Assert.Null(ToolTip.GetTip(buttons.Single(button => button.Command == vm.OpenJoinerCommand)));
                var described = buttons.Where(button => ToolTip.GetTip(button) is not null).ToArray();
                Assert.NotEmpty(described);
                Assert.All(described, button =>
                {
                    Assert.Equal(PlacementMode.Top, ToolTip.GetPlacement(button));
                    Assert.True(ToolTip.GetVerticalOffset(button) <= 0);
                });

                // 文字上下的空白也要能点到。
                foreach (var button in buttons)
                {
                    button.Command = null;
                    button.Content = "Status";
                }
                for (var frame = 0; frame < 3; frame++)
                {
                    Dispatcher.UIThread.RunJobs();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                }
                var entries = buttons.Where(button => button.GetVisualDescendants().Any(child => child.Name == "StatusText")).ToArray();
                Assert.NotEmpty(entries);
                Assert.All(entries, button =>
                {
                    var item = button.FindAncestorOfType<StatusBarItem>()!;
                    foreach (var y in new[] { 3, item.Bounds.Height - 3 })
                    {
                        var hit = window.InputHitTest(item.TranslatePoint(new Point(item.Bounds.Width / 2, y), window)!.Value) as Visual;
                        Assert.True(button.IsVisualAncestorOf(hit));
                    }
                });
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }
}
