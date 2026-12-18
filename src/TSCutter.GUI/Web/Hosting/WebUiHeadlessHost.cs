using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Files;

namespace TSCutter.GUI.Web;

// 无头宿主只负责账号和工作区进程，界面由按需启动的编辑进程初始化。
internal sealed class WebUiHeadlessHost : IAsyncDisposable
{
    private readonly WebUiAccountStore store;
    private readonly WebUiServer server;
    private readonly FileStream owner;
    private readonly CancellationTokenSource stopping = new();
    private readonly Channel<bool> changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropWrite
    });
    private WebUiAccount[] accounts;
    private FileSystemWatcher? watcher;
    private Task? refreshing;
    private int restartWatcher;
    private int disposed;

    private WebUiHeadlessHost(WebUiAccountStore store, WebUiLoginStore logins, WebUiServer server, FileStream owner)
    {
        this.store = store;
        this.server = server;
        this.owner = owner;
        accounts = logins.GetAccounts();
        server.PreferencesChanged += SavePreferences;
        server.McpTokensEditor = EditMcpTokensAsync;
    }

    internal int Port => server.Port;
    internal IReadOnlyList<WebUiAccount> Accounts => Volatile.Read(ref accounts);

    /// <summary>按账号网页端的请求列出、新建或撤销其令牌，与编辑进程发来的请求走同一流程。</summary>
    internal Task<WebUiMcpTokensReply> AnswerMcpTokensAsync(string accountId, WebUiMcpTokensRequest request) =>
        server.AnswerMcpTokensAsync(accountId, request);

    internal static async Task<WebUiHeadlessHost> StartAsync(WebUiLaunchOptions options, CancellationToken token = default)
    {
        var store = new WebUiAccountStore(options.ConfigPath);
        Directory.CreateDirectory(Path.GetDirectoryName(store.PathName)!);
        FileStream owner;
        try
        {
            owner = new FileStream(store.PathName + ".host.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error)
        {
            throw new IOException("Another headless service is using this account configuration.", error);
        }
        WebUiHeadlessHost? host = null;
        WebUiServer? server = null;
        try
        {
            var config = store.Read();
            if (!config.Accounts.Any(account => account.Enabled))
                throw new ArgumentException("Add an enabled account with --web-user add before starting --web-ui --accounts.");
            var workspace = new MediaWorkspace(options.InputDirectory, options.OutputDirectory);
            foreach (var account in config.Accounts.Where(account => account.Enabled))
                _ = WebUiServer.CreateWorkspace(workspace, account);
            var workers = options.MaxWorkers ?? config.MaxWorkers;
            var preferences = ReadPreferences(options, store);
            var dark = preferences.ThemeVariantMode == ThemeVariantMode.Dark;
            var logins = new WebUiLoginStore();
            logins.UpdateAccounts(config.Accounts);
            server = new WebUiServer(new WebUiServerOptions(workspace, options.Port, options.AllowLan, workers,
                WebUiPreferences.CreateSnapshot(preferences), dark ? preferences.DarkThemeName : preferences.ThemeName,
                preferences.Language, dark, EnableIpv6: options.EnableIpv6), logins)
            {
                McpSelfService = config.McpSelfService
            };
            host = new WebUiHeadlessHost(store, logins, server, owner);
            host.RestartWatching();
            await server.StartAsync(token);
            store.Update(current =>
            {
                current.InputDirectory = workspace.InputDirectory;
                current.OutputDirectory = workspace.OutputDirectory;
                current.Port = options.Port;
                current.AllowLan = options.AllowLan;
                current.EnableIpv6 = options.EnableIpv6;
                current.MaxWorkers = workers;
            });
            host.refreshing = host.RefreshAsync(host.stopping.Token);
            return host;
        }
        catch
        {
            if (host is not null)
                await host.DisposeAsync();
            else
            {
                try
                {
                    if (server is not null)
                        await server.DisposeAsync();
                }
                finally { owner.Dispose(); }
            }
            throw;
        }
    }

    private async Task RefreshAccountsAsync()
    {
        var config = store.Read();
        server.McpSelfService = config.McpSelfService;
        var next = config.Accounts.ToArray();
        if (next.SequenceEqual(accounts))
            return;
        await server.UpdateAccountsAsync(next);
        Volatile.Write(ref accounts, next);
    }

    // 账号在网页端自行修改令牌：按配置文件中最新的账号修改并保存，再立即更新服务中的账号，不等待文件监听。
    private async Task EditMcpTokensAsync(string id, Func<WebUiMcpToken[], WebUiMcpToken[]> change)
    {
        await Task.Run(() => store.Update(config =>
        {
            var index = config.Accounts.FindIndex(account => account.Id == id);
            if (index < 0)
                throw new InvalidOperationException("The account no longer exists.");
            config.Accounts[index] = config.Accounts[index] with { McpTokens = change(config.Accounts[index].McpTokens ?? []) };
        }));
        await RefreshAccountsAsync();
    }

    private void SavePreferences(string id, string preferences)
    {
        try
        {
            store.SavePreferences(id, preferences);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            Console.Error.WriteLine($"Could not save Web UI preferences: {error.Message}");
        }
    }

    internal static async Task<int> RunAsync(WebUiLaunchOptions options)
    {
        await using var host = await StartAsync(options);
        foreach (var address in WebUiHttp.GetAddresses(options.AllowLan, options.EnableIpv6))
            Console.WriteLine($"Web UI: {new UriBuilder("http", address.ToString(), host.Port).Uri.AbsoluteUri}");
        Console.WriteLine("Sign in with a Web UI account. Press Ctrl+C to stop.");
        await host.server.WaitForShutdownAsync();
        return 0;
    }

    private void RestartWatching()
    {
        watcher?.Dispose();
        watcher = null;
        var next = new FileSystemWatcher(Path.GetDirectoryName(store.PathName)!, Path.GetFileName(store.PathName))
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
        };
        next.Changed += OnConfigurationChanged;
        next.Created += OnConfigurationChanged;
        next.Deleted += OnConfigurationChanged;
        next.Renamed += OnConfigurationChanged;
        next.Error += (_, error) =>
        {
            Console.Error.WriteLine($"Web UI account watcher failed: {error.GetException().Message}");
            Interlocked.Exchange(ref restartWatcher, 1);
            changes.Writer.TryWrite(true);
        };
        try
        {
            next.EnableRaisingEvents = true;
            watcher = next;
            // 监听建立后再核对一次配置，覆盖启动和重建监听期间的变更。
            changes.Writer.TryWrite(true);
        }
        catch { next.Dispose(); throw; }
    }

    private void OnConfigurationChanged(object sender, FileSystemEventArgs args) => changes.Writer.TryWrite(true);

    private async Task RefreshAsync(CancellationToken token)
    {
        try
        {
            while (await changes.Reader.WaitToReadAsync(token))
            {
                // 合并短时间内的重复通知，持续写入也只等待一个合并窗口。
                await Task.Delay(100, token);
                while (changes.Reader.TryRead(out _)) { }
                try
                {
                    if (Interlocked.Exchange(ref restartWatcher, 0) != 0)
                        RestartWatching();
                    await RefreshAccountsAsync();
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                    or JsonException or ArgumentException)
                {
                    Console.Error.WriteLine($"Could not reload Web UI accounts: {error.Message}");
                    if (watcher is null)
                    {
                        Interlocked.Exchange(ref restartWatcher, 1);
                        await Task.Delay(1000, token);
                        changes.Writer.TryWrite(true);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static AppConfig ReadPreferences(WebUiLaunchOptions options, WebUiAccountStore store)
    {
        // 显式 --config 时偏好与账号文件保持同目录；默认路径则跟随标记选择的数据根目录。
        var path = options.ConfigPath == WebUiAccountStore.DefaultPath
            ? AppDataPaths.GetPath(Environment.SpecialFolder.ApplicationData, "config.json")
            : Path.Combine(Path.GetDirectoryName(store.PathName)!, "config.json");
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), AppJsonContext.Default.AppConfig) ?? new AppConfig() : new AppConfig();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Console.Error.WriteLine($"Could not load editor preferences: {error.Message}");
            return new AppConfig();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        try
        {
            await stopping.CancelAsync();
            if (refreshing is not null)
                await refreshing;
        }
        finally
        {
            watcher?.Dispose();
            try
            {
                await server.DisposeAsync();
            }
            finally
            {
                server.PreferencesChanged -= SavePreferences;
                owner.Dispose();
                stopping.Dispose();
            }
        }
    }
}
