using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;

namespace TSCutter.Core.TransportStream.Repair;

public sealed partial class TsMultiSourceRepairService
{
    // 仅扩展模式建立完整 PES 边界索引；达到上限时明确排除来源，不以不完整索引猜测接缝。
    private const int MaximumCoverageAnchors = 1_000_000;

    public async Task AnalyzeCoverageAsync(
        TsMultiSourceAnalysisResult analysis,
        IProgress<TsMultiSourceProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        analysis.Coverage = null;
        var indexes = new List<TsRepairCoverageIndex>(analysis.Sources.Count);
        for (var index = 0; index < analysis.Sources.Count; index++)
        {
            indexes.Add(await ScanCoverageAsync(analysis.Sources[index], index, analysis.Sources.Count,
                progress, cancellationToken).ConfigureAwait(false));
        }
        analysis.Coverage = BuildCoverageAnalysis(analysis, indexes, cancellationToken);
    }

    private static TsRepairCoverageAnalysis BuildCoverageAnalysis(
        TsMultiSourceAnalysisResult analysis, IReadOnlyList<TsRepairCoverageIndex> indexes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var coverage = new TsRepairCoverageAnalysis();
        foreach (var scan in indexes)
            coverage.Indexes.Add(scan.Source.FilePath, scan);
        foreach (var source in analysis.Sources)
        {
            var scan = coverage.Indexes[source.FilePath];
            coverage.Sources.Add(new TsRepairCoverageSource
            {
                SourcePath = source.FilePath,
                Exclusion = scan.LimitReached ? TsRepairCoverageExclusion.IndexLimit :
                    scan.HasClockDiscontinuity || source.TimelineAnalysis is { RepairableIssueCount: > 0 }
                        ? TsRepairCoverageExclusion.UnstableClock :
                    TsRepairCoverageExclusion.NoVerifiedOverlap
            });
        }

        var reference = coverage.Sources.Single(item => PathsEqual(item.SourcePath, analysis.ReferenceSource.FilePath));
        var referenceIndex = coverage.Indexes[reference.SourcePath];
        if (reference.Exclusion is not (TsRepairCoverageExclusion.IndexLimit or TsRepairCoverageExclusion.UnstableClock))
        {
            reference.Exclusion = TsRepairCoverageExclusion.None;
            foreach (var (pid, track) in referenceIndex.Tracks)
                reference.Tracks[pid] = new TsRepairCoverageTrack(track, 0);
        }

        // 每轮只使用已确认来源作为锚点，允许首尾交错的多个录制逐步扩展覆盖范围。
        bool changed;
        do
        {
            changed = false;
            foreach (var source in coverage.Sources.Where(item => item.Exclusion is
                         TsRepairCoverageExclusion.NoVerifiedOverlap or TsRepairCoverageExclusion.IncompleteTrackMapping))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sourceIndex = coverage.Indexes[source.SourcePath];
                foreach (var peer in coverage.Sources.Where(item => item.Exclusion == TsRepairCoverageExclusion.None).ToArray())
                {
                    var mappings = new Dictionary<int, TsRepairCoverageTrack>();
                    foreach (var (referencePid, peerTrack) in peer.Tracks)
                    {
                        var matches = new List<TsRepairCoverageTrack>();
                        foreach (var candidate in sourceIndex.Tracks.Values.Where(item =>
                                     item.Track.StreamType == peerTrack.Index.Track.StreamType &&
                                     item.Track.SupplementaryStreamType == peerTrack.Index.Track.SupplementaryStreamType &&
                                     LanguagesCompatible(peerTrack.Index.Track.Language, item.Track.Language)))
                        {
                            if (TryAlignCoverageTrack(peerTrack, candidate, out var offset))
                                matches.Add(new TsRepairCoverageTrack(candidate, offset));
                        }
                        if (matches.Count == 1)
                            mappings[referencePid] = matches[0];
                    }
                    if (mappings.Count == 0)
                        continue;
                    // 同一节目内的各轨道必须来自辅助源的同一节目，且不能把同一轨道复用为两个目标。
                    var valid = mappings.Values.Select(item => item.Index.Track.ReferencePid).Distinct().Count() == mappings.Count &&
                        analysis.Tracks.GroupBy(item => item.ProgramNumber).All(program =>
                            mappings.Where(item => program.Any(track => track.ReferencePid == item.Key))
                                .Select(item => item.Value.Index.Track.ProgramNumber).Distinct().Count() <= 1);
                    if (!valid)
                        continue;
                    source.Tracks.Clear();
                    foreach (var pair in mappings)
                        source.Tracks.Add(pair.Key, pair.Value);
                    source.Exclusion = mappings.Count == reference.Tracks.Count
                        ? TsRepairCoverageExclusion.None
                        : TsRepairCoverageExclusion.IncompleteTrackMapping;
                    if (source.Exclusion == TsRepairCoverageExclusion.None)
                    {
                        changed = true;
                        break;
                    }
                }
            }
        } while (changed);
        return coverage;
    }

    private static bool TryAlignCoverageTrack(
        TsRepairCoverageTrack peer, TsRepairCoveragePidIndex candidate, out long offset)
    {
        offset = 0;
        var peerAnchors = UniqueCoverageAnchors(peer.Index);
        var sourceAnchors = UniqueCoverageAnchors(candidate);
        var offsets = new Dictionary<long, int>();
        foreach (var (signature, anchorIndex) in sourceAnchors)
        {
            if (anchorIndex < 0 || !peerAnchors.TryGetValue(signature, out var peerIndex) || peerIndex < 0)
                continue;
            var difference = peer.Index.Anchors[peerIndex].Pts90k + peer.TimestampOffset90k -
                candidate.Anchors[anchorIndex].Pts90k;
            offsets[difference] = offsets.GetValueOrDefault(difference) + 1;
        }
        var groups = offsets.OrderByDescending(item => item.Value).ToArray();
        if (groups.Length == 0 || groups[0].Value < MinimumElementarySampleMatches ||
            groups[0].Value * 5L < offsets.Values.Sum(value => (long)value) * 4 ||
            groups.Skip(1).Any(item => item.Value >= MinimumElementarySampleMatches))
        {
            return false;
        }
        offset = groups[0].Key;
        return true;
    }

    private static Dictionary<TsRepairPesSignature, int> UniqueCoverageAnchors(TsRepairCoveragePidIndex index)
    {
        // 查找表只保存索引；重复指纹以 -1 标记，不再为大索引复制锚点或另建重复集合。
        var anchors = new Dictionary<TsRepairPesSignature, int>();
        for (var position = 0; position < index.Anchors.Count; position++)
        {
            var signature = index.Anchors[position].Signature;
            if (!anchors.TryAdd(signature, position))
                anchors[signature] = -1;
        }
        return anchors;
    }

    public TsRepairCoveragePlan BuildCoveragePlan(TsMultiSourceAnalysisResult analysis, IReadOnlySet<int> selectedPids)
    {
        var plan = new TsRepairCoveragePlan
        {
            OutputDuration90k = analysis.TimelineStartPts90k != long.MinValue && analysis.TimelineEndPts90k != long.MinValue
                ? Math.Max(0, analysis.TimelineEndPts90k - analysis.TimelineStartPts90k) : 0
        };
        if (analysis.Coverage is not { } coverage || selectedPids.Count == 0)
            return plan;
        foreach (var source in coverage.Sources.Where(source => source.Exclusion != TsRepairCoverageExclusion.None &&
                     (source.Exclusion != TsRepairCoverageExclusion.IncompleteTrackMapping ||
                      selectedPids.Any(pid => !source.Tracks.ContainsKey(pid)))))
            plan.ExcludedSources[source.SourcePath] = source.Exclusion;
        var reference = coverage.Sources.Single(item => PathsEqual(item.SourcePath, analysis.ReferenceSource.FilePath));
        if (reference.Exclusion != TsRepairCoverageExclusion.None ||
            selectedPids.Any(pid => !reference.Tracks.TryGetValue(pid, out var track) || track.Index.Anchors.Count < 3))
            return plan;

        var referenceSpan = CreateCoverageSpan(reference, coverage, selectedPids);
        plan.Spans.Add(referenceSpan);
        var referenceStart = referenceSpan.StartPts90k;
        var referenceEnd = referenceSpan.EndPts90k;
        Extend(head: true);
        Extend(head: false);
        plan.AddedHead90k = Math.Max(0, referenceStart - plan.Spans[0].StartPts90k);
        plan.AddedTail90k = Math.Max(0, plan.Spans[^1].EndPts90k - referenceEnd);
        plan.OutputDuration90k = Math.Max(0, plan.Spans[^1].EndPts90k - plan.Spans[0].StartPts90k);
        foreach (var span in plan.Spans.Where(span => !span.IsReference))
        {
            var source = coverage.Sources.Single(source => source.SourcePath == span.SourcePath);
            foreach (var pid in selectedPids)
            {
                var track = source.Tracks[pid];
                if (GetElementaryKind(track.Index.Track) == TsRepairElementaryKind.None)
                    continue;
                var anchors = track.Index.Anchors;
                var start = FindCoverageAnchorIndex(track.Index, span.Ranges[pid].Start);
                var end = FindCoverageAnchorIndex(track.Index, span.Ranges[pid].End);
                var deltas = new List<long>(256);
                for (var index = start + 1; index < end && deltas.Count < 256; index++)
                {
                    var delta = anchors[index].Pts90k - anchors[index - 1].Pts90k;
                    if (delta > 0)
                        deltas.Add(delta);
                }
                if (deltas.Count == 0)
                    continue;
                deltas.Sort();
                var cadence = deltas[deltas.Count / 2];
                for (var index = start + 1; index < end; index++)
                {
                    if (anchors[index].Pts90k - anchors[index - 1].Pts90k > Math.Max(90_000, cadence * 8))
                        plan.UncoveredIntervals.Add(new TsRepairCoverageGap(source.SourcePath, pid,
                            anchors[index - 1].Pts90k + cadence + track.TimestampOffset90k,
                            anchors[index].Pts90k + track.TimestampOffset90k));
                }
            }
        }
        return plan;

        void Extend(bool head)
        {
            var used = new HashSet<string>(StringComparer.Ordinal) { reference.SourcePath };
            while (true)
            {
                var edge = head ? plan.Spans[0] : plan.Spans[^1];
                var peer = coverage.Sources.Single(item => item.SourcePath == edge.SourcePath);
                var candidates = coverage.Sources.Where(source => !used.Contains(source.SourcePath) &&
                        (source.Exclusion is TsRepairCoverageExclusion.None or TsRepairCoverageExclusion.IncompleteTrackMapping) &&
                        selectedPids.All(pid => source.Tracks.ContainsKey(pid)))
                    .Select(source => (Source: source, Span: CreateCoverageSpan(source, coverage, selectedPids)))
                    .Where(item => head ? item.Span.StartPts90k < edge.StartPts90k : item.Span.EndPts90k > edge.EndPts90k)
                    .OrderBy(item => head ? item.Span.StartPts90k : -item.Span.EndPts90k);
                var added = false;
                foreach (var (source, span) in candidates)
                {
                    if (selectedPids.Any(pid =>
                    {
                        var peerTrack = peer.Tracks[pid];
                        var first = FindCoverageAnchorIndex(peerTrack.Index, edge.Ranges[pid].Start);
                        var end = FindCoverageAnchorIndex(peerTrack.Index, edge.Ranges[pid].End);
                        if (first == end)
                            return true;
                        var donorTrack = source.Tracks[pid];
                        return head
                            ? donorTrack.Index.Anchors[0].Pts90k + donorTrack.TimestampOffset90k >
                              peerTrack.Index.Anchors[first].Pts90k + peerTrack.TimestampOffset90k
                            : donorTrack.Index.Anchors[^1].Pts90k + donorTrack.TimestampOffset90k <
                              peerTrack.Index.Anchors[end - 1].Pts90k + peerTrack.TimestampOffset90k;
                    }))
                    {
                        plan.ExcludedSources[source.SourcePath] = TsRepairCoverageExclusion.IncompleteTrackMapping;
                        continue;
                    }
                    var joins = new Dictionary<int, (TsRepairCoverageAnchor Peer, TsRepairCoverageAnchor Source)>();
                    foreach (var pid in selectedPids)
                    {
                        var peerTrack = peer.Tracks[pid];
                        var donorTrack = source.Tracks[pid];
                        var donorAnchors = UniqueCoverageAnchors(donorTrack.Index);
                        var first = FindCoverageAnchorIndex(peerTrack.Index, edge.Ranges[pid].Start);
                        var end = FindCoverageAnchorIndex(peerTrack.Index, edge.Ranges[pid].End);
                        // 按文件边界直接从两端搜索，避免 Reverse/ToArray 复制整条轨道的锚点。
                        for (var index = head ? first : end - 1;
                             index >= first && index < end;
                             index += head ? 1 : -1)
                        {
                            var anchor = peerTrack.Index.Anchors[index];
                            if (donorAnchors.TryGetValue(anchor.Signature, out var donorIndex) && donorIndex >= 0 &&
                                anchor.Pts90k + peerTrack.TimestampOffset90k ==
                                donorTrack.Index.Anchors[donorIndex].Pts90k + donorTrack.TimestampOffset90k)
                            {
                                joins[pid] = (anchor, donorTrack.Index.Anchors[donorIndex]);
                                break;
                            }
                        }
                    }
                    if (joins.Count != selectedPids.Count)
                        continue;
                    if (joins.Any(pair => HasCoverageDamage(source.Tracks[pair.Key].Index,
                            head ? span.Ranges[pair.Key].Start : pair.Value.Source.Offset,
                            head ? pair.Value.Source.Offset : span.Ranges[pair.Key].End)))
                    {
                        plan.ExcludedSources[source.SourcePath] = TsRepairCoverageExclusion.DamagedSource;
                        continue;
                    }
                    // 比较各轨相对文件边界的距离，保留参考源中已有的手动音频偏移。
                    var joinDistances = joins.Select(pair => pair.Value.Peer.Pts90k -
                        (head ? peer.Tracks[pair.Key].Index.Anchors[0].Pts90k :
                            peer.Tracks[pair.Key].Index.Anchors[^1].Pts90k)).ToArray();
                    if (joinDistances.Max() - joinDistances.Min() > 2L * 90_000)
                    {
                        plan.ExcludedSources[source.SourcePath] = TsRepairCoverageExclusion.IncompleteTrackMapping;
                        continue;
                    }
                    var joinTimes = joins.Select(pair => pair.Value.Peer.Pts90k + peer.Tracks[pair.Key].TimestampOffset90k).ToArray();
                    foreach (var (pid, join) in joins)
                    {
                        if (head)
                        {
                            span.Ranges[pid] = (span.Ranges[pid].Start, join.Source.Offset);
                            edge.Ranges[pid] = (join.Peer.Offset, edge.Ranges[pid].End);
                        }
                        else
                        {
                            edge.Ranges[pid] = (edge.Ranges[pid].Start, join.Peer.Offset);
                            span.Ranges[pid] = (join.Source.Offset, span.Ranges[pid].End);
                        }
                    }
                    if (head)
                    {
                        span.EndPts90k = edge.StartPts90k = joinTimes.Min();
                        plan.Spans.Insert(0, span);
                    }
                    else
                    {
                        edge.EndPts90k = span.StartPts90k = joinTimes.Max();
                        plan.Spans.Add(span);
                    }
                    used.Add(source.SourcePath);
                    added = true;
                    break;
                }
                if (!added)
                    break;
            }
        }
    }

    private static int FindCoverageAnchorIndex(TsRepairCoveragePidIndex track, long offset)
    {
        var start = 0;
        var end = track.Anchors.Count;
        while (start < end)
        {
            var middle = start + (end - start) / 2;
            if (track.Anchors[middle].Offset < offset)
                start = middle + 1;
            else
                end = middle;
        }
        return start;
    }

    private static TsRepairCoverageSpan CreateCoverageSpan(
        TsRepairCoverageSource source, TsRepairCoverageAnalysis coverage, IReadOnlySet<int> pids)
    {
        var index = coverage.Indexes[source.SourcePath];
        var tracks = pids.Select(pid => source.Tracks[pid]).ToArray();
        var span = new TsRepairCoverageSpan
        {
            SourcePath = source.SourcePath,
            IsReference = index.Source.IsReference,
            StartPts90k = tracks.Min(track => track.Index.Anchors[0].Pts90k + track.TimestampOffset90k),
            EndPts90k = tracks.Max(track => GetCoverageEndPts90k(track.Index) + track.TimestampOffset90k)
        };
        foreach (var pid in pids)
            span.Ranges[pid] = (index.Source.IsReference ? Math.Max(0, index.Source.Catalog.SyncOffset) :
                source.Tracks[pid].Index.Anchors[0].Offset, Math.Max(0, index.Source.Catalog.SyncOffset) +
                (index.Source.Catalog.FileSize - Math.Max(0, index.Source.Catalog.SyncOffset)) / PacketSize * PacketSize);
        return span;
    }

    private static long GetCoverageEndPts90k(TsRepairCoveragePidIndex track)
    {
        var recent = track.Anchors.TakeLast(32).ToArray();
        var deltas = recent.Zip(recent.Skip(1), (before, after) => after.Pts90k - before.Pts90k)
            .Where(delta => delta > 0 && delta < 90_000).Order().ToArray();
        var cadence = deltas.Length > 0 ? deltas[deltas.Length / 2] : 0;
        return Math.Max(track.Anchors[^1].Pts90k, track.Track.LastPts90k) + cadence;
    }

    private static bool HasCoverageDamage(TsRepairCoveragePidIndex index, long start, long end)
    {
        var position = index.DamageOffsets.BinarySearch(start);
        if (position < 0)
            position = ~position;
        return position < index.DamageOffsets.Count && index.DamageOffsets[position] < end;
    }

    private void AddCoverageToOutputPlan(TsRepairOutputPlan plan)
    {
        if (plan.Analysis.Coverage is null)
            throw new InvalidOperationException("Coverage must be analyzed before extending the output.");
        var coveragePlan = plan.Coverage!;
        if (coveragePlan.AddedDuration90k == 0)
            return;
        var coverage = plan.Analysis.Coverage;
        var reference = coveragePlan.Spans.Single(item => item.IsReference);
        var beforeReference = true;
        foreach (var span in coveragePlan.Spans)
        {
            if (span.IsReference)
            {
                beforeReference = false;
                continue;
            }
            var source = coverage.Sources.Single(item => item.SourcePath == span.SourcePath);
            var insertion = new TsLargeGapInsertion
            {
                SourcePath = span.SourcePath,
                SourceStartOffset = beforeReference && ReferenceEquals(span, coveragePlan.Spans[0]) &&
                    span.Ranges.All(pair =>
                        pair.Value.Start == source.Tracks[pair.Key].Index.Anchors[0].Offset)
                    ? Math.Max(0, coverage.Indexes[span.SourcePath].Source.Catalog.SyncOffset)
                    : span.Ranges.Values.Min(range => range.Start),
                SourceEndOffset = span.Ranges.Values.Max(range => range.End),
                Duration90k = Math.Max(0, span.EndPts90k - span.StartPts90k),
                IsCoverageExtension = true
            };
            foreach (var (pid, range) in span.Ranges)
            {
                var track = source.Tracks[pid];
                insertion.Tracks.Add(new TsLargeGapTrackInsertion
                {
                    SourcePid = track.Index.Track.ReferencePid,
                    TargetPid = pid,
                    StartContinuityCounter = 0,
                    SourcePacketCount = -1,
                    SourcePayloadPacketCount = -1,
                    TimestampOffset90k = track.TimestampOffset90k,
                    PcrTimestampOffset90k = track.TimestampOffset90k,
                    SourceStartOffset = range.Start,
                    SourceEndOffset = range.End,
                    ReferenceDiscardStartOffset = beforeReference ? 0 : reference.Ranges[pid].End,
                    ReferenceDiscardEndOffset = beforeReference ? reference.Ranges[pid].Start : long.MaxValue
                });
            }
            AddCoveragePcrRoutes(plan, source, insertion, beforeReference, reference);
            var offset = beforeReference ? Math.Max(0, plan.Analysis.ReferenceSource.Catalog.SyncOffset) :
                reference.Ranges.Where(pair => plan.SelectedPids.Contains(pair.Key)).Max(pair => pair.Value.End);
            if (!plan.LargeGapInsertions.TryGetValue(offset, out var insertions))
                plan.LargeGapInsertions[offset] = insertions = [];
            if (beforeReference)
                insertions.Insert(insertions.Count(item => item.IsCoverageExtension), insertion);
            else
                insertions.Add(insertion);
        }
    }

    private static void AddCoveragePcrRoutes(TsRepairOutputPlan plan, TsRepairCoverageSource source,
        TsLargeGapInsertion insertion, bool head, TsRepairCoverageSpan reference)
    {
        var sourceCatalog = plan.Analysis.Coverage!.Indexes[source.SourcePath].Source.Catalog;
        foreach (var program in plan.Analysis.ReferenceSource.Catalog.Programs.Values)
        {
            if (program.PcrPid is < 0 or 0x1FFF)
                continue;
            var media = insertion.Tracks.Where(track => program.Streams.ContainsKey(track.TargetPid))
                .OrderByDescending(track => TsStreamTypes.IsVideo(program.Streams[track.TargetPid]))
                .FirstOrDefault();
            if (media is null)
                continue;
            var donorProgram = sourceCatalog.Programs[source.Tracks[media.TargetPid].Index.Track.ProgramNumber];
            if (donorProgram.PcrPid is < 0 or 0x1FFF)
                continue;
            var mediaPcr = insertion.Tracks.FirstOrDefault(track =>
                track.TargetPid == program.PcrPid && track.SourcePid == donorProgram.PcrPid);
            if (mediaPcr is not null && (!head ||
                insertion.SourceStartOffset != Math.Max(0, sourceCatalog.SyncOffset) ||
                insertion.SourceStartOffset >= mediaPcr.SourceStartOffset))
                continue;
            if (!plan.SelectedPids.Contains(program.PcrPid))
            {
                var mediaRanges = reference.Ranges.Where(pair => plan.SelectedPids.Contains(pair.Key))
                    .Select(pair => pair.Value).ToArray();
                var start = head ? mediaRanges.Max(range => range.Start) :
                    reference.Ranges.TryGetValue(program.PcrPid, out var existing) ? existing.Start :
                        Math.Max(0, plan.Analysis.ReferenceSource.Catalog.SyncOffset);
                var end = head ? plan.Analysis.ReferenceSource.Catalog.FileSize : mediaRanges.Min(range => range.End);
                reference.Ranges[program.PcrPid] = (start, end);
            }
            var retained = reference.Ranges[program.PcrPid];
            insertion.Tracks.Add(new TsLargeGapTrackInsertion
            {
                PcrOnly = true,
                SourcePid = donorProgram.PcrPid,
                TargetPid = program.PcrPid,
                StartContinuityCounter = 0,
                SourcePacketCount = -1,
                SourcePayloadPacketCount = -1,
                TimestampOffset90k = media.TimestampOffset90k,
                PcrTimestampOffset90k = media.PcrTimestampOffset90k,
                SourceStartOffset = insertion.SourceStartOffset,
                SourceEndOffset = mediaPcr?.SourceStartOffset ?? insertion.SourceEndOffset,
                ReferenceDiscardStartOffset = head ? 0 : retained.End,
                ReferenceDiscardEndOffset = head ? retained.Start : long.MaxValue
            });
        }
    }

    private static void ValidateCoverageSources(TsRepairOutputPlan plan)
    {
        if (plan.Coverage is not { AddedDuration90k: > 0 } coverage)
            return;
        foreach (var span in coverage.Spans)
        {
            var index = plan.Analysis.Coverage!.Indexes[span.SourcePath];
            var file = new FileInfo(span.SourcePath);
            if (file.Length != index.Source.Catalog.FileSize || file.LastWriteTimeUtc != index.LastWriteTimeUtc)
                throw new TsRepairException(TsRepairErrorCode.SourceChanged);
        }
    }

    private static async Task<TsRepairCoverageIndex> ScanCoverageAsync(
        TsRepairSourceAnalysis source, int sourceIndex, int sourceCount,
        IProgress<TsMultiSourceProgress>? progress, CancellationToken token)
    {
        var collector = new CoverageIndexCollector(source);
        await ScanPacketsAsync(source.FilePath, source.Catalog.SyncOffset, sourceIndex, sourceCount,
            progress, TsMultiSourceProgressPhase.CoverageAnalysis, static (_, _) => { }, token, collector)
            .ConfigureAwait(false);
        return collector.Complete();
    }

    private sealed class CoverageIndexCollector
    {
        private readonly Dictionary<int, CoveragePesScanner> _states = [];
        private readonly Dictionary<int, (long Raw, long Wrap, long Unwrapped)> _clocks = [];

        public CoverageIndexCollector(TsRepairSourceAnalysis source)
        {
            Index = new TsRepairCoverageIndex
            {
                Source = source,
                LastWriteTimeUtc = File.GetLastWriteTimeUtc(source.FilePath)
            };
            foreach (var program in source.Catalog.Programs.Values.OrderBy(program => program.ProgramNumber))
            foreach (var stream in program.Streams.OrderBy(stream => stream.Key))
            {
                var index = new TsRepairCoveragePidIndex
                {
                    Track = CreateTrackAnalysis(source, program, stream.Key, stream.Value)
                };
                Index.Tracks[stream.Key] = index;
                _states[stream.Key] = new CoveragePesScanner(index, Index);
            }
        }

        public TsRepairCoverageIndex Index { get; }

        public void BindReferenceStates(IReadOnlyDictionary<int, ReferenceTrackState> states)
        {
            foreach (var (pid, scanner) in _states)
                scanner.ReferenceState = states.GetValueOrDefault(pid);
        }

        public void BindDonorStates(IReadOnlyDictionary<int, DonorPidState> states)
        {
            foreach (var (pid, scanner) in _states)
                scanner.DonorState = states.GetValueOrDefault(pid);
        }

        public void Process(ReadOnlySpan<byte> packet, long offset)
        {
            if (Index.LimitReached)
                return;
            var info = TsPacketParser.Parse(packet);
            if (info.IsValid && !info.TransportError && info.HasPcr)
            {
                var raw = TsTimestampFieldCodec.ReadPcrBase(packet[6..11]);
                (long Raw, long Wrap, long Unwrapped) previous =
                    _clocks.GetValueOrDefault(info.Pid, (long.MinValue, 0L, long.MinValue));
                var unwrapped = TsTimestampFieldCodec.UnwrapTimestamp(raw, previous.Raw, previous.Wrap);
                if (previous.Unwrapped != long.MinValue && unwrapped < previous.Unwrapped - 90_000)
                    Index.HasClockDiscontinuity = true;
                _clocks[info.Pid] = (raw, unwrapped - raw, unwrapped);
            }
            if (_states.TryGetValue(info.Pid, out var state))
                state.Process(packet, info, offset);
        }

        public TsRepairCoverageIndex Complete()
        {
            foreach (var scanner in _states.Values)
            {
                scanner.ReferenceState = null;
                scanner.DonorState = null;
            }
            foreach (var track in Index.Tracks.Values)
                track.DamageOffsets.Sort();
            var file = new FileInfo(Index.Source.FilePath);
            if (file.Length != Index.Source.Catalog.FileSize || file.LastWriteTimeUtc != Index.LastWriteTimeUtc)
                throw new TsRepairException(TsRepairErrorCode.SourceChanged);
            return Index;
        }
    }

    private sealed class CoveragePesScanner(TsRepairCoveragePidIndex index, TsRepairCoverageIndex source)
    {
        public ReferenceTrackState? ReferenceState { get; set; }
        public DonorPidState? DonorState { get; set; }

        private long _offset = -1;
        private long _pts = long.MinValue;
        private long _lastRaw = long.MinValue;
        private long _wrap;
        private int _counter = -1;
        private bool _valid;
        private int _expected;
        private int _actual;
        private int _elementaryLength;
        private ulong _hash;

        private void MarkDamage(long offset)
        {
            if (index.DamageOffsets.Count >= MaximumCoverageAnchors)
                source.LimitReached = true;
            else
                index.DamageOffsets.Add(Math.Max(0, offset));
        }

        public void Process(ReadOnlySpan<byte> packet, TsPacketInfo info, long offset)
        {
            if (!info.IsValid || info.TransportError || info.ScramblingControl != 0)
            {
                MarkDamage(offset);
                _valid = false;
                return;
            }
            if (!info.HasPayload)
                return;
            if (_counter >= 0 && info.ContinuityCounter != ((_counter + 1) & 15))
            {
                // 重复包也不能成为接缝的一部分，避免在来源切换时引入重复 ES。
                MarkDamage(offset);
                _valid = false;
            }
            _counter = info.ContinuityCounter;
            if (info.PayloadStart)
            {
                if (_valid && (_expected == 0 || _expected == _actual) && _pts != long.MinValue && _elementaryLength > 0)
                {
                    if (index.Anchors.Count >= MaximumCoverageAnchors)
                        source.LimitReached = true;
                    else
                        index.Anchors.Add(new TsRepairCoverageAnchor(_offset, _pts, new(_hash, _elementaryLength)));
                }
                else if (_valid && _expected > 0 && _expected != _actual)
                    MarkDamage(_offset);
                _offset = offset;
                _valid = TryReadPesStart(packet, info, out _expected, out var rawPts);
                _pts = rawPts == long.MinValue ? long.MinValue :
                    TsTimestampFieldCodec.UnwrapTimestamp(rawPts, ref _lastRaw, ref _wrap);
                if (_pts != long.MinValue)
                {
                    if (index.Track.LastPts90k != long.MinValue && _pts < index.Track.LastPts90k - 180_000)
                        source.HasClockDiscontinuity = true;
                    index.Track.LastPts90k = Math.Max(index.Track.LastPts90k, _pts);
                }
                _actual = 0;
                _elementaryLength = 0;
                _hash = PesHashInitialValue;
            }
            if (!_valid)
                return;
            _actual += PacketSize - info.PayloadOffset;
            if (info.PayloadStart &&
                (PacketSize - info.PayloadOffset < 9 ||
                 9 + packet[info.PayloadOffset + 8] > PacketSize - info.PayloadOffset))
            {
                MarkDamage(offset);
                _valid = false;
                return;
            }
            // 主扫描已经计算当前 PES 的滚动指纹。只有 PES 起点一致时才复用；
            // 未映射轨道或主扫描已放弃的区间继续使用独立状态，保持覆盖判定口径。
            if (ReferenceState?.ActivePes is { } referencePes && referencePes.StartOffset == _offset)
            {
                _hash = referencePes.Hash;
                _elementaryLength = referencePes.ElementaryLength;
                return;
            }
            if (DonorState?.ActivePes is { } donorPes && donorPes.StartOffset == _offset)
            {
                _hash = donorPes.Hash;
                _elementaryLength = donorPes.ElementaryLength;
                return;
            }
            var elementary = GetElementaryPayload(packet, info, out _);
            _elementaryLength += elementary.Length;
            _hash = ComputePesHash(_hash, elementary);
        }
    }
}
