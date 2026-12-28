using System;
using Avalonia.Input;
using Classic.Avalonia.Theme;
using TSCutter.GUI.ViewModels.Editing;

namespace TSCutter.GUI.Views.Editing;

public partial class BatchExportResultWindow : ClassicWindow
{
    private BatchExportResultWindowViewModel? viewModel;

    public BatchExportResultWindow()
    {
        InitializeComponent();
        // 打开时焦点在关闭按钮上，回车或 Esc 都能直接关闭。
        Opened += (_, _) => CloseButton.Focus();
        ItemsList.DoubleTapped += ItemsList_OnDoubleTapped;
    }

    private void ItemsList_OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (viewModel?.ViewRecordCommand.CanExecute(null) == true)
            viewModel.ViewRecordCommand.Execute(null);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        if (viewModel is not null)
            viewModel.RequestClose -= Close;
        base.OnDataContextChanged(e);
        viewModel = DataContext as BatchExportResultWindowViewModel;
        if (viewModel is not null)
            viewModel.RequestClose += Close;
    }

    protected override void OnClosed(EventArgs e)
    {
        if (viewModel is not null)
            viewModel.RequestClose -= Close;
        viewModel = null;
        base.OnClosed(e);
    }
}
