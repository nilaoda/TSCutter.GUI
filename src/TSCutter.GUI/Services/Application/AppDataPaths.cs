using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace TSCutter.GUI.Services.Application;

/// <summary>
/// Resolves persistent application data locations using a simple file-based convention:
/// a "TSCutter.GUI.portable" marker beside the executable means all data lives in a
/// "data" folder beside it; otherwise the normal user profile folders are used.
/// On macOS the marker and data folder live beside the .app bundle, never inside it.
/// </summary>
public static class AppDataPaths
{
    public const string MarkerFileName = "TSCutter.GUI.portable";
    public const string DataDirectoryName = "data";
    public const string AppDirectoryName = "TSCutter.GUI";

    // Test seams; production code leaves these null.
    internal static string? InstallRootOverride { get; set; }
    internal static string? ApplicationDataRootOverride { get; set; }
    internal static string? LocalApplicationDataRootOverride { get; set; }

    /// <summary>Used by the Windows update helper so it shares the parent's data folder.</summary>
    internal static string? DataDirectoryOverride { get; private set; }

    /// <summary>
    /// Directory that contains the marker and data folder: the executable's directory,
    /// or on macOS the parent folder of the .app bundle.
    /// </summary>
    public static string InstallRoot
    {
        get
        {
            if (InstallRootOverride is not null)
                return InstallRootOverride;
            var processPath = Environment.ProcessPath ?? AppContext.BaseDirectory;
            if (OperatingSystem.IsMacOS())
            {
                var bundle = FindAppBundle();
                if (bundle is not null)
                    return Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(bundle)) ?? bundle;
            }
            return Path.GetDirectoryName(processPath) ?? AppContext.BaseDirectory;
        }
    }

    /// <summary>The macOS .app bundle itself; elsewhere the install root.</summary>
    public static string BundleRoot
    {
        get
        {
            if (InstallRootOverride is not null)
                return InstallRootOverride;
            return FindAppBundle() ?? InstallRoot;
        }
    }

    private static string? FindAppBundle()
    {
        if (!OperatingSystem.IsMacOS())
            return null;
        var processPath = Environment.ProcessPath ?? AppContext.BaseDirectory;
        var current = new DirectoryInfo(Path.GetDirectoryName(processPath) ?? AppContext.BaseDirectory);
        while (current is not null && !current.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            current = current.Parent;
        return current?.FullName;
    }

    /// <summary>Portable data folder; in normal mode this is not used for storage.</summary>
    public static string DataDirectory => DataDirectoryOverride ?? Path.Combine(InstallRoot, DataDirectoryName);

    /// <summary>Directory that currently holds the settings, portable or profile-based.</summary>
    public static string ActiveDataDirectory => IsPortable || DataDirectoryOverride is not null
        ? DataDirectory
        : Path.Combine(ProfileRoot(Environment.SpecialFolder.ApplicationData), AppDirectoryName);

    /// <summary>True exactly when a marker file is present; never cached or overridden.</summary>
    public static bool IsPortable => File.Exists(Path.Combine(InstallRoot, MarkerFileName));

    /// <summary>Set only when portable storage cannot be created or used. Sticky until ResetForTests.</summary>
    public static string? StartupError { get; private set; }

    internal static void UseDataDirectory(string directory) => DataDirectoryOverride = directory;

    internal static void ResetForTests()
    {
        InstallRootOverride = null;
        ApplicationDataRootOverride = null;
        LocalApplicationDataRootOverride = null;
        DataDirectoryOverride = null;
        StartupError = null;
    }

    /// <summary>
    /// Returns an app-data path for the given profile root. In portable mode both
    /// application-data roots map to the data folder beside the install.
    /// </summary>
    public static string GetPath(Environment.SpecialFolder folder, params string[] segments)
    {
        var root = IsPortable || DataDirectoryOverride is not null
            ? DataDirectory
            : Path.Combine(ProfileRoot(folder), AppDirectoryName);
        return segments.Length == 0 ? root : Path.Combine(new[] { root }.Concat(segments).ToArray());
    }

    private static string ProfileRoot(Environment.SpecialFolder folder) => folder switch
    {
        Environment.SpecialFolder.ApplicationData =>
            ApplicationDataRootOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.SpecialFolder.LocalApplicationData =>
            LocalApplicationDataRootOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        _ => Environment.GetFolderPath(folder)
    };

    /// <summary>
    /// Called once at startup. In portable mode ensures the data folder exists, is not
    /// a symlink/junction, and is writable. In normal mode does nothing.
    /// </summary>
    public static void Initialize()
    {
        if (!IsPortable || StartupError is not null)
            return;

        try
        {
            if (Directory.Exists(DataDirectory))
            {
                // A link at the data root would redirect every write outside the
                // install folder; check the path itself and never traverse it.
                if (IsReparsePoint(DataDirectory))
                    throw new UnauthorizedAccessException(
                        $"The portable data folder is a symlink or junction and cannot be used: {DataDirectory}");
                if (!IsWritable(DataDirectory))
                    throw new UnauthorizedAccessException(
                        $"The portable data folder is not writable: {DataDirectory}");
                return;
            }

            Directory.CreateDirectory(DataDirectory);
            if (IsReparsePoint(DataDirectory))
                throw new UnauthorizedAccessException(
                    $"The portable data folder is a symlink or junction and cannot be used: {DataDirectory}");
            // Protect only the folder we created; pre-existing user files are left alone.
            RestrictDirectory(DataDirectory);
            if (!IsWritable(DataDirectory))
                throw new UnauthorizedAccessException(
                    $"The portable data folder is not writable: {DataDirectory}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SystemException)
        {
            StartupError = $"Portable storage is unavailable: {ex.Message}";
            Console.Error.WriteLine(StartupError);
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Treat an unreadable path as unsafe instead of following it.
            return true;
        }
    }

    private static bool IsWritable(string directory)
    {
        var probe = Path.Combine(directory, ".tscutter-write-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(probe)) File.Delete(probe);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Could not delete {probe}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Keeps data private. On Unix owner-only modes are enough; on Windows the
    /// install folder's inherited ACLs may grant access to other users, so a folder
    /// created by this service gets an explicit protected ACL.
    /// </summary>
    internal static void RestrictFile(string path)
    {
        if (!File.Exists(path))
            return;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var info = new FileInfo(path);
                var security = info.GetAccessControl();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                foreach (var rule in PrivateRules(InheritanceFlags.None))
                    security.AddAccessRule(rule);
                info.SetAccessControl(security);
            }
            else
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or PlatformNotSupportedException or SystemException)
        {
            Console.Error.WriteLine($"Could not restrict {path}: {ex.Message}");
        }
    }

    internal static void RestrictDirectory(string path)
    {
        if (!Directory.Exists(path))
            return;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var info = new DirectoryInfo(path);
                var security = info.GetAccessControl();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                foreach (var rule in PrivateRules(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit))
                    security.AddAccessRule(rule);
                info.SetAccessControl(security);
            }
            else
            {
                File.SetUnixFileMode(path,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or PlatformNotSupportedException or SystemException)
        {
            Console.Error.WriteLine($"Could not restrict {path}: {ex.Message}");
        }
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<FileSystemAccessRule> PrivateRules(InheritanceFlags inheritance)
    {
        var user = WindowsIdentity.GetCurrent().User;
        if (user is not null)
            yield return new FileSystemAccessRule(user, FileSystemRights.FullControl, inheritance,
                PropagationFlags.None, AccessControlType.Allow);
        foreach (var sid in new[]
                 {
                     new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                     new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
                 })
            yield return new FileSystemAccessRule(sid, FileSystemRights.FullControl, inheritance,
                PropagationFlags.None, AccessControlType.Allow);
    }
}
