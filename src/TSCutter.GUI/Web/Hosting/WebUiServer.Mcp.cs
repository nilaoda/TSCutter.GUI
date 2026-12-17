using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using TSCutter.Core.IO;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Services.Mcp;
using TSCutter.GUI.Utils.Application;
using TSCutter.Mcp;

namespace TSCutter.GUI.Web;

/// <summary>
/// 网页端在同一端口的 <c>/mcp</c> 上提供 MCP 服务（Streamable HTTP，不保存会话）：客户端用账号的 MCP 访问令牌认证，
/// 只能读写该账号的输入、输出目录。每次工具调用在单独的子进程中执行；同一账号的调用依次执行，
/// 所有账号同时执行的调用不超过编辑进程的上限。令牌被撤销、账号被停用或目录被修改后，该令牌正在执行和排队的调用随即停止。
/// </summary>
internal sealed partial class WebUiServer
{
    internal const string McpPath = "/mcp";
    private static readonly object McpCallerKey = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> mcpTurns = [];
    private readonly SemaphoreSlim mcpSlots = new(Math.Clamp(options.MaxWorkers, 1, 16), Math.Clamp(options.MaxWorkers, 1, 16));
    private readonly string? ffmpegPath = ReadFFmpegPath(options.Preferences);
    private readonly ConcurrentDictionary<McpCall, byte> mcpCalls = [];

    private sealed record McpCaller(string AccountId, string TokenHash, MediaWorkspace Scope);

    private sealed record McpCall(McpCaller Caller, CancellationTokenSource Revoked);

    private void AddMcp(WebApplicationBuilder builder) =>
        builder.Services.AddMcpServer().WithHttpTransport(transport =>
        {
            transport.SessionMode = HttpServerSessionMode.Stateless;
            transport.ConfigureSessionOptions = ConfigureMcp;
        });

    private void MapMcp(WebApplication server)
    {
        server.Use(AuthorizeMcpAsync);
        server.MapMcp(McpPath);
    }

    private async Task AuthorizeMcpAsync(HttpContext context, RequestDelegate next)
    {
        if (!context.Request.Path.StartsWithSegments(McpPath))
        {
            await next(context);
            return;
        }
        context.Response.Headers.CacheControl = "no-store";
        // 网页不能借浏览器访问本服务：带 Origin 的请求只接受同源。
        if (context.Request.Headers.Origin.Count > 0 && !WebUiHttp.HasSameOrigin(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        var authorization = context.Request.Headers.Authorization.ToString();
        var secret = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? authorization[7..].Trim() : null;
        if (logins.AuthenticateMcp(secret) is not { } account)
        {
            // 无效的令牌与输错口令一样计入同一地址的尝试次数。
            if (!AllowLogin(context.Connection.RemoteIpAddress?.ToString() ?? string.Empty))
            {
                context.Response.Headers.RetryAfter = "60";
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                return;
            }
            context.Response.Headers.WWWAuthenticate = "Bearer";
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        MediaWorkspace scope;
        try
        {
            scope = CreateWorkspace(options.Workspace, account);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsync($"The folders of this account are not available: {error.Message}", context.RequestAborted);
            return;
        }
        context.Items[McpCallerKey] = new McpCaller(account.Id, WebUiMcpTokens.Digest(secret!), scope);
        await next(context);
    }

    // 不保存会话时每个请求都重新配置：服务说明写出该账号可用的目录，工具调用限定在其中。
    private Task ConfigureMcp(HttpContext context, McpServerOptions target, CancellationToken token)
    {
        var caller = (McpCaller)context.Items[McpCallerKey]!;
        var worker = McpWorkerHost.Worker(null, ffmpegPath, options.Executable, options.Assembly);
        var source = McpTools.ServerOptions(worker, ReleaseInfo.Version, stopping.Token, caller.Scope);
        var call = source.Handlers.CallToolHandler!;
        target.ServerInfo = source.ServerInfo;
        target.ServerInstructions = source.ServerInstructions;
        target.Handlers = new McpServerHandlers
        {
            ListToolsHandler = source.Handlers.ListToolsHandler,
            CallToolHandler = async (request, cancel) =>
            {
                using var revoked = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                var running = new McpCall(caller, revoked);
                mcpCalls.TryAdd(running, 0);
                try
                {
                    // 认证之后、排队期间令牌也可能被撤销，开始执行前再核对一次。
                    if (!McpCallerAllowed(caller))
                        return McpRevoked();
                    using var turn = await WaitForMcpTurnAsync(caller.AccountId, revoked.Token);
                    if (!McpCallerAllowed(caller))
                        return McpRevoked();
                    return await call(request, revoked.Token);
                }
                catch (OperationCanceledException) when (revoked.IsCancellationRequested && !cancel.IsCancellationRequested)
                {
                    return McpRevoked();
                }
                finally { mcpCalls.TryRemove(running, out _); }
            }
        };
        return Task.CompletedTask;
    }

    // 令牌仍有效、账号仍启用且目录与认证时相同，调用才能继续。
    private bool McpCallerAllowed(McpCaller caller) =>
        logins.FindAccount(caller.AccountId) is { Enabled: true } account &&
        (account.McpTokens ?? []).Any(token => token.Hash == caller.TokenHash) &&
        MediaFileUtil.PathsEqual(account.InputDirectory ?? options.Workspace.InputDirectory, caller.Scope.InputDirectory) &&
        MediaFileUtil.PathsEqual(account.OutputDirectory ?? options.Workspace.OutputDirectory, caller.Scope.OutputDirectory);

    // 账号或目录变化后停止不再允许的调用：导出会删除半成品。
    private void CancelRevokedMcpCalls()
    {
        foreach (var running in mcpCalls.Keys)
        {
            if (McpCallerAllowed(running.Caller))
                continue;
            try
            {
                running.Revoked.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 调用刚好结束。
            }
        }
    }

    private static CallToolResult McpRevoked() => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = "The call was stopped: the access token was revoked, the account was disabled, or its folders were changed." }]
    };

    // 同一账号的工具调用依次执行，客户端同时发出的调用排队等候；所有账号同时执行的调用不超过上限。
    private async Task<IDisposable> WaitForMcpTurnAsync(string accountId, CancellationToken token)
    {
        var own = mcpTurns.GetOrAdd(accountId, _ => new SemaphoreSlim(1, 1));
        await own.WaitAsync(token);
        try
        {
            await mcpSlots.WaitAsync(token);
        }
        catch
        {
            own.Release();
            throw;
        }
        return new McpTurn(own, mcpSlots);
    }

    private sealed class McpTurn(SemaphoreSlim own, SemaphoreSlim slots) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) != 0)
                return;
            slots.Release();
            own.Release();
        }
    }

    // 工具调用使用宿主设置的 FFmpeg 位置，不接受编辑进程回传的偏好。
    private static string? ReadFFmpegPath(string? preferences)
    {
        if (string.IsNullOrEmpty(preferences))
            return null;
        try
        {
            return JsonSerializer.Deserialize(preferences, AppJsonContext.Default.AppConfig)?.FFmpegRootPath;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
