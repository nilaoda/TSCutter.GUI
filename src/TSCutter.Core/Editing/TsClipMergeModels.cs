using System;

namespace TSCutter.Core.Editing;

/// <summary>源文件中的一个剪辑区间：字节范围为 [起点, 终点)，时间为同一时间线上的秒数。</summary>
public readonly record struct TsClipMergeRange(
    long StartPosition,
    long EndPosition,
    double StartTimeSeconds,
    double EndTimeSeconds);

public readonly record struct TsClipMergeProgress(
    long BytesProcessed,
    long TotalBytes,
    double BytesPerSecond,
    TimeSpan Elapsed)
{
    public double Percent => TotalBytes > 0 ? BytesProcessed * 100.0 / TotalBytes : 0;
}

public enum TsClipMergeErrorCode
{
    OutputMatchesSource,
    SourceChanged,
    NoSync,
    InvalidRange,
    ProgramTablesUnavailable,

    /// <summary>无法确定音频延迟作用的音轨；参数为目标节目号，未指定节目时没有参数。</summary>
    AudioDelayTracksUnavailable
}

public sealed class TsClipMergeException(
    TsClipMergeErrorCode code,
    params object[] arguments) : Exception
{
    public TsClipMergeErrorCode Code { get; } = code;
    public object[] Arguments { get; } = arguments;
}
