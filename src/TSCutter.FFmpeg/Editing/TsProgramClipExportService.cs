using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TSCutter.FFmpeg.Editing;

internal sealed class TsProgramClipExportService
{
    private const int PacketSize = TsUtil.TsPacketSize;
    private const int BufferSize = PacketSize * 4096;

    internal static async Task<TsServiceFilterService.OutputContext> OpenWriterAsync(
        string sourcePath, string outputPath, int programId, CancellationToken cancellationToken,
        ExportTsCheckSession? checkSession = null, TsCheckResult? preparedCatalog = null, Func<Stream, Stream>? wrap = null)
    {
        if (string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(outputPath),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new TsFilterException(TsFilterErrorCode.SameFile);
        var catalog = await ReadProgramAsync(sourcePath, programId, cancellationToken, preparedCatalog).ConfigureAwait(false);
        return TsServiceFilterService.OutputContext.Create(
            new TsServiceFilterOutput { ServiceId = programId, OutputPath = outputPath },
            catalog, cancellationToken, overwrite: true, checkSession, wrap: wrap);
    }

    /// <summary>与 <see cref="OpenWriterAsync"/> 相同的节目过滤，输出写入 <paramref name="target"/>，不创建文件。</summary>
    internal static async Task<TsServiceFilterService.OutputContext> OpenStreamWriterAsync(
        string sourcePath, Stream target, int programId, CancellationToken cancellationToken, TsCheckResult? preparedCatalog = null)
    {
        var catalog = await ReadProgramAsync(sourcePath, programId, cancellationToken, preparedCatalog).ConfigureAwait(false);
        return TsServiceFilterService.OutputContext.Create(programId, catalog, target, cancellationToken);
    }

    internal static async Task<TsCheckResult> ReadProgramAsync(string sourcePath, int programId, CancellationToken token,
        TsCheckResult? preparedCatalog = null)
    {
        var catalog = preparedCatalog ?? await Task.Run(() => new TsStreamAnalyzer().AnalyzeAsync(sourcePath,
            cancellationToken: token, options: TsProgramFilterWriter.CatalogOptions), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!TsProgramFilterWriter.IsExportable(catalog, programId))
            throw new TsFilterException(TsFilterErrorCode.MissingProgram, programId);
        return catalog;
    }

    public async Task ExportAsync(string sourcePath, string outputPath, long startPosition,
        long endPosition, int programId, IProgress<TsFilterProgress>? progress,
        CancellationToken cancellationToken, ExportTsCheckSession? checkSession = null, Stream? transport = null)
    {
        await using var source = MediaFileUtil.OpenRead(sourcePath, BufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var probe = await Task.Run(() => TsScramblingProbe.Probe(sourcePath, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        var layout = probe.Layout;
        layout.RequireSupported();
        var stride = layout.PacketSize;
        var sync = layout.PacketOffset;
        if (!probe.IsSupportedTransportStream)
            throw new TsFilterException(TsFilterErrorCode.SyncLost, 0);
        var sourceLength = source.Length;
        var start = startPosition == 0 ? sync : startPosition;
        var end = endPosition < 0 ? sourceLength - (sourceLength - sync) % stride : endPosition;
        if (start < sync || end <= start || end > sourceLength ||
            (start - sync) % stride != 0 || (end - sync) % stride != 0)
            throw new TsClipMergeException(TsClipMergeErrorCode.InvalidRange);

        var buffer = ArrayPool<byte>.Shared.Rent(stride * 4096);
        var stopwatch = Stopwatch.StartNew();
        TsServiceFilterService.OutputContext? output = null;
        try
        {
            if (transport is null)
                output = await OpenWriterAsync(sourcePath, outputPath, programId, cancellationToken, checkSession).ConfigureAwait(false);
            using var streamWriter = transport is null ? null : TsProgramFilterWriter.Create(
                await ReadProgramAsync(sourcePath, programId, cancellationToken).ConfigureAwait(false), programId, transport);
            var writer = streamWriter ?? output!.Writer;
            writer.WriteInitialTables();
            // 起点可能位于文件中段：路由与开头的节目表按起点处源中已生效的 PAT/PMT。
            await writer.LocateTablesAsync(source, start, cancellationToken).ConfigureAwait(false);
            source.Position = start;
            long processed = 0;
            var total = end - start;
            while (processed < total)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var requested = (int)Math.Min(stride * 4096, total - processed);
                await source.ReadExactlyAsync(buffer.AsMemory(0, requested), cancellationToken).ConfigureAwait(false);
                for (var offset = 0; offset < requested; offset += stride)
                    writer.WriteFilteredPacket(buffer.AsSpan(offset, stride), start + processed + offset);
                await writer.FlushIfNeededAsync(cancellationToken).ConfigureAwait(false);
                processed += requested;
                progress?.Report(new TsFilterProgress(processed, total,
                    writer.BytesWritten + writer.BufferedLength, writer.PacketsWritten,
                    processed / Math.Max(0.001, stopwatch.Elapsed.TotalSeconds), stopwatch.Elapsed));
            }
            // 导出固定的起始快照范围；正在录制的文件继续追加不影响已读取部分。
            if (source.Length < sourceLength)
                throw new TsClipMergeException(TsClipMergeErrorCode.SourceChanged);
            await writer.CompleteAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (EndOfStreamException)
        {
            if (output is not null)
                await output.DisposeAndDeleteAsync().ConfigureAwait(false);
            throw new TsClipMergeException(TsClipMergeErrorCode.SourceChanged);
        }
        catch
        {
            if (output is not null)
                await output.DisposeAndDeleteAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            try
            {
                if (output is not null)
                    await output.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }
}
