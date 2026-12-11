using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Processing;
using TSCutter.Core.TransportStream.Repair;
using System.Text.Json.Nodes;

namespace TSCutter.CLI;

internal static partial class Commands
{
    private const int RepairWriteBufferBytes = TsPacket.Size * 32_768;

    /// <summary>
    /// 用同一节目的其他录制修复参考源，使用与桌面端多源修复窗口相同的引擎和默认值：保留参考源全部轨道与节目信息，
    /// 分析时归一化时间轴，写出时修复时间轴。大段缺口只在 <paramref name="matchLargeGaps"/> 时匹配，
    /// 匹配后选用可完整或部分补齐的缺口。<paramref name="outputPath"/> 为 null 时只分析，不创建任何文件。
    /// 写出时先检查目标，结果写到目标目录中独占新建的临时文件，写出与复检都成功后才发布为目标
    /// （<paramref name="overwrite"/> 为 true 时替换已有文件，否则目标被抢先创建即失败）；
    /// 取消、失败或没有改善时只删除该临时文件，输入与已有文件保持不变。
    /// </summary>
    internal static async Task<int> RepairAsync(CLIText text, string referencePath, IReadOnlyList<string> donorPaths,
        string? outputPath, bool matchLargeGaps, JsonObject? json, CancellationToken token, bool overwrite = false, bool extendCoverage = false)
    {
        var status = new ProgressLine(text);
        referencePath = Path.GetFullPath(referencePath);
        string[] inputs = [referencePath, .. donorPaths.Select(Path.GetFullPath)];
        if (outputPath is not null)
        {
            outputPath = Path.GetFullPath(outputPath);
            if (RejectOutput(text, outputPath, inputs, overwrite) is { } rejected)
                return rejected;
        }
        // 输入不存在或不可读时在分析前给出文件错误。
        foreach (var input in inputs)
            await OpenSource(input).DisposeAsync();

        var service = new TsMultiSourceRepairService();
        TsMultiSourceAnalysisResult analysis;
        // 只有确实执行并完成了大段缺口匹配才算已匹配；指定开关但没有大段缺口时不运行匹配。
        var largeGapsMatched = false;
        try
        {
            analysis = await service.AnalyzeAsync(inputs, referencePath, normalizeTimeline: true,
                status.Enabled
                    ? new ImmediateProgress<TsMultiSourceProgress>(value => status.Report("analyze",
                        text.String_Repair_Progress_Analyze(value.SourceIndex + 1, value.SourceCount), value.Percent))
                    : null,
                cancellationToken: token, analyzeCoverage: extendCoverage);
            if (matchLargeGaps && analysis.LargeGaps.Count > 0)
            {
                status.End();
                await service.MatchLargeGapsAsync(analysis,
                    status.Enabled
                        ? new ImmediateProgress<TsMultiSourceProgress>(value => status.Report("match_gaps",
                            text.String_Repair_Progress_LargeGaps(value.SourceIndex + 1, value.SourceCount), value.Percent))
                        : null,
                    token);
                largeGapsMatched = true;
            }
        }
        finally
        {
            status.End();
        }

        // 未匹配时不写入任何大段缺口；匹配后与桌面端默认勾选一致，选用可完整或部分补齐的缺口。
        IReadOnlySet<long>? largeGaps = largeGapsMatched
            ? analysis.LargeGaps.Where(gap => gap.IsFullyRepairable || gap.IsPartiallyRepairable)
                .Select(gap => gap.ReferenceInsertOffset).ToHashSet()
            : null;
        var plan = service.BuildOutputPlan(analysis, analysis.Tracks.Select(track => track.ReferencePid).ToHashSet(),
            includeServiceInformation: true, largeGaps, repairTimelineOnOutput: true, extendCoverage);
        WriteRepairAnalysis(text, analysis, plan, largeGapsMatched, json);
        if (analysis.LargeGaps.Count > 0 && !matchLargeGaps)
            CLIConsole.Notice(text.String_Repair_LargeGapHint);
        if (outputPath is null)
            return ExitCodes.Success;

        if (plan.RepairedGapCount == 0 && plan.RepairedPesRegionCount == 0 && plan.RepairedLargeGapCount == 0 &&
            plan.Coverage is not { AddedDuration90k: > 0 })
        {
            CLIConsole.Warning(text.String_Repair_NothingToRepair);
            return ExitCodes.InvalidInput;
        }
        // 分析可能耗时较长，创建临时文件前再次确认目标仍可用。
        if (RejectOutput(text, outputPath, inputs, overwrite) is { } taken)
            return taken;

        var temporary = Path.Combine(Path.GetDirectoryName(outputPath)!, $".tscutter-repair-{Guid.NewGuid():N}.tmp");
        TsRepairOutputResult result;
        try
        {
            result = await WriteThroughTemporaryAsync(text, temporary, outputPath, async openOutput =>
            {
                try
                {
                    return await service.OutputAsync(plan, outputPath, openOutput,
                        status.Enabled
                            ? new ImmediateProgress<TsFilterProgress>(value =>
                                status.Report("write", text.String_Repair_Progress_Write, value.Percent))
                            : null,
                        token);
                }
                finally
                {
                    status.End();
                }
            }, overwrite);
        }
        catch (MediaOutputConflictException conflict)
        {
            CLIConsole.Error(ConflictMessage(text, conflict.Path, conflict.SameAsSource));
            return ExitCodes.FileError;
        }
        catch (TsRepairException exception)
        {
            CLIConsole.Error(exception switch
            {
                { Code: TsRepairErrorCode.NoImprovement, Arguments: [var before, var after] } =>
                    text.String_Repair_NoImprovement(before, after),
                { Code: TsRepairErrorCode.OutputIsSource } => text.String_Common_SameFile,
                { Code: TsRepairErrorCode.SourceChanged } => text.String_Repair_SourceChanged,
                { Code: TsRepairErrorCode.ReferenceChanged } => text.String_Repair_ReferenceChanged,
                _ => text.String_Repair_InvalidData
            });
            return exception.Code is TsRepairErrorCode.OutputIsSource or TsRepairErrorCode.SourceChanged or
                TsRepairErrorCode.ReferenceChanged
                ? ExitCodes.FileError
                : ExitCodes.InvalidInput;
        }

        if (json is not null)
        {
            json["errors_before"] = result.ReferenceErrorCount;
            json["errors_after"] = result.RemainingErrorCount;
            json["repaired_gaps"] = result.RepairedGapCount;
            json["repaired_regions"] = result.RepairedPesRegionCount;
            json["repaired_packets"] = result.RepairedPacketCount;
            json["repaired_long_gaps"] = result.RepairedLargeGapCount;
            json["repaired_long_gap_seconds"] = result.RepairedLargeGapDuration90k / 90_000.0;
            json["timeline_repaired"] = result.RepairedTimelineIssueCount;
            json["rewritten_pcr"] = result.RewrittenPcrCount;
            json["remaining_timeline_errors"] = result.RemainingTimelineErrorCount;
            json["output_bytes"] = new FileInfo(outputPath).Length;
            json["output"] = outputPath;
            return ExitCodes.Success;
        }

        WriteTextField(text.String_Repair_ErrorsBefore, Invariant(result.ReferenceErrorCount));
        WriteTextField(text.String_Repair_ErrorsAfter, Invariant(result.RemainingErrorCount));
        WriteTextField(text.String_Repair_RepairedGaps, Invariant(result.RepairedGapCount));
        WriteTextField(text.String_Repair_RepairedRegions, Invariant(result.RepairedPesRegionCount));
        WriteTextField(text.String_Repair_RepairedPackets, Invariant(result.RepairedPacketCount));
        WriteTextField(text.String_Repair_RepairedLargeGaps, Invariant(result.RepairedLargeGapCount));
        WriteTextField(text.String_Repair_RepairedLargeGapDuration,
            TsCheckEvent.FormatTime(result.RepairedLargeGapDuration90k / 90_000.0));
        WriteTextField(text.String_Repair_TimelineRepaired,
            Invariant(result.RepairedTimelineIssueCount));
        WriteTextField(text.String_Merge_RewrittenPcr, Invariant(result.RewrittenPcrCount));
        WriteTextField(text.String_Repair_RemainingTimelineErrors,
            Invariant(result.RemainingTimelineErrorCount));
        WriteTextField(text.String_Merge_OutputBytes, Invariant(new FileInfo(outputPath).Length));
        WriteTextField(text.String_Merge_Output, outputPath);
        return ExitCodes.Success;
    }

    /// <summary>
    /// 分析摘要：各来源的错误数，参考源中有问题的轨道及可修复数，大段缺口及匹配结果，
    /// 以及按当前选择写出时会补齐的缺口、替换的区域和补齐的大段缺口。
    /// </summary>
    private static void WriteRepairAnalysis(CLIText text, TsMultiSourceAnalysisResult analysis, TsRepairOutputPlan plan,
        bool largeGapsMatched, JsonObject? json)
    {
        if (json is not null)
        {
            json["reference"] = analysis.ReferenceSource.FilePath;
            json["sources"] = JsonRows(analysis.Sources.Select((source, index) => (source, index)), entry => new JsonObject
            {
                ["source"] = entry.index + 1,
                ["path"] = entry.source.FilePath,
                ["role"] = entry.source.IsReference ? "reference" : "donor",
                ["programs_found"] = entry.source.Catalog.Programs.Count > 0,
                ["continuity_errors"] = entry.source.ContinuityErrors,
                ["transport_errors"] = entry.source.TransportErrors,
                ["pes_size_errors"] = entry.source.PesSizeErrors
            });
            json["track_count"] = analysis.Tracks.Count;
            json["issues"] = analysis.TotalGapCount;
            json["repairable_issues"] = analysis.RepairableGapCount;
            json["tracks"] = JsonRows(analysis.Tracks.Where(item => item.IssueCount > 0)
                .OrderBy(item => item.ProgramNumber).ThenBy(item => item.ReferencePid), track => new JsonObject
            {
                ["pid"] = track.ReferencePid,
                ["issues"] = track.IssueCount,
                ["repairable"] = track.RepairableIssueCount
            });
            json["long_gaps_matched"] = largeGapsMatched;
            var firstPts = analysis.LargeGapTimelineStartPts90k;
            json["long_gaps"] = JsonRows(analysis.LargeGaps.OrderBy(item => item.ReferenceMissingStartPts90k), gap =>
            {
                var start = firstPts == long.MinValue ? 0 : Math.Max(0, (gap.ReferenceMissingStartPts90k - firstPts) / 90_000.0);
                var duration = gap.MissingDuration90k / 90_000.0;
                return new JsonObject
                {
                    ["start"] = start,
                    ["end"] = start + duration,
                    ["duration"] = duration,
                    ["tracks"] = gap.Tracks.Count,
                    ["result"] = !largeGapsMatched ? "pending" : gap.IsFullyRepairable ? "full" : gap.IsPartiallyRepairable ? "partial" : "none"
                };
            });
            json["timeline_issues"] = analysis.ReferenceSource.TimelineAnalysis?.RepairableIssueCount ?? 0;
            json["planned_gaps"] = plan.RepairedGapCount;
            json["planned_regions"] = plan.RepairedPesRegionCount;
            json["planned_long_gaps"] = plan.RepairedLargeGapCount;
            if (plan.Coverage is { } coverage)
            {
                json["coverage"] = new JsonObject
                {
                    ["added_head_seconds"] = coverage.AddedHead90k / 90_000.0,
                    ["added_tail_seconds"] = coverage.AddedTail90k / 90_000.0,
                    ["output_seconds"] = coverage.OutputDuration90k / 90_000.0,
                    ["spans"] = JsonRows(coverage.Spans, span => new JsonObject
                    {
                        ["source"] = span.SourcePath,
                        ["reference"] = span.IsReference,
                        ["start"] = span.StartPts90k / 90_000.0,
                        ["end"] = span.EndPts90k / 90_000.0
                    }),
                    ["uncovered_intervals"] = JsonRows(coverage.UncoveredIntervals, gap => new JsonObject
                    {
                        ["source"] = gap.SourcePath,
                        ["pid"] = gap.ReferencePid,
                        ["start"] = gap.StartPts90k / 90_000.0,
                        ["end"] = gap.EndPts90k / 90_000.0
                    }),
                    ["exclusions"] = JsonRows(coverage.ExcludedSources, pair => new JsonObject
                    {
                        ["path"] = pair.Key,
                        ["reason"] = pair.Value.ToString()
                    }),
                    ["sources"] = JsonRows(analysis.Coverage!.Sources, source => new JsonObject
                    {
                        ["path"] = source.SourcePath,
                        ["status"] = source.Exclusion.ToString()
                    })
                };
            }
            return;
        }

        WriteTextField(text.String_Repair_Reference_Label, analysis.ReferenceSource.FilePath);
        for (var index = 0; index < analysis.Sources.Count; index++)
        {
            var source = analysis.Sources[index];
            CLIConsole.Heading(text.String_Repair_Source(index + 1));
            WriteTextField("  " + text.String_Repair_Path, source.FilePath);
            WriteTextField("  " + text.String_Repair_Role, source.IsReference
                ? text.String_Repair_Role_Reference
                : text.String_Repair_Role_Donor);
            WriteTextField("  " + text.String_Repair_ProgramsFound,
                YesNo(text, source.Catalog.Programs.Count > 0));
            WriteTextField("  " + text.String_Repair_ContinuityErrors,
                Invariant(source.ContinuityErrors));
            WriteTextField("  " + text.String_Repair_TransportErrors,
                Invariant(source.TransportErrors));
            WriteTextField("  " + text.String_Repair_PesSizeErrors, Invariant(source.PesSizeErrors));
        }

        WriteTextField(text.String_Repair_Tracks, Invariant(analysis.Tracks.Count));
        WriteTextField(text.String_Repair_Issues, Invariant(analysis.TotalGapCount));
        WriteTextField(text.String_Repair_RepairableIssues, Invariant(analysis.RepairableGapCount));
        foreach (var track in analysis.Tracks.Where(item => item.IssueCount > 0)
                     .OrderBy(item => item.ProgramNumber).ThenBy(item => item.ReferencePid))
        {
            Console.WriteLine(text.String_Repair_TrackLine(Pid(track.ReferencePid), track.IssueCount, track.RepairableIssueCount));
        }

        WriteTextField(text.String_Repair_LargeGaps, Invariant(analysis.LargeGaps.Count));
        WriteTextField(text.String_Repair_LargeGapsMatched, YesNo(text, largeGapsMatched));
        var origin = analysis.LargeGapTimelineStartPts90k;
        foreach (var gap in analysis.LargeGaps.OrderBy(item => item.ReferenceMissingStartPts90k))
        {
            // 时间从参考源首个时间戳起算，与桌面端大段缺口列表一致。
            var start = origin == long.MinValue ? 0 : Math.Max(0, (gap.ReferenceMissingStartPts90k - origin) / 90_000.0);
            var duration = gap.MissingDuration90k / 90_000.0;
            var label = !largeGapsMatched
                ? CLIStyle.Paint(text.String_Repair_LargeGap_Pending, Tone.Muted)
                : gap.IsFullyRepairable
                    ? CLIStyle.Paint(text.String_Repair_LargeGap_Full, Tone.Success)
                    : gap.IsPartiallyRepairable
                        ? CLIStyle.Paint(text.String_Repair_LargeGap_Partial, Tone.Warning)
                        : CLIStyle.Paint(text.String_Repair_LargeGap_None, Tone.Error);
            Console.WriteLine(text.String_Repair_LargeGapLine(TsCheckEvent.FormatTime(start), TsCheckEvent.FormatTime(start + duration),
                    TsCheckEvent.FormatTime(duration), gap.Tracks.Count, label));
        }

        WriteTextField(text.String_Repair_TimelineIssues,
            Invariant(analysis.ReferenceSource.TimelineAnalysis?.RepairableIssueCount ?? 0));
        WriteTextField(text.String_Repair_PlannedGaps, Invariant(plan.RepairedGapCount));
        WriteTextField(text.String_Repair_PlannedRegions, Invariant(plan.RepairedPesRegionCount));
        WriteTextField(text.String_Repair_PlannedLargeGaps, Invariant(plan.RepairedLargeGapCount));
        if (plan.Coverage is { } coveragePlan)
        {
            Console.WriteLine(text.String_Repair_CoverageSummary(
                TsCheckEvent.FormatTime(coveragePlan.OutputDuration90k / 90_000.0),
                TsCheckEvent.FormatTime(coveragePlan.AddedHead90k / 90_000.0),
                TsCheckEvent.FormatTime(coveragePlan.AddedTail90k / 90_000.0)));
            foreach (var (path, reason) in coveragePlan.ExcludedSources)
                CLIConsole.Warning(text.String_Repair_CoverageExcluded(path, CoverageExclusionText(text, reason)));
            foreach (var gap in coveragePlan.UncoveredIntervals)
                CLIConsole.Warning(text.String_Repair_CoverageGap(gap.SourcePath, Pid(gap.ReferencePid),
                    TsCheckEvent.FormatTime((gap.EndPts90k - gap.StartPts90k) / 90_000.0)));
        }
    }

    private static string CoverageExclusionText(CLIText text, TsRepairCoverageExclusion reason) => reason switch
    {
        TsRepairCoverageExclusion.IncompleteTrackMapping => text.String_Repair_CoverageIncomplete,
        TsRepairCoverageExclusion.DamagedSource => text.String_Repair_CoverageDamaged,
        TsRepairCoverageExclusion.UnstableClock => text.String_Repair_CoverageClock,
        TsRepairCoverageExclusion.IndexLimit => text.String_Repair_CoverageLimit,
        _ => text.String_Repair_CoverageUnaligned
    };

    /// <summary>
    /// 经同目录临时文件写出新文件：<paramref name="write"/> 调用传入的打开函数时才以 CreateNew 独占创建临时文件，
    /// 创建成功后本次调用才负责清理它；写出返回后发布为 <paramref name="outputPath"/>（<paramref name="overwrite"/> 为 true 时替换已有文件），
    /// 发布成功即解除清理责任。
    /// 写出失败、取消、复检没有改善或目标已被其他进程占用时，只删除仍由本次负责的临时文件；
    /// 临时路径上原已存在的文件不属于本次调用，创建失败时保持不变。
    /// </summary>
    internal static async Task<T> WriteThroughTemporaryAsync<T>(CLIText text, string temporary, string outputPath,
        Func<Func<Stream>, Task<T>> write, bool overwrite = false)
    {
        string? owned = null;
        try
        {
            var result = await write(() =>
            {
                var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    RepairWriteBufferBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);
                owned = temporary;
                return stream;
            });
            if (owned is null)
                throw new InvalidOperationException("The output was not written.");
            OutputAccess(overwrite).PublishOutput(owned, outputPath, overwrite);
            owned = null;
            return result;
        }
        finally
        {
            if (owned is not null)
                DeleteTemporaryOutput(text, owned);
        }
    }

    /// <summary>删除本次创建的临时文件；删除失败时提示，不掩盖原始结果。</summary>
    private static void DeleteTemporaryOutput(CLIText text, string temporary)
    {
        try
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            CLIConsole.Warning(text.String_Common_PartialNotRemoved(exception.Message));
        }
    }
}
