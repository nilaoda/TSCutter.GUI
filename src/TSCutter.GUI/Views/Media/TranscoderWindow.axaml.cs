using System;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Classic.Avalonia.Theme;
using TSCutter.GUI.Themes;
using TSCutter.GUI.Utils.Files;
using TSCutter.GUI.ViewModels.Media;
using TSCutter.GUI.Web;

namespace TSCutter.GUI.Views.Media;

public partial class TranscoderWindow : ClassicWindow
{
    // 小于这个宽度时，设置移到任务列表下方。
    private const double NarrowWidth = 720;
    private bool? isNarrow;

    public TranscoderWindow()
    {
        InitializeComponent();
        WindowCommands.ConfirmBeforeClose(this, () => ViewModel is { IsRunning: true });
        WindowCommands.FitInWebViewport(this);
        Closing += OnClosing;
        TaskList.AddHandler(KeyDownEvent, OnTaskListKeyDown, RoutingStrategies.Bubble);
        SizeChanged += (_, args) => ArrangeSettings(args.NewSize.Width);

        // 网页端不能把浏览器中的文件拖进来。
        if (WebUiSession.Current is not null || MediaFileAccess.Current.IsRestricted)
            return;
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    private TranscoderWindowViewModel? ViewModel => DataContext as TranscoderWindowViewModel;

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (ViewModel is { } viewModel)
            await viewModel.DetectEncodersAsync();
    }

    private void ArrangeSettings(double width)
    {
        var narrow = width < NarrowWidth;
        if (isNarrow == narrow)
            return;
        isNarrow = narrow;
        Body.ColumnDefinitions = new ColumnDefinitions(narrow ? "*" : "*,320");
        Body.RowDefinitions = new RowDefinitions(narrow ? "2*,3*" : "*");
        Grid.SetColumn(SettingsPane, narrow ? 0 : 1);
        Grid.SetRow(SettingsPane, narrow ? 1 : 0);
    }

    private void OnSavePreset(object? sender, RoutedEventArgs e) =>
        Dispatcher.UIThread.Post(() => PresetNameBox.Focus(), DispatcherPriority.Loaded);

    private void OnPresetNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape) || ViewModel?.Settings is not { } settings)
            return;
        e.Handled = true;
        if (e.Key == Key.Escape)
            settings.CancelPresetCommand.Execute(null);
        else if (settings.ConfirmPresetCommand.CanExecute(null))
            settings.ConfirmPresetCommand.Execute(null);
    }

    private void OnTaskListKeyDown(object? sender, KeyEventArgs e)
    {
        var remove = e.Key == Key.Delete || e.Key == Key.Back && (OperatingSystem.IsMacOS() || WebUiSession.Current is not null);
        if (!remove || e.KeyModifiers != KeyModifiers.None || e.Source is TextBox || ViewModel?.RemoveCommand.CanExecute(null) != true)
            return;
        e.Handled = true;
        ViewModel.RemoveCommand.Execute(null);
        // 焦点原来在被移除的行上，移到接下来选中的一行，可以连续按键移除。
        Dispatcher.UIThread.Post(() =>
        {
            if (TaskList.SelectedIndex >= 0)
                TaskList.ContainerFromIndex(TaskList.SelectedIndex)?.Focus();
        }, DispatcherPriority.Loaded);
    }

    private static void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        var paths = e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>()
            .Select(file => file.TryGetLocalPath()).OfType<string>().Where(File.Exists).ToArray() ?? [];
        if (paths.Length > 0 && ViewModel is { } viewModel)
            await viewModel.AddPathsAsync(paths);
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (e.Cancel || ViewModel is not { IsRunning: true } viewModel)
            return;
        // 等当前任务停下并清理完再关闭，任务列表保留。
        e.Cancel = true;
        WindowCommands.CloseWhenIdle(this, viewModel, () => viewModel.IsRunning);
        viewModel.StopCommand.Execute(null);
    }
}
