using System;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Services.Mcp;
using TSCutter.GUI.Web;

namespace TSCutter.GUI.ViewModels.Application;

// 本机 MCP 服务的设置：启用、端口和局域网访问随“确定”或“应用”生效；访问令牌在生成时立即保存。
public partial class SettingsWindowViewModel
{
    // 只有桌面端进程提供本机 MCP 服务；网页端编辑进程中隐藏这一页，也不启动服务。
    private readonly DesktopMcpService? _mcpService = WebUiSession.Current is null ? DesktopMcpService.Current : null;
    private bool _loadingMcp;

    [ObservableProperty]
    private bool _mcpServiceEnabled;

    [ObservableProperty]
    private decimal? _mcpServicePort = AppConfig.DefaultMcpServicePort;

    [ObservableProperty]
    private bool _mcpServiceAllowLan;

    [ObservableProperty]
    private string _mcpTokenText = "";

    [ObservableProperty]
    private string _mcpTokenButtonText = "";

    [ObservableProperty]
    private string _mcpStatusText = "";

    [ObservableProperty]
    private string _mcpAddressesText = "";

    [ObservableProperty]
    private bool _hasMcpAddresses;

    public bool IsMcpServiceAvailable => _mcpService is not null;

    /// <summary>勾选启用时还没有访问令牌：窗口随即生成一个并显示给用户。</summary>
    internal event Action? McpTokenRequested;

    internal bool HasMcpToken => _configService.CurrentConfig.McpServiceToken is not null;

    /// <summary>按窗口中的端口给出本机地址，用于令牌对话框中的配置示例。</summary>
    internal string McpAddress => $"http://127.0.0.1:{SelectedMcpPort}{DesktopMcpService.McpPath}";

    private int SelectedMcpPort => McpServicePort is { } port && port is >= 1024 and <= 65535 && decimal.Truncate(port) == port
        ? (int)port
        : _configService.CurrentConfig.McpServicePort is >= 1024 and <= 65535 ? _configService.CurrentConfig.McpServicePort : AppConfig.DefaultMcpServicePort;

    private void LoadMcpSettings()
    {
        var config = _configService.CurrentConfig;
        _loadingMcp = true;
        try
        {
            McpServiceEnabled = config.McpServiceEnabled;
            McpServicePort = config.McpServicePort is >= 1024 and <= 65535 ? config.McpServicePort : AppConfig.DefaultMcpServicePort;
            McpServiceAllowLan = config.McpServiceAllowLan;
        }
        finally { _loadingMcp = false; }
        RefreshMcpTexts();
    }

    partial void OnMcpServiceEnabledChanged(bool value)
    {
        if (value && !_loadingMcp && _mcpService is not null && !HasMcpToken)
            McpTokenRequested?.Invoke();
    }

    /// <summary>
    /// 生成新的访问令牌并立即保存，返回只显示这一次的令牌。用旧令牌发起、正在执行或排队的调用随即停止。
    /// </summary>
    internal string CreateMcpToken()
    {
        var (token, secret) = WebUiMcpTokens.Create("desktop");
        _configService.CurrentConfig.McpServiceToken = token;
        _configService.Save();
        _mcpService?.TokenChanged();
        RefreshMcpTexts();
        return secret;
    }

    /// <summary>窗口打开时开始跟随服务状态，关闭时停止，避免服务持有已关闭的窗口。</summary>
    internal void AttachMcpStatus()
    {
        if (_mcpService is null)
            return;
        _mcpService.StatusChanged -= OnMcpStatusChanged;
        _mcpService.StatusChanged += OnMcpStatusChanged;
        RefreshMcpTexts();
    }

    internal void DetachMcpStatus()
    {
        if (_mcpService is not null)
            _mcpService.StatusChanged -= OnMcpStatusChanged;
    }

    private void OnMcpStatusChanged() => Dispatcher.UIThread.Post(RefreshMcpTexts);

    private void RefreshMcpTexts()
    {
        var token = _configService.CurrentConfig.McpServiceToken;
        McpTokenText = token is null
            ? _strings.String_Settings_McpNoToken
            : string.Format(_strings.String_Settings_McpTokenCreated, token.Created.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
        McpTokenButtonText = token is null ? _strings.String_Settings_McpCreateToken : _strings.String_Settings_McpRegenerateToken;
        var status = _mcpService?.Status ?? DesktopMcpStatus.Stopped;
        McpStatusText = status.State switch
        {
            DesktopMcpState.Running => _strings.String_Settings_McpStatusRunning,
            DesktopMcpState.Failed => string.Format(_strings.String_Settings_McpStatusFailed, status.Error),
            _ => _strings.String_Settings_McpStatusStopped
        };
        McpAddressesText = string.Join(Environment.NewLine, status.Addresses);
        HasMcpAddresses = status.Addresses.Length > 0;
    }

    private void CommitMcpSettings()
    {
        if (_mcpService is null)
            return;
        var config = _configService.CurrentConfig;
        config.McpServiceEnabled = McpServiceEnabled;
        config.McpServicePort = SelectedMcpPort;
        config.McpServiceAllowLan = McpServiceAllowLan;
    }

    // 保存之后再应用：服务按已保存的设置启动、停止或重启，结果显示在状态中。
    private void ApplyMcpSettings()
    {
        if (_mcpService is null)
            return;
        var config = _configService.CurrentConfig;
        _ = _mcpService.ApplyAsync(config.McpServiceEnabled, config.McpServicePort, config.McpServiceAllowLan);
    }
}
