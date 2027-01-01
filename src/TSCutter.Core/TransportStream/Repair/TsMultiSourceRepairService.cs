using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Processing;
using TSCutter.Core.TransportStream.Psi;

namespace TSCutter.Core.TransportStream.Repair;

public sealed partial class TsMultiSourceRepairService
{
    private const int PacketSize = TsStreamAnalyzer.PacketSize;
    private const ulong PesHashInitialValue = 1469598103934665603UL;
    private const int ReadBufferSize = PacketSize * 32_768;
    private const int ParallelReadBufferSize = PacketSize * 8_192;
    private const int AnchorLength = 4;
    private const int ElementaryAnchorLength = 128;
    private const int MaxElementaryAnchorSuffixLength = MaxElementaryRepairBytes;
    private const int MaxElementaryRepeatedSuffixLength = 256 * 1024;
    private const int ElementaryAnchorHistoryLength =
        ElementaryAnchorLength + MaxElementaryRepeatedSuffixLength;
    private const int ElementarySampleLength = 64;
    private const int AudioElementarySampleInterval = 64 * 1024;
    private const int VideoElementarySampleInterval = 1024 * 1024;
    private const int MaxElementarySamples = 256;
    private const int MinimumElementarySampleMatches = 3;
    private const int FingerprintSampleInterval = 2_048;
    private const int MaxFingerprintSamples = 2_048;
    private const int MaxRepairPacketsPerGap = 256;
    // 大于普通补包上限的精确包锚点候选仅保留边界，搜索范围仍有固定上限。
    private const long MaxAnchoredGapBytes = 32L * 1024 * 1024;
    private const int MaxElementaryRepairPackets = 15;
    private const int MaxElementaryRepairBytes = MaxElementaryRepairPackets * 184;
    private const int MaxElementaryRepairGapsPerMapping = 1_024;
    private const long ElementaryGapSearchPadding90k = 2L * 90_000;
    private const long DonorTimestampIndexInterval90k = 45_000;
    private const long MaxElementarySearchWindowDuration90k = 60L * 90_000;
    private const int MaxElementaryGapsPerSearchTask = 64;
    private const int MaxParallelElementarySearchTasks = 4;
    private const int MaxReferenceGaps = 50_000;
    private const int PesRegionAnchorCount = 2;
    private const int VideoPesRegionAnchorCount = 8;
    private const int PesRegionClosingGoodPesCount = 48;
    private const int MaxPesRegionPackets = 4_096;
    private const int MaxVideoPesRegionPackets = 131_072;
    private const int MaxPesRegionsPerTrack = 4_096;
    private const int DenseDamageAnchorCount = 4;
    private const int DenseDamageMinimumSignals = 3;
    private const long DenseDamageMaximumSpanBytes = PacketSize * 65_536L;
    private const long DenseDamageMaximumSpan90k = 5L * 90_000;
    private const int MaxIndexedVideoPes = 500_000;
    private const int MaxVideoRegionCandidatesPerSource = 32;
    private const int MaxActivePesRegionCandidates = 32;
    private const long CorrelatedVideoPadding90k = 45_000;
    private const int LargeGapAnchorCount = 4;
    private const int LargeGapRecentDeltaCount = 31;
    private const int MaxLargeGapsPerTrack = 4_096;
    private const long MinimumLargeGap90k = 90_000;
    private const long MaximumLargeGap90k = 10L * 60 * 90_000;
    private const long LargeGapMatchTolerance90k = 18_000;
    private const long LargeGapPesBoundaryTolerance90k = 900;
    private const long LargeGapTrackCorrelationTolerance90k = 90_000;
    // 同一个 PES 在两份录像中的时间差别只来自取整；高帧率视频相邻两帧只差几毫秒，不能放宽。
    private const long PrecedingPesTolerance90k = 180;
    // 大段缺口紧邻处还有损坏时，最多向外扩展这么久来寻找连续完好的 PES。
    private const long LargeGapMaximumExpansion90k = 45_000;
    private const long LargeGapRangeInspectionPaddingBytes = 8L * 1024 * 1024;
    private const long LargeGapIncidentHistoryWindow90k = 60L * 90_000;
    private const long LargeGapIncidentWeakMaximumLookback90k = 15L * 90_000;
    private const long LargeGapIncidentMaximumHealthyInterval90k = 2L * 90_000;
    private const long LargeGapIncidentCorrelatedTrackWindow90k = 90_000;
    private const long LargeGapMultiplexBoundaryCoalesceBytes = PacketSize * 32L;
    private const int MaxLargeGapIncidentSnapshotsPerTrack = 64;
    private const int MaxLargeGapIncidentHistoryPesPerTrack = 16_384;
    private const ulong ElementaryHashBase = 257;
    private static readonly ulong ElementaryHashOldestFactor =
        ComputePower(ElementaryHashBase, ElementaryAnchorLength - 1);
    private static readonly ulong ElementarySampleHashOldestFactor =
        ComputePower(ElementaryHashBase, ElementarySampleLength - 1);

    public async Task<TsMultiSourceAnalysisResult> AnalyzeAsync(
        IReadOnlyList<string> sourcePaths,
        string referencePath,
        bool normalizeTimeline = true,
        IProgress<TsMultiSourceProgress>? progress = null,
        IProgress<TsRepairSourceCompleted>? sourceCompleted = null,
        CancellationToken cancellationToken = default,
        bool analyzeCoverage = false)
    {
        if (sourcePaths.Count < 2)
            throw new ArgumentException("At least two source files are required.", nameof(sourcePaths));

        var normalizedReference = Path.GetFullPath(referencePath);
        var sources = new List<TsRepairSourceAnalysis>(sourcePaths.Count);
        foreach (var path in sourcePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var normalizedPath = Path.GetFullPath(path);
            var analyzer = new TsStreamAnalyzer();
            // 多源工具只需先探测节目目录；详细事件、码率时间轴和完整指纹均由后续按需扫描负责。
            var sourceLayout = await Task.Run(() => TsSourceFiles.DetectLayout(path, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (sourceLayout.PacketSize != 0) sourceLayout.EnsureSupported(standardOnly: true);
            var catalog = await Task.Run(() => TsSourceFiles.AnalyzeAsync(
                analyzer, normalizedPath, cancellationToken: cancellationToken,
                options: new TsStreamAnalyzeOptions
                {
                    InventoryOnly = true,
                    MaxBytes = 256L * 1024 * 1024,
                    Features = TsStreamAnalyzeFeatures.None
                }), cancellationToken).ConfigureAwait(false);
            catalog.PacketLayout.EnsureSupported(standardOnly: true);
            sources.Add(new TsRepairSourceAnalysis
            {
                FilePath = normalizedPath,
                Catalog = catalog,
                IsReference = PathsEqual(normalizedPath, normalizedReference)
            });
        }

        var reference = sources.FirstOrDefault(item => item.IsReference) ??
                        throw new ArgumentException("The reference file must be present in the source list.", nameof(referencePath));

        // 参考源在自己的主扫描中同步采集 PCR，扫描结束后再回写已记录的 PTS，
        // 避免从网络盘重复读取参考文件。辅助源则在各自主扫描前按需准备虚拟时间轴。
        var timelineService = new TsTimelineRepairService();
        var result = new TsMultiSourceAnalysisResult { ReferenceSource = reference };
        result.Sources.AddRange(sources);
        var coverageIndexes = analyzeCoverage ? new List<TsRepairCoverageIndex>(sources.Count) : null;
        var referenceStates = BuildReferenceTracks(reference, result.Tracks);
        var referencePcrCollector = normalizeTimeline
            ? new ReferencePcrCollector(reference.Catalog.SyncOffset, reference.Catalog)
            : null;

        var referenceCoverage = analyzeCoverage ? new CoverageIndexCollector(reference) : null;
        var scanOrdinal = 0;
        await ScanReferenceAsync(reference, referenceStates, result.ReferenceBroadcastTimes,
                referencePcrCollector, scanOrdinal++, sources.Count, progress, cancellationToken, referenceCoverage)
            .ConfigureAwait(false);
        if (referenceCoverage is not null)
            coverageIndexes!.Add(referenceCoverage.Complete());
        foreach (var state in referenceStates.Values)
            state.CompletePesRegions();
        var rawTimedTracks = result.Tracks
            .Where(track => track.FirstPts90k != long.MaxValue)
            .ToArray();
        if (rawTimedTracks.Length > 0)
            result.LargeGapTimelineStartPts90k = rawTimedTracks.Min(track => track.FirstPts90k);
        if (referencePcrCollector is not null)
        {
            reference.TimelineAnalysis = TsTimelineRepairService.BuildAnalysisFromPcrSamples(
                reference.FilePath, reference.Catalog, referencePcrCollector.Samples, joinClockSwitches: false);
            ApplyReferenceTimelineNormalization(
                reference, referenceStates.Values, result.ReferenceBroadcastTimes);
        }
        // 先把音频 PES 故障关联到同时间的视频 ES 区域，复合大段缺口才能从
        // 同次事故中最早的视频异常开始，而不是只看到稍后的音频/CC 异常。
        CreateCorrelatedVideoRegions(referenceStates.Values);
        CreateLargeGaps(referenceStates.Values, result.LargeGaps);
        foreach (var track in result.Tracks)
        {
            track.PesSizeErrorCount = track.PesRegions
                .Where(region => region.Reason == TsRepairPesRegionReason.PesSizeMismatch)
                .Sum(region => region.MismatchCount);
        }
        reference.PesSizeErrors = result.Tracks.Sum(track => track.PesSizeErrorCount);
        ReportSourceCompleted(reference, sourceCompleted);

        for (var sourceIndex = 0; sourceIndex < sources.Count; sourceIndex++)
        {
            var source = sources[sourceIndex];
            if (source.IsReference)
                continue;
            var sourceCoverage = analyzeCoverage ? new CoverageIndexCollector(source) : null;
            if (normalizeTimeline && source.Catalog.SyncOffset >= 0 &&
                source.Catalog.Programs.Count > 0)
            {
                var sourceOrdinal = scanOrdinal;
                var timelineProgress = progress is null
                    ? null
                    : new Progress<TsTimelineRepairProgress>(value => progress.Report(
                        new TsMultiSourceProgress(
                            sourceOrdinal, sources.Count, source.FilePath,
                            value.BytesProcessed, value.FileSize,
                            value.BytesPerSecond, value.Elapsed,
                            Phase: TsMultiSourceProgressPhase.DonorTimelineAnalysis)));
                source.TimelineAnalysis = await timelineService.AnalyzeAsync(
                        source.FilePath, source.Catalog, timelineProgress, cancellationToken, joinClockSwitches: false)
                    .ConfigureAwait(false);
            }
            var mappings = BuildTrackMappings(source, referenceStates);
            if (mappings.Count == 0)
            {
                if (sourceCoverage is not null)
                {
                    await ScanPacketsAsync(source.FilePath, source.Catalog.SyncOffset, scanOrdinal,
                        sources.Count, progress, TsMultiSourceProgressPhase.CoverageAnalysis,
                        static (_, _) => { }, cancellationToken, sourceCoverage).ConfigureAwait(false);
                    coverageIndexes!.Add(sourceCoverage.Complete());
                }
                scanOrdinal++;
                ReportSourceCompleted(source, sourceCompleted);
                continue;
            }
            await ScanDonorAsync(source, mappings, scanOrdinal++, sources.Count, progress, cancellationToken, sourceCoverage)
                .ConfigureAwait(false);
            if (sourceCoverage is not null)
            {
                coverageIndexes!.Add(sourceCoverage.Complete());
                mappings.Clear();
            }
            ReportSourceCompleted(source, sourceCompleted);
        }

        foreach (var track in result.Tracks)
        {
            var repairable = 0;
            foreach (var gap in track.Gaps)
            {
                if (gap.Candidates.Count > 0)
                    repairable++;
            }
            track.RepairableGapCount = repairable;
            track.RepairablePesRegionCount = track.PesRegions.Count(region => region.Candidates.Count > 0);
        }
        ValidateCorrelatedVideoCandidates(result.Tracks);
        var allTimedTracks = result.Tracks
            .Where(track => track.FirstPts90k != long.MaxValue && track.LastPts90k != long.MinValue)
            .ToArray();
        // DVB 字幕等稀疏私有流可能长期写入 0x1FFFFFFFF 之类的占位 PTS，不能用它
        // 拉伸整个修复地图。全局 0-based 时间轴优先由可识别音视频轨道确定。
        var timedTracks = allTimedTracks
            .Where(track => GetElementaryKind(track) != TsRepairElementaryKind.None)
            .ToArray();
        if (timedTracks.Length == 0)
            timedTracks = allTimedTracks;
        if (timedTracks.Length > 0)
        {
            result.TimelineStartPts90k = timedTracks.Min(track => track.FirstPts90k);
            result.TimelineEndPts90k = timedTracks.Max(track => track.LastPts90k);
        }
        if (coverageIndexes is not null)
        {
            // 关联候选已经写入结果；建立覆盖查找表前释放主扫描的历史状态，避免两者叠加占用内存。
            referenceStates.Clear();
            // 合并读取后不再有独立扫描的异步边界；先让读取回调栈退出，避免 PES 历史
            // 被内联续体一直保留到覆盖规划或宿主后续操作结束。
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            result.Coverage = BuildCoverageAnalysis(result, coverageIndexes, cancellationToken);
        }
        return result;
    }

    public async Task MatchLargeGapsAsync(
        TsMultiSourceAnalysisResult analysis,
        IProgress<TsMultiSourceProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        foreach (var gap in analysis.LargeGaps)
            gap.Candidates.Clear();
        if (analysis.LargeGaps.Count == 0)
            return;

        var insertAnchors = await ReadInsertAnchorsAsync(analysis, cancellationToken).ConfigureAwait(false);
        var donors = analysis.Sources.Where(item => !item.IsReference).ToArray();
        for (var donorIndex = 0; donorIndex < donors.Length; donorIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var donor = donors[donorIndex];
            var matchers = new List<LargeGapAnchorMatcher>();
            foreach (var gap in analysis.LargeGaps)
            {
                var anchorTrack = analysis.Tracks.FirstOrDefault(item =>
                    item.ReferencePid == gap.AnchorReferencePid);
                var match = anchorTrack?.Matches
                    .Where(item => PathsEqual(item.SourcePath, donor.FilePath))
                    .OrderByDescending(item => item.Confidence)
                    .ThenByDescending(item => item.FingerprintMatches)
                    .FirstOrDefault();
                if (match is null)
                    continue;
                matchers.Add(new LargeGapAnchorMatcher(gap, match));
            }
            if (matchers.Count == 0)
                continue;

            await ScanLargeGapAnchorsAsync(
                    donor, matchers, donorIndex, donors.Length, progress, cancellationToken)
                .ConfigureAwait(false);
            foreach (var matcher in matchers)
            {
                foreach (var range in matcher.Results)
                {
                    var candidate = await InspectLargeGapRangeAsync(
                            analysis, donor, range, insertAnchors, cancellationToken)
                        .ConfigureAwait(false);
                    if (candidate.Tracks.Count == 0 || matcher.Gap.Candidates.Any(item =>
                            PathsEqual(item.SourcePath, candidate.SourcePath) &&
                            item.SourceStartOffset == candidate.SourceStartOffset &&
                            item.SourceEndOffset == candidate.SourceEndOffset))
                    {
                        continue;
                    }
                    matcher.Gap.Candidates.Add(candidate);
                }
            }
        }
    }

    /// <summary>
    /// 连同缺口前的损坏一起替换时，插入点由最早受损的轨道决定，其他轨道多半正处在 PES 中间。读取插入点之前各轨道
    /// 最后几个包，辅助源内容从与之相同的包之后开始，才不会漏掉插入点之后被丢弃的那一段。
    /// </summary>
    private static async Task<Dictionary<(long InsertOffset, int Pid), PacketAnchor>> ReadInsertAnchorsAsync(
        TsMultiSourceAnalysisResult analysis, CancellationToken cancellationToken)
    {
        var result = new Dictionary<(long InsertOffset, int Pid), PacketAnchor>();
        var gaps = analysis.LargeGaps.Where(item => item.IncludesPrecedingDamage).ToArray();
        if (gaps.Length == 0)
            return result;

        var reference = analysis.ReferenceSource;
        await using var stream = MediaFileUtil.OpenRead(
            reference.FilePath, ReadBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
        try
        {
            foreach (var gap in gaps)
            {
                var states = gap.Tracks.ToDictionary(item => item.ReferencePid, _ => new InsertAnchorState());
                var position = Math.Max(
                    reference.Catalog.SyncOffset, gap.ReferenceInsertOffset - LargeGapRangeInspectionPaddingBytes);
                position += (gap.ReferenceInsertOffset - position) % PacketSize;
                stream.Position = position;
                while (position < gap.ReferenceInsertOffset)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var requested = (int)Math.Min(
                        buffer.Length - buffer.Length % PacketSize, gap.ReferenceInsertOffset - position);
                    await stream.ReadExactlyAsync(buffer.AsMemory(0, requested), cancellationToken)
                        .ConfigureAwait(false);
                    for (var offset = 0; offset < requested; offset += PacketSize)
                    {
                        var packet = buffer.AsSpan(offset, PacketSize);
                        if (TryParsePacket(packet, out var info) && states.TryGetValue(info.Pid, out var state))
                            state.Process(packet, info);
                    }
                    position += requested;
                }
                foreach (var (pid, state) in states)
                {
                    if (state.Build() is { } anchor)
                        result[(gap.ReferenceInsertOffset, pid)] = anchor;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        return result;
    }

    private static async Task ScanLargeGapAnchorsAsync(
        TsRepairSourceAnalysis donor,
        IReadOnlyList<LargeGapAnchorMatcher> matchers,
        int sourceIndex,
        int sourceCount,
        IProgress<TsMultiSourceProgress>? progress,
        CancellationToken cancellationToken)
    {
        var states = matchers
            .GroupBy(item => item.Match.SourcePid)
            .ToDictionary(group => group.Key, group => new LargeGapDonorPidState(group, null));
        await ScanPacketsAsync(
            donor.FilePath, donor.Catalog.SyncOffset, sourceIndex, sourceCount, progress,
            TsMultiSourceProgressPhase.LargeGapMatching,
            (packet, fileOffset) =>
            {
                if (!TryParsePacket(packet, out var info) ||
                    !states.TryGetValue(info.Pid, out var state))
                {
                    return;
                }
                if (info.TransportError || info.Discontinuity)
                {
                    state.ResetForDiscontinuity();
                    return;
                }
                var payloadHash = info.HasPayload ? ComputePayloadHash(packet[info.PayloadOffset..]) : 0;
                if (info.HasPayload && state.HasContinuity)
                {
                    var expected = (state.LastContinuityCounter + 1) & 0x0F;
                    if (info.ContinuityCounter == state.LastContinuityCounter &&
                        payloadHash == state.LastPayloadHash)
                        return;
                    if (info.ContinuityCounter != expected)
                        state.ResetForDiscontinuity();
                }
                if (info.HasPayload)
                {
                    state.HasContinuity = true;
                    state.LastContinuityCounter = info.ContinuityCounter;
                    state.LastPayloadHash = payloadHash;
                }
                var elementaryPayload = info.HasPayload
                    ? GetElementaryPayload(packet, info, out _)
                    : default;
                state.ProcessPes(packet, info, fileOffset, elementaryPayload, donor.FilePath);
            }, cancellationToken).ConfigureAwait(false);
        foreach (var state in states.Values)
            state.Complete(donor.Catalog.FileSize, donor.FilePath);
    }

    private static async Task<TsRepairLargeGapCandidate> InspectLargeGapRangeAsync(
        TsMultiSourceAnalysisResult analysis,
        TsRepairSourceAnalysis donor,
        LargeGapRangeMatch range,
        IReadOnlyDictionary<(long InsertOffset, int Pid), PacketAnchor> insertAnchors,
        CancellationToken cancellationToken)
    {
        // 按精确程度依次尝试：起止都按丢包处的包定位；只有起点能按包定位时，终点取下一个完整 PES；
        // 紧邻丢包处的包可能也已损坏，两种方式都再用外侧的包试一次，并替换两者之间的参考包；
        // 辅助源的分包不同、包都对不上时，从缺口前最后一个完整 PES 之后开始；连这个 PES 也找不到时，起止都按时间定位。
        var inspections = new Dictionary<int, LargeGapRangeTrackInspection[]>();
        var usedSourcePids = new HashSet<int>();
        foreach (var boundary in range.Gap.Tracks)
        {
            var referenceTrack = analysis.Tracks.First(item =>
                item.ReferencePid == boundary.ReferencePid);
            var match = referenceTrack.Matches
                .Where(item => PathsEqual(item.SourcePath, donor.FilePath) &&
                               !usedSourcePids.Contains(item.SourcePid))
                .OrderByDescending(item => item.SourcePid == boundary.ReferencePid)
                .ThenByDescending(item => item.Confidence)
                .ThenByDescending(item => item.FingerprintMatches)
                .FirstOrDefault();
            if (match is null)
                continue;
            if (boundary.ReferencePid == range.Gap.AnchorReferencePid &&
                match.SourcePid != range.SourcePid)
            {
                continue;
            }
            usedSourcePids.Add(match.SourcePid);
            // 大段缺失必须使用原始 PTS 差值；虚拟时间轴校正可能正好把真实缺片
            // 压缩成连续时间，若混用会把需要补回的数秒内容误判为不存在。
            var timestampOffset90k = range.TimestampOffset90k;
            var startsAtPacket = IsUnambiguousAnchor(boundary.BeforePacketAnchor);
            var usesPacketAnchors = startsAtPacket && IsUnambiguousAnchor(boundary.AfterPacketAnchor);
            var trackInspections = new List<LargeGapRangeTrackInspection>();
            if (usesPacketAnchors)
                trackInspections.Add(new LargeGapRangeTrackInspection(
                    boundary, match.SourcePid, timestampOffset90k, null, usesPacketAnchors: true,
                    new PacketAnchor([], boundary.PacketAnchorPts90k)));
            if (boundary.Edges is { } edges && IsUsable(edges))
                trackInspections.Add(new LargeGapRangeTrackInspection(
                    boundary, match.SourcePid, timestampOffset90k, null, usesPacketAnchors: true,
                    new PacketAnchor([], edges.OuterBeforeOriginalPts90k), edges));
            if (startsAtPacket)
                trackInspections.Add(new LargeGapRangeTrackInspection(
                    boundary, match.SourcePid, timestampOffset90k, null, usesPacketAnchors: false,
                    new PacketAnchor(boundary.BeforePacketAnchor, boundary.PacketAnchorPts90k)));
            if (boundary.Edges is not null)
                trackInspections.Add(new LargeGapRangeTrackInspection(
                    boundary, match.SourcePid, timestampOffset90k, null, usesPacketAnchors: false,
                    new PacketAnchor(boundary.Edges.OuterBeforeAnchor, boundary.Edges.OuterBeforeOriginalPts90k),
                    boundary.Edges));
            if (insertAnchors.TryGetValue(
                    (range.Gap.ReferenceInsertOffset, boundary.ReferencePid), out var insertAnchor))
            {
                trackInspections.Add(new LargeGapRangeTrackInspection(
                    boundary, match.SourcePid, timestampOffset90k, null, usesPacketAnchors: false, insertAnchor));
            }
            if (boundary.PrecedingPesPts90k != long.MinValue)
                trackInspections.Add(new LargeGapRangeTrackInspection(
                    boundary, match.SourcePid, timestampOffset90k, null, usesPacketAnchors: false,
                    new PacketAnchor([], long.MinValue), startsAfterPrecedingPes: true));
            trackInspections.Add(new LargeGapRangeTrackInspection(
                boundary, match.SourcePid, timestampOffset90k, null, usesPacketAnchors: false,
                new PacketAnchor(boundary.StartPacketAnchor, long.MinValue)));
            inspections[match.SourcePid] = [.. trackInspections];
        }

        var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
        try
        {
            await using var stream = MediaFileUtil.OpenRead(
                donor.FilePath,
                ReadBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            // 视频前后锚点可能早于或晚于同时间的音频 PES。只扩展一个固定的小窗口，
            // 让各轨道分别落到自己的 PES 边界，同时仍避免重新扫描整份辅助文件。
            var scanStartOffset = Math.Max(
                donor.Catalog.SyncOffset,
                range.SourceStartOffset - LargeGapRangeInspectionPaddingBytes);
            scanStartOffset -= (scanStartOffset - donor.Catalog.SyncOffset) % PacketSize;
            var scanEndOffset = Math.Min(
                donor.Catalog.FileSize,
                range.SourceEndOffset + LargeGapRangeInspectionPaddingBytes);
            scanEndOffset -= (scanEndOffset - donor.Catalog.SyncOffset) % PacketSize;
            stream.Position = scanStartOffset;
            var remaining = scanEndOffset - scanStartOffset;
            var fileOffset = scanStartOffset;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var requested = (int)Math.Min(buffer.Length, remaining);
                requested -= requested % PacketSize;
                if (requested <= 0)
                    throw new TsRepairException(TsRepairErrorCode.SourceChanged);
                await stream.ReadExactlyAsync(buffer.AsMemory(0, requested), cancellationToken)
                    .ConfigureAwait(false);
                for (var offset = 0; offset < requested; offset += PacketSize)
                {
                    var packet = buffer.AsSpan(offset, PacketSize);
                    if (!TryParsePacket(packet, out var info))
                        throw new TsRepairException(TsRepairErrorCode.SourceChanged);
                    if (!inspections.TryGetValue(info.Pid, out var pidInspections))
                        continue;
                    foreach (var inspection in pidInspections)
                        inspection.Process(packet, info, fileOffset + offset);
                }
                fileOffset += requested;
                remaining -= requested;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        var usableInspections = inspections.Values
            .Select(items => items.FirstOrDefault(item => item.IsUsable()))
            .OfType<LargeGapRangeTrackInspection>()
            .OrderBy(item => item.Boundary.ReferencePid)
            .ToArray();
        var candidate = new TsRepairLargeGapCandidate
        {
            SourcePath = donor.FilePath,
            SourceStartOffset = usableInspections.Length > 0
                ? usableInspections.Min(item => item.SourceStartOffset)
                : range.SourceStartOffset,
            SourceEndOffset = usableInspections.Length > 0
                ? usableInspections.Max(item => item.SourceEndOffset)
                : range.SourceEndOffset,
            TimestampOffset90k = range.TimestampOffset90k
        };
        foreach (var inspection in usableInspections)
        {
            candidate.Tracks.Add(new TsRepairLargeGapTrackCandidate
            {
                ReferencePid = inspection.Boundary.ReferencePid,
                SourcePid = inspection.SourcePid,
                SourcePacketCount = inspection.PacketCount,
                SourcePayloadPacketCount = inspection.PayloadPacketCount,
                TimestampOffset90k = inspection.TimestampOffset90k,
                SourceStartOffset = inspection.SourceStartOffset,
                SourceEndOffset = inspection.SourceEndOffset,
                EndsAtReferenceLoss = inspection.UsesPacketAnchors && inspection.Boundary.ReferenceLossOffset >= 0,
                ReferenceStartOffset = inspection.ReferenceStartOffset,
                ReplacedEdges = inspection.ReplacedEdges,
                EndsAfterReplacedEdges = inspection.UsesPacketAnchors && inspection.ReplacedEdges is not null
            });
        }
        return candidate;
    }

    private static void ReportSourceCompleted(
        TsRepairSourceAnalysis source,
        IProgress<TsRepairSourceCompleted>? progress) =>
        progress?.Report(new TsRepairSourceCompleted(
            source.FilePath,
            source.IsReference,
            source.Catalog.Programs.Count > 0,
            source.ContinuityErrors,
            source.TransportErrors,
            source.PesSizeErrors));

    public TsRepairOutputPlan BuildOutputPlan(
        TsMultiSourceAnalysisResult analysis,
        IReadOnlySet<int> selectedPids,
        bool includeServiceInformation,
        IReadOnlySet<long>? selectedLargeGapOffsets = null,
        bool repairTimelineOnOutput = false,
        bool extendCoverage = false)
    {
        var plan = new TsRepairOutputPlan
        {
            Analysis = analysis,
            IncludeServiceInformation = includeServiceInformation,
            RepairTimelineOnOutput = repairTimelineOnOutput
        };
        plan.SelectedPids.UnionWith(selectedPids);
        if (selectedLargeGapOffsets is not null)
            plan.SelectedLargeGapOffsets.UnionWith(selectedLargeGapOffsets);

        if (extendCoverage)
        {
            if (analysis.Coverage is null)
                throw new InvalidOperationException("Coverage must be analyzed before extending the output.");
            plan.Coverage = BuildCoveragePlan(analysis, selectedPids);
        }
        var retainedRanges = plan.Coverage is { AddedDuration90k: > 0 }
            ? plan.Coverage.Spans.Single(span => span.IsReference).Ranges : null;
        bool IsRetained(int pid, long start, long end) => retainedRanges is null ||
            retainedRanges.TryGetValue(pid, out var range) && start >= range.Start && end <= range.End;

        var sourceRank = new Dictionary<string, (int Errors, int Order)>(StringComparer.Ordinal);
        for (var index = 0; index < analysis.Sources.Count; index++)
        {
            var source = analysis.Sources[index];
            sourceRank[source.FilePath] = (
                source.ContinuityErrors + source.TransportErrors + source.PesSizeErrors, index);
        }

        var largeGapCoveredBoundaries = new HashSet<(int Pid, long Offset)>();
        var largeGapCoveredRanges = new List<(int Pid, long StartOffset, long EndOffset)>();
        if (selectedLargeGapOffsets is not null)
        {
            // 一处缺口的范围可能包含前面的另一处，先安排范围大的，被它覆盖的轨道不再重复补入。
            foreach (var gap in analysis.LargeGaps.Where(item =>
                             selectedLargeGapOffsets.Contains(item.ReferenceInsertOffset))
                         .OrderByDescending(item => item.Tracks.Max(track => track.ReferenceAfterOffset) -
                                                    item.ReferenceInsertOffset))
            {
                var candidate = gap.Candidates
                    .Select(item => new
                    {
                        Candidate = item,
                        SelectedTrackCount = item.Tracks.Count(track =>
                            selectedPids.Contains(track.ReferencePid))
                    })
                    .Where(item => item.SelectedTrackCount > 0)
                    .OrderByDescending(item => item.SelectedTrackCount)
                    .ThenBy(item => sourceRank.GetValueOrDefault(item.Candidate.SourcePath).Errors)
                    .ThenBy(item => sourceRank.GetValueOrDefault(item.Candidate.SourcePath).Order)
                    .Select(item => item.Candidate)
                    .FirstOrDefault();
                if (candidate is null)
                    continue;

                var insertion = new TsLargeGapInsertion
                {
                    SourcePath = candidate.SourcePath,
                    SourceStartOffset = candidate.SourceStartOffset,
                    SourceEndOffset = candidate.SourceEndOffset,
                    Duration90k = gap.MissingDuration90k
                };
                foreach (var candidateTrack in candidate.Tracks.Where(item =>
                             selectedPids.Contains(item.ReferencePid)))
                {
                    var boundary = gap.Tracks.First(item =>
                        item.ReferencePid == candidateTrack.ReferencePid);
                    var referenceStartOffset = candidateTrack.ReferenceStartOffset >= 0
                        ? Math.Min(gap.ReferenceInsertOffset, candidateTrack.ReferenceStartOffset)
                        : gap.ReferenceInsertOffset;
                    if (!IsRetained(candidateTrack.ReferencePid, referenceStartOffset, boundary.ReferenceAfterOffset))
                        continue;
                    if (largeGapCoveredRanges.Any(range => range.Pid == candidateTrack.ReferencePid &&
                            referenceStartOffset < range.EndOffset && boundary.ReferenceAfterOffset > range.StartOffset))
                    {
                        continue;
                    }
                    var (referenceEndOffset, referenceEndContinuityCounter) = candidateTrack.EndsAtReferenceLoss
                        ? (boundary.ReferenceLossOffset, boundary.ReferenceLossContinuityCounter)
                        : (boundary.ReferenceAfterOffset, boundary.ReferenceAfterContinuityCounter);
                    if (candidateTrack.ReplacedEdges is { } replacedEdges)
                    {
                        if (candidateTrack.EndsAfterReplacedEdges)
                        {
                            referenceEndOffset = replacedEdges.PacketOffsets[^1] + PacketSize;
                            referenceEndContinuityCounter += AnchorLength;
                        }
                        plan.DiscardPacketOffsets.UnionWith(replacedEdges.PacketOffsets
                            .Concat(replacedEdges.AdaptationOffsets)
                            .Where(offset => offset < referenceEndOffset));
                    }
                    var startContinuityCounter =
                        (referenceEndContinuityCounter -
                         (candidateTrack.SourcePayloadPacketCount & 0x0F) + 16) & 0x0F;
                    var referenceTimelineCorrection = repairTimelineOnOutput
                        ? GetTimelineCorrection90k(
                            analysis.ReferenceSource, candidateTrack.ReferencePid,
                            referenceStartOffset)
                        : 0;
                    insertion.Tracks.Add(new TsLargeGapTrackInsertion
                    {
                        SourcePid = candidateTrack.SourcePid,
                        TargetPid = candidateTrack.ReferencePid,
                        StartContinuityCounter = startContinuityCounter,
                        SourcePacketCount = candidateTrack.SourcePacketCount,
                        SourcePayloadPacketCount = candidateTrack.SourcePayloadPacketCount,
                        TimestampOffset90k = candidateTrack.TimestampOffset90k +
                                             referenceTimelineCorrection,
                        // PCR 先映射回参考源原始时钟，写出时再按实际包位置统一校正；
                        // PTS 已直接落到修复后时钟，不能重复应用同一偏移。
                        PcrTimestampOffset90k = candidateTrack.TimestampOffset90k,
                        SourceStartOffset = candidateTrack.SourceStartOffset,
                        SourceEndOffset = candidateTrack.SourceEndOffset,
                        ReferenceDiscardStartOffset = referenceStartOffset,
                        ReferenceDiscardEndOffset = referenceEndOffset
                    });
                    largeGapCoveredBoundaries.Add((
                        candidateTrack.ReferencePid, boundary.ReferenceAfterOffset));
                    largeGapCoveredRanges.Add((
                        candidateTrack.ReferencePid, referenceStartOffset,
                        boundary.ReferenceAfterOffset));
                    plan.RepairedPacketCount += candidateTrack.SourcePacketCount;
                }
                if (insertion.Tracks.Count == 0)
                    continue;
                if (!plan.LargeGapInsertions.TryGetValue(
                        gap.ReferenceInsertOffset, out var insertions))
                {
                    insertions = [];
                    plan.LargeGapInsertions[gap.ReferenceInsertOffset] = insertions;
                }
                insertions.Add(insertion);
                plan.RepairedLargeGapCount++;
                plan.RepairedLargeGapDuration90k += gap.MissingDuration90k;
            }
        }

        foreach (var track in analysis.Tracks)
        {
            if (!selectedPids.Contains(track.ReferencePid))
                continue;
            var selectedInsertionOffsets = new List<long>();
            var denseDamageCoveredRanges = track.PesRegions
                .Where(item => item.Reason == TsRepairPesRegionReason.DenseTransportDamage &&
                               item.Candidates.Count > 0 &&
                               IsRetained(track.ReferencePid, item.ReferenceStartOffset, item.ReferenceEndOffset))
                .Select(item => (item.ReferenceStartOffset, item.ReferenceEndOffset))
                .ToArray();
            foreach (var gap in track.Gaps)
            {
                if (!IsRetained(track.ReferencePid, gap.ReferenceInsertOffset, gap.ReferenceInsertOffset + PacketSize))
                    continue;
                if (largeGapCoveredBoundaries.Contains((
                        track.ReferencePid, gap.ReferenceInsertOffset)))
                {
                    continue;
                }
                if (largeGapCoveredRanges.Any(range =>
                        range.Pid == track.ReferencePid &&
                        gap.ReferenceInsertOffset >= range.StartOffset &&
                        gap.ReferenceInsertOffset < range.EndOffset))
                {
                    continue;
                }
                if (denseDamageCoveredRanges.Any(range =>
                        gap.ReferenceInsertOffset >= range.ReferenceStartOffset &&
                        gap.ReferenceInsertOffset < range.ReferenceEndOffset))
                {
                    continue;
                }
                if (gap.Candidates.Count == 0)
                    continue;
                // 两侧的包都对得上时只补缺口；否则优先连同两侧的包一起替换，按 ES 补入会把其中的坏包留下。
                var candidate = gap.Candidates
                    .OrderBy(item => item.ElementaryPayload is not null ? 2 : item.ReplacedEdgeOffsets.Length > 0 ? 1 : 0)
                    .ThenBy(item => sourceRank.GetValueOrDefault(item.SourcePath).Errors)
                    .ThenBy(item => sourceRank.GetValueOrDefault(item.SourcePath).Order)
                    .First();
                if (candidate.ReplacedEdgeOffsets.Length > 0 && !IsRetained(track.ReferencePid,
                        candidate.ReplacedEdgeOffsets.Min(), candidate.ReplacedEdgeOffsets.Max() + PacketSize))
                {
                    continue;
                }
                var timestampOffset90k = track.Matches.FirstOrDefault(item =>
                    item.SourcePid == candidate.SourcePid &&
                    string.Equals(item.SourcePath, candidate.SourcePath, StringComparison.Ordinal))
                    ?.TimestampOffset90k ?? 0;
                if (candidate.SourcePacketOffsets.Length > 0 || candidate.SourcePacketRange is not null)
                {
                    var sourcePacketRange = candidate.SourcePacketRange;
                    if (sourcePacketRange is not null && candidate.SourcePacketOffsets.Length > 0)
                    {
                        var source = analysis.Sources.First(item => PathsEqual(item.FilePath, candidate.SourcePath));
                        if (HasTimelineChangesInRange(source, candidate.SourcePid, sourcePacketRange))
                            sourcePacketRange = null;
                    }
                    // 普通逐包候选仍按实际首个补包换算；区间可能从更早的独立适配字段包开始。
                    var sourceStartOffset = candidate.SourcePacketOffsets.Length > 0
                        ? candidate.SourcePacketOffsets[0] : sourcePacketRange!.StartOffset;
                    var originalTimelineOffset90k = ConvertNormalizedOffsetToSourceTimeline(
                        analysis, timestampOffset90k,
                        candidate.SourcePath, candidate.SourcePid, sourceStartOffset,
                        analysis.ReferenceSource.FilePath, track.ReferencePid, gap.ReferenceInsertOffset,
                        repairTimelineOnOutput: false);
                    timestampOffset90k = ConvertNormalizedOffsetToSourceTimeline(
                        analysis, timestampOffset90k,
                        candidate.SourcePath, candidate.SourcePid, sourceStartOffset,
                        analysis.ReferenceSource.FilePath, track.ReferencePid, gap.ReferenceInsertOffset,
                        repairTimelineOnOutput);
                    var insertion = new TsPacketInsertion
                    {
                        SourcePath = candidate.SourcePath,
                        SourcePid = candidate.SourcePid,
                        TargetPid = track.ReferencePid,
                        StartContinuityCounter =
                            (gap.ExpectedContinuityCounter - candidate.ReplacedPrecedingPacketCount) & 0x0F,
                        SourcePacketOffsets = candidate.SourcePacketOffsets,
                        SourcePacketRange = sourcePacketRange,
                        ReferencePacketRangeStartOffset = candidate.ReplacedEdgeOffsets.Length > 0
                            ? candidate.ReplacedEdgeOffsets.Min()
                            : gap.PacketRangeStartOffset,
                        ElementaryPayload = candidate.ElementaryPayload,
                        PesBoundaries = candidate.PesBoundaries,
                        SynthesizedPacketCount = candidate.SynthesizedPacketCount,
                        TimestampOffset90k = timestampOffset90k,
                        PcrTimestampOffset90k = originalTimelineOffset90k
                    };
                    AddInsertion(plan, gap.ReferenceInsertOffset, insertion);
                }
                else
                {
                    AddInsertion(plan, gap.ReferenceInsertOffset, new TsPacketInsertion
                    {
                        SourcePath = candidate.SourcePath,
                        SourcePid = candidate.SourcePid,
                        TargetPid = track.ReferencePid,
                        StartContinuityCounter = gap.ExpectedContinuityCounter,
                        SourcePacketOffsets = candidate.SourcePacketOffsets,
                        SourcePacketRange = candidate.SourcePacketRange,
                        ReferencePacketRangeStartOffset = gap.PacketRangeStartOffset,
                        ElementaryPayload = candidate.ElementaryPayload,
                        PesBoundaries = candidate.PesBoundaries,
                        SynthesizedPacketCount = candidate.SynthesizedPacketCount,
                        TimestampOffset90k = timestampOffset90k,
                        PcrTimestampOffset90k = timestampOffset90k
                    });
                }
                selectedInsertionOffsets.Add(gap.ReferenceInsertOffset);
                selectedInsertionOffsets.AddRange(candidate.ReplacedEdgeOffsets);
                plan.DiscardPacketOffsets.UnionWith(gap.ReferenceDiscardOffsets);
                plan.DiscardPacketOffsets.UnionWith(candidate.ReplacedEdgeOffsets);
                plan.RepairedGapCount++;
                plan.RepairedPacketCount += candidate.SynthesizedPacketCount > 0
                    ? candidate.SynthesizedPacketCount
                    : candidate.SourcePacketOffsets.Length;
            }
            foreach (var region in track.PesRegions)
            {
                if (largeGapCoveredRanges.Any(range =>
                        range.Pid == track.ReferencePid &&
                        region.ReferenceStartOffset < range.EndOffset &&
                        region.ReferenceEndOffset > range.StartOffset))
                {
                    continue;
                }
                if (region.Candidates.Count == 0)
                    continue;
                var candidate = region.Candidates
                    .OrderByDescending(item => item.FingerprintMatches)
                    .ThenBy(item => sourceRank.GetValueOrDefault(item.SourcePath).Errors)
                    .ThenBy(item => sourceRank.GetValueOrDefault(item.SourcePath).Order)
                    .First();
                var referenceStartOffset = candidate.ReferenceStartOffset ?? region.ReferenceStartOffset;
                var referenceEndOffset = candidate.ReferenceEndOffset ?? region.ReferenceEndOffset;
                if (!IsRetained(track.ReferencePid, referenceStartOffset, referenceEndOffset))
                    continue;
                // 连续性缺口会同时让所在 PES 呈现长度不符。若该缺口已能按包或 ES 精确补齐，
                // 不再整段替换同一范围，避免补包与区域替换重复写入同一份媒体内容。
                if (region.Reason != TsRepairPesRegionReason.DenseTransportDamage &&
                    selectedInsertionOffsets.Any(offset =>
                        offset >= referenceStartOffset && offset < referenceEndOffset))
                {
                    continue;
                }
                plan.Replacements.Add(new TsPacketReplacement
                {
                    SourcePath = candidate.SourcePath,
                    SourcePid = candidate.SourcePid,
                    TargetPid = track.ReferencePid,
                    ReferenceStartOffset = referenceStartOffset,
                    ReferenceEndOffset = referenceEndOffset,
                    StartContinuityCounter = candidate.ReferenceStartContinuityCounter ??
                                             region.ReferenceStartContinuityCounter,
                    ReferencePacketCount = candidate.ReferencePacketCount ?? region.ReferencePacketCount,
                    SourceStartOffset = candidate.SourceStartOffset,
                    SourceEndOffset = candidate.SourceEndOffset,
                    PacketCount = candidate.PacketCount,
                    TimestampOffset90k = ConvertNormalizedOffsetToSourceTimeline(
                        analysis, candidate.TimestampOffset90k,
                        candidate.SourcePath, candidate.SourcePid, candidate.SourceStartOffset,
                        analysis.ReferenceSource.FilePath, track.ReferencePid, referenceStartOffset,
                        repairTimelineOnOutput),
                    PcrTimestampOffset90k = ConvertNormalizedOffsetToSourceTimeline(
                        analysis, candidate.TimestampOffset90k,
                        candidate.SourcePath, candidate.SourcePid, candidate.SourceStartOffset,
                        analysis.ReferenceSource.FilePath, track.ReferencePid, referenceStartOffset,
                        repairTimelineOnOutput: false),
                    // 同一次密集事故中的音视频轨必须按辅助源原始包序联合写出；若仍按
                    // 各 PID 的参考包位独立摊开，会改变跨 PID 交织并触发音视频漂移。
                    PreserveSourceInterleaving = region.Reason ==
                        TsRepairPesRegionReason.DenseTransportDamage,
                    ElementaryPayloadOnly = region.Reason ==
                        TsRepairPesRegionReason.CorrelatedVideoElementaryMismatch &&
                        candidate.ElementaryLength == GetReferenceElementaryLength(region, candidate),
                    ElementaryLength = candidate.ElementaryLength
                });
                plan.RepairedPesRegionCount++;
                plan.RepairedPacketCount += candidate.PacketCount;
            }
        }
        TsStreamFilterService.BuildAnchoredPacketInsertions(
            analysis.ReferenceSource.Catalog, plan.Insertions, out var grouped);
        foreach (var insertion in plan.Insertions.Values.SelectMany(items => items))
        {
            if (grouped.Contains(insertion))
                plan.RepairedPacketCount += insertion.SourcePacketRange!.PacketCount - insertion.SourcePacketOffsets.Length;
            else
                insertion.SourcePacketRange = null;
        }
        if (extendCoverage)
            AddCoverageToOutputPlan(plan);
        return plan;
    }

    private static void AddInsertion(
        TsRepairOutputPlan plan,
        long referenceOffset,
        TsPacketInsertion insertion)
    {
        if (!plan.Insertions.TryGetValue(referenceOffset, out var insertions))
        {
            insertions = [];
            plan.Insertions[referenceOffset] = insertions;
        }
        insertions.Add(insertion);
    }

    private static long ConvertNormalizedOffsetToSourceTimeline(
        TsMultiSourceAnalysisResult analysis,
        long normalizedOffset90k,
        string donorPath,
        int donorPid,
        long donorFileOffset,
        string referencePath,
        int referencePid,
        long referenceFileOffset,
        bool repairTimelineOnOutput)
    {
        var donor = analysis.Sources.First(item => PathsEqual(item.FilePath, donorPath));
        var reference = analysis.Sources.First(item => PathsEqual(item.FilePath, referencePath));
        var donorCorrection = GetTimelineCorrection90k(donor, donorPid, donorFileOffset);
        var referenceCorrection = GetTimelineCorrection90k(reference, referencePid, referenceFileOffset);
        // 匹配阶段比较的是归一化 PTS。保留原时间轴时还原参考端校正量；输出同时
        // 修复时间轴时则保留归一化结果，使辅助包直接落到修复后的参考时钟。
        return normalizedOffset90k + donorCorrection -
               (repairTimelineOnOutput ? 0 : referenceCorrection);
    }

    private static bool HasTimelineChangesInRange(
        TsRepairSourceAnalysis source, int streamPid, TsRepairPacketRange range)
    {
        if (source.TimelineAnalysis is not { Segments.Count: > 0 } analysis)
            return false;
        var pcrPid = FindPcrPid(source.Catalog, streamPid);
        var firstPacket = (range.StartOffset - source.Catalog.SyncOffset) / PacketSize;
        var endPacket = (range.EndOffset - source.Catalog.SyncOffset) / PacketSize;
        return analysis.Segments.Any(segment => segment.PcrPid == pcrPid &&
            segment.StartPacket < endPacket && segment.EndPacketExclusive > firstPacket);
    }

    private static long GetTimelineCorrection90k(
        TsRepairSourceAnalysis source,
        int streamPid,
        long fileOffset)
    {
        if (source.TimelineAnalysis is not { } timelineAnalysis)
            return 0;
        var pcrPid = FindPcrPid(source.Catalog, streamPid);
        if (pcrPid < 0)
            return 0;
        var packetIndex = Math.Max(0, (fileOffset - source.Catalog.SyncOffset) / PacketSize);
        return TsTimelineRepairService.GetVirtualTimestampCorrection90k(
            timelineAnalysis, pcrPid, packetIndex);
    }

    /// <summary>分析读取的全部输入（参考源与辅助源）的完整路径，供宿主在写出前核对目标。</summary>
    public static IReadOnlyList<string> GetInputPaths(TsMultiSourceAnalysisResult analysis) =>
        analysis.Sources.Select(source => source.FilePath).ToArray();

    /// <summary>目标与任一输入相同时抛出 <see cref="TsRepairErrorCode.OutputIsSource"/>；宿主须在创建输出之前调用。</summary>
    public static void ValidateOutputPath(TsMultiSourceAnalysisResult analysis, string outputPath)
    {
        var normalizedOutputPath = Path.GetFullPath(outputPath);
        if (analysis.Sources.Any(source => PathsEqual(source.FilePath, normalizedOutputPath)))
            throw new TsRepairException(TsRepairErrorCode.OutputIsSource);
    }

    /// <summary>
    /// 按计划写出并在写出过程中复检。输出由 <paramref name="openOutput"/> 在输入检查通过后才打开，写完即关闭；
    /// 本方法不创建、改名或删除任何文件：复检没有改善时抛出 <see cref="TsRepairErrorCode.NoImprovement"/>，
    /// 失败或取消后由宿主清理它创建的文件。<paramref name="outputPath"/> 只用于核对目标不是输入。
    /// </summary>
    public async Task<TsRepairOutputResult> OutputAsync(
        TsRepairOutputPlan plan,
        string outputPath,
        Func<Stream> openOutput,
        IProgress<TsFilterProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ValidateOutputPath(plan.Analysis, outputPath);
        ValidateCoverageSources(plan);

        var filter = new TsStreamFilterService();
        var filterPlan = filter.BuildPlan(
            plan.Analysis.ReferenceSource.Catalog,
            plan.SelectedPids,
            plan.IncludeServiceInformation);
        var validationPids = filterPlan.EffectivePids
            .Where(pid => pid != 0x1FFF)
            .ToHashSet();
        var outputValidator = new TsRepairOutputValidator(validationPids);
        var replacedTimelineRanges = BuildReplacedTimelineRanges(plan);
        var timelineRewriter = plan.RepairTimelineOnOutput &&
                               plan.Analysis.ReferenceSource.TimelineAnalysis is
                                   { RepairableIssueCount: > 0 } timelineAnalysis
            ? new TsTimelineRepairService.OutputPacketRewriter(
                timelineAnalysis, replacedTimelineRanges)
            : null;
        var filterResult = await filter.FilterWithInsertionsAsync(
            plan.Analysis.ReferenceSource.FilePath,
            outputPath,
            openOutput,
            plan.Analysis.ReferenceSource.Catalog,
            filterPlan,
            plan.Insertions,
            plan.LargeGapInsertions,
            plan.Replacements,
            plan.DiscardPacketOffsets,
            outputValidator,
            timelineRewriter,
            plan.Coverage is { AddedDuration90k: > 0 }
                ? plan.Coverage.Spans.Single(span => span.IsReference).Ranges : null,
            progress,
            cancellationToken).ConfigureAwait(false);
        // 输出缓冲在写盘时已经同步经过轻量结构复检，不需要重新打开并顺序读取完整文件。
        // 允许保留无法从辅助源找到候选的少量异常，但错误总数必须确有下降。
        cancellationToken.ThrowIfCancellationRequested();
        var verificationErrors = outputValidator.TotalErrors;
        // 输出包含的 PSI/SI 也必须参与同一遍复检，否则媒体轨修好后仍可能遗留表 PID 的 CC 错误。
        var referenceErrors = plan.Analysis.Tracks
            .Where(track => plan.SelectedPids.Contains(track.ReferencePid))
            .Sum(track => track.ContinuityErrorCount + track.TransportErrorCount + track.PesSizeErrorCount);
        if (plan.IncludeServiceInformation)
            referenceErrors += plan.Analysis.ReferenceSource.ServiceInformationContinuityErrors;
        var hasMediaRepairs = plan.RepairedGapCount > 0 || plan.RepairedPesRegionCount > 0 ||
                              plan.RepairedLargeGapCount > 0;
        var mediaImproved = hasMediaRepairs && (referenceErrors == 0
            ? verificationErrors == 0
            : verificationErrors < referenceErrors);
        var timelineImproved = timelineRewriter is
        {
            RepairedIssueCount: > 0,
            RewrittenPcrCount: > 0,
            RemainingPcrErrorCount: 0
        };
        var coverageImproved = plan.Coverage is { AddedDuration90k: > 0 } &&
                               verificationErrors <= referenceErrors;
        ValidateCoverageSources(plan);
        if (!mediaImproved && !timelineImproved && !coverageImproved)
        {
            throw new TsRepairException(
                TsRepairErrorCode.NoImprovement, referenceErrors, verificationErrors);
        }
        return new TsRepairOutputResult
        {
            FilterResult = filterResult,
            RepairedGapCount = plan.RepairedGapCount,
            RepairedPacketCount = plan.RepairedPacketCount,
            RepairedPesRegionCount = plan.RepairedPesRegionCount,
            RepairedLargeGapCount = plan.RepairedLargeGapCount,
            RepairedLargeGapDuration90k = plan.RepairedLargeGapDuration90k,
            ReferenceErrorCount = referenceErrors,
            RemainingErrorCount = verificationErrors + outputValidator.RepeatedJoinCount,
            RepairedTimelineIssueCount = timelineRewriter?.RepairedIssueCount ?? 0,
            RewrittenPcrCount = timelineRewriter?.RewrittenPcrCount ?? 0,
            RewrittenTimestampCount = timelineRewriter?.RewrittenTimestampCount ?? 0,
            RemainingTimelineErrorCount = timelineRewriter?.RemainingPcrErrorCount ?? 0,
            RemainingTimelineWarningCount = timelineRewriter?.RemainingPcrWarningCount ?? 0,
            Plan = plan
        };
    }

    internal static (int Pid, long StartOffset, long EndOffset)[]
        BuildReplacedTimelineRanges(TsRepairOutputPlan plan)
    {
        return plan.LargeGapInsertions
            .SelectMany(pair => pair.Value.SelectMany(item => item.Tracks.Select(track => (
                Pid: track.TargetPid,
                // 缺口后的独立时钟包可能排在补入位置之前，它与前一时钟的跨度同样来自缺失的内容。
                StartOffset: Math.Min(pair.Key, track.ReferenceDiscardStartOffset),
                EndOffset: track.ReferenceDiscardEndOffset))))
            // ES 级替换保留参考包的 PCR，不能把该区间声明为已由辅助源覆盖；
            // 否则时间轴修复会错误跳过仍然存在的 PCR 异常锚点。
            .Concat(plan.Replacements
                .Where(item => !item.ElementaryPayloadOnly)
                .Select(item => (
                    Pid: item.TargetPid,
                    StartOffset: item.ReferenceStartOffset,
                    EndOffset: item.ReferenceEndOffset)))
            .ToArray();
    }

    private static Dictionary<int, ReferenceTrackState> BuildReferenceTracks(
        TsRepairSourceAnalysis source,
        ICollection<TsRepairTrackAnalysis> output)
    {
        var result = new Dictionary<int, ReferenceTrackState>();
        var catalog = source.Catalog;
        foreach (var program in catalog.Programs.Values.OrderBy(item => item.ProgramNumber))
        {
            foreach (var stream in program.Streams.OrderBy(item => item.Key))
            {
                var track = CreateTrackAnalysis(source, program, stream.Key, stream.Value);
                output.Add(track);
                result[track.ReferencePid] = new ReferenceTrackState(
                    track, program.PcrPid, CreateTimelineNormalizer(source, program.PcrPid));
            }
        }
        return result;
    }

    private static TsRepairTrackAnalysis CreateTrackAnalysis(
        TsRepairSourceAnalysis source, TsCheckProgramSummary program, int pid, byte streamType)
    {
        source.Catalog.Pids.TryGetValue(pid, out var summary);
        return new TsRepairTrackAnalysis
        {
            ReferencePid = pid,
            ProgramNumber = program.ProgramNumber,
            StreamType = streamType,
            MpegAudioLayer = summary?.MpegAudioLayer,
            SupplementaryStreamType = summary?.SupplementaryStreamType,
            Language = summary?.Language
        };
    }

    private static void ApplyReferenceTimelineNormalization(
        TsRepairSourceAnalysis reference,
        IEnumerable<ReferenceTrackState> states,
        List<TsBroadcastTimeAnchor> broadcastTimes)
    {
        if (reference.TimelineAnalysis is not { Issues.Count: > 0 } analysis)
            return;

        var stateList = states.ToArray();
        foreach (var state in stateList)
            state.ApplyTimelineNormalization(analysis, reference.Catalog.SyncOffset);

        // 广播时间锚点在参考源主扫描时记录的是原始节目 PTS；按各节目 PCR PID
        // 回写到同一虚拟时间轴，修复地图的绝对时间换算才不会在异常边界跳变。
        var pcrPids = reference.Catalog.Programs.Values.ToDictionary(
            item => item.ProgramNumber, item => item.PcrPid);
        for (var index = 0; index < broadcastTimes.Count; index++)
        {
            var anchor = broadcastTimes[index];
            if (!pcrPids.TryGetValue(anchor.ProgramNumber, out var pcrPid) || pcrPid < 0)
                continue;
            var correction = TsTimelineRepairService.GetVirtualTimestampCorrection90k(
                analysis, pcrPid, anchor.PacketIndex);
            if (correction != 0)
                broadcastTimes[index] = anchor with { Clock90k = anchor.Clock90k + correction };
        }
    }

    private static List<TrackMapping> BuildTrackMappings(
        TsRepairSourceAnalysis donor,
        IReadOnlyDictionary<int, ReferenceTrackState> referenceStates)
    {
        var result = new List<TrackMapping>();
        foreach (var referenceState in referenceStates.Values.OrderBy(item => item.Track.ReferencePid))
        {
            var track = referenceState.Track;
            var candidates = donor.Catalog.Pids.Values
                .Where(item => item.ProgramNumber is not null && item.StreamType == track.StreamType &&
                               item.SupplementaryStreamType == track.SupplementaryStreamType &&
                               LanguagesCompatible(track.Language, item.Language))
                .OrderByDescending(item => item.ProgramNumber == track.ProgramNumber)
                .ThenByDescending(item => item.Pid == track.ReferencePid)
                .ThenBy(item => item.Pid)
                .ToArray();
            if (candidates.Length == 0)
                continue;

            // 同一节目、同一 PID 是复用器跨录制通常不会改变的稳定标识。
            // 当它唯一存在时直接建立一对一映射，避免两路同编码音轨被迫做无意义的
            // 全量 ES 歧义扫描；PID 发生变化时仍保留下面的指纹匹配回退路径。
            var directPidCandidates = candidates.Where(item =>
                item.Pid == track.ReferencePid && item.ProgramNumber == track.ProgramNumber).ToArray();
            if (directPidCandidates.Length == 1)
                candidates = directPidCandidates;

            // 语言描述缺失时，同类型多音轨仅凭排列顺序无法可靠一一对应。这里保留全部合理候选，
            // 后续以负载指纹确认；只有双向唯一的元数据候选才允许单独作为“元数据匹配”展示。
            foreach (var candidate in candidates)
            {
                var match = new TsRepairTrackMatch
                {
                    SourcePath = donor.FilePath,
                    SourcePid = candidate.Pid,
                    Confidence = TsRepairMatchConfidence.Metadata
                };
                track.Matches.Add(match);
                result.Add(new TrackMapping(
                    referenceState, candidate.Pid, match,
                    CreateTimelineNormalizer(donor, FindPcrPid(donor.Catalog, candidate.Pid))));
            }
        }

        foreach (var group in result.GroupBy(item => item.ReferenceState.Track.ReferencePid))
        {
            var referenceCandidateCount = group.Count();
            foreach (var mapping in group)
            {
                var donorCandidateCount = result.Count(item => item.SourcePid == mapping.SourcePid);
                mapping.MetadataIsAmbiguous = referenceCandidateCount != 1 || donorCandidateCount != 1;
            }
        }
        return result;
    }

    private static bool LanguagesCompatible(string? left, string? right) =>
        string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right) ||
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static int FindPcrPid(TsCheckResult catalog, int streamPid)
    {
        foreach (var program in catalog.Programs.Values)
        {
            if (program.Streams.ContainsKey(streamPid))
                return program.PcrPid;
        }
        return -1;
    }

    private static TimelineTimestampNormalizer? CreateTimelineNormalizer(
        TsRepairSourceAnalysis source,
        int pcrPid) =>
        source.TimelineAnalysis is { Issues.Count: > 0 } analysis && pcrPid >= 0
            ? new TimelineTimestampNormalizer(analysis, pcrPid, source.Catalog.SyncOffset)
            : null;

    private static TsRepairElementaryKind GetElementaryKind(TsRepairTrackAnalysis track)
    {
        var kind = track.StreamType switch
        {
            TsStreamTypes.Mpeg1Audio or TsStreamTypes.Mpeg2Audio => TsRepairElementaryKind.MpegAudio,
            TsStreamTypes.Aac => TsRepairElementaryKind.AacAdts,
            TsStreamTypes.AacLatm => TsRepairElementaryKind.AacLatm,
            TsStreamTypes.Av3a => TsRepairElementaryKind.Av3a,
            TsStreamTypes.Mpeg1Video or TsStreamTypes.Mpeg2Video => TsRepairElementaryKind.MpegVideo,
            TsStreamTypes.Cavs => TsRepairElementaryKind.Cavs,
            TsStreamTypes.Avs2 => TsRepairElementaryKind.Avs2,
            TsStreamTypes.Avs3 => TsRepairElementaryKind.Avs3,
            TsStreamTypes.H264 => TsRepairElementaryKind.H264,
            TsStreamTypes.Hevc => TsRepairElementaryKind.H265,
            _ => TsRepairElementaryKind.None
        };
        return kind != TsRepairElementaryKind.None
            ? kind
            : TsStreamTypes.IsAudio(track.StreamType, track.SupplementaryStreamType)
                ? TsRepairElementaryKind.Audio
                : TsRepairElementaryKind.None;
    }

    private static bool IsAudioElementaryKind(TsRepairElementaryKind kind) => kind is
        TsRepairElementaryKind.Audio or TsRepairElementaryKind.MpegAudio or
        TsRepairElementaryKind.AacAdts or TsRepairElementaryKind.AacLatm or TsRepairElementaryKind.Av3a;

    private static bool IsFramedAudioElementaryKind(TsRepairElementaryKind kind) => kind is
        TsRepairElementaryKind.MpegAudio or TsRepairElementaryKind.AacAdts or
        TsRepairElementaryKind.AacLatm or TsRepairElementaryKind.Av3a;

    private static AudioFrameTracker? CreateAudioFrameTracker(TsRepairTrackAnalysis track)
    {
        var kind = GetElementaryKind(track);
        return IsFramedAudioElementaryKind(kind) ? new AudioFrameTracker(kind) : null;
    }

    private static void CreateLargeGaps(
        IEnumerable<ReferenceTrackState> states,
        ICollection<TsRepairLargeGap> output)
    {
        foreach (var program in states.GroupBy(item => item.Track.ProgramNumber))
        {
            var programStates = program.ToArray();
            foreach (var anchorState in programStates.Where(item =>
                         TsStreamTypes.IsVideo(item.Track.StreamType)))
            {
                foreach (var boundary in anchorState.LargeGapBoundaries)
                {
                    if (output.Any(item => item.ProgramNumber == anchorState.Track.ProgramNumber &&
                                           Math.Abs(item.ReferenceAfterPts90k -
                                               boundary.ReferenceAfterPts90k) <=
                                           LargeGapTrackCorrelationTolerance90k))
                    {
                        continue;
                    }

                    if (boundary.BeforeAnchor.Length != LargeGapAnchorCount ||
                        boundary.AfterAnchor.Count != LargeGapAnchorCount)
                    {
                        continue;
                    }

                    var previousGapEndOffset = FindPreviousGapEnd(anchorState, boundary, output);
                    var correlatedBoundaries = programStates
                        .SelectMany(state => state.LargeGapBoundaries.Select(item =>
                            (State: state, Boundary: item)))
                        .Where(item =>
                            Math.Abs(item.Boundary.ReferenceAfterPts90k -
                                boundary.ReferenceAfterPts90k) <=
                            LargeGapTrackCorrelationTolerance90k &&
                            Math.Abs(item.Boundary.ReferenceMissingStartPts90k -
                                boundary.ReferenceMissingStartPts90k) <=
                            LargeGapTrackCorrelationTolerance90k ||
                            // 音频在复用时可能比画面晚一秒以上，时间差得多但缺口在文件中重叠。
                            item.Boundary.ReferenceBeforeOffset < boundary.ReferenceAfterOffset &&
                            item.Boundary.ReferenceAfterOffset > boundary.ReferenceBeforeOffset)
                        .GroupBy(item => item.State.Track.ReferencePid)
                        .Select(group => group.OrderBy(item => Math.Abs(
                            item.Boundary.ReferenceAfterPts90k - boundary.ReferenceAfterPts90k)).First())
                        .ToArray();
                    if (correlatedBoundaries.Length == 0)
                        continue;

                    var originalMissingStartPts90k = boundary.ReferenceMissingStartPts90k;
                    // 丢包常落在 PES 中间：缺口前后各留下半个 PES，它们不计入前后完整 PES。
                    // 此时以两者之间唯一的缺包处为准，补回的内容才能与留下的半个 PES 逐包相接。
                    var lossGaps = correlatedBoundaries.ToDictionary(
                        item => item.State.Track.ReferencePid,
                        item => FindLossInsidePes(item.State.Track, item.Boundary));
                    var originalInsertOffset = correlatedBoundaries.Min(item =>
                        lossGaps[item.State.Track.ReferencePid]?.ReferenceInsertOffset ??
                        FindFirstLossOffset(item.State.Track, item.Boundary));
                    // 硬盘或网络写入故障常先产生一串 CC/TEI/PES 异常，随后才完全丢失
                    // 一段媒体数据。若这些异常紧邻大段 PTS 跳变，则将其视为同一故障簇；
                    // 匹配阶段仍需辅助源两端锚点通过，不能仅凭时间距离直接替换。
                    var incidentIssueCandidates = correlatedBoundaries
                        .SelectMany(item => item.State.Track.Gaps
                            // 前后完好 PES 之间的丢包就是这处缺口本身，不算之前的损坏。
                            .Where(gapItem => gapItem.ReferencePts90k != long.MinValue &&
                                              gapItem.ReferenceInsertOffset < item.Boundary.PrecedingPes.EndOffset)
                            .Select(gapItem => new LargeGapIncidentIssue(
                                gapItem.ReferencePts90k + Math.Max(0,
                                    item.Boundary.ReferenceMissingStartPts90k -
                                    item.Boundary.ReferenceBeforePts90k),
                                gapItem.ReferenceInsertOffset,
                                item.State.Track.ReferencePid)))
                        .Concat(programStates.SelectMany(state => state.Track.PesRegions
                            .Where(item => item.ReferenceFirstPts90k != long.MinValue)
                            .Select(item => new LargeGapIncidentIssue(
                                item.ReferenceFirstPts90k, item.ReferenceStartOffset,
                                state.Track.ReferencePid))))
                        .Where(item => item.FileOffset < originalInsertOffset &&
                                       item.FileOffset > previousGapEndOffset &&
                                       item.Pts90k < originalMissingStartPts90k &&
                                       originalMissingStartPts90k - item.Pts90k <=
                                       LargeGapIncidentHistoryWindow90k)
                        .ToArray();
                    // 单轨异常只按短距离连续簇合并；若同一节目至少两个 PID 在 1 秒内
                    // 同时异常，则视为强 I/O 故障信号，允许在 60 秒历史内整体回溯。
                    var precedingIssues = FindAdjacentLargeGapIncidentIssues(
                        incidentIssueCandidates, originalMissingStartPts90k);
                    var proposedRepairStartPts90k = precedingIssues.Length > 0
                        ? precedingIssues.Min(item => item.Pts90k)
                        : originalMissingStartPts90k;
                    var incidentTrackStartOffsets = correlatedBoundaries
                        .Select(item =>
                        {
                            var issueOffset = precedingIssues
                                .Where(issue => issue.Pid == item.State.Track.ReferencePid &&
                                                Math.Abs(issue.Pts90k - proposedRepairStartPts90k) <=
                                                LargeGapPesBoundaryTolerance90k)
                                .Select(issue => (long?)issue.FileOffset)
                                .Min();
                            if (issueOffset is not null)
                                return issueOffset;
                            return item.Boundary.IncidentHistory
                                .Where(pes => pes.StartOffset > previousGapEndOffset &&
                                              pes.Pts90k >= proposedRepairStartPts90k -
                                              LargeGapPesBoundaryTolerance90k &&
                                              pes.Pts90k <= proposedRepairStartPts90k +
                                              MinimumLargeGap90k)
                                .Select(pes => (long?)pes.StartOffset)
                                .FirstOrDefault();
                        })
                        .ToArray();
                    var includesPrecedingDamage = precedingIssues.Length > 0 &&
                                                  incidentTrackStartOffsets.All(item => item is not null);
                    var repairStartPts90k = includesPrecedingDamage
                        ? proposedRepairStartPts90k
                        : originalMissingStartPts90k;
                    var repairInsertOffset = includesPrecedingDamage
                        ? incidentTrackStartOffsets.Min(item => item!.Value)
                        : originalInsertOffset;
                    if (includesPrecedingDamage)
                    {
                        // 全局插入点按复用后的最早包位置决定，可能落在另一条音频 PES 中间。
                        // 若保留前半个参考 PES 再写入辅助源，输出会留下 PES 长度异常；因此
                        // 只扩展“最初插入点”切到的 PES，并合并同一复用边界附近的相邻
                        // PUSI；不能按新起点继续链式回溯，否则会沿音视频交错 PES 一路
                        // 扩到很久以前。
                        var incidentHistory = correlatedBoundaries
                            .SelectMany(item => item.Boundary.IncidentHistory)
                            .Where(pes => pes.Pts90k != long.MinValue && pes.StartOffset > previousGapEndOffset)
                            .ToArray();
                        var containingPeses = incidentHistory
                            .Where(pes => pes.StartOffset < repairInsertOffset &&
                                          pes.EndOffset > repairInsertOffset)
                            .ToArray();
                        if (containingPeses.Length > 0)
                        {
                            var expandedInsertOffset = containingPeses.Min(pes => pes.StartOffset);
                            var coalesceStartOffset = expandedInsertOffset -
                                                      LargeGapMultiplexBoundaryCoalesceBytes;
                            foreach (var pes in containingPeses.Concat(incidentHistory.Where(pes =>
                                             pes.StartOffset >= coalesceStartOffset &&
                                             pes.StartOffset < expandedInsertOffset)))
                            {
                                repairInsertOffset = Math.Min(repairInsertOffset, pes.StartOffset);
                                repairStartPts90k = Math.Min(repairStartPts90k, pes.Pts90k);
                            }
                        }
                    }

                    var gap = new TsRepairLargeGap
                    {
                        ProgramNumber = anchorState.Track.ProgramNumber,
                        AnchorReferencePid = anchorState.Track.ReferencePid,
                        ReferenceInsertOffset = repairInsertOffset,
                        ReferenceBeforePts90k = boundary.ReferenceBeforePts90k,
                        ReferenceOriginalMissingStartPts90k = originalMissingStartPts90k,
                        ReferenceMissingStartPts90k = repairStartPts90k,
                        ReferenceAfterPts90k = boundary.ReferenceAfterPts90k,
                        BeforeAnchor = boundary.BeforeAnchor,
                        AfterAnchor = boundary.AfterAnchor.ToArray()
                    };
                    foreach (var item in correlatedBoundaries)
                    {
                        var trackRepairStartPts90k = repairStartPts90k;
                        ReferencePesInfo? trackStartPes = null;
                        ulong[] trackStartPacketAnchor = [];
                        if (includesPrecedingDamage)
                        {
                            // 整体替换窗口可以从最早轨道的 PES 边界开始，但各 PID 写入
                            // 辅助源时应从本轨道自己的第一个 PES 起点开始；否则视频 B 帧
                            // 或音频交错会把更早的 donor PES 插入到较晚的参考 PES 之后。
                            trackStartPes = item.Boundary.IncidentHistory
                                .Where(pes => pes.Pts90k != long.MinValue &&
                                              pes.StartOffset >= repairInsertOffset &&
                                              pes.StartOffset <= item.Boundary.ReferenceAfterOffset)
                                .OrderBy(pes => pes.StartOffset)
                                .FirstOrDefault();
                            if (trackStartPes is not null)
                                trackRepairStartPts90k = trackStartPes.Pts90k;

                            // 故障簇从本轨道的缺包开始时，修复区间内第一个参考 PES 之前的内容在参考源中
                            // 已不存在；若仍以该 PES 的指纹定位辅助源起点，缺失的那几个 PES 会被跳过，
                            // 而同一位置的普通补包又因被大段缺口覆盖而不再写入。此时改用该缺口自身的
                            // 包锚点（缺包前最后几个包的负载指纹）定位，辅助源内容从与之相同的包之后开始。
                            var contentStartOffset = trackStartPes?.StartOffset ?? item.Boundary.ReferenceAfterOffset;
                            var leadingGap = item.State.Track.Gaps
                                .Where(value => value.ReferenceInsertOffset >= repairInsertOffset &&
                                                value.ReferenceInsertOffset <= contentStartOffset &&
                                                value.ReferenceInsertOffset < item.Boundary.ReferenceAfterOffset)
                                .OrderBy(value => value.ReferenceInsertOffset)
                                .FirstOrDefault();
                            if (leadingGap is { BeforeAnchor.Length: AnchorLength })
                            {
                                trackStartPacketAnchor = leadingGap.BeforeAnchor;
                                trackStartPes = null;
                                trackRepairStartPts90k = repairStartPts90k;
                            }
                        }
                        // 各轨道从同一位置补入。本轨道到这里还有完好内容时，起点要退到更早的 PES，
                        // 否则补入位置与起点之间的内容既被丢弃、又没有补回。
                        var precedingPes = !includesPrecedingDamage &&
                                           item.Boundary.PrecedingPes.EndOffset <= repairInsertOffset
                            ? item.Boundary.PrecedingPes
                            : item.Boundary.IncidentHistory.LastOrDefault(pes =>
                                pes.EndOffset <= repairInsertOffset && !pes.IsMismatch);
                        var lossGap = includesPrecedingDamage ? null : lossGaps[item.State.Track.ReferencePid];
                        var packetGap = lossGap ?? item.State.Track.Gaps.FirstOrDefault(value =>
                            value.ReferenceInsertOffset == item.Boundary.ReferenceAfterOffset);
                        if (packetGap is not null &&
                            !(IsUnambiguousAnchor(packetGap.BeforeAnchor) && IsUnambiguousAnchor(packetGap.AfterAnchor)))
                        {
                            packetGap.RequiresLargeGapRepair = true;
                        }
                        var usesPacketGap = !includesPrecedingDamage &&
                                            !(packetGap?.PrecedingPacketEndOffset > repairInsertOffset);
                        gap.Tracks.Add(new TsRepairLargeGapTrackBoundary
                        {
                            ReferencePid = item.State.Track.ReferencePid,
                            ReferenceMissingStartPts90k = trackRepairStartPts90k,
                            ReferenceAfterPts90k = item.Boundary.ReferenceAfterPts90k,
                            ReferenceAfterOffset = item.Boundary.ReferenceAfterOffset,
                            ReferenceAfterContinuityCounter =
                                item.Boundary.ReferenceAfterContinuityCounter,
                            ReferenceStartSignature = trackStartPes?.Signature,
                            ReferenceStartPts90k = trackStartPes?.Pts90k ?? long.MinValue,
                            StartPacketAnchor = trackStartPacketAnchor,
                            // 扩展区间必须按 PTS 找到统一的故障簇起点；原小缺口包锚点只对应
                            // 真正缺失部分，继续使用会把前面的损坏数据留在参考文件中。
                            BeforePacketAnchor = usesPacketGap ? packetGap?.BeforeAnchor ?? [] : [],
                            AfterPacketAnchor = usesPacketGap ? packetGap?.AfterAnchor ?? [] : [],
                            PacketAnchorPts90k = usesPacketGap
                                ? packetGap?.ReferenceOriginalPts90k ?? long.MinValue
                                : long.MinValue,
                            ReferenceLossOffset = lossGap?.ReferenceInsertOffset ?? -1,
                            ReferencePartialPesStartOffset = lossGap?.PreviousPesStartOffset ?? -1,
                            PrecedingPacketEndOffset = usesPacketGap
                                ? packetGap?.PrecedingPacketEndOffset ?? -1
                                : -1,
                            PrecedingPesPts90k = precedingPes?.Pts90k ?? long.MinValue,
                            PrecedingPesEndOffset = precedingPes?.EndOffset ?? -1,
                            ReferenceLossContinuityCounter = lossGap is null
                                ? 0
                                : (lossGap.ExpectedContinuityCounter + lossGap.MissingPacketModulo) & 0x0F,
                            Edges = usesPacketGap && packetGap?.Edges is { IsComplete: true } edges &&
                                    IsUnambiguousAnchor(edges.OuterBeforeAnchor)
                                ? edges
                                : null
                        });
                    }
                    output.Add(gap);
                }
            }
        }
    }

    /// <summary>
    /// 同一节目前一处大段缺口的结束位置；没有，或它的后锚点已受损、只能与本处一起替换时为 -1。
    /// 前一处能单独补回时，它的丢包不算本处之前的损坏，否则两处会把同一段内容各补一遍。
    /// </summary>
    private static long FindPreviousGapEnd(
        ReferenceTrackState anchorState, DetectedTrackLargeGap boundary, IEnumerable<TsRepairLargeGap> gaps)
    {
        var index = anchorState.LargeGapBoundaries.IndexOf(boundary);
        if (index <= 0)
            return -1;
        var previous = anchorState.LargeGapBoundaries[index - 1];
        var gap = gaps.LastOrDefault(item => item.AnchorReferencePid == anchorState.Track.ReferencePid &&
                                             item.ReferenceAfterPts90k == previous.ReferenceAfterPts90k);
        if (gap is null || previous.AfterAnchor.Count < LargeGapAnchorCount ||
            anchorState.Track.Gaps.Any(item => item.ReferenceInsertOffset > previous.ReferenceAfterOffset &&
                                               item.ReferenceInsertOffset <= previous.AfterAnchorEndOffset) ||
            anchorState.Track.PesRegions.Any(item => item.ReferenceEndOffset > previous.ReferenceAfterOffset &&
                                                     item.ReferenceStartOffset < previous.AfterAnchorEndOffset))
        {
            return -1;
        }
        return gap.Tracks.Max(track => track.ReferenceAfterOffset);
    }

    /// <summary>填充数据会连续出现完全相同的包，用它们定位会停在错误的位置。</summary>
    private static bool IsUnambiguousAnchor(ulong[] anchor) => anchor.Distinct().Count() > 1;

    private static bool IsUsable(TsRepairGapEdges edges) => edges.IsComplete &&
        IsUnambiguousAnchor(edges.OuterBeforeAnchor) && IsUnambiguousAnchor([.. edges.OuterAfterAnchor]);

    /// <summary>缺口前后两个完整 PES 之间、下一个 PES 起点之前唯一的缺包处；没有或不止一处时返回空。</summary>
    private static TsRepairGap? FindLossInsidePes(TsRepairTrackAnalysis track, DetectedTrackLargeGap boundary)
    {
        TsRepairGap? result = null;
        foreach (var gap in track.Gaps)
        {
            if (gap.ReferenceInsertOffset <= boundary.ReferenceBeforeOffset ||
                gap.ReferenceInsertOffset >= boundary.ReferenceAfterOffset)
            {
                continue;
            }
            if (result is not null || gap.ReferenceDiscardOffsets.Length > 0)
                return null;
            result = gap;
        }
        return result;
    }

    /// <summary>缺口前后两个完好 PES 之间的首个缺包处；没有记录时为下一个完好 PES 的起点。</summary>
    private static long FindFirstLossOffset(TsRepairTrackAnalysis track, DetectedTrackLargeGap boundary) =>
        track.Gaps.Where(gap => gap.ReferenceInsertOffset >= boundary.PrecedingPes.EndOffset)
            .Select(gap => gap.ReferenceInsertOffset)
            .Append(boundary.ReferenceAfterOffset)
            .Min();

    private static LargeGapIncidentIssue[] FindAdjacentLargeGapIncidentIssues(
        IEnumerable<LargeGapIncidentIssue> candidates,
        long missingStartPts90k)
    {
        var ordered = candidates.OrderBy(item => item.Pts90k)
            .ThenBy(item => item.FileOffset)
            .ToArray();
        if (ordered.Length == 0)
            return [];

        long? earliestPts90k = null;
        var frontierPts90k = missingStartPts90k;
        foreach (var issue in ordered
                     .Where(item => missingStartPts90k - item.Pts90k <=
                                    LargeGapIncidentWeakMaximumLookback90k)
                     .OrderByDescending(item => item.Pts90k)
                     .ThenByDescending(item => item.FileOffset))
        {
            if (frontierPts90k - issue.Pts90k > LargeGapIncidentMaximumHealthyInterval90k)
                break;
            earliestPts90k = issue.Pts90k;
            frontierPts90k = Math.Min(frontierPts90k, issue.Pts90k);
        }

        // 滑动窗口按不同 PID 计数，避免异常较密集时做 O(n^2) 两两比较。
        var pidCounts = new Dictionary<int, int>();
        var left = 0;
        for (var right = 0; right < ordered.Length; right++)
        {
            var rightIssue = ordered[right];
            pidCounts[rightIssue.Pid] = pidCounts.GetValueOrDefault(rightIssue.Pid) + 1;
            while (rightIssue.Pts90k - ordered[left].Pts90k >
                   LargeGapIncidentCorrelatedTrackWindow90k)
            {
                var leftPid = ordered[left++].Pid;
                if (--pidCounts[leftPid] == 0)
                    pidCounts.Remove(leftPid);
            }
            if (pidCounts.Count >= 2)
            {
                earliestPts90k = earliestPts90k is { } current
                    ? Math.Min(current, ordered[left].Pts90k)
                    : ordered[left].Pts90k;
            }
        }

        return earliestPts90k is { } startPts90k
            ? ordered.Where(item => item.Pts90k >= startPts90k).ToArray()
            : [];
    }

    private readonly record struct LargeGapIncidentIssue(long Pts90k, long FileOffset, int Pid);

    private static void CreateCorrelatedVideoRegions(IEnumerable<ReferenceTrackState> states)
    {
        foreach (var program in states.GroupBy(item => item.Track.ProgramNumber))
        {
            var issueWindows = program
                .Where(item => IsAudioElementaryKind(item.ElementaryKind))
                .SelectMany(item => item.Track.PesRegions)
                .Where(item => item.Reason == TsRepairPesRegionReason.PesSizeMismatch &&
                               item.ReferenceFirstPts90k != long.MinValue &&
                               item.ReferenceLastPts90k != long.MinValue)
                .Select(item => (Start: item.ReferenceFirstPts90k - CorrelatedVideoPadding90k,
                    End: item.ReferenceLastPts90k + CorrelatedVideoPadding90k))
                .OrderBy(item => item.Start)
                .ToArray();
            if (issueWindows.Length == 0)
                continue;

            var mergedWindows = new List<(long Start, long End)>();
            foreach (var window in issueWindows)
            {
                if (mergedWindows.Count == 0 || window.Start > mergedWindows[^1].End)
                {
                    mergedWindows.Add(window);
                    continue;
                }
                var previous = mergedWindows[^1];
                mergedWindows[^1] = (previous.Start, Math.Max(previous.End, window.End));
            }

            foreach (var video in program.Where(item => item.ElementaryKind is
                         TsRepairElementaryKind.H264 or TsRepairElementaryKind.H265))
            {
                foreach (var window in mergedWindows)
                    video.TryAddCorrelatedVideoRegion(window.Start, window.End);
            }
        }
    }

    private static void ValidateCorrelatedVideoCandidates(IEnumerable<TsRepairTrackAnalysis> tracks)
    {
        var values = tracks.ToArray();
        foreach (var track in values.Where(track => GetElementaryKind(track) is
                     TsRepairElementaryKind.H264 or TsRepairElementaryKind.H265))
        {
            foreach (var region in track.PesRegions.Where(region => region.Reason ==
                         TsRepairPesRegionReason.CorrelatedVideoElementaryMismatch))
            {
                region.Candidates.RemoveAll(candidate =>
                {
                    var match = track.Matches.FirstOrDefault(item =>
                        item.SourcePid == candidate.SourcePid &&
                        string.Equals(item.SourcePath, candidate.SourcePath, StringComparison.Ordinal));
                    return match?.TimestampOffset90k is not { } expectedOffset ||
                           Math.Abs(candidate.TimestampOffset90k - expectedOffset) > 180_000;
                });
            }
        }

        foreach (var track in values)
        {
            foreach (var region in track.PesRegions.Where(region =>
                         region.Reason == TsRepairPesRegionReason.DenseTransportDamage))
            {
                region.Candidates.RemoveAll(candidate =>
                {
                    var expectedOffset = track.Matches.FirstOrDefault(item =>
                        item.SourcePid == candidate.SourcePid &&
                        string.Equals(item.SourcePath, candidate.SourcePath, StringComparison.Ordinal))
                        ?.TimestampOffset90k;
                    // 短样本的音轨可能不足以形成全局时间偏移；此时区域候选自身仍已
                    // 通过四组前后 PES 指纹和首尾 PTS 校验，不能仅因全局偏移为空而删除。
                    return expectedOffset is { } expected &&
                           Math.Abs(candidate.TimestampOffset90k - expected) > 180_000;
                });
            }
        }

        foreach (var track in values)
            track.RepairablePesRegionCount = track.PesRegions.Count(region => region.Candidates.Count > 0);
    }

    private static async Task ScanReferenceAsync(
        TsRepairSourceAnalysis source,
        IReadOnlyDictionary<int, ReferenceTrackState> states,
        List<TsBroadcastTimeAnchor> broadcastTimes,
        ReferencePcrCollector? pcrCollector,
        int sourceIndex,
        int sourceCount,
        IProgress<TsMultiSourceProgress>? progress,
        CancellationToken cancellationToken,
        CoverageIndexCollector? coverage = null)
    {
        coverage?.BindReferenceStates(states);
        var broadcastClock = new ReferenceBroadcastClockCollector(broadcastTimes, source.Catalog.SyncOffset);
        var serviceInformationContinuity = new int[8192];
        Array.Fill(serviceInformationContinuity, -1);
        var serviceInformationPayloadHashes = new ulong[8192];
        await ScanPacketsAsync(source.FilePath, source.Catalog.SyncOffset, sourceIndex, sourceCount, progress,
            TsMultiSourceProgressPhase.ReferenceScan,
            (packet, fileOffset) =>
            {
                // 即使 adaptation_control 已损坏，TS 头中的 PID 仍可用于把该物理包
                // 计入密集事故范围；整段替换时必须连同这种坏包一起丢弃。
                var rawPid = ((packet[1] & 0x1F) << 8) | packet[2];
                states.TryGetValue(rawPid, out var observedState);
                observedState?.ObservePacket();
                if (!TryParsePacket(packet, out var info))
                {
                    pcrCollector?.MarkTransportDamage(rawPid, fileOffset);
                    if (observedState is not null)
                    {
                        observedState.RecordDenseDamage(packet, fileOffset, null);
                        observedState.DiscardPes();
                        observedState.PacketRangeStartOffset = -1;
                        observedState.ResetGapEdges();
                    }
                    return;
                }
                // 节目占用的保留 PID 按媒体轨道处理。
                if (observedState is null && TsStreamFilterService.IsServiceInformationPid(info.Pid) && info.HasPayload)
                {
                    var last = serviceInformationContinuity[info.Pid];
                    var tableHash = ComputePayloadHash(packet[info.PayloadOffset..]);
                    if (info.TransportError || info.Discontinuity)
                    {
                        serviceInformationContinuity[info.Pid] = -1;
                    }
                    else if (last >= 0 && info.ContinuityCounter != ((last + 1) & 0x0F) &&
                             (info.ContinuityCounter != last ||
                              tableHash != serviceInformationPayloadHashes[info.Pid]))
                    {
                        source.ServiceInformationContinuityErrors++;
                    }
                    if (!info.TransportError)
                    {
                        serviceInformationContinuity[info.Pid] = info.ContinuityCounter;
                        serviceInformationPayloadHashes[info.Pid] = tableHash;
                    }
                }
                if (pcrCollector is not null)
                {
                    // 复用主扫描的连续性状态；目录探测不保存错误详情，不能依赖 Catalog.Events。
                    if (info.TransportError || !info.Discontinuity && info.HasPayload &&
                        observedState is { HasContinuity: true } &&
                        info.ContinuityCounter != ((observedState.LastContinuityCounter + 1) & 15))
                        pcrCollector.MarkTransportDamage(info.Pid, fileOffset);
                    pcrCollector.Process(packet, info, fileOffset);
                }
                if (info.Pid == TsDvbTimeTableParser.Pid && observedState is null)
                {
                    broadcastClock.ProcessPacket(packet, info, fileOffset, states.Values);
                    return;
                }
                if (!states.TryGetValue(info.Pid, out var state))
                    return;
                if (info.TransportError)
                {
                    source.TransportErrors++;
                    state.Track.TransportErrorCount++;
                    state.RecordDenseDamage(packet, fileOffset, info);
                    state.AddTransportError(fileOffset, info.ContinuityCounter, info.HasPayload);
                    state.ResetGapEdges();
                    state.DiscardPes();
                    return;
                }
                if (info.Discontinuity)
                {
                    state.ResetContinuity();
                    state.DiscardPes();
                    state.ResetAnchors();
                    state.ResetGapEdges();
                    state.HandleDiscontinuity(fileOffset);
                }
                if (!info.HasPayload)
                {
                    // 仅含适配字段的同 PID 包仍属于当前 PES 区间，需计入区域封包数量。
                    state.ProcessPes(packet, info, fileOffset, default);
                    state.PacketRangeStartOffset = -1;
                    state.AddGapEdgeAdaptation(fileOffset);
                    return;
                }

                if (state.TryCompleteTransportError(info.ContinuityCounter))
                    state.HasContinuity = false;

                var hash = ComputePayloadHash(packet[info.PayloadOffset..]);
                if (state.HasContinuity)
                {
                    var expected = (state.LastContinuityCounter + 1) & 0x0F;
                    // CC 每 16 个包循环一次，丢失的包数除以 16 余 15 时，缺口后首包的 CC 与缺口前末包相同。
                    // 只有负载也相同才是重复包，否则按丢包处理。
                    if (info.ContinuityCounter == state.LastContinuityCounter && hash == state.LastPayloadHash)
                    {
                        state.PacketRangeStartOffset = -1;
                        state.ResetGapEdges();
                        return;
                    }
                    if (info.ContinuityCounter != expected)
                    {
                        source.ContinuityErrors++;
                        var gapEdges = state.BeginGapEdges();
                        state.Track.ContinuityErrorCount++;
                        state.RecordDenseDamage(packet, fileOffset, info);
                        if (state.RecentHashes.Count == AnchorLength &&
                            state.Track.Gaps.Count + state.PendingGaps.Count < MaxReferenceGaps)
                        {
                            var missingModulo = (info.ContinuityCounter - expected + 16) & 0x0F;
                            var elementaryBytesUntilPesEnd = state.HasPesLength
                                ? state.PesBytesRemaining
                                : (int?)null;
                            var elementaryBytesUntilFrameEnd = state.ElementaryBytesUntilFrameEnd;
                            var canUseElementaryFallback = state.ElementaryKind switch
                            {
                                TsRepairElementaryKind.Audio =>
                                    elementaryBytesUntilPesEnd > 0,
                                _ when IsFramedAudioElementaryKind(state.ElementaryKind) =>
                                    elementaryBytesUntilPesEnd > 0 && elementaryBytesUntilFrameEnd > 0,
                                TsRepairElementaryKind.MpegVideo or TsRepairElementaryKind.Cavs or
                                    TsRepairElementaryKind.Avs2 or TsRepairElementaryKind.Avs3 or
                                    TsRepairElementaryKind.H264 or TsRepairElementaryKind.H265 => true,
                                _ => false
                            };
                            canUseElementaryFallback &=
                                state.Track.Gaps.Count + state.PendingGaps.Count <
                                MaxElementaryRepairGapsPerMapping;
                            TryCreateBeforeElementaryAnchor(
                                state.RecentElementaryBytes,
                                out var beforeElementaryAnchor,
                                out var beforeElementarySuffix,
                                out var beforeElementaryRepeatedSuffixLength,
                                out var beforeElementaryRepeatedSuffixByte);
                            state.PendingGaps.Add(new PendingGap(
                                info.Pid, fileOffset, expected, Math.Max(1, missingModulo),
                                state.CurrentPesPts90k,
                                state.RecentHashes.ToArray(),
                                canUseElementaryFallback &&
                                beforeElementaryAnchor is not null
                                    ? beforeElementaryAnchor
                                    : null,
                                canUseElementaryFallback ? beforeElementarySuffix : null,
                                canUseElementaryFallback
                                    ? beforeElementaryRepeatedSuffixLength
                                    : 0,
                                beforeElementaryRepeatedSuffixByte,
                                elementaryBytesUntilPesEnd,
                                elementaryBytesUntilFrameEnd,
                                state.ElementaryKind,
                                packetRangeStartOffset: state.PacketRangeStartOffset,
                                edges: gapEdges,
                                precedingPayloadPacketCount: state.Track.PayloadPacketCount,
                                previousPesPacketDistance: state.Track.PayloadPacketCount - state.PesStartPacketCount,
                                previousPesStartOffset: state.ActivePes?.StartOffset ?? -1,
                                precedingPacketEndOffset: state.LastPayloadPacketEndOffset));
                            // 已丢失包的实际负载长度未知；直到下一个 PUSI 前不再用 PES 长度证明后续缺口安全。
                            state.InvalidatePesLength();
                            state.ResetElementarySampleWindow();
                        }
                        // 与快速检查保持一致：CC 跳号后不再结算跨缺口的半个 PES，
                        // 否则同一次丢包会额外制造一个假的 PES 长度异常区域。
                        state.DiscardPes();
                        // 丢包后无法继续信任音频帧内偏移；从当前收到的 ES 重新寻找连续两帧同步。
                        state.InvalidateElementaryStructure();
                    }
                }
                state.HasContinuity = true;
                state.LastContinuityCounter = info.ContinuityCounter;
                state.LastPayloadHash = hash;

                var elementaryPayload = GetElementaryPayload(packet, info, out var startsNewPes);
                // 重复包已经在上方返回，只有连续性可接受的当前包才进入 PES 长度和 ES 指纹状态。
                state.ProcessPes(packet, info, fileOffset, elementaryPayload);
                if (broadcastClock.HasPending && state.CurrentPesPts90k != long.MinValue)
                    broadcastClock.TryResolvePending(states.Values);
                state.Track.PayloadPacketCount++;
                for (var index = state.PendingGaps.Count - 1; index >= 0; index--)
                {
                    var pending = state.PendingGaps[index];
                    if (pending.AfterHashes.Count < AnchorLength)
                        pending.AfterHashes.Add(hash);
                    pending.AddElementaryPayload(elementaryPayload, startsNewPes);
                    if (!pending.IsComplete)
                        continue;
                    var gap = pending.Build();
                    state.Track.Gaps.Add(gap);
                    state.AwaitNextPes(gap);
                    state.PendingGaps.RemoveAt(index);
                }

                state.PayloadPacketCount++;
                if (state.SampleHashes.Count < MaxFingerprintSamples &&
                    (state.PayloadPacketCount == 1 ||
                     state.PayloadPacketCount % FingerprintSampleInterval == 0))
                {
                    state.SampleHashes.Add(hash);
                    if (state.CurrentPesPts90k != long.MinValue)
                        state.AddSamplePts(hash, fileOffset);
                }
                EnqueueHash(state.RecentHashes, hash);
                state.AddGapEdgePacket(hash, fileOffset);
                state.PacketRangeStartOffset = fileOffset + PacketSize;
                state.LastPayloadPacketEndOffset = fileOffset + PacketSize;
                if (startsNewPes)
                    state.RecentElementaryBytes.Clear();
                EnqueueBytes(
                    state.RecentElementaryBytes, elementaryPayload, ElementaryAnchorHistoryLength);
                state.ProcessElementarySamples(elementaryPayload);
                state.ProcessElementaryStructure(elementaryPayload);
                state.UpdatePesLength(packet, info);
            }, cancellationToken, coverage).ConfigureAwait(false);
    }

    private static async Task ScanDonorAsync(
        TsRepairSourceAnalysis source,
        IReadOnlyList<TrackMapping> mappings,
        int sourceIndex,
        int sourceCount,
        IProgress<TsMultiSourceProgress>? progress,
        CancellationToken cancellationToken,
        CoverageIndexCollector? coverage = null)
    {
        var states = mappings
            .GroupBy(item => item.SourcePid)
            .ToDictionary(item => item.Key, item => new DonorPidState(item, item.First().TimelineNormalizer));
        coverage?.BindDonorStates(states);
        var phase = source.TimelineAnalysis is null
            ? TsMultiSourceProgressPhase.DonorScan
            : TsMultiSourceProgressPhase.DonorMatchingScan;
        await ScanPacketsAsync(source.FilePath, source.Catalog.SyncOffset, sourceIndex, sourceCount, progress,
            phase,
            (packet, fileOffset) =>
            {
                if (!TryParsePacket(packet, out var info))
                {
                    if (states.TryGetValue(((packet[1] & 31) << 8) | packet[2], out var damaged))
                        damaged.InvalidatePacketRanges();
                    return;
                }
                if (!states.TryGetValue(info.Pid, out var state))
                    return;
                state.ObservePacket(fileOffset);
                if (info.TransportError)
                {
                    source.TransportErrors++;
                    state.DiscardPes();
                    state.ResetForDiscontinuity();
                    return;
                }
                if (info.Discontinuity)
                {
                    state.ResetContinuity();
                    state.DiscardPes();
                    state.ResetForDiscontinuity();
                }
                var startsNewPes = false;
                var pesHeaderLength = 0;
                var elementaryPayload = info.HasPayload
                    ? GetElementaryPayload(packet, info, out startsNewPes, out pesHeaderLength)
                    : default;
                if (!info.HasPayload)
                {
                    state.ProcessPes(packet, info, fileOffset, elementaryPayload, source.FilePath);
                    state.ObserveAdaptationPacket();
                    return;
                }

                var hash = ComputePayloadHash(packet[info.PayloadOffset..]);
                if (state.HasContinuity)
                {
                    var expected = (state.LastContinuityCounter + 1) & 0x0F;
                    if (info.ContinuityCounter == state.LastContinuityCounter && hash == state.LastPayloadHash)
                    {
                        state.InvalidatePacketRanges();
                        return;
                    }
                    if (info.ContinuityCounter != expected)
                    {
                        source.ContinuityErrors++;
                        state.DiscardPes();
                        // 辅助源自身存在缺口时，不能让候选区间跨过该缺口，否则可能把不完整数据当成修复包。
                        state.ResetForDiscontinuity();
                    }
                }
                state.HasContinuity = true;
                state.LastContinuityCounter = info.ContinuityCounter;
                state.LastPayloadHash = hash;

                state.ProcessPes(packet, info, fileOffset, elementaryPayload, source.FilePath);
                state.ProcessPacket(hash, fileOffset, source.FilePath);
                var pesHeader = startsNewPes
                    ? packet.Slice(info.PayloadOffset, pesHeaderLength)
                    : default;
                state.ProcessElementaryPayload(
                    elementaryPayload, source.FilePath, startsNewPes, pesHeader);
            }, cancellationToken, coverage).ConfigureAwait(false);

        source.PesSizeErrors = states.Values.Sum(item => item.PesSizeErrorCount);
        var validTrackStates = new List<DonorTrackState>();
        foreach (var state in states.Values.SelectMany(item => item.TrackStates))
        {
            if (state.UsedElementaryFallback && !state.HasConfirmedElementaryMatch)
                state.RemoveUnconfirmedElementaryCandidates(source.FilePath);

            if (state.Mapping.MetadataIsAmbiguous &&
                state.Mapping.ReferenceState.SupportsElementaryFallback &&
                state.Mapping.ReferenceState.ElementarySampleHashes.Count > 0 &&
                !state.HasConfirmedElementaryMatch)
            {
                state.RemoveAllCandidates(source.FilePath);
                state.Mapping.ReferenceState.Track.Matches.Remove(state.Mapping.Match);
                continue;
            }

            state.Mapping.Match.FingerprintMatches =
                state.MatchedSamples.Count + state.MatchedElementarySamples.Count;
            state.CompleteTimestampOffset();
            validTrackStates.Add(state);
        }
        foreach (var state in validTrackStates)
        {
            // 同一节目的各轨道共用时钟。轨道太短而样本不足，或静音等重复内容使样本互相矛盾时，
            // 借用同节目其他轨道的时间差。字幕等数据轨可能写入固定的占位时间，不适用。
            if (!state.HasConsistentTimestampOffset && state.Mapping.ReferenceState.SupportsElementaryFallback &&
                validTrackStates.FirstOrDefault(item =>
                    item.HasConsistentTimestampOffset && item.Mapping.ReferenceState.Track.ProgramNumber ==
                    state.Mapping.ReferenceState.Track.ProgramNumber) is { } consistentState)
            {
                state.BorrowTimestampOffset(consistentState);
            }
            state.CompletePacketRanges(source);
            state.PrepareTimedPacketSearch(source);
        }

        await ScanTimedElementaryGapsAsync(
            source, states, validTrackStates, sourceIndex, sourceCount, progress, cancellationToken)
            .ConfigureAwait(false);

        foreach (var state in validTrackStates)
        {
            state.CompleteGapEdges(source);
            if (state.UsedElementaryFallback && state.HasConfirmedElementaryMatch)
                state.Mapping.Match.Confidence = TsRepairMatchConfidence.ElementaryStreamFingerprint;
            else if (state.MatchedSamples.Count > 0 || state.Mapping.Match.RepairedGapCount > 0)
                state.Mapping.Match.Confidence = TsRepairMatchConfidence.PacketFingerprint;
            else if (state.HasConfirmedElementaryMatch)
                state.Mapping.Match.Confidence = TsRepairMatchConfidence.ElementaryStreamFingerprint;
            else if (state.Mapping.MetadataIsAmbiguous)
                state.Mapping.ReferenceState.Track.Matches.Remove(state.Mapping.Match);
        }

        var confirmedTrackStates = validTrackStates
            .Where(state => state.Mapping.ReferenceState.Track.Matches.Contains(state.Mapping.Match))
            .ToArray();
        CreateCorrelatedSparseDenseCandidates(source.FilePath, states, confirmedTrackStates);
        if (coverage is not null)
        {
            validTrackStates.Clear();
            Array.Clear(confirmedTrackStates);
            states.Clear();
        }
    }

    private static void CreateCorrelatedSparseDenseCandidates(
        string sourcePath,
        IReadOnlyDictionary<int, DonorPidState> pidStates,
        IReadOnlyCollection<DonorTrackState> validTrackStates)
    {
        // 歧义映射在指纹校验后可能已经被淘汰，字幕关联只能使用仍然有效的映射，
        // 否则无效轨道会借用同文件其他 PID 的密集区域重新生成候选。
        var trackStates = validTrackStates.ToArray();
        foreach (var sparseState in trackStates.Where(item => item.NeedsSparseDenseCorrelation))
        {
            if (!pidStates.TryGetValue(sparseState.Mapping.SourcePid, out var sparsePidState) ||
                sparsePidState.ObservedPacketOffsets.Count == 0)
            {
                continue;
            }

            var sparseTrack = sparseState.Mapping.ReferenceState.Track;
            foreach (var sparseRegion in sparseTrack.PesRegions.Where(item =>
                         item.Reason == TsRepairPesRegionReason.DenseTransportDamage &&
                         item.ReferenceLastPts90k <= item.ReferenceFirstPts90k))
            {
                var trustedCandidates = trackStates
                    .Where(item => item != sparseState &&
                                   item.Mapping.ReferenceState.Track.ProgramNumber ==
                                   sparseTrack.ProgramNumber)
                    .SelectMany(item => item.Mapping.ReferenceState.Track.PesRegions
                        .Where(region => region.Reason == TsRepairPesRegionReason.DenseTransportDamage &&
                                         region.ReferenceLastPts90k > region.ReferenceFirstPts90k &&
                                         region.ReferenceStartOffset < sparseRegion.ReferenceEndOffset &&
                                         region.ReferenceEndOffset > sparseRegion.ReferenceStartOffset)
                        .Select(region => SelectDenseCandidate(
                            region, item.Mapping.Match, sourcePath)))
                    .Where(item => item is not null)
                    .Cast<TsRepairPesRegionCandidate>()
                    .ToArray();
                if (trustedCandidates.Length == 0)
                    continue;

                // 字幕 PES 可能数秒才出现一次，且部分源会写入无效或恒定 PTS；此时仅靠
                // 字幕自身的重复指纹无法确定时刻。使用同一事故中已由音视频前后锚点确认的
                // 辅助区间，保留该时间段内此字幕 PID 的全部包，避免命中别处相同字幕页。
                var sourceStartOffset = trustedCandidates.Min(item => item.SourceStartOffset);
                var sourceEndOffset = trustedCandidates.Max(item => item.SourceEndOffset);
                var packetCount = CountOffsetsInRange(
                    sparsePidState.ObservedPacketOffsets, sourceStartOffset, sourceEndOffset);
                if (packetCount == 0)
                    continue;

                var timestampOffsets = trustedCandidates
                    .Select(item => item.TimestampOffset90k)
                    .OrderBy(item => item)
                    .ToArray();
                sparseRegion.Candidates.Add(new TsRepairPesRegionCandidate
                {
                    SourcePath = sourcePath,
                    SourcePid = sparseState.Mapping.SourcePid,
                    SourceStartOffset = sourceStartOffset,
                    SourceEndOffset = sourceEndOffset,
                    PacketCount = packetCount,
                    TimestampOffset90k = sparseState.Mapping.Match.TimestampOffset90k ??
                                         timestampOffsets[timestampOffsets.Length / 2],
                    ElementaryLength = 0,
                    FingerprintMatches = sparseRegion.BeforeAnchor.Length +
                                         sparseRegion.AfterAnchor.Length + 1
                });
            }
        }
    }

    internal static TsRepairPesRegionCandidate? SelectDenseCandidate(
        TsRepairPesRegion region,
        TsRepairTrackMatch match,
        string sourcePath)
    {
        return region.Candidates
            .Where(item => item.SourcePid == match.SourcePid &&
                           string.Equals(
                               item.SourcePath, sourcePath, StringComparison.Ordinal))
            .OrderBy(item => match.TimestampOffset90k is { } expectedOffset
                ? Math.Abs(item.TimestampOffset90k - expectedOffset)
                : 0)
            .ThenByDescending(item => item.FingerprintMatches)
            .FirstOrDefault();
    }

    private static int CountOffsetsInRange(
        IReadOnlyList<long> offsets,
        long startOffset,
        long endOffset)
    {
        var first = LowerBound(offsets, startOffset);
        var last = LowerBound(offsets, endOffset);
        return Math.Max(0, last - first);
    }

    private static int LowerBound(IReadOnlyList<long> values, long target)
    {
        var left = 0;
        var right = values.Count;
        while (left < right)
        {
            var middle = left + ((right - left) >> 1);
            if (values[middle] < target)
                left = middle + 1;
            else
                right = middle;
        }
        return left;
    }

    private static async Task ScanTimedElementaryGapsAsync(
        TsRepairSourceAnalysis source,
        IReadOnlyDictionary<int, DonorPidState> pidStates,
        IReadOnlyList<DonorTrackState> trackStates,
        int sourceIndex,
        int sourceCount,
        IProgress<TsMultiSourceProgress>? progress,
        CancellationToken cancellationToken)
    {
        // 主扫描只建立稀疏的 PTS→文件偏移索引；真正高开销的逐字节 ES 锚点匹配
        // 被拆成相互独立的小窗口，从而可以并行读取，又不破坏 TS/PES 顺序状态。
        var jobs = new List<ElementaryGapSearchJob>();
        foreach (var state in trackStates)
        {
            if (!pidStates.TryGetValue(state.Mapping.SourcePid, out var pidState))
                continue;
            jobs.AddRange(state.CreateTimedElementarySearchJobs(
                pidState.TimestampIndex, source.FilePath, source.Catalog.FileSize));
        }
        if (jobs.Count == 0)
            return;

        var completed = 0;
        var progressSync = new object();
        // 在首个窗口完成前就通知界面，避免大窗口计算期间仍停留在“扫描 100%”。
        progress?.Report(new TsMultiSourceProgress(
            sourceIndex, sourceCount, source.FilePath,
            source.Catalog.FileSize, source.Catalog.FileSize, 0, TimeSpan.Zero,
            IsIntensiveAnalysis: true,
            IntensiveTaskCompleted: 0,
            IntensiveTaskCount: jobs.Count,
            Phase: TsMultiSourceProgressPhase.DonorMatchingScan));
        var options = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = Math.Min(
                MaxParallelElementarySearchTasks,
                Math.Max(1, Environment.ProcessorCount - 1))
        };
        await Parallel.ForEachAsync(jobs, options, async (job, token) =>
        {
            job.Results = await SearchElementaryGapWindowAsync(job, token)
                .ConfigureAwait(false);
            // IProgress<T> 不保证实现本身可并发调用；完成通知很稀疏，用短锁串行化即可。
            lock (progressSync)
            {
                completed++;
                progress?.Report(new TsMultiSourceProgress(
                    sourceIndex, sourceCount, source.FilePath,
                    source.Catalog.FileSize, source.Catalog.FileSize, 0, TimeSpan.Zero,
                    IsIntensiveAnalysis: true,
                    IntensiveTaskCompleted: completed,
                    IntensiveTaskCount: jobs.Count,
                    Phase: TsMultiSourceProgressPhase.DonorMatchingScan));
            }
        }).ConfigureAwait(false);

        // 工作线程不写入最终候选集合；按规划顺序在当前线程合并，确保多次运行
        // 即使任务完成顺序不同，也会得到完全一致的候选和计数。
        foreach (var job in jobs)
        {
            foreach (var result in job.Results)
            {
                var gap = result.State.Gap;
                // 固定偏移无法修复区间内部的辅助源时钟异常，不能直接写回仍需校正的原始包。
                if (result.Candidate.SourcePacketRange is { PayloadPacketCount: > MaxRepairPacketsPerGap } range &&
                    HasTimelineChangesInRange(source, job.SourcePid, range))
                {
                    continue;
                }
                if (gap.Candidates.Any(item => item.SourcePid == job.SourcePid &&
                        string.Equals(item.SourcePath, job.SourcePath, StringComparison.Ordinal)))
                {
                    continue;
                }
                gap.Candidates.Add(result.Candidate);
                result.State.Completed = true;
                job.Owner.ApplyTimedSearchResult(result.Candidate);
            }
        }
        jobs.Clear();
    }

    private static async Task<List<ElementaryGapCandidateResult>> SearchElementaryGapWindowAsync(
        ElementaryGapSearchJob job,
        CancellationToken cancellationToken)
    {
        // 每个窗口拥有独立的匹配器和有界缓冲，最大并行度固定，因此内存不会随
        // 异常数量或文件大小线性增长。
        var matcher = new ElementaryGapWindowMatcher(
            job.GapStates.Where(state => !state.SearchesByTime).ToArray(), job.SourcePath, job.SourcePid);
        var packetMatcher = new TimedPacketGapMatcher(
            job.GapStates.Where(state => state.SearchesByTime).ToArray(), job.SourcePath, job.SourcePid);
        var buffer = ArrayPool<byte>.Shared.Rent(ParallelReadBufferSize + PacketSize);
        var buffered = 0;
        var position = job.StartOffset;
        var hasContinuity = false;
        var lastContinuityCounter = 0;
        var lastPayloadHash = 0UL;
        var currentPesPts90k = long.MinValue;
        var lastRawPts90k = long.MinValue;
        var ptsWrapOffset90k = 0L;
        try
        {
            await using var stream = MediaFileUtil.OpenRead(
                job.SourcePath,
                ParallelReadBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            stream.Position = job.StartOffset;
            while (position < job.EndOffset)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remaining = job.EndOffset - position - buffered;
                if (remaining <= 0)
                    break;
                var readLength = (int)Math.Min(ParallelReadBufferSize, remaining);
                var read = await stream.ReadAsync(
                    buffer.AsMemory(buffered, readLength), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;
                buffered += read;
                var completeLength = buffered / PacketSize * PacketSize;
                for (var offset = 0; offset < completeLength; offset += PacketSize)
                {
                    if ((offset / PacketSize & 0x0FFF) == 0)
                        cancellationToken.ThrowIfCancellationRequested();
                    var packet = buffer.AsSpan(offset, PacketSize);
                    if (!TryParsePacket(packet, out var info) || info.Pid != job.SourcePid)
                        continue;
                    if (info.TransportError || info.Discontinuity)
                    {
                        matcher.ResetForDiscontinuity();
                        packetMatcher.ResetForDiscontinuity();
                        hasContinuity = false;
                        currentPesPts90k = long.MinValue;
                        if (info.TransportError)
                            continue;
                    }
                    if (!info.HasPayload)
                    {
                        packetMatcher.ObserveAdaptationPacket();
                        continue;
                    }
                    var payloadHash = ComputePayloadHash(packet[info.PayloadOffset..]);
                    if (hasContinuity)
                    {
                        var expected = (lastContinuityCounter + 1) & 0x0F;
                        if (info.ContinuityCounter == lastContinuityCounter && payloadHash == lastPayloadHash)
                        {
                            packetMatcher.InvalidateRanges();
                            continue;
                        }
                        if (info.ContinuityCounter != expected)
                        {
                            matcher.ResetForDiscontinuity();
                            packetMatcher.ResetForDiscontinuity();
                        }
                    }
                    hasContinuity = true;
                    lastContinuityCounter = info.ContinuityCounter;
                    lastPayloadHash = payloadHash;
                    var elementaryPayload = GetElementaryPayload(
                        packet, info, out var startsNewPes, out var pesHeaderLength);
                    if (startsNewPes && TryReadPesStart(packet, info, out _, out var rawPts90k) &&
                        rawPts90k != long.MinValue)
                    {
                        currentPesPts90k = TsTimestampFieldCodec.UnwrapTimestamp(
                            rawPts90k, ref lastRawPts90k, ref ptsWrapOffset90k);
                        currentPesPts90k = job.TimelineNormalizer?.Normalize(
                            currentPesPts90k, position + offset) ?? currentPesPts90k;
                    }
                    var pesHeader = startsNewPes
                        ? packet.Slice(info.PayloadOffset, pesHeaderLength)
                        : default;
                    matcher.Process(
                        elementaryPayload, startsNewPes, pesHeader, currentPesPts90k);
                    packetMatcher.Process(payloadHash, position + offset, startsNewPes, currentPesPts90k);
                }
                position += completeLength;
                buffered -= completeLength;
                if (buffered > 0)
                    buffer.AsSpan(completeLength, buffered).CopyTo(buffer);
            }
            matcher.Finish();
            return [.. matcher.Results, .. packetMatcher.Results];
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task ScanPacketsAsync(
        string path,
        long syncOffset,
        int sourceIndex,
        int sourceCount,
        IProgress<TsMultiSourceProgress>? progress,
        TsMultiSourceProgressPhase phase,
        PacketHandler packetHandler,
        CancellationToken cancellationToken,
        CoverageIndexCollector? coverage = null)
    {
        var fileSize = new FileInfo(path).Length;
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize + PacketSize);
        var stopwatch = Stopwatch.StartNew();
        var lastProgressTicks = 0L;
        var buffered = 0;
        var bytesProcessed = Math.Max(0, syncOffset);
        try
        {
            await using var stream = MediaFileUtil.OpenRead(
                path,
                ReadBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            stream.Position = bytesProcessed;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = await stream.ReadAsync(buffer.AsMemory(buffered, ReadBufferSize), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                    break;
                buffered += read;
                var completeLength = buffered / PacketSize * PacketSize;
                var heartbeatCountdown = 1_024;
                for (var offset = 0; offset < completeLength; offset += PacketSize)
                {
                    if (--heartbeatCountdown == 0)
                    {
                        heartbeatCountdown = 1_024;
                        cancellationToken.ThrowIfCancellationRequested();
                        var heartbeatTicks = stopwatch.ElapsedTicks;
                        if (progress is not null &&
                            heartbeatTicks - lastProgressTicks >= Stopwatch.Frequency / 2)
                        {
                            lastProgressTicks = heartbeatTicks;
                            var heartbeatBytes = Math.Min(bytesProcessed + offset, fileSize);
                            progress.Report(new TsMultiSourceProgress(
                                sourceIndex, sourceCount, path, heartbeatBytes, fileSize,
                                Math.Max(0, heartbeatBytes - syncOffset) /
                                Math.Max(0.001, stopwatch.Elapsed.TotalSeconds),
                                stopwatch.Elapsed,
                                IsIntensiveAnalysis: true,
                                Phase: phase));
                        }
                    }
                    var packet = buffer.AsSpan(offset, PacketSize);
                    var fileOffset = bytesProcessed + offset;
                    if (packet[0] == 0x47)
                        packetHandler(packet, fileOffset);
                    coverage?.Process(packet, fileOffset);
                }
                bytesProcessed += completeLength;
                buffered -= completeLength;
                if (buffered > 0)
                    buffer.AsSpan(completeLength, buffered).CopyTo(buffer);

                var elapsedTicks = stopwatch.ElapsedTicks;
                if (progress is not null && elapsedTicks - lastProgressTicks >= Stopwatch.Frequency / 10)
                {
                    lastProgressTicks = elapsedTicks;
                    progress.Report(new TsMultiSourceProgress(
                        sourceIndex, sourceCount, path, Math.Min(bytesProcessed, fileSize), fileSize,
                        Math.Max(0, bytesProcessed - syncOffset) / Math.Max(0.001, stopwatch.Elapsed.TotalSeconds),
                        stopwatch.Elapsed,
                        IsIntensiveAnalysis: false,
                        Phase: phase));
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        progress?.Report(new TsMultiSourceProgress(
            sourceIndex, sourceCount, path, Math.Min(bytesProcessed, fileSize), fileSize,
            Math.Max(0, bytesProcessed - syncOffset) / Math.Max(0.001, stopwatch.Elapsed.TotalSeconds),
            stopwatch.Elapsed,
            Phase: phase));
    }

    private static bool TryParsePacket(ReadOnlySpan<byte> packet, out TsPacketInfo info) =>
        TsPacketParser.TryParse(packet, out info);

    private static ReadOnlySpan<byte> GetElementaryPayload(
        ReadOnlySpan<byte> packet,
        TsPacketInfo info,
        out bool startsNewPes)
    {
        return GetElementaryPayload(packet, info, out startsNewPes, out _);
    }

    private static ReadOnlySpan<byte> GetElementaryPayload(
        ReadOnlySpan<byte> packet,
        TsPacketInfo info,
        out bool startsNewPes,
        out int pesHeaderLength)
    {
        startsNewPes = false;
        pesHeaderLength = 0;
        if (!info.HasPayload)
            return default;

        var payload = packet[info.PayloadOffset..];
        if (!info.PayloadStart)
            return payload;

        // 仅接受完整位于当前 TS 包内的 MPEG-2 PES 头。无法确认头部边界时放弃该包的
        // ES 回退数据，避免把 PES 元数据误当成音频内容参与匹配。
        if (payload.Length < 9 || payload[0] != 0 || payload[1] != 0 || payload[2] != 1)
            return default;
        var headerLength = 9 + payload[8];
        if (headerLength > payload.Length)
            return default;
        startsNewPes = true;
        pesHeaderLength = headerLength;
        return payload[headerLength..];
    }

    private static bool TryReadPesStart(
        ReadOnlySpan<byte> packet, TsPacketInfo info, out int expectedTotalLength, out long pts90k)
    {
        expectedTotalLength = 0;
        pts90k = long.MinValue;
        if (!info.PayloadStart || !info.HasPayload)
            return false;
        var payload = packet[info.PayloadOffset..];
        if (payload.Length < 9 || payload[0] != 0 || payload[1] != 0 || payload[2] != 1)
            return false;
        var declaredLength = (payload[4] << 8) | payload[5];
        // 视频 PES 允许 packet_length 为 0，表示长度延伸到下一个 PES 起点；仍需记录
        // PTS 和 ES 指纹，才能在不解码的情况下建立同源视频区间映射。
        expectedTotalLength = declaredLength == 0 ? 0 : declaredLength + 6;
        if ((payload[7] & 0x80) != 0 && payload.Length >= 14)
            pts90k = TsTimestampFieldCodec.ReadPesTimestamp(payload[9..14]);
        return true;
    }

    private static TsRepairPesSignature CreatePesSignature(ulong hash, int elementaryLength) =>
        new(hash, elementaryLength);

    private static ulong ComputePesHash(ulong hash, ReadOnlySpan<byte> elementaryPayload)
    {
        foreach (var value in elementaryPayload)
            hash = (hash ^ value) * 1099511628211UL;
        return hash;
    }

    private static bool PesAnchorsEqual(
        IReadOnlyList<TsRepairPesSignature> left, IReadOnlyList<TsRepairPesSignature> right)
    {
        if (left.Count != right.Count)
            return false;
        for (var index = 0; index < left.Count; index++)
        {
            if (left[index] != right[index])
                return false;
        }
        return true;
    }

    private static int GetMaxRegionPackets(TsRepairPesRegion region) =>
        region.Reason is TsRepairPesRegionReason.CorrelatedVideoElementaryMismatch or
            TsRepairPesRegionReason.DenseTransportDamage
            ? MaxVideoPesRegionPackets
            : MaxPesRegionPackets;

    private static int GetReferenceElementaryLength(
        TsRepairPesRegion region, TsRepairPesRegionCandidate candidate)
    {
        if (candidate.ReferenceStartOffset is null || region.ReferencePesStartOffsets.Length == 0)
            return region.ReferenceSignatures.Sum(item => item.ElementaryLength);
        var first = Array.IndexOf(region.ReferencePesStartOffsets, candidate.ReferenceStartOffset.Value);
        var end = Array.IndexOf(region.ReferencePesEndOffsets, candidate.ReferenceEndOffset!.Value);
        if (first < 0 || end < first)
            return -1;
        var length = 0;
        for (var index = first; index <= end; index++)
            length += region.ReferenceSignatures[index].ElementaryLength;
        return length;
    }

    private static ulong ComputePayloadHash(ReadOnlySpan<byte> payload)
    {
        // 64 位混合哈希按 8 字节处理负载；连续 4 包共同作为锚点，避免单包重复内容误匹配。
        var hash = 0x9E3779B185EBCA87UL ^ (uint)payload.Length;
        while (payload.Length >= 8)
        {
            hash ^= BinaryPrimitives.ReadUInt64LittleEndian(payload);
            hash = BitOperations.RotateLeft(hash * 0xC2B2AE3D27D4EB4FUL, 31);
            payload = payload[8..];
        }
        ulong tail = 0;
        for (var index = 0; index < payload.Length; index++)
            tail |= (ulong)payload[index] << (index * 8);
        hash ^= tail;
        hash *= 0x165667B19E3779F9UL;
        hash ^= hash >> 29;
        return hash;
    }

    private static void EnqueueHash(Queue<ulong> queue, ulong hash)
    {
        if (queue.Count == AnchorLength)
            queue.Dequeue();
        queue.Enqueue(hash);
    }

    private static void EnqueueBytes(Queue<byte> queue, ReadOnlySpan<byte> bytes, int capacity)
    {
        foreach (var value in bytes)
        {
            if (queue.Count == capacity)
                queue.Dequeue();
            queue.Enqueue(value);
        }
    }

    private static void TryCreateBeforeElementaryAnchor(
        Queue<byte> history,
        out byte[]? anchor,
        out byte[]? suffix,
        out int repeatedSuffixLength,
        out byte repeatedSuffixByte)
    {
        anchor = null;
        suffix = null;
        repeatedSuffixLength = 0;
        repeatedSuffixByte = 0;
        if (history.Count < ElementaryAnchorLength)
            return;

        var values = history.ToArray();
        var maximumSuffix = Math.Min(
            MaxElementaryAnchorSuffixLength, values.Length - ElementaryAnchorLength);
        var trailingRunLength = 1;
        while (trailingRunLength < values.Length &&
               values[^(trailingRunLength + 1)] == values[^1])
        {
            trailingRunLength++;
        }
        if (trailingRunLength <= MaxElementaryRepeatedSuffixLength &&
            values.Length >= trailingRunLength + ElementaryAnchorLength)
        {
            var anchorStart = values.Length - trailingRunLength - ElementaryAnchorLength;
            var candidate = values.AsSpan(anchorStart, ElementaryAnchorLength);
            if (IsDiscriminativeElementaryAnchor(candidate))
            {
                anchor = candidate.ToArray();
                suffix = [];
                repeatedSuffixLength = trailingRunLength;
                repeatedSuffixByte = values[^1];
                return;
            }
        }
        // 若尾部是长 stuffing run，完全位于 run 内的窗口必然不具区分度，直接跳过，
        // 避免对数千个等价的 0xFF/0x00 窗口重复计算直方图。
        var minimumSuffix = Math.Min(
            maximumSuffix, Math.Max(0, trailingRunLength - ElementaryAnchorLength + 1));
        for (var suffixLength = minimumSuffix;
             suffixLength <= maximumSuffix;
             suffixLength++)
        {
            var anchorStart = values.Length - ElementaryAnchorLength - suffixLength;
            var candidate = values.AsSpan(anchorStart, ElementaryAnchorLength);
            if (!IsDiscriminativeElementaryAnchor(candidate))
                continue;
            anchor = candidate.ToArray();
            suffix = suffixLength == 0
                ? []
                : values.AsSpan(anchorStart + ElementaryAnchorLength, suffixLength).ToArray();
            return;
        }
    }

    private static bool IsDiscriminativeElementaryAnchor(ReadOnlySpan<byte> value)
    {
        Span<int> counts = stackalloc int[256];
        var distinct = 0;
        var maximumCount = 0;
        foreach (var item in value)
        {
            if (counts[item]++ == 0)
                distinct++;
            maximumCount = Math.Max(maximumCount, counts[item]);
        }
        // 编码流边缘可能存在长串 0x00/0xFF stuffing；这种窗口即使扩大到 128 字节
        // 仍会在同一 PES 内反复命中。退回到更早的高熵窗口，并把中间已知字节作为
        // suffix 验证但不重复写入，避免“连续性修好、画面仍花”的假修复。
        return distinct >= 8 && maximumCount <= value.Length * 7 / 8;
    }

    private static ulong ComputeByteHash(ReadOnlySpan<byte> bytes)
    {
        ulong hash = 0;
        foreach (var value in bytes)
            hash = hash * ElementaryHashBase + value + 1UL;
        return hash;
    }

    private static ulong ComputePower(ulong value, int exponent)
    {
        ulong result = 1;
        for (var index = 0; index < exponent; index++)
            result *= value;
        return result;
    }

    private static void RemoveAtSwapBack<T>(List<T> values, int index)
    {
        var last = values.Count - 1;
        if (index != last)
            values[index] = values[last];
        values.RemoveAt(last);
    }

    private delegate void PacketHandler(ReadOnlySpan<byte> packet, long fileOffset);

    private sealed class ReferencePcrCollector(long syncOffset, TsCheckResult catalog)
    {
        private readonly Dictionary<int, PcrState> _states = [];
        private readonly HashSet<int> _pendingDiscontinuities = [];
        private readonly Dictionary<int, long> _damageOffsets = [];
        private readonly Dictionary<int, PcrContinuityState>? _independentPcrContinuity =
            CreateIndependentPcrContinuity(catalog);
        public Dictionary<int, List<TsTimelineRepairService.PcrSample>> Samples { get; } = [];

        private static Dictionary<int, PcrContinuityState>? CreateIndependentPcrContinuity(TsCheckResult catalog)
        {
            Dictionary<int, PcrContinuityState>? result = null;
            foreach (var program in catalog.Programs.Values)
            {
                var pid = program.PcrPid;
                if (pid is < 0 or >= 0x1FFF || result?.ContainsKey(pid) == true)
                    continue;
                var isMediaPid = false;
                foreach (var other in catalog.Programs.Values)
                    if (other.Streams.ContainsKey(pid))
                    {
                        isMediaPid = true;
                        break;
                    }
                if (!isMediaPid)
                    (result ??= []).TryAdd(pid, new PcrContinuityState());
            }
            return result;
        }

        public void MarkTransportDamage(int pid, long fileOffset)
        {
            _damageOffsets[pid] = fileOffset;
            foreach (var program in catalog.Programs.Values)
                if (program.Streams.ContainsKey(pid))
                    _damageOffsets[program.PcrPid] = fileOffset;
        }

        public void Process(ReadOnlySpan<byte> packet, TsPacketInfo info, long fileOffset)
        {
            // 独立 PCR PID 不属于媒体轨道，主扫描没有其 CC 状态。只为这些 PID 保存
            // 连续性基线，包含不携带 PCR 的负载包；普通媒体 PID 继续复用主扫描状态。
            if (_independentPcrContinuity is not null &&
                _independentPcrContinuity.TryGetValue(info.Pid, out var continuity))
            {
                if (info.TransportError || info.Discontinuity)
                    continuity.HasContinuity = false;
                if (!info.TransportError && info.HasPayload)
                {
                    if (continuity.HasContinuity &&
                        info.ContinuityCounter != ((continuity.LastCounter + 1) & 15))
                        MarkTransportDamage(info.Pid, fileOffset);
                    continuity.LastCounter = info.ContinuityCounter;
                    continuity.HasContinuity = true;
                }
            }
            if (info.TransportError || (packet[3] & 0x20) == 0)
                return;
            if (info.Discontinuity)
                _pendingDiscontinuities.Add(info.Pid);
            var adaptationLength = packet[4];
            if (adaptationLength < 7 || packet.Length < 12 || (packet[5] & 0x10) == 0)
                return;

            var raw = TsTimestampFieldCodec.ReadPcrBase(packet[6..11]);
            if (!_states.TryGetValue(info.Pid, out var state))
            {
                state = new PcrState();
                _states[info.Pid] = state;
                Samples[info.Pid] = [];
            }
            var unwrapped = TsTimestampFieldCodec.UnwrapTimestamp(
                raw, state.LastRaw, state.WrapOffset);
            state.LastRaw = raw;
            state.WrapOffset = unwrapped - raw;
            var packetIndex = Math.Max(0, (fileOffset - syncOffset) / PacketSize);
            Samples[info.Pid].Add(new TsTimelineRepairService.PcrSample(
                packetIndex, unwrapped, _pendingDiscontinuities.Remove(info.Pid) || info.Discontinuity,
                TsTimestampFieldCodec.ReadDecodeTimestamp90k(packet, unwrapped))
            {
                TransportDamage = _damageOffsets.TryGetValue(info.Pid, out var damagedOffset) &&
                                  damagedOffset > state.LastSampleOffset
            });
            state.LastSampleOffset = fileOffset;
        }

        private sealed class PcrState
        {
            public long LastRaw = long.MinValue;
            public long WrapOffset;
            public long LastSampleOffset = -1;
        }

        private sealed class PcrContinuityState
        {
            public bool HasContinuity;
            public int LastCounter;
        }
    }

    private sealed class ReferenceBroadcastClockCollector(
        List<TsBroadcastTimeAnchor> output,
        long syncOffset)
    {
        private const int MaxAnchors = 8_192;
        private readonly TsPsiSectionAssembler _assembler = new();
        private readonly Dictionary<int, DateTimeOffset> _lastAnchorTimes = [];
        private PendingBroadcastTime? _pending;
        private double _minimumIntervalSeconds = 0.5;
        private bool _hasContinuity;
        private int _lastContinuityCounter;

        public bool HasPending => _pending is not null;

        public void ProcessPacket(
            ReadOnlySpan<byte> packet,
            TsPacketInfo info,
            long fileOffset,
            IEnumerable<ReferenceTrackState> states)
        {
            if (info.TransportError)
            {
                _assembler.DiscardUntilPayloadStart();
                _hasContinuity = false;
                return;
            }
            var continuityBroken = info.Discontinuity;
            if (continuityBroken)
            {
                _assembler.DiscardUntilPayloadStart();
                _hasContinuity = false;
            }
            if (!info.HasPayload)
                return;

            if (_hasContinuity)
            {
                var expected = (_lastContinuityCounter + 1) & 0x0F;
                if (info.ContinuityCounter == _lastContinuityCounter)
                    return;
                if (info.ContinuityCounter != expected)
                {
                    _assembler.DiscardUntilPayloadStart();
                    continuityBroken = true;
                }
            }
            _hasContinuity = true;
            _lastContinuityCounter = info.ContinuityCounter;
            if (continuityBroken && !info.PayloadStart)
                return;

            _assembler.Push(packet[info.PayloadOffset..], info.PayloadStart, section =>
            {
                if (!TsDvbTimeTableParser.TryParseUtc(section, out var utcTime))
                    return;
                var packetIndex = Math.Max(0, (fileOffset - syncOffset) / PacketSize);
                if (AddAvailableProgramAnchors(utcTime, packetIndex, fileOffset, states) == 0)
                {
                    // 表可能先于首个音视频 PES 出现，延迟到取得节目 PTS 后再建立锚点。
                    _pending = new PendingBroadcastTime(utcTime, packetIndex, fileOffset);
                    return;
                }
                _pending = null;
            });
        }

        public void TryResolvePending(IEnumerable<ReferenceTrackState> states)
        {
            if (_pending is not { } pending)
                return;
            if (AddAvailableProgramAnchors(
                    pending.UtcTime, pending.PacketIndex, pending.FileOffset, states) > 0)
                _pending = null;
        }

        private int AddAvailableProgramAnchors(
            DateTimeOffset utcTime,
            long packetIndex,
            long fileOffset,
            IEnumerable<ReferenceTrackState> states)
        {
            var clocks = new Dictionary<int, (long Clock90k, long FileOffset, bool IsVideo)>();
            // 每个 program 都有独立的 STC/PTS 时钟域，不能用某个节目的 PTS 推算其他节目。
            foreach (var state in states)
            {
                var clock90k = state.CurrentPesPts90k;
                var clockOffset = state.CurrentPesPtsFileOffset;
                if (clock90k == long.MinValue || clockOffset < 0)
                    continue;
                var isVideo = TsStreamTypes.IsVideo(state.Track.StreamType);
                if (!clocks.TryGetValue(state.Track.ProgramNumber, out var current) ||
                    clockOffset > current.FileOffset ||
                    (clockOffset == current.FileOffset && isVideo && !current.IsVideo))
                {
                    clocks[state.Track.ProgramNumber] = (clock90k, clockOffset, isVideo);
                }
            }
            foreach (var pair in clocks)
                Add(utcTime, pair.Value.Clock90k, packetIndex, fileOffset, pair.Key);
            return clocks.Count;
        }

        private void Add(
            DateTimeOffset utcTime,
            long clock90k,
            long packetIndex,
            long fileOffset,
            int programNumber)
        {
            if (_lastAnchorTimes.TryGetValue(programNumber, out var lastTime) &&
                Math.Abs((utcTime - lastTime).TotalSeconds) < _minimumIntervalSeconds)
                return;
            _lastAnchorTimes[programNumber] = utcTime;
            if (output.Count >= MaxAnchors)
                Compact();
            output.Add(new TsBroadcastTimeAnchor(
                utcTime, clock90k, packetIndex, fileOffset, programNumber));
        }

        private void Compact()
        {
            // 超长录制才会触发；各节目分别保留首尾并隔点降采样，避免交错顺序偏向某个节目。
            var compacted = new List<TsBroadcastTimeAnchor>(output.Count / 2 + 32);
            foreach (var group in output.GroupBy(item => item.ProgramNumber))
            {
                var values = group.OrderBy(item => item.FileOffset).ToArray();
                if (values.Length <= 2)
                {
                    compacted.AddRange(values);
                    continue;
                }
                compacted.Add(values[0]);
                for (var index = 2; index < values.Length - 1; index += 2)
                    compacted.Add(values[index]);
                compacted.Add(values[^1]);
            }
            compacted.Sort((left, right) => left.FileOffset.CompareTo(right.FileOffset));
            output.Clear();
            output.AddRange(compacted);
            _minimumIntervalSeconds *= 2;
        }

        private readonly record struct PendingBroadcastTime(
            DateTimeOffset UtcTime,
            long PacketIndex,
            long FileOffset);
    }

    private sealed class ReferenceTrackState(
        TsRepairTrackAnalysis track,
        int pcrPid,
        TimelineTimestampNormalizer? timelineNormalizer)
    {
        private TimelineTimestampNormalizer? _timelineNormalizer = timelineNormalizer;
        public TsRepairTrackAnalysis Track { get; } = track;
        public int PcrPid { get; } = pcrPid;
        public Queue<ulong> RecentHashes { get; } = new(AnchorLength);
        public Queue<byte> RecentElementaryBytes { get; } = new(ElementaryAnchorLength);
        private readonly byte[] _elementarySample = new byte[ElementarySampleLength];
        public List<PendingGap> PendingGaps { get; } = [];
        public HashSet<ulong> SampleHashes { get; } = [];
        public Dictionary<ulong, long> SamplePts90k { get; } = [];
        private Dictionary<ulong, long> SamplePtsFileOffsets { get; } = [];
        public HashSet<ulong> ElementarySampleHashes { get; } = [];
        public long PayloadPacketCount;
        public long PacketRangeStartOffset = -1;
        public long LastPayloadPacketEndOffset = -1;
        public bool HasContinuity;
        public int LastContinuityCounter;
        public ulong LastPayloadHash;
        public TsRepairElementaryKind ElementaryKind { get; } = GetElementaryKind(track);
        public bool SupportsElementaryFallback => ElementaryKind != TsRepairElementaryKind.None;
        private AudioFrameTracker? ElementaryStructureTracker { get; } = CreateAudioFrameTracker(track);
        public int? ElementaryBytesUntilFrameEnd =>
            ElementaryStructureTracker?.BytesRemainingInConfirmedFrame;
        public bool HasPesLength { get; private set; }
        public int PesBytesRemaining { get; private set; }
        private int ElementaryBytesUntilSample { get; set; } = ElementarySampleLength;
        private readonly Queue<ReferencePesInfo> _recentGoodPes = new(PesRegionAnchorCount);
        private readonly List<ReferencePesInfo> _pendingRegionAfter = new(PesRegionClosingGoodPesCount);
        private ReferencePesInfo? _activePes;
        public ReferencePesInfo? ActivePes => _activePes;
        private ReferencePesRegionBuilder? _activePesRegion;
        private readonly List<ReferencePesInfo> _indexedVideoPes = [];
        private readonly Queue<ReferencePesInfo> _recentLargeGapPes = new(LargeGapAnchorCount);
        private readonly Queue<ReferencePesInfo> _recentIncidentPes = [];
        private readonly Queue<long> _recentPtsDeltas = new(LargeGapRecentDeltaCount);
        private readonly Queue<ReferencePesInfo> _recentDenseDamagePes =
            new(DenseDamageAnchorCount);
        private ReferencePesInfo? _previousCompletedPes;
        // 紧接在 _previousCompletedPes 之后开始的 PES 的 PTS，它自身不一定完整；未知时为 long.MinValue。
        private long _ptsAfterPreviousPes90k = long.MinValue;
        private DenseDamageRegionBuilder? _denseDamageRegion;
        private long _observedPacketCount;
        private readonly List<long> _pendingTransportErrorOffsets = [];
        private int _pendingTransportErrorExpectedCounter;
        private long _pendingTransportErrorPts90k = long.MinValue;
        private bool _hasPendingTransportError;
        private long _lastRawPts90k = long.MinValue;
        private long _ptsWrapOffset90k;
        private long _lastKnownPts90k = long.MinValue;
        private long _lastKnownPtsFileOffset = -1;
        private long _firstPtsFileOffset = -1;
        private long _lastPtsFileOffset = -1;

        public void ResetContinuity() => HasContinuity = false;
        public long CurrentPesPts90k => _activePes?.Pts90k ?? _lastKnownPts90k;
        public long CurrentPesPtsFileOffset => _activePes?.StartOffset ?? _lastKnownPtsFileOffset;
        public IReadOnlyList<ReferencePesInfo> IndexedVideoPes => _indexedVideoPes;
        public List<DetectedTrackLargeGap> LargeGapBoundaries { get; } = [];

        public void AddSamplePts(ulong hash, long fileOffset)
        {
            if (CurrentPesPts90k == long.MinValue || !SamplePts90k.TryAdd(hash, CurrentPesPts90k))
                return;
            SamplePtsFileOffsets[hash] = fileOffset;
        }

        public void ObservePacket() => _observedPacketCount++;

        public void RecordDenseDamage(
            ReadOnlySpan<byte> packet,
            long fileOffset,
            TsPacketInfo? parsedInfo)
        {
            var damagePts90k = CurrentPesPts90k;
            if (_denseDamageRegion is not null)
            {
                if (!_denseDamageRegion.CanExtend(fileOffset, damagePts90k))
                {
                    ResetDenseDamageAnchors(_denseDamageRegion.AfterAnchor);
                    _denseDamageRegion = null;
                }
                else
                {
                    _denseDamageRegion.AddSignal(fileOffset, damagePts90k);
                    return;
                }
            }

            if (_recentDenseDamagePes.Count != DenseDamageAnchorCount)
                return;

            var activePes = _activePes;
            long startOffset;
            long startPacketOrdinal;
            int startContinuityCounter;
            long firstPts90k;
            if (activePes is not null)
            {
                startOffset = activePes.StartOffset;
                startPacketOrdinal = activePes.StartPacketOrdinal;
                startContinuityCounter = activePes.StartContinuityCounter;
                firstPts90k = activePes.Pts90k;
            }
            else if (parsedInfo is { PayloadStart: true } info &&
                     TryReadPesStart(packet, info, out _, out var rawPts90k) &&
                     rawPts90k != long.MinValue)
            {
                startOffset = fileOffset;
                startPacketOrdinal = Math.Max(0, _observedPacketCount - 1);
                startContinuityCounter = info.ContinuityCounter;
                firstPts90k = TsTimestampFieldCodec.UnwrapTimestamp(
                    rawPts90k, _lastRawPts90k, _ptsWrapOffset90k);
                firstPts90k = _timelineNormalizer?.Normalize(firstPts90k, fileOffset) ?? firstPts90k;
            }
            else
            {
                return;
            }

            if (firstPts90k == long.MinValue)
                return;
            _denseDamageRegion = new DenseDamageRegionBuilder(
                startOffset,
                startPacketOrdinal,
                startContinuityCounter,
                firstPts90k,
                fileOffset,
                _recentDenseDamagePes.ToArray());
        }

        public void HandleDiscontinuity(long fileOffset)
        {
            if (_denseDamageRegion is null)
            {
                _recentDenseDamagePes.Clear();
                return;
            }

            if (!_denseDamageRegion.CanExtend(fileOffset, CurrentPesPts90k))
            {
                ResetDenseDamageAnchors(_denseDamageRegion.AfterAnchor);
                _denseDamageRegion = null;
                return;
            }

            // 显式 discontinuity 常被录制设备用于结束一次 I/O 故障后的 CC 异常。
            // 它会重置连续性状态，但不能丢掉此前已确认的密集损坏区域；保留前锚点，
            // 并把替换边界推进到该包，等待后续健康 PES 形成安全的后锚点。
            _denseDamageRegion.AdvanceBoundary(fileOffset, CurrentPesPts90k);
        }

        // 最近的带负载包与独立适配字段包，丢包时用来取得缺口之前的部分。
        private readonly (ulong Hash, long Offset, long Pts90k)[] _recentEdgePackets =
            new (ulong, long, long)[AnchorLength * 2];
        private readonly Queue<long> _recentEdgeAdaptationOffsets = new(AnchorLength * 2);
        private long _forgottenEdgeAdaptationOffset = -1;
        private int _recentEdgePacketCount;
        private TsRepairGapEdges? _openGapEdges;

        /// <summary>
        /// 取得缺口之前紧邻的包；之后的包由 <see cref="AddGapEdgePacket"/> 补齐。前面不足，
        /// 或其间的独立适配字段包多到没有全部记下时返回 null：漏掉的包会与补入的内容重复。
        /// </summary>
        public TsRepairGapEdges? BeginGapEdges()
        {
            TsRepairGapEdges? edges = null;
            if (_recentEdgePacketCount >= _recentEdgePackets.Length)
            {
                var ordered = Enumerable.Range(_recentEdgePacketCount, _recentEdgePackets.Length)
                    .Select(index => _recentEdgePackets[index % _recentEdgePackets.Length])
                    .ToArray();
                var outerBeforeOffset = ordered[AnchorLength - 1].Offset;
                if (_forgottenEdgeAdaptationOffset < outerBeforeOffset)
                {
                    edges = new TsRepairGapEdges(
                        ordered[..AnchorLength].Select(item => item.Hash).ToArray(),
                        ordered[AnchorLength - 1].Pts90k,
                        ordered[AnchorLength..].Select(item => item.Offset).ToList(),
                        _recentEdgeAdaptationOffsets.Where(offset => offset > outerBeforeOffset).ToList());
                }
            }
            ResetGapEdges();
            return _openGapEdges = edges;
        }

        public void AddGapEdgePacket(ulong hash, long fileOffset)
        {
            _recentEdgePackets[_recentEdgePacketCount % _recentEdgePackets.Length] = (hash, fileOffset, CurrentPesPts90k);
            // 写满后只在一个周期内循环，避免长录像溢出。
            if (++_recentEdgePacketCount == _recentEdgePackets.Length * 2)
                _recentEdgePacketCount = _recentEdgePackets.Length;
            if (_openGapEdges is not { } edges)
                return;
            if (edges.PacketOffsets.Count < AnchorLength * 2)
                edges.PacketOffsets.Add(fileOffset);
            else
            {
                if (edges.OuterAfterAnchor.Count == 0)
                    edges.OuterAfterOffset = fileOffset;
                edges.OuterAfterAnchor.Add(hash);
            }
            if (edges.IsComplete)
                _openGapEdges = null;
        }

        public void AddGapEdgeAdaptation(long fileOffset)
        {
            if (_recentEdgeAdaptationOffsets.Count == AnchorLength * 2)
                _forgottenEdgeAdaptationOffset = _recentEdgeAdaptationOffsets.Dequeue();
            _recentEdgeAdaptationOffsets.Enqueue(fileOffset);
            if (_openGapEdges is not { OuterAfterAnchor.Count: 0 } edges)
                return;
            if (edges.AdaptationOffsets.Count < AnchorLength * 4)
                edges.AdaptationOffsets.Add(fileOffset);
            else
                _openGapEdges = null;
        }

        /// <summary>附近另有丢包或坏包时，不能再证明两侧的包连续。</summary>
        public void ResetGapEdges()
        {
            _recentEdgePacketCount = 0;
            _recentEdgeAdaptationOffsets.Clear();
            _forgottenEdgeAdaptationOffset = -1;
            _openGapEdges = null;
        }

        private readonly List<TsRepairGap> _gapsAwaitingNextPes = [];

        public void ApplyTimelineNormalization(TsTimelineRepairAnalysis analysis, long syncOffset)
        {
            _timelineNormalizer = new TimelineTimestampNormalizer(analysis, PcrPid, syncOffset);
            if (_firstPtsFileOffset >= 0 && Track.FirstPts90k != long.MinValue)
                Track.FirstPts90k = _timelineNormalizer.Normalize(Track.FirstPts90k, _firstPtsFileOffset);
            if (_lastPtsFileOffset >= 0 && Track.LastPts90k != long.MinValue)
                Track.LastPts90k = _timelineNormalizer.Normalize(Track.LastPts90k, _lastPtsFileOffset);

            foreach (var hash in SamplePts90k.Keys.ToArray())
            {
                if (SamplePtsFileOffsets.TryGetValue(hash, out var fileOffset))
                    SamplePts90k[hash] = _timelineNormalizer.Normalize(SamplePts90k[hash], fileOffset);
            }
            foreach (var gap in Track.Gaps)
            {
                if (gap.ReferencePts90k != long.MinValue)
                    gap.ReferencePts90k = _timelineNormalizer.Normalize(
                        gap.ReferencePts90k, gap.ReferenceInsertOffset);
                if (gap.Edges is { } edges && edges.OuterBeforePts90k != long.MinValue)
                    edges.OuterBeforePts90k = _timelineNormalizer.Normalize(
                        edges.OuterBeforePts90k, gap.ReferenceInsertOffset);
            }
            foreach (var region in Track.PesRegions)
            {
                var offsets = region.ReferencePtsFileOffsets;
                for (var index = 0; index < region.ReferencePts90k.Length; index++)
                {
                    if (region.ReferencePts90k[index] == long.MinValue || index >= offsets.Length)
                        continue;
                    region.ReferencePts90k[index] = _timelineNormalizer.Normalize(
                        region.ReferencePts90k[index], offsets[index]);
                }
                if (region.ReferencePts90k.Length > 0)
                {
                    region.ReferenceFirstPts90k = region.ReferencePts90k[0];
                    region.ReferenceLastPts90k = region.ReferencePts90k[^1];
                }
            }
            foreach (var pes in _indexedVideoPes)
            {
                if (pes.Pts90k != long.MinValue)
                    pes.Pts90k = _timelineNormalizer.Normalize(pes.Pts90k, pes.StartOffset);
            }
        }

        public void AddTransportError(long fileOffset, int continuityCounter, bool hasPayload)
        {
            if (!hasPayload)
                return;
            if (!_hasPendingTransportError)
            {
                if (RecentHashes.Count != AnchorLength ||
                    Track.Gaps.Count + PendingGaps.Count >= MaxReferenceGaps)
                {
                    ResetAnchors();
                    return;
                }
                _pendingTransportErrorExpectedCounter = HasContinuity
                    ? (LastContinuityCounter + 1) & 0x0F
                    : continuityCounter;
                _pendingTransportErrorPts90k = CurrentPesPts90k;
                _hasPendingTransportError = true;
            }
            _pendingTransportErrorOffsets.Add(fileOffset);
            InvalidatePesLength();
            ResetElementarySampleWindow();
            InvalidateElementaryStructure();
        }

        public bool TryCompleteTransportError(int nextContinuityCounter)
        {
            if (!_hasPendingTransportError)
                return false;

            var replacementPacketModulo =
                (nextContinuityCounter - _pendingTransportErrorExpectedCounter + 16) & 0x0F;
            if (replacementPacketModulo != 0 || _pendingTransportErrorOffsets.Count >= 16)
            {
                byte[]? beforeElementaryAnchor = null;
                byte[]? beforeElementarySuffix = null;
                var beforeElementaryRepeatedSuffixLength = 0;
                byte beforeElementaryRepeatedSuffixByte = 0;
                if (Track.Gaps.Count + PendingGaps.Count < MaxElementaryRepairGapsPerMapping)
                {
                    TryCreateBeforeElementaryAnchor(
                        RecentElementaryBytes,
                        out beforeElementaryAnchor,
                        out beforeElementarySuffix,
                        out beforeElementaryRepeatedSuffixLength,
                        out beforeElementaryRepeatedSuffixByte);
                }
                PendingGaps.Add(new PendingGap(
                    Track.ReferencePid,
                    _pendingTransportErrorOffsets[0],
                    _pendingTransportErrorExpectedCounter,
                    replacementPacketModulo,
                    _pendingTransportErrorPts90k,
                    RecentHashes.ToArray(),
                    beforeElementaryAnchor,
                    beforeElementarySuffix,
                    beforeElementaryRepeatedSuffixLength,
                    beforeElementaryRepeatedSuffixByte,
                    null,
                    null,
                    ElementaryKind,
                    _pendingTransportErrorOffsets.ToArray()));
            }
            _pendingTransportErrorOffsets.Clear();
            _pendingTransportErrorPts90k = long.MinValue;
            _hasPendingTransportError = false;
            return true;
        }

        /// <summary>最近的 PES 开头之前，该轨道的带负载包数。</summary>
        public long PesStartPacketCount { get; private set; }

        /// <summary>填充数据、静音等重复内容的包锚点不能证明补入的位置和长度，记下随后首个 PES 供核对。</summary>
        public void AwaitNextPes(TsRepairGap gap)
        {
            if (gap.ReferenceOriginalPts90k != long.MinValue)
                _gapsAwaitingNextPes.Add(gap);
        }

        public void ProcessPes(
            ReadOnlySpan<byte> packet, TsPacketInfo info, long fileOffset, ReadOnlySpan<byte> elementaryPayload)
        {
            if (info.PayloadStart)
            {
                FinishPes(fileOffset);
                if (!TryReadPesStart(packet, info, out var expectedLength, out var rawPts90k))
                    return;
                var pts90k = TsTimestampFieldCodec.UnwrapTimestamp(
                    rawPts90k, ref _lastRawPts90k, ref _ptsWrapOffset90k);
                if (pts90k != long.MinValue)
                {
                    foreach (var gap in _gapsAwaitingNextPes)
                    {
                        gap.NextPesDistance90k = TsTimelineRepairService.Difference(pts90k, gap.ReferenceOriginalPts90k);
                        gap.NextPesPacketDistance = Track.PayloadPacketCount - gap.PrecedingPayloadPacketCount;
                    }
                    _gapsAwaitingNextPes.Clear();
                    pts90k = _timelineNormalizer?.Normalize(pts90k, fileOffset) ?? pts90k;
                    if (_previousCompletedPes?.EndOffset == fileOffset)
                        _ptsAfterPreviousPes90k = pts90k;
                    _lastKnownPts90k = pts90k;
                    _lastKnownPtsFileOffset = fileOffset;
                    if (pts90k < Track.FirstPts90k)
                    {
                        Track.FirstPts90k = pts90k;
                        _firstPtsFileOffset = fileOffset;
                    }
                    if (pts90k > Track.LastPts90k)
                    {
                        Track.LastPts90k = pts90k;
                        _lastPtsFileOffset = fileOffset;
                    }
                }
                PesStartPacketCount = Track.PayloadPacketCount;
                _activePes = new ReferencePesInfo(
                    fileOffset, info.ContinuityCounter, expectedLength, pts90k,
                    Math.Max(0, _observedPacketCount - 1));
            }
            if (_activePes is null)
                return;
            _activePes.PacketCount++;
            if (!info.HasPayload)
                return;
            _activePes.ActualLength += PacketSize - info.PayloadOffset;
            _activePes.ElementaryLength += elementaryPayload.Length;
            _activePes.Hash = ComputePesHash(_activePes.Hash, elementaryPayload);
        }

        public void DiscardPes() => _activePes = null;

        public void CompletePesRegions()
        {
            FinishPes(long.MaxValue);
            // 文件尾没有完整的后锚点，不生成替换窗口，避免把自然截断当成可修复区域。
            _activePesRegion = null;
            _pendingRegionAfter.Clear();
            _denseDamageRegion = null;
        }

        private void FinishPes(long endOffset)
        {
            var pes = _activePes;
            _activePes = null;
            if (pes is null)
                return;
            pes.EndOffset = endOffset;
            pes.Signature = CreatePesSignature(pes.Hash, pes.ElementaryLength);
            pes.IsMismatch = pes.ExpectedLength > 0 && pes.ActualLength != pes.ExpectedLength;
            ProcessDenseDamagePes(pes);
            DetectLargeGap(pes);

            // H.264/H.265 广播流通常把 PES_packet_length 写成 0，无法靠 PES 长度判断损坏。
            // 多源修复模式下仅保存紧凑的 PES/ES 指纹索引，供同节目音频异常时间窗关联；
            // 普通快速检查不会建立这份索引，也不会承担额外内存成本。
            if (ElementaryKind is TsRepairElementaryKind.H264 or TsRepairElementaryKind.H265 &&
                _indexedVideoPes.Count < MaxIndexedVideoPes && pes.Pts90k != long.MinValue)
            {
                _indexedVideoPes.Add(pes);
            }

            if (pes.IsMismatch)
            {
                if (_activePesRegion is null && _recentGoodPes.Count == PesRegionAnchorCount &&
                    Track.PesRegions.Count < MaxPesRegionsPerTrack)
                {
                    _activePesRegion = new ReferencePesRegionBuilder(
                        Track.ReferencePid, _recentGoodPes.ToArray());
                }
                _activePesRegion?.AddMismatch(pes);
                _pendingRegionAfter.Clear();
                return;
            }

            if (_activePesRegion is not null)
            {
                _pendingRegionAfter.Add(pes);
                if (_pendingRegionAfter.Count == PesRegionClosingGoodPesCount)
                {
                    Track.PesRegions.Add(_activePesRegion.Build(_pendingRegionAfter));
                    _activePesRegion = null;
                    _recentGoodPes.Clear();
                    foreach (var item in _pendingRegionAfter.TakeLast(PesRegionAnchorCount))
                        _recentGoodPes.Enqueue(item);
                    _pendingRegionAfter.Clear();
                }
                return;
            }

            if (_recentGoodPes.Count == PesRegionAnchorCount)
                _recentGoodPes.Dequeue();
            _recentGoodPes.Enqueue(pes);
        }

        private void ProcessDenseDamagePes(ReferencePesInfo pes)
        {
            var region = _denseDamageRegion;
            if (region is null)
            {
                if (!pes.IsMismatch)
                    EnqueueDenseDamageAnchor(pes);
                return;
            }

            if (pes.IsMismatch || pes.StartOffset <= region.LastDamageOffset)
                return;

            region.AfterAnchor.Add(pes);
            if (region.AfterAnchor.Count < DenseDamageAnchorCount)
                return;

            // 只有错误密度、时间范围和两端完整 PES 锚点都满足时才升级为整段替换。
            // 不足三个信号的普通小缺口仍交给原有逐包/ES 修复路径。
            TryBuildDenseDamageRegion(region);
            ResetDenseDamageAnchors(region.AfterAnchor);
            _denseDamageRegion = null;
        }

        private void TryBuildDenseDamageRegion(DenseDamageRegionBuilder builder)
        {
            if (builder.SignalCount < DenseDamageMinimumSignals ||
                builder.BeforeAnchor.Length != DenseDamageAnchorCount ||
                builder.AfterAnchor.Count != DenseDamageAnchorCount ||
                Track.PesRegions.Count >= MaxPesRegionsPerTrack)
            {
                return;
            }

            var firstAfter = builder.AfterAnchor[0];
            var packetCount64 = firstAfter.StartPacketOrdinal - builder.StartPacketOrdinal;
            if (packetCount64 <= 0 || packetCount64 > MaxVideoPesRegionPackets ||
                firstAfter.StartOffset <= builder.StartOffset ||
                firstAfter.Pts90k == long.MinValue)
            {
                return;
            }

            var nominalDelta90k = EstimateDenseDamagePesDelta(
                builder.BeforeAnchor, builder.AfterAnchor);
            // DVB 字幕等稀疏流的 PES 间隔可能超过一秒。优先用前后健康 PES 的
            // 中位间隔推算替换区间末端；无法估算时退回最后一个损坏包所在的 PTS。
            var lastPts90k = nominalDelta90k > 0
                ? firstAfter.Pts90k - nominalDelta90k
                : builder.LastDamagePts90k;
            if (lastPts90k < builder.FirstPts90k ||
                lastPts90k - builder.FirstPts90k > DenseDamageMaximumSpan90k)
            {
                return;
            }

            if (Track.PesRegions.Any(item =>
                    item.ReferenceStartOffset < firstAfter.StartOffset &&
                    item.ReferenceEndOffset > builder.StartOffset))
            {
                return;
            }

            Track.PesRegions.Add(new TsRepairPesRegion
            {
                ReferencePid = Track.ReferencePid,
                ReferenceStartOffset = builder.StartOffset,
                ReferenceEndOffset = firstAfter.StartOffset,
                ReferenceStartContinuityCounter = builder.StartContinuityCounter,
                ReferencePacketCount = (int)packetCount64,
                ReferenceFirstPts90k = builder.FirstPts90k,
                ReferenceLastPts90k = lastPts90k,
                ReferencePts90k = [builder.FirstPts90k, lastPts90k],
                ReferencePtsFileOffsets = [builder.StartOffset, firstAfter.StartOffset],
                MismatchCount = builder.SignalCount,
                Reason = TsRepairPesRegionReason.DenseTransportDamage,
                BeforeAnchor = builder.BeforeAnchor.Select(item => item.Signature).ToArray(),
                ReferenceSignatures = [],
                AfterAnchor = builder.AfterAnchor.Select(item => item.Signature).ToArray()
            });

            // 该范围已由一个更强的前后 PES 锚点区域覆盖，移除内部零散缺口，防止
            // 输出计划先插包再跳过整段替换，也让摘要按一次真实事故而非几十次跳号计数。
            Track.Gaps.RemoveAll(item =>
                item.ReferenceInsertOffset >= builder.StartOffset &&
                item.ReferenceInsertOffset < firstAfter.StartOffset);
        }

        private static long EstimateDenseDamagePesDelta(
            IReadOnlyList<ReferencePesInfo> before,
            IReadOnlyList<ReferencePesInfo> after)
        {
            var deltas = new List<long>(before.Count + after.Count);
            AddPositivePesDeltas(before, deltas);
            AddPositivePesDeltas(after, deltas);
            if (deltas.Count == 0)
                return 0;
            deltas.Sort();
            return deltas[deltas.Count / 2];
        }

        private static void AddPositivePesDeltas(
            IReadOnlyList<ReferencePesInfo> values,
            ICollection<long> output)
        {
            for (var index = 1; index < values.Count; index++)
            {
                var delta = values[index].Pts90k - values[index - 1].Pts90k;
                if (delta > 0 && delta <= DenseDamageMaximumSpan90k)
                    output.Add(delta);
            }
        }

        private void EnqueueDenseDamageAnchor(ReferencePesInfo pes)
        {
            if (pes.Pts90k == long.MinValue)
                return;
            if (_recentDenseDamagePes.Count == DenseDamageAnchorCount)
                _recentDenseDamagePes.Dequeue();
            _recentDenseDamagePes.Enqueue(pes);
        }

        private void ResetDenseDamageAnchors(IEnumerable<ReferencePesInfo> values)
        {
            _recentDenseDamagePes.Clear();
            foreach (var value in values.TakeLast(DenseDamageAnchorCount))
                EnqueueDenseDamageAnchor(value);
        }

        private void DetectLargeGap(ReferencePesInfo pes)
        {
            // 已发现的缺口只继续收集少量后锚点，不为整份文件建立新的 PES 索引。
            foreach (var boundary in LargeGapBoundaries)
            {
                if (boundary.AfterAnchor.Count >= LargeGapAnchorCount)
                    continue;
                if (pes.StartOffset != boundary.AfterAnchorEndOffset && pes.Pts90k != long.MinValue &&
                    pes.Pts90k > boundary.ReferenceMissingStartPts90k &&
                    pes.Pts90k - boundary.DetectedAfterPts90k <= LargeGapMaximumExpansion90k)
                {
                    // 缺口之后紧接着又有丢包，辅助源里找不到这样的连续 PES；把终点移到丢包之后，两处一起替换。
                    boundary.AfterAnchor.Clear();
                    boundary.ReferenceAfterPts90k = pes.Pts90k;
                    boundary.ReferenceAfterOffset = pes.StartOffset;
                    boundary.ReferenceAfterContinuityCounter = pes.StartContinuityCounter;
                }
                boundary.AfterAnchor.Add(pes.Signature);
                boundary.AfterAnchorEndOffset = pes.EndOffset;
            }

            var previous = _previousCompletedPes;
            var ptsAfterPrevious90k = _ptsAfterPreviousPes90k;
            _previousCompletedPes = pes;
            _ptsAfterPreviousPes90k = long.MinValue;
            if (previous is null || previous.Pts90k == long.MinValue ||
                pes.Pts90k == long.MinValue)
            {
                AddRecentLargeGapPes(pes);
                AddRecentIncidentPes(pes);
                return;
            }

            var delta90k = pes.Pts90k - previous.Pts90k;
            if (delta90k <= 0 || delta90k > MaximumLargeGap90k)
            {
                AddRecentLargeGapPes(pes);
                AddRecentIncidentPes(pes);
                return;
            }

            // 正常音视频 PES 间隔远小于一秒。先做常量时间快速判断，只有真正可疑的
            // 跳变才计算滚动中位数，避免默认扫描路径反复排序和产生临时数组。
            if (delta90k > MinimumLargeGap90k &&
                _recentPtsDeltas.Count >= 4 &&
                _recentLargeGapPes.Count == LargeGapAnchorCount &&
                LargeGapBoundaries.Count < MaxLargeGapsPerTrack)
            {
                var ordered = _recentPtsDeltas.Order().ToArray();
                var nominalDelta90k = ordered[ordered.Length / 2];
                var threshold90k = Math.Max(MinimumLargeGap90k, nominalDelta90k * 4);
                if (delta90k > threshold90k)
                {
                    // 丢失的包数是 16 的倍数时计数仍然连续，缺口两侧的两个半截 PES 会被当成一个完整 PES。
                    // 紧接着的 PES 时间已经跳走，就说明缺口落在前一个 PES 里。
                    var previousIsDamaged = ptsAfterPrevious90k > previous.Pts90k + MinimumLargeGap90k;
                    var beforeAnchor = FindBeforeAnchor(previous, previousIsDamaged) ?? _recentLargeGapPes.ToArray();
                    var precedingPes = beforeAnchor[^1];
                    // 大段内容缺失只保存前后 PTS 和一个参考包边界；即使默认不开启匹配，
                    // 长文件也不会因此建立逐包索引或显著增加常驻内存。
                    LargeGapBoundaries.Add(new DetectedTrackLargeGap
                    {
                        ReferenceBeforePts90k = precedingPes.Pts90k,
                        ReferenceBeforeOffset = precedingPes.StartOffset,
                        ReferenceMissingStartPts90k = precedingPes.Pts90k + nominalDelta90k,
                        ReferenceAfterPts90k = pes.Pts90k,
                        DetectedAfterPts90k = pes.Pts90k,
                        ReferenceAfterOffset = pes.StartOffset,
                        ReferenceAfterContinuityCounter = pes.StartContinuityCounter,
                        BeforeAnchor = beforeAnchor.Select(item => item.Signature).ToArray(),
                        AfterAnchor = [pes.Signature],
                        AfterAnchorEndOffset = pes.EndOffset,
                        PrecedingPes = precedingPes,
                        IncidentHistory = LargeGapBoundaries.Count <
                                          MaxLargeGapIncidentSnapshotsPerTrack
                            ? _recentIncidentPes.ToArray()
                            : []
                    });
                    AddRecentLargeGapPes(pes);
                    AddRecentIncidentPes(pes);
                    return;
                }
            }

            if (delta90k <= MinimumLargeGap90k)
            {
                if (_recentPtsDeltas.Count == LargeGapRecentDeltaCount)
                    _recentPtsDeltas.Dequeue();
                _recentPtsDeltas.Enqueue(delta90k);
            }
            AddRecentLargeGapPes(pes);
            AddRecentIncidentPes(pes);
        }

        /// <summary>
        /// 缺口之前最近的一组连续完好的 PES；附近没有时为 null。紧邻缺口处另有丢包时，辅助源里找不到跨过它的几个 PES。
        /// </summary>
        private ReferencePesInfo[]? FindBeforeAnchor(ReferencePesInfo previous, bool previousIsDamaged)
        {
            var anchor = new List<ReferencePesInfo>(LargeGapAnchorCount);
            foreach (var pes in _recentIncidentPes.Reverse())
            {
                if (previous.Pts90k - pes.Pts90k > LargeGapMaximumExpansion90k)
                    return null;
                if (pes == previous && previousIsDamaged)
                    continue;
                if (anchor.Count > 0 && pes.EndOffset != anchor[^1].StartOffset)
                    anchor.Clear();
                anchor.Add(pes);
                if (anchor.Count < LargeGapAnchorCount)
                    continue;
                anchor.Reverse();
                return [.. anchor];
            }
            return null;
        }

        private void AddRecentLargeGapPes(ReferencePesInfo pes)
        {
            if (_recentLargeGapPes.Count == LargeGapAnchorCount)
                _recentLargeGapPes.Dequeue();
            _recentLargeGapPes.Enqueue(pes);
        }

        private void AddRecentIncidentPes(ReferencePesInfo pes)
        {
            if (pes.Pts90k == long.MinValue)
                return;
            // 时间戳重置时，旧时间轴上的 PES 已不能作为当前缺口起点；同时用数量
            // 上限兜底，避免异常时间戳令 60 秒淘汰条件长期失效并持续占用内存。
            if (_recentIncidentPes.Count > 0 &&
                pes.Pts90k + LargeGapIncidentHistoryWindow90k < _recentIncidentPes.Peek().Pts90k)
            {
                _recentIncidentPes.Clear();
            }
            _recentIncidentPes.Enqueue(pes);
            while (_recentIncidentPes.Count > MaxLargeGapIncidentHistoryPesPerTrack ||
                   (_recentIncidentPes.Count > 0 &&
                    pes.Pts90k - _recentIncidentPes.Peek().Pts90k >
                    LargeGapIncidentHistoryWindow90k))
            {
                _recentIncidentPes.Dequeue();
            }
        }

        public void TryAddCorrelatedVideoRegion(long startPts90k, long endPts90k)
        {
            if (_indexedVideoPes.Count < VideoPesRegionAnchorCount * 2 + 1 ||
                Track.PesRegions.Count >= MaxPesRegionsPerTrack)
            {
                return;
            }

            var first = _indexedVideoPes.FindIndex(item => item.Pts90k >= startPts90k);
            if (first < VideoPesRegionAnchorCount)
                return;
            var last = _indexedVideoPes.FindLastIndex(item => item.Pts90k <= endPts90k);
            if (last < first || last + VideoPesRegionAnchorCount >= _indexedVideoPes.Count)
                return;

            // 相邻音轨往往同时报告同一录制故障。窗口合并后若仍与既有视频区域重叠，
            // 扩大既有区域会破坏已生成锚点，因此直接保留先生成的完整区域。
            if (Track.PesRegions.Any(item =>
                    item.ReferenceStartOffset < _indexedVideoPes[last + 1].StartOffset &&
                    item.ReferenceEndOffset > _indexedVideoPes[first].StartOffset))
            {
                return;
            }

            var values = _indexedVideoPes.GetRange(first, last - first + 1);
            var packetCount = values.Sum(item => item.PacketCount);
            if (packetCount <= 0 || packetCount > MaxVideoPesRegionPackets)
                return;
            Track.PesRegions.Add(new TsRepairPesRegion
            {
                ReferencePid = Track.ReferencePid,
                ReferenceStartOffset = values[0].StartOffset,
                ReferenceEndOffset = _indexedVideoPes[last + 1].StartOffset,
                ReferenceStartContinuityCounter = values[0].StartContinuityCounter,
                ReferencePacketCount = packetCount,
                ReferenceFirstPts90k = values[0].Pts90k,
                ReferenceLastPts90k = values[^1].Pts90k,
                ReferencePts90k = values.Select(item => item.Pts90k).ToArray(),
                ReferencePtsFileOffsets = values.Select(item => item.StartOffset).ToArray(),
                MismatchCount = 0,
                Reason = TsRepairPesRegionReason.CorrelatedVideoElementaryMismatch,
                BeforeAnchor = _indexedVideoPes.GetRange(
                        first - VideoPesRegionAnchorCount, VideoPesRegionAnchorCount)
                    .Select(item => item.Signature).ToArray(),
                ReferenceSignatures = values.Select(item => item.Signature).ToArray(),
                AfterAnchor = _indexedVideoPes.GetRange(last + 1, VideoPesRegionAnchorCount)
                    .Select(item => item.Signature).ToArray(),
                ReferencePesStartOffsets = values.Select(item => item.StartOffset).ToArray(),
                ReferencePesEndOffsets = values.Select(item => item.EndOffset).ToArray(),
                ReferencePesStartContinuityCounters = values.Select(item => item.StartContinuityCounter).ToArray(),
                ReferencePesPacketCounts = values.Select(item => item.PacketCount).ToArray()
            });
        }

        public void UpdatePesLength(ReadOnlySpan<byte> packet, TsPacketInfo info)
        {
            var payloadLength = PacketSize - info.PayloadOffset;
            if (info.PayloadStart)
            {
                var payload = packet[info.PayloadOffset..];
                if (payload.Length < 6 || payload[0] != 0 || payload[1] != 0 || payload[2] != 1)
                {
                    InvalidatePesLength();
                    return;
                }
                var pesPacketLength = (payload[4] << 8) | payload[5];
                if (pesPacketLength == 0)
                {
                    InvalidatePesLength();
                    return;
                }
                PesBytesRemaining = 6 + pesPacketLength - payloadLength;
                HasPesLength = PesBytesRemaining > 0;
                return;
            }
            if (!HasPesLength)
                return;
            PesBytesRemaining -= payloadLength;
            if (PesBytesRemaining <= 0)
                InvalidatePesLength();
        }

        public void InvalidatePesLength()
        {
            HasPesLength = false;
            PesBytesRemaining = 0;
        }

        public void ProcessElementarySamples(ReadOnlySpan<byte> payload)
        {
            if (!SupportsElementaryFallback || ElementarySampleHashes.Count >= MaxElementarySamples)
                return;
            while (!payload.IsEmpty && ElementarySampleHashes.Count < MaxElementarySamples)
            {
                if (ElementaryBytesUntilSample > ElementarySampleLength)
                {
                    var skip = Math.Min(
                        payload.Length, ElementaryBytesUntilSample - ElementarySampleLength);
                    ElementaryBytesUntilSample -= skip;
                    payload = payload[skip..];
                    continue;
                }

                var sampleOffset = ElementarySampleLength - ElementaryBytesUntilSample;
                var copyLength = Math.Min(payload.Length, ElementaryBytesUntilSample);
                payload[..copyLength].CopyTo(_elementarySample.AsSpan(sampleOffset));
                payload = payload[copyLength..];
                ElementaryBytesUntilSample -= copyLength;
                if (ElementaryBytesUntilSample > 0)
                    continue;

                ElementarySampleHashes.Add(ComputeByteHash(_elementarySample));
                ElementaryBytesUntilSample = IsAudioElementaryKind(ElementaryKind)
                    ? AudioElementarySampleInterval
                    : VideoElementarySampleInterval;
            }
        }

        public void ResetElementarySampleWindow()
        {
            ElementaryBytesUntilSample = ElementarySampleLength;
        }

        public void ProcessElementaryStructure(ReadOnlySpan<byte> payload) =>
            ElementaryStructureTracker?.Process(payload);

        public void InvalidateElementaryStructure() => ElementaryStructureTracker?.Reset();

        public void ResetAnchors()
        {
            RecentHashes.Clear();
            RecentElementaryBytes.Clear();
            PendingGaps.Clear();
            InvalidatePesLength();
            ResetElementarySampleWindow();
            InvalidateElementaryStructure();
            DiscardPes();
            _recentGoodPes.Clear();
            _pendingRegionAfter.Clear();
            _activePesRegion = null;
            _pendingTransportErrorOffsets.Clear();
            _pendingTransportErrorPts90k = long.MinValue;
            _hasPendingTransportError = false;
            _lastRawPts90k = long.MinValue;
            _ptsWrapOffset90k = 0;
            _lastKnownPts90k = long.MinValue;
            _lastKnownPtsFileOffset = -1;
            _previousCompletedPes = null;
            _recentLargeGapPes.Clear();
            _recentIncidentPes.Clear();
            _recentPtsDeltas.Clear();
        }
    }

    private sealed class DenseDamageRegionBuilder(
        long startOffset,
        long startPacketOrdinal,
        int startContinuityCounter,
        long firstPts90k,
        long firstDamageOffset,
        ReferencePesInfo[] beforeAnchor)
    {
        public long StartOffset { get; } = startOffset;
        public long StartPacketOrdinal { get; } = startPacketOrdinal;
        public int StartContinuityCounter { get; } = startContinuityCounter;
        public long FirstPts90k { get; } = firstPts90k;
        public long LastDamageOffset { get; private set; } = firstDamageOffset;
        public long LastDamagePts90k { get; private set; } = firstPts90k;
        public int SignalCount { get; private set; } = 1;
        public ReferencePesInfo[] BeforeAnchor { get; } = beforeAnchor;
        public List<ReferencePesInfo> AfterAnchor { get; } = [];

        public bool CanExtend(long fileOffset, long pts90k)
        {
            if (fileOffset < LastDamageOffset ||
                fileOffset - StartOffset > DenseDamageMaximumSpanBytes)
            {
                return false;
            }
            return pts90k == long.MinValue ||
                   Math.Abs(pts90k - FirstPts90k) <= DenseDamageMaximumSpan90k;
        }

        public void AddSignal(long fileOffset, long pts90k)
        {
            LastDamageOffset = Math.Max(LastDamageOffset, fileOffset);
            if (pts90k != long.MinValue)
                LastDamagePts90k = pts90k;
            SignalCount++;
            AfterAnchor.Clear();
        }

        public void AdvanceBoundary(long fileOffset, long pts90k)
        {
            if (CanExtend(fileOffset, pts90k))
            {
                LastDamageOffset = Math.Max(LastDamageOffset, fileOffset);
                if (pts90k != long.MinValue)
                    LastDamagePts90k = pts90k;
            }
            AfterAnchor.Clear();
        }
    }

    private sealed class DetectedTrackLargeGap
    {
        public required long ReferenceBeforePts90k { get; set; }
        public required long ReferenceBeforeOffset { get; init; }
        public required long ReferenceMissingStartPts90k { get; set; }
        public required long ReferenceAfterPts90k { get; set; }
        public required long ReferenceAfterOffset { get; set; }
        public required int ReferenceAfterContinuityCounter { get; set; }
        /// <summary>缺口之后首个完整 PES 的 PTS；紧接着还有丢包时，它早于 <see cref="ReferenceAfterPts90k"/>。</summary>
        public required long DetectedAfterPts90k { get; init; }
        public required TsRepairPesSignature[] BeforeAnchor { get; init; }
        public required List<TsRepairPesSignature> AfterAnchor { get; init; }
        /// <summary><see cref="AfterAnchor"/> 目前最后一个 PES 的结束位置。</summary>
        public required long AfterAnchorEndOffset { get; set; }
        /// <summary>缺口前最后一个完好的 PES，即 <see cref="BeforeAnchor"/> 的最后一个。</summary>
        public required ReferencePesInfo PrecedingPes { get; init; }
        public required ReferencePesInfo[] IncidentHistory { get; init; }
    }

    private sealed class ReferencePesInfo(
        long startOffset,
        int startContinuityCounter,
        int expectedLength,
        long pts90k,
        long startPacketOrdinal)
    {
        public long StartOffset { get; } = startOffset;
        public long StartPacketOrdinal { get; } = startPacketOrdinal;
        public long EndOffset { get; set; }
        public int StartContinuityCounter { get; } = startContinuityCounter;
        public int ExpectedLength { get; } = expectedLength;
        public int ActualLength { get; set; }
        public int PacketCount { get; set; }
        public long Pts90k { get; set; } = pts90k;
        public ulong Hash { get; set; } = PesHashInitialValue;
        public int ElementaryLength { get; set; }
        public TsRepairPesSignature Signature { get; set; }
        public bool IsMismatch { get; set; }
    }

    private sealed class ReferencePesRegionBuilder(int pid, ReferencePesInfo[] beforeAnchor)
    {
        private int _mismatchCount;
        private int _mismatchPacketCount;
        private ReferencePesInfo? _firstMismatch;
        private ReferencePesInfo? _lastMismatch;

        public void AddMismatch(ReferencePesInfo pes)
        {
            _firstMismatch ??= pes;
            _lastMismatch = pes;
            _mismatchCount++;
            _mismatchPacketCount += pes.PacketCount;
        }

        public TsRepairPesRegion Build(IReadOnlyList<ReferencePesInfo> afterAnchor)
        {
            var first = _firstMismatch!;
            var anchorStart = afterAnchor.Count - PesRegionAnchorCount;
            var lastReplacement = afterAnchor[anchorStart - 1];
            return new TsRepairPesRegion
            {
                ReferencePid = pid,
                ReferenceStartOffset = first.StartOffset,
                ReferenceEndOffset = afterAnchor[anchorStart].StartOffset,
                ReferenceStartContinuityCounter = first.StartContinuityCounter,
                ReferencePacketCount = _mismatchPacketCount +
                                       afterAnchor.Take(anchorStart).Sum(item => item.PacketCount),
                ReferenceFirstPts90k = first.Pts90k,
                ReferenceLastPts90k = lastReplacement.Pts90k,
                ReferencePts90k = new[] { first }
                    .Concat(afterAnchor.Take(anchorStart))
                    .Select(item => item.Pts90k).ToArray(),
                ReferencePtsFileOffsets = new[] { first }
                    .Concat(afterAnchor.Take(anchorStart))
                    .Select(item => item.StartOffset).ToArray(),
                MismatchCount = _mismatchCount,
                Reason = TsRepairPesRegionReason.PesSizeMismatch,
                BeforeAnchor = beforeAnchor.Select(item => item.Signature).ToArray(),
                ReferenceSignatures = new[] { first }
                    .Concat(afterAnchor.Take(anchorStart))
                    .Select(item => item.Signature).ToArray(),
                AfterAnchor = afterAnchor.Skip(anchorStart).Select(item => item.Signature).ToArray()
            };
        }
    }

    private sealed class PendingGap(
        int pid,
        long insertOffset,
        int expectedCounter,
        int missingModulo,
        long referencePts90k,
        ulong[] beforeHashes,
        byte[]? beforeElementaryAnchor,
        byte[]? beforeElementarySuffix,
        int beforeElementaryRepeatedSuffixLength,
        byte beforeElementaryRepeatedSuffixByte,
        int? elementaryBytesUntilPesEnd,
        int? elementaryBytesUntilFrameEnd,
        TsRepairElementaryKind elementaryKind,
        long[]? referenceDiscardOffsets = null,
        long packetRangeStartOffset = -1,
        TsRepairGapEdges? edges = null,
        long precedingPayloadPacketCount = 0,
        long previousPesPacketDistance = 0,
        long previousPesStartOffset = -1,
        long precedingPacketEndOffset = -1)
    {
        public List<ulong> AfterHashes { get; } = new(AnchorLength);
        private List<byte>? AfterElementaryBytes { get; } =
            beforeElementaryAnchor is null ? null : new List<byte>(ElementaryAnchorLength);
        private bool ElementaryBoundaryCrossed { get; set; }

        public bool IsComplete => AfterHashes.Count == AnchorLength &&
                                  (AfterElementaryBytes is null ||
                                   AfterElementaryBytes.Count == ElementaryAnchorLength ||
                                   ElementaryBoundaryCrossed);

        public void AddElementaryPayload(ReadOnlySpan<byte> payload, bool startsNewPes)
        {
            if (AfterElementaryBytes is null || AfterElementaryBytes.Count == ElementaryAnchorLength)
                return;
            if (startsNewPes)
                ElementaryBoundaryCrossed = true;
            var copyLength = Math.Min(ElementaryAnchorLength - AfterElementaryBytes.Count, payload.Length);
            for (var index = 0; index < copyLength; index++)
                AfterElementaryBytes.Add(payload[index]);
        }

        public TsRepairGap Build() => new()
        {
            ReferencePid = pid,
            ReferenceInsertOffset = insertOffset,
            PacketRangeStartOffset = packetRangeStartOffset,
            ExpectedContinuityCounter = expectedCounter,
            MissingPacketModulo = missingModulo,
            ReferencePts90k = referencePts90k,
            ReferenceOriginalPts90k = referencePts90k,
            BeforeAnchor = beforeHashes,
            AfterAnchor = AfterHashes.ToArray(),
            BeforeElementaryAnchor = !ElementaryBoundaryCrossed ? beforeElementaryAnchor : null,
            BeforeElementarySuffix = !ElementaryBoundaryCrossed ? beforeElementarySuffix : null,
            BeforeElementaryRepeatedSuffixLength = !ElementaryBoundaryCrossed
                ? beforeElementaryRepeatedSuffixLength
                : 0,
            BeforeElementaryRepeatedSuffixByte = beforeElementaryRepeatedSuffixByte,
            AfterElementaryAnchor = !ElementaryBoundaryCrossed &&
                                    AfterElementaryBytes?.Count == ElementaryAnchorLength
                ? AfterElementaryBytes.ToArray()
                : null,
            ElementaryBytesUntilPesEnd = elementaryBytesUntilPesEnd,
            ElementaryBytesUntilFrameEnd = elementaryBytesUntilFrameEnd,
            ElementaryKind = beforeElementaryAnchor is null
                ? TsRepairElementaryKind.None
                : elementaryKind,
            ReferenceDiscardOffsets = referenceDiscardOffsets ?? [],
            Edges = edges,
            PrecedingPayloadPacketCount = precedingPayloadPacketCount,
            PreviousPesPacketDistance = previousPesPacketDistance,
            PreviousPesStartOffset = previousPesStartOffset,
            PrecedingPacketEndOffset = precedingPacketEndOffset
        };
    }

    private sealed class TrackMapping(
        ReferenceTrackState referenceState,
        int sourcePid,
        TsRepairTrackMatch match,
        TimelineTimestampNormalizer? timelineNormalizer)
    {
        public ReferenceTrackState ReferenceState { get; } = referenceState;
        public int SourcePid { get; } = sourcePid;
        public TsRepairTrackMatch Match { get; } = match;
        public TimelineTimestampNormalizer? TimelineNormalizer { get; } = timelineNormalizer;
        public bool MetadataIsAmbiguous { get; set; }
    }

    private sealed class DonorPidState
    {
        private readonly TimelineTimestampNormalizer? _timelineNormalizer;

        public DonorPidState(
            IEnumerable<TrackMapping> mappings,
            TimelineTimestampNormalizer? timelineNormalizer)
        {
            _timelineNormalizer = timelineNormalizer;
            TrackStates = mappings.Select(item => new DonorTrackState(item)).ToArray();
            _recordObservedPacketOffsets = TrackStates.Any(item =>
                item.NeedsSparseDenseCorrelation);
            foreach (var state in TrackStates)
            {
                foreach (var hash in state.Mapping.ReferenceState.ElementarySampleHashes)
                {
                    if (!_elementarySampleTargets.TryGetValue(hash, out var targets))
                    {
                        targets = [];
                        _elementarySampleTargets[hash] = targets;
                    }
                    targets.Add(state);
                }
            }
        }

        public DonorTrackState[] TrackStates { get; }
        public List<long> ObservedPacketOffsets { get; } = [];
        public int PesSizeErrorCount { get; private set; }
        public bool HasContinuity;
        public int LastContinuityCounter;
        public ulong LastPayloadHash;
        private DonorPesInfo? _activePes;
        public DonorPesInfo? ActivePes => _activePes;
        private readonly Queue<DonorPesInfo> _recentPes = new();
        private readonly byte[] _elementarySampleWindow = new byte[ElementarySampleLength];
        private readonly Dictionary<ulong, List<DonorTrackState>> _elementarySampleTargets = [];
        private int _elementarySampleWindowStart;
        private int _elementarySampleWindowCount;
        private ulong _elementarySampleWindowHash;
        private DonorTrackState? _confirmedTrackState;
        private long _lastRawPts90k = long.MinValue;
        private long _ptsWrapOffset90k;
        private long _lastIndexedPts90k = long.MinValue;
        private readonly bool _recordObservedPacketOffsets;

        public void ObservePacket(long fileOffset)
        {
            if (_recordObservedPacketOffsets)
                ObservedPacketOffsets.Add(fileOffset);
        }

        public void ResetContinuity() => HasContinuity = false;
        public long CurrentPesPts90k => _activePes?.Pts90k ?? long.MinValue;
        public List<DonorTimestampIndexEntry> TimestampIndex { get; } = [];

        public void DiscardPes()
        {
            _activePes = null;
            _recentPes.Clear();
            foreach (var state in TrackStates)
                state.ResetPesRegions();
        }

        public void ProcessPes(
            ReadOnlySpan<byte> packet, TsPacketInfo info, long fileOffset,
            ReadOnlySpan<byte> elementaryPayload, string sourcePath)
        {
            if (info.PayloadStart)
            {
                FinishPes(fileOffset, sourcePath);
                if (!TryReadPesStart(packet, info, out var expectedLength, out var rawPts90k))
                    return;
                var pts90k = TsTimestampFieldCodec.UnwrapTimestamp(
                    rawPts90k, ref _lastRawPts90k, ref _ptsWrapOffset90k);
                pts90k = _timelineNormalizer?.Normalize(pts90k, fileOffset) ?? pts90k;
                if (pts90k != long.MinValue &&
                    (_lastIndexedPts90k == long.MinValue ||
                     Math.Abs(pts90k - _lastIndexedPts90k) >= DonorTimestampIndexInterval90k))
                {
                    // 每 0.5 秒保留一个稀疏定位点即可覆盖 ±2 秒搜索窗；无需把每个 PES
                    // 都留在内存中，也避免第二阶段从文件头重新顺序扫描。
                    TimestampIndex.Add(new DonorTimestampIndexEntry(fileOffset, pts90k));
                    _lastIndexedPts90k = pts90k;
                }
                _activePes = new DonorPesInfo(fileOffset, expectedLength, pts90k);
            }
            if (_activePes is null)
                return;
            _activePes.PacketCount++;
            if (!info.HasPayload)
                return;
            _activePes.ActualLength += PacketSize - info.PayloadOffset;
            _activePes.ElementaryLength += elementaryPayload.Length;
            _activePes.Hash = ComputePesHash(_activePes.Hash, elementaryPayload);
        }

        private void FinishPes(long endOffset, string sourcePath)
        {
            var pes = _activePes;
            _activePes = null;
            if (pes is null)
                return;
            pes.EndOffset = endOffset;
            pes.Signature = CreatePesSignature(pes.Hash, pes.ElementaryLength);
            pes.IsValid = pes.ExpectedLength == 0 || pes.ActualLength == pes.ExpectedLength;
            if (!pes.IsValid)
                PesSizeErrorCount++;
            _recentPes.Enqueue(pes);
            // 启动候选只需检查最长的视频前锚点，不需要为每个 PES 保留数千项历史。
            // 原实现随后对这份大队列反复 ToArray，长文件会产生数 GB 短命分配。
            while (_recentPes.Count > VideoPesRegionAnchorCount)
                _recentPes.Dequeue();
            if (_confirmedTrackState is { } confirmed)
            {
                confirmed.ProcessPes(pes, _recentPes, sourcePath);
            }
            else
            {
                foreach (var state in TrackStates)
                    state.ProcessPes(pes, _recentPes, sourcePath);
            }
        }

        public void ResetForDiscontinuity()
        {
            foreach (var state in TrackStates)
                state.ResetForDiscontinuity();
            DiscardPes();
            _lastRawPts90k = long.MinValue;
            _ptsWrapOffset90k = 0;
            _lastIndexedPts90k = long.MinValue;
            _elementarySampleWindowStart = 0;
            _elementarySampleWindowCount = 0;
            _elementarySampleWindowHash = 0;
        }

        public void InvalidatePacketRanges()
        {
            foreach (var state in TrackStates)
                state.InvalidatePacketRanges();
        }

        public void ObserveAdaptationPacket()
        {
            if (_confirmedTrackState is { } confirmed)
                confirmed.ObserveAdaptationPacket();
            else
                foreach (var state in TrackStates)
                    state.ObserveAdaptationPacket();
        }

        public void ProcessPacket(ulong hash, long fileOffset, string sourcePath)
        {
            if (_confirmedTrackState is { } confirmed)
            {
                confirmed.ProcessPacket(hash, fileOffset, sourcePath, CurrentPesPts90k);
                return;
            }
            foreach (var state in TrackStates)
                state.ProcessPacket(hash, fileOffset, sourcePath, CurrentPesPts90k);
        }

        public void ProcessElementaryPayload(
            ReadOnlySpan<byte> payload,
            string sourcePath,
            bool startsNewPes,
            ReadOnlySpan<byte> pesHeader)
        {
            var needsIdentitySamples = false;
            if (_confirmedTrackState is null)
            {
                foreach (var state in TrackStates)
                {
                    if (!state.NeedsElementaryIdentitySamples)
                        continue;
                    needsIdentitySamples = true;
                    break;
                }
            }
            if (needsIdentitySamples && _elementarySampleTargets.Count > 0)
            {
                foreach (var value in payload)
                {
                    AppendElementarySampleByte(value);
                    if (_elementarySampleWindowCount != ElementarySampleLength ||
                        !_elementarySampleTargets.TryGetValue(_elementarySampleWindowHash, out var targets))
                    {
                        continue;
                    }
                    foreach (var state in targets)
                        state.AddElementarySampleHash(_elementarySampleWindowHash);
                }
                TryResolveConfirmedTrackState();
            }
            var donorPts90k = CurrentPesPts90k;
            if (_confirmedTrackState is { } confirmed)
            {
                confirmed.ProcessElementaryPayload(
                    payload, sourcePath, donorPts90k, startsNewPes, pesHeader);
                return;
            }
            foreach (var state in TrackStates)
            {
                state.ProcessElementaryPayload(
                    payload, sourcePath, donorPts90k, startsNewPes, pesHeader);
            }
        }

        private void TryResolveConfirmedTrackState()
        {
            DonorTrackState? confirmed = null;
            foreach (var state in TrackStates)
            {
                if (!state.HasConfirmedElementaryMatch)
                    continue;
                if (confirmed is not null)
                    return;
                confirmed = state;
            }
            if (confirmed is null)
                return;

            // 同一个辅助 PID 在 ES 指纹唯一确认后，只可能对应这一条参考轨道。
            // 立即停止其余 N×M 歧义候选的逐包处理，避免多节目、缺少语言描述的
            // 大型复用流在整段文件上反复执行无效的哈希查找和候选匹配。
            _confirmedTrackState = confirmed;
        }

        private void AppendElementarySampleByte(byte value)
        {
            if (_elementarySampleWindowCount < ElementarySampleLength)
            {
                var index = (_elementarySampleWindowStart + _elementarySampleWindowCount) %
                            ElementarySampleLength;
                _elementarySampleWindow[index] = value;
                _elementarySampleWindowHash = _elementarySampleWindowHash * ElementaryHashBase + value + 1UL;
                _elementarySampleWindowCount++;
                return;
            }

            var oldest = _elementarySampleWindow[_elementarySampleWindowStart];
            _elementarySampleWindowHash -= (oldest + 1UL) * ElementarySampleHashOldestFactor;
            _elementarySampleWindowHash = _elementarySampleWindowHash * ElementaryHashBase + value + 1UL;
            _elementarySampleWindow[_elementarySampleWindowStart] = value;
            _elementarySampleWindowStart = (_elementarySampleWindowStart + 1) % ElementarySampleLength;
        }
    }

    internal sealed class DonorPesInfo(long startOffset, int expectedLength, long pts90k)
    {
        public long StartOffset { get; } = startOffset;
        public long EndOffset { get; set; }
        public int ExpectedLength { get; } = expectedLength;
        public int ActualLength { get; set; }
        public int PacketCount { get; set; }
        public long Pts90k { get; } = pts90k;
        public ulong Hash { get; set; } = PesHashInitialValue;
        public int ElementaryLength { get; set; }
        public TsRepairPesSignature Signature { get; set; }
        public bool IsValid { get; set; }
    }

    private sealed class LargeGapDonorPidState(
        IEnumerable<LargeGapAnchorMatcher> matchers,
        TimelineTimestampNormalizer? timelineNormalizer)
    {
        private readonly LargeGapAnchorMatcher[] _matchers = matchers.ToArray();
        private readonly Queue<DonorPesInfo> _repairHistory = [];
        private DonorPesInfo? _activePes;
        private long _lastRawPts90k = long.MinValue;
        private long _ptsWrapOffset90k;
        public bool HasContinuity { get; set; }
        public int LastContinuityCounter { get; set; }
        public ulong LastPayloadHash { get; set; }

        public void ProcessPes(
            ReadOnlySpan<byte> packet,
            TsPacketInfo info,
            long fileOffset,
            ReadOnlySpan<byte> elementaryPayload,
            string sourcePath)
        {
            if (info.PayloadStart)
            {
                FinishPes(fileOffset);
                if (!TryReadPesStart(packet, info, out var expectedLength, out var rawPts90k))
                    return;
                var pts90k = TsTimestampFieldCodec.UnwrapTimestamp(
                    rawPts90k, ref _lastRawPts90k, ref _ptsWrapOffset90k);
                pts90k = timelineNormalizer?.Normalize(pts90k, fileOffset) ?? pts90k;
                _activePes = new DonorPesInfo(fileOffset, expectedLength, pts90k);
            }
            if (_activePes is null)
                return;
            _activePes.PacketCount++;
            if (!info.HasPayload)
                return;
            _activePes.ActualLength += PacketSize - info.PayloadOffset;
            _activePes.ElementaryLength += elementaryPayload.Length;
            _activePes.Hash = ComputePesHash(_activePes.Hash, elementaryPayload);
        }

        public void Complete(long fileSize, string sourcePath) => FinishPes(fileSize);

        private void FinishPes(long endOffset)
        {
            var pes = _activePes;
            _activePes = null;
            if (pes is null)
                return;
            pes.EndOffset = endOffset;
            pes.Signature = CreatePesSignature(pes.Hash, pes.ElementaryLength);
            pes.IsValid = pes.ExpectedLength == 0 || pes.ActualLength == pes.ExpectedLength;
            if (!pes.IsValid)
            {
                foreach (var matcher in _matchers)
                    matcher.ResetForDiscontinuity();
                return;
            }
            if (pes.Pts90k != long.MinValue)
            {
                _repairHistory.Enqueue(pes);
                while (_repairHistory.Count > 0 &&
                       pes.Pts90k - _repairHistory.Peek().Pts90k >
                       LargeGapIncidentHistoryWindow90k + MinimumLargeGap90k)
                {
                    _repairHistory.Dequeue();
                }
            }
            foreach (var matcher in _matchers)
                matcher.ProcessPes(pes, _repairHistory);
        }

        public void ResetForDiscontinuity()
        {
            HasContinuity = false;
            _activePes = null;
            _repairHistory.Clear();
            _lastRawPts90k = long.MinValue;
            _ptsWrapOffset90k = 0;
            foreach (var matcher in _matchers)
                matcher.ResetForDiscontinuity();
        }
    }

    private sealed class LargeGapAnchorMatcher(
        TsRepairLargeGap gap,
        TsRepairTrackMatch match)
    {
        private readonly Queue<DonorPesInfo> _recentPes = new(LargeGapAnchorCount);
        private ActiveLargeGapAnchorMatch? _activeMatch;
        public TsRepairLargeGap Gap { get; } = gap;
        public TsRepairTrackMatch Match { get; } = match;
        public List<LargeGapRangeMatch> Results { get; } = [];

        public void ProcessPes(
            DonorPesInfo pes,
            IReadOnlyCollection<DonorPesInfo> repairHistory)
        {
            if (_activeMatch is not null)
            {
                if (_activeMatch.TryAppend(pes, out var result, out var completed))
                {
                    if (result is { } value && !Results.Any(item =>
                            item.SourceStartOffset == value.SourceStartOffset &&
                            item.SourceEndOffset == value.SourceEndOffset))
                    {
                        Results.Add(value);
                    }
                }
                if (completed)
                    _activeMatch = null;
            }

            _recentPes.Enqueue(pes);
            while (_recentPes.Count > LargeGapAnchorCount)
                _recentPes.Dequeue();
            if (_activeMatch is not null ||
                !QueueEndsWithPesAnchors(_recentPes, Gap.BeforeAnchor) ||
                pes.Pts90k == long.MinValue)
            {
                return;
            }

            var timestampOffset90k = Gap.ReferenceBeforePts90k - pes.Pts90k;
            if (Match.TimestampOffset90k is { } expectedOffset &&
                Math.Abs(timestampOffset90k - expectedOffset) > LargeGapTrackCorrelationTolerance90k * 2)
            {
                return;
            }
            var sourceScanStartOffset = _recentPes.Peek().StartOffset;
            if (Gap.IncludesPrecedingDamage)
            {
                var expectedRepairStartPts90k =
                    Gap.ReferenceMissingStartPts90k - timestampOffset90k;
                var repairStart = repairHistory.FirstOrDefault(item =>
                    item.Pts90k >= expectedRepairStartPts90k -
                    LargeGapPesBoundaryTolerance90k);
                if (repairStart is null ||
                    repairStart.Pts90k > expectedRepairStartPts90k + MinimumLargeGap90k)
                {
                    return;
                }
                sourceScanStartOffset = repairStart.StartOffset;
            }
            _activeMatch = new ActiveLargeGapAnchorMatch(
                Gap, Match.SourcePid, sourceScanStartOffset,
                pes.EndOffset, timestampOffset90k);
        }

        public void ResetForDiscontinuity()
        {
            _recentPes.Clear();
            _activeMatch = null;
        }
    }

    private sealed class ActiveLargeGapAnchorMatch(
        TsRepairLargeGap gap,
        int sourcePid,
        long sourceScanStartOffset,
        long sourceContentStartOffset,
        long timestampOffset90k)
    {
        private int _afterAnchorIndex;
        private long _sourceEndOffset = -1;

        public bool TryAppend(
            DonorPesInfo pes,
            out LargeGapRangeMatch? result,
            out bool completed)
        {
            result = null;
            completed = false;
            if (pes.Pts90k != long.MinValue &&
                pes.Pts90k + timestampOffset90k >
                gap.ReferenceAfterPts90k + LargeGapTrackCorrelationTolerance90k)
            {
                completed = true;
                return false;
            }

            if (_afterAnchorIndex == 0)
            {
                if (pes.Signature != gap.AfterAnchor[0] || pes.Pts90k == long.MinValue ||
                    Math.Abs(pes.Pts90k + timestampOffset90k - gap.ReferenceAfterPts90k) >
                    LargeGapMatchTolerance90k)
                {
                    return false;
                }
                _sourceEndOffset = pes.StartOffset;
                _afterAnchorIndex = 1;
            }
            else
            {
                if (_afterAnchorIndex >= gap.AfterAnchor.Length ||
                    pes.Signature != gap.AfterAnchor[_afterAnchorIndex])
                {
                    completed = true;
                    return false;
                }
                _afterAnchorIndex++;
            }

            if (_afterAnchorIndex < gap.AfterAnchor.Length)
                return false;
            completed = true;
            if (_sourceEndOffset <= sourceContentStartOffset)
                return false;
            result = new LargeGapRangeMatch(
                gap, sourcePid, sourceScanStartOffset, pes.EndOffset, timestampOffset90k);
            return true;
        }
    }

    /// <summary>连续几个包的负载指纹，以及它们所在 PES 的原始 PTS；时间未知时为 <see cref="long.MinValue"/>。</summary>
    private readonly record struct PacketAnchor(ulong[] Hashes, long Pts90k);

    private sealed class InsertAnchorState
    {
        private readonly Queue<ulong> _hashes = new(AnchorLength);
        private int _lastContinuityCounter = -1;
        private ulong _lastHash;
        private long _pts90k = long.MinValue;

        public void Process(ReadOnlySpan<byte> packet, TsPacketInfo info)
        {
            if (!info.HasPayload)
                return;
            if (info.TransportError)
            {
                _hashes.Clear();
                _lastContinuityCounter = -1;
                return;
            }
            var hash = ComputePayloadHash(packet[info.PayloadOffset..]);
            if (info.ContinuityCounter == _lastContinuityCounter && hash == _lastHash)
                return;
            // 锚点中间不能夹着丢包，否则辅助源里不存在这样连续的几个包。
            if (_lastContinuityCounter >= 0 && info.ContinuityCounter != ((_lastContinuityCounter + 1) & 0x0F))
                _hashes.Clear();
            _lastContinuityCounter = info.ContinuityCounter;
            _lastHash = hash;
            if (info.PayloadStart)
                TryReadPesStart(packet, info, out _, out _pts90k);
            EnqueueHash(_hashes, hash);
        }

        public PacketAnchor? Build() =>
            _hashes.Count == AnchorLength && _pts90k != long.MinValue && IsUnambiguousAnchor(_hashes.ToArray())
                ? new PacketAnchor(_hashes.ToArray(), _pts90k)
                : null;
    }

    private sealed class LargeGapRangeTrackInspection(
        TsRepairLargeGapTrackBoundary boundary,
        int sourcePid,
        long timestampOffset90k,
        TimelineTimestampNormalizer? timelineNormalizer,
        bool usesPacketAnchors,
        PacketAnchor startAnchor,
        TsRepairGapEdges? replacedEdges = null,
        bool startsAfterPrecedingPes = false)
    {
        private bool _precedingPesFound;
        private readonly ulong[] _beforePacketAnchor = replacedEdges?.OuterBeforeAnchor ?? boundary.BeforePacketAnchor;
        private readonly ulong[] _afterPacketAnchor = replacedEdges?.OuterAfterAnchor.ToArray() ?? boundary.AfterPacketAnchor;

        // 外侧后锚点越过了缺口后首个完整 PES 的开头时，之前出现的相同内容都不是终点。
        private readonly bool _endsInsideAfterPes =
            replacedEdges is not null && replacedEdges.OuterAfterOffset >= boundary.ReferenceAfterOffset;
        private readonly ulong[] _startPacketAnchor = startAnchor.Hashes;
        private readonly long _packetAnchorPts90k = startAnchor.Pts90k;
        private readonly Queue<(ulong Hash, long Offset)> _recentPayloadHashes = [];
        private readonly Queue<(long Offset, bool HasPayload)> _recentSourcePackets = [];
        private bool _hasContinuity;
        private int _lastContinuityCounter;
        private long _lastRawPts90k = long.MinValue;
        private long _ptsWrapOffset90k;
        private long _lastPts90k = long.MinValue;
        private int _ptsCount;
        private bool _invalid;
        private bool _waitingForFirstContentPacket;
        private bool _contentStarted;
        private bool _contentEnded;
        // 按包锚点定位终点：缺口后首个完整 PES 及其前一个 PES 的起点，以及两者之间找到的终点。
        private long _afterPesStartOffset = -1;
        private long _previousPesStartOffset = -1;
        private int _packetsAfterPesStart;
        private (long Offset, int PacketCount, int PayloadPacketCount)? _packetEnd;
        // 按 PTS 定位终点时，首个晚于缺口后首个完整 PES 的位置。
        private RangeEnd? _laterPesEnd;
        private InspectionPes? _activeInspectionPes;
        public TsRepairLargeGapTrackBoundary Boundary { get; } = boundary;
        public bool UsesPacketAnchors { get; } = usesPacketAnchors;
        public TsRepairGapEdges? ReplacedEdges { get; } = replacedEdges;
        public int SourcePid { get; } = sourcePid;
        public long TimestampOffset90k { get; } = timestampOffset90k;
        public long SourceStartOffset { get; private set; } = -1;
        public long SourceEndOffset { get; private set; } = -1;
        /// <summary>与 <see cref="SourceStartOffset"/> 对应的参考位置；就是补入位置时为 -1。</summary>
        public long ReferenceStartOffset { get; private set; } =
            startsAfterPrecedingPes ? boundary.PrecedingPesEndOffset
            : replacedEdges is null && (usesPacketAnchors || startAnchor.Hashes.Length > 0 &&
                startAnchor.Hashes == boundary.BeforePacketAnchor) ? boundary.PrecedingPacketEndOffset
            : -1;
        public int PacketCount { get; private set; }
        public int PayloadPacketCount { get; private set; }
        public long FirstPts90k { get; private set; } = long.MinValue;
        public long LastPts90k { get; private set; } = long.MinValue;
        public long MaximumPtsGap90k { get; private set; }

        public void Process(ReadOnlySpan<byte> packet, TsPacketInfo info, long fileOffset)
        {
            var contentWasStarted = _contentStarted;
            var continuityInvalid = false;
            var elementaryPayload = info.HasPayload
                ? GetElementaryPayload(packet, info, out _)
                : default;
            if (info.HasPayload)
            {
                if (_hasContinuity)
                {
                    var expected = (_lastContinuityCounter + 1) & 0x0F;
                    if (info.ContinuityCounter != expected)
                        continuityInvalid = true;
                }
                _hasContinuity = true;
                _lastContinuityCounter = info.ContinuityCounter;
            }

            long? pts90k = null;
            if (info.PayloadStart)
                FinishInspectionPes();
            if (info.PayloadStart &&
                TryReadPesStart(packet, info, out _, out var rawPts90k))
            {
                var value = TsTimestampFieldCodec.UnwrapTimestamp(
                    rawPts90k, ref _lastRawPts90k, ref _ptsWrapOffset90k);
                pts90k = timelineNormalizer?.Normalize(value, fileOffset) ?? value;
                _activeInspectionPes = new InspectionPes(fileOffset, pts90k.Value);
            }
            if (_activeInspectionPes is not null)
            {
                // 起始 PES 的指纹可能与健康源相同，但 TEI 位只存在于 TS 头中；必须
                // 单独记住其传输状态，否则会把“负载相同但明确标坏”的 PES 当作安全起点。
                if (info.TransportError || info.Discontinuity ||
                    (!info.PayloadStart && continuityInvalid))
                {
                    _activeInspectionPes.IsInvalid = true;
                }
                _activeInspectionPes.PacketCount++;
                if (info.HasPayload)
                {
                    _activeInspectionPes.PayloadPacketCount++;
                    _activeInspectionPes.ElementaryLength += elementaryPayload.Length;
                    _activeInspectionPes.Hash = ComputePesHash(
                        _activeInspectionPes.Hash, elementaryPayload);
                }
            }

            var hasPacketAnchors = UsesPacketAnchors;
            if (hasPacketAnchors && _contentStarted && !_contentEnded && _afterPesStartOffset < 0 &&
                pts90k is { } pesPts90k)
            {
                if (Math.Abs(DifferenceFromReference(pesPts90k, Boundary.ReferenceAfterPts90k)) <=
                    LargeGapPesBoundaryTolerance90k)
                {
                    _afterPesStartOffset = fileOffset;
                }
                else
                {
                    _previousPesStartOffset = fileOffset;
                    _packetEnd = null;
                }
            }
            // 起点锚点只决定从哪个包开始，终点仍按 PTS 判断；两端包锚点则同时决定起止。
            var hasStartPacketAnchor = !hasPacketAnchors && _startPacketAnchor.Length > 0;
            var hasStartSignature = Boundary.ReferenceStartSignature is not null || hasStartPacketAnchor;
            if (startsAfterPrecedingPes && !_contentStarted && pts90k is { } precedingPts90k)
            {
                // 带 B 帧的视频按解码顺序复用，时间更晚的 PES 也可能排在缺口之前，
                // 因此先找到缺口前最后一个完整 PES 本身，再从它的下一个 PES 开始。
                if (_precedingPesFound)
                    StartContent(fileOffset);
                else
                    _precedingPesFound = Math.Abs(DifferenceFromReference(
                        precedingPts90k, Boundary.PrecedingPesPts90k)) <= PrecedingPesTolerance90k;
            }
            else if (!startsAfterPrecedingPes && !hasPacketAnchors && !hasStartSignature && !_contentStarted &&
                pts90k is { } startPts90k)
            {
                if (DifferenceFromReference(startPts90k, Boundary.ReferenceMissingStartPts90k) >=
                        -LargeGapPesBoundaryTolerance90k &&
                    DifferenceFromReference(startPts90k, Boundary.ReferenceAfterPts90k) <
                        -LargeGapPesBoundaryTolerance90k)
                {
                    if (Boundary.ReferencePartialPesStartOffset >= 0 &&
                        Math.Abs(DifferenceFromReference(startPts90k, Boundary.PacketAnchorPts90k)) <=
                        LargeGapPesBoundaryTolerance90k)
                    {
                        ReferenceStartOffset = Boundary.ReferencePartialPesStartOffset;
                    }
                    StartContent(fileOffset);
                }
            }
            if (!hasPacketAnchors && _contentStarted && !_contentEnded && pts90k is { } endPts90k)
            {
                // 带 B 帧的视频按解码顺序复用，时间更晚的 PES 会排在缺口后首个完整 PES 之前，不能遇到就停。
                // 来源的 PES 切分不同而没有同一时刻的 PES 时，才以首个更晚的 PES 为终点。
                var distance90k = DifferenceFromReference(endPts90k, Boundary.ReferenceAfterPts90k);
                if (Math.Abs(distance90k) <= LargeGapPesBoundaryTolerance90k)
                {
                    SourceEndOffset = fileOffset;
                    _contentEnded = true;
                    return;
                }
                if (distance90k > 0)
                    _laterPesEnd ??= new RangeEnd(
                        fileOffset, PacketCount, PayloadPacketCount, LastPts90k, MaximumPtsGap90k, _ptsCount, _invalid);
                if (distance90k > MinimumLargeGap90k)
                {
                    EndAtLaterPes();
                    return;
                }
            }

            if ((hasPacketAnchors || hasStartPacketAnchor) && _waitingForFirstContentPacket && !_contentStarted)
                StartContent(fileOffset);
            if (_contentStarted && !_contentEnded &&
                (info.TransportError || info.Discontinuity ||
                 ((contentWasStarted || SourceStartOffset < fileOffset) && continuityInvalid)))
            {
                // 定位扫描会在候选前后读取额外 padding。只有实际准备写入的区间必须
                // 完全健康，不能让 padding 内无关的 CC/TEI 淘汰一个有效候选。
                _invalid = true;
            }
            if (_contentStarted && !_contentEnded)
            {
                PacketCount++;
                if (info.HasPayload)
                    PayloadPacketCount++;
                if (hasPacketAnchors)
                    _recentSourcePackets.Enqueue((fileOffset, info.HasPayload));
            }

            if (pts90k is { } contentPts90k && _contentStarted && !_contentEnded)
                AddPts(contentPts90k);
            if (hasStartPacketAnchor && !_contentStarted && info.HasPayload)
            {
                _recentPayloadHashes.Enqueue((ComputePayloadHash(packet[info.PayloadOffset..]), fileOffset));
                while (_recentPayloadHashes.Count > _startPacketAnchor.Length)
                    _recentPayloadHashes.Dequeue();
                if (IsAtPacketAnchorTime() && PacketAnchorsMatch(_recentPayloadHashes, _startPacketAnchor))
                    _waitingForFirstContentPacket = true;
                return;
            }
            if (!hasPacketAnchors || !info.HasPayload)
                return;

            var hash = ComputePayloadHash(packet[info.PayloadOffset..]);
            _recentPayloadHashes.Enqueue((hash, fileOffset));
            while (_recentPayloadHashes.Count > Math.Max(
                       _beforePacketAnchor.Length, _afterPacketAnchor.Length))
            {
                _recentPayloadHashes.Dequeue();
            }
            if (_contentStarted && _recentPayloadHashes.Count > 0)
            {
                var earliestRecentPayloadOffset = _recentPayloadHashes.Peek().Offset;
                while (_recentSourcePackets.Count > 0 &&
                       _recentSourcePackets.Peek().Offset < earliestRecentPayloadOffset)
                {
                    _recentSourcePackets.Dequeue();
                }
            }
            // 静止画面、静音等重复内容会在不同时刻出现相同的包：起点须在缺包处的同一个 PES 内，
            // 终点之后的下一个 PES 须正好是缺口后的首个完整 PES。
            if (!_contentStarted && IsAtPacketAnchorTime() &&
                PacketAnchorsMatch(_recentPayloadHashes, _beforePacketAnchor))
            {
                _waitingForFirstContentPacket = true;
                return;
            }
            if (!_contentStarted || _contentEnded)
                return;

            if (PacketAnchorsMatch(_recentPayloadHashes, _afterPacketAnchor))
            {
                var endOffset = _recentPayloadHashes
                    .Skip(_recentPayloadHashes.Count - _afterPacketAnchor.Length)
                    .First().Offset;
                if (endOffset > _previousPesStartOffset &&
                    (!_endsInsideAfterPes || _afterPesStartOffset >= 0 && endOffset >= _afterPesStartOffset))
                {
                    var trailing = _recentSourcePackets.Where(item => item.Offset >= endOffset).ToArray();
                    _packetEnd ??= (endOffset, PacketCount - trailing.Length,
                        PayloadPacketCount - trailing.Count(item => item.HasPayload));
                }
            }
            if (_afterPesStartOffset < 0)
                return;
            if (_packetEnd is { } end)
            {
                SourceEndOffset = end.Offset;
                PacketCount = end.PacketCount;
                PayloadPacketCount = end.PayloadPacketCount;
                _contentEnded = true;
            }
            else if (_recentPayloadHashes.Count == 0 || _recentPayloadHashes.Peek().Offset >= _afterPesStartOffset &&
                     ++_packetsAfterPesStart > (ReplacedEdges is null ? 0 : AnchorLength))
            {
                // 定位包最多跨到下一个 PES 的开头，外侧的包再往后几个；到这里仍未找到，说明辅助源的分包与参考源不同。
                _invalid = true;
                _contentEnded = true;
            }
        }

        private void EndAtLaterPes()
        {
            if (_contentEnded || _laterPesEnd is not { } end)
                return;
            SourceEndOffset = end.Offset;
            PacketCount = end.PacketCount;
            PayloadPacketCount = end.PayloadPacketCount;
            LastPts90k = end.LastPts90k;
            MaximumPtsGap90k = end.MaximumPtsGap90k;
            _ptsCount = end.PtsCount;
            _invalid = end.Invalid;
            _contentEnded = true;
        }

        // 检查范围在缺口前留有余量，还没读到 PES 开头时不会是缺口所在的位置，只可能是更早的重复内容。
        private bool IsAtPacketAnchorTime() =>
            _packetAnchorPts90k == long.MinValue ||
            _activeInspectionPes is { } pes && (pes.Pts90k == long.MinValue ||
                Math.Abs(DifferenceFromReference(pes.Pts90k, _packetAnchorPts90k)) <= LargeGapPesBoundaryTolerance90k);

        /// <summary>辅助源 PTS 换算到参考时间后与参考 PTS 的差；两者可能分别展开过回绕，须取最短距离。</summary>
        private long DifferenceFromReference(long sourcePts90k, long referencePts90k) =>
            TsTimelineRepairService.Difference(sourcePts90k + TimestampOffset90k, referencePts90k);

        private void StartContent(long fileOffset)
        {
            SourceStartOffset = fileOffset;
            _contentStarted = true;
            _waitingForFirstContentPacket = false;
            _recentSourcePackets.Clear();
        }

        private void FinishInspectionPes()
        {
            var pes = _activeInspectionPes;
            _activeInspectionPes = null;
            if (startsAfterPrecedingPes || pes is null || _contentStarted || _contentEnded ||
                pes.IsInvalid || Boundary.ReferenceStartSignature is not { } signature)
            {
                return;
            }

            if (CreatePesSignature(pes.Hash, pes.ElementaryLength) != signature)
                return;
            // 周期性内容（持续音调、静音等）会在不同时刻产生相同指纹，向前扩展的检查范围可能先遇到更早的同指纹 PES。
            // 只接受与生成指纹的那个参考 PES 同一时刻的辅助源 PES：按匹配阶段确定的源间偏移换算到参考时间，
            // 按 33 位回绕取最短距离；不符时继续检查后续 PES。比较的是同一个 PES 自身的 PTS，不受 B 帧解码顺序影响。
            if (Boundary.ReferenceStartPts90k == long.MinValue ||
                TsTimelineRepairService.Distance(pes.Pts90k + TimestampOffset90k, Boundary.ReferenceStartPts90k) >
                LargeGapPesBoundaryTolerance90k)
            {
                return;
            }

            // H.264/H.265 PTS 可能因 B 帧在解码顺序中回摆；整段修复起点用 PES
            // 指纹定位，可以避免按“第一个 PTS 达标包”误选到更早的解码位置。
            StartContent(pes.StartOffset);
            PacketCount += pes.PacketCount;
            PayloadPacketCount += pes.PayloadPacketCount;
            AddPts(pes.Pts90k);
        }

        private void AddPts(long pts90k)
        {
            if (_lastPts90k != long.MinValue)
            {
                var delta90k = pts90k - _lastPts90k;
                // 带 B 帧的视频 PES 按解码顺序复用时，PTS 会在一个很小的窗口内回摆；
                // 这不是缺片。这里只用明显的正向大跳变否决辅助区间。
                if (delta90k > 0)
                    MaximumPtsGap90k = Math.Max(MaximumPtsGap90k, delta90k);
            }
            FirstPts90k = FirstPts90k == long.MinValue ? pts90k : Math.Min(FirstPts90k, pts90k);
            LastPts90k = Math.Max(LastPts90k, pts90k);
            _lastPts90k = pts90k;
            _ptsCount++;
        }

        private static bool PacketAnchorsMatch(
            Queue<(ulong Hash, long Offset)> values,
            IReadOnlyList<ulong> anchors)
        {
            if (anchors.Count == 0 || values.Count < anchors.Count)
                return false;
            var skip = values.Count - anchors.Count;
            var index = 0;
            foreach (var item in values)
            {
                if (skip > 0)
                {
                    skip--;
                    continue;
                }
                if (item.Hash != anchors[index++])
                    return false;
            }
            return index == anchors.Count;
        }

        public bool IsUsable()
        {
            EndAtLaterPes();
            FinishInspectionPes();
            if (_invalid || !_contentEnded || SourceEndOffset <= SourceStartOffset ||
                PacketCount == 0 || PayloadPacketCount == 0)
                return false;
            if (UsesPacketAnchors)
                return true;
            if (_ptsCount < 2)
                return false;
            return DifferenceFromReference(FirstPts90k, Boundary.ReferenceMissingStartPts90k) <= MinimumLargeGap90k &&
                   DifferenceFromReference(LastPts90k, Boundary.ReferenceAfterPts90k) >= -MinimumLargeGap90k &&
                   MaximumPtsGap90k <= MinimumLargeGap90k;
        }

        private readonly record struct RangeEnd(
            long Offset,
            int PacketCount,
            int PayloadPacketCount,
            long LastPts90k,
            long MaximumPtsGap90k,
            int PtsCount,
            bool Invalid);

        private sealed class InspectionPes(long startOffset, long pts90k)
        {
            public long StartOffset { get; } = startOffset;
            public long Pts90k { get; } = pts90k;
            public int PacketCount { get; set; }
            public int PayloadPacketCount { get; set; }
            public ulong Hash { get; set; } = PesHashInitialValue;
            public int ElementaryLength { get; set; }
            public bool IsInvalid { get; set; }
        }
    }

    private readonly record struct LargeGapRangeMatch(
        TsRepairLargeGap Gap,
        int SourcePid,
        long SourceStartOffset,
        long SourceEndOffset,
        long TimestampOffset90k);

    private readonly record struct DonorTimestampIndexEntry(long FileOffset, long Pts90k);

    private sealed class DonorTrackState
    {
        private readonly Dictionary<ulong, List<GapSearchState>> _gapStarts = [];
        private readonly Queue<ulong> _recentHashes = new(AnchorLength);
        private readonly List<ActiveGapCandidate> _activeCandidates = [];
        private readonly List<(GapSearchState State, long BeforePts90k)> _candidatesAwaitingNextPes = [];
        private readonly Dictionary<ulong, List<GapSearchState>> _elementaryGapStarts = [];
        private readonly byte[] _elementaryWindow = new byte[ElementaryAnchorLength];
        private readonly List<ActiveElementaryGapCandidate> _activeElementaryCandidates = [];
        private readonly Dictionary<TsRepairPesSignature, List<TsRepairPesRegion>> _pesRegionStarts = [];
        private int _elementaryWindowStart;
        private int _elementaryWindowCount;
        private ulong _elementaryWindowHash;
        private readonly HashSet<TsRepairPesRegion> _completedPesRegions = [];
        private readonly List<ActivePesRegionCandidate> _activePesRegions = [];
        private readonly HashSet<TsRepairPesRegion> _activePesRegionSet = [];
        private readonly List<long> _timestampOffsets = new(MaxFingerprintSamples);
        private readonly HashSet<ulong> _timestampOffsetHashes = [];
        private readonly int _untimedElementaryGapCount;
        private int _completedElementaryGapCount;
        private bool _wasScanningElementaryGaps;
        private long _packetOrdinal;
        private bool _hasPacketRanges;
        private readonly List<GapSearchState> _gapEdgeStates = [];
        private readonly List<GapSearchState> _gapStates = [];
        private readonly Dictionary<ulong, List<GapSearchState>> _gapEnds = [];

        public DonorTrackState(TrackMapping mapping)
        {
            Mapping = mapping;
            var elementaryGapCount = 0;
            var indexedElementaryGaps = new List<TsRepairGap>();
            foreach (var gap in mapping.ReferenceState.Track.Gaps)
            {
                if (gap.RequiresLargeGapRepair)
                    continue;
                var gapState = new GapSearchState(gap);
                _gapStates.Add(gapState);
                AddGapState(_gapStarts, gap.BeforeAnchor[0], gapState);
                AddGapState(_gapEnds, gap.AfterAnchor[0], gapState);
                if (mapping.ReferenceState.SupportsElementaryFallback && gap.Edges is { } edges && IsUsable(edges))
                {
                    var edgeState = new GapSearchState(gap, edges);
                    AddGapState(_gapStarts, edgeState.BeforeAnchor[0], edgeState);
                    AddGapState(_gapEnds, edgeState.AfterAnchor[0], edgeState);
                    _gapEdgeStates.Add(edgeState);
                }

                // 缺口后是连续相同的填充数据时，ES 锚点同样会对上任意一处填充，无法证明补入的长度。
                if (gap.BeforeElementaryAnchor is not { Length: ElementaryAnchorLength } elementaryAnchor ||
                    gap.AfterElementaryAnchor is not { Length: ElementaryAnchorLength } ||
                    !IsUnambiguousAnchor(gap.AfterAnchor) ||
                    elementaryGapCount >= MaxElementaryRepairGapsPerMapping)
                {
                    continue;
                }
                elementaryGapCount++;
                gapState.ElementaryEligible = true;
                indexedElementaryGaps.Add(gap);
                var elementaryHash = ComputeByteHash(elementaryAnchor);
                if (!_elementaryGapStarts.TryGetValue(elementaryHash, out var elementaryGaps))
                {
                    elementaryGaps = [];
                    _elementaryGapStarts[elementaryHash] = elementaryGaps;
                }
                elementaryGaps.Add(gapState);
            }
            _untimedElementaryGapCount = indexedElementaryGaps.Count(gap =>
                gap.ReferencePts90k == long.MinValue);
            foreach (var region in mapping.ReferenceState.Track.PesRegions)
            {
                if (region.BeforeAnchor.Length == 0)
                    continue;
                var key = region.BeforeAnchor[^1];
                if (!_pesRegionStarts.TryGetValue(key, out var regions))
                {
                    regions = [];
                    _pesRegionStarts[key] = regions;
                }
                regions.Add(region);
            }
        }

        private static void AddGapState(
            Dictionary<ulong, List<GapSearchState>> index, ulong firstHash, GapSearchState state)
        {
            if (!index.TryGetValue(firstHash, out var states))
            {
                states = [];
                index[firstHash] = states;
            }
            states.Add(state);
        }

        public TrackMapping Mapping { get; }
        public bool NeedsSparseDenseCorrelation =>
            Mapping.ReferenceState.Track.SupplementaryStreamType ==
                TsSupplementaryStreamType.DvbSubtitle &&
            Mapping.ReferenceState.Track.PesRegions.Any(region =>
                region.Reason == TsRepairPesRegionReason.DenseTransportDamage &&
                region.ReferenceLastPts90k <= region.ReferenceFirstPts90k);
        public HashSet<ulong> MatchedSamples { get; } = [];
        public HashSet<ulong> MatchedElementarySamples { get; } = [];
        public bool NeedsElementaryIdentitySamples =>
            Mapping.MetadataIsAmbiguous && !HasConfirmedElementaryMatch;
        public bool UsedElementaryFallback { get; private set; }
        public bool HasConfirmedElementaryMatch
        {
            get
            {
                var availableSamples = Mapping.ReferenceState.ElementarySampleHashes.Count;
                // 多音轨可能共享静音帧，因此要求多个分散样本吻合，防止同编码、同时长
                // 但内容不同的轨道仅凭公共静音片段被误认。
                // 两份录制可能并非同一时刻起录；参考源开头的一部分 ES 样本可能根本不在
                // 辅助源中，因此不能要求固定 80% 全部样本。16 个独立 64 字节窗口已经
                // 足以区分同编码音轨，且仍能覆盖短重叠区；同 PID 的轨道则不经过此回退。
                if (availableSamples < MinimumElementarySampleMatches)
                    return false;
                var requiredMatches = Math.Min(16, availableSamples);
                return requiredMatches > 0 && MatchedElementarySamples.Count >= requiredMatches;
            }
        }

        public void AddElementarySampleHash(ulong hash)
        {
            if (NeedsElementaryIdentitySamples)
                MatchedElementarySamples.Add(hash);
        }
        public void ResetForDiscontinuity()
        {
            _recentHashes.Clear();
            foreach (var candidate in _activeCandidates)
                candidate.State.PacketActive = false;
            _activeCandidates.Clear();
            ResetElementaryState();
            ResetPesRegions();
        }

        public void ResetPesRegions()
        {
            _completedPesRegions.Clear();
            _activePesRegions.Clear();
            _activePesRegionSet.Clear();
        }

        public void ProcessPes(
            DonorPesInfo current, Queue<DonorPesInfo> recent, string sourcePath)
        {
            for (var index = _activePesRegions.Count - 1; index >= 0; index--)
            {
                var candidate = _activePesRegions[index];
                if (!candidate.TryAppend(current, sourcePath, Mapping.SourcePid))
                    continue;
                if (candidate.Completed)
                    _completedPesRegions.Add(candidate.Region);
                _activePesRegionSet.Remove(candidate.Region);
                RemoveAtSwapBack(_activePesRegions, index);
            }

            if (!_pesRegionStarts.TryGetValue(current.Signature, out var matchingRegions))
                return;
            foreach (var region in matchingRegions)
            {
                var allowsMultipleCandidates = region.Reason is
                    TsRepairPesRegionReason.CorrelatedVideoElementaryMismatch or
                    TsRepairPesRegionReason.DenseTransportDamage;
                var existingCandidateCount = 0;
                for (var candidateIndex = 0; candidateIndex < region.Candidates.Count; candidateIndex++)
                {
                    var existing = region.Candidates[candidateIndex];
                    if (existing.SourcePid == Mapping.SourcePid &&
                        string.Equals(existing.SourcePath, sourcePath, StringComparison.Ordinal))
                    {
                        existingCandidateCount++;
                    }
                }
                if (_activePesRegions.Count >= MaxActivePesRegionCandidates ||
                    _completedPesRegions.Contains(region) || _activePesRegionSet.Contains(region) ||
                    (!allowsMultipleCandidates && existingCandidateCount > 0) ||
                    existingCandidateCount >= MaxVideoRegionCandidatesPerSource)
                {
                    continue;
                }

                if (!QueueEndsWithPesAnchors(recent, region.BeforeAnchor))
                {
                    continue;
                }
                _activePesRegions.Add(new ActivePesRegionCandidate(
                    region));
                _activePesRegionSet.Add(region);
            }
        }

        public void InvalidatePacketRanges()
        {
            foreach (var candidate in _activeCandidates)
                candidate.RangeValid = false;
        }

        public void CompletePacketRanges(TsRepairSourceAnalysis source)
        {
            if (!_hasPacketRanges)
                return;
            var sourcePath = source.FilePath;
            foreach (var gap in Mapping.ReferenceState.Track.Gaps)
            {
                var ranges = gap.Candidates.Where(item =>
                    item.SourcePath == sourcePath && item.SourcePid == Mapping.SourcePid &&
                    item.SourcePacketRange is { PayloadPacketCount: > MaxRepairPacketsPerGap }).ToArray();
                foreach (var candidate in ranges)
                {
                    // 固定偏移无法修复区间内部的辅助源时钟异常，不能直接写回仍需校正的原始包。
                    var sourceClockChanges = HasTimelineChangesInRange(source, Mapping.SourcePid, candidate.SourcePacketRange!);
                    if (ranges.Length == 1 && !sourceClockChanges && Mapping.Match.TimestampOffset90k is { } offset &&
                        candidate.SourceAnchorPts90k != long.MinValue && gap.ReferencePts90k != long.MinValue &&
                        Math.Abs(candidate.SourceAnchorPts90k + offset - gap.ReferencePts90k) <= LargeGapMatchTolerance90k)
                    {
                        MarkGapCompleted(_gapStarts[gap.BeforeAnchor[0]].First(state =>
                            ReferenceEquals(state.Gap, gap) && state.Edges is null));
                        continue;
                    }
                    gap.Candidates.Remove(candidate);
                    Mapping.Match.RepairedGapCount--;
                }
            }
        }

        /// <summary>
        /// 静音、静止画面等内容的包会在不同时刻重复出现，主扫描采用的首个位置多半不是缺口所在的时刻。
        /// 时间差可靠时放弃这样的结果，改由 <see cref="TimedPacketGapMatcher"/> 在对应时刻重新查找。
        /// </summary>
        public void PrepareTimedPacketSearch(TsRepairSourceAnalysis source)
        {
            if (!HasConsistentTimestampOffset || !Mapping.ReferenceState.SupportsElementaryFallback)
                return;
            foreach (var state in _gapStates)
            {
                var gap = state.Gap;
                if (state.StartCount == 0 || state.EndCount == 0 || state is { StartCount: 1, EndCount: 1 } ||
                    gap.ReferencePts90k == long.MinValue || gap.NextPesDistance90k is null)
                {
                    continue;
                }
                Mapping.Match.RepairedGapCount -= gap.Candidates.RemoveAll(item =>
                    item.SourcePid == Mapping.SourcePid && item.ElementaryPayload is null &&
                    string.Equals(item.SourcePath, source.FilePath, StringComparison.Ordinal));
                state.Completed = false;
                state.SearchesByTime = true;
            }
        }

        /// <summary>两侧的包与辅助源对不上的缺口，采用连同这些包一起替换的结果。</summary>
        public void CompleteGapEdges(TsRepairSourceAnalysis source)
        {
            foreach (var state in _gapEdgeStates)
            {
                var gap = state.Gap;
                if (HasPacketCandidate(gap) || state.IsAmbiguous || state.EndCount != 1 ||
                    state.EdgeCandidate is not { } candidate ||
                    Mapping.Match.TimestampOffset90k is not { } offset ||
                    candidate.SourceAnchorPts90k == long.MinValue ||
                    state.Edges!.OuterBeforePts90k == long.MinValue ||
                    Math.Abs(candidate.SourceAnchorPts90k + offset - state.Edges.OuterBeforePts90k) >
                    LargeGapMatchTolerance90k ||
                    candidate.SourcePacketOffsets.Length == 0 &&
                    HasTimelineChangesInRange(source, Mapping.SourcePid, candidate.SourcePacketRange!))
                {
                    continue;
                }
                if (!gap.Candidates.Any(item => item.SourcePid == candidate.SourcePid &&
                        string.Equals(item.SourcePath, candidate.SourcePath, StringComparison.Ordinal)))
                {
                    Mapping.Match.RepairedGapCount++;
                }
                gap.Candidates.Add(candidate);
            }
        }

        private static bool HasPacketCandidate(TsRepairGap gap) =>
            gap.Candidates.Any(item => item.ElementaryPayload is null);

        public void ObserveAdaptationPacket()
        {
            if (_activeCandidates.Count > 0)
                _packetOrdinal++;
        }

        /// <summary>补入内容之后的下一个 PES 须与参考源缺口后的下一个 PES 同一时刻，否则缺失的远不止这几个包。</summary>
        private void VerifyNextPes(string sourcePath, long donorPts90k)
        {
            for (var index = _candidatesAwaitingNextPes.Count - 1; index >= 0; index--)
            {
                var (state, beforePts90k) = _candidatesAwaitingNextPes[index];
                if (donorPts90k == beforePts90k || donorPts90k == long.MinValue)
                    continue;
                RemoveAtSwapBack(_candidatesAwaitingNextPes, index);
                if (TsTimelineRepairService.Distance(
                        donorPts90k - beforePts90k, state.Gap.NextPesDistance90k!.Value) <= LargeGapPesBoundaryTolerance90k)
                {
                    continue;
                }
                Mapping.Match.RepairedGapCount -= state.Gap.Candidates.RemoveAll(item =>
                    item.SourcePid == Mapping.SourcePid &&
                    string.Equals(item.SourcePath, sourcePath, StringComparison.Ordinal));
            }
        }

        public void ProcessPacket(ulong hash, long fileOffset, string sourcePath, long donorPts90k)
        {
            // 只在候选存续期间推进计数，无缺口的普通输入不逐包写入这项状态。
            if (_activeCandidates.Count > 0)
                _packetOrdinal++;
            if (_candidatesAwaitingNextPes.Count > 0)
                VerifyNextPes(sourcePath, donorPts90k);
            if (Mapping.ReferenceState.SampleHashes.Contains(hash))
            {
                MatchedSamples.Add(hash);
                if (donorPts90k != long.MinValue && _timestampOffsetHashes.Add(hash) &&
                    Mapping.ReferenceState.SamplePts90k.TryGetValue(hash, out var referencePts90k))
                {
                    _timestampOffsets.Add(referencePts90k - donorPts90k);
                }
            }

            for (var index = _activeCandidates.Count - 1; index >= 0; index--)
            {
                var candidate = _activeCandidates[index];
                if (fileOffset - candidate.StartOffset >= MaxAnchoredGapBytes)
                    candidate.RangeValid = false;
                candidate.Append(hash, fileOffset, _packetOrdinal);
                if (candidate.TryComplete(sourcePath, Mapping.SourcePid))
                {
                    if (candidate.State.Edges is not null)
                    {
                        RemoveAtSwapBack(_activeCandidates, index);
                        candidate.State.PacketActive = false;
                        continue;
                    }
                    Mapping.Match.RepairedGapCount++;
                    if (candidate.Gap.NextPesDistance90k is not null && candidate.BeforePts90k != long.MinValue &&
                        !IsUnambiguousAnchor(candidate.Gap.AfterAnchor))
                        _candidatesAwaitingNextPes.Add((candidate.State, candidate.BeforePts90k));
                    if (candidate.PayloadPacketCount <= MaxRepairPacketsPerGap + AnchorLength)
                        MarkGapCompleted(candidate.State);
                    else
                        _hasPacketRanges = true;
                    RemoveAtSwapBack(_activeCandidates, index);
                    candidate.State.PacketActive = false;
                }
                else if (!candidate.CanUseRange &&
                         candidate.PayloadPacketCount >= MaxRepairPacketsPerGap + AnchorLength)
                {
                    RemoveAtSwapBack(_activeCandidates, index);
                    candidate.State.PacketActive = false;
                }
            }

            EnqueueHash(_recentHashes, hash);
            if (_recentHashes.Count != AnchorLength)
                return;
            if (_gapEnds.Count > 0 && _gapEnds.TryGetValue(_recentHashes.Peek(), out var ends))
            {
                foreach (var state in ends)
                    if (_recentHashes.SequenceEqual(state.AfterAnchor))
                        state.EndCount++;
            }
            if (!_gapStarts.TryGetValue(_recentHashes.Peek(), out var gaps))
                return;
            var recent = _recentHashes.ToArray();
            foreach (var gapState in gaps)
            {
                var gap = gapState.Gap;
                if (gapState.Edges is not null)
                {
                    TryStartGapEdges(gapState, recent, fileOffset, donorPts90k);
                    continue;
                }
                if (!recent.AsSpan().SequenceEqual(gap.BeforeAnchor))
                    continue;
                gapState.StartCount++;
                var hasCandidate = false;
                for (var candidateIndex = 0; candidateIndex < gap.Candidates.Count; candidateIndex++)
                {
                    var existing = gap.Candidates[candidateIndex];
                    if (existing.SourcePid == Mapping.SourcePid &&
                        string.Equals(existing.SourcePath, sourcePath, StringComparison.Ordinal) &&
                        existing.SourcePacketRange is not { PayloadPacketCount: > MaxRepairPacketsPerGap })
                    {
                        hasCandidate = true;
                        break;
                    }
                }
                if (CountActiveCandidates(edges: false) >= 64 || gapState.Completed || gapState.PacketActive ||
                    gapState.PacketRangeMatchCount >= 2 || hasCandidate)
                {
                    continue;
                }
                _activeCandidates.Add(new ActiveGapCandidate(gapState, fileOffset + PacketSize,
                    _packetOrdinal, donorPts90k));
                gapState.PacketActive = true;
            }
        }

        // 两类候选各自限量，缺口两侧包的查找不占用普通查找的名额。
        private int CountActiveCandidates(bool edges)
        {
            var count = 0;
            foreach (var candidate in _activeCandidates)
                if (candidate.State.Edges is not null == edges)
                    count++;
            return count;
        }

        private void TryStartGapEdges(GapSearchState state, ulong[] recent, long fileOffset, long donorPts90k)
        {
            if (state.IsAmbiguous || HasPacketCandidate(state.Gap) ||
                !recent.AsSpan().SequenceEqual(state.BeforeAnchor))
            {
                return;
            }
            // 起点在辅助源中多次出现时无法确定对应哪一处。
            if (state.PacketActive || state.EdgeCandidate is not null)
            {
                state.IsAmbiguous = true;
                return;
            }
            if (CountActiveCandidates(edges: true) >= 64)
                return;
            _activeCandidates.Add(new ActiveGapCandidate(state, fileOffset + PacketSize, _packetOrdinal, donorPts90k));
            state.PacketActive = true;
        }

        public void ProcessElementaryPayload(
            ReadOnlySpan<byte> payload,
            string sourcePath,
            long donorPts90k,
            bool startsNewPes,
            ReadOnlySpan<byte> pesHeader)
        {
            if (!Mapping.ReferenceState.SupportsElementaryFallback || payload.IsEmpty)
                return;

            // 带 PTS 的缺口在主扫描完成后按时间窗口并行匹配；这里只保留
            // 无法按时间定位的少量缺口，避免再次退化为整条 ES 的串行热点。
            var needsGapSearch = _completedElementaryGapCount < _untimedElementaryGapCount;
            if (!needsGapSearch)
            {
                if (_wasScanningElementaryGaps)
                    ResetElementaryGapSearchState();
                _wasScanningElementaryGaps = false;
            }
            else
            {
                _wasScanningElementaryGaps = true;
            }
            if (!needsGapSearch)
                return;

            if (startsNewPes)
            {
                foreach (var candidate in _activeElementaryCandidates)
                    candidate.BeginPes(pesHeader);
            }
            foreach (var candidate in _activeElementaryCandidates)
                candidate.BeginPacket();

            // PES 头的组织方式和边界可能因复用器而异，因此辅助源侧把 ES 视为连续字节流；
            // 是否会跨越参考源 PES 边界，已由参考源记录的 PES 剩余长度单独约束。

            foreach (var value in payload)
            {
                if (_elementaryGapStarts.Count == 0)
                    continue;
                for (var index = _activeElementaryCandidates.Count - 1; index >= 0; index--)
                {
                    var candidate = _activeElementaryCandidates[index];
                    if (candidate.State.Completed)
                    {
                        candidate.State.ElementaryActive = false;
                        RemoveAtSwapBack(_activeElementaryCandidates, index);
                        continue;
                    }
                    candidate.Append(value);
                    if (candidate.TryComplete(sourcePath, Mapping.SourcePid, out var added))
                    {
                        if (added)
                        {
                            Mapping.Match.RepairedGapCount++;
                            UsedElementaryFallback = true;
                            MarkGapCompleted(candidate.State);
                        }
                        RemoveAtSwapBack(_activeElementaryCandidates, index);
                        candidate.State.ElementaryActive = false;
                    }
                    else if (candidate.Bytes.Count >= candidate.MaximumByteCount)
                    {
                        RemoveAtSwapBack(_activeElementaryCandidates, index);
                        candidate.State.ElementaryActive = false;
                    }
                }

                AppendElementaryByte(value);
                if (_elementaryWindowCount != ElementaryAnchorLength ||
                    !_elementaryGapStarts.TryGetValue(_elementaryWindowHash, out var gaps))
                {
                    continue;
                }
                foreach (var gapState in gaps)
                {
                    if (gapState.Completed)
                        continue;
                    var gap = gapState.Gap;
                    if (gap.ReferencePts90k != long.MinValue)
                        continue;
                    var hasCandidate = false;
                    for (var candidateIndex = 0; candidateIndex < gap.Candidates.Count; candidateIndex++)
                    {
                        var existing = gap.Candidates[candidateIndex];
                        if (existing.SourcePid == Mapping.SourcePid &&
                            string.Equals(existing.SourcePath, sourcePath, StringComparison.Ordinal))
                        {
                            hasCandidate = true;
                            break;
                        }
                    }
                    if (_activeElementaryCandidates.Count >= 64 || gapState.ElementaryActive ||
                        hasCandidate ||
                        !ElementaryWindowEquals(gap.BeforeElementaryAnchor!))
                    {
                        continue;
                    }
                    _activeElementaryCandidates.Add(new ActiveElementaryGapCandidate(gapState));
                    gapState.ElementaryActive = true;
                }
            }
        }

        private void MarkGapCompleted(GapSearchState state)
        {
            if (state.Completed)
                return;
            state.Completed = true;
            if (state.ElementaryEligible && state.Gap.ReferencePts90k == long.MinValue)
                _completedElementaryGapCount++;
        }

        private void ResetElementaryGapSearchState()
        {
            _elementaryWindowStart = 0;
            _elementaryWindowCount = 0;
            _elementaryWindowHash = 0;
            foreach (var candidate in _activeElementaryCandidates)
                candidate.State.ElementaryActive = false;
            _activeElementaryCandidates.Clear();
        }

        public void RemoveUnconfirmedElementaryCandidates(string sourcePath)
        {
            var removed = 0;
            foreach (var gap in Mapping.ReferenceState.Track.Gaps)
            {
                removed += gap.Candidates.RemoveAll(item =>
                    item.ElementaryPayload is not null && item.SourcePid == Mapping.SourcePid &&
                    string.Equals(item.SourcePath, sourcePath, StringComparison.Ordinal));
            }
            Mapping.Match.RepairedGapCount = Math.Max(0, Mapping.Match.RepairedGapCount - removed);
            UsedElementaryFallback = false;
        }

        public void RemoveAllCandidates(string sourcePath)
        {
            var removed = 0;
            foreach (var gap in Mapping.ReferenceState.Track.Gaps)
            {
                removed += gap.Candidates.RemoveAll(item =>
                    item.SourcePid == Mapping.SourcePid &&
                    string.Equals(item.SourcePath, sourcePath, StringComparison.Ordinal));
            }
            Mapping.Match.RepairedGapCount = Math.Max(0, Mapping.Match.RepairedGapCount - removed);
            UsedElementaryFallback = false;
        }

        /// <summary>多数样本得出同一个时间差。</summary>
        public bool HasConsistentTimestampOffset { get; private set; }

        public void BorrowTimestampOffset(DonorTrackState other)
        {
            Mapping.Match.TimestampOffset90k = other.Mapping.Match.TimestampOffset90k;
            HasConsistentTimestampOffset = other.HasConsistentTimestampOffset;
        }

        public void CompleteTimestampOffset()
        {
            if (_timestampOffsets.Count < MinimumElementarySampleMatches)
                return;
            // 压缩视频中仍可能出现少量重复负载。先按 0.1 秒偏移聚类，再取最大簇
            // 的中位数，避免单个重复镜头把后续目标 ES 窗口带到错误时刻。
            var cluster = _timestampOffsets
                .GroupBy(value => (long)Math.Round(value / 9_000.0))
                .OrderByDescending(group => group.Count())
                .First();
            if (cluster.Count() < MinimumElementarySampleMatches)
                return;
            var values = cluster.Order().ToArray();
            Mapping.Match.TimestampOffset90k = values[values.Length / 2];
            HasConsistentTimestampOffset = values.Length * 2 > _timestampOffsets.Count;
        }

        public List<ElementaryGapSearchJob> CreateTimedElementarySearchJobs(
            IReadOnlyList<DonorTimestampIndexEntry> timestampIndex,
            string sourcePath,
            long fileSize)
        {
            if (timestampIndex.Count == 0)
                return [];

            // 参考时间减去两份录制的稳健时间戳偏移，得到辅助源中的目标时间。
            // 相邻 ±2 秒区间先合并，避免异常密集处对同一批文件数据反复读取。
            var timestampOffset90k = Mapping.Match.TimestampOffset90k ?? 0;
            var pending = _gapStates
                .Where(state => !state.Completed && (state.ElementaryEligible || state.SearchesByTime) &&
                                state.Gap.ReferencePts90k != long.MinValue)
                .Select(state => (State: state,
                    DonorPts90k: state.Gap.ReferencePts90k - timestampOffset90k))
                .Where(item => !item.State.SearchesByTime || !IsTimeRepeated(timestampIndex, item.DonorPts90k))
                .OrderBy(item => item.DonorPts90k)
                .ToArray();
            if (pending.Length == 0)
                return [];
            foreach (var item in pending)
                item.State.SearchTargetPts90k = item.DonorPts90k;

            var windows = new List<ElementaryGapSearchWindow>();
            foreach (var item in pending)
            {
                var startPts90k = item.DonorPts90k - ElementaryGapSearchPadding90k;
                var endPts90k = item.DonorPts90k + ElementaryGapSearchPadding90k;
                if (item.State.SearchesByTime)
                    endPts90k += Math.Clamp(
                        item.State.Gap.NextPesDistance90k ?? 0, 0, MaxElementarySearchWindowDuration90k);
                var startsNewWindow = windows.Count == 0;
                if (!startsNewWindow)
                {
                    var current = windows[^1];
                    // 密集异常若无限串联成一个大窗口，第二阶段仍会退化为单核长任务。
                    // 限制单任务跨度和目标数；新旧窗口可以重叠，但每个缺口只归属一个任务。
                    startsNewWindow = startPts90k > current.EndPts90k ||
                                      current.GapStates.Count >= MaxElementaryGapsPerSearchTask ||
                                      Math.Max(current.EndPts90k, endPts90k) - current.StartPts90k >
                                      MaxElementarySearchWindowDuration90k;
                }
                if (startsNewWindow)
                {
                    windows.Add(new ElementaryGapSearchWindow(startPts90k, endPts90k));
                }
                else
                {
                    windows[^1].EndPts90k = Math.Max(windows[^1].EndPts90k, endPts90k);
                }
                windows[^1].GapStates.Add(item.State);
            }

            var jobs = new List<ElementaryGapSearchJob>(windows.Count);
            foreach (var window in windows)
            {
                var centerPts90k = window.StartPts90k + (window.EndPts90k - window.StartPts90k) / 2;
                var closestIndex = FindClosestTimestampIndex(timestampIndex, centerPts90k);
                if (closestIndex < 0 || Math.Abs(timestampIndex[closestIndex].Pts90k - centerPts90k) >
                    ElementaryGapSearchPadding90k * 2)
                {
                    continue;
                }

                var startIndex = closestIndex;
                while (startIndex > 0 &&
                       timestampIndex[startIndex - 1].Pts90k <= timestampIndex[startIndex].Pts90k &&
                       timestampIndex[startIndex - 1].Pts90k >=
                       window.StartPts90k - DonorTimestampIndexInterval90k)
                {
                    startIndex--;
                }
                if (startIndex > 0)
                    startIndex--;

                var endIndex = closestIndex;
                while (endIndex + 1 < timestampIndex.Count &&
                       timestampIndex[endIndex + 1].Pts90k >= timestampIndex[endIndex].Pts90k &&
                       timestampIndex[endIndex + 1].Pts90k <=
                       window.EndPts90k + DonorTimestampIndexInterval90k)
                {
                    endIndex++;
                }
                if (endIndex + 1 < timestampIndex.Count)
                    endIndex++;

                var startOffset = timestampIndex[startIndex].FileOffset;
                var endOffset = endIndex + 1 < timestampIndex.Count
                    ? timestampIndex[endIndex + 1].FileOffset
                    : fileSize;
                if (endOffset <= startOffset)
                    continue;
                jobs.Add(new ElementaryGapSearchJob(
                    this, sourcePath, Mapping.SourcePid, startOffset, Math.Min(endOffset, fileSize),
                    window.GapStates.ToArray(), Mapping.TimelineNormalizer));
            }
            return jobs;
        }

        /// <summary>辅助源的时间离开这一时刻后又回来，同一时刻对应多处内容，不能擅自选择其中一处。</summary>
        private static bool IsTimeRepeated(IReadOnlyList<DonorTimestampIndexEntry> timestampIndex, long pts90k)
        {
            var visited = false;
            var left = false;
            foreach (var entry in timestampIndex)
            {
                var distance90k = Math.Abs(entry.Pts90k - pts90k);
                if (distance90k <= DonorTimestampIndexInterval90k)
                {
                    if (left)
                        return true;
                    visited = true;
                }
                else if (visited && distance90k > ElementaryGapSearchPadding90k)
                {
                    left = true;
                }
            }
            return false;
        }

        public void ApplyTimedSearchResult(TsRepairGapCandidate candidate)
        {
            Mapping.Match.RepairedGapCount++;
            UsedElementaryFallback |= candidate.ElementaryPayload is not null;
        }

        private static int FindClosestTimestampIndex(
            IReadOnlyList<DonorTimestampIndexEntry> values,
            long targetPts90k)
        {
            var closestIndex = -1;
            var closestDistance = long.MaxValue;
            for (var index = 0; index < values.Count; index++)
            {
                var distance = Math.Abs(values[index].Pts90k - targetPts90k);
                if (distance >= closestDistance)
                    continue;
                closestDistance = distance;
                closestIndex = index;
            }
            return closestIndex;
        }

        private void AppendElementaryByte(byte value)
        {
            if (_elementaryWindowCount < ElementaryAnchorLength)
            {
                var index = (_elementaryWindowStart + _elementaryWindowCount) % ElementaryAnchorLength;
                _elementaryWindow[index] = value;
                _elementaryWindowHash = _elementaryWindowHash * ElementaryHashBase + value + 1UL;
                _elementaryWindowCount++;
                return;
            }

            var oldest = _elementaryWindow[_elementaryWindowStart];
            _elementaryWindowHash -= (oldest + 1UL) * ElementaryHashOldestFactor;
            _elementaryWindowHash = _elementaryWindowHash * ElementaryHashBase + value + 1UL;
            _elementaryWindow[_elementaryWindowStart] = value;
            _elementaryWindowStart = (_elementaryWindowStart + 1) % ElementaryAnchorLength;
        }

        private bool ElementaryWindowEquals(ReadOnlySpan<byte> expected)
        {
            for (var index = 0; index < ElementaryAnchorLength; index++)
            {
                if (_elementaryWindow[(_elementaryWindowStart + index) % ElementaryAnchorLength] != expected[index])
                    return false;
            }
            return true;
        }

        private void ResetElementaryWindowAndCandidates()
        {
            _elementaryWindowStart = 0;
            _elementaryWindowCount = 0;
            _elementaryWindowHash = 0;
            foreach (var candidate in _activeElementaryCandidates)
                candidate.State.ElementaryActive = false;
            _activeElementaryCandidates.Clear();
        }

        private void ResetElementaryState() => ResetElementaryWindowAndCandidates();
    }

    private static bool QueueEndsWithPesAnchors(
        Queue<DonorPesInfo> values, IReadOnlyList<TsRepairPesSignature> suffix)
    {
        if (values.Count < suffix.Count)
            return false;
        var skip = values.Count - suffix.Count;
        var index = 0;
        foreach (var value in values)
        {
            if (skip > 0)
            {
                skip--;
                continue;
            }
            if (value.Signature != suffix[index++])
                return false;
        }
        return index == suffix.Count;
    }

    /// <summary>从菁彩声的 9 字节帧头计算帧长。</summary>
    internal static bool TryGetAv3aFrameLength(ReadOnlySpan<byte> header, out int frameLength) =>
        AudioFrameTracker.TryGetAv3aFrameLength(header, out frameLength);

    private sealed class AudioFrameTracker(TsRepairElementaryKind kind)
    {
        private const int RequiredConfirmedFrames = 2;
        private const int Av3aFrameSamples = 1_024;
        private static readonly int[] Mpeg1Layer1Bitrates =
            [32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448];
        private static readonly int[] Mpeg1Layer2Bitrates =
            [32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384];
        private static readonly int[] Mpeg1Layer3Bitrates =
            [32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
        private static readonly int[] Mpeg2Layer1Bitrates =
            [32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256];
        private static readonly int[] Mpeg2Layer2Or3Bitrates =
            [8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
        private static readonly int[] MpegSampleRates = [44_100, 48_000, 32_000];
        private static readonly int[] Av3aSampleRates =
            [192_000, 96_000, 48_000, 44_100, 32_000, 24_000, 22_050, 16_000, 8_000];
        private static readonly int[][] Av3aBitrates =
        [
            [16_000, 32_000, 44_000, 56_000, 64_000, 72_000, 80_000, 96_000, 128_000, 144_000, 164_000, 192_000],
            [24_000, 32_000, 48_000, 64_000, 80_000, 96_000, 128_000, 144_000, 192_000, 256_000, 320_000],
            [192_000, 256_000, 320_000, 384_000, 448_000, 512_000, 640_000, 720_000, 144_000, 96_000, 128_000, 160_000],
            [192_000, 480_000, 256_000, 384_000, 576_000, 640_000, 128_000, 160_000],
            [],
            [],
            [48_000, 96_000, 128_000, 192_000, 256_000],
            [152_000, 320_000, 480_000, 576_000],
            [176_000, 384_000, 576_000, 704_000, 256_000, 448_000],
            [216_000, 480_000, 576_000, 384_000, 768_000],
            [240_000, 608_000, 384_000, 512_000, 832_000],
            [48_000, 96_000, 128_000, 192_000, 256_000],
            [192_000, 256_000, 320_000, 384_000, 480_000, 512_000, 640_000],
            [256_000, 320_000, 384_000, 512_000, 640_000, 896_000]
        ];

        private readonly byte[] _header = new byte[GetHeaderLength(kind)];
        private int _headerCount;
        private int _bytesRemaining;
        private int _confirmedFrames;
        private bool _expectingAlignedHeader;

        public int? BytesRemainingInConfirmedFrame =>
            _confirmedFrames >= RequiredConfirmedFrames && _bytesRemaining > 0
                ? _bytesRemaining
                : null;

        public void Process(ReadOnlySpan<byte> payload)
        {
            while (!payload.IsEmpty)
            {
                if (_bytesRemaining == 0)
                {
                    ProcessByte(payload[0]);
                    payload = payload[1..];
                    continue;
                }

                // 已确认帧内的数据无需逐字节检查，整段跳过可把热路径降为每个 TS
                // 负载一次减法；只有最多 9 字节的下一帧头需要逐字节解析。
                var consumed = Math.Min(_bytesRemaining, payload.Length);
                _bytesRemaining -= consumed;
                payload = payload[consumed..];
                if (_bytesRemaining == 0)
                {
                    _headerCount = 0;
                    _expectingAlignedHeader = true;
                }
            }
        }

        public void Reset()
        {
            _headerCount = 0;
            _bytesRemaining = 0;
            _confirmedFrames = 0;
            _expectingAlignedHeader = false;
        }

        private void ProcessByte(byte value)
        {
            if (_bytesRemaining > 0)
            {
                _bytesRemaining--;
                if (_bytesRemaining == 0)
                {
                    _headerCount = 0;
                    _expectingAlignedHeader = true;
                }
                return;
            }

            if (_headerCount < _header.Length)
            {
                _header[_headerCount++] = value;
            }
            else
            {
                _header.AsSpan(1).CopyTo(_header);
                _header[^1] = value;
            }

            if (_headerCount < _header.Length)
                return;

            if (TryGetFrameLength(_header, out var frameLength))
            {
                // 第一次同步可能只是压缩负载中的偶然字节；只有下一帧也恰好落在计算出的
                // 边界上才认为帧结构可信，避免用单个短同步字放宽修复条件。
                _confirmedFrames = _expectingAlignedHeader
                    ? Math.Min(RequiredConfirmedFrames, _confirmedFrames + 1)
                    : 1;
                _bytesRemaining = frameLength - _header.Length;
                _headerCount = 0;
                _expectingAlignedHeader = _bytesRemaining == 0;
                return;
            }

            if (_expectingAlignedHeader)
            {
                _confirmedFrames = 0;
                _expectingAlignedHeader = false;
            }
        }

        private bool TryGetFrameLength(ReadOnlySpan<byte> header, out int frameLength) => kind switch
        {
            TsRepairElementaryKind.MpegAudio => TryGetMpegAudioFrameLength(header, out frameLength),
            TsRepairElementaryKind.AacAdts => TryGetAdtsFrameLength(header, out frameLength),
            TsRepairElementaryKind.AacLatm => TryGetLatmFrameLength(header, out frameLength),
            TsRepairElementaryKind.Av3a => TryGetAv3aFrameLength(header, out frameLength),
            _ => Fail(out frameLength)
        };

        private static int GetHeaderLength(TsRepairElementaryKind elementaryKind) => elementaryKind switch
        {
            TsRepairElementaryKind.MpegAudio => 4,
            TsRepairElementaryKind.AacAdts => 7,
            TsRepairElementaryKind.AacLatm => 3,
            TsRepairElementaryKind.Av3a => 9,
            _ => throw new ArgumentOutOfRangeException(nameof(elementaryKind))
        };

        private static bool TryGetMpegAudioFrameLength(ReadOnlySpan<byte> header, out int frameLength)
        {
            frameLength = 0;
            var value = BinaryPrimitives.ReadUInt32BigEndian(header);
            if ((value & 0xFFE00000u) != 0xFFE00000u)
                return false;

            var version = (int)((value >> 19) & 0x03);
            var layer = (int)((value >> 17) & 0x03);
            var bitrateIndex = (int)((value >> 12) & 0x0F);
            var sampleRateIndex = (int)((value >> 10) & 0x03);
            if (version == 1 || layer == 0 || bitrateIndex is 0 or 15 || sampleRateIndex == 3)
                return false;

            var bitrateTable = version == 3
                ? layer switch
                {
                    3 => Mpeg1Layer1Bitrates,
                    2 => Mpeg1Layer2Bitrates,
                    _ => Mpeg1Layer3Bitrates
                }
                : layer == 3
                    ? Mpeg2Layer1Bitrates
                    : Mpeg2Layer2Or3Bitrates;
            var bitrate = bitrateTable[bitrateIndex - 1] * 1_000;
            var sampleRate = MpegSampleRates[sampleRateIndex] / (version == 3 ? 1 : version == 2 ? 2 : 4);
            var padding = (int)((value >> 9) & 1);
            frameLength = layer switch
            {
                3 => ((12 * bitrate / sampleRate) + padding) * 4,
                2 => 144 * bitrate / sampleRate + padding,
                _ => (version == 3 ? 144 : 72) * bitrate / sampleRate + padding
            };
            return frameLength >= header.Length;
        }

        private static bool TryGetAdtsFrameLength(ReadOnlySpan<byte> header, out int frameLength)
        {
            frameLength = 0;
            if (header[0] != 0xFF || (header[1] & 0xF6) != 0xF0 || (header[2] & 0x3C) == 0x3C)
                return false;
            frameLength = ((header[3] & 0x03) << 11) | (header[4] << 3) | (header[5] >> 5);
            var actualHeaderLength = (header[1] & 1) != 0 ? 7 : 9;
            return frameLength >= actualHeaderLength;
        }

        private static bool TryGetLatmFrameLength(ReadOnlySpan<byte> header, out int frameLength)
        {
            var value = (header[0] << 16) | (header[1] << 8) | header[2];
            frameLength = 0;
            if ((value & 0xFFE000) != 0x56E000)
                return false;
            frameLength = 3 + (value & 0x1FFF);
            return frameLength >= 7;
        }

        internal static bool TryGetAv3aFrameLength(ReadOnlySpan<byte> header, out int frameLength)
        {
            frameLength = 0;
            var bitOffset = 0;
            if (ReadBits(header, ref bitOffset, 12) != 0xFFF ||
                ReadBits(header, ref bitOffset, 4) != 2)
            {
                return false;
            }

            bitOffset += 4;
            var codingProfile = ReadBits(header, ref bitOffset, 3);
            var sampleRateIndex = ReadBits(header, ref bitOffset, 4);
            if ((uint)sampleRateIndex >= Av3aSampleRates.Length)
                return false;
            var sampleRate = Av3aSampleRates[sampleRateIndex];
            bitOffset += 8;

            var channelIndex = -1;
            long totalBitrate;
            if (codingProfile == 0)
            {
                channelIndex = ReadBits(header, ref bitOffset, 7);
                if (!IsValidAv3aChannelIndex(channelIndex, allowMono: true))
                    return false;
                totalBitrate = 0;
            }
            else if (codingProfile == 1)
            {
                var soundbedType = ReadBits(header, ref bitOffset, 2);
                if (soundbedType == 0)
                {
                    var objects = ReadBits(header, ref bitOffset, 7) + 1;
                    var objectBitrateIndex = ReadBits(header, ref bitOffset, 4);
                    if (!TryGetAv3aBitrate(0, objectBitrateIndex, out var objectBitrate))
                        return false;
                    totalBitrate = (long)objectBitrate * objects;
                }
                else if (soundbedType == 1)
                {
                    channelIndex = ReadBits(header, ref bitOffset, 7);
                    var soundbedBitrateIndex = ReadBits(header, ref bitOffset, 4);
                    var objects = ReadBits(header, ref bitOffset, 7) + 1;
                    var objectBitrateIndex = ReadBits(header, ref bitOffset, 4);
                    if (!IsValidAv3aChannelIndex(channelIndex, allowMono: false) ||
                        !TryGetAv3aBitrate(channelIndex, soundbedBitrateIndex, out var soundbedBitrate) ||
                        !TryGetAv3aBitrate(0, objectBitrateIndex, out var objectBitrate))
                    {
                        return false;
                    }
                    totalBitrate = soundbedBitrate + (long)objectBitrate * objects;
                }
                else
                {
                    return false;
                }
            }
            else if (codingProfile == 2)
            {
                channelIndex = ReadBits(header, ref bitOffset, 4) switch
                {
                    0 => 11,
                    1 => 12,
                    2 => 13,
                    _ => -1
                };
                if (channelIndex < 0)
                    return false;
                totalBitrate = 0;
            }
            else
            {
                return false;
            }

            bitOffset += 2;
            if (codingProfile != 1)
            {
                var bitrateIndex = ReadBits(header, ref bitOffset, 4);
                if (!TryGetAv3aBitrate(channelIndex, bitrateIndex, out var bitrate))
                    return false;
                totalBitrate = bitrate;
            }

            if (totalBitrate <= 0)
                return false;
            var numerator = totalBitrate * Av3aFrameSamples;
            frameLength = sampleRate == 44_100
                ? (int)(((numerator / sampleRate) + 7) / 8)
                : (int)((numerator + sampleRate * 8L - 1) / (sampleRate * 8L));
            return frameLength >= header.Length;
        }

        private static bool IsValidAv3aChannelIndex(int channelIndex, bool allowMono) =>
            channelIndex is >= 0 and <= 10 && channelIndex is not (4 or 5) &&
            (allowMono || channelIndex != 0);

        private static bool TryGetAv3aBitrate(int channelIndex, int bitrateIndex, out int bitrate)
        {
            bitrate = 0;
            if ((uint)channelIndex >= Av3aBitrates.Length)
                return false;
            var table = Av3aBitrates[channelIndex];
            if ((uint)bitrateIndex >= table.Length)
                return false;
            bitrate = table[bitrateIndex];
            return bitrate > 0;
        }

        private static int ReadBits(ReadOnlySpan<byte> data, ref int bitOffset, int count)
        {
            var result = 0;
            for (var index = 0; index < count; index++, bitOffset++)
                result = (result << 1) | ((data[bitOffset >> 3] >> (7 - (bitOffset & 7))) & 1);
            return result;
        }

        private static bool Fail(out int value)
        {
            value = 0;
            return false;
        }
    }

    private sealed class GapSearchState(TsRepairGap gap, TsRepairGapEdges? edges = null)
    {
        public TsRepairGap Gap { get; } = gap;
        /// <summary>不为 null 时用外侧锚点查找，连同缺口两侧的参考包一起替换。</summary>
        public TsRepairGapEdges? Edges { get; } = edges;
        public ulong[] BeforeAnchor { get; } = edges?.OuterBeforeAnchor ?? gap.BeforeAnchor;
        public ulong[] AfterAnchor { get; } = edges?.OuterAfterAnchor.ToArray() ?? gap.AfterAnchor;
        public TsRepairGapCandidate? EdgeCandidate { get; set; }
        public bool IsAmbiguous { get; set; }
        /// <summary>前后锚点在辅助源中各自出现的次数；不止一次时，仅凭包内容无法确定位置。</summary>
        public int StartCount { get; set; }
        public int EndCount { get; set; }
        /// <summary>锚点是重复内容，改为只在对应时刻的 PES 中查找。</summary>
        public bool SearchesByTime { get; set; }
        public bool ElementaryEligible { get; set; }
        public bool Completed { get; set; }
        public bool PacketActive { get; set; }
        public int PacketRangeMatchCount { get; set; }
        public bool ElementaryActive { get; set; }
        public long SearchTargetPts90k { get; set; } = long.MinValue;
    }

    private sealed class ElementaryGapSearchWindow(long startPts90k, long endPts90k)
    {
        public long StartPts90k { get; } = startPts90k;
        public long EndPts90k { get; set; } = endPts90k;
        public List<GapSearchState> GapStates { get; } = [];
    }

    private sealed class ElementaryGapSearchJob(
        DonorTrackState owner,
        string sourcePath,
        int sourcePid,
        long startOffset,
        long endOffset,
        GapSearchState[] gapStates,
        TimelineTimestampNormalizer? timelineNormalizer)
    {
        public DonorTrackState Owner { get; } = owner;
        public string SourcePath { get; } = sourcePath;
        public int SourcePid { get; } = sourcePid;
        public long StartOffset { get; } = startOffset;
        public long EndOffset { get; } = endOffset;
        public GapSearchState[] GapStates { get; } = gapStates;
        public TimelineTimestampNormalizer? TimelineNormalizer { get; } = timelineNormalizer;
        public List<ElementaryGapCandidateResult> Results { get; set; } = [];
    }

    private sealed class TimelineTimestampNormalizer(
        TsTimelineRepairAnalysis analysis,
        int pcrPid,
        long syncOffset)
    {
        public long Normalize(long timestamp90k, long fileOffset)
        {
            if (timestamp90k == long.MinValue)
                return timestamp90k;
            var packetIndex = Math.Max(0, (fileOffset - syncOffset) / PacketSize);
            return timestamp90k + TsTimelineRepairService.GetVirtualTimestampCorrection90k(
                analysis, pcrPid, packetIndex);
        }
    }

    private readonly record struct ElementaryGapCandidateResult(
        GapSearchState State,
        TsRepairGapCandidate Candidate);

    private readonly record struct TimedGapStart(
        GapSearchState State, int StartIndex, long StartPts90k, bool IsAtReferencePosition);

    /// <summary>
    /// 为锚点重复出现的缺口逐包定位：起点须在缺口前那个 PES 的同一时刻，并与缺口处在 PES 中的同一位置；
    /// 参考源缺口到下一个 PES 之间留下的包数已知，辅助源同一区间多出的包数就是丢失的包数。
    /// </summary>
    private sealed class TimedPacketGapMatcher(
        IReadOnlyList<GapSearchState> gapStates,
        string sourcePath,
        int sourcePid)
    {
        private readonly List<TimedGapStart> _starts = [];
        // 从最早的待定起点开始保存，没有待定起点时清空。
        private readonly List<(ulong Hash, long Offset, long Ordinal)> _packets = [];
        private readonly Queue<ulong> _recentHashes = new(AnchorLength);
        private long _ordinal;
        private long _packetsSincePesStart;
        private long _rangeInvalidOrdinal = -1;
        public List<ElementaryGapCandidateResult> Results { get; } = [];

        public void ObserveAdaptationPacket() => _ordinal++;

        /// <summary>重复包不补入，跨过它的区间不能整段复制。</summary>
        public void InvalidateRanges() => _rangeInvalidOrdinal = _ordinal;

        public void ResetForDiscontinuity()
        {
            _starts.Clear();
            _packets.Clear();
            _recentHashes.Clear();
        }

        public void Process(ulong hash, long fileOffset, bool startsNewPes, long donorPts90k)
        {
            if (gapStates.Count == 0)
                return;
            _ordinal++;
            if (startsNewPes && _starts.Count > 0 && donorPts90k != long.MinValue)
                CompleteStarts(donorPts90k);
            _packetsSincePesStart = startsNewPes ? 1 : _packetsSincePesStart + 1;
            if (_starts.Count > 0)
            {
                _packets.Add((hash, fileOffset, _ordinal));
                if (_packets.Count > MaxAnchoredGapBytes / PacketSize)
                {
                    _starts.Clear();
                    _packets.Clear();
                }
            }
            EnqueueHash(_recentHashes, hash);
            if (_recentHashes.Count != AnchorLength || donorPts90k == long.MinValue)
                return;
            foreach (var state in gapStates)
            {
                if (TsTimelineRepairService.Distance(donorPts90k, state.SearchTargetPts90k) <=
                        LargeGapPesBoundaryTolerance90k &&
                    _recentHashes.SequenceEqual(state.BeforeAnchor))
                {
                    _starts.Add(new TimedGapStart(
                        state, _packets.Count, donorPts90k,
                        _packetsSincePesStart == state.Gap.PreviousPesPacketDistance));
                }
            }
        }

        private void CompleteStarts(long donorPts90k)
        {
            foreach (var group in _starts
                         .Where(item => TsTimelineRepairService.Distance(
                                 donorPts90k - item.StartPts90k, item.State.Gap.NextPesDistance90k!.Value) <=
                             LargeGapPesBoundaryTolerance90k)
                         .GroupBy(item => item.State)
                         .ToArray())
            {
                _starts.RemoveAll(item => ReferenceEquals(item.State, group.Key));
                // 参考源的同一个 PES 更早处另有丢包时，位置数不准，退而要求只有一处能对上。
                var starts = group.Any(item => item.IsAtReferencePosition)
                    ? group.Where(item => item.IsAtReferencePosition)
                    : group;
                var candidates = starts.Select(CreateCandidate).OfType<TsRepairGapCandidate>().Take(2).ToArray();
                if (candidates.Length == 1)
                    Results.Add(new ElementaryGapCandidateResult(group.Key, candidates[0]));
            }
            if (_starts.Count == 0)
                _packets.Clear();
        }

        private TsRepairGapCandidate? CreateCandidate(TimedGapStart start)
        {
            var gap = start.State.Gap;
            var missing = _packets.Count - start.StartIndex - gap.NextPesPacketDistance;
            if (missing <= 0 || (missing & 15) != gap.MissingPacketModulo ||
                gap.NextPesPacketDistance < AnchorLength)
            {
                return null;
            }
            var packets = CollectionsMarshal.AsSpan(_packets)[start.StartIndex..];
            var end = (int)missing;
            for (var index = 0; index < AnchorLength; index++)
                if (packets[end + index].Hash != gap.AfterAnchor[index])
                    return null;
            var usesRange = gap is { PacketRangeStartOffset: >= 0, ReferenceDiscardOffsets.Length: 0 } &&
                _rangeInvalidOrdinal < packets[0].Ordinal;
            if (missing > MaxRepairPacketsPerGap && !usesRange)
                return null;
            var offsets = new long[missing <= MaxRepairPacketsPerGap ? end : 0];
            for (var index = 0; index < offsets.Length; index++)
                offsets[index] = packets[index].Offset;
            return new TsRepairGapCandidate
            {
                SourcePath = sourcePath,
                SourcePid = sourcePid,
                SourcePacketOffsets = offsets,
                SourcePacketRange = usesRange
                    ? new TsRepairPacketRange(
                        packets[0].Offset, packets[end].Offset, checked((int)(packets[end].Ordinal - packets[0].Ordinal)), end)
                    : null,
                SourceAnchorPts90k = start.StartPts90k
            };
        }
    }

    private sealed class ElementaryGapWindowMatcher(
        IReadOnlyList<GapSearchState> gapStates,
        string sourcePath,
        int sourcePid)
    {
        private readonly Dictionary<ulong, List<GapSearchState>> _gapStarts = BuildGapStarts(gapStates);
        private readonly byte[] _window = new byte[ElementaryAnchorLength];
        private readonly List<ActiveElementaryGapCandidate> _activeCandidates = [];
        private readonly Dictionary<GapSearchState,
            (TsRepairGapCandidate Candidate, long Distance90k, int PacketDistance)>
            _bestResults = [];
        private int _windowStart;
        private int _windowCount;
        private ulong _windowHash;

        public List<ElementaryGapCandidateResult> Results => _bestResults
            .OrderBy(item => item.Key.Gap.ReferenceInsertOffset)
            .Select(item => new ElementaryGapCandidateResult(item.Key, item.Value.Candidate))
            .ToList();

        public void Process(
            ReadOnlySpan<byte> payload,
            bool startsNewPes,
            ReadOnlySpan<byte> pesHeader,
            long donorPts90k)
        {
            if (startsNewPes)
            {
                foreach (var candidate in _activeCandidates)
                    candidate.BeginPes(pesHeader);
            }
            foreach (var candidate in _activeCandidates)
                candidate.BeginPacket();
            foreach (var value in payload)
            {
                for (var index = _activeCandidates.Count - 1; index >= 0; index--)
                {
                    var candidate = _activeCandidates[index];
                    candidate.Append(value);
                    if (candidate.TryCreateCandidate(sourcePath, sourcePid, out var result))
                    {
                        if (result is not null)
                        {
                            var targetPts90k = candidate.State.SearchTargetPts90k;
                            var distance90k = candidate.StartPts90k == long.MinValue ||
                                              targetPts90k == long.MinValue
                                ? long.MaxValue
                                : Math.Abs(candidate.StartPts90k - targetPts90k);
                            var packetDistance = Math.Abs(
                                candidate.SourcePayloadPacketCount -
                                candidate.State.Gap.MissingPacketModulo);
                            if (!_bestResults.TryGetValue(candidate.State, out var existing) ||
                                distance90k < existing.Distance90k ||
                                distance90k == existing.Distance90k &&
                                packetDistance < existing.PacketDistance)
                            {
                                _bestResults[candidate.State] =
                                    (result, distance90k, packetDistance);
                            }
                        }
                        candidate.State.ElementaryActive = false;
                        RemoveAtSwapBack(_activeCandidates, index);
                    }
                    else if (candidate.Bytes.Count >= candidate.MaximumByteCount)
                    {
                        candidate.State.ElementaryActive = false;
                        RemoveAtSwapBack(_activeCandidates, index);
                    }
                }

                Append(value);
                if (_windowCount != ElementaryAnchorLength ||
                    !_gapStarts.TryGetValue(_windowHash, out var starts))
                {
                    continue;
                }
                foreach (var state in starts)
                {
                    if (state.Completed || state.ElementaryActive ||
                        _activeCandidates.Count >= 64 ||
                        !WindowEquals(state.Gap.BeforeElementaryAnchor!))
                    {
                        continue;
                    }
                    state.ElementaryActive = true;
                    _activeCandidates.Add(new ActiveElementaryGapCandidate(state, donorPts90k));
                }
            }
        }

        public void ResetForDiscontinuity()
        {
            foreach (var candidate in _activeCandidates)
                candidate.State.ElementaryActive = false;
            _activeCandidates.Clear();
            _windowStart = 0;
            _windowCount = 0;
            _windowHash = 0;
        }

        public void Finish() => ResetForDiscontinuity();

        private void Append(byte value)
        {
            if (_windowCount < ElementaryAnchorLength)
            {
                var index = (_windowStart + _windowCount) % ElementaryAnchorLength;
                _window[index] = value;
                _windowHash = _windowHash * ElementaryHashBase + value + 1UL;
                _windowCount++;
                return;
            }
            var oldest = _window[_windowStart];
            _windowHash -= (oldest + 1UL) * ElementaryHashOldestFactor;
            _windowHash = _windowHash * ElementaryHashBase + value + 1UL;
            _window[_windowStart] = value;
            _windowStart = (_windowStart + 1) % ElementaryAnchorLength;
        }

        private bool WindowEquals(ReadOnlySpan<byte> expected)
        {
            for (var index = 0; index < ElementaryAnchorLength; index++)
            {
                if (_window[(_windowStart + index) % ElementaryAnchorLength] != expected[index])
                    return false;
            }
            return true;
        }

        private static Dictionary<ulong, List<GapSearchState>> BuildGapStarts(
            IReadOnlyList<GapSearchState> states)
        {
            var result = new Dictionary<ulong, List<GapSearchState>>();
            foreach (var state in states)
            {
                var hash = ComputeByteHash(state.Gap.BeforeElementaryAnchor!);
                if (!result.TryGetValue(hash, out var values))
                {
                    values = [];
                    result[hash] = values;
                }
                values.Add(state);
            }
            return result;
        }
    }

    private sealed class ActiveGapCandidate(
        GapSearchState state, long startOffset, long beforePacketOrdinal, long beforePts90k)
    {
        private readonly ulong[] _afterHashes = new ulong[AnchorLength];
        private readonly long[] _afterOffsets = new long[AnchorLength];
        private readonly long[] _afterOrdinals = new long[AnchorLength];
        private readonly List<long> _offsets = new(MaxRepairPacketsPerGap);
        public GapSearchState State { get; } = state;
        public TsRepairGap Gap => State.Gap;
        public long StartOffset { get; } = startOffset;
        public long BeforePts90k { get; } = beforePts90k;
        public int PayloadPacketCount { get; private set; }
        private readonly int _replacedPacketCount = state.Edges?.PacketOffsets.Count ?? 0;
        private readonly bool _rangeEligible = (state.Edges is not null ||
                state.Gap.PacketRangeStartOffset >= 0 && state.Gap.ReferencePts90k != long.MinValue) &&
            state.Gap.ReferenceDiscardOffsets.Length == 0 &&
            IsUnambiguousAnchor(state.BeforeAnchor) && IsUnambiguousAnchor(state.AfterAnchor);
        public bool RangeValid { get; set; } = true;
        public bool CanUseRange => RangeValid && _rangeEligible;

        public void Append(ulong hash, long fileOffset, long packetOrdinal)
        {
            var index = PayloadPacketCount % AnchorLength;
            _afterHashes[index] = hash;
            _afterOffsets[index] = fileOffset;
            _afterOrdinals[index] = packetOrdinal;
            if (_offsets.Count < MaxRepairPacketsPerGap)
                _offsets.Add(fileOffset);
            PayloadPacketCount++;
        }

        public bool TryComplete(string sourcePath, int sourcePid)
        {
            var missing = PayloadPacketCount - AnchorLength;
            if (missing <= _replacedPacketCount || ((missing - _replacedPacketCount) & 15) != Gap.MissingPacketModulo)
                return false;
            var first = PayloadPacketCount % AnchorLength;
            for (var index = 0; index < AnchorLength; index++)
                if (_afterHashes[(first + index) % AnchorLength] != State.AfterAnchor[index])
                    return false;
            if (missing > MaxRepairPacketsPerGap && !CanUseRange)
                return false;
            var range = CanUseRange
                ? new TsRepairPacketRange(StartOffset, _afterOffsets[first],
                    checked((int)(_afterOrdinals[first] - beforePacketOrdinal - 1)), missing)
                : null;
            if (State.Edges is { } edges)
            {
                // 逐包补入不带辅助源的独立适配字段包，参考源的也就不能丢弃，此时不按区间写入。
                var usesRange = missing > MaxRepairPacketsPerGap;
                State.EdgeCandidate = new TsRepairGapCandidate
                {
                    SourcePath = sourcePath,
                    SourcePid = sourcePid,
                    SourcePacketOffsets = usesRange ? [] : _offsets.Take(missing).ToArray(),
                    SourcePacketRange = usesRange || edges.AdaptationOffsets.Count == 0 ? range : null,
                    SourceAnchorPts90k = BeforePts90k,
                    ReplacedEdgeOffsets = [.. edges.PacketOffsets, .. usesRange ? edges.AdaptationOffsets : []],
                    ReplacedPrecedingPacketCount = AnchorLength
                };
                return true;
            }
            Gap.Candidates.Add(new TsRepairGapCandidate
            {
                SourcePath = sourcePath,
                SourcePid = sourcePid,
                SourcePacketOffsets = missing <= MaxRepairPacketsPerGap ? _offsets.Take(missing).ToArray() : [],
                SourcePacketRange = range,
                SourceAnchorPts90k = BeforePts90k
            });
            if (missing > MaxRepairPacketsPerGap)
                State.PacketRangeMatchCount++;
            return true;
        }
    }

    internal sealed class ActivePesRegionCandidate(TsRepairPesRegion region)
    {
        private readonly List<DonorPesInfo> _values = [];
        private int _packetCount;
        public TsRepairPesRegion Region { get; } = region;
        public bool Completed { get; private set; }

        public bool TryAppend(DonorPesInfo pes, string sourcePath, int sourcePid)
        {
            if (!pes.IsValid)
                return true;
            _values.Add(pes);
            _packetCount += pes.PacketCount;
            // PTS 缺失、倒退或长期不前进时，后面的时长条件可能永远无法满足。
            // 必须先执行硬上限，避免异常辅助源让候选缓存一直增长到扫描结束。
            if (_packetCount > GetMaxRegionPackets(Region))
                return true;
            var afterAnchorCount = Region.AfterAnchor.Length;
            if (_values.Count <= afterAnchorCount || _values[0].Pts90k == long.MinValue)
                return false;

            // MP2 静音或重复内容可能让多个 PES 指纹完全相同；先用异常窗口自身时长约束
            // 候选结束位置，再验证后锚点，避免在第一个重复指纹处过早结束成空替换。
            var expectedDuration90k = Region.ReferenceLastPts90k - Region.ReferenceFirstPts90k;
            var replacementLast = _values[^(afterAnchorCount + 1)];
            if (replacementLast.Pts90k == long.MinValue ||
                replacementLast.Pts90k - _values[0].Pts90k < expectedDuration90k - 9_000)
            {
                return false;
            }

            if (!EndsWithPesAnchors(_values, Region.AfterAnchor))
                return false;

            var replacementPesCount = _values.Count - afterAnchorCount;
            if (replacementPesCount <= 0)
                return true;
            var replacement = _values.Take(replacementPesCount).ToArray();
            var replacementPacketCount = replacement.Sum(item => item.PacketCount);
            if (replacementPacketCount <= 0 || replacementPacketCount > GetMaxRegionPackets(Region) ||
                replacement.Any(item => !item.IsValid || item.Pts90k == long.MinValue))
            {
                return true;
            }

            var replacementSignatures = replacement.Select(item => item.Signature).ToArray();
            if (Region.Reason == TsRepairPesRegionReason.CorrelatedVideoElementaryMismatch &&
                PesAnchorsEqual(replacementSignatures, Region.ReferenceSignatures))
            {
                // 两端锚点和区间 ES 都完全一致，说明音频故障没有波及这条视频流；
                // 不做无意义替换，避免改变 PCR、封包节奏或引入辅助源自身的问题。
                Completed = true;
                return true;
            }

            var timestampOffset = Region.ReferenceFirstPts90k - replacement[0].Pts90k;
            var expectedLastPts = replacement[^1].Pts90k + timestampOffset;
            if (Region.ReferenceFirstPts90k == long.MinValue || Region.ReferenceLastPts90k == long.MinValue ||
                Math.Abs(expectedLastPts - Region.ReferenceLastPts90k) > 9_000)
            {
                return true;
            }

            var replacementFirst = 0;
            var replacementLastIndex = replacement.Length - 1;
            var referenceFirst = 0;
            var referenceLast = Region.ReferenceSignatures.Length - 1;
            if (Region.Reason == TsRepairPesRegionReason.CorrelatedVideoElementaryMismatch)
            {
                // 把大窗口收缩为真正不同的 PES/ES 岛。录制工具通常只改变 TS 封包，
                // 不会改写广播源 PES；因此两端完全相同的 PES 可以安全保留在参考文件中。
                // 若中间 PES 数量不同，也只剥离两端连续相同部分，不假设一一对应。
                while (replacementFirst <= replacementLastIndex && referenceFirst <= referenceLast &&
                       replacement[replacementFirst].Signature == Region.ReferenceSignatures[referenceFirst])
                {
                    replacementFirst++;
                    referenceFirst++;
                }
                while (replacementLastIndex >= replacementFirst && referenceLast >= referenceFirst &&
                       replacement[replacementLastIndex].Signature == Region.ReferenceSignatures[referenceLast])
                {
                    replacementLastIndex--;
                    referenceLast--;
                }
                if (replacementFirst > replacementLastIndex || referenceFirst > referenceLast)
                    return true;
            }

            var replacementIsland = replacement[replacementFirst..(replacementLastIndex + 1)];
            var referencePacketCount = Region.ReferencePacketCount;
            long? referenceStartOffset = null;
            long? referenceEndOffset = null;
            int? referenceStartContinuityCounter = null;
            if (Region.Reason == TsRepairPesRegionReason.CorrelatedVideoElementaryMismatch)
            {
                referenceStartOffset = Region.ReferencePesStartOffsets[referenceFirst];
                referenceEndOffset = Region.ReferencePesEndOffsets[referenceLast];
                referenceStartContinuityCounter =
                    Region.ReferencePesStartContinuityCounters[referenceFirst];
                referencePacketCount = 0;
                for (var index = referenceFirst; index <= referenceLast; index++)
                    referencePacketCount += Region.ReferencePesPacketCounts[index];
            }

            Region.Candidates.Add(new TsRepairPesRegionCandidate
            {
                SourcePath = sourcePath,
                SourcePid = sourcePid,
                SourceStartOffset = replacementIsland[0].StartOffset,
                SourceEndOffset = replacementIsland[^1].EndOffset,
                PacketCount = replacementIsland.Sum(item => item.PacketCount),
                TimestampOffset90k = timestampOffset,
                ElementaryLength = replacementIsland.Sum(item => item.ElementaryLength),
                FingerprintMatches = Region.Reason is
                    TsRepairPesRegionReason.CorrelatedVideoElementaryMismatch or
                    TsRepairPesRegionReason.DenseTransportDamage
                        ? Region.BeforeAnchor.Length + Region.AfterAnchor.Length
                        : 0,
                ReferenceStartOffset = referenceStartOffset,
                ReferenceEndOffset = referenceEndOffset,
                ReferenceStartContinuityCounter = referenceStartContinuityCounter,
                ReferencePacketCount = Region.Reason ==
                    TsRepairPesRegionReason.CorrelatedVideoElementaryMismatch
                        ? referencePacketCount
                        : null,
            });
            // 视频内容可能出现重复镜头，单靠 ES 锚点会命中多个时刻。保留有界的多个候选，
            // 密集损坏区域也可能包含重复静音/画面；扫描结束后统一用轨道时间偏移筛选。
            Completed = Region.Reason is not (
                TsRepairPesRegionReason.CorrelatedVideoElementaryMismatch or
                TsRepairPesRegionReason.DenseTransportDamage);
            return true;
        }

        private static bool EndsWithPesAnchors(
            IReadOnlyList<DonorPesInfo> values,
            IReadOnlyList<TsRepairPesSignature> anchors)
        {
            if (values.Count < anchors.Count)
                return false;
            var start = values.Count - anchors.Count;
            for (var index = 0; index < anchors.Count; index++)
            {
                if (values[start + index].Signature != anchors[index])
                    return false;
            }
            return true;
        }
    }

    private sealed class ActiveElementaryGapCandidate(
        GapSearchState state,
        long startPts90k = long.MinValue)
    {
        private readonly ulong _afterAnchorHash = ComputeByteHash(state.Gap.AfterElementaryAnchor!);
        private ulong _afterWindowHash;
        public GapSearchState State { get; } = state;
        public TsRepairGap Gap => State.Gap;
        public long StartPts90k { get; } = startPts90k;
        public int SourcePayloadPacketCount { get; private set; } = 1;
        public int MaximumByteCount { get; } = GetMaximumByteCount(state.Gap);
        public List<byte> Bytes { get; } = new(GetMaximumByteCount(state.Gap));
        private List<TsRepairPesBoundary> PesBoundaries { get; } = [];

        private static int GetMaximumByteCount(TsRepairGap gap) =>
            (gap.BeforeElementarySuffix?.Length ?? 0) +
            gap.BeforeElementaryRepeatedSuffixLength +
            Math.Min(MaxElementaryRepairPackets, gap.MissingPacketModulo) * 184 +
            ElementaryAnchorLength;

        public void Append(byte value)
        {
            if (Bytes.Count < ElementaryAnchorLength)
            {
                _afterWindowHash = _afterWindowHash * ElementaryHashBase + value + 1UL;
            }
            else
            {
                var oldest = Bytes[Bytes.Count - ElementaryAnchorLength];
                _afterWindowHash -= (oldest + 1UL) * ElementaryHashOldestFactor;
                _afterWindowHash = _afterWindowHash * ElementaryHashBase + value + 1UL;
            }
            Bytes.Add(value);
        }

        public void BeginPes(ReadOnlySpan<byte> pesHeader)
        {
            if (pesHeader.IsEmpty || pesHeader.Length > 184)
                return;
            // 候选缓冲只保存 ES；同时记录 PES 头应插入的 ES 字节位置，输出时才能
            // 在新的 TS 包边界恢复 PUSI、PTS/DTS，而不是把跨 PES 的内容错误地拼平。
            PesBoundaries.Add(new TsRepairPesBoundary(Bytes.Count, pesHeader.ToArray()));
        }

        public void BeginPacket() => SourcePayloadPacketCount++;

        public bool TryComplete(string sourcePath, int sourcePid, out bool added)
        {
            added = false;
            if (!TryCreateCandidate(sourcePath, sourcePid, out var candidate))
                return false;
            if (candidate is null || Gap.Candidates.Any(item => string.Equals(
                    item.SourcePath, sourcePath, StringComparison.Ordinal) &&
                    item.SourcePid == sourcePid))
            {
                return true;
            }
            Gap.Candidates.Add(candidate);
            added = true;
            return true;
        }

        public bool TryCreateCandidate(
            string sourcePath,
            int sourcePid,
            out TsRepairGapCandidate? candidate)
        {
            candidate = null;
            if (Bytes.Count < ElementaryAnchorLength ||
                _afterWindowHash != _afterAnchorHash ||
                !EndsWith(Bytes, Gap.AfterElementaryAnchor!))
            {
                return false;
            }

            var explicitSuffixLength = Gap.BeforeElementarySuffix?.Length ?? 0;
            var repeatedSuffixLength = Gap.BeforeElementaryRepeatedSuffixLength;
            var repairStartOffset = explicitSuffixLength + repeatedSuffixLength;
            var values = CollectionsMarshal.AsSpan(Bytes);
            if (Bytes.Count < repairStartOffset ||
                explicitSuffixLength > 0 &&
                !values[..explicitSuffixLength].SequenceEqual(Gap.BeforeElementarySuffix))
            {
                return false;
            }
            for (var index = explicitSuffixLength; index < repairStartOffset; index++)
            {
                if (values[index] == Gap.BeforeElementaryRepeatedSuffixByte)
                    continue;
                return false;
            }
            var repairByteCount = Bytes.Count - ElementaryAnchorLength - repairStartOffset;
            var packetCount = Gap.MissingPacketModulo;
            var boundaries = PesBoundaries
                .Where(item => item.ElementaryOffset >= repairStartOffset &&
                               item.ElementaryOffset < repairStartOffset + repairByteCount)
                .Select(item => new TsRepairPesBoundary(
                    item.ElementaryOffset - repairStartOffset,
                    NormalizeVideoPesHeader(item.PesHeader, Gap.ElementaryKind)))
                .ToArray();
            if (repairByteCount <= 0 || packetCount <= 0 || packetCount > MaxElementaryRepairPackets ||
                !TsElementaryRepairPacketizer.TryCreateLayout(
                    repairByteCount, boundaries, packetCount, out _) ||
                !IsElementaryRepairSafe(repairStartOffset, repairByteCount, boundaries))
            {
                return false;
            }
            candidate = new TsRepairGapCandidate
            {
                SourcePath = sourcePath,
                SourcePid = sourcePid,
                ElementaryPayload = Bytes.Skip(repairStartOffset).Take(repairByteCount).ToArray(),
                PesBoundaries = boundaries,
                SynthesizedPacketCount = packetCount,
                SourcePayloadPacketCount = SourcePayloadPacketCount
            };
            return true;
        }

        private static byte[] NormalizeVideoPesHeader(
            byte[] pesHeader,
            TsRepairElementaryKind elementaryKind)
        {
            var result = pesHeader.ToArray();
            if (result.Length < 6 || elementaryKind is not (
                    TsRepairElementaryKind.MpegVideo or TsRepairElementaryKind.Cavs or
                    TsRepairElementaryKind.Avs2 or TsRepairElementaryKind.Avs3 or
                    TsRepairElementaryKind.H264 or TsRepairElementaryKind.H265))
            {
                return result;
            }
            // 不同复用器可能在同一 ES 位置采用不同的 PES 分段。视频 PES 允许 packet_length 为 0，
            // 合成时清零可让解复用器以下一个 PUSI 为边界，避免沿用辅助源长度而截断参考源后续负载。
            result[4] = 0;
            result[5] = 0;
            return result;
        }

        private bool IsElementaryRepairSafe(
            int repairStartOffset,
            int repairByteCount,
            IReadOnlyList<TsRepairPesBoundary> pesBoundaries) => Gap.ElementaryKind switch
        {
            TsRepairElementaryKind.Audio =>
                pesBoundaries.Count == 0 &&
                Gap.ElementaryBytesUntilPesEnd is { } bytesUntilPesEnd &&
                repairByteCount < bytesUntilPesEnd,
            _ when IsFramedAudioElementaryKind(Gap.ElementaryKind) =>
                pesBoundaries.Count == 0 &&
                Gap.ElementaryBytesUntilPesEnd is { } framedAudioPesBytes &&
                repairByteCount < framedAudioPesBytes &&
                Gap.ElementaryBytesUntilFrameEnd is { } frameBytes &&
                repairByteCount <= frameBytes,
            TsRepairElementaryKind.MpegVideo or TsRepairElementaryKind.Cavs or
                TsRepairElementaryKind.Avs2 or TsRepairElementaryKind.Avs3 or
                TsRepairElementaryKind.H264 or TsRepairElementaryKind.H265 =>
                !ContainsUnsafeVideoStartCodeAroundRepair(repairStartOffset, repairByteCount) ||
                Gap.ReferencePts90k != long.MinValue &&
                HasAlignedPesVideoBoundaries(
                    repairStartOffset, repairByteCount, pesBoundaries),
            _ => false
        };

        private bool HasAlignedPesVideoBoundaries(
            int repairStartOffset,
            int repairByteCount,
            IReadOnlyList<TsRepairPesBoundary> pesBoundaries)
        {
            if (pesBoundaries.Count == 0)
                return false;
            foreach (var boundary in pesBoundaries)
            {
                var searchEnd = Math.Min(repairByteCount - 4, boundary.ElementaryOffset + 16);
                var foundStartCode = false;
                for (var index = boundary.ElementaryOffset; index <= searchEnd; index++)
                {
                    var sourceIndex = repairStartOffset + index;
                    if (Bytes[sourceIndex] != 0 || Bytes[sourceIndex + 1] != 0 ||
                        Bytes[sourceIndex + 2] != 1)
                        continue;
                    var startCode = Bytes[sourceIndex + 3];
                    foundStartCode = Gap.ElementaryKind switch
                    {
                        TsRepairElementaryKind.MpegVideo => startCode is not (>= 0x01 and <= 0xAF),
                        TsRepairElementaryKind.Cavs or TsRepairElementaryKind.Avs2 or
                            TsRepairElementaryKind.Avs3 => startCode > 0xAF,
                        TsRepairElementaryKind.H264 or TsRepairElementaryKind.H265 => true,
                        _ => false
                    };
                    if (foundStartCode)
                        break;
                }
                if (!foundStartCode)
                    return false;
            }
            return true;
        }

        private bool ContainsUnsafeVideoStartCodeAroundRepair(
            int repairStartOffset,
            int repairByteCount)
        {
            const int edgeLength = 4;
            var before = Gap.BeforeElementaryAnchor!;
            var after = Gap.AfterElementaryAnchor!;
            var totalLength = edgeLength + repairByteCount + edgeLength;

            byte GetByte(int index)
            {
                if (index < edgeLength)
                    return before[before.Length - edgeLength + index];
                index -= edgeLength;
                if (index < repairByteCount)
                    return Bytes[repairStartOffset + index];
                return after[index - repairByteCount];
            }

            // MPEG-1/2 与 AVS 的 slice 起始码很密集，完全禁止跨 slice 会让多数
            // 188 字节包失去修复机会。精确 ES 锚点允许复制同一 picture 内的多个 slice，
            // 但 sequence、picture、extension 等高层边界仍拒绝；H.264/H.265 则继续
            // 禁止跨越任何 Annex-B NAL 边界。
            for (var index = 0; index + 3 < totalLength; index++)
            {
                if (GetByte(index) != 0 || GetByte(index + 1) != 0 || GetByte(index + 2) != 1)
                    continue;
                var startCode = GetByte(index + 3);
                var isSlice = Gap.ElementaryKind switch
                {
                    TsRepairElementaryKind.MpegVideo => startCode is >= 0x01 and <= 0xAF,
                    TsRepairElementaryKind.Cavs or TsRepairElementaryKind.Avs2 or
                        TsRepairElementaryKind.Avs3 => startCode <= 0xAF,
                    _ => false
                };
                if (!isSlice)
                    return true;
            }
            return false;
        }

        private static bool EndsWith(IReadOnlyList<byte> values, IReadOnlyList<byte> suffix)
        {
            var start = values.Count - suffix.Count;
            if (start < 0)
                return false;
            for (var index = 0; index < suffix.Count; index++)
            {
                if (values[start + index] != suffix[index])
                    return false;
            }
            return true;
        }
    }

    private static bool PathsEqual(string left, string right) => string.Equals(
        Path.GetFullPath(left), Path.GetFullPath(right),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
