using System;
using System.IO;
using System.Threading.Tasks;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Web;
using Xunit;

namespace TSCutter.GUI.Tests.Application;

// AppDataPaths overrides are global static seams; AppDataPathsTests defines the
// "Portable paths" collection with DisableParallelization, so join it rather than
// creating a new one.
//
// These tests mirror the startup-failure path in Program.Main: a portable marker
// with an unusable data folder sets AppDataPaths.StartupError, and a --web-ui /
// --web-user invocation must be handled as a CLI mode (exit 2) instead of opening
// the Avalonia startup-error dialog.
//
// Gap: Program.Main is not invoked directly here. Calling it would re-run
// AppDataPaths.Initialize() against global state and, for non-CLI args, build an
// Avalonia app. The exact "return 2 before Avalonia" branch is therefore covered
// indirectly: we assert that the CLI arg shapes parse through WebUiCommandLine
// (as RunWebUi does) and that the startup-error/portable state is observable.
// Asserting the branch itself would require exposing it from Program.cs (or
// reflecting on a private helper that another change is actively editing), which
// is out of scope for this test file.
[Collection("Portable paths")]
public sealed class StartupErrorCliTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("tscutter-startup-error-cli-");

    public StartupErrorCliTests()
    {
        AppDataPaths.ResetForTests();
        AppDataPaths.InstallRootOverride = Path.Combine(_root.FullName, "install");
        AppDataPaths.ApplicationDataRootOverride = Path.Combine(_root.FullName, "appdata");
        AppDataPaths.LocalApplicationDataRootOverride = Path.Combine(_root.FullName, "localappdata");
        Directory.CreateDirectory(AppDataPaths.InstallRoot);
        Directory.CreateDirectory(AppDataPaths.ApplicationDataRootOverride!);
        Directory.CreateDirectory(AppDataPaths.LocalApplicationDataRootOverride!);
    }

    public void Dispose()
    {
        AppDataPaths.InstallRootOverride = null;
        AppDataPaths.ApplicationDataRootOverride = null;
        AppDataPaths.LocalApplicationDataRootOverride = null;
        AppDataPaths.ResetForTests();
        _root.Delete(recursive: true);
    }

    private void CreateMarker() =>
        File.WriteAllText(Path.Combine(AppDataPaths.InstallRoot, AppDataPaths.MarkerFileName), "");

    // A regular file where the data folder should be makes Initialize() throw when
    // it tries to create the directory. This exercises the "unusable portable data
    // folder" case without relying on Unix permissions (which are ineffective when
    // tests run as root), so it works on every platform.
    private void MakePortableDataFolderUnusable()
    {
        CreateMarker();
        File.WriteAllText(AppDataPaths.DataDirectory, "not a directory");
    }

    [Fact]
    public void UnusablePortableDataFolderSetsStartupErrorWhileStayingPortable()
    {
        MakePortableDataFolderUnusable();

        AppDataPaths.Initialize();

        Assert.False(string.IsNullOrEmpty(AppDataPaths.StartupError));
        Assert.True(AppDataPaths.IsPortable);
        // No fallback to the profile folders: paths still resolve into the data folder.
        Assert.Equal(Path.Combine(AppDataPaths.DataDirectory, "config.json"),
            AppDataPaths.GetPath(Environment.SpecialFolder.ApplicationData, "config.json"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(AppDataPaths.ApplicationDataRootOverride!));
        Assert.Empty(Directory.EnumerateFileSystemEntries(AppDataPaths.LocalApplicationDataRootOverride!));
    }

    [Fact]
    public void WebUiLaunchArgsFromFailurePathParseWithoutStartingGui()
    {
        MakePortableDataFolderUnusable();
        AppDataPaths.Initialize();
        Assert.NotNull(AppDataPaths.StartupError);

        // Same shape Main passes to WebUiCommandLine.ParseLaunch after recognizing
        // a --web-ui command-line mode. Parsing must succeed and honor the portable
        // default config instead of throwing (which would be a second exit-2 cause).
        var options = WebUiCommandLine.ParseLaunch(
            ["--web-ui", "0", _root.FullName, _root.FullName, "--accounts"]);

        Assert.Equal(0, options.Port);
        Assert.Equal(_root.FullName, options.InputDirectory);
        Assert.Equal(_root.FullName, options.OutputDirectory);
        Assert.True(options.Accounts);
        Assert.Equal(WebUiAccountStore.DefaultPath, options.ConfigPath);
        Assert.Equal(Path.Combine(AppDataPaths.DataDirectory, "remote-editing.json"), options.ConfigPath);
    }

    [Fact]
    public async Task WebUserArgsFromFailurePathAreHandledWithoutStartingGui()
    {
        MakePortableDataFolderUnusable();
        AppDataPaths.Initialize();
        Assert.NotNull(AppDataPaths.StartupError);

        // Same shape Main passes to WebUiCommandLine.RunUsersAsync for --web-user.
        // "list" only reads, so it needs no writable data folder and no Avalonia.
        using var output = new StringWriter();
        var config = Path.Combine(_root.FullName, "remote-editing.json");
        var exitCode = await WebUiCommandLine.RunUsersAsync(
            ["--web-user", "list", "--config", config], StringReader.Null, output);

        Assert.Equal(0, exitCode);
        Assert.Contains("USERNAME", output.ToString());
    }
}
