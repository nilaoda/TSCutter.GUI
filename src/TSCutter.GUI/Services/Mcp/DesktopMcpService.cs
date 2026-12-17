using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Web;
using TSCutter.Mcp;

namespace TSCutter.GUI.Services.Mcp;

internal enum DesktopMcpState
{
    Stopped,
    Running,
    Failed
}

/// <param name="Addresses">运行时客户端可用的地址，第一个是本机地址。</param>
/// <param name="Error">无法启动时的原因。</param>
internal sealed record DesktopMcpStatus(DesktopMcpState State, string[] Addresses, string? Error = null)
{
    internal static DesktopMcpStatus Stopped { get; } = new(DesktopMcpState.Stopped, []);
}

/// <summary>
/// 桌面端本机 MCP 服务：桌面端运行期间在 <c>http://127.0.0.1:端口/mcp</c> 上提供与 <c>tscutter mcp</c> 相同的工具
/// （Streamable HTTP，不保存会话），可选开放到局域网。客户端用设置中生成的访问令牌认证，配置里只保存令牌的摘要；
/// 令牌错误按来源地址限制尝试次数，带 Origin 的请求只接受同源。工具不限制读写目录，与本机命令行相同。
/// 每次工具调用在单独的子进程中执行，同时执行的调用不超过 <see cref="MaxParallelCalls"/> 个，其余排队；
/// 排队期间发送进度通知，说明前面有几个调用在等。令牌被重新生成后，用旧令牌发起的调用随即停止；
/// 服务停止或端口、局域网设置改变时，正在执行的调用全部停止。
/// </summary>
internal sealed class DesktopMcpService(Func<AppConfig> config, string? executable = null, string? assembly = null) : IAsyncDisposable
{
    internal const string McpPath = "/mcp";

    /// <summary>
    /// 同时执行的工具调用上限：客户端可以并行调用，又不至于拖慢正在使用的桌面端。设置页的提示和使用说明写明了这个数。
    /// </summary>
    internal const int MaxParallelCalls = 4;
    private static readonly object CallerKey = new();
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly McpCallQueue queue = new(MaxParallelCalls);
    private readonly WebUiAttemptLimiter attempts = new();
    private readonly ConcurrentDictionary<Call, byte> calls = [];
    private WebApplication? app;
    private CancellationTokenSource? stopping;
    private (int Port, bool AllowLan)? endpoint;
    private int disposed;

    private sealed record Call(string TokenHash, CancellationTokenSource Revoked);

    /// <summary>桌面端进程中的服务；网页端编辑进程中为 null。</summary>
    internal static DesktopMcpService? Current { get; set; }

    internal DesktopMcpStatus Status { get; private set; } = DesktopMcpStatus.Stopped;

    /// <summary>状态变化时在任意线程触发。</summary>
    internal event Action? StatusChanged;

    /// <summary>
    /// 按设置启动、停止或重启服务。端口与局域网设置未变时保持运行，不影响正在执行的调用。
    /// 无法启动（例如端口被占用）时不抛出，原因记在 <see cref="Status"/> 中。
    /// </summary>
    internal async Task ApplyAsync(bool enabled, int port, bool allowLan)
    {
        await gate.WaitAsync();
        try
        {
            if (Volatile.Read(ref disposed) != 0)
                return;
            if (enabled && app is not null && endpoint == (port, allowLan))
                return;
            await StopCoreAsync();
            if (!enabled)
            {
                SetStatus(DesktopMcpStatus.Stopped);
                return;
            }
            try
            {
                await StartCoreAsync(port, allowLan);
            }
            // 设置窗口和启动时都不等候结果，任何启动失败都只记在状态中。
            catch (Exception error)
            {
                SetStatus(new DesktopMcpStatus(DesktopMcpState.Failed, [], error.Message));
            }
        }
        finally { gate.Release(); }
    }

    /// <summary>访问令牌被重新生成或清除后调用：停止用旧令牌发起、正在执行或排队的调用。</summary>
    internal void TokenChanged()
    {
        var current = config().McpServiceToken?.Hash;
        foreach (var call in calls.Keys)
        {
            if (call.TokenHash == current)
                continue;
            try
            {
                call.Revoked.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 调用刚好结束。
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        // 先取消正在执行的调用，子进程随之结束，再等候服务停止。
        stopping?.Cancel();
        await gate.WaitAsync();
        try
        {
            await StopCoreAsync();
            SetStatus(DesktopMcpStatus.Stopped);
        }
        finally { gate.Release(); }
    }

    private async Task StartCoreAsync(int port, bool allowLan)
    {
        if (port != 0 && port is < 1024 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "The port must be between 1024 and 65535.");
        // 每次启动用新的取消源，交给这一次启动的请求处理；重启后旧服务上的请求不会用到新服务的取消源。
        var cancellation = new CancellationTokenSource();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.Services.AddMcpServer().WithHttpTransport(transport =>
        {
            transport.SessionMode = HttpServerSessionMode.Stateless;
            transport.ConfigureSessionOptions = (context, options, _) => Configure(context, options, cancellation.Token);
        });
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            WebUiHttp.ConfigureListener(server, allowLan, port);
        });
        var server = builder.Build();
        server.Use(AuthorizeAsync);
        server.MapMcp(McpPath);
        try
        {
            await server.StartAsync();
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
        var actual = port == 0 ? new Uri(server.Urls.Single()).Port : port;
        app = server;
        stopping = cancellation;
        endpoint = (port, allowLan);
        SetStatus(new DesktopMcpStatus(DesktopMcpState.Running, Addresses(actual, allowLan)));
    }

    private async Task StopCoreAsync()
    {
        var running = app;
        var cancellation = stopping;
        app = null;
        stopping = null;
        endpoint = null;
        // 只取消不释放：停止期间仍在处理的请求可能还要读取它的取消标记。
        if (cancellation is not null)
            await cancellation.CancelAsync();
        if (running is null)
            return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await running.StopAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            // 超时后直接释放，未完成的连接随之断开。
        }
        await running.DisposeAsync();
    }

    private static string[] Addresses(int port, bool allowLan) =>
        WebUiHttp.GetAddresses(allowLan).Select(address => new UriBuilder("http", address.ToString(), port, McpPath).Uri.AbsoluteUri).ToArray();

    private void SetStatus(DesktopMcpStatus status)
    {
        Status = status;
        StatusChanged?.Invoke();
    }

    private async Task AuthorizeAsync(HttpContext context, RequestDelegate next)
    {
        if (!context.Request.Path.StartsWithSegments(McpPath))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        context.Response.Headers.CacheControl = "no-store";
        // 网页不能借浏览器访问本服务：带 Origin 的请求只接受同源。
        if (context.Request.Headers.Origin.Count > 0 && !WebUiHttp.HasSameOrigin(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        // 错误的令牌计入同一地址的尝试次数；已达上限的地址在核对令牌之前就拒绝，猜中也不能通过。
        var address = context.Connection.RemoteIpAddress?.ToString() ?? string.Empty;
        if (attempts.IsBlocked(address))
        {
            context.Response.Headers.RetryAfter = "60";
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            return;
        }
        var authorization = context.Request.Headers.Authorization.ToString();
        var secret = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? authorization[7..].Trim() : null;
        if (Authenticate(secret) is not { } hash)
        {
            if (!attempts.Allow(address))
            {
                context.Response.Headers.RetryAfter = "60";
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                return;
            }
            context.Response.Headers.WWWAuthenticate = "Bearer";
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        context.Items[CallerKey] = hash;
        await next(context);
    }

    // 令牌与设置中保存的摘要相符时返回该摘要。
    private string? Authenticate(string? secret)
    {
        var saved = config().McpServiceToken?.Hash;
        if (saved is null || !WebUiMcpTokens.ValidSecret(secret))
            return null;
        var digest = WebUiMcpTokens.Digest(secret!);
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(digest), Encoding.ASCII.GetBytes(saved)) ? saved : null;
    }

    // 不保存会话时每个请求都重新配置：使用当前设置中的 FFmpeg 位置，工具调用经同一个队列执行。
    private Task Configure(HttpContext context, McpServerOptions target, CancellationToken serviceStopping)
    {
        var hash = (string)context.Items[CallerKey]!;
        var worker = McpWorkerHost.Worker(null, config().FFmpegRootPath, executable, assembly);
        var source = McpTools.ServerOptions(worker, ReleaseInfo.Version, serviceStopping);
        var call = source.Handlers.CallToolHandler!;
        target.ServerInfo = source.ServerInfo;
        target.ServerInstructions = source.ServerInstructions;
        target.Handlers = new McpServerHandlers
        {
            ListToolsHandler = source.Handlers.ListToolsHandler,
            CallToolHandler = async (request, cancel) =>
            {
                // 服务停止时排队的调用也随即结束，不必等前面的调用退出。
                using var revoked = CancellationTokenSource.CreateLinkedTokenSource(cancel, serviceStopping);
                var running = new Call(hash, revoked);
                calls.TryAdd(running, 0);
                try
                {
                    // 认证之后、排队期间令牌也可能被重新生成，开始执行前再核对一次。
                    if (config().McpServiceToken?.Hash != hash)
                        return Revoked();
                    using var slot = await queue.EnterAsync(
                        ahead => McpTools.ReportQueuedAsync(request, ahead, revoked.Token), revoked.Token);
                    if (config().McpServiceToken?.Hash != hash)
                        return Revoked();
                    return await call(request, revoked.Token);
                }
                catch (OperationCanceledException) when (revoked.IsCancellationRequested && !cancel.IsCancellationRequested)
                {
                    return Revoked();
                }
                finally { calls.TryRemove(running, out _); }
            }
        };
        return Task.CompletedTask;
    }

    private static CallToolResult Revoked() => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = "The call was stopped: the access token was regenerated, or the MCP service was stopped." }]
    };
}
