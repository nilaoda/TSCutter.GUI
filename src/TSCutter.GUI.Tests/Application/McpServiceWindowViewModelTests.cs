using System.Net;
using System.Net.Sockets;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Splat;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Services.Mcp;
using TSCutter.GUI.Tests.UI;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels.Application;
using TSCutter.GUI.Views.Application;
using TSCutter.GUI.Web;
using Xunit;

namespace TSCutter.GUI.Tests.Application;

/// <summary>
/// 本机 MCP 服务窗口：打开窗口不会启动服务；按钮启动时按窗口中的端口和局域网设置运行并保存这些设置，
/// 运行期间不能修改，也不会把窗口中的改动写回配置；再按一次停止服务。
/// </summary>
[Collection("Avalonia UI")]
public sealed class McpServiceWindowViewModelTests
{
    [Fact]
    public async Task FirstStartListensWhileTheTokenDialogIsOpen()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var localization = new LocalizationService();
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(localization);
            localization.SwitchLanguage("en-US");
            var configuration = new MemoryConfiguration();
            configuration.CurrentConfig.McpServicePort = FreePort();
            await using var service = new DesktopMcpService(() => configuration.CurrentConfig);
            var viewModel = new McpServiceWindowViewModel(configuration, localization, service);
            var window = new McpServiceWindow { DataContext = viewModel };
            window.Show();
            try
            {
                window.StartStopButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (!window.OwnedWindows.Any(dialog => dialog.IsVisible))
                    await Task.Delay(10, timeout.Token);

                Assert.True(viewModel.HasMcpToken);
                Assert.Equal(DesktopMcpState.Running, service.Status.State);
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, configuration.CurrentConfig.McpServicePort, timeout.Token);
                return true;
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task TheButtonStartsAndStopsTheServiceAndSavesTheEndpointOnStart()
    {
        var configuration = new MemoryConfiguration();
        configuration.CurrentConfig.McpServiceToken = WebUiMcpTokens.Create("desktop").Token;
        await using var service = new DesktopMcpService(() => configuration.CurrentConfig);
        var localization = new ShortcutSettingsTests.KeyLocalization();
        var strings = new LocalizationManager(localization);
        var viewModel = new McpServiceWindowViewModel(configuration, localization, service);

        Assert.Equal(DesktopMcpState.Stopped, service.Status.State);
        Assert.False(viewModel.IsMcpServiceRunning);
        Assert.True(viewModel.CanEditEndpoint);
        Assert.Equal(strings.String_Mcp_StartService, viewModel.StartStopText);

        var port = FreePort();
        viewModel.McpServicePort = port;
        await viewModel.StartOrStopAsync();
        Assert.Equal(DesktopMcpState.Running, service.Status.State);
        Assert.EndsWith($":{port}{DesktopMcpService.McpPath}", service.Status.Addresses[0]);
        Assert.Equal(port, configuration.CurrentConfig.McpServicePort);
        Assert.Equal(1, configuration.Saves);
        Assert.False(viewModel.CanEditEndpoint);
        Assert.Equal(strings.String_Mcp_StopService, viewModel.StartStopText);

        // 运行期间窗口中的端口不会写回配置。
        viewModel.McpServicePort = port == 65535 ? 65534 : port + 1;
        viewModel.SaveEndpoint();
        Assert.Equal(port, configuration.CurrentConfig.McpServicePort);
        Assert.Equal(1, configuration.Saves);

        await viewModel.StartOrStopAsync();
        Assert.Equal(DesktopMcpState.Stopped, service.Status.State);
        Assert.True(viewModel.CanEditEndpoint);
        Assert.Equal(strings.String_Mcp_StartService, viewModel.StartStopText);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class MemoryConfiguration : IConfigurationService
    {
        public AppConfig CurrentConfig { get; } = new();
        public int Saves { get; private set; }
        public void Load() { }
        public void Save() => Saves++;
        public void ApplyTheme(string theme) { }
        public void ApplyLanguage(string language) { }
    }
}
