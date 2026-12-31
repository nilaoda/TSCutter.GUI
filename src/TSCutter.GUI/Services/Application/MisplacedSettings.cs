using System;
using System.IO;
using TSCutter.Core.IO;

namespace TSCutter.GUI.Services.Application;

/// <summary>
/// 处理旧版留在启动文件夹里的设置：用户目录中没有 ~/.config 时，它们存放在启动位置的 TSCutter.GUI 中。
/// 从同一位置启动时，把这些文件移到用户目录；用户目录中已有的文件不覆盖。
/// </summary>
internal static class MisplacedSettings
{
    private const string FolderName = "TSCutter.GUI";
    private const string AccountsName = "remote-editing.json";
    private static readonly string[] Names = [AccountsName, "config.json", "saved-frames.json"];

    /// <summary>检查当前文件夹，把移动或忽略的文件写入 <paramref name="log"/>。</summary>
    /// <exception cref="IOException">账号文件仍由正在运行的服务使用。</exception>
    internal static void MoveToUserFolder(TextWriter log)
    {
        // Windows 和 macOS 的应用数据目录由系统建立，不会缺少。
        if (!OperatingSystem.IsLinux() || !Directory.Exists(FolderName))
            return;
        var root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        if (Path.IsPathFullyQualified(root))
            Move(Path.GetFullPath(FolderName), Path.Combine(root, FolderName), log);
    }

    internal static void Move(string source, string target, TextWriter log)
    {
        foreach (var name in Names)
        {
            var from = Path.Combine(source, name);
            var to = Path.Combine(target, name);
            if (File.Exists(from) && !Path.Exists(to))
                MoveFile(from, to, name == AccountsName, log);
        }
        try
        {
            if (Directory.Exists(source) && Directory.GetFileSystemEntries(source).Length == 0)
                Directory.Delete(source);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void MoveFile(string from, string to, bool accounts, TextWriter log)
    {
        // 启动位置可能是公共文件夹，账号文件又决定谁能登录，因此不使用别人放在这里或能够修改的文件。
        // 账号文件由程序设为仅本人可读写，同组用户也不应能修改。
        var forbidden = accounts ? UnixFileMode.GroupWrite | UnixFileMode.OtherWrite : UnixFileMode.OtherWrite;
        if (!OperatingSystem.IsWindows() && !UnixPrivateOutput.IsOwnedByUser(from, forbidden))
        {
            log.WriteLine($"Ignored {from}: it must belong to the current user and not be writable by others. If you trust it, move it to {to}.");
            return;
        }
        using var service = accounts ? HoldService(from) : null;
        try
        {
            using (var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                // 检查后文件可能被换掉，以已经打开的文件为准。
                if (!OperatingSystem.IsWindows() && !UnixPrivateOutput.IsOwnedByUser(input.SafeFileHandle, forbidden))
                    throw new IOException("The file was replaced.");
                Copy(input, to);
            }
            log.WriteLine($"Moved settings from {from} to {to}.");
            File.Delete(from);
            if (accounts)
            {
                File.Delete(from + ".lock");
                File.Delete(from + ".host.lock");
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log.WriteLine(File.Exists(to) ? $"Could not delete {from}: {error.Message}" : $"Could not move {from} to {to}: {error.Message}");
        }
    }

    // 旧版服务运行时占用这个锁；此时移走账号会让正在使用的人退出登录。
    private static FileStream? HoldService(string accountsPath)
    {
        var path = accountsPath + ".host.lock";
        if (!File.Exists(path))
            return null;
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete);
        }
        catch (IOException error)
        {
            throw new IOException($"A running service is using {accountsPath}. Stop it and try again to move the accounts to the user folder.", error);
        }
    }

    private static void Copy(FileStream input, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var output = new FileStream(temporary, options))
                input.CopyTo(output);
            File.Move(temporary, path);
        }
        finally { File.Delete(temporary); }
    }
}
