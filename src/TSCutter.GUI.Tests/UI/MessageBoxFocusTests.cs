using System.Linq;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Classic.Avalonia.Theme;
using Classic.CommonControls.Dialogs;
using TSCutter.GUI.Utils.Application;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

public class MessageBoxFocusTests
{
    [Fact]
    public async Task OkMessageBoxHasFocusedDefaultButtonAndAcceptsEnter()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(async () =>
        {
            var owner = new ClassicWindow();
            owner.Show();
            try
            {
                var pending = MainWindowMessages.ShowForAsync(owner, "Failed to decode", "Failed to decode",
                    MessageBoxButtons.Ok, MessageBoxIcon.Error);
                var dialog = Assert.Single(owner.OwnedWindows);
                Dispatcher.UIThread.RunJobs();
                var buttons = dialog.GetVisualDescendants().OfType<Button>().ToArray();
                var ok = Assert.Single(buttons, b => b.IsDefault);
                Assert.True(ok.IsFocused);
                Assert.True(ok.IsCancel);
                dialog.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                Assert.Equal(MessageBoxResult.Ok, await pending);
            }
            finally
            {
                owner.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task YesNoMessageBoxHasDefaultYesAndCancelNo()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(async () =>
        {
            var owner = new ClassicWindow();
            owner.Show();
            try
            {
                var pending = MainWindowMessages.ShowForAsync(owner, "Continue?", "Confirm",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                var dialog = Assert.Single(owner.OwnedWindows);
                Dispatcher.UIThread.RunJobs();
                var buttons = dialog.GetVisualDescendants().OfType<Button>().ToArray();
                Assert.Equal(2, buttons.Length);
                Assert.True(buttons[0].IsDefault);
                Assert.False(buttons[0].IsCancel);
                Assert.False(buttons[1].IsDefault);
                Assert.True(buttons[1].IsCancel);
                Assert.True(buttons[0].IsFocused);
                dialog.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                Assert.Equal(MessageBoxResult.No, await pending);
            }
            finally
            {
                owner.Close();
            }
        }, CancellationToken.None);
    }
}
