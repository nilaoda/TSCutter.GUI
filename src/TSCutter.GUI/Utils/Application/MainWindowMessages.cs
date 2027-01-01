using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Classic.CommonControls.Dialogs;

/// <summary>以主窗口为所属窗口的提示框与确认框；没有主窗口时不显示，确认按否处理。</summary>
internal static class MainWindowMessages
{
    public static Task<MessageBoxResult> ShowAsync(string message, string title = "TSCutter",
        MessageBoxIcon icon = MessageBoxIcon.None, MessageBoxButtons buttons = MessageBoxButtons.Ok)
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktopApp
            && desktopApp.MainWindow is { } owner)
            return ShowForAsync(owner, message, title, buttons, icon);
        return Task.FromResult(buttons == MessageBoxButtons.Ok ? MessageBoxResult.Ok : MessageBoxResult.None);
    }

    public static async Task<bool> ConfirmAsync(string message, string title = "TSCutter") =>
        await ShowAsync(message, title, MessageBoxIcon.Question, MessageBoxButtons.YesNo) == MessageBoxResult.Yes;

    /// <summary>从任意窗口弹出提示框，并确保默认按钮与窗口键盘焦点可用。</summary>
    public static Task<MessageBoxResult> ShowForAsync(Window owner, string message, string title = "TSCutter",
        MessageBoxButtons buttons = MessageBoxButtons.Ok, MessageBoxIcon icon = MessageBoxIcon.None)
    {
        var pending = MessageBox.ShowDialog(owner, message, title, buttons, icon);
        if (owner.OwnedWindows.LastOrDefault() is { } dialog)
            PrepareDefaultButton(dialog, buttons);
        return pending;
    }

    private static void PrepareDefaultButton(Window dialog, MessageBoxButtons buttons)
    {
        void Configure()
        {
            var actionButtons = dialog.GetVisualDescendants().OfType<Button>().ToArray();
            if (actionButtons.Length == 0)
                return;
            // The first button (OK / Yes) is the default; the last button is the
            // cancel option for YesNo, YesNoCancel and OkCancel dialogs.
            var cancelIndex = buttons is MessageBoxButtons.YesNo or MessageBoxButtons.YesNoCancel
                or MessageBoxButtons.OkCancel
                ? actionButtons.Length - 1
                : 0;
            for (var i = 0; i < actionButtons.Length; i++)
            {
                actionButtons[i].IsDefault = i == 0;
                actionButtons[i].IsCancel = i == cancelIndex;
            }
            dialog.Activate();
            actionButtons[0].Focus();
        }

        if (dialog.IsLoaded)
            Dispatcher.UIThread.Post(Configure);
        else
            dialog.Opened += (_, _) => Dispatcher.UIThread.Post(Configure);
    }
}
