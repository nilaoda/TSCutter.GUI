using System;
using System.Collections.Generic;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Psi;
using TSCutter.Core.TransportStream.Processing;

namespace TSCutter.Core.TransportStream.Repair;

public enum TsTimelineIssueKind
{
    TemporaryPcrOffset,
    GradualPcrDrift,
    PersistentClockDiscontinuity
}

public enum TsTimelineRepairErrorCode
{
    OutputMatchesSource,
    SourceChanged,
    SyncLost,
    NoSync
}

public sealed class TsTimelineRepairException(
    TsTimelineRepairErrorCode code,
    params object[] arguments) : Exception
{
    public TsTimelineRepairErrorCode Code { get; } = code;
    public object[] Arguments { get; } = arguments;
}

public sealed class TsTimelineRepairIssue
{
    public required TsTimelineIssueKind Kind { get; init; }
    public required int PcrPid { get; init; }
    public required long StartPacket { get; init; }
    public required long EndPacket { get; init; }
    /// <summary>修正后时间线上的起止位置，从该 PCR PID 的首个 PCR 起算。</summary>
    public double StartTimeSeconds { get; internal set; }
    public double EndTimeSeconds { get; internal set; }
    public required double CorrectionSeconds { get; init; }
    public required bool AffectsStreamTimestamps { get; init; }
    public bool IsRepairable { get; init; } = true;
}

/// <summary>时钟向前跨越且没有回到原时间线的位置：可能是录像缺少内容，不修正。</summary>
public sealed class TsTimelineKeptGap
{
    public required int PcrPid { get; init; }
    public required long PacketIndex { get; init; }
    public required double GapSeconds { get; init; }
    /// <summary>缺口结束处在修正后时间线上的位置。</summary>
    public double TimeSeconds { get; internal set; }
}

public sealed class TsTimelineRepairAnalysis
{
    public required string FilePath { get; init; }
    public required long FileSize { get; init; }
    public required long SyncOffset { get; init; }
    public required TsCheckResult CheckResult { get; init; }
    public List<TsTimelineRepairIssue> Issues { get; } = [];
    /// <summary>超过 10 秒、按可能的内容缺失保留的正向跨越。</summary>
    public List<TsTimelineKeptGap> KeptGaps { get; } = [];
    internal List<TsTimelineCorrectionSegment> Segments { get; } = [];
    public int RepairableIssueCount => Issues.FindAll(item => item.IsRepairable).Count;
    public bool HasTimestampCorrections => Issues.Exists(item => item.AffectsStreamTimestamps);
}

internal sealed class TsTimelineCorrectionSegment
{
    public required int PcrPid { get; init; }
    public required long StartPacket { get; init; }
    public required long EndPacketExclusive { get; init; }
    public required long StartAnchorPacket { get; init; }
    public required long EndAnchorPacket { get; init; }
    public required long ConstantOffset90k { get; init; }
    public required bool UseInterpolation { get; init; }
    public required bool AffectsStreamTimestamps { get; init; }
    public TsTimelineCorrectionPoint[] CorrectionPoints { get; init; } = [];

    public long GetCorrection90k(long packetIndex)
    {
        if (packetIndex < StartPacket || packetIndex >= EndPacketExclusive)
            return 0;
        if (!UseInterpolation || EndAnchorPacket <= StartAnchorPacket)
            return ConstantOffset90k;

        // 插值的是独立修正量，而非原始锚点的绝对 PCR；这样不会取消其他持续区段的修正。
        var low = 0;
        var high = CorrectionPoints.Length - 1;
        while (low + 1 < high)
        {
            var middle = (low + high) / 2;
            if (CorrectionPoints[middle].PacketIndex <= packetIndex)
                low = middle;
            else
                high = middle;
        }
        var before = CorrectionPoints[low];
        var after = CorrectionPoints[high];
        var ratio = (packetIndex - before.PacketIndex) / (double)(after.PacketIndex - before.PacketIndex);
        return before.Correction90k +
               (long)Math.Round((after.Correction90k - before.Correction90k) * ratio);
    }
}

internal readonly record struct TsTimelineCorrectionPoint(long PacketIndex, long Correction90k);

public readonly record struct TsTimelineRepairProgress(
    long BytesProcessed,
    long FileSize,
    double BytesPerSecond,
    TimeSpan Elapsed,
    bool IsOutput)
{
    public double Percent => FileSize > 0 ? BytesProcessed * 100.0 / FileSize : 0;
}

public sealed class TsTimelineRepairResult
{
    public required string OutputPath { get; init; }
    public required long FileSize { get; init; }
    public required int RepairedIssueCount { get; init; }
    public required long RewrittenPcrCount { get; init; }
    public required long RewrittenTimestampCount { get; init; }
    public required int RemainingPcrErrorCount { get; init; }
    public required int RemainingPcrWarningCount { get; init; }
    public required TimeSpan Elapsed { get; init; }
}
