using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Web;
using Xunit;

namespace TSCutter.GUI.Tests.Application;

/// <summary>
/// 网页端的 <c>/mcp</c>：客户端用账号的 MCP 访问令牌认证，工具只能读写该账号的目录，进度通知照常送达；
/// 令牌无效、已吊销、账号停用或来自其他网页时拒绝。
/// </summary>
public sealed class WebUiMcpTests : IDisposable
{
    private const string Initialize = """
        {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}
        """;
    private readonly DirectoryInfo _root = new(MediaFileUtil.CanonicalDirectory(
        Directory.CreateTempSubdirectory("tscutter-web-mcp-").FullName));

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

    [NativeRuntimeFact]
    public async Task AccountsUseToolsWithTheirTokensInsideTheirFolders()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        var input = _root.CreateSubdirectory("input").FullName;
        var output = _root.CreateSubdirectory("output").FullName;
        var outside = _root.CreateSubdirectory("outside").FullName;
        var clip = Path.Combine(input, "clip.mp4");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Application", "Fixtures", "WebUiClip.mp4"), clip);
        File.Copy(clip, Path.Combine(outside, "clip.mp4"));
        var (aliceToken, aliceSecret) = WebUiMcpTokens.Create("assistant");
        var (bobToken, bobSecret) = WebUiMcpTokens.Create("assistant");
        var hash = WebUiPassword.Hash("test-password");
        var alice = new WebUiAccount { UserName = "alice", PasswordHash = hash, McpTokens = [aliceToken] };
        var bob = new WebUiAccount { UserName = "bob", PasswordHash = hash, Enabled = false, McpTokens = [bobToken] };
        var store = new WebUiLoginStore();
        store.UpdateAccounts([alice, bob]);
        var preferences = WebUiPreferences.CreateSnapshot(new AppConfig { Language = "en-US", FFmpegRootPath = NativeTestEnvironment.RuntimeDirectory });
        await using var server = new WebUiServer(new WebUiServerOptions(new MediaWorkspace(input, output), 0, false, 2, preferences,
            "Standard", "en-US", false, Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet", typeof(App).Assembly.Location), store);
        await server.StartAsync(token);
        var endpoint = new Uri($"http://127.0.0.1:{server.Port}{WebUiServer.McpPath}");
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });

        using (var missing = await PostAsync(http, endpoint, null, null, token))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
            Assert.Equal("Bearer", missing.Headers.WwwAuthenticate.Single().Scheme);
        }
        using (var wrong = await PostAsync(http, endpoint, WebUiMcpTokens.Create("other").Secret, null, token))
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        using (var disabled = await PostAsync(http, endpoint, bobSecret, null, token))
            Assert.Equal(HttpStatusCode.Unauthorized, disabled.StatusCode);
        using (var foreign = await PostAsync(http, endpoint, aliceSecret, "http://example.com", token))
            Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        using (var accepted = await PostAsync(http, endpoint, aliceSecret, null, token))
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);

        await using (var client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = endpoint,
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + aliceSecret }
        }), cancellationToken: token))
        {
            Assert.Contains(input, client.ServerInstructions);
            Assert.Contains(await client.ListToolsAsync(cancellationToken: token), tool => tool.Name == "list_files");
            var listed = await client.CallToolAsync("list_files", new Dictionary<string, object?>(), cancellationToken: token);
            Assert.NotEqual(true, listed.IsError);
            Assert.Contains(input, Text(listed));

            var updates = new ProgressLog();
            var sheet = await client.CallToolAsync("contact_sheet", new Dictionary<string, object?> { ["path"] = clip, ["count"] = 4 },
                updates, cancellationToken: token);
            Assert.NotEqual(true, sheet.IsError);
            Assert.Contains(sheet.Content, block => block is ImageContentBlock);
            Assert.NotEmpty(updates.Values);

            var refused = await client.CallToolAsync("media_info",
                new Dictionary<string, object?> { ["path"] = Path.Combine(outside, "clip.mp4") }, cancellationToken: token);
            Assert.True(refused.IsError);
            Assert.Contains("outside", Text(refused));

            // 同时发出的调用依次执行，都能完成。
            var calls = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => client.CallToolAsync("media_info",
                new Dictionary<string, object?> { ["path"] = clip }, cancellationToken: token).AsTask()));
            Assert.All(calls, call => Assert.NotEqual(true, call.IsError));
        }

        await server.UpdateAccountsAsync([alice with { McpTokens = [] }, bob]);
        using (var revoked = await PostAsync(http, endpoint, aliceSecret, null, token))
            Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
        Assert.Equal(["clip.mp4"], Directory.EnumerateFileSystemEntries(outside).Select(Path.GetFileName));
    }

    [Fact]
    public async Task AfterTooManyWrongTokensEvenTheRightTokenIsRefused()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var input = _root.CreateSubdirectory("input").FullName;
        var output = _root.CreateSubdirectory("output").FullName;
        var (saved, secret) = WebUiMcpTokens.Create("assistant");
        var store = new WebUiLoginStore();
        store.UpdateAccounts([new WebUiAccount { UserName = "alice", PasswordHash = WebUiPassword.Hash("test-password"), McpTokens = [saved] }]);
        await using var server = new WebUiServer(new WebUiServerOptions(new MediaWorkspace(input, output), 0, false, 2, null,
            "Standard", "en-US", false, "unused-worker"), store);
        await server.StartAsync(token);
        var endpoint = new Uri($"http://127.0.0.1:{server.Port}{WebUiServer.McpPath}");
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
    public async Task WithdrawingAccessStopsRunningAndQueuedCalls()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var input = _root.CreateSubdirectory("input").FullName;
        var output = _root.CreateSubdirectory("output").FullName;
        var moved = _root.CreateSubdirectory("moved").FullName;
        // 代替工具子进程：启动后留下标记，然后一直等到标准输入关闭，相当于一次不会自己结束的调用。
        var started = Path.Combine(_root.FullName, "started");
        string worker;
        if (OperatingSystem.IsWindows())
        {
            worker = Path.Combine(_root.FullName, "hold.cmd");
            await File.WriteAllTextAsync(worker, $"@echo off\r\ntype nul > \"{started}\"\r\nmore > nul\r\n", token);
        }
        else
        {
            worker = Path.Combine(_root.FullName, "hold.sh");
            await File.WriteAllTextAsync(worker, $"#!/bin/sh\n: > '{started}'\ncat > /dev/null\n", token);
            File.SetUnixFileMode(worker, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var (first, firstSecret) = WebUiMcpTokens.Create("first");
        var (second, secondSecret) = WebUiMcpTokens.Create("second");
        var alice = new WebUiAccount { UserName = "alice", PasswordHash = WebUiPassword.Hash("test-password"), McpTokens = [first, second] };
        var store = new WebUiLoginStore();
        store.UpdateAccounts([alice]);
        await using var server = new WebUiServer(new WebUiServerOptions(new MediaWorkspace(input, output), 0, false, 2, null,
            "Standard", "en-US", false, worker), store);
        await server.StartAsync(token);
        var endpoint = new Uri($"http://127.0.0.1:{server.Port}{WebUiServer.McpPath}");
        var arguments = new Dictionary<string, object?> { ["path"] = Path.Combine(input, "clip.ts") };

        // 撤销令牌：正在执行的调用和排在它后面的调用都停止。
        await using (var client = await Connect(endpoint, firstSecret, token))
        {
            // 同一账号的调用依次执行，排队的调用收到进度通知。
            var logs = new[] { new ProgressLog(), new ProgressLog() };
            var calls = logs.Select(log => client.CallToolAsync("media_info", arguments, log, cancellationToken: token).AsTask()).ToArray();
            await WaitForAsync(() => File.Exists(started), token);
            await WaitForAsync(() => logs.Any(log => log.Values.Any(value =>
                value.Message?.StartsWith("Waiting to start", StringComparison.Ordinal) == true)), token);
            await server.UpdateAccountsAsync([alice with { McpTokens = [second] }]);
            foreach (var result in await Task.WhenAll(calls))
            {
                Assert.True(result.IsError);
                Assert.Contains("revoked", Text(result));
            }
        }

        // 修改账号的目录：按原目录执行的调用停止。
        File.Delete(started);
        await using (var client = await Connect(endpoint, secondSecret, token))
        {
            var call = client.CallToolAsync("media_info", arguments, cancellationToken: token).AsTask();
            await WaitForAsync(() => File.Exists(started), token);
            Assert.Equal(WebUiDirectoryChange.Applied, await server.UpdateDirectoriesAsync(alice.Id, moved, null, token));
            var result = await call;
            Assert.True(result.IsError);
            Assert.Contains("folders", Text(result));
        }

        static async Task<McpClient> Connect(Uri endpoint, string secret, CancellationToken token) =>
            await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = endpoint,
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + secret }
            }), cancellationToken: token);

        static async Task WaitForAsync(Func<bool> condition, CancellationToken token)
        {
            while (!condition())
                await Task.Delay(20, token);
        }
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

        public void Report(ProgressNotificationValue value) => Values.Enqueue(value);
    }
}
