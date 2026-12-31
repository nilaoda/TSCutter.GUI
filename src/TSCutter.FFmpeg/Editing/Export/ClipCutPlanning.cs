using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Editing;
using TSCutter.Core.IO;
using TSCutter.Core.Media;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Processing;
using TSCutter.FFmpeg.Editing.AudioRebuild;
using TSCutter.FFmpeg.Media;
using TSCutter.FFmpeg.Muxing;

namespace TSCutter.FFmpeg.Editing.Export;

/// <summary>剪辑命令与工程导出共用的规划步骤：读取来源、整理片段、确定导出设置与检查输出。</summary>
internal static class ClipCutPlanning
{
    /// <summary>
    /// 打开所选视频流以按时间定位剪辑点。与桌面端相同，不读取整个文件：只读开头的关键包确定时间轴原点，
    /// 之后每个剪辑点只读取其附近的包。
    /// </summary>
    public static MediaClipIndex OpenIndex(string inputPath, PreviewStreamSelection? selection, int? videoPid,
        int? programId, CancellationToken token)
    {
        try
        {
            return MediaClipIndex.Open(inputPath, selection, videoPid, programId, token);
        }
        catch (NoVideoTrackException)
        {
            throw new ClipExportPlanException(ClipExportPlanError.NoVideo);
        }
        catch (InvalidDataException exception) when (!token.IsCancellationRequested)
        {
            throw new ClipExportPlanException(ClipExportPlanError.VideoUnavailable, exception.Message);
        }
    }

    /// <summary>
    /// MP4、MKV 等来源的导出设置，输出全部轨道，或 <paramref name="streamIndices"/> 中的轨道。
    /// 输出为 TS 时排除 TS 无法保留的轨道（文字字幕、封面等），经 <paramref name="tracksExcluded"/> 报告容器与轨道；
    /// 其他容器放不下的轨道在写出前报错。所剪的视频始终保留。
    /// </summary>
    public static RemuxExportSettings RemuxSettings(string inputPath, MediaClipIndex index, string container, int? programId,
        int audioDelayMs, Action<string, IReadOnlyList<string>>? tracksExcluded = null, IReadOnlyCollection<int>? streamIndices = null)
    {
        using var input = MediaInputFile.Open(inputPath, () => false);
        input.LoadStreamInfo();
        var settings = ClipExportSettings.CreateRemux(input, index.VideoIndex, index.OriginPts, index.TimeBase, container);
        if (programId is { } id && input.Programs.FirstOrDefault(program => program.Id == id) is { } selected)
            settings.StreamIndices = settings.StreamIndices.Where(selected.ContainsStream).ToList();
        if (streamIndices is not null)
            settings.StreamIndices = settings.StreamIndices.Where(streamIndices.Contains).ToList();
        if (container == "ts")
        {
            var kept = settings.StreamIndices.Where(stream => stream == index.VideoIndex ||
                RemuxExportService.CanCopyTrack(container, input.Streams[stream])).ToList();
            var excluded = DescribeTracks(input, settings.StreamIndices.Except(kept));
            settings.StreamIndices = kept;
            if (excluded.Length > 0)
                tracksExcluded?.Invoke(container, excluded);
        }
        settings.AudioDelayMs = audioDelayMs;
        return settings;
    }

    private static string[] DescribeTracks(FormatContext input, IEnumerable<int> tracks) =>
        tracks.Select(index => $"#{index} {input.Streams[index].Codecpar?.CodecName}".TrimEnd()).ToArray();

    public static FrameAccurateExportSettings FrameAccurateSettings(string inputPath, MediaClipIndex index, string container,
        string? sourceTs, int? programId, IReadOnlyCollection<int>? excludedPids = null, int audioDelayMs = 0,
        Action<string, IReadOnlyList<string>>? tracksExcluded = null, IReadOnlyCollection<int>? streamIndices = null)
    {
        using var input = MediaInputFile.Open(inputPath, () => false);
        input.LoadStreamInfo();
        // MP4/MKV 来源沿用封装导出的轨道；TS 来源取视频所属节目的轨道，输出容器由目标扩展名决定。
        var excluded = new List<string>();
        var remux = sourceTs is null
            ? RemuxSettings(inputPath, index, container, programId, 0, (_, tracks) => excluded.AddRange(tracks),
                streamIndices) : null;
        var settings = ClipExportSettings.CreateFrameAccurate(input, index.VideoIndex, remux, container, null, excludedPids);
        if (remux is not null)
            excluded.AddRange(DescribeTracks(input, remux.StreamIndices.Except(settings.StreamIndices)));
        if (excluded.Count > 0)
            tracksExcluded?.Invoke(container, excluded);
        settings.Container = container;
        settings.AudioDelayMs = audioDelayMs;
        return settings;
    }

    /// <summary>保存的片段（保留模式）按桌面端合并导出的规则整理为重封装片段：端点画面保留，排序后合并重叠或相接的片段。</summary>
    public static IReadOnlyList<RemuxExportSegment> MergedRemuxSegments(string inputPath, IEnumerable<ProjectClip> clips,
        RemuxExportSettings settings) =>
        ClipSegmentMerger.Merge(clips.Select(clip =>
            ClipExportSegments.Remux(inputPath, ClipExportSegments.FromClip(clip), settings, endExclusive: false)));

    /// <summary>
    /// 显示时间截断到毫秒后不晚于 <paramref name="seconds"/> 的最后一个 PTS，用于“不晚于该时刻”的取帧。桌面端和网格图把时间
    /// 截断到毫秒显示，帧的实际时间常比显示的稍晚；照显示的时间给出终点或关键帧时，选中的就是显示该时间的那一帧。
    /// </summary>
    public static long ShownByPts(MediaClipIndex index, double seconds) => FirstPtsFrom(index, seconds + 0.001) - 1;

    /// <summary>
    /// 不早于 <paramref name="seconds"/> 的第一个 PTS，用于“在该时刻或之后”的取帧。MOV、MP4 的时间基可以粗到一个单位就是一帧，
    /// 四舍五入会取到前一帧，因此向上取整；减去的极小量抵消秒数换算的浮点误差。
    /// </summary>
    public static long FirstPtsFrom(MediaClipIndex index, double seconds) => index.OriginPts +
        (long)Math.Ceiling(seconds * index.TimeBase.den / index.TimeBase.num - 0.001);

    /// <summary>
    /// 查看 <paramref name="seconds"/> 处画面时取的帧，与剪辑的取帧规则一致：在该时刻或之后显示的第一帧，没有时取最后一帧；
    /// 只看关键帧时取显示时间不晚于该时刻的关键帧。
    /// </summary>
    public static ClipFrame FrameAt(MediaClipIndex index, double seconds, bool keyFrame)
    {
        var shown = ShownByPts(index, seconds);
        return keyFrame ? index.KeyFrameAtOrBefore(shown)
            : index.FrameAtOrAfter(FirstPtsFrom(index, seconds)) ?? index.FrameAtOrBefore(shown) ?? index.KeyFrameAtOrBefore(shown);
    }

    /// <summary>
    /// 保存的片段（保留模式）按桌面端帧精确合并导出的规则整理：起点早于时间轴原点时按原点处理（此时不再按起点签名定位），
    /// 端点画面保留，排序后合并重叠或相接的片段。
    /// </summary>
    public static List<FrameAccurateExportSegment> FrameAccurateClipSegments(string inputPath, IEnumerable<ProjectClip> clips,
        long origin, FrameAccurateExportSettings settings, MediaClipIndex? index = null) =>
        ClipSegmentMerger.Merge(clips.Select(clip =>
            ClipExportSegments.FrameAccurate(inputPath, AlignFieldBoundaries(ClipExportSegments.FromClip(clip), index),
                settings, endExclusive: false, origin)));

    /// <summary>
    /// 剪辑点文件保留的各段，起止精确到画面，与保存的剪辑精度无关：保留模式输出各段的终点画面，重叠或相接的合为一段；
    /// 删除模式取反，终点画面属于删除范围，不输出。
    /// </summary>
    public static List<KeptRange> PreciseRanges(ClipPointFile points, MediaClipIndex index)
    {
        var origin = new KeptBoundary(0, index.OriginPts, 0);
        if (points.ClipMode == ClipListMode.Remove)
            return ClipRangePlanner.Complement(points.Clips.Select(RemovedRange.FromClip), origin, index.Duration)
                .Select(range => AlignFieldBoundaries(range, index)).ToList();
        return ClipSegmentMerger.Merge(points.Clips.Select(clip => AlignFieldBoundaries(ClipExportSegments.FromClip(clip), index))
            .Select(range => range.Start.Pts < origin.Pts ? range with { Start = origin } : range));
    }

    public static KeptRange AlignFieldBoundaries(KeptRange range, MediaClipIndex? index)
    {
        if (index is null)
            return range;

        KeptBoundary Align(KeptBoundary boundary)
        {
            var pts = index.ResolveFramePts(boundary.Pts);
            return pts == boundary.Pts ? boundary : boundary with { Pts = pts, Signature = null };
        }

        return new KeptRange(Align(range.Start), range.End is { } end ? Align(end) : null);
    }

    /// <summary>
    /// TS 关键帧片段的最终计划：与写出时相同，按 TS 包对齐、按起点字节位置排序并合并重叠或相接的区间
    /// （<see cref="TsClipMerger.NormalizeRanges"/>）。包含开放到结尾片段的段仍记为到结尾。
    /// </summary>
    public static IReadOnlyList<TsClipMergeRange> FinalTsRanges(string inputPath, IReadOnlyList<TsClipMergeRange> ranges)
    {
        var layout = TsPacketLayout.Detect(inputPath);
        var length = new FileInfo(inputPath).Length;
        var openStarts = ranges.Where(range => range.EndPosition <= 0)
            .Select(range => range.StartPosition == 0 ? layout.PacketOffset : range.StartPosition).ToArray();
        return TsClipMerger.NormalizeRanges(ranges, length, layout).Select(segment => new TsClipMergeRange(
            segment.StartPosition,
            openStarts.Any(start => start >= segment.StartPosition && start <= segment.EndPosition) ? -1 : segment.EndPosition,
            segment.StartTimeSeconds, segment.EndTimeSeconds)).ToArray();
    }

    public static ClipSpan[] TsSpans(IEnumerable<TsClipMergeRange> ranges) =>
        ranges.Select(range => new ClipSpan(range.StartTimeSeconds, range.EndPosition < 0 ? null : range.EndTimeSeconds)).ToArray();

    public static ClipSpan[] RemuxSpans(IEnumerable<RemuxExportSegment> segments) =>
        segments.Select(segment => new ClipSpan(segment.StartSeconds, segment.EndSeconds)).ToArray();

    /// <summary>成品中的保留段：终点是保留的最后一帧，与关键帧剪辑和桌面端的出点相同；片段终点排除时取它的前一帧。</summary>
    public static ClipSpan[] FrameAccurateSpans(MediaClipIndex index, IEnumerable<FrameAccurateExportSegment> segments) =>
        segments.Select(segment =>
        {
            long? last = segment.EndPts is not { } end ? null
                : segment.EndExclusive ? index.FrameAtOrBefore(end - 1)?.Pts ?? end : end;
            return new ClipSpan(index.Seconds(segment.StartPts), last is { } pts ? index.Seconds(pts) : null, segment.StartPts, last);
        }).ToArray();

    /// <summary>区间按时间排序并合并重叠或相接的部分；开放到结尾的区间吸收其后的全部区间。</summary>
    public static List<ClipSpan> MergeSpans(IEnumerable<ClipSpan> spans)
    {
        var result = new List<ClipSpan>();
        foreach (var span in spans.OrderBy(span => span.Start))
        {
            if (result.Count > 0 && (result[^1].End is null || span.Start <= result[^1].End))
            {
                var previous = result[^1];
                result[^1] = new ClipSpan(previous.Start,
                    previous.End is null || span.End is null ? null : Math.Max(previous.End.Value, span.End.Value));
            }
            else result.Add(new ClipSpan(span.Start, span.End));
        }
        return result;
    }

    /// <summary>读取 TS 节目清单（不需要 FFmpeg），用于确定视频与音频 PID。</summary>
    public static async Task<TsCheckResult> ReadTsCatalogAsync(string path, CancellationToken token)
    {
        await using var input = MediaFileUtil.OpenRead(path, TsStreamAnalyzer.ReadBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await TsProgramFilterWriter.ReadCatalogAsync(input, Path.GetFileName(path), token).ConfigureAwait(false);
    }

    /// <summary>合并导出用的音频 PID：只导出一个节目时为该节目的音轨，否则为全部节目的音轨。</summary>
    public static int[] AudioPids(TsCheckResult catalog, int? programId) =>
        catalog.Programs.Values.Where(program => programId is null || program.ProgramNumber == programId)
            .SelectMany(program => program.GetAudioPids()).Distinct().Order().ToArray();

    /// <summary>输出扩展名对应的容器名，见 <see cref="RemuxContainers.OfFile"/>。</summary>
    public static string ContainerOf(string path) => RemuxContainers.OfFile(path);

    /// <summary>
    /// TS 输出处理只用于 TS 与 M2TS 输出，去除纯填充包只用于 188 字节包的 TS；不适用时抛出，指明第一个不适用的处理。
    /// </summary>
    public static void CheckOutputProcessing(TsOutputProcessing processing, string container)
    {
        if (processing == TsOutputProcessing.None)
            return;
        if (container is not ("ts" or "m2ts"))
            throw new ClipExportPlanException(ClipExportPlanError.OutputProcessingNotApplicable,
                Enum.GetValues<TsOutputProcessing>().First(flag => flag != TsOutputProcessing.None && processing.HasFlag(flag)),
                container);
        if (container == "m2ts" && processing.HasFlag(TsOutputProcessing.RemoveStuffingPackets))
            throw new ClipExportPlanException(ClipExportPlanError.OutputProcessingNotApplicable,
                TsOutputProcessing.RemoveStuffingPackets, container);
    }

    /// <summary>重建的 PCM 在中间 TS 中为 S302M，转封装时必须能原样复制该编码。</summary>
    public static void CheckPcmContainer(AudioRebuildPlan rebuild, string container, string sourceTs)
    {
        var mergePcm = rebuild.Merges.Any(merge => merge.Outputs.Any(output => output.Enabled && output.Codec == AudioOutputCodec.Pcm));
        var dolbyPcm = rebuild.Tracks.Any(track => track.Outputs.Any(output => output.Enabled && output.Codec == AudioOutputCodec.Pcm));
        if ((!mergePcm && !dolbyPcm) || MediaMuxService.SupportsCodec(container, AudioOutputChain.PcmCarrier))
            return;
        throw new ClipExportPlanException(ClipExportPlanError.PcmContainer, mergePcm, dolbyPcm, container, sourceTs);
    }

    /// <summary>
    /// TS 剪辑换封装时容器无法保留的轨道（PID），导出时自动排除。音轨重建会读取并可能改写的轨道不在其中，
    /// 重建后仍无法保留时由封装器报错。
    /// </summary>
    public static IReadOnlyList<int> UnsupportedPids(IEnumerable<(int Pid, bool CanCopy)> tracks, AudioRebuildPlan? rebuild)
    {
        var rebuilt = (rebuild?.Tracks.Select(track => track.Pid) ?? [])
            .Concat(rebuild?.Merges.SelectMany(merge => merge.SourcePids) ?? []).ToHashSet();
        return tracks.Where(track => !track.CanCopy && !rebuilt.Contains(track.Pid)).Select(track => track.Pid).Distinct().ToArray();
    }

    /// <summary>
    /// 帧精确导出前的检查：不受支持的编码或容器在写出前报告；TS 源时间戳需要归一化时按桌面端确认后的方式处理，
    /// 并调用 <paramref name="normalized"/>。
    /// </summary>
    public static async Task<FrameAccurateExportRequest> PrepareFrameAccurateAsync(FrameAccurateExportRequest request,
        Action? normalized, CancellationToken token)
    {
        var support = ClipExportPreflight.CheckFrameAccurateSupport(request, token);
        if (support != FrameAccurateSupport.Supported)
            throw new ClipExportPlanException(ClipExportPlanError.FrameAccurateUnsupported, support);
        if (!await new FrameAccurateExportService().NeedsTimestampNormalizationAsync(request, token).ConfigureAwait(false))
            return request;
        normalized?.Invoke();
        return request with { NormalizeTimestamps = true };
    }
}
