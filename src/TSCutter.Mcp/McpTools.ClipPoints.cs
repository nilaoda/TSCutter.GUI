using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Protocol;
using TSCutter.Core.Editing;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.FFmpeg.Media;
using static TSCutter.FFmpeg.Editing.Export.ClipCutPlanning;

namespace TSCutter.Mcp;

/// <summary>
/// 要保留的一段：起止是相对所选视频播放起点的秒数，起点与终点的画面都保留，与桌面端的入点、出点相同；终点为 null 时到文件结尾。
/// 给出 <paramref name="StartPts"/> 或 <paramref name="EndPts"/>（视频流时间基的显示时间戳）时以它为准，不再用对应的秒数，
/// 可以精确指定工具列出的某一帧。<paramref name="Selected"/> 为写入工程后是否勾选导出。
/// </summary>
internal sealed record ClipPointRequest(double Start, double? End, string Name = "", string Notes = "", long? StartPts = null,
    long? EndPts = null, bool Selected = true);

/// <summary>
/// 写出的片段实际的起止（秒与显示时间戳），起点与终点的画面都保留；终点为 null 表示到文件结尾。
/// </summary>
internal sealed record ClipPointResult(double Start, double? End, long StartPts, long? EndPts);

/// <summary>剪辑来源：可按字节剪辑的 TS（<see cref="TsExtension"/> 为 ts 或 m2ts）或可重封装的 MP4/MKV 类文件；都不是时 <see cref="Container"/> 为 null。</summary>
internal sealed record ClipSourceKind(string? TsExtension, string? Container);

internal static partial class McpTools
{
    internal const string ClipPointExtension = ".tscutpoints";
    internal const string ProjectExtension = ".tscut";

    /// <summary>桌面端片段缩略图的尺寸与 JPEG 质量。</summary>
    private const int ClipThumbnailWidth = 160;
    private const int ClipThumbnailHeight = 90;
    private const int ClipThumbnailQuality = 80;

    private static readonly McpTextParameter WriteSource = new("path", "Absolute path of the source video file.") { Required = true };
    private static readonly McpTextParameter ClipPointsOutput = new("output", "Absolute path of the .tscutpoints file to write.") { Required = true };
    private static readonly McpTextParameter ProjectOutput = new("output", "Absolute path of the .tscut file to write.") { Required = true };

    private static readonly McpTimeParameter ClipStart = new("start",
        "First frame to keep, in seconds or HH:MM:SS.mmm: the first frame at or after this time. Give either start or start_pts.");
    private static readonly McpPtsParameter ClipStartPts = new("start_pts",
        "pts of the first frame to keep, as listed by contact_sheet or frames_around. With keyframe precision the clip starts at the keyframe at or before it.");
    private static readonly McpTimeParameter ClipEnd = new("end",
        "Last frame to keep, in seconds or HH:MM:SS.mmm: the last frame at or before this time. With keyframe precision the clip ends at the keyframe at or before it. Give either end or end_pts; omit both to keep until the end of the file.");
    private static readonly McpPtsParameter ClipEndPts = new("end_pts",
        "pts of the last frame to keep, as listed by contact_sheet or frames_around. With keyframe precision the clip ends at the keyframe at or before it.");
    private static readonly McpTextParameter ClipName = new("name",
        "Clip name, e.g. the episode title. In a project, export with mode by_name joins the clips with the same name into one file.");
    private static readonly McpTextParameter ClipNotes = new("notes", "Why the boundaries were chosen.");
    private static readonly McpBooleanParameter ClipSelected = new("selected",
        "Whether the clip is selected for export in the project. Default true. Use false for clips to keep in the project but leave out, e.g. uncertain ones.");

    private static readonly McpClipsParameter PointClips = new("clips",
        [ClipStart, ClipStartPts, ClipEnd, ClipEndPts, ClipName, ClipNotes]) { Required = true };

    /// <summary>写入工程的片段还可以指定是否勾选导出。</summary>
    private static readonly McpClipsParameter ProjectClips = new("clips", [.. PointClips.Fields, ClipSelected]) { Required = true };

    /// <summary>值为是否逐帧剪辑。</summary>
    private static readonly McpChoiceParameter<bool> WritePrecision = new("precision",
        [("frame", true), ("keyframe", false)],
        "Cut precision. Default: frame when supported, otherwise keyframe.");

    private static readonly McpIntegerParameter SavedDelay = new("audio_delay_ms", -AudioDelay.MaxMilliseconds, AudioDelay.MaxMilliseconds,
        "Audio delay in milliseconds: a positive value plays the sound later, a negative one earlier; the picture is unchanged. It applies to all audio tracks of the video's program. Saved in the project like the delay box of the desktop app. Default 0.");
    private static readonly McpBooleanParameter SavedDelayEnabled = new("audio_delay_enabled",
        "Whether the saved audio delay is applied, like the Delay check box of the desktop app: when false, the value stays in the project but playback and export ignore it. Default: true when audio_delay_ms is given, otherwise false.");
    private static readonly McpBooleanParameter WriteOverwrite = new("overwrite", "Replace an existing file. Default false.");

    /// <summary>write_clip_points：把要保留的片段写成剪辑点文件。</summary>
    private static McpToolDefinition WriteClipPointsTool => McpTool("write_clip_points", "Write TSCutter clip points",
        "TSCutter: writes the clips to keep as a TSCutter clip point file (.tscutpoints) that the desktop app imports with File > Import cut points. Every clip is marked for review. Returns the actual boundaries and a boundary check image: one row per boundary with two frames on each side, kept frames in green and cut frames in red.",
        [WriteSource, ClipPointsOutput, PointClips, WritePrecision, WriteOverwrite],
        readOnly: false, (args, token) => McpWriteClipsAsync(args, project: false, token));

    /// <summary>write_project：把要保留的片段写成工程。</summary>
    private static McpToolDefinition WriteProjectTool => McpTool("write_project", "Write TSCutter project",
        "TSCutter: writes the clips to keep as a TSCutter project (.tscut) that the desktop app opens with File > Open Project, with default export settings and an optional audio delay. Every clip is marked for review. Returns the actual boundaries and a boundary check image: one row per boundary with two frames on each side, kept frames in green and cut frames in red.",
        [WriteSource, ProjectOutput, ProjectClips, WritePrecision, SavedDelay, SavedDelayEnabled, WriteOverwrite],
        readOnly: false, (args, token) => McpWriteClipsAsync(args, project: true, token));

    private static async Task<CallToolResult> McpWriteClipsAsync(McpArguments args, bool project, CancellationToken token)
    {
        var path = args.ExistingFile(WriteSource);
        var output = args.OutputPath(project ? ProjectOutput : ClipPointsOutput);
        var overwrite = args.Get(WriteOverwrite) ?? false;
        var requests = args.Get(project ? ProjectClips : PointClips).Select(ClipRequest).ToArray();
        var givenDelay = args.Get(SavedDelay);
        var delay = givenDelay ?? 0;
        var switchedOn = args.Get(SavedDelayEnabled);
        var delayEnabled = switchedOn ?? givenDelay is not null;
        if (!project && (delay != 0 || switchedOn == true))
            throw new McpToolException("A clip point file cannot store an audio delay; pass audio_delay_ms to write_project or export.");
        if (switchedOn == true && givenDelay is null)
            throw new McpToolException("audio_delay_ms is required with audio_delay_enabled true.");
        var precision = args.Get(WritePrecision);
        // 精度判断、生成剪辑点与核对图共用一份索引，长录像只读取一次关键帧信息。
        using var index = OpenMcpIndex(path, token);
        var frameAccurate = precision ??
                            FrameAccurateSupportOf(path, index, ClipSourceOf(path, index, token), token) == FrameAccurateSupport.Supported;

        var (file, results) = await BuildClipPointsAsync(path, requests, frameAccurate, index, token).ConfigureAwait(false);
        if (project)
            await WriteProjectAsync(file, output, overwrite, token, delay, delayEnabled).ConfigureAwait(false);
        else
            await WriteClipPointsAsync(file, output, overwrite, token).ConfigureAwait(false);
        var report = new StringBuilder();
        report.Append(CultureInfo.InvariantCulture,
            $"Wrote {results.Count} clip(s) to {output} with {(frameAccurate ? "frame" : "keyframe")} precision. ");
        report.AppendLine("Every clip is marked for review: ask the user to check the boundaries in TSCutter " +
                          $"({(project ? "File > Open Project" : "File > Import cut points")}) before exporting.");
        if (delay != 0)
            report.AppendLine(CultureInfo.InvariantCulture, $"Audio delay saved in the project: {delay} ms ({(delayEnabled ? "enabled" : "not enabled")}).");
        report.AppendLine("Actual boundaries (the start and end frames are both kept):");
        for (var i = 0; i < results.Count; i++)
        {
            var name = file.Clips[i].Name.Length > 0 ? $" {file.Clips[i].Name}:" : "";
            report.AppendLine(CultureInfo.InvariantCulture,
                $"{i + 1}.{name} {McpTime(results[i].Start, results[i].StartPts)} - " +
                $"{(results[i].End is { } end && results[i].EndPts is { } endPts ? McpTime(end, endPts) : "end of file")}");
            if (KeptSeconds(index, results[i]) is { } length)
                report.AppendLine(CultureInfo.InvariantCulture,
                    $"   Length: {McpClock(length)} ({McpSeconds(Math.Round(length, 6))} s)");
            if (file.Clips[i].Notes.Length > 0)
                report.AppendLine(CultureInfo.InvariantCulture, $"   Notes: {file.Clips[i].Notes}");
        }

        // 附上每个边界两侧的画面，供大模型在结束前核对。文件已经写出：核对图做不出来时照常返回写出结果并说明原因，
        // 以免大模型以为没有写出、不加覆盖重试而失败。
        IReadOnlyList<ContentBlock> images = [];
        try
        {
            var byteCut = ByteCut(file);
            var (made, review) = McpBoundaryReview(index, BoundaryRows(index, results, byteCut),
                file.Clips.Select(clip => clip.Name).ToArray(), byteCut is not null, token);
            images = made;
            report.Append(review);
        }
        catch (Exception exception) when (!token.IsCancellationRequested && exception is McpToolException or IOException
                                              or InvalidDataException or UnauthorizedAccessException or FFmpegException
                                              or InvalidOperationException or ArgumentException)
        {
            report.AppendLine(CultureInfo.InvariantCulture,
                $"The file was written, but the boundary check image could not be made: {exception.Message} " +
                $"Check the boundaries with frames_around instead.");
        }
        return new CallToolResult { Content = [new TextContentBlock { Text = report.ToString() }, .. images] };
    }

    /// <summary>读取一个片段：起点必须给出，起点和终点各只能用时间或 pts 中的一种。</summary>
    private static ClipPointRequest ClipRequest(McpArguments clip)
    {
        var start = clip.Get(ClipStart);
        var startPts = clip.Get(ClipStartPts);
        var end = clip.Get(ClipEnd);
        var endPts = clip.Get(ClipEndPts);
        if (start is not null && startPts is not null)
            throw new McpToolException($"{clip.Owner}: give either start or start_pts, not both.");
        if (end is not null && endPts is not null)
            throw new McpToolException($"{clip.Owner}: give either end or end_pts, not both.");
        if (start is null && startPts is null)
            throw new McpToolException($"{clip.Label(ClipStart)} or {clip.Label(ClipStartPts)} is required.");
        return new ClipPointRequest(start ?? 0, end, clip.Get(ClipName) ?? "", clip.Get(ClipNotes) ?? "", startPts, endPts,
            clip.Get(ClipSelected) ?? true);
    }

    /// <summary>
    /// 片段保留的时长（秒）：从起点帧的显示时间到终点帧显示结束（终点帧的时间加上一帧的时长），到文件结尾的片段算到最后一帧。
    /// 一帧的时长取起点帧、终点帧各自与下一帧（没有时与上一帧）间隔中较短的一个：录像末尾不完整的一帧常与上一帧隔得较远，
    /// 不能用它的间隔。找不到相邻帧时返回 null。
    /// </summary>
    internal static double? KeptSeconds(MediaClipIndex index, ClipPointResult result)
    {
        var last = result.EndPts is { } endPts ? index.FrameAtOrBefore(endPts) : index.FrameAtOrBefore(index.ToPts(index.Duration));
        if (last is not { } end || end.Pts < result.StartPts)
            return null;
        var steps = new[] { Step(result.StartPts), Step(end.Pts) }.Where(step => step > 0).ToArray();
        if (steps.Length == 0)
            return null;
        var step = steps.Min();
        return (end.Pts - result.StartPts + step) * index.TimeBase.num / (double)index.TimeBase.den;

        long Step(long pts) => index.FrameAtOrAfter(pts + 1) is { } next ? next.Pts - pts
            : index.FrameAtOrBefore(pts - 1) is { } previous ? pts - previous.Pts : 0;
    }

    /// <summary>与桌面端载入视频时相同：TS 包布局受支持时按字节剪辑，否则 MP4/MKV 类文件按重封装剪辑，保持原格式（AVI、FLV 写成 MKV）。</summary>
    internal static ClipSourceKind ClipSourceOf(string inputPath, MediaClipIndex index, CancellationToken token)
    {
        var layout = TsPacketLayout.Detect(inputPath, token);
        if (layout.GetSupport() == TsPacketLayoutSupport.Supported)
            return new ClipSourceKind(layout.Extension, layout.Extension);
        if (!RemuxExportService.IsSupportedInput(index.FormatName))
            return new ClipSourceKind(null, null);
        using var input = MediaInputFile.Open(inputPath, () => token.IsCancellationRequested);
        input.LoadStreamInfo();
        return new ClipSourceKind(null, RemuxExportService.CanExport(input) ? RemuxExportService.SourceContainer(input, inputPath) : null);
    }

    /// <summary>能否逐帧剪辑（智能剪辑）：与桌面端载入视频时调用同一项检查，按来源自身的容器判断。</summary>
    internal static FrameAccurateSupport FrameAccurateSupportOf(string inputPath, MediaClipIndex index, ClipSourceKind source,
        CancellationToken token)
    {
        if (source.Container is not { } container)
            return FrameAccurateSupport.Container;
        var settings = FrameAccurateSettings(inputPath, index, container, source.TsExtension, null);
        using var input = MediaInputFile.Open(inputPath, () => token.IsCancellationRequested);
        input.LoadStreamInfo();
        return FrameAccurateExportService.CheckSupport(input, index.VideoIndex, settings.StreamIndices, container);
    }

    /// <summary>
    /// 按时间生成保留模式的剪辑点文件，各片段的边界与在桌面端同一画面上标记得到的相同（时间、PTS、字节位置），
    /// 并带有与桌面端相同尺寸的起止缩略图。片段都标为“起止尚未核对”。
    /// 起点与终点的画面都保留。逐帧剪辑：起点取在该时刻或之后显示的第一帧，终点取不晚于该时刻的最后一帧。
    /// 关键帧剪辑：起止都退到不晚于该时刻的关键帧；起止落在同一关键帧时终点延到下一个关键帧。
    /// “不晚于”按截断到毫秒的显示时间比较（见 <see cref="ShownByPts"/>），照显示的时间填写即选中那一帧。
    /// </summary>
    internal static async Task<(ClipPointFile File, IReadOnlyList<ClipPointResult> Results)> BuildClipPointsAsync(
        string inputPath, IReadOnlyList<ClipPointRequest> requests, bool frameAccurate, CancellationToken token)
    {
        using var index = MediaClipIndex.Open(Path.GetFullPath(inputPath), token: token);
        return await BuildClipPointsAsync(inputPath, requests, frameAccurate, index, token).ConfigureAwait(false);
    }

    /// <summary>同上，使用调用方已打开的 <paramref name="index"/>（须是同一文件的索引）。</summary>
    internal static async Task<(ClipPointFile File, IReadOnlyList<ClipPointResult> Results)> BuildClipPointsAsync(
        string inputPath, IReadOnlyList<ClipPointRequest> requests, bool frameAccurate, MediaClipIndex index,
        CancellationToken token)
    {
        inputPath = Path.GetFullPath(inputPath);
        if (requests.Count == 0)
            throw new InvalidDataException("At least one clip is required.");
        var source = ClipSourceOf(inputPath, index, token);
        if (source.Container is null)
            throw new InvalidDataException("This file cannot be cut: only TS, M2TS, MP4, MOV, M4V, MKV, WebM, AVI and FLV sources are supported, " +
                                           "and some old AVI and FLV codecs cannot be written to any output format.");
        if (frameAccurate && FrameAccurateSupportOf(inputPath, index, source, token) != FrameAccurateSupport.Supported)
            throw new InvalidDataException("Frame-accurate cutting is not supported for this file; use keyframe precision.");

        var clips = new List<ProjectClip>(requests.Count);
        var results = new List<ClipPointResult>(requests.Count);
        using var reader = new FrameSnapshotReader(index, token);
        foreach (var request in requests)
        {
            token.ThrowIfCancellationRequested();
            var startSeconds = request.StartPts is { } givenStart ? index.Seconds(givenStart) : request.Start;
            double? endSeconds = request.EndPts is { } givenEnd ? index.Seconds(givenEnd) : request.End;
            if (!double.IsFinite(startSeconds) || startSeconds < 0 ||
                startSeconds >= index.Duration + ClipRangePlanner.BoundaryTolerance)
                throw new InvalidDataException($"Start {TsTime(startSeconds)} is outside the video (0 to {TsTime(index.Duration)}).");
            if (endSeconds is { } requestedEnd && (!double.IsFinite(requestedEnd) || requestedEnd < startSeconds))
                throw new InvalidDataException($"End {TsTime(requestedEnd)} must not be earlier than start {TsTime(startSeconds)}.");
            var startTarget = request.StartPts ?? FirstPtsFrom(index, startSeconds);
            long? endTarget = request.EndPts ?? (endSeconds is { } seconds ? ShownByPts(index, seconds) : null);

            ClipFrame start;
            ClipFrame? last;
            if (frameAccurate)
            {
                start = index.FrameAtOrAfter(startTarget)
                        ?? throw new InvalidDataException($"No frame is shown at or after {TsTime(startSeconds)}.");
                last = endTarget is { } end ? index.FrameAtOrBefore(end) : null;
                if (last is { } final && final.Pts < start.Pts)
                    throw new InvalidDataException($"The clip {TsTime(startSeconds)}–{TsTime(endSeconds!.Value)} contains no frame.");
            }
            else
            {
                start = index.KeyFrameAtOrBefore(request.StartPts ?? ShownByPts(index, startSeconds));
                last = endTarget is { } end ? index.KeyFrameAtOrBefore(end) : null;
                if (last is { } key && key.Pts <= start.Pts)
                    last = index.KeyFrameAfter(start.Pts);
            }

            var clip = new ProjectClip
            {
                Name = request.Name, Notes = request.Notes, StartTime = DesktopTime(index, start.Pts), StartPts = start.Pts,
                StartPosition = Math.Max(0, start.Position), FrameAccurate = frameAccurate, IsSelected = request.Selected,
                NeedsBoundaryReview = true, StartThumbnailJpeg = ClipThumbnail(reader, start)
            };
            if (last is { } end2)
            {
                clip.EndTime = DesktopTime(index, end2.Pts);
                clip.EndPts = end2.Pts;
                clip.EndFramePosition = end2.Position;
                // 关键帧剪辑 TS 时，终点字节位置是终点画面所在 PES 的结尾，与桌面端标记终点时的扫描相同。
                clip.EndPosition = source.TsExtension is not null && !frameAccurate
                    ? await TsClipBoundaryResolver.ResolveEndAsync(inputPath, end2.Position, index.Pts90k(end2.Pts),
                        end2.Signature, token, index.FieldContinuation).ConfigureAwait(false)
                    : Math.Max(1, end2.Position);
                clip.EndThumbnailJpeg = ClipThumbnail(reader, end2);
            }
            else
            {
                clip.EndTime = index.Duration;
                clip.EndPosition = -1;
                clip.EndFramePosition = -1;
            }
            clips.Add(clip);
            results.Add(new ClipPointResult(index.Seconds(start.Pts), last is { } endFrame ? index.Seconds(endFrame.Pts) : null,
                start.Pts, last?.Pts));
        }

        var project = new CutterProject { Source = new ProjectSource { Path = inputPath }, Clips = clips };
        CutterProjectFile.PopulateSources(project);
        var file = new ClipPointFile
        {
            Source = project.Source!,
            PreviewSelection = new PreviewStreamSelection(index.VideoIndex, index.VideoPid, index.ProgramId),
            Duration = index.Duration, FirstFramePts = index.OriginPts,
            TimeBaseNumerator = index.TimeBase.num, TimeBaseDenominator = index.TimeBase.den,
            TimeBasedSource = source.TsExtension is null || frameAccurate,
            CutMode = frameAccurate ? ClipCutMode.FrameAccurate : ClipCutMode.KeyFrame,
            ClipMode = ClipListMode.Keep, Clips = clips
        };
        CutterProjectFile.ValidateClipPoints(file);
        return (file, results);
    }

    /// <summary>
    /// 画面在桌面端时间轴上的秒数：与桌面端相同地经 TimeSpan 换算（精确到 100 纳秒），
    /// 使写出的时间与在桌面端同一画面上标记得到的数值完全相同。
    /// </summary>
    private static double DesktopTime(MediaClipIndex index, long pts) =>
        TimeSpan.FromSeconds((pts - index.OriginPts) / ((double)index.TimeBase.den / index.TimeBase.num)).TotalSeconds;

    /// <summary>写出剪辑点文件：先写到同一目录的临时文件再发布，不覆盖时目标已存在即失败。</summary>
    internal static Task WriteClipPointsAsync(ClipPointFile file, string outputPath, bool overwrite, CancellationToken token) =>
        WriteEditFileAsync(outputPath, ClipPointExtension, "clip point file", file.Source.Path,
            () => CutterProjectFile.SerializeClipPoints(file), overwrite, token);

    /// <summary>把剪辑点写成桌面端工程（.tscut），写出方式与剪辑点文件相同，并保存音频延迟的数值与是否启用。</summary>
    internal static Task WriteProjectAsync(ClipPointFile file, string outputPath, bool overwrite, CancellationToken token,
        int audioDelayMs = 0, bool audioDelayEnabled = false) =>
        WriteEditFileAsync(outputPath, ProjectExtension, "project file", file.Source.Path,
            () => CutterProjectFile.Serialize(ProjectOf(file, audioDelayMs, audioDelayEnabled)), overwrite, token);

    /// <summary>
    /// 剪辑点对应的工程：与桌面端打开同一视频、标记同样的片段后保存的工程相同，没有导出队列，除音频延迟外导出设置都取默认值。
    /// 版本号的规则也与桌面端相同：删除模式用 6，逐帧剪辑用 5，其余用 4。
    /// </summary>
    internal static CutterProject ProjectOf(ClipPointFile file, int audioDelayMs = 0, bool audioDelayEnabled = false) => new()
    {
        Version = file.ClipMode == ClipListMode.Remove ? 6 : file.CutMode == ClipCutMode.FrameAccurate ? 5 : 4,
        Source = file.Source, PreviewSelection = file.PreviewSelection, CutMode = file.CutMode, ClipMode = file.ClipMode,
        AudioDelayMs = audioDelayMs, AudioDelayEnabled = audioDelayEnabled, Clips = file.Clips
    };

    private static string TsTime(double seconds) => TsCheckEvent.FormatTime(seconds);

    private static async Task WriteEditFileAsync(string outputPath, string extension, string kind, string sourcePath,
        Func<string> serialize, bool overwrite, CancellationToken token)
    {
        outputPath = Path.GetFullPath(outputPath);
        if (!string.Equals(Path.GetExtension(outputPath), extension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The {kind} must use the {extension} extension.");
        ClipExportRunner.CheckOutput(outputPath, [sourcePath], overwrite);
        var json = serialize();
        var temporary = Path.Combine(Path.GetDirectoryName(outputPath)!, $".tscutter-{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temporary, json, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            ClipExportRunner.OutputAccess(overwrite).PublishOutput(temporary, outputPath, overwrite);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    /// <summary>
    /// 桌面端片段列表中的缩略图：画面按比例放进 160×90、四周补黑，JPEG 质量 80。画面解码不了（例如录像末尾不完整的一帧）时
    /// 不附缩略图，片段照常写出。
    /// </summary>
    private static byte[]? ClipThumbnail(FrameSnapshotReader reader, ClipFrame frame)
    {
        using var image = TryCapture(() => reader.CaptureFitted(frame, ClipThumbnailWidth, ClipThumbnailHeight));
        return image is null ? null
            : ContactSheet.Compose([image], 1, ClipThumbnailWidth, ClipThumbnailHeight, ClipThumbnailQuality, gap: 0);
    }
}
