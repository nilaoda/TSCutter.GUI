using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TSCutter.Core.IO;

/// <summary>在输出文件系统内独占创建工作目录，仅尝试移除空目录。</summary>
internal static class PrivateOutputDirectory
{
    public static void Create(string path)
    {
        var windows = OperatingSystem.IsWindows();
        if (windows ? CreateWindowsDirectory(path, 0) : MakeDirectory(path, 0x1C0))
            return;
        var error = Marshal.GetLastPInvokeError();
        if (windows ? error is 80 or 183 : error == 17)
            throw new MediaOutputConflictException(path, sameAsSource: false);
        var detail = new Win32Exception(error);
        throw new IOException($"{path}: {detail.Message}", detail);
    }

    /// <summary>在同一卷内移动文件以发布成品，移动时目标路径必须仍未被占用。若无法原子地检查重名并移动文件，则拒绝发布。</summary>
    public static void MoveFileNoReplace(string temporaryPath, string outputPath)
    {
        if (OperatingSystem.IsWindows())
        {
            File.Move(temporaryPath, outputPath, overwrite: false);
            return;
        }
        if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) &&
            UnixPrivateOutput.TryMoveNoReplace(temporaryPath, outputPath))
            return;
        throw new IOException($"{outputPath}: the file system cannot publish without replacing an existing file.");
    }

    public static bool TryRemoveEmpty(string path)
    {
        if (!OperatingSystem.IsWindows())
            return RemoveDirectory(path) == 0 || Marshal.GetLastPInvokeError() == 2;
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return false;
            Directory.Delete(path, recursive: false);
            return true;
        }
        catch (Exception failure) when (failure is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateWindowsDirectory(string path, nint security);

    private static bool MakeDirectory(string path, int mode) => MkDir(path, mode) == 0;

    [DllImport("System.Native", EntryPoint = "SystemNative_MkDir", SetLastError = true)]
    private static extern int MkDir([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);

    [DllImport("System.Native", EntryPoint = "SystemNative_RmDir", SetLastError = true)]
    private static extern int RemoveDirectory([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
}

/// <summary>Unix 上任务私有文件的身份。文件移到另一独占目录后再核对并删除，清理不在原路径调用 unlink。</summary>
internal static class UnixPrivateOutput
{
    private const int Missing = 2;
    private const int FileTypeMask = 0xF000;
    private const int RegularFile = 0x8000;

    public static SafeFileHandle? Capture(SafeFileHandle created)
    {
        var handle = new SafeFileHandle(Dup(created), ownsHandle: true);
        if (!handle.IsInvalid && FStat(handle, out var status) == 0 && status.IsRegular)
            return handle;
        handle.Dispose();
        return null;
    }

    public static bool TryDelete(SafeFileHandle handle, string path, out string retainedAt)
    {
        retainedAt = path;
        if (FStat(handle, out var original) != 0)
            return false;
        if (LStat(path, out var current) != 0)
            return Marshal.GetLastPInvokeError() == Missing;
        if (!current.Matches(original))
            return false;

        var quarantine = Path.Combine(Path.GetDirectoryName(path)!, $".remove-{Guid.NewGuid():N}");
        try
        {
            PrivateOutputDirectory.Create(quarantine);
        }
        catch (IOException)
        {
            return false;
        }

        var isolated = Path.Combine(quarantine, Path.GetFileName(path));
        try
        {
            // 同一文件系统内的 rename 原子移走目录项。无论原路径随后出现什么，都不会被这里删除。
            if (Rename(path, isolated) != 0)
                return Marshal.GetLastPInvokeError() == Missing;
            retainedAt = isolated;
            if (LStat(isolated, out var moved) != 0)
                return Marshal.GetLastPInvokeError() == Missing;
            if (moved.Matches(original))
                return Unlink(isolated) == 0 || Marshal.GetLastPInvokeError() == Missing;

            // 原路径刚被替换。仅在能原子恢复且不会覆盖其他目录项时移回。
            try
            {
                if (TryMoveNoReplace(isolated, path))
                    retainedAt = path;
            }
            catch (IOException)
            {
                // 留在隔离目录中，并报告实际位置。
            }
            return false;
        }
        finally
        {
            PrivateOutputDirectory.TryRemoveEmpty(quarantine);
        }
    }

    internal static FileVersionStamp? ReadVersion(SafeFileHandle handle) =>
        FStat(handle, out var status) == 0 && status.IsRegular ? status.Version : null;

    public static bool Matches(SafeFileHandle original, string path) =>
        FStat(original, out var identity) == 0 && LStat(path, out var candidate) == 0 && candidate.Matches(identity);

    public static bool Matches(SafeFileHandle original, SafeFileHandle candidate) =>
        FStat(original, out var identity) == 0 && FStat(candidate, out var status) == 0 && status.Matches(identity);

    /// <summary>是属于当前用户的普通文件，并且没有 <paramref name="forbidden"/> 中的权限。符号链接返回 false。</summary>
    public static bool IsOwnedByUser(string path, UnixFileMode forbidden) =>
        LStat(path, out var status) == 0 && status.IsOwnedBy(GetEffectiveUser(), forbidden);

    /// <summary>同上，检查已经打开的文件。</summary>
    public static bool IsOwnedByUser(SafeFileHandle handle, UnixFileMode forbidden) =>
        FStat(handle, out var status) == 0 && status.IsOwnedBy(GetEffectiveUser(), forbidden);

    /// <summary>同卷内原子移动。系统或文件系统没有不覆盖的移动能力时返回 false。</summary>
    public static bool TryMoveNoReplace(string temporary, string output)
    {
        const int atCurrentDirectory = -100;
        const uint linuxNoReplace = 1;
        const uint macExclusive = 4;
        var linux = OperatingSystem.IsLinux();
        try
        {
            var result = linux
                ? RenameAt2(atCurrentDirectory, temporary, atCurrentDirectory, output, linuxNoReplace)
                : RenameExclusive(temporary, output, macExclusive);
            if (result == 0)
                return true;
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException)
        {
            return false;
        }

        var failure = Marshal.GetLastPInvokeError();
        if (failure == 17)
            throw new MediaOutputConflictException(output, sameAsSource: false);
        // EINVAL（卷不支持标志）、ENOSYS、ENOTSUP/EOPNOTSUPP。
        if (failure == 22 || (linux ? failure is 38 or 95 : failure is 45 or 78 or 102))
            return false;
        var detail = new Win32Exception(failure);
        throw new IOException($"{output}: {detail.Message}", detail);
    }

    // System.Native 的 FileStatus 统一了各 Unix 平台的原生结构布局。
    [StructLayout(LayoutKind.Sequential)]
    private struct FileStatus
    {
        private int Flags;
        private int Mode;
        private uint Uid;
        private uint Gid;
        private long Size;
        private long ATime;
        private long ATimeNsec;
        private long MTime;
        private long MTimeNsec;
        private long CTime;
        private long CTimeNsec;
        private long BirthTime;
        private long BirthTimeNsec;
        private long Device;
        private long RawDevice;
        private long Inode;
        private uint UserFlags;
        private uint HardLinkCount;

        public readonly FileVersionStamp Version => new((ulong)Device, (ulong)Inode, 0, CTime, CTimeNsec);
        public readonly bool IsRegular => (Mode & FileTypeMask) == RegularFile;
        public readonly bool IsOwnedBy(uint user, UnixFileMode forbidden) => IsRegular && Uid == user && (Mode & (int)forbidden) == 0;
        public readonly bool Matches(FileStatus other) => IsRegular && Device == other.Device && Inode == other.Inode;
    }

    [DllImport("System.Native", EntryPoint = "SystemNative_Dup")]
    private static extern nint Dup(SafeFileHandle handle);

    [DllImport("System.Native", EntryPoint = "SystemNative_FStat")]
    private static extern int FStat(SafeFileHandle handle, out FileStatus status);

    [DllImport("System.Native", EntryPoint = "SystemNative_LStat", SetLastError = true)]
    private static extern int LStat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out FileStatus status);

    [DllImport("System.Native", EntryPoint = "SystemNative_GetEUid")]
    private static extern uint GetEffectiveUser();

    [DllImport("System.Native", EntryPoint = "SystemNative_Rename", SetLastError = true)]
    private static extern int Rename([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string destination);

    [DllImport("System.Native", EntryPoint = "SystemNative_Unlink", SetLastError = true)]
    private static extern int Unlink([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameAt2(int oldDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int newDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string destination, uint flags);

    [DllImport("libSystem.B.dylib", EntryPoint = "renamex_np", SetLastError = true)]
    private static extern int RenameExclusive([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string destination, uint flags);
}
