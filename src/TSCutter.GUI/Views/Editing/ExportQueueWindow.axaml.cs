using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Classic.Avalonia.Theme;
using TSCutter.GUI.Themes;
using TSCutter.GUI.ViewModels.Editing;
using TSCutter.GUI.Web;

namespace TSCutter.GUI.Views.Editing;

public partial class ExportQueueWindow : ClassicWindow
{
    private ExportQueueWindowViewModel? viewModel;

    public ExportQueueWindow()
    {
        InitializeComponent();
        WindowCommands.FitInWebViewport(this);
        ItemList.AddHandler(KeyDownEvent, OnItemListKeyDown, RoutingStrategies.Bubble);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        if (viewModel is not null)
            viewModel.CloseDialogsRequested -= CloseDialogs;
        base.OnDataContextChanged(e);
        viewModel = DataContext as ExportQueueWindowViewModel;
        if (viewModel is not null)
            viewModel.CloseDialogsRequested += CloseDialogs;
    }

    private void CloseDialogs()
    {
        // 正在导出的进度窗口收到关闭请求后先取消任务，清理完才关闭。
        foreach (var dialog in OwnedWindows.ToArray())
            dialog.Close();
    }

    private void OnItemListKeyDown(object? sender, KeyEventArgs e)
    {
        var remove = e.Key == Key.Delete || e.Key == Key.Back && (OperatingSystem.IsMacOS() || WebUiSession.Current is not null);
        if (!remove || e.KeyModifiers != KeyModifiers.None || viewModel?.RemoveCommand.CanExecute(null) != true)
            return;
        e.Handled = true;
        viewModel.RemoveCommand.Execute(null);
        // 焦点原来在被移除的行上，移到接下来选中的一行，可以连续按键移除。
        Dispatcher.UIThread.Post(() =>
        {
            if (ItemList.SelectedIndex >= 0)
                ItemList.ContainerFromIndex(ItemList.SelectedIndex)?.Focus();
        }, DispatcherPriority.Loaded);
    }

    protected override void OnClosed(EventArgs e)
    {
        viewModel?.OnClosed();
        base.OnClosed(e);
    }
}
