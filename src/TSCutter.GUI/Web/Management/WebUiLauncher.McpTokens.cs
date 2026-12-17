using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Classic.Avalonia.Theme;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.Web;

// 账号的 MCP 访问令牌：列出、新建（只显示一次）和撤销。
internal static partial class WebUiLauncher
{
    private static void RenderMcpTokens(StackPanel list, IReadOnlyList<WebUiMcpTokenInfo> tokens, bool busy, Action<WebUiMcpTokenInfo> revoke)
    {
        var strings = LocalizationManager.Instance;
        list.Children.Clear();
        if (tokens.Count == 0)
        {
            list.Children.Add(new TextBlock { Classes = { "hint" }, FontSize = 12, Text = strings.String_WebUi_NoMcpTokens });
            return;
        }
        foreach (var token in tokens.OrderBy(item => item.Created))
        {
            var button = new Button { Content = strings.String_WebUi_RevokeMcpToken, IsEnabled = !busy, MinWidth = 76 };
            AutomationProperties.SetName(button, $"{strings.String_WebUi_RevokeMcpToken} {token.Name}");
            button.Click += (_, _) => revoke(token);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 10 };
            row.Children.Add(new TextBlock { Text = token.Name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            var created = new TextBlock
            {
                Classes = { "hint" },
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Text = string.Format(strings.String_WebUi_McpTokenCreated, token.Created.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))
            };
            Grid.SetColumn(created, 1);
            Grid.SetColumn(button, 2);
            row.Children.Add(created);
            row.Children.Add(button);
            list.Children.Add(row);
        }
    }

    internal static async Task<string?> AskMcpTokenNameAsync(Window owner, string userName, string[] existingNames)
    {
        var strings = LocalizationManager.Instance;
        var name = new TextBox { MaxLength = 32, MinWidth = 280 };
        AutomationProperties.SetName(name, strings.String_WebUi_McpTokenName);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        if (Application.Current is { } app && app.TryGetResource("AppStatusErrorForegroundBrush", app.ActualThemeVariant, out var resource) && resource is IBrush foreground)
            error.Foreground = foreground;
        var create = new Button { Content = strings.String_WebUi_CreateMcpToken, MinWidth = 90, IsDefault = true, IsEnabled = false };
        var cancel = new Button { Content = strings.String_Cancel, IsCancel = true, MinWidth = 80 };
        var dialog = new ClassicWindow
        {
            Title = strings.String_WebUi_AddMcpToken,
            Width = 420,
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
                    new TextBlock { Text = userName, FontWeight = FontWeight.SemiBold },
                    new StackPanel { Spacing = 5, Children = { new TextBlock { Text = strings.String_WebUi_McpTokenName }, name } },
                    new TextBlock { Classes = { "hint" }, FontSize = 12, Text = strings.String_WebUi_McpTokenNameHint, TextWrapping = TextWrapping.Wrap },
                    error,
                    new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { create, cancel } }
                }
            }
        };
        void Validate()
        {
            var value = name.Text?.Trim() ?? string.Empty;
            var duplicate = existingNames.Contains(value, StringComparer.OrdinalIgnoreCase);
            create.IsEnabled = WebUiMcpTokens.ValidName(value) && !duplicate;
            error.Text = duplicate ? strings.String_WebUi_DuplicateMcpToken : null;
        }
        name.PropertyChanged += (_, args) =>
        {
            if (args.Property == TextBox.TextProperty)
                Validate();
        };
        dialog.Opened += (_, _) => name.Focus();
        create.Click += (_, _) =>
        {
            Validate();
            if (create.IsEnabled)
                dialog.Close(name.Text!.Trim());
        };
        cancel.Click += (_, _) => dialog.Close();
        return await dialog.ShowDialog<string?>(owner);
    }

    /// <summary>显示新建的令牌（只显示这一次）、服务地址和客户端配置示例。<paramref name="plainHttpNotice"/> 为 true 时提醒令牌经 HTTP 明文传输。</summary>
    internal static Task ShowMcpTokenAsync(Window owner, string title, string heading, string secret, string address, bool plainHttpNotice = true)
    {
        var strings = LocalizationManager.Instance;
        var configuration = McpClientConfiguration(address, secret);
        TextBox Field(string text, string label)
        {
            var field = new TextBox { Text = text, IsReadOnly = true, TextWrapping = TextWrapping.NoWrap };
            ScrollViewer.SetHorizontalScrollBarVisibility(field, ScrollBarVisibility.Auto);
            AutomationProperties.SetName(field, label);
            return field;
        }
        var copyToken = new Button { Content = strings.String_WebUi_CopyMcpToken, MinWidth = 90 };
        var copyConfiguration = new Button { Content = strings.String_WebUi_CopyMcpConfig, MinWidth = 90 };
        var close = new Button { Content = strings.String_Window_Close, IsDefault = true, IsCancel = true, MinWidth = 80 };
        var dialog = new ClassicWindow
        {
            Title = title,
            Width = 540,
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
                    new TextBlock { Text = heading, FontWeight = FontWeight.SemiBold },
                    new TextBlock { Text = strings.String_WebUi_McpTokenShownOnce, TextWrapping = TextWrapping.Wrap },
                    new StackPanel { Spacing = 5, Children = { new TextBlock { Text = strings.String_WebUi_McpAddress }, Field(address, strings.String_WebUi_McpAddress) } },
                    new StackPanel { Spacing = 5, Children = { new TextBlock { Text = strings.String_WebUi_McpToken }, Field(secret, strings.String_WebUi_McpToken) } },
                    new StackPanel { Spacing = 5, Children =
                    {
                        new TextBlock { Text = strings.String_WebUi_McpClientConfig },
                        Field(configuration, strings.String_WebUi_McpClientConfig)
                    }},
                    new TextBlock
                    {
                        Classes = { "hint" }, FontSize = 12, Text = strings.String_WebUi_McpHttpNotice, TextWrapping = TextWrapping.Wrap,
                        IsVisible = plainHttpNotice
                    },
                    new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { copyToken, copyConfiguration, close } }
                }
            }
        };
        copyToken.Click += async (_, _) =>
        {
            if (dialog.Clipboard is { } clipboard)
                await clipboard.SetTextAsync(secret);
        };
        copyConfiguration.Click += async (_, _) =>
        {
            if (dialog.Clipboard is { } clipboard)
                await clipboard.SetTextAsync(configuration);
        };
        close.Click += (_, _) => dialog.Close();
        return dialog.ShowDialog(owner);
    }

    // 多数客户端（Claude Code 的 .mcp.json 等）接受的远程 MCP 服务配置。
    internal static string McpClientConfiguration(string address, string secret)
    {
        var url = JsonSerializer.Serialize(address, AppJsonContext.Default.String);
        var header = JsonSerializer.Serialize("Bearer " + secret, AppJsonContext.Default.String);
        return $$"""
            {
              "mcpServers": {
                "tscutter": {
                  "type": "http",
                  "url": {{url}},
                  "headers": {
                    "Authorization": {{header}}
                  }
                }
              }
            }
            """;
    }

    internal static Task<bool> ConfirmRevokeMcpTokenAsync(Window owner, string tokenName)
    {
        var strings = LocalizationManager.Instance;
        var revoke = new Button { Content = strings.String_WebUi_RevokeMcpToken, MinWidth = 80 };
        var cancel = new Button { Content = strings.String_Cancel, IsCancel = true, IsDefault = true, MinWidth = 80 };
        var dialog = new ClassicWindow
        {
            Title = strings.String_WebUi_McpTokens,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            CanMaximize = false,
            CanMinimize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(18),
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = string.Format(strings.String_WebUi_RevokeMcpTokenConfirm, tokenName), TextWrapping = TextWrapping.Wrap },
                    new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { revoke, cancel } }
                }
            }
        };
        revoke.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        return dialog.ShowDialog<bool>(owner);
    }
}
