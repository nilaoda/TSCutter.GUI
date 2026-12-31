using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Classic.CommonControls.Dialogs;

namespace TSCutter.GUI.Utils.Application;

/// <summary>
/// 以指定视图模型的窗口为所属窗口的提示框与确认框；那个窗口没有打开时改用主窗口。两者都没有时不显示，确认按否处理。
/// </summary>
internal static class WindowMessages
{
    public static async Task ShowAsync(INotifyPropertyChanged viewModel, string message, string title, MessageBoxIcon icon)
    {
        if (FindOwner(viewModel) is { } owner)
            await MessageBox.ShowDialog(owner, message, title, MessageBoxButtons.Ok, icon);
    }

    public static async Task<bool> ConfirmAsync(INotifyPropertyChanged viewModel, string message, string title, MessageBoxIcon icon) =>
        FindOwner(viewModel) is { } owner &&
        await MessageBox.ShowDialog(owner, message, title, MessageBoxButtons.YesNo, icon) == MessageBoxResult.Yes;

    private static Window? FindOwner(INotifyPropertyChanged viewModel) =>
        Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            ? desktop.Windows.FirstOrDefault(window => ReferenceEquals(window.DataContext, viewModel)) ?? desktop.MainWindow
            : null;
}
