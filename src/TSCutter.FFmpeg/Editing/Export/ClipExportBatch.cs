using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TSCutter.FFmpeg.Editing.Export;

/// <summary>批量导出中一项的结果：成功、失败、因同一磁盘写满而跳过，或因取消、前面的失败而未执行。</summary>
internal enum ClipExportItemStatus { NotRun, Succeeded, Failed, SkippedDiskFull }

internal sealed record ClipExportItemResult(ClipExportItemStatus Status, Exception? Error = null,
    ExportModifiers Modifiers = ExportModifiers.None, TimeSpan Elapsed = default);

internal sealed record ClipExportBatchResult(IReadOnlyList<ClipExportItemResult> Items, bool Cancelled, TimeSpan Elapsed)
{
    public int Succeeded => Items.Count(item => item.Status == ClipExportItemStatus.Succeeded);

    /// <summary>需要单独报告时选用的错误：优先磁盘写满，它决定了同一磁盘上其余项的结果。</summary>
    public Exception? PrimaryError => Items.Select(item => item.Error).FirstOrDefault(DiskFullErrors.IsDiskFull) ??
                                      Items.Select(item => item.Error).FirstOrDefault(error => error is not null);
}

/// <summary>批量导出的执行方式。</summary>
internal sealed record ClipExportBatchOptions
{
    /// <summary>某项失败后继续执行其余项（桌面端）；为 false 时停止，其余项记为未执行（命令行）。</summary>
    public bool ContinueAfterFailure { get; init; }

    /// <summary>目标所在磁盘的标识；某项因磁盘写满失败后，同一磁盘上其余项不再尝试。为 null 时不跳过。</summary>
    public Func<string, string?>? VolumeOf { get; init; }

    /// <summary>全部导出项的来源；执行每项前再次检查目标没有与任一来源冲突。</summary>
    public IReadOnlyCollection<string> Sources { get; init; } = [];

    /// <summary>开始执行某项前调用（参数为序号）。</summary>
    public Action<int>? Starting { get; init; }

    /// <summary>某项结束（成功、失败或跳过）后调用。</summary>
    public Action<int, ClipExportItemResult>? Finished { get; init; }
}

/// <summary>按顺序执行批量导出，桌面端与命令行共用失败、取消与磁盘写满的处理规则。</summary>
internal static class ClipExportBatch
{
    /// <summary>
    /// 按顺序执行 <paramref name="outputPaths"/> 对应的每一项；<paramref name="execute"/> 写出第 i 项并返回导出标记，
    /// 出错时由它撤回本项已写出的文件后抛出。取消时当前项与其余项记为未执行。
    /// 每项的执行与回调都回到调用方的同步上下文，桌面端在界面线程上更新进度。
    /// </summary>
    public static async Task<ClipExportBatchResult> RunAsync(IReadOnlyList<string> outputPaths,
        Func<int, CancellationToken, Task<ExportModifiers>> execute, ClipExportBatchOptions options, CancellationToken token)
    {
        var batchClock = Stopwatch.StartNew();
        var results = new ClipExportItemResult[outputPaths.Count];
        Array.Fill(results, new ClipExportItemResult(ClipExportItemStatus.NotRun));
        HashSet<string>? fullVolumes = null;
        var volumeByDirectory = new Dictionary<string, string?>(MediaFileUtil.PathComparer);
        var cancelled = false;

        async Task<string?> VolumeOf(string path)
        {
            if (options.VolumeOf is not { } volumeOf)
                return null;
            var directory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? path;
            if (!volumeByDirectory.TryGetValue(directory, out var volume))
                volumeByDirectory[directory] = volume = await Task.Run(() => volumeOf(path));
            return volume;
        }

        for (var index = 0; index < outputPaths.Count; index++)
        {
            if (token.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }
            var output = outputPaths[index];
            if (fullVolumes is not null && await VolumeOf(output) is { } volume &&
                fullVolumes.Contains(volume))
            {
                results[index] = new(ClipExportItemStatus.SkippedDiskFull);
                options.Finished?.Invoke(index, results[index]);
                continue;
            }

            options.Starting?.Invoke(index);
            var clock = Stopwatch.StartNew();
            try
            {
                // 执行前再次检查全部来源，避免某一项覆盖另一项的来源（例如队列中另一张光盘的组成文件）。
                if (options.Sources.Any(source => MediaFileUtil.ConflictsWithSource(output, source)))
                    throw new RemuxExportException(RemuxExportError.SameFile);
                var modifiers = await execute(index, token);
                results[index] = new(ClipExportItemStatus.Succeeded, null, modifiers, clock.Elapsed);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }
            catch (Exception exception)
            {
                results[index] = new(ClipExportItemStatus.Failed, exception, ExportModifiers.None, clock.Elapsed);
                options.Finished?.Invoke(index, results[index]);
                if (!options.ContinueAfterFailure)
                    break;
                if (DiskFullErrors.IsDiskFull(exception) && await VolumeOf(output) is { } full)
                    (fullVolumes ??= new HashSet<string>(MediaFileUtil.PathComparer)).Add(full);
                continue;
            }
            options.Finished?.Invoke(index, results[index]);
        }
        return new(results, cancelled, batchClock.Elapsed);
    }
}
