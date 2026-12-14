using System;
using System.Collections.Generic;
using System.Linq;

namespace TSCutter.Core.TransportStream.Processing;

public enum TsBinaryMergeMode
{
    Direct,
    ExactOverlap,
    ContentOverlap
}

public enum TsBinaryMergeProgressPhase
{
    Validating,
    Searching,
    Verifying,
    Writing
}

public sealed record TsBinaryMergeSourceSnapshot(
    string FilePath,
    long FileSize,
    DateTime LastWriteTimeUtc);

public sealed class TsBinaryMergeJoinAnalysis
{
    public required int SourceIndex { get; init; }
    public required int PreviousSourceIndex { get; init; }
    public required long OverlapBytes { get; init; }
    public required long AppendOffset { get; init; }
    public required bool HasReliableOverlap { get; init; }
    public bool IsFullyContained { get; init; }
}

public sealed class TsBinaryMergeAnalysis
{
    internal TsBinaryMergeAnalysis(TsBinaryMergeMode mode,
        IReadOnlyList<TsBinaryMergeSourceSnapshot> sources,
        IReadOnlyList<TsBinaryMergeJoinAnalysis> joins, long estimatedOutputBytes)
    {
        Mode = mode;
        Sources = Array.AsReadOnly(sources.ToArray());
        Joins = Array.AsReadOnly(joins.ToArray());
        EstimatedOutputBytes = estimatedOutputBytes;
        HasUnmatchedJoins = Joins.Any(join => !join.HasReliableOverlap);
    }

    public TsBinaryMergeMode Mode { get; }
    public IReadOnlyList<TsBinaryMergeSourceSnapshot> Sources { get; }
    public IReadOnlyList<TsBinaryMergeJoinAnalysis> Joins { get; }
    public long EstimatedOutputBytes { get; }
    public bool HasUnmatchedJoins { get; }
}

public readonly record struct TsBinaryMergeProgress(
    TsBinaryMergeProgressPhase Phase,
    int CurrentSourceIndex,
    int SourceCount,
    long BytesProcessed,
    long TotalBytes,
    double BytesPerSecond,
    double Percent,
    TsBinaryMergeJoinAnalysis? CompletedJoin = null);

public sealed record TsBinaryMergeRequest(
    IReadOnlyList<string> SourcePaths,
    string OutputPath,
    TsBinaryMergeAnalysis? Analysis = null,
    bool AppendUnmatchedSources = false,
    bool JoinContinuityCounters = false);

public readonly record struct TsBinaryMergeJoinResult(int PreviousSourceIndex, int SourceIndex, long BytesSkipped);

public sealed class TsBinaryMergeResult
{
    public required string OutputPath { get; init; }
    public required long OutputBytes { get; init; }
    public required int SourceCount { get; init; }
    public required long RemovedOverlapBytes { get; init; }
    public required int UnmatchedJoinCount { get; init; }
    public required TimeSpan Elapsed { get; init; }
    public IReadOnlyList<TsBinaryMergeJoinResult> Joins { get; init; } = [];
}

public enum TsBinaryMergeErrorCode
{
    TooFewSources,
    SourceMissing,
    SourceChanged,
    InvalidPacketStructure,
    OutputMatchesSource,
    AnalysisRequired,
    AnalysisSourceMismatch,
    UnmatchedJoin,
    InvalidAnalysis
}

public sealed class TsBinaryMergeException(
    TsBinaryMergeErrorCode code,
    params object[] arguments) : Exception
{
    public TsBinaryMergeErrorCode Code { get; } = code;
    public object[] Arguments { get; } = arguments;
}
