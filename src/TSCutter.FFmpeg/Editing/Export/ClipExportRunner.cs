using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Editing;
using TSCutter.Core.IO;
using TSCutter.FFmpeg.Editing.AudioRebuild;

namespace TSCutter.FFmpeg.Editing.Export;

/// <summary><see cref="ClipExportRunner.RunAsync"/> 的回调与选项。</summary>
internal sealed class ClipExportRunOptions
{
    /// <summary>替换已有文件；为假时目标已存在即失败。两种规则都拒绝与来源相同的输出。</summary>
    public bool Overwrite { get; init; }

    /// <summary>除各任务来源外不能被覆盖的文件，例如工程文件与工程中的其他来源。</summary>
    public IReadOnlyList<string> ProtectedPaths { get; init; } = [];

    /// <summary>有任务需要 FFmpeg 时在写出前调用一次，加载不了时由它抛出。</summary>
    public Action? EnsureFFmpeg { get; init; }

    /// <summary>某项开始时取得该项的百分比进度接收者；不需要进度时返回 null。参数为从 0 起的序号。</summary>
    public Func<int, IProgress<double>?>? Progress { get; init; }

    /// <summary>某项结束（成功、失败或取消）时调用，在清理之前；用于结束该项的进度显示。</summary>
    public Action<int>? ItemEnded { get; init; }

    /// <summary>某项成功：参数为序号、导出标记与随它交付的独立音轨文件。</summary>
    public Action<int, ExportModifiers, IReadOnlyList<string>>? Completed { get; init; }

    /// <summary>无法删除而留在原处的文件或目录。</summary>
    public Action<string>? Retained { get; init; }
}

/// <summary>
/// 按顺序执行一批导出任务，并负责每项输出与中间文件的归属和失败清理。
/// 写出前预检全部任务：目标不能与任一来源或受保护文件相同、不能重复，不覆盖时不能已存在（覆盖时不能是目录）；
/// 有问题时一个文件都不写。预检只检查，覆盖时已有文件在该项开始写出或发布时才替换。
/// 预检通过后按顺序执行，每项的主文件与独立音轨一并交付；出错或取消时撤回该项并停止后续任务。
/// 与 <see cref="ClipExportBatch"/> 相同，每项的执行与回调都回到调用方的同步上下文。
/// </summary>
internal static class ClipExportRunner
{
    public static async Task<ClipExportBatchResult> RunAsync(IReadOnlyList<ClipExportTask> tasks, ClipExportRunOptions options,
        CancellationToken token)
    {
        var outputs = new HashSet<string>(MediaFileUtil.PathComparer);
        var sources = tasks.Select(task => task.SourcePath).Concat(options.ProtectedPaths).Distinct(StringComparer.Ordinal)
            .ToArray();
        foreach (var task in tasks)
        {
            if (!outputs.Add(MediaFileUtil.CanonicalPath(Path.GetFullPath(task.OutputPath))))
                throw new ClipExportPlanException(ClipExportPlanError.DuplicateOutput, task.OutputPath);
            CheckOutput(task.OutputPath, sources, options.Overwrite);
        }
        if (tasks.Any(task => task.NeedsFFmpeg))
            options.EnsureFFmpeg?.Invoke();

        using var access = new ExportOutputOwnership(OutputAccess(options.Overwrite), options.Retained ?? (_ => { }), token);
        var previousAccess = MediaFileAccessHost.Current;
        MediaFileAccessHost.Current = access;
        try
        {
            return await ClipExportBatch.RunAsync(tasks.Select(task => task.OutputPath).ToArray(), async (index, itemToken) =>
            {
                var task = tasks[index];
                var sideFiles = new AudioRebuildSideFiles(task.OutputPath, hostTracksOwnership: true,
                    temporaryDirectory: task.IntermediateDirectory is { } directory
                        ? () => access.EnsureIntermediateDirectory(directory) : null);
                access.TakeOverCleanup(task.OutputPath);
                ExportModifiers modifiers;
                IReadOnlyList<string> published;
                try
                {
                    modifiers = await task.Run(sideFiles, options.Progress?.Invoke(index), itemToken);
                    itemToken.ThrowIfCancellationRequested();
                    published = sideFiles.Publish(itemToken);
                    itemToken.ThrowIfCancellationRequested();
                }
                catch
                {
                    options.ItemEnded?.Invoke(index);
                    sideFiles.Discard();
                    access.CleanUp(task.OutputPath);
                    throw;
                }
                finally
                {
                    access.EndIntermediateDirectory();
                }
                options.ItemEnded?.Invoke(index);
                access.Release(task.OutputPath);
                foreach (var path in published)
                    access.Release(path);
                options.Completed?.Invoke(index, modifiers, published);
                return modifiers;
            }, new ClipExportBatchOptions(), token);
        }
        finally
        {
            MediaFileAccessHost.Current = previousAccess;
        }
    }

    /// <summary>
    /// 是否替换已有文件对应的读写规则：不覆盖时目标已存在即失败；覆盖时开始写出前删除已有文件、发布时直接替换，
    /// 与桌面端确认替换后相同。两种规则都拒绝与来源相同的输出。
    /// </summary>
    public static IMediaFileAccess OutputAccess(bool overwrite) =>
        overwrite ? OverwriteMediaFileAccess.Instance : NoOverwriteMediaFileAccess.Instance;

    /// <summary>执行前检查输出（与来源相同、目录不存在、不覆盖时目标已存在），失败时抛出；只检查，不改动已有文件。</summary>
    public static void CheckOutput(string path, IEnumerable<string> sources, bool overwrite)
    {
        if (overwrite)
            OverwriteMediaFileAccess.CheckOutput(path, sources);
        else
            NoOverwriteMediaFileAccess.Instance.BeginMediaOutput(path, sources);
    }
}
