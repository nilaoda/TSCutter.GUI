using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TSCutter.Core.IO;

// 预检只记录文件标识与元数据变更时间，不长期持有源文件句柄。不能以此快照作为删除或覆盖文件的依据。
internal readonly record struct FileVersionStamp(ulong Volume, ulong Low, ulong High, long ChangeTime, long ChangeTimeNsec);

/// <summary>保留文件身份而不阻止移动，回滚时仅删除身份仍匹配的文件。</summary>
internal sealed class OutputFileOwnership : IDisposable
{
    private const uint ReadAttributes = 0x80;
    private const uint DeleteAccess = 0x10000;
    private const uint OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000;
    private const int FileIdInfo = 18;
    private const int FileDispositionInfo = 4;
    private readonly SafeFileHandle? _identity;

    private OutputFileOwnership(SafeFileHandle? identity) => _identity = identity;

    public static OutputFileOwnership Capture(string path, SafeFileHandle created, bool privateOutput = false)
    {
        if (!OperatingSystem.IsWindows())
            return new OutputFileOwnership(privateOutput && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                ? UnixPrivateOutput.Capture(created) : null);
        var handle = Open(path, ReadAttributes, FileShare.ReadWrite | FileShare.Delete);
        if (!handle.IsInvalid && GetIdentity(handle, out var identity, 24) &&
            GetIdentity(created, out var original, 24) && identity.Equals(original))
            return new OutputFileOwnership(handle);
        handle.Dispose();
        return new OutputFileOwnership(null);
    }

    internal static FileVersionStamp? ReadVersion(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsWindows())
            return OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() ? UnixPrivateOutput.ReadVersion(handle) : null;
        const int fileBasicInfo = 0;
        if (!GetIdentity(handle, out var id, 24) || !ReadBasicInfo(handle, fileBasicInfo, out var info, 40) || info.ChangeTime == 0)
            return null;
        return new(id.Volume, id.Low, id.High, info.ChangeTime, 0);
    }

    public bool TryDelete(string path) => TryDelete(path, out _);

    public bool TryDelete(string path, out string retainedAt, bool privateOutput = false)
    {
        retainedAt = path;
        // Unix 的隔离与删除只用于任务私有目录，包括暂存文件发布前的清理。
        if (_identity is null || (!OperatingSystem.IsWindows() && !privateOutput))
            return IsMissing(path);
        if (!OperatingSystem.IsWindows())
            return UnixPrivateOutput.TryDelete(_identity, path, out retainedAt);
        // 排除删除共享使目录项在核对身份到删除完成之间不能被移走或替换。
        using var candidate = Open(path, ReadAttributes | DeleteAccess, FileShare.ReadWrite);
        if (candidate.IsInvalid)
            return Marshal.GetLastPInvokeError() is 2 or 3;
        if (!GetIdentity(_identity, out var original, 24) ||
            !GetIdentity(candidate, out var current, 24) || !original.Equals(current))
            return false;
        var disposition = new FileDisposition { Delete = 1 };
        return SetDisposition(candidate, FileDispositionInfo, in disposition, 1);
    }

    private static bool IsMissing(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return false;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public bool Matches(string path)
    {
        if (_identity is null)
            return false;
        if (!OperatingSystem.IsWindows())
            return UnixPrivateOutput.Matches(_identity, path);
        using var candidate = Open(path, ReadAttributes, FileShare.ReadWrite | FileShare.Delete);
        return !candidate.IsInvalid && Matches(candidate);
    }

    public bool Matches(SafeFileHandle candidate) => _identity is not null && (OperatingSystem.IsWindows()
        ? GetIdentity(_identity, out var identity, 24) && GetIdentity(candidate, out var current, 24) && identity.Equals(current)
        : UnixPrivateOutput.Matches(_identity, candidate));

    public void Dispose() => _identity?.Dispose();

    private static SafeFileHandle Open(string path, uint access, FileShare share) =>
        CreateFile(path, access, share, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct FileIdentity(ulong Volume, ulong Low, ulong High);

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct FileBasicInfo
    {
        [FieldOffset(24)] public long ChangeTime;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadBasicInfo(SafeFileHandle handle, int informationClass, out FileBasicInfo info, uint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDisposition
    {
        public byte Delete;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    private static bool GetIdentity(SafeFileHandle handle, out FileIdentity identity, uint size) =>
        ReadIdentity(handle, FileIdInfo, out identity, size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadIdentity(SafeFileHandle handle, int informationClass, out FileIdentity identity, uint size);

    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDisposition(SafeFileHandle handle, int informationClass,
        in FileDisposition disposition, uint size);
}
