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
        // 关闭或更换上下文时解除旧订阅，避免视图模型和服务继续持有窗口。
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
            _source.McpTokenRequested -= OnMcpTokenRequested;
            _source.DetachMcpStatus();
        }
        _source = source;
        if (_source != null)
        {
            _source.RequestClose += Close;
            _source.McpTokenRequested += OnMcpTokenRequested;
            _source.AttachMcpStatus();
        }
    }

    // 勾选启用 MCP 服务时还没有令牌：生成一个并显示，客户端需要它才能连接。
    private async void OnMcpTokenRequested() => await ShowNewMcpTokenAsync();

    private async void McpTokenButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not McpServiceWindowViewModel viewModel)
            return;
        if (viewModel.HasMcpToken && await MessageBox.ShowDialog(this, LocalizationManager.Instance.String_Settings_McpRegenerateConfirm,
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
