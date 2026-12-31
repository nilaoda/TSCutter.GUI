using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.Editing;
using TSCutter.Core.IO;
using TSCutter.Core.Media;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;

namespace TSCutter.FFmpeg.Editing.Export;

/// <summary>工程时间线写出片段的方式。</summary>
internal enum TimelineExportMode
{
    /// <summary>片段合并为一个文件。</summary>
    Merge,

    /// <summary>每个片段各写一个文件。</summary>
    Separate,

    /// <summary>名称相同的片段合并为一个文件，没有名称的片段各写一个文件。</summary>
    ByName
}

/// <summary>
/// 从时间线中选择的片段与写出方式。<see cref="Clips"/> 是从 1 起的序号或序号范围（如 "1,3-5"），或表示全部片段的 "all"；
/// <see cref="Names"/> 是片段名称，选中两者之一匹配的片段。两者都为空时使用工程中勾选的片段，与桌面端导出相同。
/// </summary>
internal sealed record ExportClipSelection(IReadOnlyList<string> Clips, IReadOnlyList<string> Names, TimelineExportMode Mode)
{
    public static ExportClipSelection Default { get; } = new([], [], TimelineExportMode.Merge);
}

/// <summary>工程时间线导出的一个目标文件与写入其中的片段（按工程中的顺序）。</summary>
internal sealed record TimelineOutput(string Path, IReadOnlyList<ProjectClip> Clips);

/// <summary>工程导出的规划选项。</summary>
internal sealed class ProjectExportOptions
{
    /// <summary>写出 TS 或 M2TS 时的附加处理；导出队列中只用于它适用的输出。</summary>
    public TsOutputProcessing Processing { get; init; }

    /// <summary>输出必须是 TS 或 M2TS（例如要求处理缺少的节目表时）；导出队列中至少要有一项写出 TS。</summary>
    public bool RequireTsOutput { get; init; }

    /// <summary>
    /// 音频相对视频的延迟（毫秒，见 <see cref="AudioDelay"/>），代替工程中保存的数值；为 null 时使用保存的数值。
    /// 导出队列中的每一项始终使用它自己的值。
    /// </summary>
    public int? AudioDelayMs { get; init; }

    /// <summary>是否应用音频延迟，代替工程中保存的开关；为 null 时，给出 <see cref="AudioDelayMs"/> 即应用，否则按保存的开关。</summary>
    public bool? AudioDelayEnabled { get; init; }

    /// <summary>实际应用的音频延迟（毫秒），不应用时为 0。剪辑点文件没有保存延迟，不给参数。</summary>
    public int AppliedAudioDelay(int savedMs = 0, bool savedEnabled = false) =>
        AudioDelayEnabled ?? (AudioDelayMs is not null || savedEnabled) ? AudioDelay.Clamp(AudioDelayMs ?? savedMs) : 0;

    /// <summary>规划需要读取媒体时调用，加载不了 FFmpeg 时由它抛出；第一次调用之后不再调用。</summary>
    public Action? EnsureFFmpeg { get; init; }

    /// <summary>帧精确导出的 TS 来源时间戳需要归一化，已按桌面端确认后的方式处理。参数为输出路径。</summary>
    public Action<string>? TimestampsNormalized { get; init; }

    /// <summary>
    /// 容器无法保留、因此没有输出的轨道：按工程保存的换封装容器导出，或 MP4、MKV 等来源输出 TS 时。参数为容器与这些轨道的说明，每个来源只调用一次。
    /// </summary>
    public Action<string, IReadOnlyList<string>>? UnsupportedTracksExcluded { get; init; }

    /// <summary>
    /// 每个直接写出的任务（不是先剪辑再封装为其他容器的任务）规划完成后调用，可以换成另一个任务，例如处理缺少的节目表。
    /// 参数为任务与所剪视频所在的节目。
    /// </summary>
    public Func<ClipExportTask, int?, Task<ClipExportTask>>? Prepare { get; init; }
}

/// <summary>
/// 由桌面端工程（.tscut）得出导出任务，与桌面端打开同一工程后执行的导出相同：时间线上的片段合并为一个或多个文件，
/// 或按保存的顺序执行导出队列。只规划，不写出；任务交给 <see cref="ClipExportRunner"/> 执行。
/// </summary>
internal static class ProjectExportPlanner
{
    /// <summary>剪辑终点为文件结尾、又不知道视频时长时，合并区间使用的终点时间（只需晚于起点）。</summary>
    private const double UnknownEndSeconds = 1e9;

    /// <summary>导出时不能被覆盖的文件：工程文件与工程中的全部来源（包括未参与本次导出的拼接条目）。</summary>
    public static IReadOnlyList<string> ProtectedPaths(string projectPath, CutterProject project) =>
        [projectPath, .. CutterProjectFile.EnumerateSources(project).Select(source => source.Path)];

    /// <summary>代替序号，选择全部片段，包括工程中没有勾选的片段。</summary>
    public const string AllClips = "all";

    private static bool IsAllClips(string value) => string.Equals(value.Trim(), AllClips, StringComparison.OrdinalIgnoreCase);

    /// <summary>选择片段的写法是否有效：<see cref="AllClips"/>，或 <see cref="TryParseClipNumbers"/> 接受的序号。</summary>
    public static bool IsValidClipChoice(string value) => IsAllClips(value) || TryParseClipNumbers(value, out _);

    /// <summary>解析片段序号：逗号分隔的序号或 "起-止" 范围，序号从 1 起，范围的终点不小于起点。</summary>
    public static bool TryParseClipNumbers(string value, out List<(int First, int Last)> ranges)
    {
        ranges = [];
        foreach (var part in value.Split(','))
        {
            var item = part.Trim();
            var dash = item.IndexOf('-');
            var first = dash < 0 ? item : item[..dash].TrimEnd();
            var last = dash < 0 ? item : item[(dash + 1)..].TrimStart();
            if (!int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var from) ||
                !int.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out var to) || from < 1 || to < from)
                return false;
            ranges.Add((from, to));
        }
        return true;
    }

    /// <summary>片段名称去掉首尾空白，按名称选择和分组时使用。</summary>
    public static string ClipName(ProjectClip clip) => clip.Name?.Trim() ?? "";

    /// <summary>
    /// 按序号与名称选出时间线上的片段，保持工程中的顺序；都未指定时使用工程中勾选的片段。
    /// 名称去掉首尾空白后逐字比较，一个名称选中所有同名的片段。
    /// </summary>
    public static ProjectClip[] SelectTimelineClips(CutterProject project, ExportClipSelection? selection)
    {
        if (project.Source is null)
            throw new ClipExportPlanException(ClipExportPlanError.NoTimeline);
        if (project.Clips.Count == 0)
            throw new ClipExportPlanException(ClipExportPlanError.NoClips);
        if (selection is null || selection.Clips.Count == 0 && selection.Names.Count == 0)
        {
            var selected = project.Clips.Where(clip => clip.IsSelected).ToArray();
            return selected.Length > 0
                ? selected
                : throw new ClipExportPlanException(ClipExportPlanError.NoSelection);
        }

        var chosen = new bool[project.Clips.Count];
        foreach (var value in selection.Clips)
        {
            if (IsAllClips(value))
            {
                Array.Fill(chosen, true);
                continue;
            }
            if (!TryParseClipNumbers(value, out var ranges))
                throw new ClipExportPlanException(ClipExportPlanError.InvalidClipNumbers, value);
            foreach (var (first, last) in ranges)
            {
                if (last > chosen.Length)
                    throw new ClipExportPlanException(ClipExportPlanError.ClipNotFound, last, chosen.Length);
                for (var number = first; number <= last; number++)
                    chosen[number - 1] = true;
            }
        }
        foreach (var value in selection.Names)
        {
            var name = value.Trim();
            var found = false;
            for (var index = 0; index < chosen.Length; index++)
            {
                if (ClipName(project.Clips[index]) != name)
                    continue;
                chosen[index] = true;
                found = true;
            }
            if (found)
                continue;
            var names = project.Clips.Select(ClipName).Where(clipName => clipName.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
            throw new ClipExportPlanException(ClipExportPlanError.ClipNameNotFound, name, string.Join(", ", names));
        }
        return project.Clips.Where((_, index) => chosen[index]).ToArray();
    }

    /// <summary>
    /// 按名称分组：同名的片段为一组，没有名称的片段各自成组；组内保持工程中的顺序，各组按第一个片段在素材中的位置排列。
    /// </summary>
    public static List<ProjectClip[]> GroupClipsByName(IReadOnlyList<ProjectClip> clips) =>
        ClipOutputNaming.GroupByName(clips, clip => clip.Name, clip => clip.StartTime);

    /// <summary>
    /// 写出多个文件时使用的格式，与桌面端分别导出相同：封装导出的工程按保存的容器，TS 来源按保存的换封装容器或来源的包格式，
    /// 其他来源保持原格式（见 <see cref="RemuxExportService.SourceContainer(string, CancellationToken)"/>，需要 FFmpeg）。
    /// </summary>
    public static string TimelineContainer(CutterProject project, Action? ensureFFmpeg, CancellationToken token)
    {
        if (project.RemuxSettings is { Container: var saved } &&
            (project.Source!.Disc is not null || project.CutMode != ClipCutMode.FrameAccurate ||
             RemuxContainers.IsValid(saved) || saved == "ts"))
            return saved;
        var layout = TsPacketLayout.Detect(project.Source!.Path, token);
        if (layout.GetSupport() == TsPacketLayoutSupport.Supported)
            return project.TsExportContainer is { } container and not "ts" ? container : layout.Extension;
        ensureFFmpeg?.Invoke();
        return RemuxExportService.SourceContainer(project.Source!.Path, token);
    }

    /// <summary>
    /// 每个片段（<see cref="TimelineExportMode.Separate"/>）或每个名称（<see cref="TimelineExportMode.ByName"/>）各写一个文件到
    /// <paramref name="outputDirectory"/>，只用于保留模式。按名称写出的文件以名称命名，其他文件按桌面端的默认规则
    /// （来源文件名加起止时间）命名；文件名重复时加序号，不避开已有文件（是否覆盖由执行时决定）。
    /// </summary>
    public static IReadOnlyList<TimelineOutput> TimelineFileOutputs(CutterProject project, string outputDirectory,
        ExportClipSelection selection, Action? ensureFFmpeg, CancellationToken token)
    {
        var clips = SelectTimelineClips(project, selection);
        if (project.ClipMode == ClipListMode.Remove)
            throw new ClipExportPlanException(ClipExportPlanError.FilesNeedKeepMode);
        outputDirectory = Path.GetFullPath(outputDirectory);
        if (!Directory.Exists(outputDirectory))
            throw new OutputDirectoryNotFoundException(outputDirectory);

        var inputPath = project.Source!.Path;
        var extension = TimelineContainer(project, ensureFFmpeg, token);
        if (project.TsExportContainer is null)
            extension = RemuxContainers.FileExtension(extension, inputPath);
        var groups = selection.Mode == TimelineExportMode.ByName
            ? GroupClipsByName(clips)
            : clips.Select(clip => new[] { clip }).ToList();
        var reserved = new HashSet<string>(MediaFileUtil.PathComparer);
        var outputs = new List<TimelineOutput>();
        for (var index = 0; index < groups.Count; index++)
        {
            var group = groups[index];
            var first = group[0];
            var fileName = selection.Mode == TimelineExportMode.ByName && ClipName(first).Length > 0
                ? ClipOutputNaming.GenerateGroupName(ClipName(first), inputPath, index + 1,
                    group.Min(clip => clip.StartTime), group.Max(clip => clip.EndTime), extension)
                : ClipOutputNaming.Generate(ClipOutputNaming.DefaultTemplate, inputPath, ClipName(first),
                    project.Clips.IndexOf(first) + 1, first.StartTime, first.EndTime, extension);
            outputs.Add(new TimelineOutput(ClipOutputNaming.UniquePath(outputDirectory, fileName, reserved, avoidExisting: false),
                group));
        }
        return outputs;
    }

    /// <summary>
    /// 把时间线上的片段写入一个或多个文件，每个文件中的片段按素材中的位置合并，与桌面端合并导出相同。
    /// 同一来源的帧索引和节目表只读取一次，供全部文件使用。返回每个文件的计划，顺序与 <paramref name="outputs"/> 相同。
    /// </summary>
    public static async Task<IReadOnlyList<CutPlan>> PlanTimelineAsync(CutterProject project,
        IReadOnlyList<TimelineOutput> outputs, ProjectExportOptions options, CancellationToken token)
    {
        var inputPath = project.Source!.Path;
        var remove = project.ClipMode == ClipListMode.Remove;
        var frameAccurate = project.CutMode == ClipCutMode.FrameAccurate;
        var processing = options.Processing;
        // 光盘来源可以是文件夹，按标题读取，不作为文件检测；只能输出工程保存的容器，轨道是按该容器选择的。
        var disc = project.RemuxSettings?.Disc;
        var layout = disc is null ? TsPacketLayout.Detect(inputPath, token) : default;
        var sourceTs = disc is null && layout.GetSupport() == TsPacketLayoutSupport.Supported ? layout.Extension : null;
        // 封装导出的工程按保存的容器输出；TS 工程也能导出为 MKV/MP4。
        var allowed = project.RemuxSettings is { } saved && (!frameAccurate || disc is not null)
            ? [saved.Container]
            : sourceTs is not null ? new[] { sourceTs, "mkv", "mp4" } : ["mkv", "mp4", "mov", "m4v", "webm", "ts"];
        var delayMs = options.AppliedAudioDelay(project.AudioDelayMs, project.AudioDelayEnabled);
        var rebuild = AudioRebuildPlan.Create(project.DolbyE ?? [], project.ChannelMerge);
        IReadOnlyList<int>? excluded = project.ExcludedTsPids is { Count: > 0 } pids ? pids : null;
        var languages = project.TsAudioLanguages;
        var ffmpegLoaded = false;
        MediaClipIndex? clipIndex = null;
        TsCheckResult? tsCatalog = null;
        var unsupportedChecked = false;
        var plans = new List<CutPlan>();
        try
        {
            foreach (var output in outputs)
            {
                var outputPath = output.Path;
                var selected = output.Clips;
                var container = ClipCutPlanning.ContainerOf(outputPath);
                if (!allowed.Contains(container))
                    throw new ClipExportPlanException(ClipExportPlanError.ContainerMismatch, Path.GetExtension(outputPath),
                        string.Join(", ", allowed.Select(value => "." + value)));
                ClipCutPlanning.CheckOutputProcessing(processing, container);
                if (options.RequireTsOutput && container is not ("ts" or "m2ts"))
                    throw new ClipExportPlanException(ClipExportPlanError.TsOutputRequired);
                var remuxAfter = sourceTs is not null && project.RemuxSettings is null && container is "mkv" or "mp4";
                var finalOutput = outputPath;
                if (remuxAfter)
                    outputPath = ClipExportTask.TemporaryCutPath(finalOutput, sourceTs!);
                var cutContainer = remuxAfter ? sourceTs! : container;
                var label = Path.GetFileName(finalOutput);
                // requested 保留工程中的片段顺序；输出与 kept 按素材中的位置排序并合并。
                var requested = selected.Select(clip => new ClipSpan(clip.StartTime, clip.EndPosition < 0 ? null : clip.EndTime)).ToArray();
                IReadOnlyList<ClipSpan> removedSpans = remove ? ClipCutPlanning.MergeSpans(requested) : [];
                ClipExportTask task;
                IReadOnlyList<ClipSpan> kept;

                if (!ffmpegLoaded && (frameAccurate || remuxAfter || project.RemuxSettings is null && sourceTs is null))
                {
                    options.EnsureFFmpeg?.Invoke();
                    ffmpegLoaded = true;
                }

                if (remuxAfter && rebuild is { } audio)
                    ClipCutPlanning.CheckPcmContainer(audio, container, cutContainer);
                // 与桌面端相同：使用工程中选择的容器时，自动排除它无法保留的轨道；另外指定的容器仍要求保留全部轨道。
                if (remuxAfter && container == project.TsExportContainer && !unsupportedChecked)
                {
                    unsupportedChecked = true;
                    // 仅导出当前节目时只看该节目的轨道，其他节目的轨道本来就不输出。
                    IReadOnlyCollection<int>? programPids = null;
                    if (project is { ExportCurrentProgramOnly: true, PreviewSelection.ProgramId: { } exported })
                    {
                        tsCatalog ??= await ClipCutPlanning.ReadTsCatalogAsync(inputPath, token);
                        if (tsCatalog.Programs.Count > 1 && tsCatalog.Programs.TryGetValue(exported, out var program))
                            programPids = program.StreamDefinitions.Keys.ToArray();
                    }
                    var streams = (await new MediaMuxService().ProbeAsync(inputPath, token)).AllStreams
                        .Where(stream => stream.Pid is { } pid && excluded?.Contains(pid) != true &&
                                         programPids?.Contains(pid) != false).ToArray();
                    // 所剪的视频始终保留；容器不支持它时由封装器报错，不能写出没有画面的文件。
                    var mainVideo = project.PreviewSelection?.StreamId ??
                                    streams.FirstOrDefault(stream => stream.Type == AVMediaType.AVMEDIA_TYPE_VIDEO)?.Pid;
                    var unsupported = ClipCutPlanning.UnsupportedPids(streams.Where(stream => stream.Pid != mainVideo).Select(stream =>
                        (stream.Pid!.Value, stream.IsSelectable && stream.CanCopyTo(container))), rebuild);
                    if (unsupported.Count > 0)
                    {
                        excluded = [.. excluded ?? [], .. unsupported];
                        options.UnsupportedTracksExcluded?.Invoke(container, streams
                            .Where(stream => unsupported.Contains(stream.Pid!.Value))
                            .Select(stream => $"0x{stream.Pid:X4} {stream.Codec}".TrimEnd()).ToArray());
                    }
                }

                if (disc is not null)
                {
                    var settings = project.RemuxSettings!.Snapshot();
                    settings.AudioDelayMs = delayMs;
                    (task, kept) = await PlanDiscAsync(project, selected, label, outputPath, settings, options, token);
                }
                else if (frameAccurate)
                {
                    var index = clipIndex ??= ClipCutPlanning.OpenIndex(inputPath, project.PreviewSelection, null, null, token);
                    var settings = ClipCutPlanning.FrameAccurateSettings(inputPath, index, cutContainer, sourceTs, null, excluded,
                        tracksExcluded: unsupportedChecked ? null : options.UnsupportedTracksExcluded,
                        streamIndices: sourceTs is null ? project.RemuxSettings?.StreamIndices : null);
                    unsupportedChecked = true;
                    settings.AudioDelayMs = delayMs;
                    if (sourceTs is null)
                        settings.AudioLanguages = AudioTrackLanguages.Snapshot(project.RemuxSettings?.AudioLanguages);
                    var segments = new List<FrameAccurateExportSegment>();
                    if (remove)
                    {
                        var keptRanges = ClipRangePlanner.Complement(selected.Select(RemovedRange.FromClip),
                            new KeptBoundary(0, index.OriginPts, 0), index.Duration);
                        if (keptRanges.Count == 0)
                            throw new ClipExportPlanException(ClipExportPlanError.NothingLeft);
                        segments.AddRange(keptRanges.Select(range => ClipExportSegments.FrameAccurate(inputPath, range, settings, endExclusive: true)));
                    }
                    else
                        segments = ClipCutPlanning.FrameAccurateClipSegments(inputPath, selected, index.OriginPts, settings);
                    kept = ClipCutPlanning.FrameAccurateSpans(index, segments);
                    var request = await ClipCutPlanning.PrepareFrameAccurateAsync(new FrameAccurateExportRequest(outputPath, segments),
                        options.TimestampsNormalized is { } normalized ? () => normalized(finalOutput) : null, token);
                    task = ClipExportTask.FrameAccurate(label, request, rebuild, excluded, processing, audioLanguages: languages);
                }
                else if (project.RemuxSettings is not null || sourceTs is null)
                {
                    // 不是由桌面端保存的工程可以没有封装导出设置，此时输出全部轨道。
                    var settings = project.RemuxSettings?.Snapshot();
                    if (settings is null)
                    {
                        clipIndex ??= ClipCutPlanning.OpenIndex(inputPath, project.PreviewSelection, null, null, token);
                        settings = ClipCutPlanning.RemuxSettings(inputPath, clipIndex, container, null, delayMs,
                            unsupportedChecked ? null : options.UnsupportedTracksExcluded);
                        unsupportedChecked = true;
                    }
                    settings.AudioDelayMs = delayMs;
                    IReadOnlyList<RemuxExportSegment> segments;
                    if (remove)
                    {
                        var keptRanges = ClipRangePlanner.Complement(selected.Select(RemovedRange.FromClip),
                            new KeptBoundary(0, 0, 0), double.PositiveInfinity);
                        if (keptRanges.Count == 0)
                            throw new ClipExportPlanException(ClipExportPlanError.NothingLeft);
                        segments = keptRanges.Select(range => ClipExportSegments.Remux(inputPath, range, settings, endExclusive: true)).ToArray();
                    }
                    else
                        segments = ClipCutPlanning.MergedRemuxSegments(inputPath, selected, settings);
                    kept = ClipCutPlanning.RemuxSpans(segments);
                    task = ClipExportTask.Remux(label, new RemuxExportRequest(outputPath, segments), processing);
                }
                else
                {
                    var catalog = tsCatalog ??= await ClipCutPlanning.ReadTsCatalogAsync(inputPath, token);
                    var programId = project.ExportCurrentProgramOnly && catalog.Programs.Count > 1 ? project.PreviewSelection?.ProgramId : null;
                    var videoPid = project.PreviewSelection?.StreamId ??
                                   catalog.Programs.Values.SelectMany(program => program.GetVideoPids()).DefaultIfEmpty(-1).First();
                    IReadOnlyList<TsClipMergeRange> ranges;
                    if (remove)
                    {
                        var keptRanges = ClipRangePlanner.Complement(selected.Select(RemovedRange.FromClip),
                            new KeptBoundary(0, 0, 0), double.PositiveInfinity);
                        if (keptRanges.Count == 0)
                            throw new ClipExportPlanException(ClipExportPlanError.NothingLeft);
                        // TS 关键帧剪辑从删除终点画面所在的包开始保留；旧工程中未记录该位置时需要在桌面端重新标记终点。
                        if (keptRanges.Any(range => range.Start.Position < 0))
                            throw new ClipExportPlanException(ClipExportPlanError.RemarkEnd);
                        ranges = keptRanges.Select(range =>
                            ClipExportSegments.Transport(range, Math.Max(UnknownEndSeconds, range.Start.Time + 1))).ToArray();
                    }
                    else
                        ranges = selected.Select(clip => ClipExportSegments.Transport(ClipExportSegments.FromClip(clip),
                            Math.Max(UnknownEndSeconds, clip.StartTime + 1))).ToArray();
                    ranges = ClipCutPlanning.FinalTsRanges(inputPath, ranges);
                    kept = ClipCutPlanning.TsSpans(ranges);
                    if (!remove && ranges.Count == 1)
                        task = ClipExportTask.TsSingle(label, inputPath, outputPath, ranges[0].StartPosition, ranges[0].EndPosition,
                            programId, delayMs, project.PreviewSelection?.ProgramId, rebuild, excluded, processing, audioLanguages: languages);
                    else
                    {
                        var request = new TsClipMergeRequest
                        {
                            SourcePath = inputPath, OutputPath = outputPath, ProgramId = programId, VideoPid = videoPid,
                            AudioPids = ClipCutPlanning.AudioPids(catalog, programId), Ranges = ranges,
                            AudioOffset90k = AudioDelay.To90k(delayMs), AudioDelayProgramId = project.PreviewSelection?.ProgramId
                        };
                        task = ClipExportTask.TsMerge(label, request, rebuild, excluded, processing, languages);
                    }
                }

                if (!remuxAfter && options.Prepare is { } prepare)
                    task = await prepare(task, project.PreviewSelection?.ProgramId);
                // TS 的帧精确剪辑只写出所剪视频所在的节目。
                var applied = task.Plan!;
                var writtenProgram = frameAccurate && sourceTs is not null ? project.PreviewSelection?.ProgramId : applied.ProgramId;
                if (writtenProgram is not null && (applied.ExcludedPids.Count > 0 || applied.AudioLanguages is not null || applied.AudioRebuild is not null))
                    tsCatalog ??= await ClipCutPlanning.ReadTsCatalogAsync(inputPath, token);
                applied = AppliedSettings(applied, writtenProgram, tsCatalog);
                if (remuxAfter)
                    task = task.ThenRemux(finalOutput, container);
                plans.Add(new CutPlan(task, remove, frameAccurate, requested, kept, removedSpans) { Applied = applied });
            }
        }
        finally
        {
            clipIndex?.Dispose();
        }
        return plans;
    }

    /// <summary>
    /// 从规划中去掉实际不起作用的轨道设置，供报告使用。工程可以保存多个节目的设置，只写出 <paramref name="programId"/> 时，
    /// 属于其他节目的不起作用；已排除的音轨不改写语言，也不重建。
    /// </summary>
    internal static ClipExportPlan AppliedSettings(ClipExportPlan plan, int? programId, TsCheckResult? catalog)
    {
        var other = new HashSet<int>();
        if (programId is { } written && catalog?.Programs.TryGetValue(written, out var program) == true)
        {
            other.UnionWith(catalog.Programs.Values.SelectMany(item => item.StreamDefinitions.Keys));
            other.ExceptWith(program.StreamDefinitions.Keys);
        }
        var excluded = new HashSet<int>(plan.ExcludedPids);
        var merges = new List<ChannelMergeSettings>();
        foreach (var merge in plan.AudioRebuild?.Merges ?? [])
        {
            if (programId is not null && merge.ProgramId != programId)
                continue;
            if (!excluded.Contains(merge.AnchorPid))
                merges.Add(merge);
            // 不输出合并的新音轨时，由它取代的来源也不输出。
            else if (!merge.KeepOriginal)
                excluded.UnionWith(merge.SourcePids);
        }
        var tracks = plan.AudioRebuild?.Tracks.Where(track => !excluded.Contains(track.Pid) && !other.Contains(track.Pid)) ?? [];
        var languages = plan.AudioLanguages?.Where(entry => !excluded.Contains(entry.Key) && !other.Contains(entry.Key)).ToDictionary();
        return plan with
        {
            ExcludedPids = excluded.Except(other).Order().ToArray(),
            AudioRebuild = AudioRebuildPlan.Create(tracks, merges),
            AudioLanguages = languages is { Count: > 0 } ? languages : null
        };
    }

    /// <summary>
    /// 光盘标题的任务，与桌面端相同：轨道与容器取工程保存的设置；删除模式从首个关键帧开始保留，它可以略晚于时间轴原点。
    /// </summary>
    private static async Task<(ClipExportTask Task, IReadOnlyList<ClipSpan> Kept)> PlanDiscAsync(CutterProject project,
        IReadOnlyList<ProjectClip> clips, string label, string outputPath, RemuxExportSettings settings,
        ProjectExportOptions options, CancellationToken token)
    {
        var source = project.Source!;
        var saved = source.Disc!;
        IReadOnlyList<KeptRange>? keptRanges = null;
        if (project.ClipMode == ClipListMode.Remove)
        {
            keptRanges = ClipRangePlanner.Complement(clips.Select(RemovedRange.FromClip),
                new KeptBoundary(saved.FirstFrameTime, saved.FirstFramePts, 0), saved.Duration);
            if (keptRanges.Count == 0)
                throw new ClipExportPlanException(ClipExportPlanError.NothingLeft);
        }

        if (project.CutMode != ClipCutMode.FrameAccurate)
        {
            var remux = keptRanges?.Select(range => ClipExportSegments.Remux(source.Path, range, settings, endExclusive: true)).ToArray()
                        ?? ClipCutPlanning.MergedRemuxSegments(source.Path, clips, settings);
            return (ClipExportTask.Remux(label, new RemuxExportRequest(outputPath, remux), options.Processing),
                ClipCutPlanning.RemuxSpans(remux));
        }

        FrameAccurateExportSettings frameAccurate;
        AVRational timeBase;
        using (var input = InterruptibleInputFormatContext.Open(settings.Disc!, () => token.IsCancellationRequested))
        {
            input.LoadStreamInfo();
            if (settings.ReferenceVideoIndex >= input.Streams.Count)
                throw new ClipExportPlanException(ClipExportPlanError.VideoUnavailable, $"#{settings.ReferenceVideoIndex}");
            frameAccurate = ClipExportSettings.CreateFrameAccurate(input, settings.ReferenceVideoIndex, settings,
                settings.Container, settings.Disc);
            timeBase = input.Streams[settings.ReferenceVideoIndex].TimeBase;
        }
        frameAccurate.AudioDelayMs = settings.AudioDelayMs;
        var segments = keptRanges?.Select(range =>
                           ClipExportSegments.FrameAccurate(source.Path, range, frameAccurate, endExclusive: true)).ToList()
                       ?? ClipCutPlanning.FrameAccurateClipSegments(source.Path, clips, saved.FirstFramePts, frameAccurate);
        // 不为显示去读取标题，终点排除时直接给出保存的切点。
        var kept = segments.Select(segment => new ClipSpan(Seconds(segment.StartPts),
            segment.EndPts is { } end ? Seconds(end) : null, segment.StartPts, segment.EndPts)).ToArray();
        var request = await ClipCutPlanning.PrepareFrameAccurateAsync(new FrameAccurateExportRequest(outputPath, segments), null, token);
        return (ClipExportTask.FrameAccurate(label, request, null, null, options.Processing), kept);

        double Seconds(long pts) => pts * timeBase.num / (double)timeBase.den - settings.TimelineOriginSeconds;
    }

    /// <summary>
    /// 按保存的顺序得出导出队列的任务。每项使用保存的来源、切点、节目、导出设置与目标，合并项的各段写成一个文件；
    /// 删除模式下加入队列的项目保存的是实际输出的各段，直接执行，不再取反。给出 <paramref name="outputDirectory"/> 时全部写到该文件夹，文件名不变。
    /// TS 输出处理用于写出 TS 或 M2TS 的项目（去除纯填充包只用于 188 字节包的 TS）；没有任何项目适用某个处理时报错。
    /// </summary>
    public static async Task<IReadOnlyList<ClipExportTask>> PlanQueueAsync(CutterProject project, string? outputDirectory,
        ProjectExportOptions options, CancellationToken token)
    {
        var processing = options.Processing;
        if (project.Queue.Count == 0)
            throw new ClipExportPlanException(ClipExportPlanError.QueueEmpty);
        if (outputDirectory is not null)
        {
            outputDirectory = Path.GetFullPath(outputDirectory);
            if (!Directory.Exists(outputDirectory))
                throw new OutputDirectoryNotFoundException(outputDirectory);
        }
        if (project.Queue.Any(item => item.FrameAccurate is not null || item.TsExportContainer is not null))
            options.EnsureFFmpeg?.Invoke();

        var tasks = new List<ClipExportTask>();
        foreach (var item in project.Queue)
        {
            var source = item.Source.Path;
            var output = outputDirectory is null
                ? item.OutputFilePath
                : Path.Combine(outputDirectory, CutterProjectFile.GetSourceFileName(item.OutputFilePath));
            var label = Path.GetFileName(output);
            var delayMs = AudioDelay.Clamp(item.AudioDelayMs);
            IReadOnlyList<int>? excluded = item.ExcludedPids is { Count: > 0 } pids ? pids : null;
            if (item is { TsExportContainer: { } remuxContainer, AudioRebuild: { } audio })
                ClipCutPlanning.CheckPcmContainer(audio, remuxContainer, TsPacketLayout.Detect(source, token).Extension);
            if (item.FrameAccurate is { } saved)
            {
                var settings = saved.Snapshot();
                settings.AudioDelayMs = delayMs;
                var request = await ClipCutPlanning.PrepareFrameAccurateAsync(item.Merge is { } merge
                        ? QueueMergeRequests.FrameAccurate(merge, source, output, settings)
                        : new FrameAccurateExportRequest(output, [new FrameAccurateExportSegment(source, item.StartPts, item.EndPts, settings,
                            StartSignature: item.StartSignature, EndSignature: item.EndSignature)]),
                    options.TimestampsNormalized is { } normalized ? () => normalized(output) : null, token);
                tasks.Add(ClipExportTask.FrameAccurate(label, request, item.AudioRebuild, excluded, processing,
                    item.TsExportContainer, item.AudioLanguages));
            }
            else if (item.RemuxSettings is { } remux)
            {
                var settings = remux.Snapshot();
                settings.AudioDelayMs = delayMs;
                tasks.Add(ClipExportTask.Remux(label, item.Merge is { } merge
                    ? QueueMergeRequests.Remux(merge, source, output, settings)
                    : new RemuxExportRequest(output, [new RemuxExportSegment(source, item.StartTime,
                        item.EndPosition < 0 ? null : item.EndTime, settings, StartSignature: item.StartSignature,
                        EndSignature: item.EndSignature)]), processing));
            }
            else
            {
                // 关键帧剪辑按来源的包长写出，M2TS 来源不去除纯填充包。
                var itemProcessing = processing.HasFlag(TsOutputProcessing.RemoveStuffingPackets) &&
                                     TsPacketLayout.Detect(source, token).Extension == "m2ts"
                    ? processing & ~TsOutputProcessing.RemoveStuffingPackets : processing;
                tasks.Add(item.Merge is { } merge
                    ? ClipExportTask.TsMerge(label, QueueMergeRequests.Transport(merge, source, output, item.ProgramId, delayMs,
                        item.AudioDelayProgramId), item.AudioRebuild, excluded, itemProcessing, item.AudioLanguages, item.TsExportContainer)
                    : ClipExportTask.TsSingle(label, source, output, item.StartPosition, item.EndPosition, item.ProgramId,
                        delayMs, item.AudioDelayProgramId, item.AudioRebuild, excluded, itemProcessing, item.TsExportContainer,
                        item.AudioLanguages));
            }
        }
        foreach (var flag in new[]
                 {
                     TsOutputProcessing.ZeroStartTime, TsOutputProcessing.RemoveNullPackets, TsOutputProcessing.RemoveStuffingPackets
                 })
            if (processing.HasFlag(flag) && !tasks.Any(task => task.Plan?.OutputProcessing.HasFlag(flag) == true))
                throw new ClipExportPlanException(ClipExportPlanError.QueueProcessingUnused, flag);
        if (options.RequireTsOutput && !tasks.Any(task => task.Plan?.ProducesTs == true))
            throw new ClipExportPlanException(ClipExportPlanError.TsOutputRequired);
        if (options.Prepare is { } prepare)
            for (var index = 0; index < tasks.Count; index++)
                tasks[index] = await prepare(tasks[index], null);
        return tasks;
    }
}
