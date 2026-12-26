using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Editing;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Editing.Export;
using static TSCutter.FFmpeg.Editing.Export.ClipCutPlanning;
using TSCutter.FFmpeg.Media;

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
