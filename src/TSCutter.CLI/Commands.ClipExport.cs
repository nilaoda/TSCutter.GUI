using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Editing;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Editing.AudioRebuild;
using TSCutter.FFmpeg.Editing.Export;
using System.Text.Json.Nodes;

namespace TSCutter.CLI;

/// <summary>
/// TS 剪辑起点附近缺少完整节目表（PAT/PMT）时的处理。Auto 与桌面端提示的默认按钮相同：能补充时补充节目表，
/// 否则能仅导出当前节目时这样导出，都不行时原样导出；其余四个对应桌面端导出前的选择：
/// 原样导出、补充节目表、仅导出当前节目、取消。
/// </summary>
internal enum MissingTablesMode { Auto, Keep, Supplement, CurrentProgram, Stop }

internal static partial class Commands
{
    private const int ClipReadBufferBytes = TsPacket.Size * 4096;

    /// <summary>TS 输出处理的标志、对应的命令行选项与 JSON 中的名称。</summary>
    internal static readonly (TsOutputProcessing Flag, string Option, string Key)[] ProcessingOptions =
    [
        (TsOutputProcessing.ZeroStartTime, "--zero-start-time", "zero_start_time"),
        (TsOutputProcessing.RemoveNullPackets, "--remove-null-packets", "remove_null_packets"),
        (TsOutputProcessing.RemoveStuffingPackets, "--remove-stuffing-packets", "remove_stuffing_packets")
    ];

    /// <summary>
    /// TS 输出处理只用于 TS 与 M2TS 输出，去除纯填充包只用于 188 字节包的 TS；不适用时返回说明，适用或未指定时返回 null。
    /// </summary>
    private static string? OutputProcessingError(CLIText text, TsOutputProcessing processing, string container)
    {
        try
        {
            ClipCutPlanning.CheckOutputProcessing(processing, container);
            return null;
        }
        catch (ClipExportPlanException plan)
        {
            return PlanFailure(text, plan).Message;
        }
    }

    private static string ProcessingOption(TsOutputProcessing flag) =>
        ProcessingOptions.First(entry => entry.Flag == flag).Option;

    private static JsonArray JsonProcessing(TsOutputProcessing processing) =>
        JsonRows(ProcessingOptions.Where(entry => processing.HasFlag(entry.Flag)), entry => entry.Key);

    private static IEnumerable<string> ProcessingLabels(CLIText text, TsOutputProcessing processing) =>
        ProcessingOptions.Where(entry => processing.HasFlag(entry.Flag)).Select(entry => entry.Flag switch
        {
            TsOutputProcessing.ZeroStartTime => text.String_Cut_ProcessingZeroStartTime,
            TsOutputProcessing.RemoveNullPackets => text.String_Cut_ProcessingNullPackets,
            _ => text.String_Cut_ProcessingStuffingPackets
        });

    /// <summary>
    /// 写出前预检全部任务（目标不能与任一来源或工程文件相同、不能重复，不覆盖时不能已存在），通过后按顺序执行，
    /// 见 <see cref="ClipExportRunner"/>；进度写到标准错误，无法删除而留下的文件在标准错误上说明。
    /// 返回成功完成的任务数；失败时抛出原异常，由调用方按类别输出诊断。
    /// </summary>
    internal static async Task<int> RunClipTasksAsync(CLIText text, IReadOnlyList<ClipExportTask> tasks,
        IReadOnlyList<string> protectedPaths, string? ffmpegRoot, bool ffmpegLoaded, JsonObject? json, CancellationToken token,
        Action<ExportModifiers, IReadOnlyList<string>>? completed = null, bool overwrite = false)
    {
        var status = new ProgressLine(text);
        var result = await ClipExportRunner.RunAsync(tasks, new ClipExportRunOptions
        {
            Overwrite = overwrite,
            ProtectedPaths = protectedPaths,
            EnsureFFmpeg = ffmpegLoaded ? null : new FFmpegLoader(text, ffmpegRoot).Ensure,
            Progress = index => status.Enabled
                ? new ClipTaskProgress((percent, readingSubtitles) => status.Report("export",
                    text.String_Export_Progress(index + 1, tasks.Count, Path.GetFileName(tasks[index].OutputPath)), percent,
                    readingSubtitles ? text.String_Progress_ReadingSubtitles : null))
                : null,
            ItemEnded = _ => status.End(),
            Completed = (_, modifiers, published) => completed?.Invoke(modifiers, published),
            Retained = path => CLIConsole.Notice(text.String_Common_OutputRetained(path))
        }, token).ConfigureAwait(false);

        // 失败即停：前 done 项已完成，第 done 项失败或被取消，其余未执行。
        var done = result.Succeeded;
        var failure = result.Items.FirstOrDefault(item => item.Status == ClipExportItemStatus.Failed)?.Error;
        if (failure is null && !result.Cancelled)
            return done;
        if (tasks.Count > 1)
            WriteTaskSummary(text, tasks, done, done, json);
        if (failure is not null)
            ExceptionDispatchInfo.Throw(failure);
        throw new OperationCanceledException(token);
    }

    /// <summary>需要时加载 FFmpeg；加载不了时诊断已经输出，抛出只带退出码的 <see cref="ClipPlanException"/>。</summary>
    private sealed class FFmpegLoader(CLIText text, string? ffmpegRoot)
    {
        public bool Loaded { get; private set; }

        public void Ensure()
        {
            if (Loaded)
                return;
            if (LoadFFmpeg(text, ffmpegRoot) is { } unavailable)
                throw new ClipPlanException(null, unavailable);
            Loaded = true;
        }
    }

    /// <summary>多项任务中途失败或取消时，列出已完成、失败与未执行的项目（写到标准输出）。</summary>
    private static void WriteTaskSummary(CLIText text, IReadOnlyList<ClipExportTask> tasks, int done, int failed, JsonObject? json)
    {
        if (json is not null)
        {
            json["items"] = JsonRows(tasks.Select((task, index) => (task, index)), entry => new JsonObject
            {
                ["index"] = entry.index + 1,
                ["state"] = entry.index < done ? "done" : entry.index == failed ? "failed" : "skipped",
                ["output"] = entry.task.OutputPath,
                ["output_processing"] = JsonProcessing(entry.task.Plan?.OutputProcessing ?? TsOutputProcessing.None)
            });
            return;
        }

        for (var index = 0; index < tasks.Count; index++)
        {
            var state = index < done ? "done" : index == failed ? "failed" : "skipped";
            var label = state switch
            {
                "done" => CLIStyle.Paint(text.String_Export_StateDone, Tone.Success),
                "failed" => CLIStyle.Paint(text.String_Export_StateFailed, Tone.Error),
                _ => CLIStyle.Paint(text.String_Export_StateSkipped, Tone.Muted)
            };
            Console.WriteLine(text.String_Export_ItemLine(index + 1, label, tasks[index].OutputPath));
        }
    }

    /// <summary>剪辑导出的诊断：返回本地化说明与退出码；不属于剪辑导出的异常返回 null，交给通用处理。</summary>
    internal static (string Message, int ExitCode)? DescribeClipFailure(CLIText text, Exception exception, string container = "") =>
        exception is not (ClipPlanException or ClipExportPlanException) &&
        DescribeRemuxFailure(text, container, exception) is { } muxFailure ? muxFailure : exception switch
    {
        ClipPlanException plan => (plan.Message, plan.ExitCode),
        ClipExportPlanException plan => PlanFailure(text, plan),
        OutputRetainedException retained => (text.String_Common_FileError(text.String_Common_OutputRetained(retained.Path)),
            ExitCodes.FileError),
        MediaOutputConflictException conflict => (ConflictMessage(text, conflict.Path, conflict.SameAsSource), ExitCodes.FileError),
        OutputDirectoryNotFoundException missing => (text.String_Common_OutputDirectoryMissing(missing.OutputDirectory),
            ExitCodes.FileError),
        AudioRebuildFailedException failed => (text.String_Export_AudioRebuildFailed(failed.InnerException!.Message), ExitCodes.InvalidInput),
        FrameAccurateExportException frame => (frame.Code switch
        {
            FrameAccurateExportError.Unsupported => text.String_Cut_FrameAccurateUnsupported(SupportText(text, frame.Support)),
            FrameAccurateExportError.SourceChanged => text.String_Export_SourceChanged,
            FrameAccurateExportError.AudioRebuildWithDtsCorrection => text.String_Cut_AudioRebuildWithDtsCorrection,
            FrameAccurateExportError.AudioRebuildRequiresNativeTs => text.String_Cut_AudioRebuildRequiresNativeTs,
            FrameAccurateExportError.SameFile => text.String_Common_SameFile,
            FrameAccurateExportError.FrameNotFound or FrameAccurateExportError.NoRandomAccessPoint =>
                text.String_Cut_FrameNotFound(frame.Detail),
            _ => text.String_Export_ExportFailed(frame.Message)
        }, frame.Code is FrameAccurateExportError.SourceChanged or FrameAccurateExportError.SameFile
            ? ExitCodes.FileError : ExitCodes.InvalidInput),
        RemuxExportException remux => (remux.Code switch
        {
            RemuxExportError.SourceChanged => text.String_Export_SourceChanged,
            RemuxExportError.SameFile => text.String_Common_SameFile,
            RemuxExportError.UnsafeGop => remux.UsableStarts.Count == 0 ? text.String_Export_UnsafeStart
                : text.String_Export_UnsafeStart + Environment.NewLine +
                  text.String_Export_UsableStarts(string.Join(" / ", remux.UsableStarts.Select(TsCheckEvent.FormatTime))),
            _ => text.String_Export_ExportFailed($"{remux.Code}: {remux.Message}".TrimEnd(' ', ':'))
        }, remux.Code is RemuxExportError.SourceChanged or RemuxExportError.SameFile ? ExitCodes.FileError : ExitCodes.InvalidInput),
        TsClipMergeException merge => (merge.Code switch
        {
            TsClipMergeErrorCode.SourceChanged => text.String_Merge_SourceChanged,
            TsClipMergeErrorCode.OutputMatchesSource => text.String_Common_SameFile,
            TsClipMergeErrorCode.NoSync => text.String_Transport_Layout_NoSync,
            TsClipMergeErrorCode.AudioDelayTracksUnavailable => merge.Arguments is [int target]
                ? text.String_Merge_AudioDelayTracksUnavailable(target)
                : text.String_Merge_AudioDelayTracksUnknown,
            _ => text.String_Merge_InvalidRange
        }, merge.Code is TsClipMergeErrorCode.SourceChanged or TsClipMergeErrorCode.OutputMatchesSource
            ? ExitCodes.FileError : ExitCodes.InvalidInput),
        ProjectSourceChangedException changed => (text.String_Export_SourceMismatch(changed.SourcePath), ExitCodes.InvalidInput),
        DecoderUnavailableException decoder => (text.String_Common_DecoderUnavailable(CodecNames.Get(decoder.CodecId)), ExitCodes.InvalidInput),
        SourceTimestampException timestamps => (text.String_Common_TimestampRestart(TsCheckEvent.FormatTime(timestamps.Seconds)), ExitCodes.InvalidInput),
        SourceConfigurationException change => (text.String_Common_ConfigurationChange(TsCheckEvent.FormatTime(change.Seconds)), ExitCodes.InvalidInput),
        FFmpegException ffmpeg => (text.String_Export_ExportFailed(ffmpeg.Message), ExitCodes.InvalidInput),
        _ => null
    };

    private static string SupportText(CLIText text, FrameAccurateSupport support) => support switch
    {
        FrameAccurateSupport.Codec => text.String_Cut_Support_Codec,
        FrameAccurateSupport.Interlaced => text.String_Cut_Support_Interlaced,
        FrameAccurateSupport.PixelFormat => text.String_Cut_Support_PixelFormat,
        FrameAccurateSupport.Encoder => text.String_Cut_Support_Encoder,
        FrameAccurateSupport.Container => text.String_Cut_Support_Container,
        FrameAccurateSupport.GradualRefresh => text.String_Cut_Support_GradualRefresh,
        _ => support.ToString()
    };

    /// <summary>剪辑或工程导出在写出前无法执行的本地化说明与退出码。</summary>
    internal static (string Message, int ExitCode) PlanFailure(CLIText text, ClipExportPlanException plan)
    {
        var arguments = plan.Arguments;
        return plan.Code switch
        {
            ClipExportPlanError.NoTimeline => (text.String_Export_NoTimeline, ExitCodes.InvalidArguments),
            ClipExportPlanError.NoClips => (text.String_Export_NoClips, ExitCodes.InvalidInput),
            ClipExportPlanError.NoSelection => (text.String_Export_NoSelection, ExitCodes.InvalidInput),
            ClipExportPlanError.InvalidClipNumbers => (text.String_Export_InvalidClip((string)arguments[0]), ExitCodes.InvalidArguments),
            ClipExportPlanError.ClipNotFound => (text.String_Export_ClipNotFound((int)arguments[0], (int)arguments[1]),
                ExitCodes.InvalidArguments),
            ClipExportPlanError.ClipNameNotFound => ((string)arguments[1]).Length > 0
                ? (text.String_Export_ClipNameNotFound((string)arguments[0], (string)arguments[1]), ExitCodes.InvalidArguments)
                : (text.String_Export_ClipNameNotFoundNoNames((string)arguments[0]), ExitCodes.InvalidArguments),
            ClipExportPlanError.FilesNeedKeepMode => (text.String_Export_FilesNeedKeepMode, ExitCodes.InvalidArguments),
            ClipExportPlanError.ContainerMismatch => (text.String_Export_ContainerMismatch((string)arguments[0], (string)arguments[1]),
                ExitCodes.InvalidArguments),
            ClipExportPlanError.OutputProcessingNotApplicable => ((string)arguments[1] is "ts" or "m2ts"
                ? text.String_Cut_StuffingNeedsTs
                : text.String_Cut_OutputProcessingNeedsTs(ProcessingOption((TsOutputProcessing)arguments[0])), ExitCodes.InvalidArguments),
            ClipExportPlanError.TsOutputRequired => (text.String_Cut_MissingTablesNeedsTs, ExitCodes.InvalidArguments),
            ClipExportPlanError.NothingLeft => (text.String_Cut_NothingLeft, ExitCodes.InvalidInput),
            ClipExportPlanError.RemarkEnd => (text.String_Cut_PointsRemarkEnd, ExitCodes.InvalidInput),
            ClipExportPlanError.PcmContainer => (text.String_Cut_PcmContainer(
                (bool)arguments[0] && (bool)arguments[1] ? "--merge-output, --dolby-e-output"
                : (bool)arguments[0] ? "--merge-output" : "--dolby-e-output", (string)arguments[2], (string)arguments[3]),
                ExitCodes.InvalidArguments),
            ClipExportPlanError.NoVideo => (text.String_Cut_NoVideo, ExitCodes.InvalidInput),
            ClipExportPlanError.VideoUnavailable => (text.String_Cut_VideoUnavailable((string)arguments[0]), ExitCodes.InvalidInput),
            ClipExportPlanError.FrameAccurateUnsupported => (text.String_Cut_FrameAccurateUnsupported(
                SupportText(text, (FrameAccurateSupport)arguments[0])), ExitCodes.InvalidInput),
            ClipExportPlanError.UnsupportedTracks => (text.String_Remux_UnsupportedTracks((string)arguments[0], (string)arguments[1]),
                ExitCodes.InvalidInput),
            ClipExportPlanError.QueueEmpty => (text.String_Export_QueueEmpty, ExitCodes.InvalidInput),
            ClipExportPlanError.QueueProcessingUnused => (text.String_Export_QueueProcessingUnused(
                ProcessingOption((TsOutputProcessing)arguments[0])), ExitCodes.InvalidArguments),
            ClipExportPlanError.DuplicateOutput => (text.String_Export_DuplicateOutput((string)arguments[0]), ExitCodes.InvalidArguments),
            ClipExportPlanError.UnsupportedContainer => (text.String_Cut_UnsupportedContainer((string)arguments[0]),
                ExitCodes.InvalidArguments),
            ClipExportPlanError.TsOutputNeedsTsSource => (((string)arguments[0]).Length == 0
                ? text.String_Cut_KeyFrameRemuxContainer : text.String_Cut_FrameAccurateTsContainer, ExitCodes.InvalidArguments),
            ClipExportPlanError.PointsOtherSource => (text.String_Merge_PointsOtherSource, ExitCodes.InvalidInput),
            ClipExportPlanError.PointsOtherTimeline => (text.String_Cut_PointsOtherTimeline, ExitCodes.InvalidInput),
            ClipExportPlanError.PointsTimeBased => (text.String_Merge_PointsTimeBased, ExitCodes.InvalidInput),
            ClipExportPlanError.PointsTrackMissing => (text.String_Cut_PointsTrackMissing((string)arguments[0]), ExitCodes.InvalidInput),
            ClipExportPlanError.ProgramNotFound => (text.String_Merge_ProgramNotFound((int)arguments[0]), ExitCodes.InvalidInput),
            _ => (plan.Message, ExitCodes.InvalidInput)
        };
    }

    /// <summary>
    /// 帧精确导出前的检查：不受支持的编码或容器在写出前报告；TS 源时间戳需要归一化时自动按桌面端确认后的方式处理，
    /// 并在标准错误上说明。
    /// </summary>
    private static Task<FrameAccurateExportRequest> PrepareFrameAccurateAsync(CLIText text,
        FrameAccurateExportRequest request, CancellationToken token) =>
        ClipCutPlanning.PrepareFrameAccurateAsync(request, () => CLIConsole.Warning(text.String_Cut_TimestampsNormalized), token);

    /// <summary>
    /// 与桌面端导出前的检查相同：写出 TS 或 M2TS、且不是按节目导出时，检查剪辑起点附近有没有完整的节目表（PAT/PMT）。
    /// 缺少时在切点前后查找可用的节目表，再按 <paramref name="mode"/> 处理：原样导出时在标准错误上说明可用的处理方式；
    /// 补充节目表时把切点附近的 PAT/PMT 补到输出开头；仅导出当前节目时只写出该节目并重建节目表；
    /// 选择停止，或所选方式在这份素材上不可用时，报告并且不写出任何文件。
    /// 自动处理时选这份素材可用的方式（先补充，再仅导出当前节目，都不行时原样导出），并在标准错误上说明。
    /// 节目表完整时不做任何改动。节目表来得较晚、但还不算缺少时，会改写数据的导出自行在开头补上，不提示；
    /// 指定原样导出时也不补。
    /// <paramref name="currentProgram"/> 是剪辑视频所在的节目（帧精确剪辑由导出准备确定）。
    /// 批量导出（<paramref name="batch"/>）与桌面端相同，单项读取出错时不中止整批：尚未确认缺表时跳过检查并提示，
    /// 该项的错误留给导出时报告；已确认缺表但查找节目表出错时按找不回节目表处理。
    /// </summary>
    internal static async Task<ClipExportTask> ApplyMissingTablesAsync(CLIText text, ClipExportTask task, MissingTablesMode mode,
        int? currentProgram, CancellationToken token, bool batch = false)
    {
        if (task.Job is not { ChecksProgramTables: true } job)
            return task;
        var name = Path.GetFileName(job.OutputPath);
        var found = await new ClipExportPreflight().FindMissingProgramTablesAsync([job.WithCurrentProgram(currentProgram)],
            batch, null, (_, exception) => CLIConsole.Warning(text.String_Export_TablesCheckSkipped(name, exception.Message)),
            token).ConfigureAwait(false);
        if (found.Count == 0)
            return mode == MissingTablesMode.Keep ? KeepTables() : task;
        var recovery = found[0].Recovery;
        if (mode == MissingTablesMode.Auto)
        {
            mode = recovery is { CanSupplement: true } ? MissingTablesMode.Supplement
                : recovery is { CanExportCurrentProgram: true } ? MissingTablesMode.CurrentProgram
                : MissingTablesMode.Keep;
            if (mode == MissingTablesMode.Supplement)
                CLIConsole.Warning(text.String_Cut_TablesSupplemented(name));
            else if (mode == MissingTablesMode.CurrentProgram)
                CLIConsole.Warning(text.String_Cut_TablesCurrentProgramUsed(name, recovery!.CurrentProgramId!.Value));
        }
        switch (mode)
        {
            case MissingTablesMode.Keep:
                CLIConsole.Warning($"{text.String_Cut_TablesMissing(name)} {MissingTablesHint(text, recovery)}");
                return KeepTables();
            case MissingTablesMode.Stop:
                throw new ClipPlanException($"{text.String_Cut_TablesMissingStopped(name)} {MissingTablesHint(text, recovery)}",
                    ExitCodes.InvalidInput);
            case MissingTablesMode.Supplement when recovery is not { CanSupplement: true }:
                throw new ClipPlanException($"{text.String_Cut_TablesCannotSupplement(name)} {MissingTablesHint(text, recovery)}",
                    ExitCodes.InvalidInput);
            case MissingTablesMode.CurrentProgram when recovery is not { CanExportCurrentProgram: true }:
                throw new ClipPlanException($"{text.String_Cut_TablesCannotUseProgram(name)} {MissingTablesHint(text, recovery)}",
                    ExitCodes.InvalidInput);
        }
        var choice = mode == MissingTablesMode.Supplement ? ProgramTablesChoice.Supplement : ProgramTablesChoice.CurrentProgram;
        return task.WithJob(job.WithProgramTables(choice, recovery));

        ClipExportTask KeepTables() => task.WithJob(job.WithProgramTables(ProgramTablesChoice.Keep, null));
    }

    /// <summary>
    /// 缺少节目表时可用的处理方式，与桌面端提示中给出的选择相同：能补充时只提补充，否则提仅导出当前节目；
    /// 没有查找结果时说明找不回节目表。
    /// </summary>
    private static string MissingTablesHint(CLIText text, TsProgramTableRecovery? recovery) =>
        recovery is null ? text.String_Cut_TablesUnrecoverableHint
        : recovery.CanSupplement ? text.String_Cut_TablesSupplementHint
        : recovery.CanExportCurrentProgram ? text.String_Cut_TablesCurrentProgramHint(recovery.ProgramCount,
            recovery.CompletePrograms.Count, recovery.CurrentProgramId!.Value)
        : text.String_Cut_TablesUnrecoverableHint;

    private static string ClipTime(CLIText text, double? seconds) => seconds is { } value
        ? TsCheckEvent.FormatTime(value) : text.String_Cut_FileEnd;
}

/// <summary>剪辑或导出计划无法执行：在写出前给出说明与退出码。<see cref="Exception.Message"/> 为空表示诊断已输出。</summary>
internal sealed class ClipPlanException(string? message, int exitCode) : Exception(message ?? "")
{
    public int ExitCode { get; } = exitCode;
}
