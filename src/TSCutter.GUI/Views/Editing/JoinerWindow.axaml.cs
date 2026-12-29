using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Classic.Avalonia.Theme;
using Classic.CommonControls.Dialogs;
using TSCutter.GUI.Themes;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels.Editing;

namespace TSCutter.GUI.Views.Editing;

// 按当前语言和主题下的实际宽度换行，窄窗口优先保留完整的按钮组。
internal sealed class JoinerFooterPanel : Panel
{
    private const double ColumnGap = 16;
    private const double RowGap = 8;

    protected override Size MeasureOverride(Size availableSize)
    {
        var singleGroup = base.MeasureOverride(availableSize);
        if (Children.Count != 2 || !Children[0].IsVisible)
            return singleGroup;

        var settings = Children[0].DesiredSize;
        var actions = Children[1].DesiredSize;
        var width = settings.Width + ColumnGap + actions.Width;
        return width <= availableSize.Width
            ? new Size(width, Math.Max(settings.Height, actions.Height))
            : new Size(singleGroup.Width, settings.Height + RowGap + actions.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count != 2 || !Children[0].IsVisible)
            return base.ArrangeOverride(finalSize);

        var settings = Children[0].DesiredSize;
        var actions = Children[1].DesiredSize;
        var wrap = settings.Width + ColumnGap + actions.Width > finalSize.Width;
        var top = wrap ? settings.Height + RowGap : 0;
        Children[0].Arrange(new Rect(0, 0, settings.Width, wrap ? settings.Height : finalSize.Height));
        Children[1].Arrange(new Rect(finalSize.Width - actions.Width, top, actions.Width, finalSize.Height - top));
        return finalSize;
    }
}

public partial class JoinerWindow : ClassicWindow
{
    private JoinerWindowViewModel? _viewModel;
    private bool _closePromptActive;
    private bool _closeApproved;
    private bool _hiddenForEditing;

    public JoinerWindow()
    {
        InitializeComponent();
        SetupQueueInput();
        WindowCommands.FitInWebViewport(this);
        EntryList.AddHandler(PointerPressedEvent, OnEntryPointerPressed, RoutingStrategies.Tunnel);
        Closing += OnClosing;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.SetRangeEditing = null;
            _viewModel.ConfirmClearAsync = null;
            _viewModel.ConfirmInspectionAsync = null;
            _viewModel.ConfirmOverwriteAsync = null;
        }
        base.OnDataContextChanged(e);
        _viewModel = DataContext as JoinerWindowViewModel;
        if (_viewModel is not null)
        {
            _viewModel.SetRangeEditing = SetRangeEditing;
            _viewModel.ConfirmClearAsync = () => ConfirmWarningAsync(LocalizationManager.Instance.String_Joiner_ConfirmClear);
            _viewModel.ConfirmInspectionAsync = ConfirmWarningAsync;
            _viewModel.ConfirmOverwriteAsync = async path => await MainWindowMessages.ShowForAsync(this,
                string.Format(LocalizationManager.Instance.String_MediaMux_Overwrite, Path.GetFileName(path)),
                LocalizationManager.Instance.String_Joiner_Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == MessageBoxResult.Yes;
        }
    }

    private void SetRangeEditing(bool editing)
    {
        if (editing)
        {
            _hiddenForEditing = IsVisible;
            if (_hiddenForEditing)
                Hide();
            return;
        }
        if (!_hiddenForEditing)
            return;
        _hiddenForEditing = false;

        // 主窗口退出时也会取消草稿，不要因此重新打开拼接窗口。
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
            !desktop.Windows.OfType<MainWindow>().Any())
        {
            Close();
            return;
        }
        Show();
        Activate();
        if (_viewModel?.SelectedEntry is { } selected)
            EntryList.ScrollIntoView(selected);
        EntryList.Focus();
    }

    private async Task<bool> ConfirmWarningAsync(string message) =>
        await MainWindowMessages.ShowForAsync(this, message, LocalizationManager.Instance.String_Joiner_Title,
            MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == MessageBoxResult.Yes;

    private void OnInspectionToggled(object? sender, RoutedEventArgs e)
    {
        if (sender is Avalonia.Controls.Primitives.ToggleButton { IsChecked: true })
            Dispatcher.UIThread.Post(ContentScroll.ScrollToEnd, DispatcherPriority.Loaded);
    }

    private void OnEntryPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(EntryList).Properties.IsRightButtonPressed && FindEntry(e.Source) is { } item)
            EntryList.SelectedItem = item;
    }

    private void OnEntryDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (FindEntry(e.Source) is not { } item || _viewModel is not { } vm)
            return;
        vm.SelectedEntry = item;
        if (vm.EditRangesCommand.CanExecute(null))
        {
            vm.EditRangesCommand.Execute(null);
            e.Handled = true;
        }
    }

    private static JoinerQueueItem? FindEntry(object? source) => (source as Visual)?.GetSelfAndVisualAncestors()
        .OfType<ListBoxItem>().FirstOrDefault()?.DataContext as JoinerQueueItem;

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (e.Cancel || _viewModel is not { } vm)
            return;
        if (_closePromptActive || _closeApproved)
        {
            e.Cancel = _closePromptActive || vm.IsBusy;
            return;
        }
        if (!IsVisible || !vm.IsBusy)
            return;

        e.Cancel = true;
        _closePromptActive = true;
        await vm.ModalGate.WaitAsync();
        try
        {
            if (!IsVisible || !ReferenceEquals(_viewModel, vm))
                return;
            if (vm.IsBusy && await MainWindowMessages.ShowForAsync(this, LocalizationManager.Instance.String_Window_ConfirmCloseBusy,
                    vm.WindowTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != MessageBoxResult.Yes)
                return;
            if (!IsVisible || !ReferenceEquals(_viewModel, vm))
                return;

            _closeApproved = true;
            WindowCommands.CloseWhenIdle(this, vm, () => vm.IsBusy);
            // 确认关闭后，先取消任务再释放 ModalGate，避免等待中的导出继续弹出保存框。
            vm.CancelCommand.Execute(null);
        }
        finally
        {
            _closePromptActive = false;
            vm.ModalGate.Release();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel?.OnClosed();
        _viewModel = null;
        base.OnClosed(e);
    }
}
