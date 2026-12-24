using System;
using System.Collections.Generic;
using System.IO;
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
    IReadOnlyList<ClipSpan> Kept, IReadOnlyList<ClipSpan> Removed)
{
    /// <summary>
    /// 按工程导出时，剪辑实际采用的轨道、语言与音轨重建设置，见 <see cref="ProjectExportPlanner.AppliedSettings"/>；只供报告使用，
    /// 先剪辑再封装为其他容器时，<see cref="Task"/> 中没有这些设置。
    /// </summary>
    public ClipExportPlan? Applied { get; init; }
}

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
    /// 需要补写 PGS 字幕时另向给定的 <see cref="PgsClipSubtitles"/> 登记各片段。
    /// </summary>
    public Func<Stream, PgsClipSubtitles?, AudioRebuildSideFiles, IProgress<double>?, CancellationToken, Task<ExportModifiers>>? WriteTransport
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

    /// <summary>暂存独立 FLAC 的工作目录，首次写入时才创建。</summary>
    public string? IntermediateDirectory { get; init; }

    public static ClipExportTask TsMerge(string label, TsClipMergeRequest request, AudioRebuildPlan? rebuild,
        IReadOnlyList<int>? excludedPids, TsOutputProcessing processing = TsOutputProcessing.None,
        IReadOnlyDictionary<int, string>? audioLanguages = null) =>
        From(label, ClipExportJob.Create(request, new ClipExportOptions(excludedPids ?? [])
        {
            CombineSegments = true, AudioRebuild = rebuild, OutputProcessing = processing, AudioLanguages = audioLanguages
        }));

    public static ClipExportTask TsSingle(string label, string sourcePath, string outputPath, long start, long end,
        int? programId, int audioDelayMs, int? audioDelayProgramId, AudioRebuildPlan? rebuild, IReadOnlyList<int>? excludedPids,
        TsOutputProcessing processing = TsOutputProcessing.None, string? remuxContainer = null,
        IReadOnlyDictionary<int, string>? audioLanguages = null) =>
        From(label, ClipExportJob.Create(new TsClipMergeRequest
        {
            SourcePath = sourcePath, OutputPath = outputPath, Ranges = [new(start, end, 0, 1)],
            ProgramId = programId, AudioOffset90k = AudioDelay.To90k(audioDelayMs),
            AudioDelayProgramId = audioDelayProgramId
        }, new ClipExportOptions(excludedPids ?? [])
        {
            AudioRebuild = rebuild, OutputProcessing = processing, RemuxContainer = remuxContainer,
            AudioLanguages = audioLanguages
        }));

    public static ClipExportTask Remux(string label, RemuxExportRequest request,
        TsOutputProcessing processing = TsOutputProcessing.None) =>
        From(label, ClipExportJob.Create(request, new ClipExportOptions([]) { OutputProcessing = processing }));

    public static ClipExportTask FrameAccurate(string label, FrameAccurateExportRequest request, AudioRebuildPlan? rebuild,
        IReadOnlyList<int>? excludedPids, TsOutputProcessing processing = TsOutputProcessing.None,
        string? remuxContainer = null, IReadOnlyDictionary<int, string>? audioLanguages = null) =>
        From(label, ClipExportJob.Create(request, new ClipExportOptions(excludedPids ?? [])
        {
            AudioRebuild = rebuild, OutputProcessing = processing, RemuxContainer = remuxContainer,
            AudioLanguages = audioLanguages
        }));

    public static ClipExportTask From(string label, ClipExportJob job) =>
        new(label, job.Plan.SourcePath, job.OutputPath, job.NeedsFFmpeg,
            (sideFiles, progress, token) => job.ExecuteAsync(ExportProgress(progress), token, sideFiles: sideFiles))
        {
            Job = job,
            WriteTransport = job.Plan.CanWriteTransport
                ? (transport, subtitles, sideFiles, progress, token) =>
                    job.WriteTransportAsync(transport, sideFiles, ExportProgress(progress), token, subtitles)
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
        FrameAccurate = Percent<FrameAccurateExportProgress>(progress, value => value.Percent),
        SubtitleLookback = progress as IProgress<bool>
    };

    private static IProgress<T>? Percent<T>(IProgress<double>? progress, Func<T, double> select) =>
        progress is null ? null : new ImmediateProgress<T>(value => progress.Report(select(value)));

    /// <summary>
    /// 把剪辑 TS 封装为 <paramref name="container"/> 写到 <paramref name="outputPath"/>：剪辑的字节流直接交给封装器，不写中间文件；
    /// 要删去的轨道在建立输出轨道时按源 PID 排除，重建音轨时在重组时删去。只用于有 <see cref="WriteTransport"/> 的任务。
    /// 起点附近缺少节目表时先补上（见 <see cref="ClipExportJob.WithTablesForRemuxAsync"/>）。
    /// 独立 FLAC 文件暂存在本任务 <see cref="OutputPath"/> 所在的工作目录中。
    /// </summary>
    public ClipExportTask ThenRemux(string outputPath, string container)
    {
        if (WriteTransport is null)
            throw new InvalidOperationException("The cut cannot be written as a transport stream.");
        return new ClipExportTask(Label, SourcePath, outputPath, true, async (sideFiles, progress, token) =>
        {
            var job = Job is null ? null : await Job.WithTablesForRemuxAsync(token).ConfigureAwait(false);
            var inner = job is null || ReferenceEquals(job, Job) ? this : WithJob(job);
            var (result, written) = await ClipTransportRemuxer.RunAsync(inner.SourcePath, outputPath, container,
                (transport, subtitles, writeToken) => inner.WriteTransport!(transport, subtitles, sideFiles, progress, writeToken),
                inner.Plan is { } plan ? ClipExportExecutor.ConfigurationWriter(plan, inner.Job!.Tables) : null, inner.ExcludedPids, null,
                inner.Plan?.AudioRebuild?.ReplacedPids, inner.Plan?.AudioLanguages, token)
                .ConfigureAwait(false);
            return written | (inner.Plan?.LanguageModifier ?? ExportModifiers.None) | (result.TracksExcluded ? ExportModifiers.TracksSelected : ExportModifiers.None);
        })
        {
            IntermediateDirectory = Path.GetDirectoryName(OutputPath)!
        };
    }

    /// <summary>剪辑后再封装时剪辑任务的占位路径：不会写出这个文件，所在目录用作独立 FLAC 的工作目录。</summary>
    public static string TemporaryCutPath(string outputPath, string sourceTs) =>
        Path.Combine(Path.GetDirectoryName(outputPath)!, $".tscutter-cut-{Guid.NewGuid():N}", $"clip.{sourceTs}");
}

/// <summary>导出任务的进度：百分比，以及当前是否在读取片段开始前的字幕；两者各自更新，报告时沿用另一项最近的值。</summary>
internal sealed class ClipTaskProgress(Action<double, bool> report) : IProgress<double>, IProgress<bool>
{
    private double percent;
    private bool reading;

    public void Report(double value) => report(percent = value, reading);

    void IProgress<bool>.Report(bool value) => report(percent, reading = value);
}

/// <summary>在报告线程上直接执行回调，避免进度消息在任务结束后才送出。</summary>
internal sealed class ImmediateProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
