using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using FFmpeg.AutoGen.Abstractions;

namespace TSCutter.FFmpeg.Editing;

/// <summary>起止均为视频流原始 PTS，包含所选帧；EndPts 为 null 表示保留到文件末尾。</summary>
/// <param name="EndExclusive">终点画面本身不输出，片段止于它之前的画面（删除模式的保留段止于删除起点之前）。</param>
/// <param name="StartSignature">DVD 起点画面的锚点文本（附近关键帧签名与相对偏移）；导出时据此换算起点，其他来源为 null。</param>
/// <param name="EndSignature">DVD 终点画面的锚点文本，用法同上。</param>
internal sealed record FrameAccurateExportSegment(string SourcePath, long StartPts, long? EndPts,
    FrameAccurateExportSettings Settings, bool EndExclusive = false, string? StartSignature = null, string? EndSignature = null)
{
    internal bool EncodeVideoPatch { get; init; }
    internal IReadOnlyList<JoinerAudioTarget> AudioPatches { get; init; } = [];
}

internal readonly record struct JoinerStaticHdr(bool Mastering, bool ContentLight);
internal sealed record JoinerVideoTarget(string SourcePath, int VideoIndex, AVCodecID Codec,
    AVFieldOrder FieldOrder, long StartPts, JoinerStaticHdr? StaticHdr);

internal sealed record FrameAccurateExportRequest(string OutputPath, IReadOnlyList<FrameAccurateExportSegment> Segments,
    bool NormalizeTimestamps = false)
{
    /// <summary>
    /// 本次导出明确排除的源 PID，包括当前源中没有的；之后的封装步骤按这些源 PID 去掉轨道。
    /// 由复用器写出 M2TS、轨道要改用新 PID 时一并避开，保留的轨道不会因此被去掉。只用于本次导出，不写入工程。
    /// </summary>
    public IReadOnlyCollection<int> ExcludedSourcePids { get; init; } = [];

    /// <summary>
    /// TS 来源中指定了语言的轨道（PID），由复用器写出时使用；按传输包写出时，在写出的节目表中改写。其他来源在各段的设置中指定。
    /// </summary>
    public IReadOnlyDictionary<int, string>? AudioLanguages { get; init; }

    /// <summary>Joiner 拼接 MP4/MKV 时按帧精确剪辑。普通音轨仅复制完整落在区间内的访问单元，修补轨道按相邻段的音频终点交接。</summary>
    internal bool IsOrdinaryJoiner { get; init; }

    /// <summary>Joiner 拼接 TS 时必须基于源传输包写出，不能初始化或回退到 FFmpeg 的 TS 复用器。</summary>
    internal bool RequireNativeTransport { get; init; }
    /// <summary>跨编码修补时提供主体视频的参数来源。原生 TS 每次只提交一个补片。</summary>
    internal JoinerVideoTarget? VideoTarget { get; init; }
    /// <summary>原生 TS 复制时允许丢弃前导画面、改写码流头等操作，但不得重编码视频。</summary>
    internal bool NativeCopyOnly { get; init; }
    internal int? NativeProgramId { get; init; }

    /// <summary>原生 TS 拼接时判断是否保留完整的音频访问单元。参数依次为源 PID、输出 PTS 和时长，后两者以 90 kHz 为时基。</summary>
    internal Func<int, long, long, bool>? KeepNativeAudio { get; init; }

    /// <summary>Joiner 预检确认直接复制的 GOP 区间。原生 TS 导出重新规划时，不得将该区间划入首尾重编码范围。</summary>
    internal (long Start, long? EndExclusive)? RequiredNativeCopy { get; init; }
}

public enum FrameAccurateSupport
{
    Supported,
    Codec,
    Interlaced,
    PixelFormat,
    DolbyVision,
    DolbyVisionContainer,
    DynamicHdr,
    Pulldown,
    MultipleVideo,
    Encoder,
    Container,
    /// <summary>H.264 或 MPEG-2 只有 P/B 条带的恢复点、没有完整关键帧（逐行刷新），复制部分无法无缝衔接。</summary>
    GradualRefresh
}

internal enum FrameAccurateExportError
{
    InvalidRequest,
    SameFile,
    Unsupported,
    UnsupportedTrack,
    FrameNotFound,
    NoRandomAccessPoint,
    ReencodeTooLong,
    IncompatibleStream,
    TimestampNormalizationRequired,
    AudioRebuildWithDtsCorrection,
    AudioRebuildRequiresNativeTs,
    NonMonotonicTimestamp,
    SourceChanged,
    EncodeFailed
}

internal sealed class FrameAccurateExportException(FrameAccurateExportError code, string detail = "",
    FrameAccurateSupport support = FrameAccurateSupport.Supported) : Exception(string.IsNullOrEmpty(detail) ? code.ToString() : $"{code}: {detail}")
{
    public FrameAccurateExportError Code { get; } = code;
    public string Detail { get; } = detail;
    public FrameAccurateSupport Support { get; } = support;
}

/// <summary>导出完成后的实际处理范围，用于测试和日志记录重编码比例。</summary>
internal sealed record FrameAccurateSegmentReport(int EncodedFrames, int CopiedPackets, long? CopyStartPts, long? CopyEndPts);

/// <summary>帧精确导出当前所处的处理阶段，供导出窗口说明正在做什么。</summary>
public enum FrameAccuratePhase
{
    /// <summary>定位并解码到起点所在的关键帧，尚未写出画面。</summary>
    Preparing,
    /// <summary>重新编码起点到首个可直接复制的关键帧之间的画面。</summary>
    EncodingHead,
    /// <summary>直接复制原始压缩数据。</summary>
    Copying,
    /// <summary>重新编码最后一个可复制关键帧到终点之间的画面。</summary>
    EncodingTail,
    /// <summary>写入其余轨道、文件尾并校验来源。</summary>
    Finishing
}

public enum FrameAccuratePartKind { Encode, Copy }

/// <summary>导出计划中的一段：输出时间轴上的起点与时长（秒），以及它属于第几个片段。</summary>
public sealed record FrameAccuratePlanPart(int Segment, FrameAccuratePartKind Kind, double Start, double Duration);

/// <summary>
/// 帧精确导出进度：除总体百分比外，附带整份导出计划（各片段的重编码/复制分布）、当前阶段与输出时间轴上的位置，
/// 以及已重新编码的画面数和已复制的视频包数（各片段累计）。
/// </summary>
internal sealed record FrameAccurateExportProgress(double Percent, double BytesPerSecond, double RemainingSeconds,
    IReadOnlyList<FrameAccuratePlanPart> Plan, double TotalSeconds, int Segment, int SegmentCount,
    FrameAccuratePhase Phase, double Position, int EncodedFrames, long CopiedPackets);
