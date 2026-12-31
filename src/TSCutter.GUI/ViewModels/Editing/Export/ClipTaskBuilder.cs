using System;
using System.Collections.Generic;
using System.Linq;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.ViewModels.Editing.Export;

/// <summary>固定合并导出的边界和设置，后续检查、选择路径及导出均使用同一份快照。</summary>
internal sealed record MergeExportSnapshot(
    PickedClip[] Clips, VideoInstance Video, long SettingsRevision,
    string Extension, string FileFilterName, TsClipMergeRequest TsRequest,
    IReadOnlyList<RemuxExportSegment>? RemuxSegments, IReadOnlyList<FrameAccurateExportSegment>? FrameAccurateSegments)
{
    /// <summary>写到 <paramref name="path"/> 的合并导出内容。</summary>
    public BatchMerge CreateMerge(string path)
    {
        var sizes = TsRequest.Ranges.Select(range => new ExportSizeSegment(range.StartPosition,
            range.EndPosition, range.StartTimeSeconds, range.EndTimeSeconds)).ToArray();
        if (FrameAccurateSegments is { } frameAccurate)
            return new(null, null, new FrameAccurateExportRequest(path, frameAccurate), sizes, string.Join("; ",
                Clips.OrderBy(clip => clip.StartPts).Take(6).Select(clip => $"{clip.StartBoundaryTimeStr} – {clip.EndBoundaryTimeStr}")));
        if (RemuxSegments is { } segments)
            return new(null, new RemuxExportRequest(path, segments), null, sizes, "");
        return new(new TsClipMergeRequest
        {
            SourcePath = TsRequest.SourcePath, OutputPath = path, ProgramId = TsRequest.ProgramId,
            VideoPid = TsRequest.VideoPid, AudioPids = TsRequest.AudioPids, Ranges = TsRequest.Ranges,
            AudioOffset90k = TsRequest.AudioOffset90k, AudioDelayProgramId = TsRequest.AudioDelayProgramId
        }, null, null, sizes, "");
    }
}

/// <summary>按当前视频与导出设置把片段整理成导出任务，不涉及界面操作。</summary>
internal sealed class ClipTaskBuilder(IEditorContext context, ExportSettingsViewModel export, IConfigurationService configService)
{
    private CutModeViewModel CutMode => export.CutMode;
    private ExportFormatViewModel Format => export.Format;

    public string NameTemplate => ClipOutputNaming.IsValidTemplate(configService.CurrentConfig.ClipOutputTemplate)
        ? configService.CurrentConfig.ClipOutputTemplate : ClipOutputNaming.DefaultTemplate;

    /// <summary>片段单独导出时的默认文件名。</summary>
    public string CreateOutputName(PickedClip clip) => ClipOutputNaming.Generate(
        NameTemplate, clip.InFileInfo.FullName, clip.Name,
        Math.Max(1, context.Clips.IndexOf(clip) + 1), clip.StartTime, clip.EndTime, Format.Extension);

    /// <summary>提示窗口中指代片段的文字。</summary>
    public static string ClipLabel(PickedClip clip) => string.IsNullOrWhiteSpace(clip.Name)
        ? $"{clip.DisplayName} · {clip.StartBoundaryTimeStr} – {clip.EndBoundaryTimeStr}"
        : clip.DisplayName;

    /// <summary>片段能否作为合并导出的一段：终点在起点之后，按字节合并时还要有有效的字节范围。</summary>
    public bool CanMerge(PickedClip clip) =>
        clip.EndTime > clip.StartTime &&
        (Format.IsRemux || CutMode.UsesFrameAccurate || clip.StartPosition >= 0 &&
            (clip.EndPosition < 0 || clip.EndPosition > clip.StartPosition));

    /// <summary>按当前导出设置把单个片段导出到 <paramref name="path"/> 的任务。</summary>
    public BatchTask CreateSeparateTask(PickedClip clip, string path)
    {
        var task = new BatchTask(clip.InFileInfo.FullName, path, clip.StartPosition, clip.EndPosition, context.OutputProgramId,
            Format.Remux?.Snapshot(), clip.StartTime, clip.EndPosition < 0 ? null : clip.EndTime,
            StartSignature: clip.StartSignature, EndSignature: clip.EndPosition < 0 ? null : clip.EndSignature,
            AudioDelayMs: export.AudioDelay.EffectiveMs, AudioDelayProgramId: export.AudioDelayProgramId,
            AudioRebuild: export.AudioRebuild, ExcludedPids: Format.ExcludedPids)
            { RemuxContainer = Format.TsContainer, AudioLanguages = Format.AudioLanguages };
        if (!CutMode.UsesFrameAccurate)
            return task;
        var (settings, startPts, endPts) = CreateFrameAccurateTask(clip);
        // DVD 起点被钳到时间轴原点时不再是标记的画面，不按签名定位。
        return task with
        {
            ProgramId = null, RemuxSettings = null, FrameAccurate = settings, StartPts = startPts, EndPts = endPts,
            StartSignature = startPts == clip.StartPts ? task.StartSignature : null
        };
    }

    /// <summary>把按起点排好序的多个片段合并导出到 <paramref name="path"/> 的批量任务，设置与合并选中剪辑相同。</summary>
    public BatchTask CreateMergedTask(PickedClip[] group, VideoInstance video, string path)
    {
        var merge = CreateMergeSnapshot(group, video).CreateMerge(path);
        var first = group[0];
        return new BatchTask(first.InFileInfo.FullName, path, first.StartPosition, group[^1].EndPosition,
            merge.Ts?.ProgramId, merge.Remux?.Segments[0].Settings, first.StartTime,
            FrameAccurate: merge.FrameAccurate?.Segments[0].Settings,
            AudioDelayMs: export.AudioDelay.EffectiveMs, AudioDelayProgramId: export.AudioDelayProgramId,
            AudioRebuild: export.AudioRebuild, ExcludedPids: Format.ExcludedPids)
            { Merge = merge, RemuxContainer = Format.TsContainer, AudioLanguages = Format.AudioLanguages };
    }

    /// <summary>按当前导出设置为按起点排好序的片段生成合并导出的快照。</summary>
    public MergeExportSnapshot CreateMergeSnapshot(PickedClip[] clips, VideoInstance video)
    {
        var request = CreateTransportRequest(clips[0].InFileInfo.FullName, video, clips.Select(clip => new TsClipMergeRange(
            clip.StartPosition, clip.EndPosition, clip.StartTime,
            clip.EndTime < 0 ? context.DurationMax : clip.EndTime)).ToArray());
        var frameAccurate = CutMode.UsesFrameAccurate ? CreateFrameAccurateSegments(clips) : null;
        return new(clips, video, export.Revision, Format.Extension, Format.FileFilterName,
            request, Format.IsRemux && frameAccurate is null ? CreateRemuxSegments(clips) : null, frameAccurate);
    }

    /// <summary>生成删除 <paramref name="removed"/>、合并保留段 <paramref name="kept"/> 的快照。</summary>
    public MergeExportSnapshot CreateRemoveSnapshot(PickedClip[] removed, List<KeptRange> kept, bool frameAccurate)
    {
        var video = context.Video!;
        var sourcePath = removed[0].InFileInfo.FullName;
        // 保留段止于删除起点所在包之前：该关键帧及之后的数据属于删除范围。
        var request = CreateTransportRequest(sourcePath, video,
            kept.Select(range => ClipExportSegments.Transport(range, context.DurationMax)).ToArray());
        IReadOnlyList<FrameAccurateExportSegment>? frameAccurateSegments = null;
        IReadOnlyList<RemuxExportSegment>? remuxSegments = null;
        if (frameAccurate)
        {
            var settings = export.CreateFrameAccurateSettings(video);
            frameAccurateSegments = kept.Select(range =>
                ClipExportSegments.FrameAccurate(sourcePath, range, settings, endExclusive: true)).ToArray();
        }
        else if (Format.IsRemux)
            remuxSegments = kept.Select(range =>
                ClipExportSegments.Remux(sourcePath, range, Format.Remux!, endExclusive: true)).ToArray();
        return new MergeExportSnapshot(removed, video, export.Revision, Format.Extension, Format.FileFilterName,
            request, remuxSegments, frameAccurateSegments);
    }

    private TsClipMergeRequest CreateTransportRequest(string sourcePath, VideoInstance video, TsClipMergeRange[] ranges)
    {
        var programId = context.OutputProgramId;
        var streamPids = video.GetMergeStreamPids(programId is not null);
        return new TsClipMergeRequest
        {
            SourcePath = sourcePath,
            OutputPath = string.Empty,
            ProgramId = programId,
            VideoPid = streamPids.VideoPid,
            AudioPids = streamPids.AudioPids,
            AudioOffset90k = AudioDelay.To90k(export.AudioDelay.EffectiveMs), AudioDelayProgramId = export.AudioDelayProgramId,
            Ranges = ranges
        };
    }

    /// <summary>
    /// 把删除范围取反为按时间排列的保留段（见 <see cref="ClipRangePlanner.Complement"/>）。开头的保留段从首个关键帧开始
    /// （光盘标题的首帧可能略晚于时间轴原点）。
    /// </summary>
    public List<KeptRange> CreateKeptRanges(IEnumerable<PickedClip> removed)
    {
        var video = context.Video!;
        return ClipRangePlanner.Complement(removed.Select(clip => new RemovedRange(clip.StartTime, clip.StartPts,
                clip.StartPosition, clip.StartSignature, clip.EndTime, clip.EndPts, clip.EndFramePosition, clip.EndSignature,
                clip.EndPosition < 0)),
            new KeptBoundary(video.FirstKeyFrameSeconds, video.FirstFramePts, 0), context.DurationMax);
    }

    /// <summary>
    /// 删除范围后不能导出的原因，可以导出时为 null：没有剩余内容，或 TS 关键帧剪辑缺少恢复播放的画面位置（旧工程没有记录，需要重新标记终点）。
    /// </summary>
    public string? FindRemovalProblem(IReadOnlyList<KeptRange> kept) =>
        kept.Count == 0 ? LocalizationManager.Instance.String_RemoveMode_NothingLeft
        : !CutMode.UsesFrameAccurate && !Format.IsRemux && kept.Any(range => range.Start.Position < 0)
            ? LocalizationManager.Instance.String_RemoveMode_RemarkEnd : null;

    // 按开始时间排序，重叠或相接的片段合并；终点取较晚者，签名随之取对应片段的终点（与命令行共用同一规则）。
    public IReadOnlyList<RemuxExportSegment> CreateRemuxSegments(IEnumerable<PickedClip> clips) =>
        ClipSegmentMerger.Merge(clips.Select(clip => ClipExportSegments.Remux(clip.InFileInfo.FullName,
            ExportRange(clip), Format.Remux!, endExclusive: false)));

    /// <summary>
    /// 片段加入导出队列时记录的起止。智能剪辑的起点早于时间轴原点时记为原点的画面，此时它不再是标记的画面，不按签名定位。
    /// </summary>
    public KeptRange CreateQueueRange(PickedClip clip)
    {
        var range = ExportRange(clip);
        if (!CutMode.UsesFrameAccurate)
            return range;
        var start = FrameAccurateStartPts(clip);
        return start == clip.StartPts ? range : range with { Start = range.Start with { Pts = start, Signature = null } };
    }

    /// <summary>
    /// 各片段精确到画面的起止，按在来源中的先后排列；重叠或相接的片段合为一段。与智能剪辑的规则相同，不受所选剪辑方式影响。
    /// </summary>
    public IReadOnlyList<KeptRange> CreatePreciseRanges(IReadOnlyList<PickedClip> clips) =>
        CreateFrameAccurateSegments(clips).Select(segment =>
        {
            var first = clips.First(clip => FrameAccurateStartPts(clip) == segment.StartPts);
            var last = segment.EndPts is { } end ? clips.First(clip => clip.EndPosition >= 0 && clip.EndPts == end) : null;
            return new KeptRange(ExportRange(first).Start with { Pts = segment.StartPts }, last is null ? null : ExportRange(last).End);
        }).ToArray();

    /// <summary>
    /// 把各段记录为队列中的合并项；<paramref name="endExclusive"/> 表示它们是删除范围之外的保留段。
    /// 队列导出时来源不一定还打开着，TS 接缝处衔接时间戳的轨道在这里记下。
    /// </summary>
    public QueueMerge CreateQueueMerge(IReadOnlyList<KeptRange> ranges, bool endExclusive)
    {
        if (CutMode.UsesFrameAccurate || Format.IsRemux)
            return new QueueMerge { Ranges = ranges, EndExclusive = endExclusive };
        var streams = context.Video!.GetMergeStreamPids(context.OutputProgramId is not null);
        return new QueueMerge { Ranges = ranges, EndExclusive = endExclusive, VideoPid = streams.VideoPid, AudioPids = streams.AudioPids };
    }

    private static KeptRange ExportRange(PickedClip clip) => new(
        new(clip.StartTime, clip.StartPts, clip.StartPosition, clip.StartSignature),
        clip.EndPosition < 0 ? null : new(clip.EndTime, clip.EndPts, clip.EndPosition, clip.EndSignature));

    /// <summary>为片段创建帧精确导出快照；终点未标记时保留到文件末尾。</summary>
    public (FrameAccurateExportSettings Settings, long StartPts, long? EndPts) CreateFrameAccurateTask(PickedClip clip) =>
        (export.CreateFrameAccurateSettings(context.Video!), FrameAccurateStartPts(clip),
            clip.EndPosition < 0 ? null : clip.EndPts);

    /// <summary>
    /// 帧精确导出按 PTS 精确定位起点。从文件开头开始的片段在旧版本中记为 PTS 0，而源时间戳常常不从 0 开始
    /// （例如 MP4 首帧 PTS 为 B 帧延迟、TS 为大的时间戳）：早于时间轴原点的起点按原点的画面处理。
    /// </summary>
    private long FrameAccurateStartPts(PickedClip clip) => Math.Max(clip.StartPts, context.Video!.FirstFramePts);

    public IReadOnlyList<FrameAccurateExportSegment> CreateFrameAccurateSegments(IEnumerable<PickedClip> clips)
    {
        var video = context.Video!;
        var settings = export.CreateFrameAccurateSettings(video);
        // 重叠或相接的片段合并为一段，避免同一画面重复输出（与命令行共用同一规则）。
        return ClipSegmentMerger.Merge(clips.Select(clip => ClipExportSegments.FrameAccurate(clip.InFileInfo.FullName,
            ExportRange(clip), settings, endExclusive: false, origin: video.FirstFramePts)));
    }
}
