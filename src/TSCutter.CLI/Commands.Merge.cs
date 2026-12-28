using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Editing;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Processing;
using TSCutter.FFmpeg.Editing;
using System.Text.Json.Nodes;

namespace TSCutter.CLI;

internal static partial class Commands
{
    internal static async Task<int> CopyRangeAsync(CLIText text, string inputPath, string outputPath, long start, long end,
        JsonObject? json, CancellationToken token, bool overwrite = false)
    {
        var status = new ProgressLine(text);
        if (end <= start)
        {
            CLIConsole.Error(text.String_CopyRange_EndBeforeStart);
            return ExitCodes.InvalidArguments;
        }

        inputPath = Path.GetFullPath(inputPath);
        outputPath = Path.GetFullPath(outputPath);
        if (RejectOutput(text, outputPath, [inputPath], overwrite) is { } rejected)
            return rejected;

        await using var source = OpenSource(inputPath);
        var layout = TsPacketLayout.Detect(source, token, start);
        layout.EnsureSupported();
        long first, last;
        try
        {
            var range = TsClipRange.Resolve(layout, source.Length, start, end) ??
                throw new InvalidDataException(text.String_CopyRange_Alignment);
            (first, last) = ByteRangeCopy.ResolveRange(source.Length, range.Start, range.End);
        }
        catch (EndOfStreamException)
        {
            CLIConsole.Error(text.String_CopyRange_BeyondInput(source.Length));
            return ExitCodes.InvalidInput;
        }

        Action<double, long>? progress = status.Enabled
            ? (percent, _) => status.Report("copy", text.String_CopyRange_Progress, percent)
            : null;
        await WriteNewOutputAsync(text, outputPath, status,
            destination => ByteRangeCopy.CopyAsync(source, destination, first, last, progress, token), token, overwrite);
        if (json is not null)
        {
            json["copied"] = last - first;
            json["start_byte"] = first;
            json["end_byte"] = last;
            json["output"] = outputPath;
            return ExitCodes.Success;
        }

        CLIConsole.Success(text.String_CopyRange_Completed(last - first, first, last, outputPath));
        return ExitCodes.Success;
    }

    /// <summary>
    /// 把同一源文件中的字节区间合并为一个连续输出，可按节目重写节目表和音频时间戳。
    /// 显式指定视频 PID 时按该 PID 接续，按节目导出时默认使用该节目的第一个视频流。
    /// 多节目输入必须指定 --program 才能改写该节目的音频延迟。
    /// </summary>
    internal static async Task<int> MergeAsync(CLIText text, string inputPath, string outputPath,
        IReadOnlyList<TsClipMergeRange> ranges, int? videoPid, int? programId, int audioDelayMs, JsonObject? json,
        CancellationToken token, bool overwrite = false)
    {
        var status = new ProgressLine(text);
        inputPath = Path.GetFullPath(inputPath);
        outputPath = Path.GetFullPath(outputPath);
        if (RejectOutput(text, outputPath, [inputPath], overwrite) is { } rejected)
            return rejected;

        await using var source = OpenSource(inputPath, MergeReadBufferBytes, FileOptions.Asynchronous);
        var probeStart = Math.Max(0, ranges.Min(range => range.StartPosition));
        var layout = TsPacketLayout.Detect(source, token, probeStart);
        layout.EnsureSupported();
        var segments = TsClipMerger.NormalizeRanges(ranges, source.Length, layout);
        if (segments.Count == 0)
            throw new TsClipMergeException(TsClipMergeErrorCode.InvalidRange);

        // 节目清单只在按节目导出或改写音频时读取，不影响其他合并的读取量。
        TsCheckResult? catalog = null;
        if (programId is not null || audioDelayMs != 0)
        {
            await using var catalogInput = OpenSource(inputPath, TsStreamAnalyzer.ReadBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            catalog = await TsProgramFilterWriter.ReadCatalogAsync(catalogInput, Path.GetFileName(inputPath), token);
        }
        if (programId is { } program)
        {
            if (!TsProgramFilterWriter.IsExportable(catalog!, program))
            {
                CLIConsole.Error(text.String_Merge_ProgramNotFound(program));
                return ExitCodes.InvalidInput;
            }
            // 显式 PID 须是该节目 PMT 中的视频流；纯音频节目没有视频流时按音频和 PCR 接续。
            var programVideoPids = catalog!.Programs[program].GetVideoPids();
            if (videoPid is { } explicitPid && !programVideoPids.Contains(explicitPid))
            {
                CLIConsole.Error(text.String_Merge_VideoPidNotInProgram(Pid(explicitPid), program));
                return ExitCodes.InvalidArguments;
            }
            videoPid ??= programVideoPids.DefaultIfEmpty(-1).First();
        }
        else
            videoPid ??= await TsClipMerger.FindVideoPidAsync(source, segments[0].StartPosition, null, token);

        if (audioDelayMs != 0 && programId is null && catalog!.Programs.Count > 1)
        {
            CLIConsole.Error(text.String_Merge_AudioDelayNeedsProgram(catalog.Programs.Count));
            return ExitCodes.InvalidArguments;
        }

        TsVideoSeamStream? seamOutput = null;
        TsProgramFilterWriter? programWriter = null;
        var merger = await TsClipMerger.PrepareAsync(source, layout, ranges, new TsClipMergeOptions
        {
            SegmentStarting = (_, _) =>
            {
                programWriter?.Flush();
                seamOutput?.BeginSegment();
            },
            VideoPid = videoPid.Value,
            ProgramId = programId,
            AudioOffset90k = audioDelayMs * 90L,
            AudioDelayProgramId = programId,
            SourceCatalog = catalog
        }, token);

        IProgress<TsClipMergeProgress>? progress = status.Enabled
            ? new ImmediateProgress<TsClipMergeProgress>(value => status.Report("merge", text.String_Merge_Progress, value.Percent))
            : null;
        TsClipMergeStatistics? statistics = null;
        long outputBytes = 0;
        using var seams = await TsVideoSeams.CreateAsync(inputPath, layout, merger.Segments, videoPid.Value, programId, token);
        await WriteNewOutputAsync(text, outputPath, status, async file =>
        {
            // 与桌面端相同，接续各接缝处的画面编号；写完后由外层关闭文件。
            await using var continued = seams is null ? null : seamOutput = new TsVideoSeamStream(file, seams, leaveOpen: true);
            var destination = (Stream?)continued ?? file;
            if (programId is { } selected)
            {
                // 节目表和最终包都经同一个写入器写入输出文件，字节数即文件长度。
                using var writer = programWriter = TsProgramFilterWriter.Create(catalog!, selected, destination);
                writer.WriteInitialTables();
                statistics = await merger.WriteAsync(new TsProgramMergeOutput(writer, layout.PacketSize), null, progress, token);
                outputBytes = writer.BytesWritten;
            }
            else
            {
                statistics = await merger.WriteAsync(new TsClipMergeStreamOutput(destination), null, progress, token);
                outputBytes = statistics.PacketBytes;
            }
            outputBytes += seamOutput?.InsertedBytes ?? 0;
        }, token, overwrite);

        if (json is not null)
        {
            ArgumentNullException.ThrowIfNull(statistics);
            json["segments"] = statistics.SegmentCount;
            json["output_bytes"] = outputBytes;
            json["rewritten_pcr"] = statistics.RewrittenPcrCount;
            json["rewritten_timestamps"] = statistics.RewrittenTimestampCount;
            json["rewritten_continuity"] = statistics.RewrittenContinuityCount;
            json["rewritten_video_headers"] = seamOutput?.RewrittenHeaders ?? 0;
            json["video_pid"] = videoPid >= 0 ? videoPid : null;
            json["program"] = programId;
            json["audio_delay_seconds"] = audioDelayMs == 0 ? (double?)null : audioDelayMs / 1000.0;
            json["audio_delay_program"] = programId is null || audioDelayMs == 0 ? null : programId;
            json["audio_delay_all_programs"] = audioDelayMs != 0 && programId is null;
            json["audio_delay_pids"] = JsonNumbers(merger.DelayedAudioPids);
            json["output"] = outputPath;
            return ExitCodes.Success;
        }

        WriteTextField(text.String_Merge_Segments, Invariant(statistics!.SegmentCount));
        WriteTextField(text.String_Merge_OutputBytes, Invariant(outputBytes));
        WriteTextField(text.String_Merge_RewrittenPcr, Invariant(statistics.RewrittenPcrCount));
        WriteTextField(text.String_Merge_RewrittenTimestamps,
            Invariant(statistics.RewrittenTimestampCount));
        WriteTextField(text.String_Merge_RewrittenContinuity,
            Invariant(statistics.RewrittenContinuityCount));
        WriteTextField(text.String_Merge_RewrittenVideoHeaders, Invariant(seamOutput?.RewrittenHeaders ?? 0));
        WriteTextField(text.String_Merge_VideoPid, videoPid.Value < 0 ? "-" : Invariant(videoPid.Value));
        if (programId is { } exported)
            WriteTextField(text.String_Merge_ProgramLabel, Invariant(exported));
        if (audioDelayMs != 0)
        {
            WriteTextField(text.String_Merge_AudioDelayLabel, Invariant(audioDelayMs));
            WriteTextField(text.String_Merge_AudioDelayProgramLabel,
                programId is { } target ? Invariant(target) : text.String_Merge_AllPrograms);
            WriteTextField(text.String_Merge_AudioDelayPidsLabel,
                string.Join(' ', merger.DelayedAudioPids.Select(Pid)));
        }
        WriteTextField(text.String_Merge_Output, outputPath);
        return ExitCodes.Success;
    }

    private const int MergeReadBufferBytes = TsPacket.Size * 4096;

    /// <summary>
    /// 以 CreateNew 新建输出并写入；写入失败或取消时只删除本次新建的半成品。
    /// <paramref name="overwrite"/> 为 true 时先删除已有文件（删除目录项后新建，与桌面端确认替换后相同）。
    /// </summary>
    private static async Task WriteNewOutputAsync(CLIText text, string outputPath, ProgressLine status,
        Func<FileStream, Task> write, CancellationToken token, bool overwrite)
    {
        FileStream? destination = null;
        try
        {
            if (overwrite)
                File.Delete(outputPath);
            destination = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                MergeReadBufferBytes, FileOptions.Asynchronous);
            await write(destination);
            await destination.FlushAsync(token);
            await destination.DisposeAsync();
            destination = null;
            status.End();
        }
        catch when (destination is not null)
        {
            status.End();
            try
            {
                await destination.DisposeAsync();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
            try
            {
                File.Delete(outputPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                CLIConsole.Warning(text.String_Common_PartialNotRemoved(exception.Message));
            }
            throw;
        }
    }
}
