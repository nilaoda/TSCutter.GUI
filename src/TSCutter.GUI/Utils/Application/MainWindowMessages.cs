using System.Threading.Tasks;
using Avalonia.Controls.ApplicationLifetimes;
using Classic.CommonControls.Dialogs;

namespace TSCutter.GUI.Utils.Application;

/// <summary>以主窗口为所属窗口的提示框与确认框；没有主窗口时不显示，确认按否处理。</summary>
internal static class MainWindowMessages
{
    public static async Task ShowAsync(string message, string title = "TSCutter", MessageBoxIcon icon = MessageBoxIcon.None)
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktopApp)
        {
            await MessageBox.ShowDialog(desktopApp.MainWindow!, message, title, MessageBoxButtons.Ok, icon);
        }
    }

    public static async Task<bool> ConfirmAsync(string message, string title = "TSCutter")
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktopApp)
        {
            var result = await MessageBox.ShowDialog(desktopApp.MainWindow!, message, title, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            return result == MessageBoxResult.Yes;
        }
        return false;
    }
}
