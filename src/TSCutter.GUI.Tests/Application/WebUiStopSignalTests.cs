using System.Diagnostics;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using TSCutter.GUI.Utils.Files;
using TSCutter.GUI.Web;
using Xunit;

namespace TSCutter.GUI.Tests.Application;

/// <summary>
/// 在 Linux 和 macOS 的终端或服务管理器中运行网页端：按 Ctrl+C 或收到停止信号时整个程序退出，
/// 用户目录中还没有设置文件夹时也把账号存放在用户目录。
/// </summary>
public sealed class WebUiStopSignalTests : IDisposable
{
    private static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(10);
    private readonly DirectoryInfo _root = new(MediaFileUtil.CanonicalDirectory(
        Directory.CreateTempSubdirectory("tscutter-web-stop-").FullName));

    public void Dispose() => _root.Delete(recursive: true);

    [UnixTheory]
    [InlineData("TERM", false)]
    [InlineData("INT", false)]
    [InlineData("TERM", true)]
    public async Task StopSignalEndsTheEditor(string signal, bool connected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var key = Convert.ToHexString(Guid.NewGuid().ToByteArray()) + Convert.ToHexString(Guid.NewGuid().ToByteArray());
        using var process = Start(["--web-ui", "0", Folder("input"), Folder("output")], ("TSCUTTER_WEB_ACCESS_KEY", key));
        try
        {
            var address = await ReadAddressAsync(process, timeout.Token);
            using var socket = new ClientWebSocket();
            if (connected)
            {
                socket.Options.SetRequestHeader("Origin", address.GetLeftPart(UriPartial.Authority));
                await socket.ConnectAsync(new UriBuilder(address) { Scheme = "ws", Path = "/connect", Fragment = "" }.Uri, timeout.Token);
                await socket.SendAsync(Encoding.UTF8.GetBytes(key), WebSocketMessageType.Text, true, timeout.Token);
                Assert.NotEqual(WebSocketMessageType.Close, (await socket.ReceiveAsync(new byte[1024], timeout.Token)).MessageType);
            }
            Kill(process.Id, signal);
            await process.WaitForExitAsync(timeout.Token).WaitAsync(StopLimit);
            Assert.Equal(0, process.ExitCode);
        }
        finally { Stop(process); }
    }

    [UnixTheory]
    [InlineData("TERM")]
    [InlineData("INT")]
    public async Task StopSignalEndsTheAccountServiceKeptInTheUserFolder(string signal)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        // macOS 上 .NET 不按 HOME 查找应用数据目录，显式把账号文件放在临时用户目录里。
        string[] config = OperatingSystem.IsMacOS()
            ? ["--config", Path.Combine(Folder("home"), "TSCutter.GUI", "remote-editing.json")]
            : [];
        using (var add = Start(["--web-user", "add", "tester", "--password-stdin", .. config]))
        {
            await add.StandardInput.WriteLineAsync(Guid.NewGuid().ToString("N"));
            add.StandardInput.Close();
            await add.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, add.ExitCode);
        }
        Assert.Empty(Directory.EnumerateFileSystemEntries(Folder("current")));
        Assert.Single(Directory.GetFiles(Folder("home"), "remote-editing.json", SearchOption.AllDirectories));

        using var service = Start(["--web-ui", "0", Folder("input"), Folder("output"), "--accounts", .. config]);
        try
        {
            await ReadAddressAsync(service, timeout.Token);
            Kill(service.Id, signal);
            await service.WaitForExitAsync(timeout.Token).WaitAsync(StopLimit);
            Assert.Equal(0, service.ExitCode);
        }
        finally { Stop(service); }
    }

    /// <summary>桌面端开着远程剪辑时，停止信号仍按默认方式结束程序，不被远程剪辑接管。</summary>
    [UnixFact]
    public async Task DesktopServiceLeavesStopSignalsToTheApplication()
    {
        await using var server = new WebUiServer(new WebUiServerOptions(new MediaWorkspace(Folder("input"), Folder("output")), 0, false, 1,
            null, null, null, false), new WebUiLoginStore());
        var received = new TaskCompletionSource<bool>();
        using (PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
               {
                   // 后登记的先执行；远程剪辑接管信号后，这里已经是 true。
                   received.SetResult(context.Cancel);
                   context.Cancel = true;
               }))
        {
            await server.StartAsync();
            Kill(Environment.ProcessId, "TERM");
            Assert.False(await received.Task.WaitAsync(StopLimit));
        }
    }

    private string Folder(string name) => _root.CreateSubdirectory(name).FullName;

    private Process Start(string[] arguments, params (string Name, string Value)[] variables)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "TSCutterGUI"), arguments)
        {
            WorkingDirectory = Folder("current"), InheritedHandles = [],
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment["HOME"] = Folder("home");
        start.Environment.Remove("XDG_CONFIG_HOME");
        start.Environment.Remove("XDG_DATA_HOME");
        foreach (var (name, value) in variables)
            start.Environment[name] = value;
        return Process.Start(start)!;
    }

    private static async Task<Uri> ReadAddressAsync(Process process, CancellationToken token)
    {
        const string prefix = "Web UI: ";
        while (await process.StandardOutput.ReadLineAsync(token) is { } line)
            if (line.StartsWith(prefix, StringComparison.Ordinal))
            {
                _ = process.StandardOutput.ReadToEndAsync(token);
                _ = process.StandardError.ReadToEndAsync(token);
                return new Uri(line[prefix.Length..]);
            }
        throw new InvalidOperationException(await process.StandardError.ReadToEndAsync(token));
    }

    private static void Kill(int processId, string signal)
    {
        using var kill = Process.Start("kill", [$"-{signal}", processId.ToString()]);
        kill.WaitForExit();
        Assert.Equal(0, kill.ExitCode);
    }

    private static void Stop(Process process)
    {
        if (!process.HasExited)
            process.Kill(entireProcessTree: true);
        process.WaitForExit();
    }
}

public sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute() => Skip = UnixSignals.SkipReason;
}

public sealed class UnixTheoryAttribute : TheoryAttribute
{
    public UnixTheoryAttribute() => Skip = UnixSignals.SkipReason;
}

internal static class UnixSignals
{
    public static string? SkipReason => OperatingSystem.IsWindows() ? "需要 Linux 或 macOS 的停止信号。" : null;
}
