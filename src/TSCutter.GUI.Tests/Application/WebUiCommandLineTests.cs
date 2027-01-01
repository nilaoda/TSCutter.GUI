using System.Globalization;
using System.Net;
using System.Text.Json;
using TSCutter.Core.IO;
using TSCutter.GUI.Web;
using TSCutter.GUI.Utils.Application;
using Xunit;

namespace TSCutter.GUI.Tests.Application;

public sealed class WebUiCommandLineTests
{
    [Fact]
    public void LaunchKeepsPairingModeAndExplicitlyEnablesAccounts()
    {
        var single = WebUiCommandLine.ParseLaunch(["--web-ui", "0", "input", "output"]);
        Assert.False(single.Accounts);
        Assert.False(single.AllowLan);
        var multi = WebUiCommandLine.ParseLaunch(["--web-ui", "5360", "input", "output", "--accounts", "--lan", "--ipv6",
            "--max-workers", "2", "--config", "users.json"]);
        Assert.True(multi.Accounts);
        Assert.True(multi.AllowLan);
        Assert.True(multi.EnableIpv6);
        Assert.Equal(2, multi.MaxWorkers);
        Assert.Equal("users.json", multi.ConfigPath);
    }

    [Theory]
    [InlineData("--ipv6")]
    [InlineData("--accounts --accounts")]
    [InlineData("--lan --lan")]
    [InlineData("--accounts --config --lan")]
    [InlineData("--accounts --max-workers 0")]
    [InlineData("extra")]
    [InlineData("--max-workers 2")]
    [InlineData("--accounts --max-workers 17")]
    [InlineData("--accounts --config")]
    public void InvalidLaunchOptionsAreRejected(string options) =>
        Assert.Throws<ArgumentException>(() => WebUiCommandLine.ParseLaunch(
            new[] { "--web-ui", "0", "input", "output" }.Concat(options.Split(' ')).ToArray()));

    [Theory]
    [InlineData("0 input")]
    [InlineData("80 input output")]
    [InlineData("65536 input output")]
    [InlineData("+5360 input output")]
    public void InvalidLaunchArgumentsAreRejected(string arguments) =>
        Assert.Throws<ArgumentException>(() => WebUiCommandLine.ParseLaunch(["--web-ui", .. arguments.Split(' ')]));

    [Fact]
    public void LaunchAcceptsOptionsInAnyPositionAndShowsHelp()
    {
        var options = WebUiCommandLine.ParseLaunch(["--web-ui", "--accounts", "5360", "input", "--config=users.json", "output"]);
        Assert.Equal(5360, options.Port);
        Assert.Equal("output", options.OutputDirectory);
        Assert.Equal("users.json", options.ConfigPath);
        using var help = new StringWriter();
        Assert.False(WebUiCommandLine.WriteLaunchHelp(["--web-ui", "0", "input", "output"], help));
        Assert.True(WebUiCommandLine.WriteLaunchHelp(["--web-ui", "--help"], help));
        Assert.Contains("--max-workers <count>", help.ToString());
    }

    [Fact]
    public async Task HelpAndDiagnosticsStayInEnglishAndResponseFilesAreNotRead()
    {
        using var files = new AccountFiles();
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo("zh-CN");
        try
        {
            var missing = Assert.Throws<ArgumentException>(() => WebUiCommandLine.ParseLaunch(["--web-ui", "0", "input"]));
            Assert.Contains("Required argument 'output-directory' missing", missing.Message);
            Assert.Contains("--web-ui --help", missing.Message);
            using var help = new StringWriter();
            Assert.Equal(0, await WebUiCommandLine.RunUsersAsync(["--web-user", "help", "token-add"], StringReader.Null, help));
            Assert.Contains("<token-name>", help.ToString());
            Assert.Contains("Show help and usage information", help.ToString());
            Assert.Equal("zh-CN", CultureInfo.CurrentUICulture.Name);
        }
        finally { CultureInfo.CurrentUICulture = previous; }

        // @ 开头的参数是普通取值，不展开成参数文件。
        File.WriteAllText(Path.Combine(files.Root.FullName, "arguments.rsp"), "list");
        var response = await Assert.ThrowsAsync<ArgumentException>(() => WebUiCommandLine.RunUsersAsync(
            ["--web-user", "@" + Path.Combine(files.Root.FullName, "arguments.rsp")], StringReader.Null, files.Output));
        Assert.Contains("Unrecognized command or argument '@", response.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => files.Command("add", "bob", "--password-stdin", "--password-stdin"));
        await Assert.ThrowsAsync<ArgumentException>(() => files.Command("list", "extra"));
        var empty = await Assert.ThrowsAsync<ArgumentException>(() => WebUiCommandLine.RunUsersAsync(
            ["--web-user", "list", "--config", " "], StringReader.Null, files.Output));
        Assert.StartsWith("Missing value for --config.", empty.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => WebUiCommandLine.RunUsersAsync(["--web-user"], StringReader.Null, files.Output));
        Assert.Empty(files.Store.Read().Accounts);
    }

    [Fact]
    public async Task CommandsManageAccountsAndOnlyPersistPasswordHashes()
    {
        using var files = new AccountFiles();
        await files.Command("add", "alice", "--input", files.Root.FullName, "--output", files.Root.FullName, "--password-stdin");
        var account = Assert.Single(files.Store.Read().Accounts);
        Assert.Equal(files.Root.FullName, account.InputDirectory);
        Assert.True(WebUiPassword.Verify("test-password", account.PasswordHash));
        Assert.DoesNotContain("test-password", File.ReadAllText(files.Store.PathName));
        Assert.DoesNotContain("test-password", files.Output.ToString());
        Assert.DoesNotContain(account.PasswordHash, files.Output.ToString());
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(files.Store.PathName));
        await Assert.ThrowsAsync<ArgumentException>(() => files.Command("add", "ALICE", "--password-stdin"));
        await Assert.ThrowsAsync<ArgumentException>(() => files.Command("delete", "missing"));
        await Assert.ThrowsAsync<ArgumentException>(() => files.Command("password", "alice", "--unknown"));
        var bytes = File.ReadAllBytes(files.Store.PathName);
        await Assert.ThrowsAsync<ArgumentException>(() => WebUiCommandLine.RunUsersAsync(
            ["--web-user", "password", "alice", "--password-stdin", "--config", files.Store.PathName], new StringReader("short"), files.Output));
        Assert.Equal(bytes, File.ReadAllBytes(files.Store.PathName));
        var mismatched = new Queue<string>(["first-password", "second-password"]);
        await Assert.ThrowsAsync<ArgumentException>(() => WebUiCommandLine.RunUsersAsync(
            ["--web-user", "password", "alice", "--config", files.Store.PathName], StringReader.Null, files.Output, mismatched.Dequeue));
        Assert.Equal(bytes, File.ReadAllBytes(files.Store.PathName));

        files.Store.SavePreferences(account.Id, "user-preferences");
        await WebUiCommandLine.RunUsersAsync(["--web-user", "password", "alice", "--config", files.Store.PathName],
            StringReader.Null, files.Output, () => "interactive-password");
        Assert.True(WebUiPassword.Verify("interactive-password", Assert.Single(files.Store.Read().Accounts).PasswordHash));
        Assert.DoesNotContain("interactive-password", files.Output.ToString());
        await files.Command("disable", "alice");
        Assert.False(Assert.Single(files.Store.Read().Accounts).Enabled);
        await files.Command("enable", "alice");
        Assert.True(Assert.Single(files.Store.Read().Accounts).Enabled);
        var saved = Assert.Single(files.Store.Read().Accounts);
        Assert.Equal("user-preferences", saved.Preferences);
        using var listing = new StringWriter();
        await WebUiCommandLine.RunUsersAsync(["--web-user", "list", "--config", files.Store.PathName], StringReader.Null, listing);
        Assert.Contains("alice", listing.ToString());
        Assert.DoesNotContain(saved.PasswordHash, listing.ToString());
        await files.Command("delete", "alice");
        Assert.Empty(files.Store.Read().Accounts);
        files.Store.SavePreferences(account.Id, "late-preferences");
        Assert.Empty(files.Store.Read().Accounts);
    }

    [Fact]
    public async Task ConcurrentPreferenceAndAccountChangesPreserveBothUpdates()
    {
        using var files = new AccountFiles();
        await files.Command("add", "alice", "--password-stdin");
        var id = Assert.Single(files.Store.Read().Accounts).Id;
        await Task.WhenAll(Task.Run(() => files.Store.SavePreferences(id, "latest-preferences")),
            Task.Run(() => files.Store.Update(config => config.Accounts[0] = config.Accounts[0] with { Enabled = false })));
        var account = Assert.Single(files.Store.Read().Accounts);
        Assert.False(account.Enabled);
        Assert.Equal("latest-preferences", account.Preferences);
        var before = File.ReadAllBytes(files.Store.PathName);
        Assert.Throws<ArgumentException>(() => files.Store.Update(config => config.Accounts.Add(account)));
        Assert.Equal(before, File.ReadAllBytes(files.Store.PathName));
    }

    [Fact]
    public async Task HeadlessHostUsesAccountLoginAndReloadsOnlyAffectedUsers()
    {
        using var files = new AccountFiles();
        await files.Command("add", "alice", "--password-stdin");
        await files.Command("add", "bob", "--password-stdin");
        var options = files.LaunchOptions;
        await using var host = await WebUiHeadlessHost.StartAsync(options);
        await Assert.ThrowsAsync<IOException>(() => WebUiHeadlessHost.StartAsync(options));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var origin = new Uri($"http://127.0.0.1:{host.Port}");
        using var alice = CreateBrowser(origin);
        using var bob = CreateBrowser(origin);
        using (var response = await alice.GetAsync("/auth", token))
        {
            Assert.Equal("login", await response.Content.ReadAsStringAsync(token));
            Assert.Equal("accounts", Assert.Single(response.Headers.GetValues("X-TSCutter-Auth")));
        }
        using (var pair = await alice.PostAsync("/pair", new StringContent(""), token))
            Assert.Equal(HttpStatusCode.NotFound, pair.StatusCode);
        Assert.Equal(HttpStatusCode.OK, await Login(alice, "alice", "test-password", token));
        Assert.Equal(HttpStatusCode.OK, await Login(bob, "bob", "test-password", token));
        await WebUiCommandLine.RunUsersAsync(["--web-user", "password", "alice", "--password-stdin", "--config", files.Store.PathName],
            new StringReader("another-password"), files.Output);
        await WaitForAccountsAsync(host, files.Store, token);
        Assert.Equal("login", await alice.GetStringAsync("/auth", token));
        Assert.Equal("remembered", await bob.GetStringAsync("/auth", token));
        Assert.Equal(HttpStatusCode.Unauthorized, await Login(alice, "alice", "test-password", token));
        Assert.Equal(HttpStatusCode.OK, await Login(alice, "alice", "another-password", token));
        await files.Command("disable", "alice");
        await WaitForAccountsAsync(host, files.Store, token);
        Assert.Equal("login", await alice.GetStringAsync("/auth", token));
        Assert.Equal("remembered", await bob.GetStringAsync("/auth", token));
        await files.Command("enable", "alice");
        await WaitForAccountsAsync(host, files.Store, token);
        Assert.Equal(HttpStatusCode.OK, await Login(alice, "alice", "another-password", token));
        await files.Command("delete", "alice");
        await WaitForAccountsAsync(host, files.Store, token);
        Assert.Equal("login", await alice.GetStringAsync("/auth", token));
        Assert.Equal("remembered", await bob.GetStringAsync("/auth", token));
        await files.Command("add", "carol", "--password-stdin");
        await WaitForAccountsAsync(host, files.Store, token);
        Assert.Equal(HttpStatusCode.OK, await Login(alice, "carol", "test-password", token));
    }

    [Fact]
    public async Task HeadlessHostRejectsMissingOrCorruptAccountsWithoutFallingBackToPairing()
    {
        using var files = new AccountFiles();
        await Assert.ThrowsAsync<ArgumentException>(() => WebUiHeadlessHost.StartAsync(files.LaunchOptions));
        File.WriteAllText(files.Store.PathName, "{");
        await Assert.ThrowsAsync<JsonException>(() => WebUiHeadlessHost.StartAsync(files.LaunchOptions));
        File.Delete(files.Store.PathName);
        await files.Command("add", "alice", "--password-stdin");
        await files.Command("disable", "alice");
        await Assert.ThrowsAsync<ArgumentException>(() => WebUiHeadlessHost.StartAsync(files.LaunchOptions));
        await files.Command("enable", "alice");
        await using var host = await WebUiHeadlessHost.StartAsync(files.LaunchOptions);
        Assert.NotEqual(0, host.Port);
    }

    [Fact]
    public async Task AccountWatcherKeepsLoginsThroughNullConfigAndAppliesTheNextEdit()
    {
        using var files = new AccountFiles();
        await files.Command("add", "alice", "--password-stdin");
        await using var host = await WebUiHeadlessHost.StartAsync(files.LaunchOptions);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var alice = CreateBrowser(new Uri($"http://127.0.0.1:{host.Port}"));
        Assert.Equal(HttpStatusCode.OK, await Login(alice, "alice", "test-password", token));

        var config = files.Store.Read();
        var previousError = Console.Error;
        using var errors = new ReloadErrorWriter(previousError);
        try
        {
            Console.SetError(errors);
            File.WriteAllText(files.Store.PathName, "null");
            await errors.EmptyConfiguration.WaitAsync(token);
        }
        finally
        {
            Console.SetError(previousError);
        }
        Assert.True(Assert.Single(host.Accounts).Enabled);
        Assert.Equal("remembered", await alice.GetStringAsync("/auth", token));

        config.Accounts[0] = config.Accounts[0] with { Enabled = false };
        File.WriteAllText(files.Store.PathName, JsonSerializer.Serialize(config, AppJsonContext.Default.RemoteEditingConfig));
        await WaitForAccountsAsync(host, files.Store, token);
        Assert.Equal("login", await alice.GetStringAsync("/auth", token));
        Assert.Equal(HttpStatusCode.Unauthorized, await Login(alice, "alice", "test-password", token));
    }

    [Fact]
    public async Task AccountWatcherHandlesInPlaceEditsDeletionAndRecreation()
    {
        using var files = new AccountFiles();
        await files.Command("add", "alice", "--password-stdin");
        await using var host = await WebUiHeadlessHost.StartAsync(files.LaunchOptions);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var original = File.ReadAllBytes(files.Store.PathName);
        var config = files.Store.Read();
        config.Accounts[0] = config.Accounts[0] with { Enabled = false };
        File.WriteAllText(files.Store.PathName, JsonSerializer.Serialize(config, AppJsonContext.Default.RemoteEditingConfig));
        await WaitForAccountsAsync(host, files.Store, token);
        Assert.False(Assert.Single(host.Accounts).Enabled);
        File.Delete(files.Store.PathName);
        await WaitForAccountsAsync(host, files.Store, token);
        Assert.Empty(host.Accounts);
        File.WriteAllBytes(files.Store.PathName, original);
        await WaitForAccountsAsync(host, files.Store, token);
        Assert.True(Assert.Single(host.Accounts).Enabled);
    }

    private static async Task WaitForAccountsAsync(WebUiHeadlessHost host, WebUiAccountStore store, CancellationToken token)
    {
        var expected = store.Read().Accounts;
        while (!host.Accounts.SequenceEqual(expected))
            await Task.Delay(20, token);
    }

    private static HttpClient CreateBrowser(Uri origin)
    {
        var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = origin };
        client.DefaultRequestHeaders.Add("Origin", origin.GetLeftPart(UriPartial.Authority));
        return client;
    }

    private static async Task<HttpStatusCode> Login(HttpClient browser, string name, string password, CancellationToken token)
    {
        using var response = await browser.PostAsync("/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = name, ["password"] = password
        }), token);
        return response.StatusCode;
    }

    private sealed class ReloadErrorWriter(TextWriter previous) : TextWriter
    {
        private readonly TaskCompletionSource emptyConfiguration = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task EmptyConfiguration => emptyConfiguration.Task;
        public override System.Text.Encoding Encoding => previous.Encoding;

        public override void WriteLine(string? value)
        {
            previous.WriteLine(value);
            if (value == "Could not reload Web UI accounts: The remote editing configuration is empty.")
                emptyConfiguration.TrySetResult();
        }
    }

    [Fact]
    public async Task TokenCommandsShowATokenOnceAndOnlyPersistItsDigest()
    {
        using var files = new AccountFiles();
        await files.Command("add", "alice", "--password-stdin");
        await files.Command("token-add", "alice", "claude");
        var printed = files.Output.ToString();
        var secret = printed.Split('\n').Select(line => line.Trim()).Single(line => line.StartsWith(WebUiMcpTokens.Prefix, StringComparison.Ordinal));
        var token = Assert.Single(Assert.Single(files.Store.Read().Accounts).McpTokens!);
        Assert.Equal("claude", token.Name);
        Assert.Equal(WebUiMcpTokens.Digest(secret), token.Hash);
        Assert.DoesNotContain(secret, File.ReadAllText(files.Store.PathName));
        var logins = new WebUiLoginStore();
        logins.UpdateAccounts(files.Store.Read().Accounts);
        Assert.Equal("alice", logins.AuthenticateMcp(secret)?.UserName);

        await Assert.ThrowsAsync<ArgumentException>(() => files.Command("token-add", "alice", "CLAUDE"));
        await Assert.ThrowsAsync<ArgumentException>(() => files.Command("token-add", "alice", "bad name"));
        await Assert.ThrowsAsync<ArgumentException>(() => files.Command("token-add", "missing", "claude"));
        using (var listing = new StringWriter())
        {
            await WebUiCommandLine.RunUsersAsync(["--web-user", "token-list", "alice", "--config", files.Store.PathName], StringReader.Null, listing);
            Assert.Contains("claude", listing.ToString());
            Assert.DoesNotContain(secret, listing.ToString());
            Assert.DoesNotContain(token.Hash, listing.ToString());
        }
        await Assert.ThrowsAsync<ArgumentException>(() => files.Command("token-revoke", "alice", "other"));
        await files.Command("token-revoke", "alice", "Claude");
        Assert.Empty(Assert.Single(files.Store.Read().Accounts).McpTokens!);
        logins.UpdateAccounts(files.Store.Read().Accounts);
        Assert.Null(logins.AuthenticateMcp(secret));
    }

    private sealed class AccountFiles : IDisposable
    {
        internal DirectoryInfo Root { get; } = new(MediaFileUtil.CanonicalDirectory(
            Directory.CreateTempSubdirectory("tscutter-cli-accounts-").FullName));
        internal WebUiAccountStore Store => new(Path.Combine(Root.FullName, "remote-editing.json"));
        internal StringWriter Output { get; } = new();
        internal WebUiLaunchOptions LaunchOptions => WebUiCommandLine.ParseLaunch(
            ["--web-ui", "0", Root.FullName, Root.FullName, "--accounts", "--config", Store.PathName]);

        internal Task<int> Command(params string[] args) => WebUiCommandLine.RunUsersAsync(
            new[] { "--web-user" }.Concat(args).Concat(["--config", Store.PathName]).ToArray(), new StringReader("test-password"), Output);

        public void Dispose()
        {
            Output.Dispose();
            Root.Delete(recursive: true);
        }
    }
}
