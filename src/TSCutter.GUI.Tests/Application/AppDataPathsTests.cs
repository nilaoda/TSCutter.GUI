using System;
using System.IO;
using System.Text.Json;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Utils.Application;
using Xunit;

namespace TSCutter.GUI.Tests.Application;

[CollectionDefinition("Portable paths", DisableParallelization = true)]
public sealed class PortablePathsCollection
{
}

[Collection("Portable paths")]
public sealed class AppDataPathsTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("tscutter-portable-");

    public AppDataPathsTests()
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

    private static string ProfileConfig(string root, string file) =>
        Path.Combine(root, AppDataPaths.AppDirectoryName, file);

    private void CreateMarker() =>
        File.WriteAllText(Path.Combine(AppDataPaths.InstallRoot, AppDataPaths.MarkerFileName), "");

    [Fact]
    public void WithoutMarker_UsesProfileFoldersAndLeavesDataUntouched()
    {
        Assert.False(AppDataPaths.IsPortable);
        Assert.Equal(ProfileConfig(AppDataPaths.ApplicationDataRootOverride!, "config.json"),
            AppDataPaths.GetPath(Environment.SpecialFolder.ApplicationData, "config.json"));
        Assert.Equal(ProfileConfig(AppDataPaths.LocalApplicationDataRootOverride!, "Recovery"),
            AppDataPaths.GetPath(Environment.SpecialFolder.LocalApplicationData, "Recovery"));
        Assert.NotEqual(
            AppDataPaths.GetPath(Environment.SpecialFolder.ApplicationData),
            AppDataPaths.GetPath(Environment.SpecialFolder.LocalApplicationData));
        Assert.Equal(Path.Combine(AppDataPaths.ApplicationDataRootOverride!, AppDataPaths.AppDirectoryName),
            AppDataPaths.ActiveDataDirectory);

        var dataDirectory = AppDataPaths.DataDirectory;

        // No data folder yet: startup must not create one.
        AppDataPaths.Initialize();

        Assert.False(Directory.Exists(dataDirectory));
        Assert.Null(AppDataPaths.StartupError);
        Assert.Empty(Directory.EnumerateFileSystemEntries(AppDataPaths.ApplicationDataRootOverride!));
        Assert.Empty(Directory.EnumerateFileSystemEntries(AppDataPaths.LocalApplicationDataRootOverride!));

        // A data folder that happens to exist is foreign and must not be modified.
        Directory.CreateDirectory(dataDirectory);
        var sentinel = Path.Combine(dataDirectory, "sentinel.txt");
        File.WriteAllText(sentinel, "untouched");

        AppDataPaths.Initialize();

        Assert.Equal("untouched", File.ReadAllText(sentinel));
        Assert.Equal(new[] { sentinel }, Directory.GetFiles(dataDirectory));
        Assert.Null(AppDataPaths.StartupError);
        Assert.False(AppDataPaths.IsPortable);
    }

    [Fact]
    public void WithMarker_CreatesDataFolderAndRedirectsBothProfileRoots()
    {
        Assert.Equal("TSCutter.GUI.portable", AppDataPaths.MarkerFileName);
        Assert.Equal("data", AppDataPaths.DataDirectoryName);
        CreateMarker();
        Assert.True(AppDataPaths.IsPortable);

        AppDataPaths.Initialize();

        Assert.Null(AppDataPaths.StartupError);
        Assert.True(Directory.Exists(AppDataPaths.DataDirectory));
        Assert.Equal(AppDataPaths.DataDirectory,
            AppDataPaths.GetPath(Environment.SpecialFolder.ApplicationData));
        Assert.Equal(AppDataPaths.DataDirectory,
            AppDataPaths.GetPath(Environment.SpecialFolder.LocalApplicationData));
        Assert.Equal(Path.Combine(AppDataPaths.DataDirectory, "config.json"),
            AppDataPaths.GetPath(Environment.SpecialFolder.ApplicationData, "config.json"));
        Assert.Equal(Path.Combine(AppDataPaths.DataDirectory, "Recovery"),
            AppDataPaths.GetPath(Environment.SpecialFolder.LocalApplicationData, "Recovery"));
        Assert.Equal(AppDataPaths.DataDirectory, AppDataPaths.ActiveDataDirectory);
        Assert.Empty(Directory.EnumerateFileSystemEntries(AppDataPaths.ApplicationDataRootOverride!));
        Assert.Empty(Directory.EnumerateFileSystemEntries(AppDataPaths.LocalApplicationDataRootOverride!));
    }

    [Fact]
    public void ExistingDataFolderIsPreservedWithoutProfileCopying()
    {
        var dataDirectory = AppDataPaths.DataDirectory;
        Directory.CreateDirectory(dataDirectory);
        var config = Path.Combine(dataDirectory, "config.json");
        File.WriteAllText(config, "existing settings");

        var profileConfig = ProfileConfig(AppDataPaths.ApplicationDataRootOverride!, "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(profileConfig)!);
        File.WriteAllText(profileConfig, "profile settings");
        var profileOnly = ProfileConfig(AppDataPaths.ApplicationDataRootOverride!, "profile-only.json");
        File.WriteAllText(profileOnly, "do not copy");

        CreateMarker();
        AppDataPaths.Initialize();

        Assert.Null(AppDataPaths.StartupError);
        Assert.Equal("existing settings", File.ReadAllText(config));
        Assert.Equal("profile settings", File.ReadAllText(profileConfig));
        Assert.False(File.Exists(Path.Combine(dataDirectory, "profile-only.json")));
    }

    [Fact]
    public void UnwritableDataRootSetsStartupErrorWithoutFallingBack()
    {
        if (OperatingSystem.IsWindows())
            return;

        var installRoot = AppDataPaths.InstallRoot;
        var originalMode = File.GetUnixFileMode(installRoot);
        CreateMarker();
        try
        {
            File.SetUnixFileMode(installRoot, UnixFileMode.UserRead | UnixFileMode.UserExecute);

            AppDataPaths.Initialize();

            Assert.NotNull(AppDataPaths.StartupError);
            Assert.True(AppDataPaths.IsPortable);
            // No fallback: paths still resolve into the data folder.
            Assert.Equal(Path.Combine(AppDataPaths.DataDirectory, "config.json"),
                AppDataPaths.GetPath(Environment.SpecialFolder.ApplicationData, "config.json"));
            Assert.Empty(Directory.EnumerateFileSystemEntries(AppDataPaths.ApplicationDataRootOverride!));
            Assert.Empty(Directory.EnumerateFileSystemEntries(AppDataPaths.LocalApplicationDataRootOverride!));
        }
        finally
        {
            File.SetUnixFileMode(installRoot, originalMode);
        }
    }

    [Fact]
    public void SymlinkedDataFolderIsRefusedAndExternalTargetIsUntouched()
    {
        if (OperatingSystem.IsWindows())
            return;

        var external = Path.Combine(_root.FullName, "external-data");
        Directory.CreateDirectory(external);
        var externalFile = Path.Combine(external, "keep.txt");
        File.WriteAllText(externalFile, "keep");
        var externalDirMode = File.GetUnixFileMode(external);
        var externalFileMode = File.GetUnixFileMode(externalFile);

        var dataDirectory = AppDataPaths.DataDirectory;
        Directory.CreateSymbolicLink(dataDirectory, external);
        CreateMarker();

        try
        {
            AppDataPaths.Initialize();

            Assert.NotNull(AppDataPaths.StartupError);
            Assert.True(AppDataPaths.IsPortable);
            Assert.Equal(new[] { externalFile }, Directory.GetFileSystemEntries(external));
            Assert.Equal("keep", File.ReadAllText(externalFile));
            Assert.Equal(externalDirMode, File.GetUnixFileMode(external));
            Assert.Equal(externalFileMode, File.GetUnixFileMode(externalFile));
        }
        finally
        {
            if (Directory.Exists(dataDirectory))
                Directory.Delete(dataDirectory);
        }
    }

    [Fact]
    public void UseDataDirectoryRedirectsPathsAndResetForTestsClearsIt()
    {
        var installRoot = AppDataPaths.InstallRoot;
        var appDataRoot = AppDataPaths.ApplicationDataRootOverride!;
        var localAppDataRoot = AppDataPaths.LocalApplicationDataRootOverride!;
        var helperData = Path.Combine(_root.FullName, "helper-data");
        var previousLockPath = UpdateService.UpdateLockFilePathOverride;
        UpdateService.UpdateLockFilePathOverride = null;
        try
        {
            AppDataPaths.UseDataDirectory(helperData);

            Assert.Equal(Path.Combine(helperData, "config.json"),
                AppDataPaths.GetPath(Environment.SpecialFolder.ApplicationData, "config.json"));
            Assert.Equal(Path.Combine(helperData, "Recovery"),
                AppDataPaths.GetPath(Environment.SpecialFolder.LocalApplicationData, "Recovery"));
            Assert.Equal(helperData, AppDataPaths.ActiveDataDirectory);
            Assert.Equal(Path.Combine(helperData, "update.lock"), UpdateService.UpdateLockFilePath);

            AppDataPaths.ResetForTests();

            Assert.Null(AppDataPaths.DataDirectoryOverride);
            Assert.Null(AppDataPaths.StartupError);
            // Reset clears every seam, so restore the roots to check normal resolution again.
            AppDataPaths.InstallRootOverride = installRoot;
            AppDataPaths.ApplicationDataRootOverride = appDataRoot;
            AppDataPaths.LocalApplicationDataRootOverride = localAppDataRoot;
            Assert.Equal(ProfileConfig(appDataRoot, "config.json"),
                AppDataPaths.GetPath(Environment.SpecialFolder.ApplicationData, "config.json"));
            Assert.Equal(Path.Combine(appDataRoot, AppDataPaths.AppDirectoryName),
                AppDataPaths.ActiveDataDirectory);
            Assert.Equal(Path.Combine(localAppDataRoot, AppDataPaths.AppDirectoryName, "update.lock"),
                UpdateService.UpdateLockFilePath);
        }
        finally
        {
            UpdateService.UpdateLockFilePathOverride = previousLockPath;
        }
    }

    [Fact]
    public void UpdateLockAndResultPathsFollowPortableMode()
    {
        CreateMarker();
        var previousLockPath = UpdateService.UpdateLockFilePathOverride;
        UpdateService.UpdateLockFilePathOverride = null;
        try
        {
            Assert.Equal(Path.Combine(AppDataPaths.DataDirectory, "update.lock"),
                AppDataPaths.GetPath(Environment.SpecialFolder.LocalApplicationData, "update.lock"));
            Assert.Equal(Path.Combine(AppDataPaths.DataDirectory, "update.lock"),
                UpdateService.UpdateLockFilePath);

            UpdateService.WriteHelperResult(success: true, "");

            var resultFile = Path.Combine(AppDataPaths.DataDirectory, "UpdateResult.txt");
            Assert.Equal(resultFile, AppDataPaths.GetPath(
                Environment.SpecialFolder.LocalApplicationData, "UpdateResult.txt"));
            Assert.True(File.Exists(resultFile));
            Assert.True(UpdateService.ReadHelperResult()?.Success);

            UpdateService.ClearHelperResult();
            Assert.False(File.Exists(resultFile));
        }
        finally
        {
            UpdateService.UpdateLockFilePathOverride = previousLockPath;
        }
    }

    [Fact]
    public void StagingRecordFilePathFollowsPortableDataRoot()
    {
        CreateMarker();
        var previousRecordPath = UpdateService.StagingRecordFilePath;
        try
        {
            // Re-applying the default while portable must resolve into the install's
            // data folder, never the overridden profile LocalApplicationData path.
            UpdateService.StagingRecordFilePath =
                AppDataPaths.GetPath(Environment.SpecialFolder.LocalApplicationData, "update-staging.txt");

            Assert.Equal(
                Path.Combine(AppDataPaths.InstallRoot, AppDataPaths.DataDirectoryName, "update-staging.txt"),
                UpdateService.StagingRecordFilePath);
            Assert.NotEqual(
                Path.Combine(AppDataPaths.LocalApplicationDataRootOverride!, AppDataPaths.AppDirectoryName,
                    "update-staging.txt"),
                UpdateService.StagingRecordFilePath);
        }
        finally
        {
            UpdateService.StagingRecordFilePath = previousRecordPath;
        }
    }

    [Fact]
    public void LoadInPortableModeKeepsMissingPaths()
    {
        CreateMarker();
        Assert.True(AppDataPaths.IsPortable);

        var configPath = Path.Combine(_root.FullName, "config.json");
        var missingImport = Path.Combine(_root.FullName, "missing-import");
        var missingExport = Path.Combine(_root.FullName, "missing-export");
        var missingRecent = Path.Combine(_root.FullName, "missing.ts");
        var saved = new AppConfig
        {
            Language = "en-US",
            AutoDetectLanguage = false,
            ThemeName = "",
            DarkThemeName = "",
            LastImportFolder = missingImport,
            LastExportFolder = missingExport,
            RecentItems = [new RecentItem { Kind = RecentItemKind.Video, Path = missingRecent }]
        };
        File.WriteAllText(configPath, JsonSerializer.Serialize(saved, AppJsonContext.Default.AppConfig));

        var service = new ConfigurationService(new TestLocalization(), configPath);

        service.Load();

        Assert.Equal(missingImport, service.CurrentConfig.LastImportFolder);
        Assert.Equal(missingExport, service.CurrentConfig.LastExportFolder);
        var recent = Assert.Single(service.CurrentConfig.RecentItems);
        Assert.Equal(missingRecent, recent.Path);
    }

    [Fact]
    public void PortableStorageErrorFormatStringInsertsStartupError()
    {
        const string key = "String.Update.PortableStorageError";
        const string format = "Portable storage is unavailable: {0}. The application will close.";
        // The generated LocalizationManager property is backed by the en-US.axaml resource;
        // a stub service keeps this test headless while still exercising that property.
        var strings = new LocalizationManager(new TestLocalization(new Dictionary<string, string> { [key] = format }));

        Assert.Equal(format, strings.String_Update_PortableStorageError);
        // StartupError is a raw reason; the localized format string supplies the
        // "unavailable" prefix once, so formatting must not duplicate either part.
        const string error = "Access denied";
        var message = string.Format(strings.String_Update_PortableStorageError, error);

        Assert.Equal(1, message.Split(error).Length - 1);
        Assert.Equal(1, message.Split("unavailable").Length - 1);
        Assert.DoesNotContain("{0}", message);
    }

    private sealed class TestLocalization(IReadOnlyDictionary<string, string>? strings = null) : ILocalizationService
    {
        public List<SupportedLang> SupportedLanguages { get; } = [];
        public string CurrentLanguageCode => "en-US";
        public void SwitchLanguage(string code) { }
        public string GetString(string key) => strings?.GetValueOrDefault(key) ?? key;
        public event Action? LanguageChanged { add { } remove { } }
    }
}
