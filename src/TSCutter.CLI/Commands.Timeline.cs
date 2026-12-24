using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Repair;
using System.Text.Json.Nodes;

namespace TSCutter.CLI;

internal static partial class Commands
{
    /// <summary>
    /// 分析并修复单个 188 字节 TS 的时间轴，使用与桌面端时间轴修复窗口相同的引擎：
    /// 写出时修复 PCR，默认（与桌面端一致）同时修正受影响流的 PTS/DTS，<paramref name="pcrOnly"/> 时只修正 PCR。
    /// <paramref name="outputPath"/> 为 null 时只分析，不创建任何文件。没有可修复的问题时不写出，返回输入无效。
    /// 写出时结果先写到目标目录中独占新建的临时文件，完成后发布为目标（<paramref name="overwrite"/> 为 true 时替换已有文件）；
    /// 失败、取消或不覆盖时目标被抢先创建，只删除该临时文件。
    /// </summary>
    internal static async Task<int> TimelineAsync(CLIText text, string inputPath, string? outputPath, bool pcrOnly,
        JsonObject? json, CancellationToken token, bool overwrite = false)
    {
        inputPath = Path.GetFullPath(inputPath);
        if (outputPath is not null)
        {
            outputPath = Path.GetFullPath(outputPath);
            if (RejectOutput(text, outputPath, [inputPath], overwrite) is { } rejected)
                return rejected;
        }
        // 输入不存在或不可读时在分析前给出文件错误：只打开后立即关闭，不读取内容。
        await OpenSource(inputPath).DisposeAsync();

        var status = new ProgressLine(text);
        var service = new TsTimelineRepairService();
        try
        {
            TsTimelineRepairAnalysis analysis;
            try
            {
                analysis = await service.AnalyzeAsync(inputPath, null,
                    status.Enabled
                        ? new ImmediateProgress<TsTimelineRepairProgress>(value =>
                            status.Report("analyze", text.String_Timeline_Progress_Analyze, value.Percent))
                        : null,
                    token);
            }
            finally
            {
                status.End();
            }
            WriteTimelineAnalysis(text, analysis, json);
            if (outputPath is null)
                return ExitCodes.Success;

            if (analysis.RepairableIssueCount == 0)
            {
                CLIConsole.Warning(text.String_Timeline_NothingToRepair);
                return ExitCodes.InvalidInput;
            }
            // 分析可能耗时较长，创建临时文件前再次确认目标仍可用。
            if (RejectOutput(text, outputPath, [inputPath], overwrite) is { } taken)
                return taken;

            var temporary = Path.Combine(Path.GetDirectoryName(outputPath)!, $".tscutter-timeline-{Guid.NewGuid():N}.tmp");
            TsTimelineRepairResult result;
            try
            {
                result = await WriteThroughTemporaryAsync(text, temporary, outputPath, async openOutput =>
                {
                    try
                    {
                        return await service.RepairAsync(analysis, outputPath, openOutput, synchronizePtsDts: !pcrOnly,
                            status.Enabled
                                ? new ImmediateProgress<TsTimelineRepairProgress>(value =>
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

            if (json is not null)
            {
                json["mode"] = pcrOnly ? "pcr-only" : "pcr-and-timestamps";
                json["repaired_issues"] = result.RepairedIssueCount;
                json["rewritten_pcr"] = result.RewrittenPcrCount;
                json["rewritten_timestamps"] = result.RewrittenTimestampCount;
                json["remaining_pcr_errors"] = result.RemainingPcrErrorCount;
                json["remaining_pcr_warnings"] = result.RemainingPcrWarningCount;
                json["output_bytes"] = new FileInfo(outputPath).Length;
                json["output"] = outputPath;
                return ExitCodes.Success;
            }

            WriteTextField(text.String_Timeline_Repair, pcrOnly
                ? text.String_Timeline_Repair_PcrOnly
                : text.String_Timeline_Repair_PcrAndTimestamps);
            WriteTextField(text.String_Timeline_RepairedIssues, Invariant(result.RepairedIssueCount));
            WriteTextField(text.String_Merge_RewrittenPcr, Invariant(result.RewrittenPcrCount));
            WriteTextField(text.String_Timeline_RewrittenTimestamps,
                Invariant(result.RewrittenTimestampCount));
            WriteTextField(text.String_Timeline_RemainingPcrErrors,
                Invariant(result.RemainingPcrErrorCount));
            WriteTextField(text.String_Timeline_RemainingPcrWarnings,
                Invariant(result.RemainingPcrWarningCount));
            WriteTextField(text.String_Merge_OutputBytes, Invariant(new FileInfo(outputPath).Length));
            WriteTextField(text.String_Merge_Output, outputPath);
            return ExitCodes.Success;
        }
        catch (TsTimelineRepairException exception)
        {
            CLIConsole.Error(exception switch
            {
                { Code: TsTimelineRepairErrorCode.OutputMatchesSource } => text.String_Common_SameFile,
                { Code: TsTimelineRepairErrorCode.SourceChanged } => text.String_Timeline_SourceChanged,
                { Code: TsTimelineRepairErrorCode.SyncLost, Arguments: [long packet] } => text.String_Timeline_SyncLost(packet),
                _ => text.String_Transport_Layout_NoSync
            });
            return exception.Code is TsTimelineRepairErrorCode.OutputMatchesSource or TsTimelineRepairErrorCode.SourceChanged
                ? ExitCodes.FileError
                : ExitCodes.InvalidInput;
        }
    }

    /// <summary>
    /// 分析摘要：问题总数、可修复数、修复是否涉及流时间戳，以及每个问题的类别、PCR PID、区间（时间与包序号）、
    /// 修正量、是否可修复与是否影响 PTS/DTS，之后列出按可能的内容缺失保留的向前跳变。时间与桌面端一致，是修正后时间线上的位置，
    /// 从该 PCR PID 的首个 PCR 起算；持续到文件结尾的问题结束包记为 eof。
    /// </summary>
    private static void WriteTimelineAnalysis(CLIText text, TsTimelineRepairAnalysis analysis, JsonObject? json)
    {
        if (json is not null)
        {
            json["issues"] = analysis.Issues.Count;
            json["repairable_issues"] = analysis.RepairableIssueCount;
            json["timestamp_corrections"] = analysis.HasTimestampCorrections;
            json["events"] = JsonRows(analysis.Issues.OrderBy(item => item.StartPacket).ThenBy(item => item.PcrPid), issue => new JsonObject
            {
                ["kind"] = issue.Kind switch
                {
                    TsTimelineIssueKind.TemporaryPcrOffset => "temporary-pcr-offset",
                    TsTimelineIssueKind.GradualPcrDrift => "gradual-pcr-drift",
                    _ => "persistent-clock-discontinuity"
                },
                ["pcr_pid"] = issue.PcrPid,
                ["start"] = JsonSeconds(issue.StartTimeSeconds),
                ["end"] = JsonSeconds(issue.EndTimeSeconds),
                ["start_packet"] = issue.StartPacket,
                ["end_packet"] = issue.EndPacket == long.MaxValue ? (long?)null : issue.EndPacket,
                ["correction"] = JsonSeconds(issue.CorrectionSeconds),
                ["repairable"] = issue.IsRepairable,
                ["timestamps"] = issue.AffectsStreamTimestamps
            });
            json["kept_gaps"] = JsonRows(analysis.KeptGaps.OrderBy(item => item.PacketIndex).ThenBy(item => item.PcrPid), gap => new JsonObject
            {
                ["pcr_pid"] = gap.PcrPid,
                ["time"] = JsonSeconds(gap.TimeSeconds),
                ["packet"] = gap.PacketIndex,
                ["gap"] = JsonSeconds(gap.GapSeconds)
            });
            return;
        }

        WriteTextField(text.String_Timeline_Issues, Invariant(analysis.Issues.Count));
        WriteTextField(text.String_Timeline_RepairableIssues, Invariant(analysis.RepairableIssueCount));
        WriteTextField(text.String_Timeline_TimestampCorrections,
            YesNo(text, analysis.HasTimestampCorrections));
        foreach (var issue in analysis.Issues.OrderBy(item => item.StartPacket).ThenBy(item => item.PcrPid))
        {
            var label = issue.Kind switch
            {
                TsTimelineIssueKind.TemporaryPcrOffset => text.String_Timeline_Kind_TemporaryOffset,
                TsTimelineIssueKind.GradualPcrDrift => text.String_Timeline_Kind_GradualDrift,
                _ => text.String_Timeline_Kind_PersistentDiscontinuity
            };
            Console.WriteLine(text.String_Timeline_IssueLine(CLIStyle.Paint(label, Tone.Warning), Pid(issue.PcrPid), TsCheckEvent.FormatTime(issue.StartTimeSeconds),
                    TsCheckEvent.FormatTime(issue.EndTimeSeconds),
                    issue.CorrectionSeconds.ToString("+0.000;-0.000;0.000", CultureInfo.InvariantCulture),
                    YesNo(text, issue.IsRepairable), YesNo(text, issue.AffectsStreamTimestamps)));
        }
        if (analysis.KeptGaps.Count == 0)
            return;
        WriteTextField(text.String_Timeline_KeptGaps, Invariant(analysis.KeptGaps.Count));
        foreach (var gap in analysis.KeptGaps.OrderBy(item => item.PacketIndex).ThenBy(item => item.PcrPid))
            Console.WriteLine(text.String_Timeline_KeptGapLine(CLIStyle.Paint(text.String_Timeline_Kind_KeptGap, Tone.Warning),
                Pid(gap.PcrPid), TsCheckEvent.FormatTime(gap.TimeSeconds),
                gap.GapSeconds.ToString("+0.000", CultureInfo.InvariantCulture)));
    }
}
