using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Utils.Application;
using Xunit;

namespace TSCutter.GUI.Tests.Application;

public class UpdateServiceTests : IDisposable
{
    private const string PackageName = "TSCutter.GUI_Beta_9.9.9_win-x64.zip";

    private readonly DirectoryInfo _recordRoot = Directory.CreateTempSubdirectory("tscutter-staging-record-");
    private readonly string _previousRecordPath = UpdateService.StagingRecordFilePath;

    public UpdateServiceTests()
    {
        UpdateService.StagingRecordFilePath = Path.Combine(_recordRoot.FullName, "update-staging.txt");
    }

    public void Dispose()
    {
        UpdateService.StagingRecordFilePath = _previousRecordPath;
        _recordRoot.Delete(recursive: true);
    }

    [Fact]
    public async Task PrepareAsync_RecordsStagingFolder()
    {
        var zip = CreateZip(new Dictionary<string, string> { ["TSCutterGUI.exe"] = "new" });
        var (root, installRoot) = CreateTempInstall();
        try
        {
            var staged = await CreateService(zip, installRoot)
                .PrepareAsync(CreateInfo(Convert.ToHexString(SHA256.HashData(zip)), zip.Length));

            Assert.Equal([staged.PackageDirectory], File.ReadAllLines(UpdateService.StagingRecordFilePath));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task PrepareAsync_FailureRemovesStagingFolderAndRecord()
    {
        var zip = CreateZip(new Dictionary<string, string> { ["TSCutterGUI.exe"] = "new" });
        var (root, installRoot) = CreateTempInstall();
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => CreateService(zip, installRoot)
                .PrepareAsync(CreateInfo(new string('0', 64), zip.Length)));

            Assert.Empty(Directory.EnumerateDirectories(root.FullName, ".TSCutter.GUI.update-*", SearchOption.AllDirectories));
            Assert.False(File.Exists(UpdateService.StagingRecordFilePath));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void RemoveStaleStagingFolders_MacBundleChecksOnlyRecordedFolders()
    {
        var root = Directory.CreateTempSubdirectory("tscutter-cleanup-");
        try
        {
            var bundle = Directory.CreateDirectory(Path.Combine(root.FullName, "TSCutter.GUI.app")).FullName;
            var stale = CreateStagingFolder(root.FullName, "stale", DateTime.UtcNow.AddDays(-2));
            var recent = CreateStagingFolder(root.FullName, "recent", DateTime.UtcNow);
            var unrecorded = CreateStagingFolder(root.FullName, "unrecorded", DateTime.UtcNow.AddDays(-2));
            var missing = Path.Combine(root.FullName, ".TSCutter.GUI.update-missing");
            var unrelated = Directory.CreateDirectory(Path.Combine(root.FullName, "unrelated")).FullName;
            Directory.SetCreationTimeUtc(unrelated, DateTime.UtcNow.AddDays(-2));
            File.WriteAllLines(UpdateService.StagingRecordFilePath, [stale, recent, missing, unrelated]);

            UpdateService.RemoveStaleStagingFolders(bundle, StagedUpdateLayout.MacAppBundle, DateTime.UtcNow.AddDays(-1));

            Assert.False(Directory.Exists(stale));
            Assert.True(Directory.Exists(recent));
            Assert.True(Directory.Exists(unrecorded));
            Assert.True(Directory.Exists(unrelated));
            Assert.True(Directory.Exists(bundle));
            Assert.Equal([recent], File.ReadAllLines(UpdateService.StagingRecordFilePath));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void RemoveStaleStagingFolders_InstallFolderLayoutListsInstallFolder()
    {
        var root = Directory.CreateTempSubdirectory("tscutter-cleanup-");
        try
        {
            var installRoot = Directory.CreateDirectory(Path.Combine(root.FullName, "install")).FullName;
            var stale = CreateStagingFolder(installRoot, "stale", DateTime.UtcNow.AddDays(-2));
            var recent = CreateStagingFolder(installRoot, "recent", DateTime.UtcNow);
            var besideInstall = CreateStagingFolder(root.FullName, "beside", DateTime.UtcNow.AddDays(-2));

            UpdateService.RemoveStaleStagingFolders(installRoot, StagedUpdateLayout.LinuxFolder, DateTime.UtcNow.AddDays(-1));

            Assert.False(Directory.Exists(stale));
            Assert.True(Directory.Exists(recent));
            Assert.True(Directory.Exists(besideInstall));
            Assert.False(File.Exists(UpdateService.StagingRecordFilePath));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static string CreateStagingFolder(string parent, string name, DateTime createdUtc)
    {
        var path = Directory.CreateDirectory(Path.Combine(parent, ".TSCutter.GUI.update-" + name)).FullName;
        Directory.SetCreationTimeUtc(path, createdUtc);
        return path;
    }

    [Theory]
    [InlineData(StagedUpdateLayout.WindowsExe, "TSCutterGUI.exe")]
    [InlineData(StagedUpdateLayout.LinuxFolder, "TSCutterGUI")]
    public async Task PrepareAsync_VerifiesChecksumAndExtractsPayload(StagedUpdateLayout layout, string packageExecutable)
    {
        var zip = CreateZip(new Dictionary<string, string>
        {
            [packageExecutable] = "new executable",
            ["THIRD_PARTY_NOTICES.txt"] = "notices"
        });
        var (root, installRoot) = CreateTempInstall();
        try
        {
            var service = CreateService(zip, installRoot);
            var info = CreateInfo(Convert.ToHexString(SHA256.HashData(zip)), zip.Length);

            var staged = await service.PrepareAsync(info);
            Assert.Equal(installRoot, staged.InstallRoot);
            Assert.Equal(layout, staged.Layout);
            Assert.Equal(layout == StagedUpdateLayout.LinuxFolder ? Path.GetFileName(Environment.ProcessPath) : packageExecutable,
                staged.ExecutableName);
            Assert.Equal("new executable", File.ReadAllText(Path.Combine(staged.PayloadDirectory, packageExecutable)));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task PrepareAsync_StagesOnSameFilesystemAsInstallRoot()
    {
        var zip = CreateZip(new Dictionary<string, string> { ["TSCutterGUI.exe"] = "new" });
        var (root, installRoot) = CreateTempInstall();
        try
        {
            var service = CreateService(zip, installRoot);
            var info = CreateInfo(Convert.ToHexString(SHA256.HashData(zip)), zip.Length);

            var staged = await service.PrepareAsync(info);
            // Windows/Linux replace files inside the install folder; macOS swaps
            // the whole bundle and therefore stages beside it.
            var expectedParent = OperatingSystem.IsMacOS()
                ? Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(staged.InstallRoot))
                : staged.InstallRoot;
            Assert.Equal(expectedParent, Path.GetDirectoryName(staged.PackageDirectory),
                StringComparer.OrdinalIgnoreCase);
            Assert.StartsWith(".TSCutter.GUI.update-", Path.GetFileName(staged.PackageDirectory));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task PrepareAsync_RejectsWrongChecksum()
    {
        var zip = CreateZip(new Dictionary<string, string> { ["TSCutterGUI.exe"] = "new" });
        var (root, installRoot) = CreateTempInstall();
        try
        {
            var service = CreateService(zip, installRoot);
            var info = CreateInfo("0000000000000000000000000000000000000000000000000000000000000000", zip.Length);

            await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareAsync(info));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task PrepareAsync_RejectsZipSlip()
    {
        var zip = CreateZip(new Dictionary<string, string>
        {
            ["TSCutterGUI.exe"] = "new",
            ["../escaped.txt"] = "bad"
        });
        var (root, installRoot) = CreateTempInstall();
        try
        {
            var service = CreateService(zip, installRoot);
            var info = CreateInfo(Convert.ToHexString(SHA256.HashData(zip)), zip.Length);

            await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareAsync(info));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void DetectLayout_RecognizesMacBundle()
    {
        var root = Path.Combine(Path.GetTempPath(), "tscutter-layout-" + Guid.NewGuid().ToString("N"));
        var executable = Path.Combine(root, "TSCutter.GUI.app", "Contents", "MacOS");
        Directory.CreateDirectory(executable);
        File.WriteAllText(Path.Combine(executable, "TSCutterGUI"), "binary");
        try
        {
            Assert.Equal(StagedUpdateLayout.MacAppBundle, UpdateService.DetectLayout(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PrepareAsync_HonorsCancellation()
    {
        var zip = CreateZip(new Dictionary<string, string> { ["TSCutterGUI.exe"] = "new" });
        var (root, installRoot) = CreateTempInstall();
        try
        {
            var service = CreateService(zip, installRoot);
            var info = CreateInfo(Convert.ToHexString(SHA256.HashData(zip)), zip.Length);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => service.PrepareAsync(info, token: cancellation.Token));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void SwapDirectories_ReplacesWholeTree()
    {
        var root = Directory.CreateTempSubdirectory("tscutter-swap-");
        try
        {
            var source = Path.Combine(root.FullName, "source");
            var target = Path.Combine(root.FullName, "target");
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(source, "new.txt"), "new");
            File.WriteAllText(Path.Combine(target, "removed.txt"), "old");

            UpdateService.SwapDirectories(source, target, Path.Combine(root.FullName, "backup"));

            Assert.True(File.Exists(Path.Combine(target, "new.txt")));
            Assert.False(File.Exists(Path.Combine(target, "removed.txt")));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void SwapDirectories_RestoresOriginalWhenPostSwapStepFails()
    {
        var root = Directory.CreateTempSubdirectory("tscutter-rollback-");
        try
        {
            var source = Path.Combine(root.FullName, "source");
            var target = Path.Combine(root.FullName, "target");
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(source, "a.txt"), "new");
            File.WriteAllText(Path.Combine(target, "a.txt"), "old");

            Assert.Throws<InvalidOperationException>(() => UpdateService.SwapDirectories(
                source, target, Path.Combine(root.FullName, "backup"),
                () => throw new InvalidOperationException("simulated failure")));

            Assert.Equal("old", File.ReadAllText(Path.Combine(target, "a.txt")));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void SwapDirectories_CreatesMissingBackupParent()
    {
        var root = Directory.CreateTempSubdirectory("tscutter-backup-parent-");
        try
        {
            var source = Path.Combine(root.FullName, "source");
            var target = Path.Combine(root.FullName, "target");
            var backup = Path.Combine(root.FullName, "rollback", "install");
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(source, "a.txt"), "new");
            File.WriteAllText(Path.Combine(target, "old.txt"), "old");

            UpdateService.SwapDirectories(source, target, backup);

            Assert.True(Directory.Exists(backup));
            Assert.Equal("new", File.ReadAllText(Path.Combine(target, "a.txt")));
            Assert.Equal("old", File.ReadAllText(Path.Combine(backup, "old.txt")));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("TSCutterGUI", true)]
    [InlineData("剪辑 工具", true)]
    [InlineData("TSCutterGUI", false)]
    public void ApplyUnixUpdate_ReplacesOnlyPackageFilesAndCleansUpDefaultBackup(string executableName, bool hasNotices)
    {
        var root = Directory.CreateTempSubdirectory("tscutter-linux-apply-");
        try
        {
            var install = Path.Combine(root.FullName, "install");
            var package = Path.Combine(root.FullName, ".TSCutter.GUI.update-1");
            var payload = Path.Combine(package, "payload");
            Directory.CreateDirectory(Path.Combine(install, "notes"));
            Directory.CreateDirectory(payload);
            File.WriteAllText(Path.Combine(install, executableName), "old exe");
            if (executableName != "TSCutterGUI")
                File.WriteAllText(Path.Combine(install, "TSCutterGUI"), "unrelated file");
            var notices = Path.Combine(install, "THIRD_PARTY_NOTICES.txt");
            if (hasNotices)
                File.WriteAllText(notices, "old notices");
            File.WriteAllText(Path.Combine(install, "other-tool"), "keep me");
            File.WriteAllText(Path.Combine(install, "notes", "todo.txt"), "keep me too");
            File.WriteAllText(Path.Combine(payload, "TSCutterGUI"), "new exe");
            File.WriteAllText(Path.Combine(payload, "THIRD_PARTY_NOTICES.txt"), "new notices");

            var staged = CreateStagedUpdate(package, payload, install, StagedUpdateLayout.LinuxFolder, executableName);
            UpdateService.ApplyUnixUpdate(staged, [], relaunch: false);

            Assert.Equal("new exe", File.ReadAllText(Path.Combine(install, executableName)));
            if (executableName != "TSCutterGUI")
                Assert.Equal("unrelated file", File.ReadAllText(Path.Combine(install, "TSCutterGUI")));
            if (hasNotices)
                Assert.Equal("new notices", File.ReadAllText(notices));
            else
                Assert.False(File.Exists(notices));
            Assert.Equal("keep me", File.ReadAllText(Path.Combine(install, "other-tool")));
            Assert.Equal("keep me too", File.ReadAllText(Path.Combine(install, "notes", "todo.txt")));
            Assert.False(Directory.Exists(Path.Combine(package, "rollback")));
            Assert.Empty(Directory.EnumerateFiles(install, "*.new.*", SearchOption.AllDirectories));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void ApplyUnixUpdate_RestoresOriginalsWhenAFileCannotBeReplaced()
    {
        var root = Directory.CreateTempSubdirectory("tscutter-linux-rollback-");
        try
        {
            var install = Path.Combine(root.FullName, "install");
            var package = Path.Combine(root.FullName, ".TSCutter.GUI.update-1");
            var payload = Path.Combine(package, "payload");
            Directory.CreateDirectory(install);
            Directory.CreateDirectory(Path.Combine(install, "collision"));
            Directory.CreateDirectory(payload);
            File.WriteAllText(Path.Combine(install, "剪辑 工具"), "old exe");
            File.WriteAllText(Path.Combine(install, "THIRD_PARTY_NOTICES.txt"), "old notices");
            File.WriteAllText(Path.Combine(payload, "TSCutterGUI"), "new exe");
            File.WriteAllText(Path.Combine(payload, "THIRD_PARTY_NOTICES.txt"), "new notices");
            File.WriteAllText(Path.Combine(payload, "AAA-added.txt"), "new file");
            // A directory at the target path makes the final rename fail last.
            File.WriteAllText(Path.Combine(payload, "collision"), "new file");

            var staged = CreateStagedUpdate(package, payload, install, StagedUpdateLayout.LinuxFolder, "剪辑 工具");
            Assert.ThrowsAny<Exception>(() => UpdateService.ApplyUnixUpdate(staged, [], relaunch: false));

            Assert.Equal("old exe", File.ReadAllText(Path.Combine(install, "剪辑 工具")));
            Assert.False(File.Exists(Path.Combine(install, "TSCutterGUI")));
            Assert.Equal("old notices", File.ReadAllText(Path.Combine(install, "THIRD_PARTY_NOTICES.txt")));
            Assert.False(File.Exists(Path.Combine(install, "AAA-added.txt")));
            Assert.True(Directory.Exists(Path.Combine(install, "collision")));
            Assert.False(Directory.Exists(Path.Combine(package, "rollback")));
            Assert.Empty(Directory.EnumerateFiles(install, "*.new.*", SearchOption.AllDirectories));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void ApplyUnixUpdate_RejectsExecutableNameCollisionBeforeReplacingFiles()
    {
        var root = Directory.CreateTempSubdirectory("tscutter-linux-name-collision-");
        try
        {
            var install = Path.Combine(root.FullName, "install");
            var package = Path.Combine(root.FullName, ".TSCutter.GUI.update-1");
            var payload = Path.Combine(package, "payload");
            Directory.CreateDirectory(install);
            Directory.CreateDirectory(payload);
            File.WriteAllText(Path.Combine(install, "THIRD_PARTY_NOTICES.txt"), "old exe");
            File.WriteAllText(Path.Combine(payload, "TSCutterGUI"), "new exe");
            File.WriteAllText(Path.Combine(payload, "THIRD_PARTY_NOTICES.txt"), "new notices");

            var staged = CreateStagedUpdate(package, payload, install, StagedUpdateLayout.LinuxFolder,
                "THIRD_PARTY_NOTICES.txt");
            Assert.Throws<InvalidDataException>(() => UpdateService.ApplyUnixUpdate(staged, [], relaunch: false));

            Assert.Equal("old exe", File.ReadAllText(Path.Combine(install, "THIRD_PARTY_NOTICES.txt")));
            Assert.False(File.Exists(Path.Combine(install, "TSCutterGUI")));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void UnixUpdate_PassesRelaunchArguments()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Directory.CreateTempSubdirectory("tscutter-unix-args-");
        try
        {
            var install = Path.Combine(root.FullName, "install");
            var package = Path.Combine(Path.GetDirectoryName(install)!, ".TSCutter.GUI.update-1");
            var payload = Path.Combine(package, "payload");
            var argsFile = Path.Combine(root.FullName, "args with space.txt");
            Directory.CreateDirectory(install);
            Directory.CreateDirectory(payload);
            File.WriteAllText(Path.Combine(payload, "TSCutterGUI"),
                "#!/bin/sh\nprintf '%s' \"$*\" > \"" + argsFile.Replace("\"", "\\\"") + "\"\n");

            var staged = CreateStagedUpdate(package, payload, install, StagedUpdateLayout.LinuxFolder, "剪辑 工具");
            UpdateService.ApplyUnixUpdate(staged, ["plain", "path with space", "--flag"], relaunch: true);

            Assert.Equal("plain path with space --flag", File.ReadAllText(argsFile));
            Assert.True(File.Exists(Path.Combine(install, "剪辑 工具")));
            Assert.False(File.Exists(Path.Combine(install, "TSCutterGUI")));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void UnixUpdate_RollsBackWhenRelaunchedAppExitsWithError()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Directory.CreateTempSubdirectory("tscutter-unix-health-");
        try
        {
            var install = Path.Combine(root.FullName, "install");
            var package = Path.Combine(Path.GetDirectoryName(install)!, ".TSCutter.GUI.update-1");
            var payload = Path.Combine(package, "payload");
            Directory.CreateDirectory(install);
            Directory.CreateDirectory(payload);
            File.WriteAllText(Path.Combine(install, "剪辑 工具"), "#!/bin/sh\nexit 0\n");
            File.WriteAllText(Path.Combine(payload, "TSCutterGUI"), "#!/bin/sh\nexit 1\n");

            var staged = CreateStagedUpdate(package, payload, install, StagedUpdateLayout.LinuxFolder, "剪辑 工具");
            Assert.Throws<InvalidOperationException>(
                () => UpdateService.ApplyUnixUpdate(staged, [], relaunch: true));

            Assert.Equal("#!/bin/sh\nexit 0\n",
                File.ReadAllText(Path.Combine(install, "剪辑 工具")));
            Assert.False(File.Exists(Path.Combine(install, "TSCutterGUI")));
            Assert.False(Directory.Exists(Path.Combine(package, "rollback")));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void LinuxUpdate_IgnoresPackageMarkerOnNormalInstall()
    {
        var root = Directory.CreateTempSubdirectory("tscutter-linux-marker-");
        try
        {
            var install = Path.Combine(root.FullName, "install");
            var package = Path.Combine(Path.GetDirectoryName(install)!, ".TSCutter.GUI.update-1");
            var payload = Path.Combine(package, "payload");
            Directory.CreateDirectory(install);
            Directory.CreateDirectory(payload);
            File.WriteAllText(Path.Combine(install, "TSCutterGUI"), "old exe");
            File.WriteAllText(Path.Combine(payload, "TSCutterGUI"), "new exe");
            // Release packages do not ship a marker. Even if one sneaks into the
            // payload, a normal install (no marker) must stay normal.
            File.WriteAllText(Path.Combine(payload, AppDataPaths.MarkerFileName), "");

            var staged = CreateStagedUpdate(package, payload, install, StagedUpdateLayout.LinuxFolder);
            UpdateService.ApplyUnixUpdate(staged, [], relaunch: false);

            Assert.Equal("new exe", File.ReadAllText(Path.Combine(install, "TSCutterGUI")));
            Assert.False(File.Exists(Path.Combine(install, AppDataPaths.MarkerFileName)));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void LinuxUpdate_CarriesInstallMarker()
    {
        var root = Directory.CreateTempSubdirectory("tscutter-linux-carried-marker-");
        try
        {
            var install = Path.Combine(root.FullName, "install");
            var package = Path.Combine(Path.GetDirectoryName(install)!, ".TSCutter.GUI.update-1");
            var payload = Path.Combine(package, "payload");
            Directory.CreateDirectory(install);
            Directory.CreateDirectory(payload);
            File.WriteAllText(Path.Combine(install, "TSCutterGUI"), "old exe");
            File.WriteAllText(Path.Combine(payload, "TSCutterGUI"), "new exe");
            // The install is already portable; its marker must survive the update.
            File.WriteAllText(Path.Combine(install, AppDataPaths.MarkerFileName), "portable");

            var staged = CreateStagedUpdate(package, payload, install, StagedUpdateLayout.LinuxFolder);
            UpdateService.ApplyUnixUpdate(staged, [], relaunch: false);

            Assert.Equal("new exe", File.ReadAllText(Path.Combine(install, "TSCutterGUI")));
            Assert.Equal("portable", File.ReadAllText(Path.Combine(install, AppDataPaths.MarkerFileName)));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void ApplyUnixUpdate_SwapsMacBundleAsAWhole()
    {
        var root = Directory.CreateTempSubdirectory("tscutter-mac-apply-");
        try
        {
            var install = Path.Combine(root.FullName, "TSCutter.GUI.app");
            var package = Path.Combine(root.FullName, ".TSCutter.GUI.update-1");
            var payload = Path.Combine(package, "payload");
            var sourceBundle = Path.Combine(payload, "TSCutter.GUI.app", "Contents", "MacOS");
            var targetBundle = Path.Combine(install, "Contents", "MacOS");
            Directory.CreateDirectory(sourceBundle);
            Directory.CreateDirectory(targetBundle);
            File.WriteAllText(Path.Combine(sourceBundle, "TSCutterGUI"), "new exe");
            File.WriteAllText(Path.Combine(targetBundle, "TSCutterGUI"), "old exe");
            File.WriteAllText(Path.Combine(install, "obsolete.txt"), "old");
            // On macOS the marker and data folder live beside the bundle, not inside it.
            File.WriteAllText(Path.Combine(root.FullName, AppDataPaths.MarkerFileName), "");
            var data = Path.Combine(root.FullName, "data");
            Directory.CreateDirectory(data);
            File.WriteAllText(Path.Combine(data, "config.json"), "settings");

            var staged = CreateStagedUpdate(package, payload, install, StagedUpdateLayout.MacAppBundle);
            UpdateService.ApplyUnixUpdate(staged, [], relaunch: false);

            Assert.Equal("new exe", File.ReadAllText(Path.Combine(targetBundle, "TSCutterGUI")));
            Assert.False(File.Exists(Path.Combine(install, "obsolete.txt")));
            Assert.True(File.Exists(Path.Combine(root.FullName, AppDataPaths.MarkerFileName)));
            Assert.Equal("settings", File.ReadAllText(Path.Combine(data, "config.json")));
            Assert.False(Directory.Exists(Path.Combine(package, "rollback")));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void MacUpdate_RemovesIncomingMarkerOnNormalInstall()
    {
        var root = Directory.CreateTempSubdirectory("tscutter-mac-normal-");
        try
        {
            var install = Path.Combine(root.FullName, "TSCutter.GUI.app");
            var package = Path.Combine(root.FullName, ".TSCutter.GUI.update-1");
            var payload = Path.Combine(package, "payload");
            var incomingBundle = Path.Combine(payload, "TSCutter.GUI.app");
            var sourceBundle = Path.Combine(incomingBundle, "Contents", "MacOS");
            var targetBundle = Path.Combine(install, "Contents", "MacOS");
            Directory.CreateDirectory(sourceBundle);
            Directory.CreateDirectory(targetBundle);
            File.WriteAllText(Path.Combine(sourceBundle, "TSCutterGUI"), "new exe");
            File.WriteAllText(Path.Combine(targetBundle, "TSCutterGUI"), "old exe");
            // A normal install has no marker. Even if the incoming package carries
            // one beside its bundle, it must not turn the install portable.
            File.WriteAllText(Path.Combine(payload, AppDataPaths.MarkerFileName), "");

            var staged = CreateStagedUpdate(package, payload, install, StagedUpdateLayout.MacAppBundle);
            UpdateService.ApplyUnixUpdate(staged, [], relaunch: false);

            Assert.False(File.Exists(Path.Combine(root.FullName, AppDataPaths.MarkerFileName)));
            Assert.Equal("new exe", File.ReadAllText(Path.Combine(targetBundle, "TSCutterGUI")));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void MacUpdate_PreservesInstallMarker()
    {
        var root = Directory.CreateTempSubdirectory("tscutter-mac-marker-");
        try
        {
            var install = Path.Combine(root.FullName, "TSCutter.GUI.app");
            var package = Path.Combine(root.FullName, ".TSCutter.GUI.update-1");
            var payload = Path.Combine(package, "payload");
            var incomingBundle = Path.Combine(payload, "TSCutter.GUI.app");
            var sourceBundle = Path.Combine(incomingBundle, "Contents", "MacOS");
            var targetBundle = Path.Combine(install, "Contents", "MacOS");
            Directory.CreateDirectory(sourceBundle);
            Directory.CreateDirectory(targetBundle);
            File.WriteAllText(Path.Combine(sourceBundle, "TSCutterGUI"), "new exe");
            File.WriteAllText(Path.Combine(targetBundle, "TSCutterGUI"), "old exe");
            // The install is already portable; its marker lives beside the bundle.
            // The incoming package has no marker, so the choice must be preserved.
            File.WriteAllText(Path.Combine(root.FullName, AppDataPaths.MarkerFileName), "");

            var staged = CreateStagedUpdate(package, payload, install, StagedUpdateLayout.MacAppBundle);
            UpdateService.ApplyUnixUpdate(staged, [], relaunch: false);

            Assert.Equal("new exe", File.ReadAllText(Path.Combine(targetBundle, "TSCutterGUI")));
            Assert.True(File.Exists(Path.Combine(root.FullName, AppDataPaths.MarkerFileName)));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void WindowsHelperKeepsStorageContext()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var root = Directory.CreateTempSubdirectory("tscutter-helper-context-");
        var install = Path.Combine(root.FullName, "install");
        var payload = Path.Combine(root.FullName, "payload");
        var package = Path.Combine(root.FullName, ".TSCutter.GUI.update-1");
        var dataDirectory = Path.Combine(root.FullName, "data");
        var resultFile = Path.Combine(dataDirectory, "UpdateResult.txt");
        var previousLockPath = UpdateService.UpdateLockFilePathOverride;
        var cmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var stagedExe = Path.Combine(payload, "TSCutterGUI.exe");
        var targetExe = Path.Combine(install, "TSCutterGUI.exe");
        try
        {
            Directory.CreateDirectory(install);
            Directory.CreateDirectory(payload);
            Directory.CreateDirectory(package);
            Directory.CreateDirectory(dataDirectory);
            File.Copy(cmd, targetExe, overwrite: true);
            File.Copy(cmd, stagedExe, overwrite: true);
            // A package marker must never turn a normal install portable.
            File.WriteAllText(Path.Combine(payload, AppDataPaths.MarkerFileName), "");
            UpdateService.UpdateLockFilePathOverride = null;

            var result = UpdateService.RunWindowsHelper("999999", stagedExe, targetExe,
                payload, package, ["/c", "exit", "0"], dataDirectory);

            Assert.Equal(0, result);
            Assert.True(File.Exists(resultFile));
            Assert.True(UpdateService.ReadHelperResult()?.Success);
            Assert.False(File.Exists(Path.Combine(install, AppDataPaths.MarkerFileName)));
            Assert.True(File.Exists(targetExe));
        }
        finally
        {
            // ReadHelperResult resolves into the supplied data directory because
            // the helper set DataDirectoryOverride; clean up there and reset the
            // global state before anything else can see it.
            if (File.Exists(resultFile))
                File.Delete(resultFile);
            AppDataPaths.ResetForTests();
            UpdateService.UpdateLockFilePathOverride = previousLockPath;
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void UpdateLock_CanBeAcquiredAndReleased()
    {
        var root = Directory.CreateTempSubdirectory("tscutter-lock-");
        var previous = UpdateService.UpdateLockFilePath;
        UpdateService.UpdateLockFilePath = Path.Combine(root.FullName, "update.lock");
        try
        {
            Assert.True(UpdateService.TryAcquireUpdateLock());
            Assert.True(File.Exists(UpdateService.UpdateLockFilePath));
            UpdateService.ReleaseUpdateLock();
            Assert.False(File.Exists(UpdateService.UpdateLockFilePath));
        }
        finally
        {
            UpdateService.UpdateLockFilePath = previous;
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void UpdateManifest_DeserializesReleases()
    {
        const string json = """
        {
          "version": "9.9.9",
          "tag": "v9.9.9",
          "assets": {
            "win-x64": { "file": "TSCutter.GUI_Beta_9.9.9_win-x64.zip", "size": 42, "sha256": "abc" }
          }
        }
        """;
        var manifest = JsonSerializer.Deserialize(json, AppJsonContext.Default.UpdateManifest);
        Assert.NotNull(manifest);
        Assert.Equal("v9.9.9", manifest.Tag);
        Assert.Equal(42, manifest.Assets!["win-x64"].Size);
    }

    private static StagedUpdate CreateStagedUpdate(string package, string payload, string install,
        StagedUpdateLayout layout, string? executableName = null) => new()
    {
        PackageDirectory = package,
        PayloadDirectory = payload,
        InstallRoot = install,
        Layout = layout,
        ExecutableName = executableName ?? (layout == StagedUpdateLayout.WindowsExe ? "TSCutterGUI.exe" : "TSCutterGUI")
    };

    private static (DirectoryInfo Root, string InstallRoot) CreateTempInstall()
    {
        var root = Directory.CreateTempSubdirectory("tscutter-prepare-");
        return (root, Path.Combine(root.FullName, "install"));
    }

    private static UpdateService CreateService(byte[] zip, string? installRoot = null) =>
        new(new HttpClient(new ByteArrayHandler(zip)), installRoot);

    private static UpdateInfo CreateInfo(string sha256, long size) => new()
    {
        Tag = "v9.9.9",
        Version = "9.9.9",
        Asset = new UpdateAsset
        {
            FileName = PackageName,
            Url = "https://github.com/nilaoda/TSCutter.GUI/releases/download/v9.9.9/package.zip",
            Size = size,
            Sha256 = sha256
        }
    };

    private static byte[] CreateZip(IDictionary<string, string> entries)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open());
                writer.Write(content);
            }
        }
        return stream.ToArray();
    }

    private sealed class ByteArrayHandler : HttpMessageHandler
    {
        private readonly byte[] _content;

        public ByteArrayHandler(byte[] content) => _content = content;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(_content)
            });
    }
}
