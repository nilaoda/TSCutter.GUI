using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Editing;
using TSCutter.Core.IO;
using TSCutter.Core.Media;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Psi;

namespace TSCutter.Core.TransportStream.Processing;

public sealed class TsServiceFilterService
{
    private const int PacketSize = TsStreamAnalyzer.PacketSize;
    private const int ReadBufferSize = PacketSize * 32_768;
    private const int OutputBufferSize = PacketSize * 1_024;

    public async Task<TsServiceFilterBatchResult> FilterAsync(
        string sourcePath,
        TsCheckResult catalog,
        IReadOnlyList<TsServiceFilterOutput> outputs,
        IProgress<TsFilterProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(outputs);
        var layout = await Task.Run(() => TsPacketLayout.Detect(sourcePath, cancellationToken, Math.Max(0, catalog.SyncOffset)), cancellationToken).ConfigureAwait(false);
        layout.RequireSupported();
        var stride = layout.PacketSize;
        if (catalog.PacketSize != stride)
            throw new TsFilterException(TsFilterErrorCode.SyncLost, layout.PacketOffset);
        if (outputs.Count == 0)
            throw new ArgumentException("At least one service output is required.", nameof(outputs));

        var sourceFullPath = Path.GetFullPath(sourcePath);
        var outputPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var output in outputs)
        {
            var fullPath = Path.GetFullPath(output.OutputPath);
            if (string.Equals(sourceFullPath, fullPath, StringComparison.OrdinalIgnoreCase))
                throw new TsFilterException(TsFilterErrorCode.SameFile);
            if (!outputPaths.Add(fullPath))
                throw new TsFilterException(TsFilterErrorCode.DuplicateOutputPath);
            if (!catalog.Programs.ContainsKey(output.ServiceId))
                throw new TsFilterException(TsFilterErrorCode.MissingProgram, output.ServiceId);
        }

        var tables = new TsProgramTableTracker(catalog, seedStreams: false);
        var routes = new List<OutputContext>?[8192];
        var contexts = new List<OutputContext>(outputs.Count);
        var stopwatch = Stopwatch.StartNew();
        var inputBuffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize + stride);
        var buffered = 0;
        var bytesProcessed = layout.PacketOffset;
        var lastProgressTicks = 0L;

        void IndexRoutes()
        {
            Array.Clear(routes);
            foreach (var context in contexts)
            {
                foreach (var pid in context.RoutedPids)
                    (routes[pid] ??= []).Add(context);
                if (context.Writer.IsEitPid(0x0012))
                    (routes[0x0012] ??= []).Add(context);
            }
        }

        try
        {
            foreach (var output in outputs)
                contexts.Add(OutputContext.Create(output, catalog, cancellationToken, tables: tables));
            IndexRoutes();

            await using var input = MediaFileUtil.OpenRead(
                sourcePath,
                ReadBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            input.Position = layout.PacketOffset;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = await input.ReadAsync(inputBuffer.AsMemory(buffered, ReadBufferSize), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                    break;

                buffered += read;
                var completeLength = buffered / stride * stride;
                for (var offset = 0; offset < completeLength; offset += stride)
                {
                    if ((offset & 0x3FFFF) == 0)
                        cancellationToken.ThrowIfCancellationRequested();
                    var packet = layout.GetPacketBody(inputBuffer.AsSpan(), offset);
                    if (packet[0] != 0x47)
                        throw new TsFilterException(TsFilterErrorCode.SyncLost, bytesProcessed + offset);

                    var pid = ((packet[1] & 0x1F) << 8) | packet[2];
                    var sourcePacket = inputBuffer.AsSpan(offset, stride);
                    if (tables.IsTablePid(pid) && tables.Observe(packet))
                    {
                        foreach (var context in contexts)
                        {
                            context.SetSourcePacket(sourcePacket);
                            if (!context.Writer.UpdateTables() && context.RoutedPids.Contains(pid))
                                context.Writer.WriteRoutedPacket(packet, pid);
                        }
                        IndexRoutes();
                    }
                    else if (routes[pid] is { } targets)
                    {
                        foreach (var context in targets)
                        {
                            context.SetSourcePacket(sourcePacket);
                            context.Writer.WriteRoutedPacket(packet, pid);
                        }
                    }
                }

                bytesProcessed += completeLength;
                buffered -= completeLength;
                if (buffered > 0)
                    inputBuffer.AsSpan(completeLength, buffered).CopyTo(inputBuffer);

                foreach (var context in contexts)
                    await context.FlushIfNeededAsync(cancellationToken).ConfigureAwait(false);

                var elapsedTicks = stopwatch.ElapsedTicks;
                if (progress is not null && elapsedTicks - lastProgressTicks >= Stopwatch.Frequency / 10)
                {
                    lastProgressTicks = elapsedTicks;
                    ReportProgress(progress, contexts, bytesProcessed, catalog, stopwatch.Elapsed);
                }
            }

            foreach (var context in contexts)
                await context.CompleteAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            foreach (var context in contexts)
                await context.DisposeAndDeleteAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(inputBuffer);
            foreach (var context in contexts)
                await context.DisposeAsync().ConfigureAwait(false);
        }

        var result = new TsServiceFilterBatchResult
        {
            BytesProcessed = Math.Min(bytesProcessed, catalog.FileSize),
            BytesWritten = contexts.Sum(item => item.BytesWritten),
            PacketsWritten = contexts.Sum(item => item.PacketsWritten),
            OutputCount = contexts.Count,
            Elapsed = stopwatch.Elapsed,
            Outputs = contexts.Select(item => new TsServiceFilterOutputSummary(item.ServiceId, item.Writer.PmtPid,
                item.Writer.PcrPid, [.. item.Writer.StreamPids.Order()], item.Writer.GetWrittenPids())).ToArray()
        };
        ReportProgress(progress, contexts, result.BytesProcessed, catalog, result.Elapsed);
        return result;
    }

    private static void ReportProgress(
        IProgress<TsFilterProgress>? progress,
        List<OutputContext> contexts,
        long bytesProcessed,
        TsCheckResult catalog,
        TimeSpan elapsed)
    {
        if (progress is null)
            return;
        progress.Report(new TsFilterProgress(
            Math.Min(bytesProcessed, catalog.FileSize), catalog.FileSize,
            contexts.Sum(item => item.BytesWritten + item.BufferedLength),
            contexts.Sum(item => item.PacketsWritten),
            Math.Max(0, bytesProcessed - catalog.SyncOffset) / Math.Max(0.001, elapsed.TotalSeconds),
            elapsed));
    }

    // 只用于本次新建的输出文件；宿主接管清理时交给宿主。
    private static void TryDelete(string path)
    {
        try
        {
            MediaFileAccessHost.Current.DiscardOutput(path);
        }
        catch
        {
            // 清理失败不覆盖真正的过滤异常。
        }
    }

    /// <summary>
    /// 单个服务的输出文件：筛选逻辑在共用库的 <see cref="TsProgramFilterWriter"/> 中；这里负责工作区输出的创建与删除，
    /// 并在提供检测会话时用 <see cref="TsDetectingWriteStream"/> 包装，使检测看到实际写入文件的字节。
    /// </summary>
    internal sealed class OutputContext : IAsyncDisposable
    {
        private readonly Stream _stream;
        private bool _disposed;

        private OutputContext(string path, Stream stream, TsProgramFilterWriter writer)
        {
            Path = path;
            _stream = stream;
            Writer = writer;
        }

        public TsProgramFilterWriter Writer { get; }
        public int ServiceId => Writer.ServiceId;
        public string Path { get; }
        public HashSet<int> RoutedPids => Writer.RoutedPids;
        public int BufferedLength => Writer.BufferedLength;
        public long BytesWritten => Writer.BytesWritten;
        public long PacketsWritten => Writer.PacketsWritten;

        public static OutputContext Create(
            TsServiceFilterOutput output,
            TsCheckResult catalog,
            CancellationToken cancellationToken, bool overwrite = false,
            ExportTsCheckSession? checkSession = null, TsProgramTableTracker? tables = null, Func<Stream, Stream>? wrap = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            catalog.PacketLayout
                .RequireSupported();
            Stream? stream = null;
            try
            {
                var writer = TsProgramFilterWriter.Create(catalog, output.ServiceId, () =>
                {
                    FileStream file;
                    try
                    {
                        // CreateNew 与界面预检查共同避免静默覆盖；即使检查后文件才出现也会安全失败。
                        file = TsOutputFiles.Create(
                            output.OutputPath, overwrite ? FileMode.Create : FileMode.CreateNew, FileAccess.Write, FileShare.None,
                            OutputBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan,
                            sources: [catalog.FilePath]);
                    }
                    catch (IOException) when (!overwrite && File.Exists(output.OutputPath))
                    {
                        throw new TsFilterException(TsFilterErrorCode.OutputExists, System.IO.Path.GetFileName(output.OutputPath));
                    }
                    stream = checkSession is null ? file : new TsDetectingWriteStream(file, checkSession);
                    return stream = wrap?.Invoke(stream) ?? stream;
                }, OutputBufferSize, tables ?? new TsProgramTableTracker(catalog), ownsTables: tables is null);
                return new OutputContext(output.OutputPath, stream!, writer);
            }
            catch when (stream is not null)
            {
                stream.Dispose();
                TryDelete(output.OutputPath);
                throw;
            }
        }

        /// <summary>
        /// 把单个服务写入调用方提供的流（例如直接送往封装器的管道），不创建输出文件；流的所有权留给调用方。
        /// </summary>
        public static OutputContext Create(int serviceId, TsCheckResult catalog, Stream target, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            catalog.PacketLayout.RequireSupported();
            var writer = TsProgramFilterWriter.Create(catalog, serviceId, () => target, OutputBufferSize,
                new TsProgramTableTracker(catalog), ownsTables: true);
            return new OutputContext("", Stream.Null, writer);
        }

        public void WriteInitialTables() => Writer.WriteInitialTables();

        public void BeginSegment() => Writer.BeginSegment();

        public ValueTask LocateTablesAsync(Stream source, long position, CancellationToken cancellationToken) =>
            Writer.LocateTablesAsync(source, position, cancellationToken);

        public void SetSourcePacket(ReadOnlySpan<byte> packet) => Writer.SetSourcePacket(packet);

        public void WriteFilteredPacket(ReadOnlySpan<byte> packet, long fileOffset) => Writer.WriteFilteredPacket(packet, fileOffset);

        public ValueTask FlushIfNeededAsync(CancellationToken cancellationToken) => Writer.FlushIfNeededAsync(cancellationToken);

        public ValueTask CompleteAsync(CancellationToken cancellationToken) => Writer.CompleteAsync(cancellationToken);

        public async ValueTask DisposeAndDeleteAsync()
        {
            await DisposeAsync().ConfigureAwait(false);
            if (Path.Length > 0)
                TryDelete(Path);
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
                return;
            _disposed = true;
            try
            {
                await _stream.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                Writer.Dispose();
            }
        }
    }
}
