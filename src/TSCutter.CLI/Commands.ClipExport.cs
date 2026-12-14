using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Editing;
using TSCutter.Core.IO;
using TSCutter.Core.Media;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Processing;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Editing.AudioRebuild;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.FFmpeg.Media;
using TSCutter.FFmpeg.Muxing;
using System.Text.Json.Nodes;

namespace TSCutter.CLI;

/// <summary>命令行的任务标签、进度和封装入口；实际剪辑由共享规划和执行层完成。</summary>
internal sealed record ClipTask(string Label, string SourcePath, string OutputPath, bool NeedsFFmpeg,
    Func<AudioRebuildSideFiles, IProgress<double>?, CancellationToken, Task<ExportModifiers>> Run)
{
    /// <summary>
    /// 把剪辑 TS 顺序写入给定流的写出方式，可直接交给封装器，返回与 <see cref="Run"/> 相同的导出标记；
    /// 重建音轨时写入的是重组后的 TS，独立 FLAC 文件与 <see cref="Run"/> 一样交给给定的宿主。没有这种写出方式时为 null。
    /// </summary>
    public Func<Stream, AudioRebuildSideFiles, IProgress<double>?, CancellationToken, Task<ExportModifiers>>? WriteTransport
    {
        get;
        init;
    }

    /// <summary>
    /// 由封装器按源 PID 排除的轨道。<see cref="Run"/> 写出的 TS 已删去它们；<see cref="WriteTransport"/> 的字节流
    /// 不重建音轨时仍含这些 PID，在建立输出轨道时排除。重建音轨的任务在重组时已删去它们，为 null。
    /// </summary>
    public IReadOnlyList<int>? ExcludedPids => Plan?.MuxExcludedPids;

    internal ClipExportPlan? Plan { get; init; }

    /// <summary>规划 <see cref="Plan"/> 时使用的设置；处理缺少的节目表时据此重新规划。</summary>
    internal ClipExportOptions? Options { get; init; }

    /// <summary>暂存独立 FLAC 或重放所需的工作目录，首次写入时才创建。</summary>
    public string? IntermediateDirectory { get; init; }
}

/// <summary>
/// TS 剪辑起点附近缺少完整节目表（PAT/PMT）时的处理，对应桌面端导出前的四个选择：
/// 原样导出、补充节目表、仅导出当前节目、取消。
/// </summary>
internal enum MissingTablesMode { Keep, Supplement, CurrentProgram, Stop }

/// <summary>剪辑点在输出中的一段：时间轴秒数与（帧精确时）起止画面的 PTS；终点为 null 表示到文件结尾。</summary>
internal readonly record struct ClipSpan(double Start, double? End, long? StartPts = null, long? EndPts = null);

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
    private static string? OutputProcessingError(CLIText text, TsOutputProcessing processing, string container) =>
        processing == TsOutputProcessing.None ? null
        : container is not ("ts" or "m2ts")
            ? text.String_Cut_OutputProcessingNeedsTs(ProcessingOptions.First(entry => processing.HasFlag(entry.Flag)).Option)
        : container == "m2ts" && processing.HasFlag(TsOutputProcessing.RemoveStuffingPackets) ? text.String_Cut_StuffingNeedsTs
        : null;

    private static JsonArray JsonProcessing(TsOutputProcessing processing) =>
        JsonRows(ProcessingOptions.Where(entry => processing.HasFlag(entry.Flag)), entry => entry.Key);

    private static IEnumerable<string> ProcessingLabels(CLIText text, TsOutputProcessing processing) =>
        ProcessingOptions.Where(entry => processing.HasFlag(entry.Flag)).Select(entry => entry.Flag switch
        {
            TsOutputProcessing.ZeroStartTime => text.String_Cut_ProcessingZeroStartTime,
            TsOutputProcessing.RemoveNullPackets => text.String_Cut_ProcessingNullPackets,
            _ => text.String_Cut_ProcessingStuffingPackets
        });

    private static ClipTask TsMergeTask(string label, TsClipMergeRequest request, AudioRebuildPlan? rebuild,
        IReadOnlyList<int>? excludedPids, TsOutputProcessing processing = TsOutputProcessing.None) =>
        CreateClipTask(label, request, new ClipExportOptions(excludedPids ?? [])
        {
            CombineSegments = true, AudioRebuild = rebuild, OutputProcessing = processing
        });

    internal static ClipTask TsSingleTask(string label, string sourcePath, string outputPath, long start, long end,
        int? programId, int audioDelayMs, int? audioDelayProgramId, AudioRebuildPlan? rebuild, IReadOnlyList<int>? excludedPids,
        TsOutputProcessing processing = TsOutputProcessing.None) =>
        CreateClipTask(label, new TsClipMergeRequest
        {
            SourcePath = sourcePath, OutputPath = outputPath, Ranges = [new(start, end, 0, 1)],
            ProgramId = programId, AudioOffset90k = AudioDelay.To90k(audioDelayMs),
            AudioDelayProgramId = audioDelayProgramId
        }, new ClipExportOptions(excludedPids ?? []) { AudioRebuild = rebuild, OutputProcessing = processing });

    private static ClipTask RemuxTask(string label, RemuxExportRequest request,
        TsOutputProcessing processing = TsOutputProcessing.None) =>
        CreateClipTask(label, ClipExportPlanner.Plan(request, new([]) { OutputProcessing = processing }), null);

    internal static ClipTask FrameAccurateTask(string label, FrameAccurateExportRequest request, AudioRebuildPlan? rebuild,
        IReadOnlyList<int>? excludedPids, TsOutputProcessing processing = TsOutputProcessing.None) =>
        CreateClipTask(label, request, new ClipExportOptions(excludedPids ?? [])
        {
            AudioRebuild = rebuild, OutputProcessing = processing
        });

    private static ClipTask CreateClipTask(string label, TsClipMergeRequest request, ClipExportOptions options) =>
        CreateClipTask(label, ClipExportPlanner.Plan(request, options), options);

    private static ClipTask CreateClipTask(string label, FrameAccurateExportRequest request, ClipExportOptions options) =>
        CreateClipTask(label, ClipExportPlanner.Plan(request, options), options);

    /// <summary><paramref name="tables"/> 是补充节目表或仅导出当前节目时使用的、切点附近找到的节目表。</summary>
    private static ClipTask CreateClipTask(string label, ClipExportPlan plan, ClipExportOptions? options,
        TsProgramTableRecovery? tables = null) =>
        new(label, plan.SourcePath, plan.OutputPath,
            plan.Route is ClipExportRoute.FrameAccurate or ClipExportRoute.Remux || plan.AudioRebuild is { HasWork: true },
            (sideFiles, progress, token) =>
                ClipExportExecutor.ExecuteAsync(plan, ExportProgress(progress), token, tables: tables, sideFiles: sideFiles))
        {
            Plan = plan,
            Options = options,
            WriteTransport = plan.CanWriteTransport
                ? (transport, sideFiles, progress, token) =>
                    ClipExportExecutor.WriteTransportAsync(plan, transport, sideFiles, ExportProgress(progress), token)
                : null
        };

    private static ClipExportProgress ExportProgress(IProgress<double>? progress) => new()
    {
        Copy = progress is null ? null : (percent, _) => progress.Report(percent),
        Program = Percent<TsFilterProgress>(progress, value => value.Percent),
        Merge = Percent<TsClipMergeProgress>(progress, value => value.Percent),
        Remux = Percent<RemuxExportProgress>(progress, value => value.Percent),
        FrameAccurate = Percent<FrameAccurateExportProgress>(progress, value => value.Percent)
    };

    /// <summary>
    /// TS 剪辑的字节流可以直接交给封装器，要删去的轨道在建立输出轨道时按源 PID 排除（重建音轨时在重组时删去），
    /// 结果与先写出 TS 再封装相同。AV3A 配置预读超出流式缓存后改为重放：使用目标旁的独占工作目录，
    /// 由 <see cref="ClipTask.Run"/> 写出已删去这些轨道的 TS 后再封装；没有直通写出方式的任务也这样写出。
    /// </summary>
    internal static ClipTask RemuxedTask(CLIText text, ClipTask inner, string outputPath, string container) =>
        new(inner.Label, inner.SourcePath, outputPath, true, async (sideFiles, progress, token) =>
        {
            var replay = false;
            if (inner.WriteTransport is { } write)
            {
                try
                {
                    var (direct, written) = await RemuxTransportAsync(inner.SourcePath, outputPath, container,
                        (transport, writeProgress, writeToken) => write(transport, sideFiles, writeProgress, writeToken),
                        inner.ExcludedPids, progress, token).ConfigureAwait(false);
                    return written | (direct.TracksExcluded ? ExportModifiers.TracksSelected : ExportModifiers.None);
                }
                catch (Av3aPrefixLimitException)
                {
                    token.ThrowIfCancellationRequested();
                    // 重放会重新生成独立 FLAC 文件，先撤回直通时写到一半的。
                    sideFiles.Discard();
                    replay = true;
                }
            }

            var access = OwnedOutputAccess.Current!;
            access.EnsureIntermediateDirectory(Path.GetDirectoryName(inner.OutputPath)!);
            access.TakeOverCleanup(inner.OutputPath);
            try
            {
                var modifiers = await inner.Run(sideFiles, progress is null ? null
                    : new ImmediateProgress<double>(percent => progress.Report(percent / 2)), token).ConfigureAwait(false);
                var service = new MediaMuxService();
                var remuxProgress = progress is null ? null
                    : new ImmediateProgress<MediaMuxProgress>(value => progress.Report(50 + value.Percent / 2));
                if (replay)
                {
                    await service.ExportTransportFileAsync(inner.OutputPath, outputPath, container, remuxProgress, token,
                        inner.ExcludedPids).ConfigureAwait(false);
                    return modifiers;
                }

                var source = await service.ProbeAsync(inner.OutputPath, token).ConfigureAwait(false);
                var tracks = MediaMuxDefaults.WholeFile(source);
                var unsupported = tracks.Where(track => !track.Stream.CanCopyTo(container))
                    .Select(track => $"#{track.Stream.Index} {track.Stream.Codec}").ToArray();
                if (unsupported.Length > 0)
                    throw new ClipPlanException(text.String_Remux_UnsupportedTracks(container, string.Join(", ", unsupported)),
                        ExitCodes.InvalidInput);
                await service.ExportAsync(new MediaMuxRequest(outputPath, container, tracks, CopyOnly: true),
                    remuxProgress, token).ConfigureAwait(false);
                return modifiers;
            }
            finally
            {
                access.CleanUp(inner.OutputPath);
            }
        })
        {
            IntermediateDirectory = Path.GetDirectoryName(inner.OutputPath)!
        };

    /// <summary>剪辑 TS 经有界管道直接封装；返回封装结果与写出方报告的导出标记。</summary>
    private static async Task<(MediaMuxResult Mux, ExportModifiers Written)> RemuxTransportAsync(string sourcePath,
        string outputPath, string container, Func<Stream, IProgress<double>?, CancellationToken, Task<ExportModifiers>> write,
        IReadOnlyList<int>? excludedPids, IProgress<double>? progress, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 2 * 1024 * 1024, resumeWriterThreshold: 1024 * 1024,
            useSynchronizationContext: false));
        var written = ExportModifiers.None;
        MediaMuxResult result;
        var producing = Task.Run(ProduceAsync);
        try
        {
            using var input = pipe.Reader.AsStream(leaveOpen: true);
            result = await new MediaMuxService().ExportTransportAsync(sourcePath, outputPath, container, input, null, stop.Token,
                excludedPids).ConfigureAwait(false);
        }
        catch (FFmpegException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await pipe.Reader.CompleteAsync().ConfigureAwait(false);
            await producing.ConfigureAwait(false);
        }
        // 封装读到流结尾时写出方已经结束，标记在此之前已经取得。
        return (result, written);

        async Task ProduceAsync()
        {
            Exception? failure = null;
            try
            {
                using var output = pipe.Writer.AsStream(leaveOpen: true);
                written = await write(output, progress, stop.Token).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                failure = error;
            }
            finally
            {
                // 读取端在 EOF 前收到写入错误；封装提前失败时取消写入，释放反压阻塞。
                await pipe.Writer.CompleteAsync(failure).ConfigureAwait(false);
            }
        }
    }

    /// <summary>需要可定位的剪辑 TS 时使用目标目录中的临时路径。</summary>
    private static string TemporaryCutPath(string outputPath, string sourceTs) =>
        Path.Combine(Path.GetDirectoryName(outputPath)!, $".tscutter-cut-{Guid.NewGuid():N}", $"clip.{sourceTs}");

    private static IProgress<T>? Percent<T>(IProgress<double>? progress, Func<T, double> select) =>
        progress is null ? null : new ImmediateProgress<T>(value => progress.Report(select(value)));

    /// <summary>
    /// 写出前预检全部任务：目标不能与任一来源或工程文件相同、不能重复，不覆盖时不能已存在（覆盖时不能是目录）；
    /// 有问题时一个文件都不写。预检只检查，覆盖时已有文件在该项开始写出或发布时才替换。
    /// 预检通过后按顺序执行，每项的主文件与独立音轨一并交付；出错或取消时撤回该项并停止后续任务。
    /// 返回成功完成的任务数；失败时抛出原异常，由调用方按类别输出诊断。
    /// </summary>
    internal static async Task<int> RunClipTasksAsync(CLIText text, IReadOnlyList<ClipTask> tasks,
        IReadOnlyList<string> protectedPaths, string? ffmpegRoot, bool ffmpegLoaded, JsonObject? json, CancellationToken token,
        Action<ExportModifiers, IReadOnlyList<string>>? completed = null, bool overwrite = false)
    {
        var outputs = new HashSet<string>(MediaFileUtil.PathComparer);
        var sources = tasks.Select(task => task.SourcePath).Concat(protectedPaths).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var task in tasks)
        {
            if (!outputs.Add(MediaFileUtil.CanonicalPath(Path.GetFullPath(task.OutputPath))))
                throw new ClipPlanException(text.String_Export_DuplicateOutput(task.OutputPath), ExitCodes.InvalidArguments);
            CheckOutput(task.OutputPath, sources, overwrite);
        }
        if (!ffmpegLoaded && tasks.Any(task => task.NeedsFFmpeg) && LoadFFmpeg(text, ffmpegRoot) is { } unavailable)
            throw new ClipPlanException(null, unavailable);

        var status = new ProgressLine(text);
        var done = 0;
        using var access = new OwnedOutputAccess(text, token, overwrite);
        var previousAccess = MediaFileAccessHost.Current;
        MediaFileAccessHost.Current = access;
        try
        {
            for (var index = 0; index < tasks.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var task = tasks[index];
                var position = index + 1;
                var sideFiles = new AudioRebuildSideFiles(task.OutputPath, hostTracksOwnership: true,
                    temporaryDirectory: task.IntermediateDirectory is { } directory
                        ? () => access.EnsureIntermediateDirectory(directory) : null);
                access.TakeOverCleanup(task.OutputPath);
                ExportModifiers modifiers;
                IReadOnlyList<string> published;
                try
                {
                    modifiers = await task.Run(sideFiles, status.Enabled
                        ? new ImmediateProgress<double>(percent => status.Report("export",
                            text.String_Export_Progress(position, tasks.Count, Path.GetFileName(task.OutputPath)), percent))
                        : null, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    published = sideFiles.Publish(token);
                    token.ThrowIfCancellationRequested();
                }
                catch
                {
                    status.End();
                    sideFiles.Discard();
                    access.CleanUp(task.OutputPath);
                    if (tasks.Count > 1)
                        WriteTaskSummary(text, tasks, done, index, json);
                    throw;
                }
                finally
                {
                    access.EndIntermediateDirectory();
                }
                status.End();
                access.Release(task.OutputPath);
                foreach (var path in published)
                    access.Release(path);
                done++;
                completed?.Invoke(modifiers, published);
            }
        }
        finally
        {
            MediaFileAccessHost.Current = previousAccess;
        }
        return done;
    }

    /// <summary>
    /// 命令行的读写规则（由 overwrite 决定是否替换已有文件，见 <see cref="OutputAccess"/>），
    /// 并为每个任务的输出与中间文件确定唯一的失败清理方。
    /// 文件新建时记录身份，发布时把身份随文件移到目标路径。回滚只删除路径上仍具有该身份的文件。
    /// </summary>
    internal sealed class OwnedOutputAccess(CLIText text, CancellationToken token = default, bool overwrite = false)
        : IMediaFileAccess, IDisposable
    {
        private readonly IMediaFileAccess _inner = OutputAccess(overwrite);
        private readonly ConcurrentDictionary<string, OutputFileOwnership> _owned = new(MediaFileUtil.PathComparer);
        private readonly ConcurrentDictionary<string, byte> _takenOver = new(MediaFileUtil.PathComparer);
        private string? _intermediateDirectory;

        /// <summary>当前在 <see cref="RunClipTasksAsync"/> 中生效的规则；不在其中运行时为 null。</summary>
        public static OwnedOutputAccess? Current => MediaFileAccessHost.Current as OwnedOutputAccess;

        public bool IsRestricted => false;

        public void DemandReadable(string path) => _inner.DemandReadable(path);

        public void DemandOutput(string path) => _inner.DemandOutput(path);

        public void BeginMediaOutput(string path, IEnumerable<string> sources) => _inner.BeginMediaOutput(path, sources);

        public void PublishOutput(string temporaryPath, string outputPath, bool overwrite)
        {
            var temporary = Path.GetFullPath(temporaryPath);
            if (!OperatingSystem.IsWindows() && InIntermediateDirectory(temporary) && InIntermediateDirectory(outputPath))
            {
                PublishIntermediate(temporary, Path.GetFullPath(outputPath), UnixPrivateOutput.TryMoveNoReplace);
                return;
            }

            _inner.PublishOutput(temporary, outputPath, overwrite);
            if (_owned.TryRemove(temporary, out var ownership))
                Register(outputPath, ownership);
        }

        internal void PublishIntermediate(string temporary, string output, Func<string, string, bool> tryMove)
        {
            token.ThrowIfCancellationRequested();
            if (!_owned.TryGetValue(temporary, out var original) || !original.Matches(temporary))
                throw new IOException(text.String_Common_OutputRetained(temporary));
            if (tryMove(temporary, output))
            {
                _owned.TryRemove(temporary, out _);
                Register(output, original);
            }
            else
            {
                // 缺少原子不覆盖移动时，CreateNew 保护目标并登记实际创建的文件。
                using (var source = File.OpenRead(temporary))
                {
                    if (!original.Matches(source.SafeFileHandle))
                        throw new IOException(text.String_Common_OutputRetained(temporary));
                    using var destination = ((IMediaFileAccess)this).OpenOutput(output, FileMode.CreateNew);
                    source.CopyToAsync(destination, token).GetAwaiter().GetResult();
                }
                CleanUp(temporary);
            }
            if (!_owned.TryGetValue(output, out var published) || !published.Matches(output))
                throw new IOException(text.String_Common_OutputRetained(output));
        }

        FileStream IMediaFileAccess.OpenOutput(string path, FileMode mode, FileAccess access, FileShare share,
            int bufferSize, FileOptions options, IEnumerable<string>? sources)
        {
            mode = _inner.PrepareOutput(path, mode, sources);
            FileStream stream;
            try
            {
                stream = new FileStream(path, mode, access, share, bufferSize, options);
            }
            catch (IOException error) when (mode == FileMode.CreateNew && _inner.IsOutputConflict(path))
            {
                throw _inner.OutputConflict(path, error);
            }
            if (mode == FileMode.CreateNew)
                RecordCreated(path, stream);
            return stream;
        }

        void IMediaFileAccess.OutputCreated(string path, FileStream stream) => RecordCreated(path, stream);

        private void RecordCreated(string path, FileStream stream) =>
            Register(path, OutputFileOwnership.Capture(Path.GetFullPath(path), stream.SafeFileHandle, InIntermediateDirectory(path)));

        private void Register(string path, OutputFileOwnership ownership)
        {
            if (!_owned.TryAdd(Path.GetFullPath(path), ownership))
                ownership.Dispose();
        }

        void IMediaFileAccess.DiscardOutput(string path)
        {
            var fullPath = Path.GetFullPath(path);
            if (!_takenOver.ContainsKey(fullPath))
                CleanUp(fullPath);
        }

        /// <summary>外层将负责该路径的失败清理（任务的输出或转封装前的中间文件）。</summary>
        public void TakeOverCleanup(string path) => _takenOver.TryAdd(Path.GetFullPath(path), 0);

        /// <summary>本次运行是否以 CreateNew 新建或发布了该路径上的文件，且尚未清理或交出。</summary>
        public bool Owns(string path) => _owned.ContainsKey(Path.GetFullPath(path));

        /// <summary>任务成功：输出交给用户，本次运行不再负责清理它。</summary>
        public void Release(string path)
        {
            path = Path.GetFullPath(path);
            _takenOver.TryRemove(path, out _);
            if (_owned.TryRemove(path, out var ownership))
                ownership.Dispose();
        }

        private bool InIntermediateDirectory(string path) => _intermediateDirectory is not null &&
            MediaFileUtil.PathComparer.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), _intermediateDirectory);

        public string EnsureIntermediateDirectory(string path)
        {
            path = Path.GetFullPath(path);
            if (_intermediateDirectory is not null)
            {
                if (!MediaFileUtil.PathComparer.Equals(path, _intermediateDirectory))
                    throw new InvalidOperationException("The task already has a different intermediate directory.");
                return path;
            }
            PrivateOutputDirectory.Create(path);
            return _intermediateDirectory = path;
        }

        public void EndIntermediateDirectory()
        {
            if (_intermediateDirectory is not { } directory)
                return;
            foreach (var path in _owned.Keys.Where(InIntermediateDirectory))
                CleanUp(path);
            if (!PrivateOutputDirectory.TryRemoveEmpty(directory))
                ReportRetained(directory);
            _intermediateDirectory = null;
        }

        private void ReportRetained(string path) => CLIConsole.Notice(text.String_Common_OutputRetained(path));

        public void CleanUp(string path)
        {
            path = Path.GetFullPath(path);
            _takenOver.TryRemove(path, out _);
            if (!_owned.TryRemove(path, out var ownership))
                return;
            using (ownership)
            {
                if (!ownership.TryDelete(path, out var retained, privateOutput: InIntermediateDirectory(path)))
                    ReportRetained(retained);
            }
        }

        public void Dispose()
        {
            foreach (var path in _owned.Keys)
                Release(path);
        }
    }

    /// <summary>多项任务中途失败或取消时，列出已完成、失败与未执行的项目（写到标准输出）。</summary>
    private static void WriteTaskSummary(CLIText text, IReadOnlyList<ClipTask> tasks, int done, int failed, JsonObject? json)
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
    private static (string Message, int ExitCode)? DescribeClipFailure(CLIText text, Exception exception, string container = "") =>
        exception is not ClipPlanException && DescribeRemuxFailure(text, container, exception) is { } muxFailure ? muxFailure : exception switch
    {
        ClipPlanException plan when plan.Message.Length > 0 => (plan.Message, plan.ExitCode),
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

    /// <summary>
    /// 帧精确导出前的检查：不受支持的编码或容器在写出前报告；TS 源时间戳需要归一化时自动按桌面端确认后的方式处理，
    /// 并在标准错误上说明。
    /// </summary>
    private static async Task<FrameAccurateExportRequest> PrepareFrameAccurateAsync(CLIText text,
        FrameAccurateExportRequest request, CancellationToken token)
    {
        var first = request.Segments[0];
        using (var input = MediaInputFile.Open(first.SourcePath, () => token.IsCancellationRequested))
        {
            input.LoadStreamInfo();
            var support = FrameAccurateExportService.CheckSupport(input, first.Settings.VideoIndex,
                first.Settings.StreamIndices, first.Settings.Container);
            if (support != FrameAccurateSupport.Supported)
                throw new ClipPlanException(text.String_Cut_FrameAccurateUnsupported(SupportText(text, support)),
                    ExitCodes.InvalidInput);
        }
        if (!await new FrameAccurateExportService().NeedsTimestampNormalizationAsync(request, token).ConfigureAwait(false))
            return request;
        CLIConsole.Warning(text.String_Cut_TimestampsNormalized);
        return request with { NormalizeTimestamps = true };
    }

    /// <summary>
    /// 与桌面端导出前的检查相同：写出 TS 或 M2TS、且不是按节目导出时，检查剪辑起点附近有没有完整的节目表（PAT/PMT）。
    /// 缺少时在切点前后查找可用的节目表，再按 <paramref name="mode"/> 处理：原样导出时在标准错误上说明可用的处理方式；
    /// 补充节目表时把切点附近的 PAT/PMT 补到输出开头；仅导出当前节目时只写出该节目并重建节目表；
    /// 选择停止，或所选方式在这份素材上不可用时，报告并且不写出任何文件。
    /// <paramref name="currentProgram"/> 是剪辑视频所在的节目（帧精确剪辑由导出准备确定）。
    /// 批量导出（<paramref name="batch"/>）与桌面端相同，单项读取出错时不中止整批：尚未确认缺表时跳过检查并提示，
    /// 该项的错误留给导出时报告；已确认缺表但查找节目表出错时按找不回节目表处理。
    /// </summary>
    internal static async Task<ClipTask> ApplyMissingTablesAsync(CLIText text, ClipTask task, MissingTablesMode mode,
        int? currentProgram, CancellationToken token, bool batch = false)
    {
        if (task.Plan is not { ProducesTs: true } plan || task.Options is not { } options)
            return task;
        var name = Path.GetFileName(plan.OutputPath);
        var missing = false;
        TsProgramTableRecovery? recovery;
        try
        {
            if (await FindMissingTablesCutAsync(plan, currentProgram, token).ConfigureAwait(false) is not { } cut)
                return task;
            missing = true;
            recovery = await TsExportProgramTableProbe.InspectNearCutAsync(plan.SourcePath, cut.Position, cut.Program, token)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (batch && !token.IsCancellationRequested &&
                                          exception is IOException or UnauthorizedAccessException or ArgumentException or
                                              NotSupportedException or TsClipMergeException or FFmpegException or
                                              FrameAccurateExportException)
        {
            if (!missing)
            {
                CLIConsole.Warning(text.String_Export_TablesCheckSkipped(name, exception.Message));
                return task;
            }
            recovery = null;
        }

        switch (mode)
        {
            case MissingTablesMode.Keep:
                CLIConsole.Warning($"{text.String_Cut_TablesMissing(name)} {MissingTablesHint(text, recovery)}");
                return task;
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
        options = mode == MissingTablesMode.Supplement
            ? options with { AddProgramTables = true }
            : options with { RecoveredProgramId = recovery!.CurrentProgramId };
        var replanned = plan.Route == ClipExportRoute.FrameAccurate
            ? ClipExportPlanner.Plan(plan.FrameAccurate!, options)
            : ClipExportPlanner.Plan(plan.Transport!, options);
        return CreateClipTask(task.Label, replanned, options, recovery) with { IntermediateDirectory = task.IntermediateDirectory };
    }

    /// <summary>剪辑起点附近缺少节目表时返回第一个片段的起点与当前节目；节目表完整或这类输出不检查时返回 null。</summary>
    private static async Task<(long Position, int? Program)?> FindMissingTablesCutAsync(ClipExportPlan plan, int? currentProgram,
        CancellationToken token)
    {
        if (plan.Route == ClipExportRoute.FrameAccurate)
        {
            var preparation = await new FrameAccurateExportService().PrepareAsync(plan.FrameAccurate!, token)
                .ConfigureAwait(false);
            return preparation.MissingProgramTablePosition is { } position ? (position, preparation.ProgramId) : null;
        }
        if (plan.Route is not (ClipExportRoute.Copy or ClipExportRoute.Merge) || plan.Transport is not { ProgramId: null } request ||
            await TsExportProgramTableProbe.HasTablesAsync(request, token).ConfigureAwait(false))
            return null;
        // 与写出时相同的排序、合并与包对齐规则确定第一个片段的起点。
        await using var input = OpenSource(request.SourcePath);
        var start = request.Ranges.Count == 0 ? 0 : Math.Max(0, request.Ranges.Min(range => range.StartPosition));
        var layout = TsPacketLayout.Detect(input, token, start);
        var ranges = TsClipMerger.NormalizeRanges(request.Ranges, input.Length, layout);
        if (ranges.Count == 0)
            throw new TsClipMergeException(TsClipMergeErrorCode.InvalidRange);
        return (ranges[0].StartPosition, request.AudioDelayProgramId ?? currentProgram);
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

    /// <summary>读取 TS 节目清单（不需要 FFmpeg），用于确定视频与音频 PID。</summary>
    private static async Task<TsCheckResult> ReadTsCatalogAsync(string path, CancellationToken token)
    {
        await using var input = OpenSource(path, TsStreamAnalyzer.ReadBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await TsProgramFilterWriter.ReadCatalogAsync(input, Path.GetFileName(path), token).ConfigureAwait(false);
    }

    /// <summary>合并导出用的音频 PID：只导出一个节目时为该节目的音轨，否则为全部节目的音轨。</summary>
    private static int[] AudioPids(TsCheckResult catalog, int? programId) =>
        catalog.Programs.Values.Where(program => programId is null || program.ProgramNumber == programId)
            .SelectMany(program => program.GetAudioPids()).Distinct().Order().ToArray();

    /// <summary>输出扩展名对应的容器名（小写，不含点）；mts 视同 m2ts。</summary>
    private static string ContainerOf(string path)
    {
        var extension = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        return extension == "mts" ? "m2ts" : extension;
    }

    private static string ClipTime(CLIText text, double? seconds) => seconds is { } value
        ? TsCheckEvent.FormatTime(value) : text.String_Cut_FileEnd;
}

/// <summary>剪辑或导出计划无法执行：在写出前给出说明与退出码。<see cref="Exception.Message"/> 为空表示诊断已输出。</summary>
internal sealed class ClipPlanException(string? message, int exitCode) : Exception(message ?? "")
{
    public int ExitCode { get; } = exitCode;
}
