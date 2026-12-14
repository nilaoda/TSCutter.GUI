using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TSCutter.Core.IO;

/// <summary>
/// 媒体读写的宿主规则：来源授权、输出位置授权、开始写出前的检查和最终发布。
/// 桌面端用它接入远程工作区与覆盖确认；未设置时使用 <see cref="NoOverwriteMediaFileAccess"/>。
/// </summary>
public interface IMediaFileAccess
{
    /// <summary>只允许工作区内的文件时为 true；此时输入只接受本地文件协议和常见媒体格式。</summary>
    bool IsRestricted { get; }

    /// <summary>读取前确认允许读取该来源，不允许时抛出 <see cref="UnauthorizedAccessException"/>。</summary>
    void DemandReadable(string path);

    /// <summary>确认允许写到该位置，不允许时抛出 <see cref="UnauthorizedAccessException"/>。</summary>
    void DemandOutput(string path);

    /// <summary>全部前置检查通过、即将创建输出时调用；<paramref name="sources"/> 为本次读取的全部来源文件。</summary>
    void BeginMediaOutput(string path, IEnumerable<string> sources);

    /// <summary>把同目录下写完的临时文件发布为最终输出。</summary>
    void PublishOutput(string temporaryPath, string outputPath, bool overwrite);

    /// <summary>按当前任务已确认的覆盖选项发布，不沿用其他保存对话框的授权。</summary>
    void PublishApprovedOutput(string temporaryPath, string outputPath, bool overwrite)
    {
        if (overwrite)
        {
            PublishOutput(temporaryPath, outputPath, overwrite: true);
            return;
        }
        DemandOutput(outputPath);
        try
        {
            PrivateOutputDirectory.MoveFileNoReplace(temporaryPath, outputPath);
        }
        catch (IOException error) when (IsOutputConflict(outputPath))
        {
            throw OutputConflict(outputPath, error);
        }
    }

    /// <summary>
    /// 即将以 <paramref name="mode"/> 打开输出：<see cref="FileMode.Create"/> 先经 <see cref="BeginMediaOutput"/> 检查并处理已有目标，
    /// 再改为 <see cref="FileMode.CreateNew"/>，使文件系统在创建时检查重名；其他模式原样返回。
    /// </summary>
    FileMode PrepareOutput(string path, FileMode mode, IEnumerable<string>? sources = null)
    {
        DemandOutput(path);
        if (mode != FileMode.Create)
            return mode;
        BeginMediaOutput(path, sources ?? []);
        return FileMode.CreateNew;
    }

    /// <summary>按 <see cref="PrepareOutput"/> 的规则打开输出文件；创建时目标已被占用则抛出 <see cref="OutputConflict"/>。</summary>
    FileStream OpenOutput(string path, FileMode mode = FileMode.Create, FileAccess access = FileAccess.Write,
        FileShare share = FileShare.None, int bufferSize = 4096, FileOptions options = FileOptions.None,
        IEnumerable<string>? sources = null)
    {
        mode = PrepareOutput(path, mode, sources);
        try
        {
            return new FileStream(path, mode, access, share, bufferSize, options);
        }
        catch (IOException error) when (mode == FileMode.CreateNew && IsOutputConflict(path))
        {
            throw OutputConflict(path, error);
        }
    }

    /// <summary>创建失败是否因为目标已存在（需要换成说明目标冲突的异常）。</summary>
    bool IsOutputConflict(string path) => Path.Exists(path);

    /// <summary>目标已被占用时抛出的异常。</summary>
    IOException OutputConflict(string path, IOException error) =>
        new MediaOutputConflictException(Path.GetFullPath(path), sameAsSource: false, error);

    /// <summary>
    /// 不经 <see cref="OpenOutput"/>、由调用方自己的文件流（例如写出时重组 TS 的输出流）以 <see cref="FileMode.CreateNew"/>
    /// 新建了输出之后调用，与经 <see cref="OpenOutput"/> 新建的输出同样看待。默认不做任何事。
    /// </summary>
    void OutputCreated(string path, FileStream stream)
    {
    }

    /// <summary>
    /// 导出服务放弃自己经 <see cref="OpenOutput"/> 新建、未能完成的输出。默认立即删除（桌面端与独立调用的约定）；
    /// 宿主可以接管某个输出的失败清理，此时这里不删除，由宿主在外层只删除一次，删除前该路径一直被这个半成品占用。
    /// 删除失败时抛出 <see cref="IOException"/> 或 <see cref="UnauthorizedAccessException"/>，由调用方决定如何报告。
    /// </summary>
    void DiscardOutput(string path)
    {
        if (File.Exists(path))
            File.Delete(path);
    }
}

/// <summary>当前进程使用的读写规则。</summary>
public static class MediaFileAccessHost
{
    private static IMediaFileAccess current = NoOverwriteMediaFileAccess.Instance;

    public static IMediaFileAccess Current
    {
        get => current;
        set => current = value ?? throw new ArgumentNullException(nameof(value));
    }
}

/// <summary>
/// 不限制读取位置、从不覆盖已有文件的规则：输出不能与任何来源相同，目标已存在时开始写出和发布都会失败，
/// 已有文件保持不变。命令行未指定 --overwrite 时使用这一规则。
/// </summary>
public sealed class NoOverwriteMediaFileAccess : IMediaFileAccess
{
    public static NoOverwriteMediaFileAccess Instance { get; } = new();

    private NoOverwriteMediaFileAccess()
    {
    }

    public bool IsRestricted => false;

    public void DemandReadable(string path)
    {
    }

    public void DemandOutput(string path)
    {
    }

    public void BeginMediaOutput(string path, IEnumerable<string> sources)
    {
        path = Path.GetFullPath(path);
        if (sources.Any(source => MediaFileUtil.ConflictsWithSource(path, Path.GetFullPath(source))))
            throw new MediaOutputConflictException(path, sameAsSource: true);
        var directory = Path.GetDirectoryName(path);
        if (!Directory.Exists(directory))
            throw new OutputDirectoryNotFoundException(directory);
        if (Path.Exists(path))
            throw new MediaOutputConflictException(path, sameAsSource: false);
    }

    public void PublishOutput(string temporaryPath, string outputPath, bool overwrite)
    {
        try
        {
            File.Move(temporaryPath, outputPath, overwrite: false);
        }
        catch (IOException error) when (Path.Exists(outputPath))
        {
            throw new MediaOutputConflictException(Path.GetFullPath(outputPath), sameAsSource: false, error);
        }
    }
}

/// <summary>
/// 不限制读取位置、允许替换已有文件的规则，与桌面端确认替换后的做法相同：输出仍不能与任何来源相同；
/// 开始写出时删除已有文件（删除目录项后新建，不改动硬链接指向的数据），发布时直接替换目标。
/// 目标是目录时不替换。命令行指定 --overwrite 时使用这一规则。
/// </summary>
public sealed class OverwriteMediaFileAccess : IMediaFileAccess
{
    public static OverwriteMediaFileAccess Instance { get; } = new();

    private OverwriteMediaFileAccess()
    {
    }

    public bool IsRestricted => false;

    public void DemandReadable(string path)
    {
    }

    public void DemandOutput(string path)
    {
    }

    /// <summary>检查输出能否写出：不能与来源相同，所在目录须存在，目标不能是目录。只检查，不改动已有文件。</summary>
    public static void CheckOutput(string path, IEnumerable<string> sources)
    {
        path = Path.GetFullPath(path);
        if (sources.Any(source => MediaFileUtil.ConflictsWithSource(path, Path.GetFullPath(source))))
            throw new MediaOutputConflictException(path, sameAsSource: true);
        var directory = Path.GetDirectoryName(path);
        if (!Directory.Exists(directory))
            throw new OutputDirectoryNotFoundException(directory);
        if (Directory.Exists(path))
            throw new MediaOutputConflictException(path, sameAsSource: false);
    }

    public void BeginMediaOutput(string path, IEnumerable<string> sources)
    {
        CheckOutput(path, sources);
        File.Delete(Path.GetFullPath(path));
    }

    public void PublishOutput(string temporaryPath, string outputPath, bool overwrite)
    {
        if (Directory.Exists(outputPath))
            throw new MediaOutputConflictException(Path.GetFullPath(outputPath), sameAsSource: false);
        File.Move(temporaryPath, outputPath, overwrite: true);
    }
}

/// <summary>输出位置已有文件（替换时为目录）或与来源相同；已有文件不会被修改。</summary>
public sealed class MediaOutputConflictException(string path, bool sameAsSource, Exception? innerException = null)
    : IOException(sameAsSource ? "The output path conflicts with a source file." : "The output file already exists.", innerException)
{
    public string Path { get; } = path;
    public bool SameAsSource { get; } = sameAsSource;
}

/// <summary>输出文件所在的目录不存在。</summary>
public sealed class OutputDirectoryNotFoundException(string? directory)
    : DirectoryNotFoundException($"The output directory does not exist: {directory}")
{
    public string OutputDirectory { get; } = directory ?? "";
}
