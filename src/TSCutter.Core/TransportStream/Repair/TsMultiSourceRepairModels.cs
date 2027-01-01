using System;
using System.Collections.Generic;
using System.Linq;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Psi;
using TSCutter.Core.TransportStream.Processing;

namespace TSCutter.Core.TransportStream.Repair;

public enum TsRepairErrorCode
{
    OutputIsSource,
    InvalidRepairData,
    SourceChanged,
    ReferenceChanged,
    NoImprovement
}

public sealed class TsRepairException(TsRepairErrorCode code, params object[] arguments) : Exception
{
    public TsRepairErrorCode Code { get; } = code;
    public object[] Arguments { get; } = arguments;
}

public enum TsRepairMatchConfidence
{
    None,
    Metadata,
    PacketFingerprint,
    ElementaryStreamFingerprint
}

public enum TsRepairElementaryKind
{
    None,
    Audio,
    MpegAudio,
    AacAdts,
    AacLatm,
    Av3a,
    MpegVideo,
    Cavs,
    Avs2,
    Avs3,
    H264,
    H265
}

public sealed class TsRepairSourceAnalysis
{
    public required string FilePath { get; init; }
    public required TsCheckResult Catalog { get; init; }
    public bool IsReference { get; init; }
    public int ContinuityErrors { get; set; }
    public int TransportErrors { get; set; }
    public int PesSizeErrors { get; set; }
    public int ServiceInformationContinuityErrors { get; set; }
    internal TsTimelineRepairAnalysis? TimelineAnalysis { get; set; }
}

public sealed class TsRepairTrackMatch
{
    public required string SourcePath { get; init; }
    public required int SourcePid { get; init; }
    public TsRepairMatchConfidence Confidence { get; set; }
    public int FingerprintMatches { get; set; }
    public long? TimestampOffset90k { get; set; }
    public int RepairedGapCount { get; set; }
}

public sealed class TsRepairTrackAnalysis
{
    public required int ReferencePid { get; init; }
    public required int ProgramNumber { get; init; }
    public required byte StreamType { get; init; }
    public TsMpegAudioLayer? MpegAudioLayer { get; init; }
    public TsSupplementaryStreamType? SupplementaryStreamType { get; init; }
    public string? Language { get; init; }
    public long PayloadPacketCount { get; set; }
    public long FirstPts90k { get; set; } = long.MaxValue;
    public long LastPts90k { get; set; } = long.MinValue;
    public int ContinuityErrorCount { get; set; }
    public int TransportErrorCount { get; set; }
    public int PesSizeErrorCount { get; set; }
    public List<TsRepairTrackMatch> Matches { get; } = [];
    public List<TsRepairGap> Gaps { get; } = [];
    public List<TsRepairPesRegion> PesRegions { get; } = [];
    public int RepairableGapCount { get; set; }
    public int RepairablePesRegionCount { get; set; }
    public int IssueCount => Gaps.Count + PesRegions.Count;
    public int RepairableIssueCount => RepairableGapCount + RepairablePesRegionCount;
}

public readonly record struct TsRepairPesSignature(ulong Hash, int ElementaryLength);

public enum TsRepairPesRegionReason
{
    PesSizeMismatch,
    CorrelatedVideoElementaryMismatch,
    DenseTransportDamage
}

public sealed class TsRepairPesRegion
{
    public required int ReferencePid { get; init; }
    public required long ReferenceStartOffset { get; init; }
    public required long ReferenceEndOffset { get; init; }
    public required int ReferenceStartContinuityCounter { get; init; }
    public required int ReferencePacketCount { get; init; }
    public required long ReferenceFirstPts90k { get; set; }
    public required long ReferenceLastPts90k { get; set; }
    public required long[] ReferencePts90k { get; set; }
    internal long[] ReferencePtsFileOffsets { get; init; } = [];
    public required int MismatchCount { get; init; }
    public TsRepairPesRegionReason Reason { get; init; } = TsRepairPesRegionReason.PesSizeMismatch;
    public required TsRepairPesSignature[] BeforeAnchor { get; init; }
    public required TsRepairPesSignature[] ReferenceSignatures { get; init; }
    public required TsRepairPesSignature[] AfterAnchor { get; init; }
    public long[] ReferencePesStartOffsets { get; init; } = [];
    public long[] ReferencePesEndOffsets { get; init; } = [];
    public int[] ReferencePesStartContinuityCounters { get; init; } = [];
    public int[] ReferencePesPacketCounts { get; init; } = [];
    public List<TsRepairPesRegionCandidate> Candidates { get; } = [];
}

public sealed class TsRepairPesRegionCandidate
{
    public required string SourcePath { get; init; }
    public required int SourcePid { get; init; }
    public required long SourceStartOffset { get; init; }
    public required long SourceEndOffset { get; init; }
    public required int PacketCount { get; init; }
    public required long TimestampOffset90k { get; init; }
    public required int ElementaryLength { get; init; }
    public required int FingerprintMatches { get; init; }
    public long? ReferenceStartOffset { get; init; }
    public long? ReferenceEndOffset { get; init; }
    public int? ReferenceStartContinuityCounter { get; init; }
    public int? ReferencePacketCount { get; init; }
}

public sealed class TsRepairGap
{
    public required int ReferencePid { get; init; }
    public required long ReferenceInsertOffset { get; init; }
    // 参考源最后一包负载之后的位置；其间已有适配字段包或重复包时不使用区间补入。
    internal long PacketRangeStartOffset { get; init; } = -1;
    public required int ExpectedContinuityCounter { get; init; }
    public required int MissingPacketModulo { get; init; }
    public long ReferencePts90k { get; set; } = long.MinValue;
    /// <summary>未经时间轴校正的 <see cref="ReferencePts90k"/>，与大段缺口各边界的时间一致。</summary>
    internal long ReferenceOriginalPts90k { get; init; } = long.MinValue;
    /// <summary>
    /// 秒级缺失的一侧是连续相同的填充数据，按包匹配会把少量填充包误认为缺失内容，只能作为大段缺口补回。
    /// </summary>
    internal bool RequiresLargeGapRepair { get; set; }
    /// <summary>
    /// 缺口后的锚点之后首个 PES 与 <see cref="ReferenceOriginalPts90k"/> 的时间差，用来核对补入的长度；
    /// 没有读到时为 null。
    /// </summary>
    internal long? NextPesDistance90k { get; set; }
    /// <summary>从缺口到 <see cref="NextPesDistance90k"/> 所指 PES 之间，参考源留下的带负载包数。</summary>
    internal long NextPesPacketDistance { get; set; }
    /// <summary>从缺口之前最近的 PES 开头到缺口之间，参考源留下的带负载包数。</summary>
    internal long PreviousPesPacketDistance { get; init; }
    /// <summary>缺口之前最近的 PES 开头位置；缺口不在已知 PES 之内时为 -1。</summary>
    internal long PreviousPesStartOffset { get; init; } = -1;
    /// <summary>缺口前最后一个带负载包之后的位置；到 <see cref="ReferenceInsertOffset"/> 之间只有独立适配字段包。未知时为 -1。</summary>
    internal long PrecedingPacketEndOffset { get; init; } = -1;
    /// <summary>缺口之前参考轨道的带负载包数。</summary>
    internal long PrecedingPayloadPacketCount { get; init; }
    public required ulong[] BeforeAnchor { get; init; }
    public required ulong[] AfterAnchor { get; init; }
    public byte[]? BeforeElementaryAnchor { get; init; }
    public byte[]? BeforeElementarySuffix { get; init; }
    public int BeforeElementaryRepeatedSuffixLength { get; init; }
    public byte BeforeElementaryRepeatedSuffixByte { get; init; }
    public byte[]? AfterElementaryAnchor { get; init; }
    public int? ElementaryBytesUntilPesEnd { get; init; }
    public int? ElementaryBytesUntilFrameEnd { get; init; }
    public TsRepairElementaryKind ElementaryKind { get; init; }
    public long[] ReferenceDiscardOffsets { get; init; } = [];
    /// <summary>缺口两侧紧邻的参考包；缺口附近另有异常时为 null。</summary>
    internal TsRepairGapEdges? Edges { get; init; }
    public List<TsRepairGapCandidate> Candidates { get; } = [];
}

/// <summary>
/// 缺口两侧紧邻的参考包。丢包时这些包的负载可能也已写坏，而计数和错误标记仍然正常；
/// 此时用再往外的包定位，并用辅助源内容连同这些包一起替换。
/// </summary>
internal sealed class TsRepairGapEdges(
    ulong[] outerBeforeAnchor, long outerBeforePts90k, List<long> packetOffsets, List<long> adaptationOffsets)
{
    public ulong[] OuterBeforeAnchor { get; } = outerBeforeAnchor;
    /// <summary>外侧前锚点末包所在 PES 的 PTS；缺口旁的坏包可能正是 PES 开头，不能使用它的时间。</summary>
    public long OuterBeforePts90k { get; set; } = outerBeforePts90k;
    /// <summary>未经时间轴校正的 <see cref="OuterBeforePts90k"/>。</summary>
    public long OuterBeforeOriginalPts90k { get; } = outerBeforePts90k;
    public List<ulong> OuterAfterAnchor { get; } = new(outerBeforeAnchor.Length);
    /// <summary>外侧后锚点首包的位置。</summary>
    public long OuterAfterOffset { get; set; } = -1;
    /// <summary>缺口前后被替换的带负载包，两侧数量相同。</summary>
    public List<long> PacketOffsets { get; } = packetOffsets;
    /// <summary>两组外侧锚点之间的独立适配字段包。</summary>
    public List<long> AdaptationOffsets { get; } = adaptationOffsets;
    public bool IsComplete => OuterAfterAnchor.Count == OuterBeforeAnchor.Length;
}

/// <summary>辅助源同 PID 的完整包区间（起点含、终点不含），包数包含独立适配字段包。</summary>
public sealed record TsRepairPacketRange(long StartOffset, long EndOffset, int PacketCount, int PayloadPacketCount);

public sealed class TsRepairGapCandidate
{
    public required string SourcePath { get; init; }
    public required int SourcePid { get; init; }
    public long[] SourcePacketOffsets { get; init; } = [];
    public TsRepairPacketRange? SourcePacketRange { get; init; }
    internal long SourceAnchorPts90k { get; init; } = long.MinValue;
    public byte[]? ElementaryPayload { get; init; }
    public TsRepairPesBoundary[] PesBoundaries { get; init; } = [];
    public int SynthesizedPacketCount { get; init; }
    public int SourcePayloadPacketCount { get; init; }
    /// <summary>辅助源内容连同缺口两侧的参考包一起替换时，需要丢弃的参考包；只补缺口时为空。</summary>
    internal long[] ReplacedEdgeOffsets { get; init; } = [];
    /// <summary><see cref="ReplacedEdgeOffsets"/> 中位于缺口之前的带负载包数。</summary>
    internal int ReplacedPrecedingPacketCount { get; init; }
}

public sealed class TsRepairLargeGapTrackBoundary
{
    public required int ReferencePid { get; init; }
    public required long ReferenceMissingStartPts90k { get; set; }
    public required long ReferenceAfterPts90k { get; set; }
    public required long ReferenceAfterOffset { get; init; }
    public required int ReferenceAfterContinuityCounter { get; init; }
    public TsRepairPesSignature? ReferenceStartSignature { get; init; }
    /// <summary>
    /// 生成 <see cref="ReferenceStartSignature"/> 的参考 PES 的 PTS，与参考源各轨道时间同一时间轴。周期性内容会在不同时刻
    /// 产生相同指纹，辅助源起点须同时符合指纹与该时刻；未知时为 <see cref="long.MinValue"/>。
    /// </summary>
    public long ReferenceStartPts90k { get; init; } = long.MinValue;
    /// <summary>
    /// 修复区间从本轨道的缺包处开始时，缺包前最后几个参考包的负载指纹：辅助源内容从与之相同的包之后开始，
    /// 补回参考源中已不存在的起始内容。为空时按 <see cref="ReferenceStartSignature"/> 或 PTS 定位起点。
    /// </summary>
    public ulong[] StartPacketAnchor { get; init; } = [];
    public ulong[] BeforePacketAnchor { get; init; } = [];
    public ulong[] AfterPacketAnchor { get; init; } = [];
    /// <summary>缺包处所在参考 PES 的 PTS，未经时间轴校正；未知时为 <see cref="long.MinValue"/>。</summary>
    public long PacketAnchorPts90k { get; init; } = long.MinValue;
    /// <summary>
    /// 丢包落在 PES 中间时，丢包后首个参考包的位置；它早于 <see cref="ReferenceAfterOffset"/>（下一个完整 PES 的起点）。
    /// 没有这样的位置时为 -1。
    /// </summary>
    public long ReferenceLossOffset { get; init; } = -1;
    public int ReferenceLossContinuityCounter { get; init; }
    /// <summary><see cref="ReferenceLossOffset"/> 之前留下的半个 PES 的起点；没有时为 -1。</summary>
    internal long ReferencePartialPesStartOffset { get; init; } = -1;
    /// <summary>缺包前最后一个带负载包之后的位置，见 <see cref="TsRepairGap.PrecedingPacketEndOffset"/>。</summary>
    internal long PrecedingPacketEndOffset { get; init; } = -1;
    /// <summary>修复区间之前最后一个完整 PES 的 PTS；没有时为 <see cref="long.MinValue"/>。</summary>
    internal long PrecedingPesPts90k { get; init; } = long.MinValue;
    /// <summary><see cref="PrecedingPesPts90k"/> 所指 PES 的结束位置，即参考源中下一个 PES 的开头。</summary>
    internal long PrecedingPesEndOffset { get; init; } = -1;
    /// <summary>缺包处两侧紧邻的参考包，用于它们也已损坏的情况；不可用时为 null。</summary>
    internal TsRepairGapEdges? Edges { get; init; }
}

public sealed class TsRepairLargeGapTrackCandidate
{
    public required int ReferencePid { get; init; }
    public required int SourcePid { get; init; }
    public required int SourcePacketCount { get; init; }
    public required int SourcePayloadPacketCount { get; init; }
    public required long TimestampOffset90k { get; init; }
    public required long SourceStartOffset { get; init; }
    public required long SourceEndOffset { get; init; }
    /// <summary>辅助源内容止于 <see cref="TsRepairLargeGapTrackBoundary.ReferenceLossOffset"/>，而不是下一个完整 PES。</summary>
    public bool EndsAtReferenceLoss { get; init; }
    /// <summary>
    /// 与辅助源内容起点对应的参考位置：参考源从这里到缺口之间留下的包须丢弃，否则这部分内容会重复。
    /// 起点就是补入位置时为 -1。
    /// </summary>
    internal long ReferenceStartOffset { get; init; } = -1;
    /// <summary>辅助源内容连同缺包处两侧的参考包一起替换时的这些包；其他情况为 null。</summary>
    internal TsRepairGapEdges? ReplacedEdges { get; init; }
    /// <summary>辅助源内容止于 <see cref="ReplacedEdges"/> 的最后一个包之后，而不是下一个完整 PES。</summary>
    internal bool EndsAfterReplacedEdges { get; init; }
}

public sealed class TsRepairLargeGapCandidate
{
    public required string SourcePath { get; init; }
    public required long SourceStartOffset { get; init; }
    public required long SourceEndOffset { get; init; }
    public required long TimestampOffset90k { get; init; }
    public List<TsRepairLargeGapTrackCandidate> Tracks { get; } = [];
}

public sealed class TsRepairLargeGap
{
    public required int ProgramNumber { get; init; }
    public required int AnchorReferencePid { get; init; }
    public required long ReferenceInsertOffset { get; init; }
    public required long ReferenceBeforePts90k { get; set; }
    public long ReferenceOriginalMissingStartPts90k { get; set; } = long.MinValue;
    public required long ReferenceMissingStartPts90k { get; set; }
    public required long ReferenceAfterPts90k { get; set; }
    public required TsRepairPesSignature[] BeforeAnchor { get; init; }
    public required TsRepairPesSignature[] AfterAnchor { get; init; }
    public List<TsRepairLargeGapTrackBoundary> Tracks { get; } = [];
    public List<TsRepairLargeGapCandidate> Candidates { get; } = [];
    public bool IncludesPrecedingDamage =>
        ReferenceOriginalMissingStartPts90k != long.MinValue &&
        ReferenceMissingStartPts90k < ReferenceOriginalMissingStartPts90k;
    public long MissingDuration90k => Math.Max(0, ReferenceAfterPts90k - ReferenceMissingStartPts90k);
    public bool IsFullyRepairable => Candidates.Any(candidate => candidate.Tracks.Count >= Tracks.Count);
    public bool IsPartiallyRepairable => !IsFullyRepairable && Candidates.Any(candidate => candidate.Tracks.Count > 0);
}

public readonly record struct TsRepairPesBoundary(int ElementaryOffset, byte[] PesHeader);

public sealed class TsMultiSourceAnalysisResult
{
    public required TsRepairSourceAnalysis ReferenceSource { get; init; }
    public List<TsRepairSourceAnalysis> Sources { get; } = [];
    public List<TsRepairTrackAnalysis> Tracks { get; } = [];
    public List<TsRepairLargeGap> LargeGaps { get; } = [];
    public List<TsBroadcastTimeAnchor> ReferenceBroadcastTimes { get; } = [];
    public long TimelineStartPts90k { get; set; } = long.MinValue;
    public long TimelineEndPts90k { get; set; } = long.MinValue;
    public long LargeGapTimelineStartPts90k { get; set; } = long.MinValue;
    public TsRepairCoverageAnalysis? Coverage { get; internal set; }
    public int TotalGapCount => GetIssueCount(repairableOnly: false);
    public int RepairableGapCount => GetIssueCount(repairableOnly: true);
    public int RepairableLargeGapCount => LargeGaps.Count(item => item.Candidates.Count > 0);
    public long LargeGapDuration90k => LargeGaps.Sum(item => item.MissingDuration90k);

    private int GetIssueCount(bool repairableOnly)
    {
        var result = 0;
        foreach (var track in Tracks)
            result += repairableOnly ? track.RepairableIssueCount : track.IssueCount;
        return result;
    }
}

public enum TsMultiSourceProgressPhase
{
    ReferenceScan,
    DonorTimelineAnalysis,
    DonorScan,
    DonorMatchingScan,
    LargeGapMatching,
    CoverageAnalysis
}

public readonly record struct TsMultiSourceProgress(
    int SourceIndex,
    int SourceCount,
    string FilePath,
    long BytesProcessed,
    long FileSize,
    double BytesPerSecond,
    TimeSpan Elapsed,
    bool IsIntensiveAnalysis = false,
    int IntensiveTaskCompleted = 0,
    int IntensiveTaskCount = 0,
    TsMultiSourceProgressPhase Phase = TsMultiSourceProgressPhase.DonorMatchingScan)
{
    public double Percent => FileSize > 0 ? BytesProcessed * 100.0 / FileSize : 0;
}

public readonly record struct TsRepairSourceCompleted(
    string FilePath,
    bool IsReference,
    bool HasProgram,
    int ContinuityErrors,
    int TransportErrors,
    int PesSizeErrors)
{
    public int ErrorCount => ContinuityErrors + TransportErrors + PesSizeErrors;
}

public sealed class TsRepairOutputPlan
{
    public required TsMultiSourceAnalysisResult Analysis { get; init; }
    public HashSet<int> SelectedPids { get; } = [];
    public HashSet<long> SelectedLargeGapOffsets { get; } = [];
    public bool IncludeServiceInformation { get; init; } = true;
    public bool RepairTimelineOnOutput { get; init; }
    public Dictionary<long, List<TsPacketInsertion>> Insertions { get; } = [];
    public Dictionary<long, List<TsLargeGapInsertion>> LargeGapInsertions { get; } = [];
    public List<TsPacketReplacement> Replacements { get; } = [];
    public HashSet<long> DiscardPacketOffsets { get; } = [];
    public TsRepairCoveragePlan? Coverage { get; internal set; }
    public int RepairedGapCount { get; set; }
    public long RepairedPacketCount { get; set; }
    public int RepairedPesRegionCount { get; set; }
    public int RepairedLargeGapCount { get; set; }
    public long RepairedLargeGapDuration90k { get; set; }
}

public sealed class TsLargeGapTrackInsertion
{
    internal bool PcrOnly { get; init; }
    public required int SourcePid { get; init; }
    public required int TargetPid { get; init; }
    public required int StartContinuityCounter { get; init; }
    public required int SourcePacketCount { get; init; }
    public required int SourcePayloadPacketCount { get; init; }
    public required long TimestampOffset90k { get; init; }
    public required long PcrTimestampOffset90k { get; init; }
    public required long SourceStartOffset { get; init; }
    public required long SourceEndOffset { get; init; }
    public required long ReferenceDiscardStartOffset { get; init; }
    public required long ReferenceDiscardEndOffset { get; init; }
}

public sealed class TsLargeGapInsertion
{
    public required string SourcePath { get; init; }
    public required long SourceStartOffset { get; init; }
    public required long SourceEndOffset { get; init; }
    public required long Duration90k { get; init; }
    internal bool IsCoverageExtension { get; init; }
    public List<TsLargeGapTrackInsertion> Tracks { get; } = [];
}

public sealed class TsPacketInsertion
{
    public required string SourcePath { get; init; }
    public required int SourcePid { get; init; }
    public required int TargetPid { get; init; }
    public required int StartContinuityCounter { get; init; }
    public long[] SourcePacketOffsets { get; init; } = [];
    public TsRepairPacketRange? SourcePacketRange { get; internal set; }
    internal long ReferencePacketRangeStartOffset { get; init; } = -1;
    public byte[]? ElementaryPayload { get; init; }
    public TsRepairPesBoundary[] PesBoundaries { get; init; } = [];
    public int SynthesizedPacketCount { get; init; }
    public long TimestampOffset90k { get; init; }
    public long PcrTimestampOffset90k { get; init; }
}

public sealed class TsPacketReplacement
{
    public required string SourcePath { get; init; }
    public required int SourcePid { get; init; }
    public required int TargetPid { get; init; }
    public required long ReferenceStartOffset { get; init; }
    public required long ReferenceEndOffset { get; init; }
    public required int StartContinuityCounter { get; init; }
    public required int ReferencePacketCount { get; init; }
    public required long SourceStartOffset { get; init; }
    public required long SourceEndOffset { get; init; }
    public required int PacketCount { get; init; }
    public required long TimestampOffset90k { get; init; }
    public required long PcrTimestampOffset90k { get; init; }
    public bool PreserveSourceInterleaving { get; init; }
    public bool ElementaryPayloadOnly { get; init; }
    public int ElementaryLength { get; init; }
}

public sealed class TsRepairOutputResult
{
    public required TsFilterResult FilterResult { get; init; }
    public required int RepairedGapCount { get; init; }
    public required long RepairedPacketCount { get; init; }
    public required int RepairedPesRegionCount { get; init; }
    public required int RepairedLargeGapCount { get; init; }
    public required long RepairedLargeGapDuration90k { get; init; }
    public required long ReferenceErrorCount { get; init; }
    public required long RemainingErrorCount { get; init; }
    public required int RepairedTimelineIssueCount { get; init; }
    public required long RewrittenPcrCount { get; init; }
    public required long RewrittenTimestampCount { get; init; }
    public required int RemainingTimelineErrorCount { get; init; }
    public required int RemainingTimelineWarningCount { get; init; }
    public required TsRepairOutputPlan Plan { get; init; }
}
