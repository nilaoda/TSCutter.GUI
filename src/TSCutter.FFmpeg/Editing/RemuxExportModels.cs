using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using FFmpeg.AutoGen.Abstractions;

namespace TSCutter.FFmpeg.Editing;

// EndSeconds 为包含式终点关键帧；null 表示保留到文件末尾。
/// <param name="EndExclusive">止于终点关键帧之前：该关键帧不写入，音频、字幕在它的显示时间截止（删除模式的保留段）。</param>
/// <param name="StartSignature">起点关键帧压缩包的签名文本；DVD 按签名定位，找不到或为 null 时按时间定位。</param>
/// <param name="EndSignature">终点关键帧压缩包的签名文本，用法同上。</param>
internal sealed record RemuxExportSegment(string SourcePath, double StartSeconds, double? EndSeconds,
    RemuxExportSettings Settings, bool EndExclusive = false, string? StartSignature = null, string? EndSignature = null);

internal sealed record RemuxExportRequest(string OutputPath, IReadOnlyList<RemuxExportSegment> Segments);
internal readonly record struct RemuxExportProgress(double Percent, double BytesPerSecond, double RemainingSeconds);
internal sealed record RemuxExportTrack(int Index, string Codec, AVMediaType Type, string Language, string Title, int Disposition);

/// <summary>TS 源中可选的一条轨道：PMT 中的基本流及其所属节目（节目号）。</summary>
internal sealed record TsExportTrack(int Pid, RemuxExportTrack Track, IReadOnlyList<int> Programs);

internal enum RemuxExportError
{
    InvalidRequest, SameFile, UnsupportedContainer, UnsupportedTrack, IncompatibleStreams,
    InvalidBoundary, UnsafeGop, UnsafeDiscBoundary, SubtitleTiming, MissingTimestamp, NonMonotonicTimestamp, SourceChanged, NoPackets
}

internal sealed class RemuxExportException(RemuxExportError code, string detail = "") : Exception(detail)
{
    public RemuxExportError Code { get; } = code;
    /// <summary>起点不能使用时，附近可以作为起点的关键帧时间（与片段起点同一时间轴，秒）。</summary>
    public IReadOnlyList<double> UsableStarts { get; init; } = [];
}
