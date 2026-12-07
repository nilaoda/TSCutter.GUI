using System;
using Avalonia.Controls;
using Classic.Avalonia.Theme;
using TSCutter.GUI.Themes;
using TSCutter.GUI.ViewModels.TransportStream.Processing;

namespace TSCutter.GUI.Views.TransportStream.Processing;

public partial class TsRemuxWindow : ClassicWindow
{
    public TsRemuxWindow()
    {
        InitializeComponent();
        WindowCommands.ConfirmBeforeClose(this, () =>
            DataContext is TsRemuxWindowViewModel { IsBusy: true });
        Loaded += OnLoaded;
        Closing += OnClosing;
        Closed += OnClosed;
    }

    private void OnClosing(object? sender, WindowClosingEventArgs eventArgs)
    {
        if (eventArgs.Cancel)
            return;
        if (DataContext is not TsRemuxWindowViewModel { IsBusy: true } viewModel)
            return;
        eventArgs.Cancel = true;
        WindowCommands.CloseWhenIdle(this, viewModel, () => viewModel.IsBusy);
        viewModel.CancelCommand.Execute(null);
    }

    private void OnLoaded(object? sender, EventArgs eventArgs)
    {
        if (DataContext is TsRemuxWindowViewModel viewModel && viewModel.ProbeCommand.CanExecute(null))
            viewModel.ProbeCommand.Execute(null);
    }

    private void OnClosed(object? sender, EventArgs eventArgs)
    {
        if (DataContext is TsRemuxWindowViewModel viewModel)
            viewModel.OnClosed();
    }
}
