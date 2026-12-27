using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Editing;

namespace TSCutter.FFmpeg.Editing;

/// <summary>
/// 将同一 TS 文件中的多个剪辑区间合并为单个文件。接缝处理由共用库的 <see cref="TsClipMerger"/> 完成；
/// 本服务负责工作区文件访问、输出创建、节目筛选、补写节目表和导出检测。
/// </summary>
internal sealed class TsClipMergeService
{
    private const int PacketSize = TsStreamAnalyzer.PacketSize;
    private const int ReadPacketCount = 4096;

    public async Task<TsClipMergeResult> MergeAsync(
        TsClipMergeRequest request,
        IProgress<TsClipMergeProgress>? progress = null,
        CancellationToken cancellationToken = default, bool addProgramTables = false,
        ExportTsCheckSession? checkSession = null, TsProgramTableRecovery? preparedTables = null, Stream? transport = null,
        Action<long, long>? segmentStarting = null, Action<TsClipMergeJoin>? joinStarting = null,
        IProgress<bool>? subtitleLookback = null, Func<int, bool>? restoresSubtitle = null)
    {
        var sourcePath = Path.GetFullPath(request.SourcePath);
        var outputPath = Path.GetFullPath(request.OutputPath);
        if (PathsEqual(sourcePath, outputPath))
            throw new TsClipMergeException(TsClipMergeErrorCode.OutputMatchesSource);

        var sourceInfo = new FileInfo(sourcePath);
        if (!sourceInfo.Exists)
            throw new TsClipMergeException(TsClipMergeErrorCode.SourceChanged);

        var stopwatch = Stopwatch.StartNew();
        await using var source = MediaFileUtil.OpenRead(
            sourcePath,
            PacketSize * ReadPacketCount, FileOptions.Asynchronous | FileOptions.SequentialScan);
        // 已标记区间从其真实起点探测，保留损坏长前缀及非零包相位的支持。
        var probeStart = request.Ranges.Count == 0 ? 0 : Math.Max(0, request.Ranges.Min(item => item.StartPosition));
        var layout = await Task.Run(() => TsPacketLayout.Detect(source, cancellationToken, probeStart), cancellationToken).ConfigureAwait(false);
        if (layout.PacketSize == 0)
            throw new TsClipMergeException(TsClipMergeErrorCode.NoSync);
        layout.RequireSupported();

        TsClipMerger merger;
        TsVideoSeamStream? seamOutput = null;
        TsProgramFilterWriter? writer = null;
        TsClipSubtitles? subtitles = null;
        IReadOnlyList<TsClipMergeSegment> segments = [];
        try
        {
            merger = await TsClipMerger.PrepareAsync(source, layout, request.Ranges, new TsClipMergeOptions
            {
                VideoPid = request.VideoPid,
                AudioPids = request.AudioPids,
                ProgramId = request.ProgramId,
                AudioOffset90k = request.AudioOffset90k,
                AudioDelayProgramId = request.AudioDelayProgramId,
                JoinStarting = joinStarting,
                Subtitles = index =>
                {
                    if (subtitles is null)
                        return null;
                    using var notice = SubtitleLookbackNotice.Begin(subtitleLookback);
                    return subtitles.Read(segments[index].StartPosition,
                        segments[index].EndPosition < sourceInfo.Length ? segments[index].EndPosition : null,
                        index > 0 ? segments[index - 1].EndPosition : null);
                },
                SegmentStarting = (position, correction) =>
                {
                    segmentStarting?.Invoke(position, correction);
                    if (seamOutput is null)
                        return;
                    // 前一段留在节目筛选缓冲中的包先写出，再切换到这一段。
                    writer?.Flush();
                    seamOutput.BeginSegment();
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (TsPacketLayoutErrors.TryGet(exception, out var error))
        {
            throw TsPacketLayoutErrors.Create(error);
        }

        segments = merger.Segments;
        // 单段保持与源文件逐字节相同；直接封装时可以补写。封装为 MKV 时，PGS 由封装方补写。
        using var openedSubtitles = subtitles = segments.Count > 1 || transport is not null
            ? TsClipSubtitles.Open(sourcePath, layout, request.VideoPid, request.ProgramId, restoresSubtitle, includesPgs: transport is null, cancellationToken) : null;
        var start = segments[0].StartPosition;
        var tables = addProgramTables && request.ProgramId is null
            ? preparedTables is not null ? preparedTables.GetTables(sourcePath, start)
                : await TsExportProgramTableProbe.ReadTablesNearCutAsync(sourcePath, start, cancellationToken)
                .ConfigureAwait(false) : null;

        var programCatalog = request.ProgramId is { } selected && preparedTables is not null
            ? preparedTables.GetProgramCatalog(sourcePath, start, selected, cancellationToken) : null;

        using var seams = await TsVideoSeams.CreateAsync(sourcePath, layout, merger.Segments, request.VideoPid,
            request.ProgramId, cancellationToken).ConfigureAwait(false);
        Stream WithSeams(Stream stream) => seams is null ? stream
            : seamOutput = new TsVideoSeamStream(stream, seams, leaveOpen: ReferenceEquals(stream, transport));
        var outputCreated = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var programOutput = transport is null && request.ProgramId is { } programId
                ? await TsProgramClipExportService.OpenWriterAsync(sourcePath, outputPath, programId, cancellationToken, checkSession, programCatalog, WithSeams)
                    .ConfigureAwait(false)
                : null;
            if (transport is not null)
                transport = WithSeams(transport);
            using var streamWriter = transport is not null && request.ProgramId is { } streamProgram
                ? TsProgramFilterWriter.Create(await TsProgramClipExportService.ReadProgramAsync(sourcePath, streamProgram,
                    cancellationToken, programCatalog).ConfigureAwait(false), streamProgram, transport)
                : null;
            // 提供检测会话时用检测型流包装最终输出；补入的节目表前缀与全部数据块都会经过检测。
            await using var output = transport is null && programOutput is null
                ? WithSeams(checkSession is null
                    ? (Stream)TsOutputFile.Create(outputPath, FileMode.Create, FileAccess.Write, FileShare.None,
                        PacketSize * ReadPacketCount, FileOptions.Asynchronous | FileOptions.SequentialScan, sources: [sourcePath])
                    : new TsDetectingWriteStream(TsOutputFile.Create(outputPath, FileMode.Create, FileAccess.Write,
                        FileShare.None, PacketSize * ReadPacketCount, FileOptions.Asynchronous | FileOptions.SequentialScan, sources: [sourcePath]), checkSession))
                : null;
            outputCreated = transport is null;
            writer = streamWriter ?? programOutput?.Writer;
            writer?.WriteInitialTables();

            ITsClipMergeOutput target = writer is null
                ? new TsClipMergeStreamOutput(transport ?? output!)
                : new TsProgramMergeOutput(writer, layout.PacketSize, programCatalog is null ? null : start);
            var statistics = await merger.WriteAsync(target, tables, progress, cancellationToken).ConfigureAwait(false);
            return new TsClipMergeResult
            {
                OutputPath = outputPath,
                OutputBytes = (writer?.BytesWritten ?? statistics.PacketBytes) + (seamOutput?.InsertedBytes ?? 0),
                SegmentCount = statistics.SegmentCount,
                RewrittenPcrCount = statistics.RewrittenPcrCount,
                RewrittenTimestampCount = statistics.RewrittenTimestampCount,
                RewrittenContinuityCount = statistics.RewrittenContinuityCount,
                RewrittenVideoHeaders = seamOutput?.RewrittenHeaders ?? 0,
                Elapsed = stopwatch.Elapsed
            };
        }
        catch (Exception exception) when (TsPacketLayoutErrors.TryGet(exception, out var error))
        {
            if (outputCreated)
                TryDelete(outputPath);
            throw TsPacketLayoutErrors.Create(error);
        }
        catch
        {
            if (outputCreated)
                TryDelete(outputPath);
            throw;
        }
    }

    private static bool PathsEqual(string left, string right) => string.Equals(
        left,
        right,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    // 只用于本次合并新建的输出；宿主接管清理时交给宿主。
    private static void TryDelete(string path)
    {
        try
        {
            MediaFileAccessHost.Current.DiscardOutput(path);
        }
        catch
        {
            // 清理失败不能覆盖真正的合并或取消异常。
        }
    }
}
