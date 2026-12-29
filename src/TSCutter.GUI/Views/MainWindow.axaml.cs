using System;
using System.Collections.Generic;
using System.Linq;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Classic.Avalonia.Theme;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using TSCutter.GUI.Controls;
using TSCutter.GUI.Themes;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Services.Mcp;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Web;
using TSCutter.GUI.ViewModels;
using TSCutter.GUI.ViewModels.Editing.Export;
using TSCutter.GUI.ViewModels.Preview;

namespace TSCutter.GUI.Views;

public partial class MainWindow : ClassicWindow
{
    // 隐藏的节目/字幕列不保留宽度，其余选择器按比例共享同一行。
    public static FuncValueConverter<bool, GridLength> OptionalTrackColumnWidthConverter { get; } =
        new(visible => visible ? new GridLength(1, GridUnitType.Star) : new GridLength(0));

    // 视频选择框显示时占较宽的比例，隐藏时不占位。
    public static FuncValueConverter<bool, GridLength> OptionalWideTrackColumnWidthConverter { get; } =
        new(visible => visible ? new GridLength(2, GridUnitType.Star) : new GridLength(0));

    // 视频选择框隐藏时由末尾的空白列占用剩余宽度，其他选择框不被拉得过宽。
    public static FuncValueConverter<bool, GridLength> TrackSpacerColumnWidthConverter { get; } =
        new(videoVisible => videoVisible ? new GridLength(0) : new GridLength(1, GridUnitType.Star));

    // 提前创建禁用条目，鼠标和未展开时的键盘导航都不能选中不支持的音轨。
    public static FuncValueConverter<IReadOnlyList<PreviewAudioTrackOption>?, ComboBoxItem[]?> AudioTrackItemsConverter { get; } =
        new(items => items?.Select(item =>
            new ComboBoxItem { Content = item, Tag = item, IsEnabled = item.CanDecode }).ToArray());

    private MainWindowViewModel ViewModel => (DataContext as MainWindowViewModel)!;
    private MainWindowViewModel? _boundViewModel;
    private bool _restoreExportQueueTab;
    private bool _restoreFocusOnActivation;
    private bool _closePromptActive;
    private bool _closeApproved;
    private bool _playbackSpacePressed;
    private KeyBinding[]? _suspendedEditorShortcuts;
    private bool IsLocalEditorLocked => _suspendedEditorShortcuts is not null;
    private readonly DispatcherTimer _dropMaskWatchdog = new()
    {
        Interval = TimeSpan.FromMilliseconds(500)
    };
    private DateTime _lastDragActivityUtc;
    
    public MainWindow()
    {
        AddClipShortcutCommand = YieldToTextEntry(vm => vm.AddClipCommand);
        MarkStartShortcutCommand = YieldToTextEntry(vm => vm.MarkClipStartShortcutCommand);
        MarkEndShortcutCommand = YieldToTextEntry(vm => vm.MarkClipEndShortcutCommand);
        JumpToClipStartShortcutCommand = YieldToTextEntry(vm => vm.JumpToSelectedClipStartCommand);
        JumpToClipEndShortcutCommand = YieldToTextEntry(vm => vm.JumpToSelectedClipEndCommand);
        PreviousKeyFrameShortcutCommand = YieldToTextEntry(vm => vm.ResultPreview.IsActive ? vm.ResultPreview.PreviousJointCommand : vm.Preview.PrevGopClickCommand);
        Back10KeyFramesShortcutCommand = YieldToTextEntry(vm => vm.Preview.Prev10GopClickCommand);
        NextKeyFrameShortcutCommand = YieldToTextEntry(vm => vm.ResultPreview.IsActive ? vm.ResultPreview.NextJointCommand : vm.Preview.NextGopClickCommand);
        Forward10KeyFramesShortcutCommand = YieldToTextEntry(vm => vm.Preview.Next10GopClickCommand);
        PreviousFrameShortcutCommand = YieldToTextEntry(vm => vm.Preview.PreviousFrameCommand);
        NextFrameShortcutCommand = YieldToTextEntry(vm => vm.Preview.NextFrameCommand);
        ToggleVideoFullScreenCommand = new(ToggleVideoFullScreen,
            () => IsVideoFullScreen || !IsLocalEditorLocked && DataContext is MainWindowViewModel { IsVideoInitialized: true });
        InitializeComponent();
        WebUiMenu.IsVisible = WebUiSession.Current is null;
        ExitMenu.IsEnabled = WebUiMenu.IsVisible;
        // 桌面端管理本机服务和远程剪辑账号的令牌；网页端只有多用户账号模式能管理本账号的令牌，单用户配对模式不提供 MCP。
        McpServiceMenu.IsVisible = McpAccountTokensMenu.IsVisible = WebUiMenu.IsVisible;
        McpOwnTokensMenu.IsVisible = WebUiSession.HasAccountTokens;
        McpMenu.IsVisible = WebUiMenu.IsVisible || McpOwnTokensMenu.IsVisible;
        Classes.Set("web-ui-main-window", !WebUiMenu.IsVisible);
        if (WebUiMenu.IsVisible)
        {
            UpdateWebUiRunningNotice();
            WebUiLauncher.RunningChanged += UpdateWebUiRunningNotice;
            Closed += (_, _) => WebUiLauncher.RunningChanged -= UpdateWebUiRunningNotice;
        }
        InitializeFullScreenPlayback();
        InitializeExpandedKeyFrameStrip();
        // 缩略图大小改变时立即按新尺寸更新可见数量：主窗口随后按新尺寸重新解码，直接使用新数量，不必等到重新布局。
        KeyFrameStripView.PropertyChanged += (_, e) =>
        {
            if (e.Property == KeyFrameStripControl.ThumbnailSizeProperty)
                SyncKeyFrameStripCapacity();
        };

        // Windows 平面主题的窗口内菜单和标题区占用更多高度，启动时为 16:9 预览补足空间。
        if (CustomTheme.IsWindows8(ActualThemeVariant) || CustomTheme.IsWindows10(ActualThemeVariant) ||
            CustomTheme.IsWindows11(ActualThemeVariant))
            Height = 772;

        PropertyChanged += OnInitialVisibilityChanged;

        if (OperatingSystem.IsMacOS() && WebUiSession.Current is null)
        {
            var menuBar = new MacOSMenuBar(this, AppMenu, AppMenuFrame);
            Closed += (_, _) => menuBar.Dispose();
        }

        WeakReferenceMessenger.Default.Register<FitMessage>(this, (r, m) =>
        {
            if (ImageViewer.FitCommand.CanExecute(null))
            {
                ImageViewer.FitCommand.Execute(null);
            }
        });

        DataContextChanged += (_, _) => BindViewModel(DataContext as MainWindowViewModel);
        // XAML 可能已在 InitializeComponent 中设置 DataContext，首次创建也需要绑定。
        BindViewModel(DataContext as MainWindowViewModel);
        Closed += (_, _) => BindViewModel(null);
        ImageViewer.SizeChanged += (_, _) => (DataContext as MainWindowViewModel)?.Playback.UpdatePresentationSize();
        // 窗口变窄时先隐藏缩放比例文字，让工具栏右侧的剪辑方式按钮成对留在工具栏上，不被收进溢出菜单。
        // “预览”按钮同时改为标记按钮旁的图标，为静音按钮和导出按钮让出位置。
        SizeChanged += (_, e) =>
            ZoomFactorText.IsVisible = ResultPreviewSlot.IsVisible = e.NewSize.Width >= CompactToolbarWidth;
        ScalingChanged += (_, _) => (DataContext as MainWindowViewModel)?.Playback.UpdatePresentationSize();
        Activated += MainWindow_OnActivated;
        Deactivated += (_, _) =>
        {
            _playbackSpacePressed = false;
            HideDropMask();
        };
        AddHandler(PointerPressedEvent, (_, _) => HideDropMask(),
            RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerPressedEvent, ClipCard_OnPreviewPointerPressed, RoutingStrategies.Tunnel);
        // 播放空格接管完整的按下/松开序列：Button 在 KeyUp 仍可能触发点击，
        // 仅拦截 KeyDown 无法避免重复切换；文本输入控件在处理函数内排除。
        AddHandler(KeyDownEvent, MainWindow_OnPreviewKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, MainWindow_OnPreviewKeyUp, RoutingStrategies.Tunnel);
        AddHandler(DragDrop.DragEnterEvent, DropSurface_OnDragActive,
            RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(DragDrop.DragOverEvent, DropSurface_OnDragActive,
            RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(DragDrop.DragLeaveEvent, DropSurface_OnDragLeave,
            RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(DragDrop.DropEvent, DropSurface_OnDrop,
            RoutingStrategies.Bubble, handledEventsToo: true);
        _dropMaskWatchdog.Tick += (_, _) =>
        {
            if (DateTime.UtcNow - _lastDragActivityUtc > TimeSpan.FromSeconds(3))
                HideDropMask();
        };
    }

    private void UpdateWebUiRunningNotice()
    {
        var running = WebUiLauncher.IsRunning;
        if (running == IsLocalEditorLocked)
            return;

        if (running)
        {
            // Avalonia 在路由 KeyDown 前处理窗口级快捷键，停用菜单和编辑区时也要移除这些绑定。
            _suspendedEditorShortcuts = KeyBindings.ToArray();
            KeyBindings.Clear();
            _playbackSpacePressed = false;
            HideDropMask();
            if (IsVideoFullScreen)
                ToggleVideoFullScreen();
            _boundViewModel?.Playback.Pause(navigation: false);
        }
        else
        {
            foreach (var binding in _suspendedEditorShortcuts!)
                KeyBindings.Add(binding);
            _suspendedEditorShortcuts = null;
        }

        AppMenu.IsEnabled = EditorControls.IsEnabled = EditorStatusBar.IsEnabled = FullScreenSurface.IsEnabled =
            DurationNoticeBar.IsEnabled = !running;
        DragDrop.SetAllowDrop(this, !running);
        WebUiRunningNotice.IsVisible = running;
        ToggleVideoFullScreenCommand.NotifyCanExecuteChanged();
    }

    private async void WebUiMenu_OnClick(object? sender, RoutedEventArgs e)
    {
        if (WebUiSession.Current is null)
            await WebUiLauncher.ShowAsync(this);
    }

    private async void McpAccountTokensMenu_OnClick(object? sender, RoutedEventArgs e)
    {
        if (WebUiSession.Current is null)
            await WebUiLauncher.ShowAsync(this, accounts: true);
    }

    private async void McpOwnTokensMenu_OnClick(object? sender, RoutedEventArgs e) => await WebUiLauncher.ShowOwnMcpTokensAsync(this);

    private Avalonia.PixelSize GetPlaybackTargetSize() => new(
        Math.Max(1, (int)Math.Ceiling(ImageViewer.Bounds.Width * RenderScaling)),
        Math.Max(1, (int)Math.Ceiling(ImageViewer.Bounds.Height * RenderScaling)));

    private void BindViewModel(MainWindowViewModel? vm)
    {
        if (ReferenceEquals(vm, _boundViewModel))
            return;
        if (_boundViewModel is { } previous)
        {
            previous.Clips.CollectionChanged -= OnClipsCollectionChanged;
            previous.RecentItems.Items.CollectionChanged -= OnRecentItemsChanged;
            previous.PropertyChanged -= FullScreenViewModelChanged;
            previous.PropertyChanged -= EditorViewModelChanged;
            previous.ExportSettings.CutMode.PropertyChanged -= CutModeChanged;
            previous.PropertyChanged -= CollapseKeyFrameStripWhenUnavailable;
            previous.Strip.PropertyChanged -= CollapseKeyFrameStripWhenUnavailable;
            previous.Playback.PropertyChanged -= CollapseKeyFrameStripWhenUnavailable;
            previous.Playback.PropertyChanged -= FullScreenPlaybackChanged;
            if (previous.Playback.TargetSizeProvider == GetPlaybackTargetSize)
                previous.Playback.TargetSizeProvider = null;
        }
        _boundViewModel = vm;
        ToggleVideoFullScreenCommand.NotifyCanExecuteChanged();
        if (vm is null)
            return;
        vm.Playback.TargetSizeProvider = GetPlaybackTargetSize;
        vm.Playback.UpdatePresentationSize();
        vm.Clips.CollectionChanged += OnClipsCollectionChanged;
        vm.RecentItems.Items.CollectionChanged += OnRecentItemsChanged;
        vm.PropertyChanged += FullScreenViewModelChanged;
        vm.PropertyChanged += EditorViewModelChanged;
        vm.ExportSettings.CutMode.PropertyChanged += CutModeChanged;
        vm.PropertyChanged += CollapseKeyFrameStripWhenUnavailable;
        vm.Strip.PropertyChanged += CollapseKeyFrameStripWhenUnavailable;
        vm.Playback.PropertyChanged += CollapseKeyFrameStripWhenUnavailable;
        vm.Playback.PropertyChanged += FullScreenPlaybackChanged;
        SyncJoinerEditMode();
        SyncCutModeButton();
        SyncKeyFrameStripCapacity();
        RebuildRecentMenu();
    }

    private void OnRecentItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildRecentMenu();

    // 子菜单条目随列表重建（切换语言后列表也会重建）；macOS 原生菜单跟随 Items 的变化同步。
    // 列表为空时保留一个不可用的提示项，菜单仍显示为子菜单。
    private void RebuildRecentMenu()
    {
        var vm = _boundViewModel;
        RecentMenu.Items.Clear();
        if (vm is null || !vm.RecentItems.HasItems)
        {
            RecentMenu.Items.Add(new MenuItem
            {
                Header = LocalizationManager.Instance.String_Recent_Empty,
                IsEnabled = false
            });
            return;
        }
        foreach (var row in vm.RecentItems.Items)
        {
            var item = new MenuItem
            {
                Header = row.MenuHeader,
                Command = vm.RecentItems.OpenCommand,
                CommandParameter = row
            };
            ToolTip.SetTip(item, row.ToolTip);
            RecentMenu.Items.Add(item);
        }
        RecentMenu.Items.Add(new Separator());
        RecentMenu.Items.Add(new MenuItem
        {
            Header = LocalizationManager.Instance.String_Recent_Clear,
            Command = vm.RecentItems.ClearCommand
        });
    }

    private void EditorViewModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.IsEditingJoinerEntry))
            SyncJoinerEditMode();
    }

    private void CutModeChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CutModeViewModel.IsFrameAccurateMode))
            SyncCutModeButton();
    }

    private void SyncJoinerEditMode()
    {
        if (_boundViewModel?.IsEditingJoinerEntry != true)
        {
            ExportQueueTab.IsVisible = true;
            if (_restoreExportQueueTab)
                RightTabControl.SelectedItem = ExportQueueTab;
            _restoreExportQueueTab = false;
            return;
        }

        _restoreExportQueueTab = RightTabControl.SelectedItem == ExportQueueTab;
        RightTabControl.SelectedIndex = 0;
        ExportQueueTab.IsVisible = false;
        if (!IsVisible)
            return;
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        if (IsVideoFullScreen)
            RequestFullScreenWindowState(fullScreenRestoreState);
        Activate();
    }

    // 帧精确开关的选中状态始终取自实际模式：点击只请求切换，按钮自身的翻转不作数；
    // 切换被拦截或素材不支持时，按钮回到原状态。
    private void SyncCutModeButton() => CutFrameAccurateButton.IsChecked = _boundViewModel?.ExportSettings.CutMode.IsFrameAccurateMode == true;

    private void MainWindow_OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (IsLocalEditorLocked)
            return;
        if (e.Key == Key.Space && _playbackSpacePressed)
        {
            e.Handled = true;
            return;
        }
        if (HandleExpandedKeyFrameStripKey(e) || HandleFullScreenKey(e))
            return;
        if (e.Key != Key.Space || e.KeyModifiers != KeyModifiers.None)
            return;
        var vm = DataContext as MainWindowViewModel;
        if (vm is null || !vm.Playback.CanToggle)
            return;
        if (IsTextInputFocused())
            return;
        e.Handled = true;
        TogglePlaybackFromSpace();
    }

    // 弹出的菜单和下拉框先用 Esc 关闭自己，没有控件处理时才退出成片预览。
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None ||
            DataContext is not MainWindowViewModel { ResultPreview.IsActive: true } vm)
            return;
        vm.ResultPreview.ExitCommand.Execute(null);
        e.Handled = true;
    }

    private void TogglePlaybackFromSpace()
    {
        if (_playbackSpacePressed)
            return;
        _playbackSpacePressed = true;
        ViewModel.Playback.ToggleCommand.Execute(null);
    }

    private void MainWindow_OnPreviewKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || !_playbackSpacePressed)
            return;
        _playbackSpacePressed = false;
        e.Handled = true;
    }

    // 不带 Ctrl 的单键快捷键。不可执行时按键交给焦点控件，例如在音频延迟框中输入正号或移动光标。
    public RelayCommand AddClipShortcutCommand { get; }
    public RelayCommand MarkStartShortcutCommand { get; }
    public RelayCommand MarkEndShortcutCommand { get; }
    public RelayCommand JumpToClipStartShortcutCommand { get; }
    public RelayCommand JumpToClipEndShortcutCommand { get; }
    public RelayCommand PreviousKeyFrameShortcutCommand { get; }
    public RelayCommand Back10KeyFramesShortcutCommand { get; }
    public RelayCommand NextKeyFrameShortcutCommand { get; }
    public RelayCommand Forward10KeyFramesShortcutCommand { get; }
    public RelayCommand PreviousFrameShortcutCommand { get; }
    public RelayCommand NextFrameShortcutCommand { get; }

    // 转发到视图模型的命令；焦点在输入框中时不可执行，KeyBinding 不处理该按键。
    private RelayCommand YieldToTextEntry(Func<MainWindowViewModel, ICommand> command) =>
        new(() =>
            {
                if (DataContext is MainWindowViewModel vm)
                    command(vm).Execute(null);
            },
            () => !IsTextEntryFocused() && DataContext is MainWindowViewModel vm && command(vm).CanExecute(null));

    // 聚焦链上有可输入文字的控件时，字符快捷键让给输入。
    private bool IsTextEntryFocused()
    {
        var focused = FocusManager?.GetFocusedElement() as Avalonia.Visual;
        for (Avalonia.Visual? visual = focused; visual is not null && !ReferenceEquals(visual, this);
             visual = visual.GetVisualParent())
        {
            if (visual is TextBox or NumericUpDown or AutoCompleteBox)
                return true;
        }
        return false;
    }

    // 聚焦链上出现文本输入、下拉、菜单等控件时不抢占空格，保留其正常交互。
    private bool IsTextInputFocused()
    {
        var focused = FocusManager?.GetFocusedElement() as Avalonia.Visual;
        for (Avalonia.Visual? visual = focused; visual is not null && !ReferenceEquals(visual, this);
             visual = visual.GetVisualParent())
        {
            if (visual is TextBox or NumericUpDown or AutoCompleteBox or ComboBox or Menu
                or MenuItem or CalendarDatePicker or Slider or CheckBox)
                return true;
        }
        return false;
    }

    private void DropSurface_OnDragActive(object? sender, DragEventArgs e)
    {
        if (RejectDropDuringWebEditing(e))
            return;

        ViewModel.DragOverCommand.Execute(e);
        if (e.DragEffects == DragDropEffects.None)
        {
            HideDropMask();
            return;
        }

        _lastDragActivityUtc = DateTime.UtcNow;
        DropMask.IsVisible = true;
        _dropMaskWatchdog.Start();
    }

    private void DropSurface_OnDragLeave(object? sender, DragEventArgs e)
    {
        // 拖入遮挡窗口时，离开事件的坐标仍可能位于本窗口范围内。
        HideDropMask();
    }

    private void DropSurface_OnDrop(object? sender, DragEventArgs e)
    {
        HideDropMask();
        if (!RejectDropDuringWebEditing(e))
            ViewModel.DropCommand.Execute(e);
    }

    private bool RejectDropDuringWebEditing(DragEventArgs e)
    {
        if (!IsLocalEditorLocked)
            return false;

        e.DragEffects = DragDropEffects.None;
        e.Handled = true;
        return true;
    }

    private void HideDropMask()
    {
        DropMask.IsVisible = false;
        _dropMaskWatchdog.Stop();
    }

    private void OnClipsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add)
        {
            Dispatcher.UIThread.Post(() =>
            {
                ClipsScrollViewer.ScrollToEnd();
            }, DispatcherPriority.Loaded);
        }
    }

    private async void Window_OnClosing(object? sender, WindowClosingEventArgs e)
    {
        // 远程主窗口由宿主控制生命周期，浏览器中的关闭请求不能结束工作区。
        if (WebUiSession.Current is not null && e.CloseReason == WindowCloseReason.WindowClosing)
        {
            e.Cancel = true;
            return;
        }
        HideDropMask();
        var remoteRunning = WebUiLauncher.IsRunning;
        var mcpRunning = DesktopMcpService.Current?.Status.State == DesktopMcpState.Running;
        if (!_closeApproved && (_closePromptActive || remoteRunning || mcpRunning || ViewModel.IsEditingJoinerEntry || ViewModel.Project.HasUnsavedChanges))
        {
            e.Cancel = true;
            if (_closePromptActive)
                return;
            _closePromptActive = true;
            try
            {
                if (remoteRunning && !await WebUiLauncher.ConfirmOwnerCloseAsync(this))
                    return;
                if (mcpRunning && !await WebUiLauncher.ConfirmCloseAsync(this, LocalizationManager.Instance.String_Mcp_ServiceTitle,
                        LocalizationManager.Instance.String_Mcp_ExitWarning))
                    return;
                if (!await ViewModel.Project.ConfirmReplacementAsync())
                    return;

                _closeApproved = true;
                Close();
            }
            finally
            {
                _closeApproved = false;
                _closePromptActive = false;
            }
            return;
        }
        // 正常关闭：删除本实例的恢复文件，下次启动不再提示恢复。
        ViewModel.StopJoinerUpdates();
        ViewModel.Project.Recovery.DiscardOnExit();
        ViewModel.Close();
    }

    private void ClipCard_OnPreviewPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta | KeyModifiers.Shift)) == 0 ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.Source is not Avalonia.Visual source)
            return;
        var card = source.GetVisualAncestors().Prepend(source).OfType<Border>()
            .FirstOrDefault(border => border.Classes.Contains("clip-card"));
        if (card?.DataContext is not PickedClip clip)
            return;
        // 修饰键点击只改变勾选，避免缩略图按钮随后跳转。
        ViewModel.SelectClip(clip, e.KeyModifiers);
        e.Handled = true;
    }

    private void ClipCard_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border { DataContext: PickedClip clip } card ||
            !e.GetCurrentPoint(card).Properties.IsLeftButtonPressed)
            return;
        // 复选框和缩略图按钮各自处理点击：点复选框不改变当前编辑的片段。
        if (e.Source is Avalonia.Visual source &&
            (source is Button || source.GetVisualAncestors().OfType<Button>().Any()))
            return;
        ViewModel.SelectClip(clip);
    }

    private void ClipSelection_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: PickedClip clip })
        {
            ViewModel.SelectClip(clip, KeyModifiers.Control);
            e.Handled = true;
        }
    }

    private void ClipCardMenu_OnOpening(object? sender, CancelEventArgs e) => e.Cancel = !ViewModel.ClipExport.CanExportOnly;

    private void ExportOnlyClip_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: PickedClip clip })
            ViewModel.ClipExport.ExportOnlyCommand.Execute(clip);
    }

    private void QueueRemove_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is TextBlock { DataContext: ExportQueueItem item })
        {
            ViewModel.ExportQueue.RemoveCommand.Execute(item);
        }
    }

    private async void Timeline_OnSeekRequested(object? sender, double time) =>
        await SeekPreviewAsync(time, () => ViewModel.ResultPreview.SeekSourceTimeAsync(time));

    private async void Timeline_OnJointRequested(object? sender, int joint) => await ViewModel.ResultPreview.GoToJointAsync(joint);

    private async Task SeekPreviewAsync(double time, Func<Task> seek)
    {
        if (!ViewModel.IsVideoInitialized)
        {
            MainTimeline.CompletePendingSeek();
            return;
        }

        try
        {
            MainTimeline.IsEnabled = false;
            if (!ViewModel.Playback.IsTimelineScrubActive)
                ViewModel.Playback.BeginTimelineScrub();
            ViewModel.Strip.BeginScrub();
            ViewModel.Strip.Request(time, immediate: true);
            await ViewModel.Preview.Scrub.CompleteAsync();
            await seek();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
        }
        finally
        {
            ViewModel.Strip.EndScrub(ViewModel.Preview.CurrentTime);
            ViewModel.Playback.EndTimelineScrub();
            MainTimeline.CompletePendingSeek();
            MainTimeline.IsEnabled = true;
        }
    }

    private void Timeline_OnScrubStarted(object? sender, EventArgs e)
    {
        ViewModel.Playback.BeginTimelineScrub();
        ViewModel.Strip.BeginScrub();
        ViewModel.Preview.Scrub.Begin();
    }

    private void Timeline_OnScrubPositionChanged(object? sender, double time) =>
        ViewModel.Strip.Request(time);

    private const double CompactToolbarWidth = 860;

    private void PreviewVolumeSlot_OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        // 模板直接使用 Width 布置轨道，必须先限制实际传入值，避免滑块被放到可见区域之外。
        // 放不下最短的音量条时只留静音按钮，避免与导出按钮重叠。
        PreviewVolumeSlider.IsVisible = e.NewSize.Width >= PreviewVolumeSlider.MinWidth;
        PreviewVolumeSlider.Width = Math.Clamp(e.NewSize.Width, PreviewVolumeSlider.MinWidth, PreviewVolumeSlider.MaxWidth);
    }

    private void KeyFrameStrip_OnSizeChanged(object? sender, SizeChangedEventArgs e) => SyncKeyFrameStripCapacity();

    private void SyncKeyFrameStripCapacity()
    {
        if (DataContext is MainWindowViewModel vm && KeyFrameStripView.Bounds.Width >= 24)
            vm.Strip.KeyFrames.SetVisibleCount(KeyFrameStripView.VisibleCapacity * KeyFrameStripRows);
    }

    private async void KeyFrameStrip_OnSeekRequested(object? sender, KeyFrameStripItem frame)
    {
        if (MainTimeline.IsEffectivelyEnabled && !ViewModel.Preview.IsDecoding && ViewModel.Preview.CanToggleOptions)
            await SeekPreviewAsync(frame.Timestamp.TotalSeconds, () => ViewModel.ResultPreview.IsActive
                ? ViewModel.ResultPreview.SeekSourceTimeAsync(frame.Timestamp.TotalSeconds) : ViewModel.Preview.SeekToKeyFrameAndDrawFrameAsync(frame.Pts));
    }

    // 单击节目带上的一段：与点击时间轴相同地跳到它的开始。
    private async void TimelineSegmentBand_OnSeekRequested(object? sender, TimelineSegmentItem item)
    {
        if (!MainTimeline.IsEffectivelyEnabled || ViewModel.Preview.IsDecoding || !ViewModel.Preview.CanToggleOptions)
            return;
        var time = item.JumpStartSeconds;
        await SeekPreviewAsync(time, () => ViewModel.ResultPreview.SeekSourceTimeAsync(time));
    }

    // 解码期间的透明遮罩拦截全部输入；滚轮落在导航条上，或落在设为滚轮定位的预览画面、时间轴上时，
    // 仍按滚轮定位处理，定位过程中继续滚动的格数得以累计。
    private void DecodingOverlay_OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        var input = ViewModel.ViewerPreferences.Input;
        var zoomModifier = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        var navigate = ContainsPointer(KeyFrameStripView, e)
            || !zoomModifier && input.PreviewWheelAction == PreviewWheelAction.Navigate && ContainsPointer(ImageViewer, e)
            // 时间轴上按住 Shift 滚动用于平移，解码期间不转为定位。
            || !zoomModifier && !e.KeyModifiers.HasFlag(KeyModifiers.Shift)
                && input.TimelineWheelAction == TimelineWheelAction.Navigate && ContainsPointer(MainTimeline, e);
        if (navigate)
            e.Handled = KeyFrameStripView.ApplyWheel(e);
    }

    private static bool ContainsPointer(Control control, PointerEventArgs e) =>
        control.IsEffectivelyVisible && new Avalonia.Rect(control.Bounds.Size).Contains(e.GetPosition(control));

    // 预览画面与时间轴设为滚轮定位时，与导航条共用滚动累计量、步长和方向。
    private void WheelNavigation_OnRequested(object? sender, PointerWheelEventArgs e) =>
        e.Handled = KeyFrameStripView.ApplyWheel(e);

    // 滚轮定位：默认两种剪辑模式均按关键帧移动（与方向键的条件相同），可设为智能剪辑模式下按帧移动。
    private async void KeyFrameStrip_OnWheelStepRequested(object? sender, int steps)
    {
        // 是否接受由视图模型判断：滚轮定位进行中时继续累计格数。
        if (!MainTimeline.IsEffectivelyEnabled)
            return;
        try
        {
            await ViewModel.Strip.ScrollAsync(steps);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
        }
    }

    private void Timeline_OnScrubPreviewRequested(object? sender, double time) =>
        ViewModel.Preview.Scrub.Request(time, ImageViewer.GetDecodeTargetSize());

    private async void Timeline_OnScrubCanceled(object? sender, EventArgs e)
    {
        var vm = ViewModel;
        try
        {
            // 取消拖动也需等预览工作退出，避免恢复播放后旧预览再覆盖画面。
            await vm.Preview.Scrub.CompleteAsync();
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
        }
        finally
        {
            vm.Strip.EndScrub(vm.Preview.CurrentTime);
            vm.Playback.EndTimelineScrub();
        }
    }

    private void Timeline_OnPanRequested(object? sender, double start) =>
        ViewModel.Preview.TimelineViewport.ViewStart = start;

    private void Timeline_OnZoomRequested(object? sender, TimelineZoomRequestEventArgs e) =>
        ViewModel.Preview.TimelineViewport.SetZoomLevel(e.ZoomLevel, e.AnchorTime);

    private void Timeline_OnFitRequested(object? sender, EventArgs e) =>
        ViewModel.Preview.TimelineViewport.Fit();

    public void RestoreFocusAfterOverview()
    {
        _restoreFocusOnActivation = true;
        Activate();
        IsEnabled = true;
        MainTimeline.Focus(NavigationMethod.Unspecified, KeyModifiers.None);
        DispatcherTimer.RunOnce(
            () =>
            {
                if (_restoreFocusOnActivation)
                {
                    _restoreFocusOnActivation = false;
                    RestoreFocusCore();
                }
            },
            TimeSpan.FromMilliseconds(120),
            DispatcherPriority.Input);
    }

    private void MainWindow_OnActivated(object? sender, EventArgs e)
    {
        if (!_restoreFocusOnActivation)
            return;
        _restoreFocusOnActivation = false;
        Dispatcher.UIThread.Post(RestoreFocusCore, DispatcherPriority.Input);
    }

    private void RestoreFocusCore()
    {
        Activate();
        IsEnabled = true;
        MainTimeline.Focus(NavigationMethod.Unspecified, KeyModifiers.None);
    }
}
