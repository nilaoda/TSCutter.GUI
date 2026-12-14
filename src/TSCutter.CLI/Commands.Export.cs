using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Editing;
using TSCutter.Core.IO;
using TSCutter.Core.Media;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Editing.Export;
using System.Text.Json.Nodes;

namespace TSCutter.CLI;

internal static partial class Commands
{
    /// <summary>剪辑终点为文件结尾、又不知道视频时长时，合并区间使用的终点时间（只需晚于起点）。</summary>
    private const double UnknownEndSeconds = 1e9;

    /// <summary>
    /// 读取桌面端工程（.tscut）并导出，不修改工程文件。<paramref name="outputPath"/> 不为 null 时把时间线上选中的片段
    /// 合并为一个文件，与桌面端打开同一工程后执行的导出相同；<paramref name="queue"/> 时按保存的顺序执行导出队列。
    /// 源文件不在原位置时，改用工程文件夹中的同名文件，仍须通过保存的指纹校验。
    /// <paramref name="processing"/> 是写出 TS 或 M2TS 时的附加处理；队列中只用于它适用的输出。
    /// </summary>
    internal static async Task<int> ExportAsync(CLIText text, string projectPath, string? outputPath, bool queue,
        string? outputDirectory, TsOutputProcessing processing, string? ffmpegRoot, JsonObject? json,
        CancellationToken token, bool overwrite = false, MissingTablesMode missingTables = MissingTablesMode.Keep)
    {
        projectPath = Path.GetFullPath(projectPath);
        CutterProject project;
        try
        {
            await OpenSource(projectPath).DisposeAsync();
            project = CutterProjectFile.LoadNearSources(projectPath, out var relocated);
            foreach (var (original, moved) in relocated)
                CLIConsole.Notice(text.String_Export_SourceRelocated(original, moved));
        }
        catch (FileNotFoundException missing) when (missing.FileName is { } file && !MediaFileUtil.PathsEqual(file, projectPath))
        {
            CLIConsole.Error(text.String_Export_SourceMissing(file));
            return ExitCodes.FileError;
        }
        catch (ProjectSourceChangedException changed)
        {
            CLIConsole.Error(text.String_Export_SourceMismatch(changed.SourcePath));
            return ExitCodes.InvalidInput;
        }
        catch (Exception exception) when (exception is InvalidDataException or System.Text.Json.JsonException)
        {
            CLIConsole.Error(text.String_Export_ProjectInvalid(exception.Message));
            return ExitCodes.InvalidInput;
        }

        try
        {
            return queue
                ? await ExportQueueAsync(text, projectPath, project, outputDirectory, processing, ffmpegRoot, json,
                    token, overwrite, missingTables)
                : await ExportTimelineAsync(text, projectPath, project, Path.GetFullPath(outputPath!), processing,
                    ffmpegRoot, json, token, overwrite, missingTables);
        }
        catch (Exception exception) when (DescribeClipFailure(text, exception,
                                              outputPath is null ? "" : ContainerOf(outputPath)) is { } failure)
        {
            if (failure.Message.Length > 0)
                CLIConsole.Error(failure.Message);
            return failure.ExitCode;
        }
    }

    // 未参与本次导出的来源（包括合并条目）也不能被覆盖。
    private static IReadOnlyList<string> ProtectedProjectPaths(string projectPath, CutterProject project) =>
        [projectPath, .. CutterProjectFile.EnumerateSources(project).Select(source => source.Path)];

    private static async Task<int> ExportTimelineAsync(CLIText text, string projectPath, CutterProject project,
        string outputPath, TsOutputProcessing processing, string? ffmpegRoot, JsonObject? json,
        CancellationToken token, bool overwrite, MissingTablesMode missingTables)
    {
        if (project.Source is not { } source)
            throw new ClipPlanException(text.String_Export_NoTimeline, ExitCodes.InvalidArguments);
        var selected = project.Clips.Where(clip => clip.IsSelected).ToArray();
        if (selected.Length == 0)
            throw new ClipPlanException(text.String_Export_NoSelection, ExitCodes.InvalidInput);
        var review = selected.Count(clip => clip.NeedsBoundaryReview);
        if (review > 0)
            CLIConsole.Warning(text.String_Export_BoundaryReview(review));

        var inputPath = source.Path;
        var remove = project.ClipMode == ClipListMode.Remove;
        var frameAccurate = project.CutMode == ClipCutMode.FrameAccurate;

        var container = ContainerOf(outputPath);
        var layout = TsPacketLayout.Detect(inputPath, token);
        var sourceTs = layout.GetSupport() == TsPacketLayoutSupport.Supported ? layout.Extension : null;
        // 封装导出的工程按保存的容器输出；TS 工程也能导出为 MKV/MP4。
        var allowed = project.RemuxSettings is { } saved && !frameAccurate
            ? [saved.Container]
            : new[] { sourceTs, "mkv", "mp4" }.OfType<string>().ToArray();
        if (!allowed.Contains(container))
            throw new ClipPlanException(text.String_Export_ContainerMismatch(Path.GetExtension(outputPath),
                string.Join(", ", allowed.Select(value => "." + value))), ExitCodes.InvalidArguments);
        if (OutputProcessingError(text, processing, container) is { } processingError)
            throw new ClipPlanException(processingError, ExitCodes.InvalidArguments);
        if (missingTables != MissingTablesMode.Keep && container is not ("ts" or "m2ts"))
            throw new ClipPlanException(text.String_Cut_MissingTablesNeedsTs, ExitCodes.InvalidArguments);
        var remuxAfter = sourceTs is not null && project.RemuxSettings is null && container is "mkv" or "mp4";
        var finalOutput = outputPath;
        if (remuxAfter)
            outputPath = TemporaryCutPath(finalOutput, sourceTs!);
        var cutContainer = remuxAfter ? sourceTs! : container;

        var delayMs = project.AudioDelayEnabled ? AudioDelay.Clamp(project.AudioDelayMs) : 0;
        var rebuild = AudioRebuildPlan.Create(project.DolbyE ?? [], project.ChannelMerge);
        IReadOnlyList<int>? excluded = project.ExcludedTsPids is { Count: > 0 } pids ? pids : null;
        var label = Path.GetFileName(finalOutput);
        // requested 保留工程中的片段顺序；输出与 kept 按素材中的位置排序并合并。
        var requested = selected.Select(clip => new ClipSpan(clip.StartTime, clip.EndPosition < 0 ? null : clip.EndTime)).ToArray();
        IReadOnlyList<ClipSpan> removedSpans = remove ? MergeSpans(requested) : [];
        ClipTask task;
        IReadOnlyList<ClipSpan> kept;
        var ffmpegLoaded = false;

        if (frameAccurate || remuxAfter || project.RemuxSettings is null && sourceTs is null)
        {
            if (LoadFFmpeg(text, ffmpegRoot) is { } unavailable)
                return unavailable;
            ffmpegLoaded = true;
        }

        if (remuxAfter && rebuild is { } audio)
            CheckPcmContainer(text, audio, container, cutContainer);

        if (frameAccurate)
        {
            using var index = OpenIndex(text, inputPath, project.PreviewSelection, null, null, token);
            var settings = FrameAccurateSettings(inputPath, index, cutContainer, sourceTs, null, excluded);
            if (project.RemuxSettings is { } remuxSaved && sourceTs is null)
                settings.StreamIndices = settings.StreamIndices.Where(remuxSaved.StreamIndices.Contains).ToList();
            settings.AudioDelayMs = delayMs;
            var segments = new List<FrameAccurateExportSegment>();
            if (remove)
            {
                var keptRanges = ClipRangePlanner.Complement(selected.Select(RemovedRange.FromClip),
                    new KeptBoundary(0, index.OriginPts, 0), index.Duration);
                if (keptRanges.Count == 0)
                    throw new ClipPlanException(text.String_Cut_NothingLeft, ExitCodes.InvalidInput);
                segments.AddRange(keptRanges.Select(range => ClipExportSegments.FrameAccurate(inputPath, range, settings, endExclusive: true)));
            }
            else
                segments = FrameAccurateClipSegments(inputPath, selected, index.OriginPts, settings);
            kept = FrameAccurateSpans(index, segments);
            var request = await PrepareFrameAccurateAsync(text, new FrameAccurateExportRequest(outputPath, segments), token);
            task = FrameAccurateTask(label, request, rebuild, excluded, processing);
        }
        else if (project.RemuxSettings is { } remuxSettings)
        {
            var settings = remuxSettings.Snapshot();
            settings.AudioDelayMs = delayMs;
            IReadOnlyList<RemuxExportSegment> segments;
            if (remove)
            {
                var keptRanges = ClipRangePlanner.Complement(selected.Select(RemovedRange.FromClip),
                    new KeptBoundary(0, 0, 0), double.PositiveInfinity);
                if (keptRanges.Count == 0)
                    throw new ClipPlanException(text.String_Cut_NothingLeft, ExitCodes.InvalidInput);
                segments = keptRanges.Select(range => ClipExportSegments.Remux(inputPath, range, settings, endExclusive: true)).ToArray();
            }
            else
                segments = MergedRemuxSegments(inputPath, selected, settings);
            kept = RemuxSpans(segments);
            task = RemuxTask(label, new RemuxExportRequest(outputPath, segments), processing);
        }
        else
        {
            var catalog = await ReadTsCatalogAsync(inputPath, token);
            var programId = project.ExportCurrentProgramOnly && catalog.Programs.Count > 1 ? project.PreviewSelection?.ProgramId : null;
            var videoPid = project.PreviewSelection?.StreamId ??
                           catalog.Programs.Values.SelectMany(program => program.GetVideoPids()).DefaultIfEmpty(-1).First();
            IReadOnlyList<TsClipMergeRange> ranges;
            if (remove)
            {
                var keptRanges = ClipRangePlanner.Complement(selected.Select(RemovedRange.FromClip),
                    new KeptBoundary(0, 0, 0), double.PositiveInfinity);
                if (keptRanges.Count == 0)
                    throw new ClipPlanException(text.String_Cut_NothingLeft, ExitCodes.InvalidInput);
                // TS 关键帧剪辑从删除终点画面所在的包开始保留；旧工程中未记录该位置时需要在桌面端重新标记终点。
                if (keptRanges.Any(range => range.Start.Position < 0))
                    throw new ClipPlanException(text.String_Cut_PointsRemarkEnd, ExitCodes.InvalidInput);
                ranges = keptRanges.Select(range =>
                    ClipExportSegments.Transport(range, Math.Max(UnknownEndSeconds, range.Start.Time + 1))).ToArray();
            }
            else
                ranges = selected.Select(clip => ClipExportSegments.Transport(ClipExportSegments.FromClip(clip),
                    Math.Max(UnknownEndSeconds, clip.StartTime + 1))).ToArray();
            ranges = FinalTsRanges(inputPath, ranges);
            kept = TsSpans(ranges);
            if (!remove && ranges.Count == 1)
                task = TsSingleTask(label, inputPath, outputPath, ranges[0].StartPosition, ranges[0].EndPosition, programId,
                    delayMs, project.PreviewSelection?.ProgramId, rebuild, excluded, processing);
            else
            {
                var request = new TsClipMergeRequest
                {
                    SourcePath = inputPath, OutputPath = outputPath, ProgramId = programId, VideoPid = videoPid,
                    AudioPids = AudioPids(catalog, programId), Ranges = ranges,
                    AudioOffset90k = AudioDelay.To90k(delayMs), AudioDelayProgramId = project.PreviewSelection?.ProgramId
                };
                task = TsMergeTask(label, request, rebuild, excluded, processing);
            }
        }

        if (remuxAfter)
            task = RemuxedTask(text, task, finalOutput, container);
        else
            task = await ApplyMissingTablesAsync(text, task, missingTables, project.PreviewSelection?.ProgramId, token);
        IReadOnlyList<string> flacFiles = [];
        await RunClipTasksAsync(text, [task], ProtectedProjectPaths(projectPath, project), ffmpegRoot, ffmpegLoaded,
            json, token, (_, published) => flacFiles = published, overwrite);
        if (json is not null)
            json["project"] = projectPath;
        else
            WriteTextField(text.String_Export_Project, projectPath);
        WriteCutSummary(text, new CutPlan(task, remove, frameAccurate, requested, kept, removedSpans), finalOutput, json, flacFiles);
        return ExitCodes.Success;
    }

    /// <summary>
    /// 按保存的顺序执行导出队列。每项使用保存的来源、切点、节目、导出设置与目标；删除模式下加入队列的项目已是实际输出的片段，
    /// 直接执行，不再取反。写出前预检整个队列：帧精确支持、目标冲突与重名，有问题时一项都不写。
    /// TS 输出处理用于写出 TS 或 M2TS 的项目（去除纯填充包只用于 188 字节包的 TS）；没有任何项目适用某个处理时报错。
    /// </summary>
    private static async Task<int> ExportQueueAsync(CLIText text, string projectPath, CutterProject project,
        string? outputDirectory, TsOutputProcessing processing, string? ffmpegRoot, JsonObject? json,
        CancellationToken token, bool overwrite, MissingTablesMode missingTables)
    {
        if (project.Queue.Count == 0)
            throw new ClipPlanException(text.String_Export_QueueEmpty, ExitCodes.InvalidInput);
        if (outputDirectory is not null)
        {
            outputDirectory = Path.GetFullPath(outputDirectory);
            if (!Directory.Exists(outputDirectory))
                throw new OutputDirectoryNotFoundException(outputDirectory);
        }
        var ffmpegLoaded = false;
        if (project.Queue.Any(item => item.FrameAccurate is not null))
        {
            if (LoadFFmpeg(text, ffmpegRoot) is { } unavailable)
                return unavailable;
            ffmpegLoaded = true;
        }

        var tasks = new List<ClipTask>();
        foreach (var item in project.Queue)
        {
            var source = item.Source.Path;
            var output = outputDirectory is null
                ? item.OutputFilePath
                : Path.Combine(outputDirectory, CutterProjectFile.GetSourceFileName(item.OutputFilePath));
            var label = Path.GetFileName(output);
            var delayMs = AudioDelay.Clamp(item.AudioDelayMs);
            IReadOnlyList<int>? excluded = item.ExcludedPids is { Count: > 0 } pids ? pids : null;
            if (item.FrameAccurate is { } saved)
            {
                var settings = saved.Snapshot();
                settings.AudioDelayMs = delayMs;
                var request = await PrepareFrameAccurateAsync(text, new FrameAccurateExportRequest(output,
                    [new FrameAccurateExportSegment(source, item.StartPts, item.EndPts, settings,
                        StartSignature: item.StartSignature, EndSignature: item.EndSignature)]), token);
                tasks.Add(FrameAccurateTask(label, request, item.AudioRebuild, excluded, processing));
            }
            else if (item.RemuxSettings is { } remux)
            {
                var settings = remux.Snapshot();
                settings.AudioDelayMs = delayMs;
                tasks.Add(RemuxTask(label, new RemuxExportRequest(output, [new RemuxExportSegment(source, item.StartTime,
                    item.EndPosition < 0 ? null : item.EndTime, settings, StartSignature: item.StartSignature,
                    EndSignature: item.EndSignature)]), processing));
            }
            else
            {
                // 关键帧剪辑按来源的包长写出，M2TS 来源不去除纯填充包。
                var itemProcessing = processing.HasFlag(TsOutputProcessing.RemoveStuffingPackets) &&
                                     TsPacketLayout.Detect(source, token).Extension == "m2ts"
                    ? processing & ~TsOutputProcessing.RemoveStuffingPackets : processing;
                tasks.Add(TsSingleTask(label, source, output, item.StartPosition, item.EndPosition, item.ProgramId, delayMs,
                    item.AudioDelayProgramId, item.AudioRebuild, excluded, itemProcessing));
            }
        }
        foreach (var (flag, option, _) in ProcessingOptions)
            if (processing.HasFlag(flag) && !tasks.Any(task => task.Plan?.OutputProcessing.HasFlag(flag) == true))
                throw new ClipPlanException(text.String_Export_QueueProcessingUnused(option), ExitCodes.InvalidArguments);
        if (missingTables != MissingTablesMode.Keep && !tasks.Any(task => task.Plan?.ProducesTs == true))
            throw new ClipPlanException(text.String_Cut_MissingTablesNeedsTs, ExitCodes.InvalidArguments);
        // 与桌面端批量导出相同，一种处理方式用于全部缺少节目表的项目；任何一项不能这样处理时一项都不写。
        for (var index = 0; index < tasks.Count; index++)
            tasks[index] = await ApplyMissingTablesAsync(text, tasks[index], missingTables, null, token, batch: true);

        await RunClipTasksAsync(text, tasks, ProtectedProjectPaths(projectPath, project), ffmpegRoot, ffmpegLoaded,
            json, token, overwrite: overwrite);
        if (json is not null)
            json["project"] = projectPath;
        else
            WriteTextField(text.String_Export_Project, projectPath);
        if (json is null)
            WriteTextField(text.String_Export_Items, Invariant(tasks.Count));
        WriteTaskSummary(text, tasks, tasks.Count, -1, json);
        return ExitCodes.Success;
    }
}
