using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Editing;
using TSCutter.Core.Media;
using TSCutter.Core.TransportStream.Processing;
using TSCutter.FFmpeg.Editing.AudioRebuild;
using TSCutter.FFmpeg.Media;
using TSCutter.FFmpeg.Muxing;

namespace TSCutter.FFmpeg.Editing.Export;

/// <summary>剪辑点在输出中的一段：时间轴秒数与（帧精确时）起止画面的 PTS；终点为 null 表示到文件结尾。</summary>
internal readonly record struct ClipSpan(double Start, double? End, long? StartPts = null, long? EndPts = null);

/// <summary>剪辑计划：执行的任务、请求的区间与实际采用的保留段。</summary>
internal sealed record CutPlan(ClipExportTask Task, bool Remove, bool FrameAccurate, IReadOnlyList<ClipSpan> Requested,
    IReadOnlyList<ClipSpan> Kept, IReadOnlyList<ClipSpan> Removed);

/// <summary>
/// 一个输出文件的导出任务：剪辑的导出项，或先剪辑为 TS 再封装为其他容器的组合。
/// <see cref="Run"/> 按百分比报告进度，写出的独立音轨交给给定的宿主。
/// </summary>
internal sealed record ClipExportTask(string Label, string SourcePath, string OutputPath, bool NeedsFFmpeg,
    Func<AudioRebuildSideFiles, IProgress<double>?, CancellationToken, Task<ExportModifiers>> Run)
{
    /// <summary>
    /// 把剪辑 TS 顺序写入给定流的写出方式，可直接交给封装器，返回与 <see cref="Run"/> 相同的导出标记；
    /// 重建音轨时写入的是重组后的 TS，独立 FLAC 文件与 <see cref="Run"/> 一样交给给定的宿主。没有这种写出方式时为 null。
    /// </summary>
    public Func<Stream, AudioRebuildSideFiles, IProgress<double>?, CancellationToken, Task<ExportModifiers>>? WriteTransport
    {
        get;
        init;
    }

    /// <summary>
    /// 由封装器按源 PID 排除的轨道。<see cref="Run"/> 写出的 TS 已删去它们；<see cref="WriteTransport"/> 的字节流
    /// 不重建音轨时仍含这些 PID，在建立输出轨道时排除。重建音轨的任务在重组时已删去它们，为 null。
    /// </summary>
    public IReadOnlyList<int>? ExcludedPids => Plan?.MuxExcludedPids;

    /// <summary>剪辑的导出项；处理缺少的节目表时据此重新规划。先剪辑再封装为其他容器的任务为 null。</summary>
    public ClipExportJob? Job { get; init; }

    public ClipExportPlan? Plan => Job?.Plan;

    /// <summary>暂存独立 FLAC 或重放所需的工作目录，首次写入时才创建。</summary>
    public string? IntermediateDirectory { get; init; }

    public static ClipExportTask TsMerge(string label, TsClipMergeRequest request, AudioRebuildPlan? rebuild,
        IReadOnlyList<int>? excludedPids, TsOutputProcessing processing = TsOutputProcessing.None) =>
        From(label, ClipExportJob.Create(request, new ClipExportOptions(excludedPids ?? [])
        {
            CombineSegments = true, AudioRebuild = rebuild, OutputProcessing = processing
        }));

    public static ClipExportTask TsSingle(string label, string sourcePath, string outputPath, long start, long end,
        int? programId, int audioDelayMs, int? audioDelayProgramId, AudioRebuildPlan? rebuild, IReadOnlyList<int>? excludedPids,
        TsOutputProcessing processing = TsOutputProcessing.None) =>
        From(label, ClipExportJob.Create(new TsClipMergeRequest
        {
            SourcePath = sourcePath, OutputPath = outputPath, Ranges = [new(start, end, 0, 1)],
            ProgramId = programId, AudioOffset90k = AudioDelay.To90k(audioDelayMs),
            AudioDelayProgramId = audioDelayProgramId
        }, new ClipExportOptions(excludedPids ?? []) { AudioRebuild = rebuild, OutputProcessing = processing }));

    public static ClipExportTask Remux(string label, RemuxExportRequest request,
        TsOutputProcessing processing = TsOutputProcessing.None) =>
        From(label, ClipExportJob.Create(request, new ClipExportOptions([]) { OutputProcessing = processing }));

    public static ClipExportTask FrameAccurate(string label, FrameAccurateExportRequest request, AudioRebuildPlan? rebuild,
        IReadOnlyList<int>? excludedPids, TsOutputProcessing processing = TsOutputProcessing.None) =>
        From(label, ClipExportJob.Create(request, new ClipExportOptions(excludedPids ?? [])
        {
            AudioRebuild = rebuild, OutputProcessing = processing
        }));

    public static ClipExportTask From(string label, ClipExportJob job) =>
        new(label, job.Plan.SourcePath, job.OutputPath, job.NeedsFFmpeg,
            (sideFiles, progress, token) => job.ExecuteAsync(ExportProgress(progress), token, sideFiles: sideFiles))
        {
            Job = job,
            WriteTransport = job.Plan.CanWriteTransport
                ? (transport, sideFiles, progress, token) =>
                    job.WriteTransportAsync(transport, sideFiles, ExportProgress(progress), token)
                : null
        };

    /// <summary>换用另一个导出项，保留标签与工作目录；处理缺少的节目表后使用。</summary>
    public ClipExportTask WithJob(ClipExportJob job) => From(Label, job) with { IntermediateDirectory = IntermediateDirectory };

    private static ClipExportProgress ExportProgress(IProgress<double>? progress) => new()
    {
        Copy = progress is null ? null : (percent, _) => progress.Report(percent),
        Program = Percent<TsFilterProgress>(progress, value => value.Percent),
        Merge = Percent<TsClipMergeProgress>(progress, value => value.Percent),
        Remux = Percent<RemuxExportProgress>(progress, value => value.Percent),
        FrameAccurate = Percent<FrameAccurateExportProgress>(progress, value => value.Percent)
    };

    private static IProgress<T>? Percent<T>(IProgress<double>? progress, Func<T, double> select) =>
        progress is null ? null : new ImmediateProgress<T>(value => progress.Report(select(value)));

    /// <summary>
    /// 先剪辑为 TS、再封装为 <paramref name="container"/> 写到 <paramref name="outputPath"/>。
    /// TS 剪辑的字节流可以直接交给封装器，要删去的轨道在建立输出轨道时按源 PID 排除（重建音轨时在重组时删去），
    /// 结果与先写出 TS 再封装相同。AV3A 配置预读超出流式缓存后改为重放：使用目标旁的独占工作目录，
    /// 由本任务的 <see cref="Run"/> 写出已删去这些轨道的 TS 后再封装；没有直通写出方式的任务也这样写出。
    /// 须在 <see cref="ClipExportRunner"/> 中执行，由它管理中间文件。
    /// </summary>
    public ClipExportTask ThenRemux(string outputPath, string container)
    {
        var inner = this;
        return new ClipExportTask(inner.Label, inner.SourcePath, outputPath, true, async (sideFiles, progress, token) =>
        {
            var replay = false;
            if (inner.WriteTransport is { } write)
            {
                try
                {
                    var (direct, written) = await RemuxTransportAsync(inner.SourcePath, outputPath, container,
                        (transport, writeProgress, writeToken) => write(transport, sideFiles, writeProgress, writeToken),
                        inner.ExcludedPids, progress, token).ConfigureAwait(false);
                    return written | (direct.TracksExcluded ? ExportModifiers.TracksSelected : ExportModifiers.None);
                }
                catch (Av3aPrefixLimitException)
                {
                    token.ThrowIfCancellationRequested();
                    // 重放会重新生成独立 FLAC 文件，先撤回直通时写到一半的。
                    sideFiles.Discard();
                    replay = true;
                }
            }

            var access = ExportOutputOwnership.Current!;
            access.EnsureIntermediateDirectory(Path.GetDirectoryName(inner.OutputPath)!);
            access.TakeOverCleanup(inner.OutputPath);
            try
            {
                var modifiers = await inner.Run(sideFiles, progress is null ? null
                    : new ImmediateProgress<double>(percent => progress.Report(percent / 2)), token).ConfigureAwait(false);
                var service = new MediaMuxService();
                var remuxProgress = progress is null ? null
                    : new ImmediateProgress<MediaMuxProgress>(value => progress.Report(50 + value.Percent / 2));
                if (replay)
                {
                    await service.ExportTransportFileAsync(inner.OutputPath, outputPath, container, remuxProgress, token,
                        inner.ExcludedPids).ConfigureAwait(false);
                    return modifiers;
                }

                var source = await service.ProbeAsync(inner.OutputPath, token).ConfigureAwait(false);
                var tracks = MediaMuxDefaults.WholeFile(source);
                var unsupported = tracks.Where(track => !track.Stream.CanCopyTo(container))
                    .Select(track => $"#{track.Stream.Index} {track.Stream.Codec}").ToArray();
                if (unsupported.Length > 0)
                    throw new ClipExportPlanException(ClipExportPlanError.UnsupportedTracks, container,
                        string.Join(", ", unsupported));
                await service.ExportAsync(new MediaMuxRequest(outputPath, container, tracks, CopyOnly: true),
                    remuxProgress, token).ConfigureAwait(false);
                return modifiers;
            }
            finally
            {
                access.CleanUp(inner.OutputPath);
            }
        })
        {
            IntermediateDirectory = Path.GetDirectoryName(inner.OutputPath)!
        };
    }

    /// <summary>需要可定位的剪辑 TS 时使用目标目录中的临时路径。</summary>
    public static string TemporaryCutPath(string outputPath, string sourceTs) =>
        Path.Combine(Path.GetDirectoryName(outputPath)!, $".tscutter-cut-{Guid.NewGuid():N}", $"clip.{sourceTs}");

    /// <summary>剪辑 TS 经有界管道直接封装；返回封装结果与写出方报告的导出标记。</summary>
    private static async Task<(MediaMuxResult Mux, ExportModifiers Written)> RemuxTransportAsync(string sourcePath,
        string outputPath, string container, Func<Stream, IProgress<double>?, CancellationToken, Task<ExportModifiers>> write,
        IReadOnlyList<int>? excludedPids, IProgress<double>? progress, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 2 * 1024 * 1024, resumeWriterThreshold: 1024 * 1024,
            useSynchronizationContext: false));
        var written = ExportModifiers.None;
        MediaMuxResult result;
        var producing = Task.Run(ProduceAsync);
        try
        {
            using var input = pipe.Reader.AsStream(leaveOpen: true);
            result = await new MediaMuxService().ExportTransportAsync(sourcePath, outputPath, container, input, null, stop.Token,
                excludedPids).ConfigureAwait(false);
        }
        catch (FFmpegException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await pipe.Reader.CompleteAsync().ConfigureAwait(false);
            await producing.ConfigureAwait(false);
        }
        // 封装读到流结尾时写出方已经结束，标记在此之前已经取得。
        return (result, written);

        async Task ProduceAsync()
        {
            Exception? failure = null;
            try
            {
                using var output = pipe.Writer.AsStream(leaveOpen: true);
                written = await write(output, progress, stop.Token).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                failure = error;
            }
            finally
            {
                // 读取端在 EOF 前收到写入错误；封装提前失败时取消写入，释放反压阻塞。
                await pipe.Writer.CompleteAsync(failure).ConfigureAwait(false);
            }
        }
    }
}

/// <summary>在报告线程上直接执行回调，避免进度消息在任务结束后才送出。</summary>
internal sealed class ImmediateProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
