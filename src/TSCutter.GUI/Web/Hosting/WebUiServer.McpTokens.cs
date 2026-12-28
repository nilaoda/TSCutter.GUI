using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Tasks;
using TSCutter.GUI.Models.Application;

namespace TSCutter.GUI.Web;

/// <summary>
/// 账号在网页端自行管理 MCP 访问令牌：编辑进程经标准输出发出请求，服务进程修改账号并经标准输入回复。
/// 一行请求是 <c>前缀 + 请求编号 + ":" + Base64(JSON)</c>，回复的格式相同。
/// </summary>
internal static class WebUiMcpTokensProtocol
{
    internal const string Request = "Web UI MCP tokens: ";
    internal const string Response = "mcp-tokens:";

    internal static string Encode(string id, WebUiMcpTokensRequest request) =>
        id + ":" + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(request, WebUiMcpTokensJsonContext.Default.WebUiMcpTokensRequest));

    internal static string Encode(string id, WebUiMcpTokensReply reply) =>
        id + ":" + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(reply, WebUiMcpTokensJsonContext.Default.WebUiMcpTokensReply));

    internal static bool TryDecode(string payload, out string id, out WebUiMcpTokensRequest? request)
    {
        request = null;
        return TrySplit(payload, out id, out var json) &&
               (request = Deserialize(json, WebUiMcpTokensJsonContext.Default.WebUiMcpTokensRequest)) is not null;
    }

    internal static bool TryDecode(string payload, out string id, out WebUiMcpTokensReply? reply)
    {
        reply = null;
        return TrySplit(payload, out id, out var json) &&
               (reply = Deserialize(json, WebUiMcpTokensJsonContext.Default.WebUiMcpTokensReply)) is not null;
    }

    private static bool TrySplit(string payload, out string id, out byte[] json)
    {
        var separator = payload.IndexOf(':');
        id = separator > 0 ? payload[..separator] : string.Empty;
        json = [];
        if (separator <= 0 || !Guid.TryParseExact(id, "N", out _))
            return false;
        try
        {
            json = Convert.FromBase64String(payload[(separator + 1)..]);
            return true;
        }
        catch (FormatException) { return false; }
    }

    private static T? Deserialize<T>(byte[] json, JsonTypeInfo<T> type) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize(json, type);
        }
        catch (JsonException) { return null; }
    }
}

internal enum WebUiMcpTokensAction
{
    List,
    Create,
    Revoke
}

internal enum WebUiMcpTokensError
{
    None,
    /// <summary>管理员没有允许账号自行管理令牌。</summary>
    Disabled,
    InvalidName,
    Duplicate,
    Limit,
    Missing,
    Failed
}

internal sealed record WebUiMcpTokensRequest(WebUiMcpTokensAction Action, string? Name = null);

internal sealed record WebUiMcpTokenInfo(string Name, DateTimeOffset Created);

/// <summary>令牌操作的结果。<see cref="Secret"/> 只在新建成功时给出；<see cref="Address"/> 是浏览器访问网页端所用地址上的 <c>/mcp</c>。</summary>
internal sealed record WebUiMcpTokensReply(WebUiMcpTokensError Error, string UserName, WebUiMcpTokenInfo[] Tokens,
    string? Address = null, string? Secret = null);

[JsonSerializable(typeof(WebUiMcpTokensRequest))]
[JsonSerializable(typeof(WebUiMcpTokensReply))]
internal sealed partial class WebUiMcpTokensJsonContext : JsonSerializerContext;

/// <summary>令牌修改不成立时由宿主的修改函数抛出，回复中给出对应的错误。</summary>
internal sealed class WebUiMcpTokensException(WebUiMcpTokensError error) : Exception(error.ToString())
{
    internal WebUiMcpTokensError Error { get; } = error;
}

/// <summary>由宿主保存账号的令牌：按最新的账号设置调用 <c>change</c>，保存后更新服务中的账号。</summary>
internal delegate Task WebUiMcpTokensEditor(string accountId, Func<WebUiMcpToken[], WebUiMcpToken[]> change);

internal sealed partial class WebUiServer
{
    /// <summary>是否允许账号登录后自行新建和撤销自己的令牌。</summary>
    internal bool McpSelfService { get; set; } = true;

    /// <summary>宿主提供的令牌保存方式；未提供时账号不能自行管理令牌。</summary>
    internal WebUiMcpTokensEditor? McpTokensEditor { get; set; }

    private async Task ReplyMcpTokensAsync(string accountId, string payload)
    {
        if (!WebUiMcpTokensProtocol.TryDecode(payload, out var id, out WebUiMcpTokensRequest? request))
            return;
        WebUiMcpTokensReply reply;
        try
        {
            reply = await AnswerMcpTokensAsync(accountId, request!);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Could not change MCP tokens: {error.Message}");
            reply = new WebUiMcpTokensReply(WebUiMcpTokensError.Failed, logins.FindAccount(accountId)?.UserName ?? string.Empty, []);
        }
        if (workers.TryGetValue(accountId, out var worker))
            worker.SendCommand(WebUiMcpTokensProtocol.Response + WebUiMcpTokensProtocol.Encode(id, reply));
    }

    internal async Task<WebUiMcpTokensReply> AnswerMcpTokensAsync(string accountId, WebUiMcpTokensRequest request)
    {
        var address = connections.TryGetValue(accountId, out var connection) ? connection.Origin + McpPath : null;
        var account = logins.FindAccount(accountId);
        if (account is not { Enabled: true })
            return new WebUiMcpTokensReply(WebUiMcpTokensError.Failed, account?.UserName ?? string.Empty, []);
        WebUiMcpTokensReply Reply(WebUiMcpTokensError error, string? secret = null)
        {
            var current = logins.FindAccount(accountId) ?? account;
            return new WebUiMcpTokensReply(error, current.UserName,
                [.. (current.McpTokens ?? []).OrderBy(token => token.Created).Select(token => new WebUiMcpTokenInfo(token.Name, token.Created))],
                address, secret);
        }
        if (!Enum.IsDefined(request.Action))
            return new WebUiMcpTokensReply(WebUiMcpTokensError.Failed, account.UserName, [], address);
        if (!McpSelfService || McpTokensEditor is not { } editor)
            return new WebUiMcpTokensReply(WebUiMcpTokensError.Disabled, account.UserName, [], address);
        if (request.Action == WebUiMcpTokensAction.List)
            return Reply(WebUiMcpTokensError.None);
        var name = request.Name?.Trim();
        if (!WebUiMcpTokens.ValidName(name))
            return Reply(WebUiMcpTokensError.InvalidName);
        string? secret = null;
        try
        {
            await editor(accountId, tokens =>
            {
                var exists = tokens.Any(token => string.Equals(token.Name, name, StringComparison.OrdinalIgnoreCase));
                if (request.Action == WebUiMcpTokensAction.Revoke)
                    return exists
                        ? [.. tokens.Where(token => !string.Equals(token.Name, name, StringComparison.OrdinalIgnoreCase))]
                        : throw new WebUiMcpTokensException(WebUiMcpTokensError.Missing);
                if (exists)
                    throw new WebUiMcpTokensException(WebUiMcpTokensError.Duplicate);
                if (tokens.Length >= WebUiMcpTokens.MaxPerAccount)
                    throw new WebUiMcpTokensException(WebUiMcpTokensError.Limit);
                var created = WebUiMcpTokens.Create(name!);
                secret = created.Secret;
                return [.. tokens, created.Token];
            });
        }
        catch (WebUiMcpTokensException error) { return Reply(error.Error); }
        return Reply(WebUiMcpTokensError.None, secret);
    }
}
