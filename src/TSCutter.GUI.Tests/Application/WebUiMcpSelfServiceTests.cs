using System.Text.Json;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Web;
using Xunit;

namespace TSCutter.GUI.Tests.Application;

/// <summary>
/// 账号在网页端自行管理 MCP 访问令牌：服务按账号新建、撤销令牌并由宿主保存，令牌只显示一次；
/// 管理员关闭自助功能或账号停用时拒绝；编辑进程与服务进程之间的请求行无法解析时忽略。
/// </summary>
public sealed class WebUiMcpSelfServiceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("tscutter-web-mcp-self-");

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
    public async Task AccountsCreateAndRevokeTheirOwnTokens()
    {
        var hash = WebUiPassword.Hash("test-password");
        var accounts = new List<WebUiAccount>
        {
            new() { UserName = "alice", PasswordHash = hash },
            new() { UserName = "bob", PasswordHash = hash }
        };
        var logins = new WebUiLoginStore();
        logins.UpdateAccounts(accounts);
        await using var server = CreateServer(logins);
        // 与桌面端宿主相同：按最新的账号修改令牌，再更新服务中的账号。
        server.McpTokensEditor = async (id, change) =>
        {
            var index = accounts.FindIndex(account => account.Id == id);
            accounts[index] = accounts[index] with { McpTokens = change(accounts[index].McpTokens ?? []) };
            await server.UpdateAccountsAsync(accounts);
        };
        var alice = accounts[0].Id;

        var listed = await server.AnswerMcpTokensAsync(alice, new WebUiMcpTokensRequest(WebUiMcpTokensAction.List));
        Assert.Equal(WebUiMcpTokensError.None, listed.Error);
        Assert.Equal("alice", listed.UserName);
        Assert.Empty(listed.Tokens);

        var created = await server.AnswerMcpTokensAsync(alice, new WebUiMcpTokensRequest(WebUiMcpTokensAction.Create, "claude"));
        Assert.Equal(WebUiMcpTokensError.None, created.Error);
        Assert.Equal("claude", Assert.Single(created.Tokens).Name);
        Assert.Equal("alice", logins.AuthenticateMcp(created.Secret)?.UserName);
        Assert.Null((await server.AnswerMcpTokensAsync(alice, new WebUiMcpTokensRequest(WebUiMcpTokensAction.List))).Secret);
        Assert.Empty(accounts[1].McpTokens ?? []);

        Assert.Equal(WebUiMcpTokensError.Duplicate,
            (await server.AnswerMcpTokensAsync(alice, new WebUiMcpTokensRequest(WebUiMcpTokensAction.Create, "CLAUDE"))).Error);
        Assert.Equal(WebUiMcpTokensError.InvalidName,
            (await server.AnswerMcpTokensAsync(alice, new WebUiMcpTokensRequest(WebUiMcpTokensAction.Create, "bad name"))).Error);
        Assert.Equal(WebUiMcpTokensError.Missing,
            (await server.AnswerMcpTokensAsync(alice, new WebUiMcpTokensRequest(WebUiMcpTokensAction.Revoke, "other"))).Error);
        for (var index = 1; index < WebUiMcpTokens.MaxPerAccount; index++)
            Assert.Equal(WebUiMcpTokensError.None,
                (await server.AnswerMcpTokensAsync(alice, new WebUiMcpTokensRequest(WebUiMcpTokensAction.Create, $"client{index}"))).Error);
        var full = await server.AnswerMcpTokensAsync(alice, new WebUiMcpTokensRequest(WebUiMcpTokensAction.Create, "extra"));
        Assert.Equal(WebUiMcpTokensError.Limit, full.Error);
        Assert.Null(full.Secret);
        Assert.Equal(WebUiMcpTokens.MaxPerAccount, full.Tokens.Length);

        var revoked = await server.AnswerMcpTokensAsync(alice, new WebUiMcpTokensRequest(WebUiMcpTokensAction.Revoke, "Claude"));
        Assert.Equal(WebUiMcpTokensError.None, revoked.Error);
        Assert.DoesNotContain(revoked.Tokens, token => token.Name == "claude");
        Assert.Null(logins.AuthenticateMcp(created.Secret));
    }

    [Fact]
    public async Task SelfServiceIsRefusedWhenTurnedOffOrTheAccountIsDisabled()
    {
        var (token, secret) = WebUiMcpTokens.Create("claude");
        var hash = WebUiPassword.Hash("test-password");
        var alice = new WebUiAccount { UserName = "alice", PasswordHash = hash, McpTokens = [token] };
        var bob = new WebUiAccount { UserName = "bob", PasswordHash = hash, Enabled = false };
        var logins = new WebUiLoginStore();
        logins.UpdateAccounts([alice, bob]);
        await using var server = CreateServer(logins);
        var edits = 0;
        var request = new WebUiMcpTokensRequest(WebUiMcpTokensAction.Revoke, "claude");

        // 宿主没有提供保存方式时不能自行管理。
        Assert.Equal(WebUiMcpTokensError.Disabled, (await server.AnswerMcpTokensAsync(alice.Id, request)).Error);
        server.McpTokensEditor = (_, _) =>
        {
            edits++;
            return Task.CompletedTask;
        };
        server.McpSelfService = false;
        var disabled = await server.AnswerMcpTokensAsync(alice.Id, request);
        Assert.Equal(WebUiMcpTokensError.Disabled, disabled.Error);
        Assert.Empty(disabled.Tokens);
        server.McpSelfService = true;
        Assert.Equal(WebUiMcpTokensError.Failed,
            (await server.AnswerMcpTokensAsync(bob.Id, new WebUiMcpTokensRequest(WebUiMcpTokensAction.Create, "claude"))).Error);
        Assert.Equal(WebUiMcpTokensError.Failed,
            (await server.AnswerMcpTokensAsync(alice.Id, new WebUiMcpTokensRequest((WebUiMcpTokensAction)99, "claude"))).Error);
        Assert.Equal(0, edits);
        Assert.Equal("alice", logins.AuthenticateMcp(secret)?.UserName);
    }

    [Fact]
    public async Task HeadlessServiceSavesSelfServiceTokensAndFollowsTheSwitch()
    {
        var store = new WebUiAccountStore(Path.Combine(_root.FullName, "remote-editing.json"));
        using var output = new StringWriter();
        Task<int> Command(params string[] args) => WebUiCommandLine.RunUsersAsync(
            ["--web-user", .. args, "--config", store.PathName], new StringReader("test-password"), output);
        await Command("add", "alice", "--password-stdin");
        await using var host = await WebUiHeadlessHost.StartAsync(WebUiCommandLine.ParseLaunch(
            ["--web-ui", "0", _root.FullName, _root.FullName, "--accounts", "--config", store.PathName]));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var alice = Assert.Single(host.Accounts).Id;

        var created = await host.AnswerMcpTokensAsync(alice, new WebUiMcpTokensRequest(WebUiMcpTokensAction.Create, "claude"));
        Assert.Equal(WebUiMcpTokensError.None, created.Error);
        var saved = Assert.Single(Assert.Single(store.Read().Accounts).McpTokens!);
        Assert.Equal(WebUiMcpTokens.Digest(created.Secret!), saved.Hash);
        Assert.DoesNotContain(created.Secret!, File.ReadAllText(store.PathName));
        Assert.Equal("claude", Assert.Single(Assert.Single(host.Accounts).McpTokens!).Name);

        await Command("mcp-self-service", "off");
        Assert.False(store.Read().McpSelfService);
        var request = new WebUiMcpTokensRequest(WebUiMcpTokensAction.List);
        while ((await host.AnswerMcpTokensAsync(alice, request)).Error != WebUiMcpTokensError.Disabled)
            await Task.Delay(20, timeout.Token);
        await Command("mcp-self-service", "on");
        while ((await host.AnswerMcpTokensAsync(alice, request)).Error != WebUiMcpTokensError.None)
            await Task.Delay(20, timeout.Token);
        await Assert.ThrowsAsync<ArgumentException>(() => Command("mcp-self-service", "maybe"));
    }

    [Fact]
    public void RequestLinesRoundTripAndMalformedLinesAreIgnored()
    {
        var id = Guid.NewGuid().ToString("N");
        Assert.True(WebUiMcpTokensProtocol.TryDecode(
            WebUiMcpTokensProtocol.Encode(id, new WebUiMcpTokensRequest(WebUiMcpTokensAction.Create, "claude")),
            out var requestId, out WebUiMcpTokensRequest? request));
        Assert.Equal(id, requestId);
        Assert.Equal(new WebUiMcpTokensRequest(WebUiMcpTokensAction.Create, "claude"), request);

        var reply = new WebUiMcpTokensReply(WebUiMcpTokensError.None, "alice",
            [new WebUiMcpTokenInfo("claude", DateTimeOffset.UnixEpoch)], "http://example.test:5360/mcp", "secret");
        Assert.True(WebUiMcpTokensProtocol.TryDecode(WebUiMcpTokensProtocol.Encode(id, reply), out _, out WebUiMcpTokensReply? decoded));
        Assert.Equal(reply.Address, decoded!.Address);
        Assert.Equal(reply.Secret, decoded.Secret);
        Assert.Equal(reply.Tokens, decoded.Tokens);

        foreach (var line in new[] { "", "no-separator", $"not-an-id:{Convert.ToBase64String("{}"u8)}", $"{id}:***", $"{id}:{Convert.ToBase64String("[1"u8)}" })
            Assert.False(WebUiMcpTokensProtocol.TryDecode(line, out _, out WebUiMcpTokensRequest? _));
    }

    [Fact]
    public void SelfServiceDefaultsOnAndFollowsTheDesktopSettings()
    {
        Assert.True(JsonSerializer.Deserialize("{}", AppJsonContext.Default.RemoteEditingConfig)!.McpSelfService);
        var config = new AppConfig { WebUiMcpSelfService = false };
        var shared = RemoteEditingConfig.From(config);
        Assert.False(shared.McpSelfService);
        shared.McpSelfService = true;
        shared.ApplyTo(config);
        Assert.True(config.WebUiMcpSelfService);
    }

    private WebUiServer CreateServer(WebUiLoginStore logins) =>
        new(new WebUiServerOptions(new MediaWorkspace(_root.FullName, _root.FullName), 0, false, 2, null, "Standard", "en-US", false, "unused-worker"), logins);
}
