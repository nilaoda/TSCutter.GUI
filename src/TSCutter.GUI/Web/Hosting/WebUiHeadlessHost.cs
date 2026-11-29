using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Files;

namespace TSCutter.GUI.Web;

// 无头宿主只负责账号和工作区进程，界面由按需启动的编辑进程初始化。
internal sealed class WebUiHeadlessHost : IAsyncDisposable
{
    private readonly WebUiAccountStore store;
    private readonly WebUiServer server;
    private readonly FileStream owner;
    private WebUiAccount[] accounts;

    private WebUiHeadlessHost(WebUiAccountStore store, WebUiLoginStore logins, WebUiServer server, FileStream owner)
    {
        this.store = store;
        this.server = server;
        this.owner = owner;
        accounts = logins.GetAccounts();
        server.PreferencesChanged += SavePreferences;
    }

    internal int Port => server.Port;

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
            var preferences = ReadPreferences(store.PathName);
            var dark = preferences.ThemeVariantMode == ThemeVariantMode.Dark;
            var logins = new WebUiLoginStore();
            logins.UpdateAccounts(config.Accounts);
            server = new WebUiServer(new WebUiServerOptions(workspace, options.Port, options.AllowLan, workers,
                WebUiPreferences.CreateSnapshot(preferences), dark ? preferences.DarkThemeName : preferences.ThemeName,
                preferences.Language, dark, EnableIpv6: options.EnableIpv6), logins);
            host = new WebUiHeadlessHost(store, logins, server, owner);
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

    internal async Task RefreshAccountsAsync()
    {
        var next = store.Read().Accounts.ToArray();
        if (next.SequenceEqual(accounts))
            return;
        await server.UpdateAccountsAsync(next);
        accounts = next;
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
        using var stopping = new CancellationTokenSource();
        var refreshing = host.RefreshAsync(stopping.Token);
        try
        {
            await host.server.WaitForShutdownAsync();
        }
        finally
        {
            await stopping.CancelAsync();
            await refreshing;
        }
        return 0;
    }

    private async Task RefreshAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                try
                {
                    await RefreshAccountsAsync();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
                {
                    Console.Error.WriteLine($"Could not reload Web UI accounts: {error.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static AppConfig ReadPreferences(string remotePath)
    {
        var path = Path.Combine(Path.GetDirectoryName(remotePath)!, "config.json");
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
        try
        {
            await server.DisposeAsync();
        }
        finally
        {
            server.PreferencesChanged -= SavePreferences;
            owner.Dispose();
        }
    }
}
