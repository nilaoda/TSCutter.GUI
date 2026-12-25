using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using TSCutter.Core.IO;

namespace TSCutter.FFmpeg.Editing.Export;

/// <summary>文件不再归本次导出所有（被替换或改动过），无法安全删除或发布，已留在原处。</summary>
internal sealed class OutputRetainedException(string path) : IOException($"The output was left at {path}.")
{
    public string Path { get; } = path;
}

/// <summary>
/// 导出时的读写规则（由 overwrite 决定是否替换已有文件），并为每个任务的输出与工作目录中的临时文件确定唯一的失败清理方。
/// 文件新建时记录身份，发布时把身份随文件移到目标路径。回滚只删除路径上仍具有该身份的文件；
/// 无法删除而留下的文件交给 <paramref name="retained"/> 报告。
/// </summary>
internal sealed class ExportOutputOwnership(IMediaFileAccess inner, Action<string> retained,
    CancellationToken token = default) : IMediaFileAccess, IDisposable
{
    private readonly ConcurrentDictionary<string, OutputFileOwnership> _owned = new(MediaFileUtil.PathComparer);
    private readonly ConcurrentDictionary<string, byte> _takenOver = new(MediaFileUtil.PathComparer);
    private string? _intermediateDirectory;
    private IDisposable? _intermediateRecord;

    /// <summary>当前在 <see cref="ClipExportRunner"/> 中生效的规则；不在其中运行时为 null。</summary>
    public static ExportOutputOwnership? Current => MediaFileAccessHost.Current as ExportOutputOwnership;

    public bool IsRestricted => inner.IsRestricted;

    public void DemandReadable(string path) => inner.DemandReadable(path);

    public void DemandOutput(string path) => inner.DemandOutput(path);

    public void BeginMediaOutput(string path, IEnumerable<string> sources) => inner.BeginMediaOutput(path, sources);

    public void PublishOutput(string temporaryPath, string outputPath, bool overwrite)
    {
        var temporary = Path.GetFullPath(temporaryPath);
        if (!OperatingSystem.IsWindows() && InIntermediateDirectory(temporary) && InIntermediateDirectory(outputPath))
        {
            PublishIntermediate(temporary, Path.GetFullPath(outputPath), UnixPrivateOutput.TryMoveNoReplace);
            return;
        }

        inner.PublishOutput(temporary, outputPath, overwrite);
        if (_owned.TryRemove(temporary, out var ownership))
            Register(outputPath, ownership);
    }

    internal void PublishIntermediate(string temporary, string output, Func<string, string, bool> tryMove)
    {
        token.ThrowIfCancellationRequested();
        if (!_owned.TryGetValue(temporary, out var original) || !original.Matches(temporary))
            throw new OutputRetainedException(temporary);
        if (tryMove(temporary, output))
        {
            _owned.TryRemove(temporary, out _);
            Register(output, original);
        }
        else
        {
            // 缺少原子不覆盖移动时，CreateNew 保护目标并登记实际创建的文件。
            using (var source = File.OpenRead(temporary))
            {
                if (!original.Matches(source.SafeFileHandle))
                    throw new OutputRetainedException(temporary);
                using var destination = ((IMediaFileAccess)this).OpenOutput(output, FileMode.CreateNew);
                source.CopyToAsync(destination, token).GetAwaiter().GetResult();
            }
            CleanUp(temporary);
        }
        if (!_owned.TryGetValue(output, out var published) || !published.Matches(output))
            throw new OutputRetainedException(output);
    }

    FileStream IMediaFileAccess.OpenOutput(string path, FileMode mode, FileAccess access, FileShare share,
        int bufferSize, FileOptions options, IEnumerable<string>? sources)
    {
        mode = inner.PrepareOutput(path, mode, sources);
        FileStream stream;
        try
        {
            stream = new FileStream(path, mode, access, share, bufferSize, options);
        }
        catch (IOException error) when (mode == FileMode.CreateNew && inner.IsOutputConflict(path))
        {
            throw inner.OutputConflict(path, error);
        }
        if (mode == FileMode.CreateNew)
            RecordCreated(path, stream);
        return stream;
    }

    void IMediaFileAccess.OutputCreated(string path, FileStream stream) => RecordCreated(path, stream);

    private void RecordCreated(string path, FileStream stream) =>
        Register(path, OutputFileOwnership.Capture(Path.GetFullPath(path), stream.SafeFileHandle, InIntermediateDirectory(path)));

    private void Register(string path, OutputFileOwnership ownership)
    {
        if (!_owned.TryAdd(Path.GetFullPath(path), ownership))
            ownership.Dispose();
    }

    void IMediaFileAccess.DiscardOutput(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!_takenOver.ContainsKey(fullPath))
            CleanUp(fullPath);
    }

    /// <summary>外层将负责该路径的失败清理（任务的输出）。</summary>
    public void TakeOverCleanup(string path) => _takenOver.TryAdd(Path.GetFullPath(path), 0);

    /// <summary>本次运行是否以 CreateNew 新建或发布了该路径上的文件，且尚未清理或交出。</summary>
    public bool Owns(string path) => _owned.ContainsKey(Path.GetFullPath(path));

    /// <summary>任务成功：输出交给用户，本次运行不再负责清理它。</summary>
    public void Release(string path)
    {
        path = Path.GetFullPath(path);
        _takenOver.TryRemove(path, out _);
        if (_owned.TryRemove(path, out var ownership))
            ownership.Dispose();
    }

    private bool InIntermediateDirectory(string path) => _intermediateDirectory is not null &&
        MediaFileUtil.PathComparer.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), _intermediateDirectory);

    public string EnsureIntermediateDirectory(string path)
    {
        path = Path.GetFullPath(path);
        if (_intermediateDirectory is not null)
        {
            if (!MediaFileUtil.PathComparer.Equals(path, _intermediateDirectory))
                throw new InvalidOperationException("The task already has a different intermediate directory.");
            return path;
        }
        PrivateOutputDirectory.Create(path);
        _intermediateRecord = TemporaryOutputLog.Record(path);
        return _intermediateDirectory = path;
    }

    public void EndIntermediateDirectory()
    {
        if (_intermediateDirectory is not { } directory)
            return;
        foreach (var path in _owned.Keys.Where(InIntermediateDirectory))
            CleanUp(path);
        if (!PrivateOutputDirectory.TryRemoveEmpty(directory))
            retained(directory);
        _intermediateRecord?.Dispose();
        _intermediateRecord = null;
        _intermediateDirectory = null;
    }

    public void CleanUp(string path)
    {
        path = Path.GetFullPath(path);
        _takenOver.TryRemove(path, out _);
        if (!_owned.TryRemove(path, out var ownership))
            return;
        using (ownership)
        {
            if (!ownership.TryDelete(path, out var kept, privateOutput: InIntermediateDirectory(path)))
                retained(kept);
        }
    }

    public void Dispose()
    {
        foreach (var path in _owned.Keys)
            Release(path);
    }
}
