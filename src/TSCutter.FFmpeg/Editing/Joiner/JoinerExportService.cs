using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.FFmpeg.Media;
using TSCutter.FFmpeg.Muxing;
using FF = TSCutter.FFmpeg.NativeMethods;
using static TSCutter.FFmpeg.Editing.Joiner.JoinerExportFailure;

namespace TSCutter.FFmpeg.Editing.Joiner;

internal static partial class JoinerExportService
{
    private const int MaxRangeCount = 256;

    private sealed record SourceTracks(bool Transport, int? ProgramId, MediaStream Video, MediaStream[] Tracks)
    {
        /// <summary>轨道由用户手动配对。</summary>
        public bool ChosenByUser { get; init; }
    }

    internal readonly record struct LocatedRange(ClipFrame First, ClipFrame? Last, ClipFrame? EndExclusive);

    private sealed record TransportPart(TsJoinSpan Span, FrameAccurateExportSegment? Native = null,
        long? CopyStartPts = null, long? CopyEndPts = null, VideoProbeCut? Video = null, bool CopyOnly = false)
    {
        public JoinerVideoTarget? PatchTarget { get; init; }
        public TsProgramTableRecovery? Tables { get; set; }
        public TsPreparedJoin? PreparedCopy { get; set; }

        public FrameAccurateExportRequest NativeRequest(string outputPath) => new(outputPath, [Native!])
        {
            RequireNativeTransport = true,
            NativeCopyOnly = CopyOnly,
            VideoTarget = PatchTarget,
            NativeProgramId = Span.ProgramId,
            RequiredNativeCopy = CopyStartPts is { } start ? (start, CopyEndPts) : null
        };
    }

    private sealed class Plan(JoinerPrecision precision)
    {
        public bool AllowsVideoVerification => precision == JoinerPrecision.KeyFrame;
        public List<JoinerCutPreview> Cuts { get; } = [];
        public List<RemuxExportSegment> Remux { get; } = [];
        public List<FrameAccurateExportSegment> Exact { get; } = [];
        public List<TransportPart> Transport { get; } = [];
        public List<JoinerExportNotice> Notices { get; } = [];
        public bool Reinterleave { get; set; }
        public TsPreparedJoin? PreparedTransport { get; set; }
        public IReadOnlyList<JoinerVideoVerification.PacketWindow>? VideoPacketWindows { get; set; }
        public List<VideoVerificationSeam> VideoVerificationSeams { get; } = [];
        public JoinerVideoTarget? VideoTarget { get; init; }
        public IReadOnlyList<JoinerAudioTarget> AudioTargets { get; init; } = [];
        public bool NeedsEncoding => AudioTargets.Count > 0 || VideoTarget is not null || Transport.Any(part => part.Native is not null && !part.CopyOnly) ||
            Notices.Any(notice => notice is JoinerVideoBoundaryNotice);

        public FrameAccurateExportRequest ExactRequest(string path) => new(path, Exact) { IsOrdinaryJoiner = true, VideoTarget = VideoTarget };
    }

    // 完整预检保留请求、导出计划和验证摘要，不保留解码器、文件句柄或导出权限。
    private sealed record PreparedInspection(JoinerEntry[] Entries, JoinerPrecision Precision, string Container,
        IMediaFileAccess Access, Plan Plan)
        : JoinerExportInspection(Plan.NeedsEncoding, Plan.Notices.ToArray(), Plan.Cuts.ToArray())
    {
        public bool Matches(IReadOnlyList<JoinerEntry> entries, JoinerPrecision precision, string container)
        {
            if (Precision != precision || Container != container || !ReferenceEquals(Access, MediaFileAccessHost.Current) ||
                Entries.Length != entries.Count)
                return false;
            for (var i = 0; i < Entries.Length; i++)
            {
                var expected = Entries[i];
                var actual = entries[i];
                if (expected.SourcePath != actual.SourcePath || expected.ProgramId != actual.ProgramId ||
                    expected.VideoStreamIndex != actual.VideoStreamIndex || expected.VideoPid != actual.VideoPid ||
                    !expected.Ranges.SequenceEqual(actual.Ranges) || !SameTracks(expected.StreamIndices, actual.StreamIndices) ||
                    !SameTracks(expected.ExcludedStreamPids, actual.ExcludedStreamPids) ||
                    expected.TrackPairing?.ReferencePath != actual.TrackPairing?.ReferencePath ||
                    !SameTracks(expected.TrackPairing?.Pairs, actual.TrackPairing?.Pairs))
                    return false;
            }
            return true;

            static bool SameTracks<T>(IReadOnlyList<T>? left, IReadOnlyList<T>? right) =>
                left is null ? right is null : right is not null && left.SequenceEqual(right);
        }
    }

    internal static bool CanReuseInspection(JoinerExportInspection inspection, IReadOnlyList<JoinerEntry> entries,
        JoinerPrecision precision, string container) => inspection is PreparedInspection prepared &&
        prepared.Matches(entries, precision, container) && SourcesUnchanged(prepared.Sources, SnapshotSources(entries));

    public static async Task<JoinerExportInspection> InspectAsync(IReadOnlyList<JoinerEntry> entries, JoinerPrecision precision,
        string container, CancellationToken token = default, bool previewOnly = false, IProgress<JoinerInspectionProgress>? progress = null)
    {
        var access = MediaFileAccessHost.Current;
        var snapshot = entries.Select(entry => entry with
        {
            Ranges = entry.Ranges.ToArray(), StreamIndices = entry.StreamIndices?.ToArray(),
            ExcludedStreamPids = entry.ExcludedStreamPids?.ToArray(),
            TrackPairing = entry.TrackPairing is { } pairing ? pairing with { Pairs = pairing.Pairs.ToArray() } : null
        }).ToArray();
        var sources = SnapshotSources(snapshot);
        var plan = await PrepareAsync(snapshot, precision, container, token, previewOnly, progress).ConfigureAwait(false);
        if (plan.Remux.Count > 0)
            await RemuxExportService.CheckJoinerBoundariesAsync(plan.Remux, token).ConfigureAwait(false);
        EnsureSourcesUnchanged(sources, snapshot);
        if (!previewOnly && sources.All(source => source.Version is not null) && ReferenceEquals(access, MediaFileAccessHost.Current))
            return new PreparedInspection(snapshot, precision, container, access, plan)
            {
                Sources = sources, Reinterleave = plan.Reinterleave, AudioPlanIdentity = plan.PreparedTransport?.AudioPlanIdentity
            };
        return new(plan.NeedsEncoding, plan.Notices.ToArray(), plan.Cuts.ToArray())
        {
            Sources = sources, Reinterleave = plan.Reinterleave, AudioPlanIdentity = plan.PreparedTransport?.AudioPlanIdentity
        };
    }

    // 服务内部同步转发进度，只在更新界面时切换线程，避免子任务结束后仍收到过期的进度回调。
    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    public static async Task ExportAsync(string outputPath, IReadOnlyList<JoinerEntry> entries, JoinerPrecision precision,
        bool allowTranscode, IProgress<double>? progress = null, CancellationToken token = default,
        JoinerExportInspection? approvedInspection = null, bool overwriteApproved = false, JoinerApprovedTarget? approvedTarget = null)
    {
        var container = RemuxContainers.OfFile(outputPath);
        var access = MediaFileAccessHost.Current;
        access.DemandOutput(outputPath);
        if (entries.Any(entry => MediaFileUtil.ConflictsWithSource(outputPath, entry.SourcePath)))
            throw new MediaOutputConflictException(outputPath, sameAsSource: true);
        using var captured = approvedTarget is null ? CaptureApprovedTarget(outputPath, overwriteApproved) : null;
        var replaced = approvedTarget ?? captured;
        if (replaced is not null && !replaced.Matches(outputPath))
            throw WithJoinerError(new IOException("The approved output changed. Choose the destination again."),
                JoinerExportError.OutputChanged, outputPath);
        token.ThrowIfCancellationRequested();
        var sources = approvedInspection?.Sources ?? SnapshotSources(entries);
        Plan plan;
        if (approvedInspection is PreparedInspection prepared)
        {
            if (!prepared.Matches(entries, precision, container))
                throw WithJoinerError(new InvalidOperationException("The inspected join request changed."), JoinerExportError.PlanChanged);
            entries = prepared.Entries;
            plan = prepared.Plan;
        }
        else
        {
            EnsureSourcesUnchanged(sources, entries);
            plan = await PrepareAsync(entries, precision, container, token).ConfigureAwait(false);
        }
        EnsureSourcesUnchanged(sources, entries);
        if (approvedInspection is not null && (approvedInspection.RequiresTranscode != plan.NeedsEncoding ||
            approvedInspection.Reinterleave != plan.Reinterleave ||
            !approvedInspection.Notices.SequenceEqual(plan.Notices) || !approvedInspection.Cuts.SequenceEqual(plan.Cuts) ||
            !string.Equals(approvedInspection.AudioPlanIdentity, plan.PreparedTransport?.AudioPlanIdentity, StringComparison.Ordinal)))
            throw WithJoinerError(new InvalidOperationException("The join plan changed. Inspect the ranges again before exporting."),
                JoinerExportError.PlanChanged);
        if (plan.NeedsEncoding && !allowTranscode)
            throw WithJoinerError(new InvalidOperationException("The join requires encoding, but it was not approved."),
                JoinerExportError.TranscodeRequired);

        // 各导出后端只写入本任务的临时文件。全部检查通过后才替换用户确认的目标文件。
        var directory = Path.GetDirectoryName(Path.GetFullPath(outputPath))!;
        var staging = Path.Combine(directory, $".tscutter-join-{Guid.NewGuid():N}.{container}");
        using var record = TemporaryOutputLog.Record(staging);
        var ready = false;
        var lastPercent = 0.0;
        var lastReport = 0L;
        var writing = progress is null ? null : new InlineProgress<double>(value =>
        {
            // 子任务写完后还要复核源文件和输出目标，最终文件就位后才能报告 100%。
            var percent = Math.Min(value, 99.9);
            var now = Environment.TickCount64;
            if (!double.IsFinite(value) || percent <= lastPercent ||
                lastPercent > 0 && percent < 99.9 && now - lastReport < 80)
                return;
            lastReport = now;
            lastPercent = percent;
            progress.Report(percent);
        });
        try
        {
            if (plan.Transport.Count > 0)
                await ExportTransportAsync(staging, entries, sources, plan, writing, token).ConfigureAwait(false);
            else if (plan.Exact.Count > 0)
            {
                var report = writing is null ? null : new InlineProgress<FrameAccurateExportProgress>(item => writing.Report(item.Percent));
                await new FrameAccurateExportService().ExportAsync(plan.ExactRequest(staging), report, token).ConfigureAwait(false);
            }
            else
            {
                var request = new RemuxExportRequest(staging, plan.Remux) { UseFirstTrackMetadata = true };
                var report = writing is null ? null : new InlineProgress<RemuxExportProgress>(item => writing.Report(item.Percent));
                await new RemuxExportService().ExportAsync(request, report, token).ConfigureAwait(false);
            }
            ready = true;
            token.ThrowIfCancellationRequested();
            EnsureSourcesUnchanged(sources, entries);
            if (entries.Any(entry => MediaFileUtil.ConflictsWithSource(outputPath, entry.SourcePath)))
                throw new MediaOutputConflictException(outputPath, sameAsSource: true);
            if (replaced is not null && !replaced.Matches(outputPath))
                throw WithJoinerError(new IOException("The approved output changed while joining. Choose the destination again."),
                    JoinerExportError.OutputChanged, outputPath);
            token.ThrowIfCancellationRequested();
            access.PublishApprovedOutput(staging, outputPath, overwrite: replaced is not null);
            ready = false;
            progress?.Report(100);
        }
        finally
        {
            if (ready)
                access.DiscardOutput(staging);
        }
    }

    internal static JoinerApprovedTarget? CaptureApprovedTarget(string outputPath, bool overwriteApproved)
    {
        if (!Path.Exists(outputPath))
            return null;
        if (!overwriteApproved || !File.Exists(outputPath))
            throw new MediaOutputConflictException(outputPath, sameAsSource: false);
        using var handle = File.OpenHandle(outputPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = RandomAccess.GetLength(handle);
        var lastWriteTimeUtc = File.GetLastWriteTimeUtc(handle);
        var identity = OutputFileOwnership.Capture(outputPath, handle, privateOutput: true);
        if (identity.Matches(outputPath))
            return new JoinerApprovedTarget(identity, length, lastWriteTimeUtc);
        identity.Dispose();
        throw WithJoinerError(new IOException("Could not verify the identity of the approved output."),
            JoinerExportError.OutputIdentity, outputPath);
    }

    private static JoinerSourceStamp[] SnapshotSources(IReadOnlyList<JoinerEntry> entries) => entries
        .Select(entry => Path.GetFullPath(entry.SourcePath))
        .Distinct(StringComparer.Ordinal)
        .Select(path =>
        {
            MediaFileAccessHost.Current.DemandReadable(path);
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return new JoinerSourceStamp(path, RandomAccess.GetLength(handle), File.GetLastWriteTimeUtc(handle),
                OutputFileOwnership.ReadVersion(handle));
        }).ToArray();

    private static void EnsureSourcesUnchanged(IReadOnlyList<JoinerSourceStamp> sources, IReadOnlyList<JoinerEntry> entries)
    {
        if (!SourcesUnchanged(sources, SnapshotSources(entries)))
            throw WithJoinerError(new IOException("A join source changed. Inspect the ranges again before exporting."),
                JoinerExportError.SourceChanged);
    }

    /// <summary>
    /// 比较前后两次记录的源文件。正在录制的 TS 会在末尾继续追加，不影响已检查的区间：
    /// 同一个文件只是变长时视为未改变；变短、换成别的文件，或长度不变却被改写，才视为改变。
    /// </summary>
    internal static bool SourcesUnchanged(IReadOnlyList<JoinerSourceStamp> before, IReadOnlyList<JoinerSourceStamp> after) =>
        before.Count == after.Count && before.Zip(after).All(pair => pair.First == pair.Second || Appended(pair.First, pair.Second));

    private static bool Appended(JoinerSourceStamp before, JoinerSourceStamp after) =>
        before.Path == after.Path && after.Length > before.Length &&
        (before.Version is { } first ? after.Version is { } second && first.Volume == second.Volume &&
            first.Low == second.Low && first.High == second.High : after.Version is null) &&
        IsTransportStream(after.Path);

    private static bool IsTransportStream(string path)
    {
        try
        {
            using var stream = MediaFileUtil.OpenRead(path);
            return TsPacketLayout.Detect(stream).PacketSize != 0;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static async Task<Plan> PrepareAsync(IReadOnlyList<JoinerEntry> entries, JoinerPrecision precision, string container,
        CancellationToken token, bool previewOnly = false, IProgress<JoinerInspectionProgress>? progress = null)
    {
        if (entries.Count == 0 || entries.Any(entry => entry.Ranges.Count == 0) || entries.Sum(entry => entry.Ranges.Count) > MaxRangeCount)
            throw WithJoinerError(new InvalidDataException($"Select between 1 and {MaxRangeCount} ranges to join."),
                JoinerExportError.RangeCount, null, MaxRangeCount);
        if (container is not ("ts" or "mp4" or "mkv"))
            throw WithJoinerError(new NotSupportedException("Joiner supports TS, MP4, and MKV output."),
                JoinerExportError.UnsupportedContainer);

        var plan = await Task.Run(() => LocateCuts(entries, precision, container, token, previewOnly), token).ConfigureAwait(false);
        if (previewOnly)
            return plan;
        if (plan.Transport.Count > 0)
            progress?.Report(new(JoinerInspectionStage.PreparingTransport));
        if (plan.Transport.Any(part => part.Native is not null))
        {
            // 无论只改写压缩包还是重编码片段首尾，原生拼接都要求所有输入使用标准 TS 包格式。
            await Task.Run(() =>
            {
                var paths = plan.Transport.Select(part => Path.GetFullPath(part.Span.SourcePath)).Distinct(StringComparer.Ordinal);
                foreach (var path in paths)
                    TsPacketLayout.Detect(path, token).EnsureSupported(standardOnly: true);
            }, token).ConfigureAwait(false);
            await PrepareNativeTransportAsync(plan, token).ConfigureAwait(false);
        }
        else if (plan.Transport.Count > 0)
            await PrepareTransportAsync(plan, token, progress).ConfigureAwait(false);
        if (plan.Exact.Count > 0)
        {
            // 预检不依赖实际保存位置，只用带目标扩展名的占位路径校验请求，不创建文件。
            var request = plan.ExactRequest($".tscutter-join-{Guid.NewGuid():N}.{container}");
            var encodedSources = await Task.Run(() => new FrameAccurateExportService().InspectJoinedEncoding(request, token), token)
                .ConfigureAwait(false);
            if ((plan.VideoTarget is not null || plan.AudioTargets.Count > 0) && precision == JoinerPrecision.KeyFrame && encodedSources.Length > 0)
                throw WithJoinerError(new NotSupportedException("The main video requires boundary encoding."),
                    JoinerExportError.IncompleteGop, encodedSources[0]);
            foreach (var path in encodedSources)
                plan.Notices.Add(new JoinerVideoBoundaryNotice(path));
        }
        return plan;
    }

    private static Plan LocateCuts(IReadOnlyList<JoinerEntry> entries, JoinerPrecision precision, string container,
        CancellationToken token, bool previewOnly, RepairPlan? repair = null)
    {
        var target = repair?.Target;
        var plan = new Plan(precision) { VideoTarget = target, AudioTargets = repair?.Audio ?? [] };
        using var targetInput = target is null ? null : Open(entries[repair!.EntryIndex], token);
        if (target is not null && container == "ts" && !previewOnly)
            new FrameAccurateExportService().CheckPatchEncoder(targetInput!, target, token);
        var first = entries[0];
        using var firstInput = Open(first, token);
        var reference = SelectTracks(firstInput, first, container);
        var slotLanguages = reference.Tracks.Select(track => TrackRole(track).Language).ToArray();
        string? transportConfig = null;
        for (var entryIndex = 0; entryIndex < entries.Count; entryIndex++)
        {
            token.ThrowIfCancellationRequested();
            var entry = entries[entryIndex];
            using var otherInput = entryIndex == 0 ? null : Open(entry, token);
            var tracks = otherInput is null ? reference : MatchTracks(reference, SelectTracks(otherInput, entry, container),
                entries, entryIndex, slotLanguages);
            // 常规直拷无需额外探测。发现双向修补时，先按全部实际选段选出主体，再按原顺序生成写出计划。
            if (repair is null && (IsPatchPair(reference.Video, tracks.Video) || NeedsAudioRepair(reference, tracks, container)))
            {
                var selected = SelectTargets(entries, firstInput, reference, precision, container, token);
                return LocateCuts(entries, precision, container, token, previewOnly, selected);
            }
            var patch = target is not null && ValidateVideoTarget(targetInput!.Streams[target.VideoIndex], tracks.Video,
                entry, container, target.FieldOrder, repair!.FieldOrders[entryIndex]);
            var audioPatches = plan.AudioTargets.Where(audio =>
                AudioCandidate.From(tracks.Tracks[audio.Slot], entryIndex, 0).Format != audio.Format).ToArray();
            CheckCompatibility(reference, tracks, plan, container, entryIndex, entry);
            var selection = new PreviewStreamSelection(tracks.Video.Index, tracks.Video.Id, tracks.ProgramId);
            using var index = OpenIndex(entry.SourcePath, selection, token);
            var originSeconds = index.OriginPts * index.TimeBase.num / (double)index.TimeBase.den;
            var streamIndices = tracks.Tracks.Select(stream => stream.Index).ToList();
            var remux = new RemuxExportSettings
            {
                Container = container, ReferenceVideoIndex = index.VideoIndex, TimelineOriginSeconds = originSeconds,
                StreamIndices = streamIndices
            };
            var exact = new FrameAccurateExportSettings { Container = container, VideoIndex = index.VideoIndex, StreamIndices = streamIndices };

            if (tracks.Transport && (patch || plan.AudioTargets.Count > 0))
            {
                var support = FrameAccurateExportService.CheckSupport(otherInput ?? firstInput, index.VideoIndex, streamIndices, container);
                if (support != FrameAccurateSupport.Supported && support != FrameAccurateSupport.Encoder)
                    throw new FrameAccurateExportException(FrameAccurateExportError.Unsupported, entry.SourcePath, support);
            }

            var ranges = NormalizeEntry(entry.Ranges);
            for (var rangeIndex = 0; rangeIndex < ranges.Count; rangeIndex++)
            {
                token.ThrowIfCancellationRequested();
                var range = ranges[rangeIndex];
                var (firstFrame, last, endExclusive) = repair is null
                    ? LocateRange(index, range, precision) : repair.Ranges[entryIndex][rangeIndex];
                if (patch)
                    (last, endExclusive) = EncodedEnd(index, range, last, endExclusive);
                if (!previewOnly && !tracks.Transport && tracks.Video.Codecpar?.CodecId == AVCodecID.AV_CODEC_ID_AVS3)
                    VerifyAvs3Decoding(entry.SourcePath, index.VideoIndex, firstFrame.Pts, token);
                // 出点恰好落在下一 GOP 的起点时，预检显示该边界，避免把末帧的显示时长误报为切点偏移。
                double? reportedEnd = last is { } frame ? index.Seconds(frame.Pts) : null;
                if (endExclusive is { } boundary && range.End is { } mark &&
                    Math.Abs(index.Seconds(boundary.Pts) - mark.Time) <= ClipRangePlanner.BoundaryTolerance)
                    reportedEnd = index.Seconds(boundary.Pts);
                plan.Cuts.Add(new(entryIndex, rangeIndex, index.Seconds(firstFrame.Pts), reportedEnd));
                if (audioPatches.Length > 0)
                {
                    last = LastVideoFrame(index, last);
                    var duration = RetainedTicks(index, firstFrame, last.Value, endExclusive);
                    foreach (var audio in audioPatches)
                    {
                        var source = AudioCandidate.From(tracks.Tracks[audio.Slot], entryIndex, duration);
                        if (duration * audio.Format.Rate < 90000L * audio.Format.FrameSize)
                            throw WithJoinerError(new InvalidDataException("Audio patch shorter than one access unit."),
                                JoinerExportError.AudioPatchTooShort, entry.SourcePath, audio.Slot + 1);
                        plan.Notices.Add(new JoinerAudioPatchNotice(entry.SourcePath, entryIndex, rangeIndex,
                            source.Index, source.Format, audio, duration));
                    }
                }
                if (patch)
                {
                    var final = LastVideoFrame(index, last);
                    var duration = RetainedTicks(index, firstFrame, final, endExclusive);
                    plan.Notices.Add(PatchNotice(tracks.Video, targetInput!.Streams[target!.VideoIndex],
                        entry.SourcePath, entryIndex, rangeIndex, duration, repair!.TotalTicks90k, target.FieldOrder));
                    var segment = ClipExportSegments.FrameAccurate(entry.SourcePath, ToKeptRange(index, firstFrame, final), exact, false)
                        with { AudioPatches = audioPatches, EncodeVideoPatch = true };
                    if (tracks.Transport)
                    {
                        var position = firstFrame.TransportPosition >= 0 ? firstFrame.TransportPosition :
                            Math.Max(0, index.KeyFrameAtOrBefore(firstFrame.Pts).TransportPosition);
                        var span = TransportSpan(tracks, index, position, -1, final);
                        plan.Transport.Add(new(span, segment) { PatchTarget = target });
                    }
                    else
                        plan.Exact.Add(segment);
                    continue;
                }
                if (!tracks.Transport)
                {
                    if (precision == JoinerPrecision.FrameAccurate || repair is not null)
                        plan.Exact.Add(ClipExportSegments.FrameAccurate(entry.SourcePath, ToKeptRange(index, firstFrame, last), exact, false)
                            with { AudioPatches = audioPatches });
                    else
                        plan.Remux.Add(ToRemuxSegment(index, firstFrame, last, endExclusive, remux));
                    continue;
                }
                if (precision == JoinerPrecision.FrameAccurate)
                    AddExactTransport(plan, otherInput ?? firstInput, index, tracks, exact, firstFrame, last, ref transportConfig);
                else
                    AddTransportCopy(plan, tracks, index, firstFrame, endExclusive, last, ref transportConfig);
                if (audioPatches.Length > 0)
                {
                    var part = plan.Transport[^1];
                    plan.Transport[^1] = part with { Native = part.Native! with { AudioPatches = audioPatches } };
                }
            }
        }
        // 原生改写可能改变包的分布。多段拼接时，若视频之外只有支持的音轨，则按统一的输出时钟重新交织。
        plan.Reinterleave = plan.Transport.Count > 1 && plan.Transport.Any(part => part.Native is not null) &&
            reference.Tracks.Skip(1).All(track => track.Codecpar?.CodecId is
                AVCodecID.AV_CODEC_ID_AC3 or AVCodecID.AV_CODEC_ID_EAC3 or AVCodecID.AV_CODEC_ID_MP2 or
                AVCodecID.AV_CODEC_ID_AAC or AVCodecID.AV_CODEC_ID_AAC_LATM);
        return plan;
    }

    // 只在同一条目内排序、合并区间。不同条目按用户指定的顺序拼接，保留重复区间。
    internal static IReadOnlyList<KeptRange> NormalizeEntry(IReadOnlyList<KeptRange> ranges)
    {
        var normalized = new List<KeptRange>();
        if (ranges.Any(range => !double.IsFinite(range.Start.Time) || range.Start.Time < 0 ||
            range.End is { } end && (!double.IsFinite(end.Time) || end.Time < range.Start.Time)))
            throw WithJoinerError(new InvalidDataException("Invalid join range."), JoinerExportError.InvalidRange);
        foreach (var range in ranges.OrderBy(range => range.Start.Time))
        {
            if (normalized.Count == 0)
                normalized.Add(range);
            else if (normalized[^1].End is { } previousEnd)
            {
                if (range.Start.Time > previousEnd.Time)
                    normalized.Add(range);
                else if (range.End is not { } end || end.Time > previousEnd.Time)
                    normalized[^1] = normalized[^1] with { End = range.End };
            }
        }
        return normalized;
    }

    private static MediaInputFile Open(JoinerEntry entry, CancellationToken token)
    {
        MediaInputFile? input = null;
        try
        {
            input = MediaInputFile.Open(entry.SourcePath, () => token.IsCancellationRequested);
            input.LoadStreamInfo();
            return input;
        }
        catch (Exception error)
        {
            input?.Dispose();
            if (IsUnreadableVideo(error))
                WithJoinerError(error, JoinerExportError.InvalidSource, entry.SourcePath);
            throw;
        }
    }

    // 使用与正式导出相同的节目和轨道选择，但不检查其他条目或扫描整份 TS。
    internal static MediaClipIndex OpenPreviewIndex(JoinerEntry entry, CancellationToken token = default)
    {
        using var input = Open(entry, token);
        var tracks = SelectTracks(input, entry, input.InputFormat?.Name == "mpegts" ? "ts" : "mkv");
        return OpenIndex(entry.SourcePath, new(tracks.Video.Index, tracks.Video.Id, tracks.ProgramId), token);
    }

    private static MediaClipIndex OpenIndex(string path, PreviewStreamSelection selection, CancellationToken token)
    {
        try
        {
            return MediaClipIndex.OpenForJoiner(path, selection, token);
        }
        catch (Exception error) when (IsUnreadableVideo(error))
        {
            WithJoinerError(error, JoinerExportError.InvalidSource, path);
            throw;
        }
    }

    private static bool IsUnreadableVideo(Exception error) =>
        error is (InvalidDataException or FFmpegException) && !TsPacketLayoutErrors.TryGet(error, out _);

    private static SourceTracks SelectTracks(MediaInputFile input, JoinerEntry entry, string container)
    {
        var format = input.InputFormat?.Name;
        var transport = format == "mpegts";
        if (!transport && !RemuxExportService.CanExport(input))
            throw WithJoinerError(new NotSupportedException($"{entry.SourcePath}: unsupported input format '{format}'."),
                JoinerExportError.InputContainer, entry.SourcePath);
        if (transport != (container == "ts"))
            throw WithJoinerError(new NotSupportedException($"{entry.SourcePath}: do not mix TS with MP4/MKV in a join."),
                JoinerExportError.MixedContainers, entry.SourcePath);
        MediaStream video;
        try
        {
            if (transport && entry.VideoPid is { } pid)
                video = MediaClipIndex.ResolveVideo(input, null, videoPid: pid, programId: entry.ProgramId);
            else if (entry.VideoStreamIndex is { } index)
                video = input.Streams.FirstOrDefault(stream => stream.Index == index);
            else
                video = MediaClipIndex.ResolveVideo(input, null, programId: transport ? entry.ProgramId : null);
        }
        catch (Exception error) when (error is InvalidDataException or NoVideoTrackException)
        {
            WithJoinerError(error, JoinerExportError.VideoUnavailable, entry.SourcePath);
            throw;
        }
        if (!video.IsValid || video.IsAttachedPicture || video.Codecpar?.CodecType != AVMediaType.AVMEDIA_TYPE_VIDEO)
            throw WithJoinerError(new InvalidDataException($"{entry.SourcePath}: the selected video track is unavailable."),
                JoinerExportError.VideoUnavailable, entry.SourcePath);

        MediaProgram? program = null;
        if (transport)
        {
            program = input.Programs.Where(item => item.ContainsStream(video.Index) &&
                    (entry.ProgramId is not { } programId || item.Id == programId))
                .Select(item => (MediaProgram?)item).FirstOrDefault();
            if (program is null)
                throw WithJoinerError(new InvalidDataException($"{entry.SourcePath}: no reliable TS program for the selected video."),
                    JoinerExportError.ProgramUnavailable, entry.SourcePath);
        }

        var enabled = transport ? null : entry.StreamIndices;
        var excludedPids = transport ? entry.ExcludedStreamPids : null;
        var tracks = input.Streams.Where(stream => (program is null || program.Value.ContainsStream(stream.Index)) &&
                (enabled is null || enabled.Contains(stream.Index)) && (excludedPids is null || !excludedPids.Contains(stream.Id)) &&
                !stream.IsAttachedPicture &&
                stream.Codecpar?.CodecType is AVMediaType.AVMEDIA_TYPE_AUDIO or AVMediaType.AVMEDIA_TYPE_SUBTITLE)
            .OrderBy(stream => stream.Codecpar?.CodecType).ThenBy(stream => stream.Index).ToArray();
        if (enabled is not null)
        {
            var omitted = enabled.Except(tracks.Select(stream => stream.Index).Append(video.Index)).ToArray();
            if (omitted.Length > 0)
                throw WithJoinerError(new NotSupportedException($"{entry.SourcePath}: selected tracks #{string.Join(", #", omitted)} cannot be kept in Joiner."),
                    JoinerExportError.TrackUnavailable, entry.SourcePath, omitted);
        }
        return new(transport, program?.Id, video, [video, .. tracks]);
    }

    private static SourceTracks MatchTracks(SourceTracks reference, SourceTracks source, IReadOnlyList<JoinerEntry> entries,
        int entryIndex, string[] slotLanguages)
    {
        var entry = entries[entryIndex];
        if (ApplyPairing(reference, source, entries[0], entry) is { } paired)
        {
            for (var slot = 1; slot < slotLanguages.Length; slot++)
            {
                if (slotLanguages[slot].Length == 0)
                    slotLanguages[slot] = TrackRole(paired.Tracks[slot]).Language;
            }
            return paired;
        }
        if (source.Tracks.Length != reference.Tracks.Length)
            throw Unmatched(entryIndex, JoinerExportError.TrackCount, entry.SourcePath,
                $"{entry.SourcePath}: the selected track counts differ.");
        var remaining = source.Tracks.Skip(1).ToList();
        var sameSource = SameSource(entries[0], entry);
        var samePids = HasSamePids(reference, source);
        var slots = new List<MediaStream> { source.Video };
        foreach (var expected in reference.Tracks.Skip(1))
        {
            // 每条输出轨道以首次明确标注的语言为准，避免因首段未标语言而把不同语言的轨道拼在一起。
            var language = slotLanguages[slots.Count];
            if (FindMatch(expected, remaining, language, sameSource, samePids) is not { } match)
            {
                var expectedLanguage = language.Length == 0 ? "und" : language;
                throw Unmatched(entryIndex, JoinerExportError.TrackMatch, entry.SourcePath,
                    $"{entry.SourcePath}: select matching tracks for output slot {slots.Count + 1} ({expectedLanguage}).",
                    slots.Count + 1, expectedLanguage);
            }
            if (language.Length == 0)
                slotLanguages[slots.Count] = TrackRole(match).Language;
            slots.Add(match);
            remaining.Remove(match);
        }
        return source with { Tracks = slots.ToArray() };
    }

    /// <summary>在 <paramref name="remaining"/> 中找出唯一能与输出轨道对应的一条；没有或不止一条时返回 null。</summary>
    private static MediaStream? FindMatch(MediaStream expected, IEnumerable<MediaStream> remaining, string language,
        bool sameSource, bool samePids)
    {
        var candidates = remaining.Where(track => track.Codecpar?.CodecType == expected.Codecpar?.CodecType).ToArray();
        var title = TrackRole(expected).Title;
        var sameLanguage = candidates.Where(track => TrackRole(track).Language == language).ToArray();
        if (sameLanguage.Length > 0)
            candidates = sameLanguage;
        else if (language.Length > 0)
            candidates = candidates.Where(track => TrackRole(track).Language.Length == 0).ToArray();

        // 同源条目可同时核对流索引和 ID 来区分候选轨道；不同来源之间不按流索引猜测轨道对应关系。
        if (sameSource && candidates.Length > 1)
        {
            var original = candidates.Where(track => track.Index == expected.Index && track.Id == expected.Id).ToArray();
            if (original.Length == 1)
                candidates = original;
        }
        if (candidates.Length > 1 && title.Length > 0)
        {
            var sameTitle = candidates.Where(track => string.Equals(TrackRole(track).Title, title, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (sameTitle.Length > 0)
                candidates = sameTitle;
        }
        if (candidates.Length > 1)
        {
            var compatible = candidates.Where(track => Mismatch(expected, track) is null).ToArray();
            if (compatible.Length > 0)
                candidates = compatible;
        }
        // 语言、标题和格式都区分不了时，两个 TS 的轨道 PID 完全一致才按 PID 配对。
        if (candidates.Length > 1 && samePids)
        {
            var samePid = candidates.Where(track => track.Id == expected.Id).ToArray();
            if (samePid.Length == 1)
                candidates = samePid;
        }
        return candidates.Length == 1 ? candidates[0] : null;
    }

    private static bool SameSource(JoinerEntry first, JoinerEntry entry) =>
        string.Equals(Path.GetFullPath(first.SourcePath), Path.GetFullPath(entry.SourcePath), StringComparison.Ordinal);

    /// <summary>两个 TS 的音频与字幕轨是否一一对应：每个 PID 在两边都有，且类型相同。视频轨已单独选定，不参与比较。</summary>
    private static bool HasSamePids(SourceTracks reference, SourceTracks source)
    {
        return reference.Transport && source.Transport && Tracks(reference).SequenceEqual(Tracks(source));

        static IEnumerable<(int Id, AVMediaType? Type)> Tracks(SourceTracks tracks) =>
            tracks.Tracks.Skip(1).OrderBy(track => track.Id).Select(track => (track.Id, track.Codecpar?.CodecType));
    }

    private static (string Language, string Title) TrackRole(MediaStream stream)
    {
        stream.Metadata.TryGetValue("language", out var language);
        if (!stream.Metadata.TryGetValue("title", out var title))
            stream.Metadata.TryGetValue("name", out title);
        var code = MediaMuxDefaults.NormalizeLanguage(language ?? "");
        return (code == "und" ? "" : code, title?.Trim() ?? "");
    }

    private static unsafe RemuxStreamMismatch? Mismatch(MediaStream first, MediaStream other) =>
        RemuxExportService.GetStreamMismatch(first, other, compareMetadata: false);

    private static unsafe void CheckCompatibility(SourceTracks reference, SourceTracks source, Plan plan, string container,
        int entryIndex, JoinerEntry entry)
    {
        for (var slot = 0; slot < source.Tracks.Length; slot++)
        {
            if (slot == 0 && plan.VideoTarget is not null || plan.AudioTargets.Any(target => target.Slot == slot))
                continue;
            var input = source.Tracks[slot];
            var reason = entryIndex > 0 ? Mismatch(reference.Tracks[slot], input) : null;
            if (!source.Transport && input.Codecpar is { } codec && !MediaMuxService.SupportsCodec(container, codec.CodecId))
                reason ??= new RemuxStreamMismatch.ContainerCodec(codec.CodecName, container);
            if (reason is null)
                continue;
            throw WithJoinerError(new NotSupportedException($"{entry.SourcePath} #{input.Index}: {RemuxExportService.DescribeMismatch(reason)}. No safe conversion is available in this mode."),
                JoinerExportError.NoSafeConversion, entry.SourcePath, input.Index, reason);
        }
    }

    internal static ClipFrame ResolveFrame(MediaClipIndex index, KeptBoundary marker, bool first)
    {
        var saved = marker.Pts != FF.AV_NOPTS_VALUE;
        var pts = saved ? index.ResolveFramePts(marker.Pts) : index.ToPts(marker.Time);
        var candidate = first ? index.FrameAtOrAfter(pts) : index.FrameAtOrBefore(pts);
        if (candidate is not { } frame || saved && frame.Pts != pts)
            throw WithJoinerError(new InvalidDataException($"{index.SourcePath}: the selected frame is no longer available."),
                JoinerExportError.FrameUnavailable, index.SourcePath);
        return frame;
    }

    // 预览微调和正式导出共用同一套场对、关键帧及 TS 独立访问点判定。
    internal static LocatedRange LocateRange(MediaClipIndex index, KeptRange range, JoinerPrecision precision)
    {
        var start = ResolveFrame(index, range.Start, first: true);
        var last = range.End is { } marker ? ResolveFrame(index, marker, first: false) : (ClipFrame?)null;
        if (last is { } lastFrame && lastFrame.Pts < start.Pts)
            throw WithJoinerError(new InvalidDataException($"{index.SourcePath}: the selected range is empty."),
                JoinerExportError.EmptyRange, index.SourcePath);
        if (precision == JoinerPrecision.FrameAccurate)
            return new(start, last, null);

        var firstKey = FindKey(index, start.Pts, forward: true, forStart: true) ??
            throw WithJoinerError(new InvalidDataException($"{index.SourcePath}: no safe keyframe at or after the start."),
                JoinerExportError.NoSafeKeyframe, index.SourcePath);
        if (last is not { } desiredLast || index.FrameAtOrAfter(desiredLast.Pts + 1) is not { } next)
            return new(firstKey, last, null);
        var exclusive = FindKey(index, next.Pts, forward: false, forStart: false);
        if (exclusive is not { } end || end.Pts <= firstKey.Pts ||
            index.IsTransportStream && end.TransportPosition <= firstKey.TransportPosition)
            throw WithJoinerError(new InvalidDataException($"{index.SourcePath}: the range does not contain a complete GOP. Adjust the points or use frame-accurate mode."),
                JoinerExportError.IncompleteGop, index.SourcePath);
        return new(firstKey, index.FrameAtOrBefore(end.Pts - 1), end);
    }

    /// <summary>
    /// 出点关键帧之后可能还有显示更早的前导画面，直接复制时只能连同它们一起舍弃。重新编码可以解出这些画面，
    /// 因此保留到选定的出点或关键帧之前。
    /// </summary>
    internal static (ClipFrame? Last, ClipFrame? EndExclusive) EncodedEnd(MediaClipIndex index, KeptRange range,
        ClipFrame? last, ClipFrame? endExclusive)
    {
        if (endExclusive is not { EndKeyPts: { } key } || range.End is not { } marker)
            return (last, endExclusive);
        last = index.FrameAtOrBefore(Math.Min(key - 1, ResolveFrame(index, marker, first: false).Pts));
        return (last, index.FrameAtOrAfter(last!.Value.Pts + 1));
    }

    // 微调时可提前入点或延后出点。切点是否安全取决于它是入点还是出点，与搜索方向无关。
    internal static ClipFrame? FindKey(MediaClipIndex index, long pts, bool forward, bool forStart)
    {
        if (index.IsTransportStream)
            return index.FindTransportKey(pts, forward, forStart);
        var before = index.KeyFrameAtOrBefore(pts);
        if (!forStart && index.OrdinaryHevc)
        {
            var after = index.KeyFrameAfter(pts);
            var useNext = forward ? (before.HevcGroupStart ?? before.Pts) < pts : after?.HevcGroupStart <= pts;
            var candidate = useNext ? after : before;
            // 目标落在下一组的前导画面之间时，这一组的显示起点已经过去，继续向后找。
            if (forward && candidate is { HevcGroupStart: { } start } passed && start < pts)
                candidate = index.KeyFrameAfter(passed.Pts);
            if (candidate is not { } key)
                return null;
            var display = key.HevcGroupStart ?? key.Pts;
            if (forward ? display < pts : display > pts)
                return null;
            return key with { Pts = display, EndKeyPts = key.Pts == display ? null : key.Pts };
        }
        if (forward && before.Pts < pts)
            return index.KeyFrameAfter(pts);
        return !forward && before.Pts > pts ? null : before;
    }

    private static RemuxExportSegment ToRemuxSegment(MediaClipIndex index, ClipFrame first, ClipFrame? last,
        ClipFrame? endExclusive, RemuxExportSettings settings)
    {
        var anchor = endExclusive is { EndKeyPts: { } key } end ? end with { Pts = key } : endExclusive;
        var range = ToKeptRange(index, first, anchor);
        var segment = ClipExportSegments.Remux(index.SourcePath, range, settings, endExclusive: true)
            with { VerifyJoinerBoundary = true, HevcDisplayEndPts = endExclusive?.EndKeyPts is null ? null : endExclusive.Value.Pts };
        if (endExclusive is not null || last is not { } finalFrame)
            return segment;
        // 明确选中视频末帧时，以该帧显示结束的时刻为出点，不延长到音频或字幕末尾。
        var duration = index.DisplayDuration(finalFrame);
        if (duration <= 0)
            throw WithJoinerError(new InvalidDataException($"{index.SourcePath}: the final video frame duration is unknown."),
                JoinerExportError.FinalFrameDuration, index.SourcePath);
        return segment with
        {
            EndSeconds = index.Seconds(finalFrame.Pts + duration), EndExclusive = true, EndAtVideoEof = true
        };
    }

    private static KeptRange ToKeptRange(MediaClipIndex index, ClipFrame first, ClipFrame? last)
    {
        KeptBoundary Marker(ClipFrame frame) => new(index.Seconds(frame.Pts), frame.Pts, frame.Position);
        return new(Marker(first), last is { } end ? Marker(end) : null);
    }
}
