using System;
using System.Threading.Tasks;
using Avalonia.Interactivity;
using Classic.Avalonia.Theme;
using Classic.CommonControls.Dialogs;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels.Application;
using TSCutter.GUI.Web;

namespace TSCutter.GUI.Views.Application;

public partial class McpServiceWindow : ClassicWindow
{
    private McpServiceWindowViewModel? _source;

    public McpServiceWindow()
    {
        InitializeComponent();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        UpdateSource(DataContext as McpServiceWindowViewModel);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (IsVisible)
            UpdateSource(DataContext as McpServiceWindowViewModel);
    }

    protected override void OnClosed(EventArgs e)
    {
        // 用标题栏关闭时同样保存端口和局域网访问；关闭或更换上下文时解除旧订阅，避免视图模型和服务继续持有窗口。
        _source?.SaveEndpoint();
        UpdateSource(null);
        base.OnClosed(e);
    }

    private void UpdateSource(McpServiceWindowViewModel? source)
    {
        if (ReferenceEquals(_source, source))
            return;
        if (_source != null)
        {
            _source.RequestClose -= Close;
            _source.DetachMcpStatus();
        }
        _source = source;
        if (_source != null)
        {
            _source.RequestClose += Close;
            _source.AttachMcpStatus();
        }
    }

    private async void StartStopButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not McpServiceWindowViewModel viewModel)
            return;
        await viewModel.StartOrStopAsync();
        // 首次启动成功后再显示令牌，用户复制配置时客户端就能连接，无需先关闭对话框。
        if (_source == viewModel && viewModel.IsMcpServiceRunning && !viewModel.HasMcpToken)
            await ShowNewMcpTokenAsync();
    }

    private async void McpTokenButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not McpServiceWindowViewModel viewModel)
            return;
        if (viewModel.HasMcpToken && await MainWindowMessages.ShowForAsync(this, LocalizationManager.Instance.String_Settings_McpRegenerateConfirm,
                LocalizationManager.Instance.String_Settings_McpToken, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != MessageBoxResult.Yes)
            return;
        await ShowNewMcpTokenAsync();
    }

    private async Task ShowNewMcpTokenAsync()
    {
        if (DataContext is not McpServiceWindowViewModel viewModel || !viewModel.IsMcpServiceAvailable)
            return;
        var strings = LocalizationManager.Instance;
        var secret = viewModel.CreateMcpToken();
        await WebUiLauncher.ShowMcpTokenAsync(this, strings.String_Settings_McpToken, strings.String_Settings_McpServiceName,
            secret, viewModel.McpAddress, plainHttpNotice: viewModel.McpServiceAllowLan);
    }
}
