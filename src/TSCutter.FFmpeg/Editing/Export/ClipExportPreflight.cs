using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TSCutter.FFmpeg.Editing.Export;

/// <summary>剪辑起点附近缺少节目表的导出项（在列表中的序号）与切点附近找到的节目表；查找出错时为 null。</summary>
internal sealed record MissingProgramTables(int Index, TsProgramTableRecovery? Recovery);

/// <summary>导出前检查的进度：已检查的项数、总项数与当前项的文件名。</summary>
internal readonly record struct ClipExportCheckProgress(int Done, int Total, string Name);

/// <summary>
/// 导出前的检查，桌面端与命令行共用：剪辑起点附近缺少节目表、帧精确剪辑的时间戳需要归一化、帧精确剪辑是否受支持。
/// 检查只读取来源，不写出任何文件；需要用户决定的处理由调用方询问后通过 <see cref="ClipExportJob"/> 应用。
/// </summary>
internal sealed class ClipExportPreflight
{
    private readonly List<(FrameAccurateExportRequest Request, FrameAccurateExportPreparation Preparation)> _preparations = [];

    /// <summary>
    /// 批量导出时单项读取出错不中止整批的错误类别：该项的错误留给导出时报告，其他项继续检查。
    /// </summary>
    internal static bool IsItemReadError(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or
            TsClipMergeException or FFmpegException or FrameAccurateExportException;

    /// <summary>
    /// 找出剪辑起点附近缺少完整节目表的导出项，并在切点前后查找可用的节目表。
    /// <paramref name="batch"/> 时单项读取出错不中止：尚未确认缺表的项跳过检查，经 <paramref name="skipped"/> 报告；
    /// 已确认缺表但查找节目表出错的项按找不回节目表处理，仍需用户决定。
    /// </summary>
    public async Task<IReadOnlyList<MissingProgramTables>> FindMissingProgramTablesAsync(IReadOnlyList<ClipExportJob> jobs,
        bool batch, Action<ClipExportCheckProgress>? progress, Action<ClipExportJob, Exception>? skipped,
        CancellationToken token)
    {
        var missing = new List<MissingProgramTables>();
        var recovered = new Dictionary<(string Path, long Start, int? Program), TsProgramTableRecovery>();
        for (var index = 0; index < jobs.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var job = jobs[index];
            var name = DisplayName(job);
            progress?.Invoke(new(index, jobs.Count, name));
            var confirmed = false;
            try
            {
                if (await FindMissingCutAsync(job, token).ConfigureAwait(false) is { } cut)
                {
                    confirmed = true;
                    var key = (Path.GetFullPath(job.Plan.SourcePath), cut.Position, cut.Program);
                    if (!recovered.TryGetValue(key, out var recovery))
                    {
                        recovery = await TsExportProgramTableProbe.InspectNearCutAsync(job.Plan.SourcePath, cut.Position,
                            cut.Program, token).ConfigureAwait(false);
                        recovered.Add(key, recovery);
                    }
                    missing.Add(new(index, recovery));
                }
            }
            catch (Exception exception) when (batch && !token.IsCancellationRequested && IsItemReadError(exception))
            {
                // 已确认缺表的项即使找不到节目表也保留，避免未经确认直接导出。
                if (confirmed)
                    missing.Add(new(index, null));
                else
                    skipped?.Invoke(job, exception);
            }
            progress?.Invoke(new(index + 1, jobs.Count, name));
        }
        token.ThrowIfCancellationRequested();
        return missing;
    }

    /// <summary>
    /// 剪辑起点附近缺少节目表时返回第一个片段的起点与当前节目；节目表完整、可以改从切点前面的节目表开始复制，
    /// 或这类导出不检查时返回 null。
    /// </summary>
    private async Task<(long Position, int? Program)?> FindMissingCutAsync(ClipExportJob job, CancellationToken token)
    {
        if (!job.ChecksProgramTables || await FindCutWithoutTablesAsync(job, token).ConfigureAwait(false) is not { } cut)
            return null;
        return job.Plan.Route == ClipExportRoute.Copy && await TsExportProgramTableProbe.FindTablesBeforeAsync(
            job.Plan.SourcePath, cut.Position, token).ConfigureAwait(false) is not null ? null : cut;
    }

    /// <summary>
    /// 单段复制的起点后 <paramref name="probeBytes"/> 字节内缺少节目表、而切点前面紧挨着完整的一组时，返回这组节目表的位置：
    /// 从那里开始复制，输出仍是来源中连续的一段，不需要补充。其他情况或读取出错时返回 null。
    /// </summary>
    internal async Task<long?> FindTablesBeforeCutAsync(ClipExportJob job, CancellationToken token, int probeBytes)
    {
        if (job.Plan.Route != ClipExportRoute.Copy)
            return null;
        try
        {
            return await FindCutWithoutTablesAsync(job, token, probeBytes).ConfigureAwait(false) is { } cut
                ? await TsExportProgramTableProbe.FindTablesBeforeAsync(job.Plan.SourcePath, cut.Position, token)
                    .ConfigureAwait(false)
                : null;
        }
        catch (Exception exception) when (!token.IsCancellationRequested && IsItemReadError(exception))
        {
            return null;
        }
    }

    /// <summary>
    /// 写出之前，起点后的 <paramref name="probeBytes"/> 字节内缺少节目表时在切点前后查找；节目表完整、找不到或读取出错时
    /// 返回 null，读取错误留给导出时报告。
    /// </summary>
    internal async Task<TsProgramTableRecovery?> RecoverTablesAsync(ClipExportJob job, CancellationToken token,
        int probeBytes = TsExportProgramTableProbe.MaximumProbeBytes)
    {
        try
        {
            return await FindCutWithoutTablesAsync(job, token, probeBytes).ConfigureAwait(false) is { } cut
                ? await TsExportProgramTableProbe.InspectNearCutAsync(job.Plan.SourcePath, cut.Position, cut.Program, token)
                    .ConfigureAwait(false)
                : null;
        }
        catch (Exception exception) when (!token.IsCancellationRequested && IsItemReadError(exception))
        {
            return null;
        }
    }

    /// <param name="probeBytes">只用于 TS 剪辑请求；帧精确剪辑的准备固定检查 <see cref="TsExportProgramTableProbe.MaximumProbeBytes"/>。</param>
    private async Task<(long Position, int? Program)?> FindCutWithoutTablesAsync(ClipExportJob job, CancellationToken token,
        int probeBytes = TsExportProgramTableProbe.MaximumProbeBytes)
    {
        var plan = job.Plan;
        if (plan.Route == ClipExportRoute.FrameAccurate)
        {
            var preparation = await PrepareAsync(plan.FrameAccurate!, token).ConfigureAwait(false);
            return preparation.MissingProgramTablePosition is { } position ? (position, preparation.ProgramId) : null;
        }

        var request = plan.Transport!;
        if (plan.Route == ClipExportRoute.Copy)
        {
            // 单片段按原字节复制。录制中途丢字节后，两个有效切点之间可能相差非整包。
            var range = request.Ranges[0];
            if (await TsExportProgramTableProbe.HasTablesAsync(request.SourcePath, range.StartPosition,
                    range.EndPosition, token, probeBytes).ConfigureAwait(false))
                return null;
            return (range.StartPosition, request.AudioDelayProgramId ?? job.CurrentProgramId);
        }
        if (await TsExportProgramTableProbe.HasTablesAsync(request, token, probeBytes).ConfigureAwait(false))
            return null;
        // 与写出时相同的排序、合并与包对齐规则确定第一个片段的起点。
        await using var input = MediaFileUtil.OpenRead(request.SourcePath);
        var start = request.Ranges.Count == 0 ? 0 : Math.Max(0, request.Ranges.Min(range => range.StartPosition));
        var layout = TsPacketLayout.Detect(input, token, start);
        var ranges = TsClipMerger.NormalizeRanges(request.Ranges, input.Length, layout);
        if (ranges.Count == 0)
            throw new TsClipMergeException(TsClipMergeErrorCode.InvalidRange);
        return (ranges[0].StartPosition, request.AudioDelayProgramId ?? job.CurrentProgramId);
    }

    /// <summary>
    /// 帧精确剪辑中时间戳需要归一化才能写出的来源。<paramref name="batch"/> 时单项读取出错不中止，
    /// 经 <paramref name="skipped"/> 报告后继续检查其他项。
    /// </summary>
    public async Task<IReadOnlyList<string>> FindTimestampNormalizationSourcesAsync(IReadOnlyList<ClipExportJob> jobs,
        bool batch, Action<ClipExportJob, Exception>? skipped, CancellationToken token)
    {
        var sources = new HashSet<string>(MediaFileUtil.PathComparer);
        var found = new List<string>();
        foreach (var job in jobs)
        {
            token.ThrowIfCancellationRequested();
            if (job.Plan.FrameAccurate is not { } request)
                continue;
            var source = request.Segments[0].SourcePath;
            if (sources.Contains(source))
                continue;
            try
            {
                if ((await PrepareAsync(request, token).ConfigureAwait(false)).NeedsTimestampNormalization && sources.Add(source))
                    found.Add(source);
            }
            catch (Exception exception) when (batch && !token.IsCancellationRequested && IsItemReadError(exception))
            {
                skipped?.Invoke(job, exception);
            }
        }
        token.ThrowIfCancellationRequested();
        return found;
    }

    /// <summary>帧精确剪辑的编码与输出容器是否受支持；不受支持时在写出前报告。</summary>
    public static FrameAccurateSupport CheckFrameAccurateSupport(FrameAccurateExportRequest request, CancellationToken token)
    {
        var first = request.Segments[0];
        using var input = first.Settings.Disc is { } disc
            ? InterruptibleInputFormatContext.Open(disc, () => token.IsCancellationRequested)
            : MediaInputFile.Open(first.SourcePath, () => token.IsCancellationRequested);
        input.LoadStreamInfo();
        return FrameAccurateExportService.CheckSupport(input, first.Settings.VideoIndex, first.Settings.StreamIndices,
            first.Settings.Container);
    }

    /// <summary>切点、来源与输出格式相同的帧精确剪辑复用同一次准备（目标路径可在准备之后选择）。</summary>
    private async Task<FrameAccurateExportPreparation> PrepareAsync(FrameAccurateExportRequest request, CancellationToken token)
    {
        foreach (var (previous, preparation) in _preparations)
            if (previous.Segments.Count == request.Segments.Count && previous.Segments.Zip(request.Segments).All(pair =>
                    MediaFileUtil.PathsEqual(pair.First.SourcePath, pair.Second.SourcePath) &&
                    pair.First.StartPts == pair.Second.StartPts && pair.First.EndPts == pair.Second.EndPts &&
                    pair.First.EndExclusive == pair.Second.EndExclusive &&
                    pair.First.Settings.VideoIndex == pair.Second.Settings.VideoIndex &&
                    pair.First.Settings.Container == pair.Second.Settings.Container &&
                    pair.First.Settings.Disc == pair.Second.Settings.Disc))
                return preparation;
        var result = await new FrameAccurateExportService().PrepareAsync(request, token).ConfigureAwait(false);
        _preparations.Add((request, result));
        return result;
    }

    /// <summary>进度中显示的名称：目标还未选择时用来源文件名。</summary>
    private static string DisplayName(ClipExportJob job) =>
        Path.GetFileName(string.IsNullOrEmpty(job.OutputPath) ? job.Plan.SourcePath : job.OutputPath);
}
