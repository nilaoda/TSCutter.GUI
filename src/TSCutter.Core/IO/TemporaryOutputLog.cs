using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TSCutter.Core.IO;

/// <summary>
/// 记录正在输出目录中写的临时文件。导出结束时删除对应的记录，因此正常使用时没有记录；编码器等原生库崩溃或进程被强制结束时
/// 记录会留下，由之后启动的程序据此删除临时文件。每个临时文件一份记录，内容为机器名、进程号和路径，写出期间独占打开。
/// Linux 和 macOS 允许删除正在写的文件，因此记录能独占打开、且所属进程已不在运行时才删除。应用数据目录可能由多台机器或
/// 多个容器共用，此时文件锁和进程号都不可靠，只处理本机的记录。
/// </summary>
internal sealed class TemporaryOutputLog(string directory)
{
    private const string Prefix = ".tscutter-";
    private const string Extension = ".output";
    private static int _cleaned;

    /// <summary>当前进程使用的记录；未启用时为 null，临时文件照常写出但不记录。</summary>
    public static TemporaryOutputLog? Current { get; private set; }

    /// <summary>在当前用户的应用数据目录中启用记录，各程序共用同一目录。</summary>
    public static void Enable()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        if (Current is null && Path.IsPathFullyQualified(root))
            Current = new TemporaryOutputLog(Path.Combine(root, "TSCutter.GUI", "TemporaryOutputs"));
    }

    /// <summary>写出临时文件或工作目录前登记；它被发布或删除后释放返回值，删除记录。</summary>
    /// <param name="isNamed">文件已经写完，名称也不带临时文件的前缀。之后被改动或替换过的不再清理。</param>
    public static IDisposable? Record(string path, bool isNamed = false)
    {
        if (Current is not { } log)
            return null;
        // 网页端和命令行没有启动时的清理，首次写出时顺带处理。
        CleanUpOnce();
        return log.Add(path, isNamed);
    }

    /// <summary>在后台清理以前留下的临时文件，每次运行只检查一次。文件可能在很慢的网络位置，不等待。</summary>
    public static void CleanUpOnce()
    {
        if (Current is { } log && Interlocked.Exchange(ref _cleaned, 1) == 0)
            _ = Task.Run(log.CleanUp);
    }

    public IDisposable? Add(string path, bool isNamed = false)
    {
        try
        {
            Directory.CreateDirectory(directory);
            path = Path.GetFullPath(path);
            var version = isNamed ? string.Concat(ReadVersion(path).Select(field => field + "\0")) : "";
            var record = new FileStream(Path.Combine(directory, Guid.NewGuid().ToString("N") + Extension),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0);
            // 以结束符确认内容已写完整。
            record.Write(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{Environment.MachineName}\0{Environment.ProcessId}\0{path}\0{version}")));
            return new Entry(record, path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 记录只用于崩溃后的清理，无法写入时不影响导出。
            return null;
        }
    }

    /// <summary>删除已退出的进程留下的临时文件。没有记录时什么也不做；所在磁盘未连接或暂时无法删除的保留记录，下次再处理。</summary>
    public void CleanUp()
    {
        try
        {
            if (!Directory.Exists(directory))
                return;
            foreach (var record in Directory.GetFiles(directory, "*" + Extension))
                CleanUp(record);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void CleanUp(string recordPath)
    {
        try
        {
            using (var record = Open(recordPath))
            {
                // 主目录在不支持文件锁的网络磁盘上时，独占打开不起作用，无法判断所属进程是否已退出，不清理。
                if (!IsExclusive(recordPath))
                    return;
                using var reader = new StreamReader(record, Encoding.UTF8);
                // 没有写完整的记录对应的临时文件还没有创建。
                if (reader.ReadToEnd().Split('\0') is [var machine, var owner, var path, .. var version, ""] &&
                    int.TryParse(owner, NumberStyles.None, CultureInfo.InvariantCulture, out var processId) &&
                    (machine != Environment.MachineName || IsRunning(processId, File.GetLastWriteTimeUtc(recordPath)) ||
                     !TryDelete(path, version)))
                    return;
            }
            File.Delete(recordPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 所属进程仍在运行，或另一个程序正在清理。
        }
    }

    private static FileStream Open(string recordPath) => new(recordPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    private static bool IsExclusive(string recordPath)
    {
        try
        {
            using var second = Open(recordPath);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    // 进程号可能已被之后启动的其他程序使用，启动时间晚于记录的不是原来的进程。无法确认时按仍在运行处理。
    private static bool IsRunning(int processId, DateTime recordedUtc)
    {
        // 本进程的记录由文件锁判断是否仍在写出。
        if (processId == Environment.ProcessId)
            return false;
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited && process.StartTime.ToUniversalTime() <= recordedUtc.AddSeconds(2);
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return true;
        }
    }

    // 返回 true 表示不必再保留记录。只删除本程序命名的临时文件、登记后没有改动的文件，以及工作目录中的临时文件和清空后的工作目录。
    private static bool TryDelete(string path, string[] version)
    {
        if (!Path.IsPathFullyQualified(path) || version.Length == 0 && !IsTemporary(path))
            return true;
        try
        {
            if (version.Length > 0 && Path.Exists(path) && !IsUnchanged(path, version))
                return true;
            if (Directory.Exists(path))
            {
                foreach (var file in Directory.GetFiles(path).Where(IsTemporary))
                    File.Delete(file);
                PrivateOutputDirectory.TryRemoveEmpty(path);
                return true;
            }
            if (File.Exists(path))
                File.Delete(path);
            return IsGone(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>文件现在的大小和修改时间，用于判断之后是否改动或替换过。</summary>
    public static string[] ReadVersion(string path)
    {
        var file = new FileInfo(path);
        return [file.Length.ToString(CultureInfo.InvariantCulture), file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)];
    }

    // 有的磁盘和网络位置只保存到两秒的修改时间。
    public static bool IsUnchanged(string path, string[] version) => version is [var length, var time] && File.Exists(path) &&
        long.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) && new FileInfo(path).Length == bytes &&
        long.TryParse(time, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) &&
        Math.Abs(File.GetLastWriteTimeUtc(path).Ticks - ticks) <= 2 * TimeSpan.TicksPerSecond;

    private static bool IsTemporary(string path) => Path.GetFileName(path).StartsWith(Prefix, StringComparison.Ordinal);

    // 磁盘未连接时也找不到文件，不能当作已经删除。
    private static bool IsGone(string path) => !Path.Exists(path) && Directory.Exists(Path.GetPathRoot(path));

    private sealed class Entry(FileStream record, string path) : IDisposable
    {
        public void Dispose()
        {
            var recordPath = record.Name;
            record.Dispose();
            try
            {
                // 未能删除的临时文件保留记录，留给下次启动处理。
                if (IsGone(path))
                    File.Delete(recordPath);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
