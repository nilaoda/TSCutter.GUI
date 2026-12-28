using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Web;
using Xunit;

namespace TSCutter.GUI.Tests.Application;

// AppDataPaths overrides are global static seams. AppDataPathsTests defines this
// collection with DisableParallelization, so reuse it instead of defining a new one.
[Collection("Portable paths")]
public sealed class WebUiPortableDataTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("tscutter-webui-portable-");

    public WebUiPortableDataTests()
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

    [Fact]
    public void DefaultAccountPathFollowsPortableMarkerInsteadOfProfile()
    {
        var installRoot = AppDataPaths.InstallRoot;
        var portablePath = Path.Combine(installRoot, AppDataPaths.DataDirectoryName, "remote-editing.json");
        var profilePath = Path.Combine(AppDataPaths.ApplicationDataRootOverride!, AppDataPaths.AppDirectoryName,
            "remote-editing.json");

        Assert.NotEqual(portablePath, WebUiAccountStore.DefaultPath);

        File.WriteAllText(Path.Combine(installRoot, AppDataPaths.MarkerFileName), "");

        Assert.True(AppDataPaths.IsPortable);
        Assert.Equal(portablePath, WebUiAccountStore.DefaultPath);
        Assert.NotEqual(profilePath, WebUiAccountStore.DefaultPath);

        var options = WebUiCommandLine.ParseLaunch(["--web-ui", "0", _root.FullName, _root.FullName, "--accounts"]);
        Assert.Equal(portablePath, options.ConfigPath);
    }

    [Fact]
    public void HeadlessHostDefaultConfigPathFollowsPortableDataFolder()
    {
        var installRoot = AppDataPaths.InstallRoot;
        File.WriteAllText(Path.Combine(installRoot, AppDataPaths.MarkerFileName), "");
        var dataDirectory = Path.Combine(installRoot, AppDataPaths.DataDirectoryName);
        Directory.CreateDirectory(dataDirectory);
        var profileDirectory = Path.Combine(AppDataPaths.ApplicationDataRootOverride!, AppDataPaths.AppDirectoryName);
        Directory.CreateDirectory(profileDirectory);

        File.WriteAllText(Path.Combine(dataDirectory, "config.json"),
            JsonSerializer.Serialize(new AppConfig { Language = "portable-language" }, AppJsonContext.Default.AppConfig));
        File.WriteAllText(Path.Combine(profileDirectory, "config.json"),
            JsonSerializer.Serialize(new AppConfig { Language = "profile-language" }, AppJsonContext.Default.AppConfig));

        Assert.Equal(Path.Combine(dataDirectory, "config.json"),
            Path.Combine(Path.GetDirectoryName(WebUiAccountStore.DefaultPath)!, "config.json"));

        var options = WebUiCommandLine.ParseLaunch(["--web-ui", "0", _root.FullName, _root.FullName, "--accounts"]);
        var method = typeof(WebUiHeadlessHost).GetMethod("ReadPreferences",
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(method);
        // Tolerate the older single-path signature as well as the current
        // (options, store) one, but always exercise the default (no --config) path.
        object?[] arguments = method!.GetParameters().Length switch
        {
            0 => [],
            2 => [options, new WebUiAccountStore(options.ConfigPath)],
            _ => [WebUiAccountStore.DefaultPath]
        };
        var preferences = Assert.IsType<AppConfig>(method.Invoke(null, arguments));
        Assert.Equal("portable-language", preferences.Language);
    }
}
