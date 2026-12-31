using System.Diagnostics;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Utils.Files;
using Xunit;

namespace TSCutter.GUI.Tests.Application;

/// <summary>启动时把误写进启动文件夹的设置移到用户目录：不覆盖已有文件，不使用别人能修改的文件，也不影响正在运行的服务。</summary>
public sealed class MisplacedSettingsTests : IDisposable
{
    private readonly DirectoryInfo _root = new(MediaFileUtil.CanonicalDirectory(
        Directory.CreateTempSubdirectory("tscutter-misplaced-").FullName));
    private readonly StringWriter _log = new();

    private string Source => Path.Combine(_root.FullName, "current", "TSCutter.GUI");
    private string Target => Path.Combine(_root.FullName, "home", ".config", "TSCutter.GUI");

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void SettingsMoveToTheUserFolder()
    {
        string[] names = ["remote-editing.json", "config.json", "saved-frames.json"];
        foreach (var name in names)
            Write(Source, name, name);
        Write(Source, "remote-editing.json.lock", "");
        Write(Source, "remote-editing.json.host.lock", "");

        Move();
        Assert.Equal(names.Order(), Directory.GetFiles(Target).Select(Path.GetFileName).Order());
        Assert.All(names, name => Assert.Equal(name, File.ReadAllText(Path.Combine(Target, name))));
        Assert.All(names, name => Assert.Contains(Path.Combine(Target, name), _log.ToString()));
        Assert.False(Directory.Exists(Source));

        // 之后再启动时没有要处理的内容。
        _log.GetStringBuilder().Clear();
        Move();
        Assert.Empty(_log.ToString());
    }

    [Fact]
    public void ExistingAndUnrelatedFilesAreKept()
    {
        Write(Target, "config.json", "current");
        Write(Source, "config.json", "old");
        Write(Source, "remote-editing.json", "accounts");
        Write(Source, "notes.txt", "notes");

        Move();
        Assert.Equal("current", File.ReadAllText(Path.Combine(Target, "config.json")));
        Assert.Equal("accounts", File.ReadAllText(Path.Combine(Target, "remote-editing.json")));
        Assert.Equal(["config.json", "notes.txt"], Directory.GetFiles(Source).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void AccountsOfARunningServiceStayInPlace()
    {
        Write(Source, "remote-editing.json", "accounts");
        Write(Source, "remote-editing.json.host.lock", "");
        using (new FileStream(Path.Combine(Source, "remote-editing.json.host.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Contains("running service", Assert.Throws<IOException>(Move).Message);
        Assert.True(File.Exists(Path.Combine(Source, "remote-editing.json")));
        Assert.False(Directory.Exists(Target));

        Move();
        Assert.True(File.Exists(Path.Combine(Target, "remote-editing.json")));
    }

    [UnixTheory]
    [InlineData("remote-editing.json", "660", false)]
    [InlineData("remote-editing.json", "602", false)]
    [InlineData("remote-editing.json", "link", false)]
    [InlineData("remote-editing.json", "pipe", false)]
    [InlineData("remote-editing.json", "644", true)]
    [InlineData("config.json", "664", true)]
    [InlineData("config.json", "666", false)]
    public void FilesOthersCanChangeAreIgnored(string name, string kind, bool moved)
    {
        var path = Path.Combine(Source, name);
        Write(Source, name, "settings");
        if (kind is "link")
        {
            File.Move(path, path + ".real");
            File.CreateSymbolicLink(path, path + ".real");
        }
        else if (kind is "pipe")
        {
            File.Delete(path);
            Run("mkfifo", path);
        }
        else
            Run("chmod", kind, path);

        Move();
        Assert.Equal(moved, File.Exists(Path.Combine(Target, name)));
        Assert.Contains(moved ? "Moved settings" : "Ignored", _log.ToString());
        if (moved && !OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(Target, name)));
    }

    /// <summary>从旧位置执行账号命令时搬移一次，之后从别的位置也能找到账号；明确指定配置文件时不搬移。</summary>
    [LinuxFact]
    public async Task AccountCommandsFindAccountsLeftInTheStartFolder()
    {
        string[] file = ["--config", Path.Combine("TSCutter.GUI", "remote-editing.json")];
        await RunUsersAsync("current", ["add", "tester", "--password-stdin", .. file], Guid.NewGuid().ToString("N"));
        Assert.Contains("tester", (await RunUsersAsync("current", ["list", .. file])).Output);
        Assert.False(Directory.Exists(Target));

        var first = await RunUsersAsync("current", ["list"]);
        Assert.Contains("tester", first.Output);
        Assert.Contains("Moved settings", first.Error);
        var second = await RunUsersAsync("elsewhere", ["list"]);
        Assert.Contains("tester", second.Output);
        Assert.Empty(second.Error);
        Assert.False(Directory.Exists(Source));
    }

    private void Move() => MisplacedSettings.Move(Source, Target, _log);

    private static void Write(string folder, string name, string text)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, name), text);
    }

    private static void Run(string command, params string[] arguments)
    {
        using var process = Process.Start(command, arguments);
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    private async Task<(string Output, string Error)> RunUsersAsync(string folder, string[] arguments, string input = "")
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "TSCutterGUI"), ["--web-user", .. arguments])
        {
            WorkingDirectory = _root.CreateSubdirectory(folder).FullName, InheritedHandles = [],
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment["HOME"] = _root.CreateSubdirectory("home").FullName;
        start.Environment.Remove("XDG_CONFIG_HOME");
        using var process = Process.Start(start)!;
        await process.StandardInput.WriteLineAsync(input);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(process.ExitCode == 0, await error);
        return (await output, await error);
    }
}

public sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute() => Skip = OperatingSystem.IsLinux() ? null : "只有 Linux 的应用数据文件夹可能还不存在。";
}
