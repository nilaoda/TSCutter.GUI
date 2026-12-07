using System;
using System.Collections.Generic;

namespace TSCutter.Core.TransportStream.Repair;

public enum TsRepairCoverageExclusion
{
    None,
    NoVerifiedOverlap,
    IncompleteTrackMapping,
    DamagedSource,
    UnstableClock,
    IndexLimit
}

public sealed class TsRepairCoverageSource
{
    public required string SourcePath { get; init; }
    public TsRepairCoverageExclusion Exclusion { get; internal set; }
    internal Dictionary<int, TsRepairCoverageTrack> Tracks { get; } = [];
}

public sealed class TsRepairCoverageAnalysis
{
    public List<TsRepairCoverageSource> Sources { get; } = [];
    internal Dictionary<string, TsRepairCoverageIndex> Indexes { get; } = new(StringComparer.Ordinal);
}

/// <summary>在参考源时间轴上的输出区间；轨道边界分别落在同一 PES 的起点，避免重叠处重复或截断音视频。</summary>
public sealed class TsRepairCoverageSpan
{
    public required string SourcePath { get; init; }
    public required bool IsReference { get; init; }
    public long StartPts90k { get; internal set; }
    public long EndPts90k { get; internal set; }
    internal Dictionary<int, (long Start, long End)> Ranges { get; } = [];
}

public sealed class TsRepairCoveragePlan
{
    public List<TsRepairCoverageSpan> Spans { get; } = [];
    public Dictionary<string, TsRepairCoverageExclusion> ExcludedSources { get; } = new(StringComparer.Ordinal);
    public List<TsRepairCoverageGap> UncoveredIntervals { get; } = [];
    public long AddedHead90k { get; internal set; }
    public long AddedTail90k { get; internal set; }
    public long AddedDuration90k => AddedHead90k + AddedTail90k;
    public long OutputDuration90k { get; internal set; }
}

internal sealed class TsRepairCoverageIndex
{
    public required TsRepairSourceAnalysis Source { get; init; }
    public required DateTime LastWriteTimeUtc { get; init; }
    public Dictionary<int, TsRepairCoveragePidIndex> Tracks { get; } = [];
    public bool LimitReached { get; set; }
    public bool HasClockDiscontinuity { get; set; }
}

internal sealed class TsRepairCoveragePidIndex
{
    public required TsRepairTrackAnalysis Track { get; init; }
    public List<TsRepairCoverageAnchor> Anchors { get; } = [];
    public List<long> DamageOffsets { get; } = [];
}

public sealed record TsRepairCoverageGap(string SourcePath, int ReferencePid, long StartPts90k, long EndPts90k);

internal readonly record struct TsRepairCoverageAnchor(
    long Offset, long Pts90k, TsRepairPesSignature Signature);

internal sealed record TsRepairCoverageTrack(TsRepairCoveragePidIndex Index, long TimestampOffset90k);
