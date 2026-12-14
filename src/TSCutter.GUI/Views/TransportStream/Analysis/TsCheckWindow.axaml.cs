using System;
using Avalonia.Input;
using Avalonia.Threading;
using Classic.Avalonia.Theme;
using TSCutter.GUI.Themes;
using TSCutter.GUI.Controls;
using TSCutter.GUI.ViewModels.TransportStream.Analysis;

namespace TSCutter.GUI.Views.TransportStream.Analysis;

public partial class TsCheckWindow : ClassicWindow
{
    public TsCheckWindow()
    {
        InitializeComponent();
        WindowCommands.ConfirmBeforeClose(this, () =>
            DataContext is TsCheckWindowViewModel { IsScanning: true });
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private void OnLoaded(object? sender, EventArgs eventArgs)
    {
        if (DataContext is TsCheckWindowViewModel { HasResult: false } viewModel && viewModel.StartCommand.CanExecute(null))
            viewModel.StartCommand.Execute(null);
    }

    private void OnClosed(object? sender, EventArgs eventArgs)
    {
        if (DataContext is TsCheckWindowViewModel viewModel)
            viewModel.OnClosed();
    }

    private void Timeline_OnEventSelected(object? sender, TsCheckTimelineEventSelectedEventArgs eventArgs)
    {
        if (DataContext is TsCheckWindowViewModel viewModel)
        {
            viewModel.SelectedTimelineEvent = eventArgs.Item;
            viewModel.ViewMode = TsCheckViewMode.Details;
        }
        // 视图切换完成后再滚动，否则详情表格尚未参与布局，无法可靠定位选中行。
        Dispatcher.UIThread.Post(() =>
        {
            if (DataContext is TsCheckWindowViewModel { SelectedEventRow: { } row })
                DetailsGrid.ScrollIntoView(row, null);
        }, DispatcherPriority.Loaded);
    }

    private void DetailsGrid_OnDoubleTapped(object? sender, TappedEventArgs eventArgs)
    {
        if (DataContext is TsCheckWindowViewModel viewModel &&
            viewModel.OpenSelectedInPacketViewerCommand.CanExecute(null))
        {
            viewModel.OpenSelectedInPacketViewerCommand.Execute(null);
        }
    }
}
