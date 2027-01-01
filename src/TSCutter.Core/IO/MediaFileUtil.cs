using System;
using System.IO;
using System.Text;

namespace TSCutter.Core.IO;

/// <summary>媒体路径比较与按宿主规则打开输入；桌面端、FFmpeg 共用库和命令行共用。</summary>
public static class MediaFileUtil
{
    // macOS 通常使用不区分大小写的文件系统；为避免覆盖源文件，
    // 即使卷区分大小写，也保守拒绝仅大小写不同的源路径和输出路径。
    public static StringComparer PathComparer => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>在文件夹中试建一个随即删除的文件；不能写入时抛出系统给出的错误。</summary>
    public static void EnsureDirectoryIsWritable(string directory)
    {
        using var probe = new FileStream(Path.Combine(directory, $".tscutter-write-test-{Guid.NewGuid():N}"),
            FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose);
    }

    public static bool PathsEqual(string first, string second) =>
        PathComparer.Equals(CanonicalPath(first), CanonicalPath(second));

    // 光盘目录中的 VOB/M2TS/导航文件也属于源数据，不能作为其他队列项的输出。
    public static bool ConflictsWithSource(string output, string source) =>
        PathsEqual(output, source) || Directory.Exists(source) && IsWithinDirectory(output, source);

    public static bool IsWithinDirectory(string path, string directory)
    {
        var root = Path.TrimEndingDirectorySeparator(CanonicalDirectory(Path.GetFullPath(directory)));
        if (OperatingSystem.IsMacOS())
            root = root.Normalize(NormalizationForm.FormC);
        if (!Path.EndsInDirectorySeparator(root))
            root += Path.DirectorySeparatorChar;
        var target = CanonicalPath(path);
        return target.Length > root.Length && PathComparer.Equals(target[..root.Length], root);
    }

    public static string CanonicalPath(string path) => CanonicalPath(path, MaximumLinks);

    public static string CanonicalDirectory(string path) => CanonicalDirectory(path, MaximumLinks);

    // 一条路径最多跟随的链接数；个别文件系统报告的目标仍在链接之内，超过后按原路径处理。
    private const int MaximumLinks = 40;

    private static string CanonicalPath(string path, int remainingLinks)
    {
        var fullPath = Path.GetFullPath(path);
        if (remainingLinks > 0 && File.Exists(fullPath) && ResolveLink(fullPath, isDirectory: false) is { } target)
            return CanonicalPath(target, remainingLinks - 1);
        var parent = Path.GetDirectoryName(fullPath);
        var canonicalPath = parent is null ? fullPath
            : Path.Combine(CanonicalDirectory(parent, remainingLinks), Path.GetFileName(fullPath));
        return OperatingSystem.IsMacOS() ? canonicalPath.Normalize(NormalizationForm.FormC) : canonicalPath;
    }

    private static string CanonicalDirectory(string path, int remainingLinks)
    {
        var directory = new DirectoryInfo(path);
        var parent = directory.Parent;
        // Windows 的盘符根目录和 UNC 共享根目录不能按普通目录查询链接目标。
        if (parent is null) return directory.FullName;
        if (remainingLinks > 0 && directory.Exists && ResolveLink(directory.FullName, isDirectory: true) is { } target)
            return CanonicalDirectory(target, remainingLinks - 1);
        return Path.Combine(CanonicalDirectory(parent.FullName, remainingLinks), directory.Name);
    }

    /// <summary>链接的最终目标；不是链接时返回 null。</summary>
    private static string? ResolveLink(string fullPath, bool isDirectory)
    {
        const string extended = @"\\?\", extendedShare = @"\\?\UNC\";
        // 目标在网络共享上时，.NET 对普通写法的路径返回缺少开头 \\ 的“UNC\服务器\共享”，会被当作相对路径；
        // 以 \\?\ 写法查询可得到完整目标，再换回普通写法。
        var query = fullPath;
        if (OperatingSystem.IsWindows() && !query.StartsWith(extended, StringComparison.Ordinal) &&
            !query.StartsWith(@"\\.\", StringComparison.Ordinal))
            query = query.StartsWith(@"\\", StringComparison.Ordinal) ? extendedShare + query[2..] : extended + query;
        FileSystemInfo link = isDirectory ? new DirectoryInfo(query) : new FileInfo(query);
        var target = link.ResolveLinkTarget(true)?.FullName;
        if (target is null || !OperatingSystem.IsWindows())
            return target;
        if (target.StartsWith(extendedShare, StringComparison.OrdinalIgnoreCase))
            return @"\\" + target[extendedShare.Length..];
        // 没有盘符的卷只能用 \\?\Volume{…} 表示，保持原样。
        return target.StartsWith(extended, StringComparison.Ordinal) && target.Length > 5 && target[5] == ':'
            ? target[extended.Length..] : target;
    }

    /// <summary>
    /// 以只读方式打开媒体源文件，允许其他程序同时读写以及移动、重命名和删除，
    /// 因此正在录制的文件也能打开。调用方负责释放返回的流。
    /// </summary>
    public static FileStream OpenRead(string path, int bufferSize = 4096, FileOptions options = FileOptions.None)
    {
        MediaFileAccessHost.Current.DemandReadable(path);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize,
            options);
    }
}
