using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Services.Mcp;
using TSCutter.GUI.Web;
using TSCutter.Mcp;
using Xunit;

namespace TSCutter.GUI.Tests.Application;

/// <summary>
/// 桌面端本机 MCP 服务：用设置中的访问令牌认证，拒绝其他网页的请求；调用可以并行执行到上限，其余排队并收到进度通知；
/// 重新生成令牌或停止服务时，正在执行和排队的调用随即停止；端口被占用时报告原因而不抛出。
/// </summary>
public sealed class DesktopMcpServiceTests : IDisposable
{
    private const string Initialize = """
        {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}
        """;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("tscutter-desktop-mcp-");

    public void Dispose()
    {
        try
        {
            _root.Delete(recursive: true);
        }
        catch (IOException)
        {
            // 清理失败不覆盖测试断言。
        }
    }

    [Fact]
    public async Task ClientsNeedTheSavedTokenAndAnUnrelatedPageIsRefused()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var (saved, secret) = WebUiMcpTokens.Create("desktop");
        var config = new AppConfig { McpServiceToken = saved };
        await using var service = new DesktopMcpService(() => config, HoldWorker());
        await service.ApplyAsync(true, 0, false);
        Assert.Equal(DesktopMcpState.Running, service.Status.State);
        var endpoint = new Uri(Assert.Single(service.Status.Addresses));
        Assert.Equal("127.0.0.1", endpoint.Host);
        Assert.Equal(DesktopMcpService.McpPath, endpoint.AbsolutePath);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });

        using (var missing = await PostAsync(http, endpoint, null, null, token))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
            Assert.Equal("Bearer", missing.Headers.WwwAuthenticate.Single().Scheme);
        }
        using (var wrong = await PostAsync(http, endpoint, WebUiMcpTokens.Create("other").Secret, null, token))
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        using (var foreign = await PostAsync(http, endpoint, secret, "http://example.com", token))
            Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        using (var other = await http.GetAsync(new Uri(endpoint, "/"), token))
            Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        using (var accepted = await PostAsync(http, endpoint, secret, null, token))
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);

        await using (var client = await Connect(endpoint, secret, token))
        {
            // 本机服务不限定目录，说明中没有目录限制。
            Assert.DoesNotContain("only reads and writes files inside", client.ServerInstructions);
            Assert.Contains(await client.ListToolsAsync(cancellationToken: token), tool => tool.Name == "export");
        }

        // 还没有令牌时任何令牌都不接受。
        config.McpServiceToken = null;
        using (var none = await PostAsync(http, endpoint, secret, null, token))
            Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
    }

    [Fact]
    public async Task AfterTooManyWrongTokensEvenTheRightTokenIsRefused()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var (saved, secret) = WebUiMcpTokens.Create("desktop");
        var config = new AppConfig { McpServiceToken = saved };
        await using var service = new DesktopMcpService(() => config, HoldWorker());
        await service.ApplyAsync(true, 0, false);
        var endpoint = new Uri(service.Status.Addresses[0]);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        for (var attempt = 0; attempt < 8; attempt++)
        {
            using var wrong = await PostAsync(http, endpoint, WebUiMcpTokens.Create("guess").Secret, null, token);
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }
        using var right = await PostAsync(http, endpoint, secret, null, token);
        Assert.Equal(HttpStatusCode.TooManyRequests, right.StatusCode);
    }

    [Fact]
    public async Task RegeneratingTheTokenOrStoppingStopsRunningAndQueuedCalls()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var (first, firstSecret) = WebUiMcpTokens.Create("desktop");
        var config = new AppConfig { McpServiceToken = first };
        await using var service = new DesktopMcpService(() => config, HoldWorker());
        await service.ApplyAsync(true, 0, false);
        var endpoint = new Uri(service.Status.Addresses[0]);
        var arguments = new Dictionary<string, object?> { ["path"] = Path.Combine(_root.FullName, "clip.ts") };

        // 同时发出的调用并行执行到上限，多出的一个排队，排队期间收到进度通知。
        // 重新生成令牌：正在执行的调用和排在它后面的调用都停止，旧令牌不能再连接。
        await using (var client = await Connect(endpoint, firstSecret, token))
        {
            var logs = Enumerable.Range(0, DesktopMcpService.MaxParallelCalls + 1).Select(_ => new ProgressLog()).ToArray();
            var calls = logs.Select(log => client.CallToolAsync("media_info", arguments, log, cancellationToken: token).AsTask()).ToArray();
            await WaitForAsync(() => Started() == DesktopMcpService.MaxParallelCalls, token);
            await WaitForAsync(() => logs.Any(log => log.Waiting), token);
            await Task.Delay(300, token);
            Assert.Equal(DesktopMcpService.MaxParallelCalls, Started());
            var queued = Assert.Single(logs, log => log.Waiting);
            Assert.Equal(queued.Values.Select(value => value.Progress).Order(), queued.Values.Select(value => value.Progress));
            var (second, secondSecret) = WebUiMcpTokens.Create("desktop");
            config.McpServiceToken = second;
            service.TokenChanged();
            foreach (var result in await Task.WhenAll(calls))
            {
                Assert.True(result.IsError);
                Assert.Contains("regenerated", Text(result));
            }
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
            using (var old = await PostAsync(http, endpoint, firstSecret, null, token))
                Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);

            // 停止服务：正在执行的调用停止，端口随即关闭。
            foreach (var marker in Directory.EnumerateFiles(StartedFolder))
                File.Delete(marker);
            await using var current = await Connect(endpoint, secondSecret, token);
            var call = current.CallToolAsync("media_info", arguments, cancellationToken: token).AsTask();
            await WaitForAsync(() => Started() == 1, token);
            var stopping = service.ApplyAsync(false, 0, false);
            await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(20), token));
            await stopping;
            Assert.True(call.IsCompleted);
            Assert.Equal(DesktopMcpState.Stopped, service.Status.State);
            Assert.Empty(service.Status.Addresses);
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => PostAsync(http, endpoint, secondSecret, null, token));
        }
    }

    [Fact]
    public async Task APortInUseIsReportedAndTheServiceCanBeRetried()
    {
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        var port = ((IPEndPoint)occupied.LocalEndpoint).Port;
        var config = new AppConfig { McpServiceToken = WebUiMcpTokens.Create("desktop").Token };
        await using var service = new DesktopMcpService(() => config, HoldWorker());
        var changes = 0;
        service.StatusChanged += () => Interlocked.Increment(ref changes);

        await service.ApplyAsync(true, port, false);
        Assert.Equal(DesktopMcpState.Failed, service.Status.State);
        Assert.False(string.IsNullOrWhiteSpace(service.Status.Error));
        Assert.Empty(service.Status.Addresses);

        // 设置未变时再次应用也会重试，端口空出后即可启动。
        occupied.Stop();
        await service.ApplyAsync(true, port, false);
        Assert.Equal(DesktopMcpState.Running, service.Status.State);
        Assert.EndsWith($":{port}{DesktopMcpService.McpPath}", service.Status.Addresses[0]);
        Assert.True(changes >= 2);
    }

    private string StartedFolder => Path.Combine(_root.FullName, "started");

    // 已启动的工具子进程个数。
    private int Started() => Directory.Exists(StartedFolder) ? Directory.EnumerateFiles(StartedFolder).Count() : 0;

    // 代替工具子进程：启动后以本次调用的结果文件名留下一个标记文件，然后一直等到标准输入关闭，
    // 相当于一次不会自己结束的调用。
    private string HoldWorker()
    {
        var started = Directory.CreateDirectory(StartedFolder).FullName;
        if (OperatingSystem.IsWindows())
        {
            var worker = Path.Combine(_root.FullName, "hold.cmd");
            File.WriteAllText(worker, $"@echo off\r\n:next\r\nif \"%~1\"==\"\" goto hold\r\n" +
                $"if \"%~1\"==\"{McpTools.ToolResultOption}\" type nul > \"{started}\\%~nx2\"\r\nshift\r\ngoto next\r\n" +
                ":hold\r\nmore > nul\r\n");
            return worker;
        }
        var script = Path.Combine(_root.FullName, "hold.sh");
        File.WriteAllText(script, $"#!/bin/sh\nwhile [ $# -gt 0 ]; do\n  if [ \"$1\" = '{McpTools.ToolResultOption}' ]; then : > \"{started}/$(basename \"$2\")\"; fi\n" +
            "  shift\ndone\ncat > /dev/null\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    private static async Task<McpClient> Connect(Uri endpoint, string secret, CancellationToken token) =>
        await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = endpoint,
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + secret }
        }), cancellationToken: token);

    private static async Task WaitForAsync(Func<bool> condition, CancellationToken token)
    {
        while (!condition())
            await Task.Delay(20, token);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient http, Uri endpoint, string? secret, string? origin,
        CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(Initialize, Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (secret is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        if (origin is not null)
            request.Headers.Add("Origin", origin);
        return await http.SendAsync(request, token);
    }

    private static string Text(CallToolResult result) => string.Join('\n',
        result.Content.OfType<TextContentBlock>().Select(block => block.Text));

    private sealed class ProgressLog : IProgress<ProgressNotificationValue>
    {
        internal ConcurrentQueue<ProgressNotificationValue> Values { get; } = new();

        internal bool Waiting => Values.Any(value => value.Message?.StartsWith("Waiting to start", StringComparison.Ordinal) == true);

        public void Report(ProgressNotificationValue value) => Values.Enqueue(value);
    }
}
