using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TSCutter.FFmpeg.Editing.Export;

internal sealed record ClipExportProgress
{
    public Action<double, long>? Copy { get; init; }
    public IProgress<TsFilterProgress>? Program { get; init; }
    public IProgress<TsClipMergeProgress>? Merge { get; init; }
    public IProgress<RemuxExportProgress>? Remux { get; init; }
    public IProgress<FrameAccurateExportProgress>? FrameAccurate { get; init; }
    /// <summary>片段开始前读取更早的字幕较慢时报告 true，读完报告 false。</summary>
    public IProgress<bool>? SubtitleLookback { get; init; }
}

/// <summary>执行已确定的导出路由，按规划接入音轨重建、轨道删除与输出处理。</summary>
internal static class ClipExportExecutor
{
    public static async Task<ExportModifiers> ExecuteAsync(ClipExportPlan plan, ClipExportProgress progress,
        CancellationToken token, ExportTsCheckSession? check = null, TsProgramTableRecovery? tables = null,
        AudioRebuildSideFiles? sideFiles = null)
    {
        if (plan.RemuxContainer is not null)
            return await RemuxAsync(plan, progress, token, check, tables, sideFiles).ConfigureAwait(false);
        var service = ExportModifiers.None;
        var output = await AudioRebuildExport.RunAsync(plan.SourcePath, plan.OutputPath, plan.AudioRebuild,
            plan.ExcludedPids, plan.OutputProcessing, check, async session =>
            {
                service = await WriteAsync(plan, progress, token, session, tables, null).ConfigureAwait(false);
            }, sideFiles, plan.AudioLanguages).ConfigureAwait(false);
        return service | output | plan.LanguageModifier;
    }

    /// <summary>剪出的 TS 经内存管道直接封装，同时交给检测会话；独立音轨文件由本方法或 <paramref name="sideFiles"/> 的宿主发布。</summary>
    private static async Task<ExportModifiers> RemuxAsync(ClipExportPlan plan, ClipExportProgress progress,
        CancellationToken token, ExportTsCheckSession? check, TsProgramTableRecovery? tables, AudioRebuildSideFiles? sideFiles)
    {
        if (plan.AudioRebuild is { } rebuild)
            ClipCutPlanning.CheckPcmContainer(rebuild, plan.RemuxContainer!, TsPacketLayout.Detect(plan.SourcePath, token).Extension);
        var side = sideFiles ?? new AudioRebuildSideFiles(plan.OutputPath);
        // 检测只看实际输出的轨道，此时先从剪辑流中删去排除的轨道；不检测时由封装器按 PID 排除。
        var strip = check is not null && plan.ExcludedPids.Count > 0;
        try
        {
            var (mux, written) = await ClipTransportRemuxer.RunAsync(plan.SourcePath, plan.OutputPath, plan.RemuxContainer!,
                (stream, subtitles, writeToken) => WriteTransportAsync(plan, stream, side, progress, writeToken, tables, strip, subtitles),
                ConfigurationWriter(plan, tables), strip ? null : plan.MuxExcludedPids, check,
                plan.AudioRebuild?.ReplacedPids, plan.AudioLanguages, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (sideFiles is null)
                side.Publish(token);
            return written | plan.LanguageModifier | (mux.TracksExcluded ? ExportModifiers.TracksSelected : ExportModifiers.None);
        }
        catch
        {
            if (sideFiles is null)
                side.Discard();
            throw;
        }
    }

    /// <summary>重新写出同一剪辑以查找轨道参数；照样重建音轨，使各轨道与正在封装的一致，但不写出独立音轨文件。</summary>
    internal static Func<Stream, CancellationToken, Task> ConfigurationWriter(ClipExportPlan plan, TsProgramTableRecovery? tables) =>
        (stream, token) => WriteTransportAsync(plan, stream, new AudioRebuildSideFiles(plan.OutputPath) { Discards = true },
            new ClipExportProgress(), token, tables);

    /// <param name="stripExcluded">写出的流中不含排除的轨道；为 false 时可能仍含它们，由封装器排除。</param>
    /// <param name="subtitles">封装方需要补写 PGS 字幕时不为 null，每个片段写出之前向它登记。</param>
    public static async Task<ExportModifiers> WriteTransportAsync(ClipExportPlan plan, Stream transport,
        AudioRebuildSideFiles sideFiles, ClipExportProgress progress, CancellationToken token, TsProgramTableRecovery? tables,
        bool stripExcluded = false, PgsClipSubtitles? subtitles = null)
    {
        if (!plan.CanWriteTransport)
            throw new InvalidOperationException("This export does not produce a transport stream.");
        // 仅选择轨道时由下游封装器按源 PID 排除；重建音轨时在重组流内排除。
        if (plan.AudioRebuild is not { HasWork: true } && !(stripExcluded && plan.ExcludedPids.Count > 0))
        {
            var service = await WriteAsync(plan, progress, token, null, tables, transport, subtitles).ConfigureAwait(false);
            return service | (plan.Route == ClipExportRoute.FrameAccurate && plan.ExcludedPids.Count > 0
                ? ExportModifiers.TracksSelected : ExportModifiers.None);
        }

        var modifiers = ExportModifiers.None;
        var output = await AudioRebuildExport.RunToStreamAsync(plan.SourcePath, plan.AudioRebuild, plan.ExcludedPids,
            sideFiles, transport, async stream =>
            {
                modifiers = await WriteAsync(plan, progress, token, null, tables, stream, subtitles).ConfigureAwait(false);
            }).ConfigureAwait(false);
        return modifiers | output;
    }

    private static async Task<ExportModifiers> WriteAsync(ClipExportPlan plan, ClipExportProgress progress,
        CancellationToken token, ExportTsCheckSession? check, TsProgramTableRecovery? tables, Stream? transport,
        PgsClipSubtitles? subtitles = null)
    {
        subtitles?.Lookback = progress.SubtitleLookback;
        switch (plan.Route)
        {
            case ClipExportRoute.FrameAccurate:
                return await new FrameAccurateExportService
                {
                    SubtitleLookback = progress.SubtitleLookback, SupplementsLateTables = plan.ProducesTs && !plan.KeepsSourceTables
                }.ExportAsync(plan.FrameAccurate!, progress.FrameAccurate,
                    token, check, tables, plan.UseRecoveredProgram, transport,
                    subtitles is null ? null : subtitles.BeginSegmentAt).ConfigureAwait(false);
            case ClipExportRoute.Remux:
                return await new RemuxExportService { SubtitleLookback = progress.SubtitleLookback }.ExportAsync(
                    plan.Remux!, progress.Remux, token, check).ConfigureAwait(false);
            case ClipExportRoute.Merge:
                var merged = await Task.Run(() => new TsClipMergeService().MergeAsync(plan.Transport!, progress.Merge, token,
                    plan.AddProgramTables, check, tables, transport,
                    subtitles is null ? null : subtitles.BeginSegment), token).ConfigureAwait(false);
                return merged.RewrittenVideoHeaders > 0 ? ExportModifiers.VideoOrderContinued : ExportModifiers.None;
            default:
                var range = plan.Transport!.Ranges[0];
                var start = range.StartPosition;
                var end = range.EndPosition;
                subtitles?.BeginSegment(start, 0);
                var copy = plan.Route switch
                {
                    ClipExportRoute.Program => Task.Run(() => new TsProgramClipExportService().ExportAsync(plan.SourcePath,
                        plan.OutputPath, start, end, plan.ProgramId!.Value, progress.Program, token, check, transport), token),
                    ClipExportRoute.RawCopy => TsClipCopyService.CopyRangeAsync(Path.GetFullPath(plan.SourcePath), plan.OutputPath,
                        start, end, progress.Copy, token, check),
                    _ => transport is null
                        ? TsClipCopyService.CopyAsync(plan.SourcePath, plan.OutputPath, start, end, progress.Copy, token, check)
                        : TsClipCopyService.CopyToAsync(plan.SourcePath, transport, start, end, progress.Copy, token)
                };
                await copy.ConfigureAwait(false);
                break;
        }
        return ExportModifiers.None;
    }
}
