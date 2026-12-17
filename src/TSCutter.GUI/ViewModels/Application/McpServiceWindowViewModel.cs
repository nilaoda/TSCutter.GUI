using System;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HanumanInstitute.MvvmDialogs;
using Splat;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Services.Mcp;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Web;

namespace TSCutter.GUI.ViewModels.Application;

// 本机 MCP 服务窗口：服务由用户手动启动和停止，只在本次运行期间开启；端口和局域网访问在启动时生效并保存，访问令牌在生成时立即保存。
public partial class McpServiceWindowViewModel : ViewModelBase, IModalDialogViewModel
{
    private readonly IConfigurationService _configService;
    private readonly LocalizationManager _strings;
    private readonly DesktopMcpService? _mcpService;
    private bool _busy;

    // 只有桌面端进程提供本机 MCP 服务；网页端编辑进程中不打开这个窗口，也不启动服务。
    [DependencyInjectionConstructor]
    public McpServiceWindowViewModel(IConfigurationService configurationService, ILocalizationService localizationService)
        : this(configurationService, localizationService, WebUiSession.Current is null ? DesktopMcpService.Current : null)
    {
    }

    internal McpServiceWindowViewModel(IConfigurationService configurationService, ILocalizationService localizationService,
        DesktopMcpService? mcpService)
    {
        _configService = configurationService;
        _mcpService = mcpService;
        _strings = new LocalizationManager(localizationService);
        LoadMcpSettings();
    }

    public bool? DialogResult { get; }
    public event Action? RequestClose;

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

    [ObservableProperty]
    private string _startStopText = "";

    /// <summary>服务运行或正在启动、停止时，端口和局域网访问不能修改。</summary>
    [ObservableProperty]
    private bool _canEditEndpoint = true;

    [ObservableProperty]
    private bool _canStartStop = true;

    internal bool IsMcpServiceRunning => _mcpService?.Status.State == DesktopMcpState.Running;

    public bool IsMcpServiceAvailable => _mcpService is not null;

    internal bool HasMcpToken => _configService.CurrentConfig.McpServiceToken is not null;

    /// <summary>按窗口中的端口给出本机地址，用于令牌对话框中的配置示例。</summary>
    internal string McpAddress => $"http://127.0.0.1:{SelectedMcpPort}{DesktopMcpService.McpPath}";

    private int SelectedMcpPort => McpServicePort is { } port && port is >= 1024 and <= 65535 && decimal.Truncate(port) == port
        ? (int)port
        : _configService.CurrentConfig.McpServicePort is >= 1024 and <= 65535 ? _configService.CurrentConfig.McpServicePort : AppConfig.DefaultMcpServicePort;

    private void LoadMcpSettings()
    {
        var config = _configService.CurrentConfig;
        McpServicePort = config.McpServicePort is >= 1024 and <= 65535 ? config.McpServicePort : AppConfig.DefaultMcpServicePort;
        McpServiceAllowLan = config.McpServiceAllowLan;
        RefreshMcpTexts();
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
        var running = status.State == DesktopMcpState.Running;
        StartStopText = running ? _strings.String_Mcp_StopService : _strings.String_Mcp_StartService;
        CanEditEndpoint = !_busy && !running;
        CanStartStop = !_busy && _mcpService is not null;
    }

    [RelayCommand]
    private void Close()
    {
        SaveEndpoint();
        RequestClose?.Invoke();
    }

    /// <summary>保存端口和局域网访问，下次启动服务时沿用；服务运行时不能修改，也就不必保存。</summary>
    internal void SaveEndpoint()
    {
        if (IsMcpServiceRunning)
            return;
        var config = _configService.CurrentConfig;
        if (config.McpServicePort == SelectedMcpPort && config.McpServiceAllowLan == McpServiceAllowLan)
            return;
        config.McpServicePort = SelectedMcpPort;
        config.McpServiceAllowLan = McpServiceAllowLan;
        _configService.Save();
    }

    /// <summary>按窗口中的端口和局域网访问启动服务，或停止正在运行的服务；结果显示在状态中。</summary>
    internal async Task StartOrStopAsync()
    {
        if (_mcpService is null || _busy)
            return;
        var start = !IsMcpServiceRunning;
        if (start)
            SaveEndpoint();
        _busy = true;
        RefreshMcpTexts();
        try
        {
            var config = _configService.CurrentConfig;
            await _mcpService.ApplyAsync(start, config.McpServicePort, config.McpServiceAllowLan);
        }
        finally
        {
            _busy = false;
            RefreshMcpTexts();
        }
    }
}
