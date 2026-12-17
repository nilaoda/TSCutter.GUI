using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Classic.Avalonia.Theme;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.Web;

// 多用户账号模式的网页端中，账号自行查看、新建和撤销自己的 MCP 访问令牌；令牌由服务进程保存，权限与该账号相同。
internal static partial class WebUiLauncher
{
    internal static async Task ShowOwnMcpTokensAsync(Window owner)
    {
        if (WebUiSession.Current is not { } session || !WebUiSession.HasAccountTokens)
            return;
        var strings = LocalizationManager.Instance;
        var address = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.NoWrap };
        ScrollViewer.SetHorizontalScrollBarVisibility(address, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(address, strings.String_WebUi_McpAddress);
        var addressRow = new StackPanel { Spacing = 5, IsVisible = false, Children = { new TextBlock { Text = strings.String_WebUi_McpAddress }, address } };
        var heading = new TextBlock { Text = strings.String_WebUi_McpTokens, FontWeight = FontWeight.SemiBold };
        var list = new StackPanel { Spacing = 4 };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var create = new Button { Content = strings.String_WebUi_AddMcpToken, MinWidth = 90, IsEnabled = false };
        var close = new Button { Content = strings.String_Window_Close, IsCancel = true, IsDefault = true, MinWidth = 80 };
        var dialog = new ClassicWindow
        {
            Title = strings.String_Mcp_OwnTokensTitle,
            Width = 520,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            CanMaximize = false,
            CanMinimize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(18),
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = strings.String_Mcp_OwnTokensHint, TextWrapping = TextWrapping.Wrap },
                    addressRow,
                    heading,
                    list,
                    status,
                    new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { create, close } }
                }
            }
        };
        var busy = false;
        WebUiMcpTokensReply? shown = null;

        void Show(WebUiMcpTokensReply? reply, string? message)
        {
            shown = reply ?? shown;
            if (shown is { } current)
            {
                address.Text = current.Address;
                addressRow.IsVisible = current.Address is not null && current.Error != WebUiMcpTokensError.Disabled;
                RenderMcpTokens(list, current.Tokens, busy, Revoke);
                heading.IsVisible = list.IsVisible = current.Error != WebUiMcpTokensError.Disabled;
            }
            create.IsEnabled = !busy && shown is { Error: not WebUiMcpTokensError.Disabled } && shown.Tokens.Length < WebUiMcpTokens.MaxPerAccount;
            message ??= shown switch
            {
                { Error: WebUiMcpTokensError.Disabled } => strings.String_Mcp_OwnTokensDisabled,
                { } full when full.Tokens.Length >= WebUiMcpTokens.MaxPerAccount => string.Format(strings.String_Mcp_OwnTokensLimit, WebUiMcpTokens.MaxPerAccount),
                _ => null
            };
            status.Text = message;
            status.IsVisible = message is not null;
        }

        // 没有回应或服务出错时保留已显示的列表，只提示稍后再试。
        void ShowReply(WebUiMcpTokensReply? reply)
        {
            if (reply is null or { Error: WebUiMcpTokensError.Failed })
            {
                Show(null, strings.String_Mcp_OwnTokensFailed);
                return;
            }
            Show(reply, reply.Error switch
            {
                WebUiMcpTokensError.Duplicate => strings.String_WebUi_DuplicateMcpToken,
                WebUiMcpTokensError.Limit => string.Format(strings.String_Mcp_OwnTokensLimit, WebUiMcpTokens.MaxPerAccount),
                WebUiMcpTokensError.InvalidName or WebUiMcpTokensError.Missing => strings.String_Mcp_OwnTokensFailed,
                _ => null
            });
        }

        // 请求期间禁用按钮；服务进程没有回应时提示稍后再试，已显示的列表保持不变。
        async Task<WebUiMcpTokensReply?> RequestAsync(WebUiMcpTokensRequest request)
        {
            busy = true;
            Show(null, null);
            try
            {
                return await session.RequestMcpTokensAsync(request);
            }
            catch (Exception error)
            {
                // 超时或与服务进程的通道已断开：按没有回应处理，窗口保持可用。
                Console.Error.WriteLine($"MCP token request failed: {error.Message}");
                return null;
            }
            finally { busy = false; }
        }

        async void Revoke(WebUiMcpTokenInfo token)
        {
            if (busy || !await ConfirmRevokeMcpTokenAsync(dialog, token.Name))
                return;
            ShowReply(await RequestAsync(new WebUiMcpTokensRequest(WebUiMcpTokensAction.Revoke, token.Name)));
        }

        create.Click += async (_, _) =>
        {
            if (busy || shown is not { } current)
                return;
            var name = await AskMcpTokenNameAsync(dialog, current.UserName, [.. current.Tokens.Select(token => token.Name)]);
            if (name is null)
                return;
            var reply = await RequestAsync(new WebUiMcpTokensRequest(WebUiMcpTokensAction.Create, name));
            ShowReply(reply);
            if (reply is not { Error: WebUiMcpTokensError.None, Secret: { } secret })
                return;
            await ShowMcpTokenAsync(dialog, strings.String_Mcp_OwnTokensTitle, $"{reply.UserName} - {name}", secret,
                reply.Address ?? WebUiServer.McpPath, plainHttpNotice: reply.Address?.StartsWith("http:", StringComparison.OrdinalIgnoreCase) != false);
        };
        close.Click += (_, _) => dialog.Close();
        dialog.Opened += async (_, _) =>
        {
            ShowReply(await RequestAsync(new WebUiMcpTokensRequest(WebUiMcpTokensAction.List)));
        };
        await dialog.ShowDialog(owner);
    }
}
