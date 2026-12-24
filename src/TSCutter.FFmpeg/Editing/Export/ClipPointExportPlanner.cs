using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Editing;
using TSCutter.Core.Media;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.FFmpeg.Editing.AudioRebuild;

namespace TSCutter.FFmpeg.Editing.Export;

/// <summary>
/// 剪辑输出的轨道与音频设置，与桌面端导出设置相同：不输出的 TS 轨道（PID，不含所剪视频）、音频延迟、音轨重建与 TS 输出处理。
/// <see cref="AudioDelayProgramId"/> 是 TS 关键帧剪辑中改写音频的节目；为 null 时改写全部音轨（输入只有一个节目）。
/// </summary>
internal sealed record ClipOutputSettings(IReadOnlyList<int>? ExcludedPids, int AudioDelayMs, int? AudioDelayProgramId,
    AudioRebuildPlan? Rebuild, TsOutputProcessing Processing)
{
    public static readonly ClipOutputSettings None = new(null, 0, null, null, TsOutputProcessing.None);

    /// <summary>指定了语言的音轨，键是 PID（TS 来源）或流序号（其他来源），见 <see cref="AudioTrackLanguages"/>；没有时为 null。</summary>
    public IReadOnlyDictionary<int, string>? AudioLanguages { get; init; }
}

/// <summary>
/// 由桌面端保存的剪辑点文件（.tscutpoints）得出一个输出文件的导出任务，与桌面端导入剪辑点后合并导出相同。
/// 只规划，不写出；任务交给 <see cref="ClipExportRunner"/> 执行。
/// </summary>
internal static class ClipPointExportPlanner
{
    /// <summary>剪辑点只能用于保存它们的文件：大小与内容指纹须与保存时相同。</summary>
    public static void CheckSource(ClipPointFile points, string inputPath)
    {
        var snapshot = CutterProjectFile.Snapshot(inputPath, points.Source.AnchorOffsets);
        if (snapshot.Length != points.Source.Length || !string.Equals(snapshot.PrefixFingerprint,
                points.Source.PrefixFingerprint, StringComparison.OrdinalIgnoreCase))
            throw new ClipExportPlanException(ClipExportPlanError.PointsOtherSource);
    }

    /// <summary>来源已核对相同时，时间轴起点或时间基不一致说明剪辑点来自旧版本或另一条视频轨。</summary>
    public static void CheckTimeline(ClipPointFile points, MediaClipIndex index)
    {
        if (index.OriginPts != points.FirstFramePts || index.TimeBase.num != points.TimeBaseNumerator ||
            index.TimeBase.den != points.TimeBaseDenominator)
            throw new ClipExportPlanException(ClipExportPlanError.PointsOtherTimeline);
    }

    /// <summary>
    /// 剪辑输出的格式：TS、M2TS、MKV、MP4，以及只用于非 TS 来源的 MOV、M4V、WebM。TS 来源输出 TS 时包长须与来源一致，
    /// 其他来源可以输出 TS，不能输出 M2TS。
    /// <paramref name="sourceTs"/> 是来源的 TS 格式，不是 TS 时为 null。
    /// </summary>
    public static void CheckContainer(string outputPath, string? sourceTs)
    {
        var container = ClipCutPlanning.ContainerOf(outputPath);
        if (container is not ("ts" or "m2ts") && !RemuxContainers.IsValid(container) ||
            sourceTs is not null && RemuxContainers.NeedsMatchingSource(container))
            throw new ClipExportPlanException(ClipExportPlanError.UnsupportedContainer, Path.GetExtension(outputPath));
        if (container is "ts" or "m2ts" && container != (sourceTs ?? "ts"))
            throw new ClipExportPlanException(ClipExportPlanError.TsOutputNeedsTsSource, sourceTs ?? "");
    }

    /// <summary>
    /// 按剪辑点文件导出到 <paramref name="outputPath"/>，导出设置取工程的默认值（不排除轨道、不重建音轨，
    /// 未指定音频延迟时不延迟）。音频延迟作用于所剪视频所在的节目。
    /// 来源是剪辑点中保存的路径，须通过指纹核对；TS 来源导出为 MKV/MP4 时先剪成 TS 再封装。
    /// <paramref name="options"/> 中的 TS 输出处理、FFmpeg 加载、时间戳归一化与写出前的准备与工程导出相同。
    /// </summary>
    public static async Task<CutPlan> PlanFileAsync(ClipPointFile points, string outputPath, ProjectExportOptions options,
        CancellationToken token)
    {
        var inputPath = points.Source.Path;
        var container = ClipCutPlanning.ContainerOf(outputPath);
        var layout = TsPacketLayout.Detect(inputPath, token);
        var sourceTs = layout.GetSupport() == TsPacketLayoutSupport.Supported ? layout.Extension : null;
        CheckContainer(outputPath, sourceTs);
        ClipCutPlanning.CheckOutputProcessing(options.Processing, container);
        if (options.RequireTsOutput && container is not ("ts" or "m2ts"))
            throw new ClipExportPlanException(ClipExportPlanError.TsOutputRequired);
        CheckSource(points, inputPath);

        var frameAccurate = points.CutMode == ClipCutMode.FrameAccurate;
        var remuxAfter = sourceTs is not null && container is "mkv" or "mp4";
        var cutOutput = remuxAfter ? ClipExportTask.TemporaryCutPath(outputPath, sourceTs!) : outputPath;
        var cutContainer = remuxAfter ? sourceTs! : container;
        // 已保存字节位置的 TS 关键帧剪辑直接按位置导出，不需要 FFmpeg；其他情况都需要读取实际媒体。
        var bytePoints = !points.TimeBasedSource && !frameAccurate && sourceTs is not null;
        MediaClipIndex? index = null;
        try
        {
            if (!bytePoints || remuxAfter)
            {
                options.EnsureFFmpeg?.Invoke();
                if (!bytePoints)
                {
                    index = ClipCutPlanning.OpenIndex(inputPath, points.PreviewSelection, null, null, token);
                    CheckTimeline(points, index);
                }
            }

            var delayMs = options.AppliedAudioDelay();
            var settings = ClipOutputSettings.None with
            {
                Processing = options.Processing, AudioDelayMs = delayMs,
                AudioDelayProgramId = delayMs == 0 ? null : index?.ProgramId ?? points.PreviewSelection?.ProgramId
            };
            var plan = await PlanAsync(Path.GetFileName(outputPath), inputPath, cutOutput, cutContainer, sourceTs, points, index,
                null, null, settings, null, options.TimestampsNormalized is { } normalized ? () => normalized(outputPath) : null,
                token, options.UnsupportedTracksExcluded).ConfigureAwait(false);
            if (remuxAfter)
                return plan with { Task = plan.Task.ThenRemux(outputPath, container) };
            if (options.Prepare is { } prepare)
                plan = plan with
                {
                    Task = await prepare(plan.Task, index?.ProgramId ?? points.PreviewSelection?.ProgramId).ConfigureAwait(false)
                };
            return plan;
        }
        finally
        {
            index?.Dispose();
        }
    }

    /// <summary>
    /// 按剪辑点规划一个输出：保留模式按起点的字节位置（时间来源按时间）排序，重叠的片段合并；删除模式把范围取反为保留段。
    /// 端点语义沿用桌面端：保留片段的终点画面保留，删除范围的终点画面是恢复播放的画面。
    /// 帧精确或时间来源的剪辑需要 <paramref name="index"/>；TS 关键帧剪辑直接使用保存的字节位置，可以不给。
    /// <paramref name="catalog"/> 是已读取的节目清单，没有时按需读取。
    /// </summary>
    public static async Task<CutPlan> PlanAsync(string label, string inputPath, string outputPath, string container,
        string? sourceTs, ClipPointFile points, MediaClipIndex? index, int? programId, int? videoPid, ClipOutputSettings options,
        TsCheckResult? catalog, Action? timestampsNormalized, CancellationToken token,
        Action<string, IReadOnlyList<string>>? tracksExcluded = null)
    {
        var remove = points.ClipMode == ClipListMode.Remove;
        var frameAccurate = points.CutMode == ClipCutMode.FrameAccurate;
        var clips = points.Clips;
        var requested = clips.Select(clip => new ClipSpan(clip.StartTime, clip.EndPosition < 0 ? null : clip.EndTime)).ToArray();
        var origin = index?.OriginPts ?? points.FirstFramePts;
        var duration = index?.Duration ?? points.Duration;
        IReadOnlyList<ClipSpan> removedApplied = remove ? ClipCutPlanning.MergeSpans(requested) : [];
        var keptRanges = remove
            ? ClipRangePlanner.Complement(clips.Select(RemovedRange.FromClip), new KeptBoundary(0, origin, 0), duration)
            : null;
        if (keptRanges is { Count: 0 })
            throw new ClipExportPlanException(ClipExportPlanError.NothingLeft);

        if (frameAccurate)
        {
            var settings = ClipCutPlanning.FrameAccurateSettings(inputPath, index!, container, sourceTs, programId,
                options.ExcludedPids, options.AudioDelayMs, tracksExcluded);
            if (sourceTs is null)
                settings.AudioLanguages = AudioTrackLanguages.Snapshot(options.AudioLanguages);
            var segments = keptRanges is not null
                ? keptRanges.Select(range => ClipExportSegments.FrameAccurate(inputPath,
                    ClipCutPlanning.AlignFieldBoundaries(range, index!), settings, endExclusive: true)).ToList()
                : ClipCutPlanning.FrameAccurateClipSegments(inputPath, clips, origin, settings, index);
            var kept = ClipCutPlanning.FrameAccurateSpans(index!, segments);
            var request = await ClipCutPlanning.PrepareFrameAccurateAsync(new FrameAccurateExportRequest(outputPath, segments),
                timestampsNormalized, token).ConfigureAwait(false);
            return new CutPlan(ClipExportTask.FrameAccurate(label, request, options.Rebuild, options.ExcludedPids, options.Processing,
                    audioLanguages: sourceTs is null ? null : options.AudioLanguages),
                remove, true, requested, kept, removedApplied);
        }

        if (sourceTs is null || points.TimeBasedSource)
        {
            if (sourceTs is not null)
                throw new ClipExportPlanException(ClipExportPlanError.PointsTimeBased);
            var settings = ClipCutPlanning.RemuxSettings(inputPath, index!, container, programId, options.AudioDelayMs, tracksExcluded);
            settings.AudioLanguages = AudioTrackLanguages.Snapshot(options.AudioLanguages);
            IReadOnlyList<RemuxExportSegment> segments = keptRanges is not null
                ? keptRanges.Select(range => ClipExportSegments.Remux(inputPath, range, settings, endExclusive: true)).ToArray()
                : ClipCutPlanning.MergedRemuxSegments(inputPath, clips, settings);
            return new CutPlan(ClipExportTask.Remux(label, new RemuxExportRequest(outputPath, segments), options.Processing), remove, false, requested,
                ClipCutPlanning.RemuxSpans(segments), removedApplied);
        }

        // TS 关键帧剪辑：直接使用保存的字节位置。删除范围须记录终点画面所在包的位置（旧版本保存的文件没有）。
        if (keptRanges is not null && keptRanges.Any(range => range.Start.Position < 0))
            throw new ClipExportPlanException(ClipExportPlanError.RemarkEnd);
        catalog ??= await ClipCutPlanning.ReadTsCatalogAsync(inputPath, token).ConfigureAwait(false);
        var pid = videoPid ?? points.PreviewSelection?.StreamId ?? -1;
        if (!catalog.Programs.Values.Any(program => program.GetVideoPids().Contains(pid) &&
                                                    (programId is null || program.ProgramNumber == programId)))
            throw new ClipExportPlanException(ClipExportPlanError.PointsTrackMissing, $"0x{pid:X4}");
        var ranges = ClipCutPlanning.FinalTsRanges(inputPath, keptRanges is not null
            ? keptRanges.Select(range => ClipExportSegments.Transport(range, duration)).ToArray()
            : clips.Select(clip => ClipExportSegments.Transport(ClipExportSegments.FromClip(clip), duration)).ToArray());
        var task = await TsKeyFrameTaskAsync(label, inputPath, outputPath, pid, programId, ranges, options, token, catalog,
            forceMerge: keptRanges is not null).ConfigureAwait(false);
        return new CutPlan(task, remove, false, requested, ClipCutPlanning.TsSpans(ranges), removedApplied);
    }

    /// <summary>
    /// TS 关键帧剪辑任务：单个保留片段与桌面端逐项导出相同（原样复制或按节目筛选），多个片段或删除后剩余的片段合并为一个连续输出。
    /// 选择轨道和音频延迟在写出时应用，与桌面端导出相同。
    /// </summary>
    public static async Task<ClipExportTask> TsKeyFrameTaskAsync(string label, string inputPath, string outputPath,
        int videoPid, int? programId, IReadOnlyList<TsClipMergeRange> ranges, ClipOutputSettings options, CancellationToken token,
        TsCheckResult? catalog = null, bool forceMerge = false)
    {
        if (ranges.Count == 1 && !forceMerge)
            return ClipExportTask.TsSingle(label, inputPath, outputPath, ranges[0].StartPosition, ranges[0].EndPosition, programId,
                options.AudioDelayMs, options.AudioDelayProgramId, options.Rebuild, options.ExcludedPids, options.Processing,
                audioLanguages: options.AudioLanguages);
        catalog ??= await ClipCutPlanning.ReadTsCatalogAsync(inputPath, token).ConfigureAwait(false);
        if (programId is { } program && !catalog.Programs.ContainsKey(program))
            throw new ClipExportPlanException(ClipExportPlanError.ProgramNotFound, program);
        var request = new TsClipMergeRequest
        {
            SourcePath = inputPath, OutputPath = outputPath, ProgramId = programId, VideoPid = videoPid,
            AudioPids = ClipCutPlanning.AudioPids(catalog, programId), Ranges = ranges,
            AudioOffset90k = AudioDelay.To90k(options.AudioDelayMs), AudioDelayProgramId = options.AudioDelayProgramId
        };
        return ClipExportTask.TsMerge(label, request, options.Rebuild, options.ExcludedPids, options.Processing, options.AudioLanguages);
    }
}
