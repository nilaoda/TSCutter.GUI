using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.Media;

namespace TSCutter.FFmpeg.Editing;

// EndSeconds 为包含式终点关键帧；null 表示保留到文件末尾。
/// <param name="EndExclusive">止于终点关键帧之前：该关键帧及其前导画面不写入，音频、字幕在最后一个保留画面显示结束时截止（删除模式的保留段）。</param>
/// <param name="StartSignature">起点关键帧压缩包的签名文本；DVD 按签名定位，找不到或为 null 时按时间定位。</param>
/// <param name="EndSignature">终点关键帧压缩包的签名文本，用法同上。</param>
internal sealed record RemuxExportSegment(string SourcePath, double StartSeconds, double? EndSeconds,
    RemuxExportSettings Settings, bool EndExclusive = false, string? StartSignature = null, string? EndSignature = null)
{
    // 按帧精确转码视频时，源关键帧仅用于解码预滚，实际输出以所选帧为界。
    internal bool ExactTranscodedVideo { get; init; }

    // Joiner 复制视频且不包含终点关键帧时，检查是否会漏掉在该帧之前显示的前导画面。
    internal bool VerifyJoinerBoundary { get; init; }
    internal long? HevcDisplayEndPts { get; init; }

    // 明确选中视频末帧时，视频读至末尾，其他轨道的截止时间和下一片段的偏移仍按 EndSeconds 计算。
    internal bool EndAtVideoEof { get; init; }
}

internal sealed record RemuxExportRequest(string OutputPath, IReadOnlyList<RemuxExportSegment> Segments)
{
    // Joiner 已完成轨道匹配，输出轨道的语言、标题和默认标记统一沿用首段的值。
    public bool UseFirstTrackMetadata { get; init; }
}
internal readonly record struct RemuxExportProgress(double Percent, double BytesPerSecond, double RemainingSeconds);
internal sealed record RemuxExportTrack(int Index, string Codec, AVMediaType Type, string Language, string Title, int Disposition)
{
    /// <summary>重新封装导出时能原样保留该轨道的容器。</summary>
    public IReadOnlyList<string> CopyContainers { get; init; } = [];
    /// <summary>MOV、MP4 的时间码轨道，起始时间码已记入视频轨道，导出时随视频写出，不作为单独的轨道选择。</summary>
    public bool IsVideoTimecode { get; init; }
    /// <summary>从 MKV 导出时按“快速定位字幕”的设置回看的字幕，见 <see cref="RemuxExportService.UsesSubtitleSeek"/>。</summary>
    public bool UsesSubtitleSeek { get; init; }
    /// <summary>
    /// 导出时可以指定语言：音轨，或只有一种语言的字幕轨。图文电视与 DVB 字幕的一条轨道可以按页分成多种语言，改成一种会标错。
    /// </summary>
    public bool CanSetLanguage => Type == AVMediaType.AVMEDIA_TYPE_AUDIO ||
        Type == AVMediaType.AVMEDIA_TYPE_SUBTITLE && Language.Split(',').Distinct().Count() == 1;
}

/// <summary>
/// TS 源中可选的一条轨道：PMT 中的基本流及其所属节目（节目号）；<paramref name="CopyContainers"/> 是不转码即可保留它的换封装容器。
/// </summary>
internal sealed record TsExportTrack(int Pid, RemuxExportTrack Track, IReadOnlyList<int> Programs, IReadOnlyList<string> CopyContainers);

// 保留原参数供诊断和本地化，不把格式化后的文本作为兼容性结果。
internal abstract record RemuxStreamMismatch
{
    public sealed record Codec(AVCodecID First, AVCodecID Other) : RemuxStreamMismatch;
    public sealed record Dimensions(int FirstWidth, int FirstHeight, int OtherWidth, int OtherHeight) : RemuxStreamMismatch;
    public sealed record SampleAspect(int FirstNumerator, int FirstDenominator, int OtherNumerator, int OtherDenominator) : RemuxStreamMismatch;
    public sealed record AudioFormat(int FirstRate, int FirstChannels, int OtherRate, int OtherChannels) : RemuxStreamMismatch;
    public sealed record CodecParameters : RemuxStreamMismatch;
    public sealed record Cover : RemuxStreamMismatch;
    public sealed record Metadata : RemuxStreamMismatch;
    public sealed record CodecSideData(AVPacketSideDataType? Type) : RemuxStreamMismatch;
    public sealed record ContainerCodec(string CodecName, string Container) : RemuxStreamMismatch;
}

internal enum RemuxExportError
{
    InvalidRequest, SameFile, UnsupportedContainer, UnsupportedTrack, IncompatibleStreams,
    InvalidBoundary, UnsafeGop, UnsafeDiscBoundary, MissingTimestamp, NonMonotonicTimestamp, SourceChanged, NoPackets
}

/// <summary>来源的时间戳中途重新开始，时间与画面不再对应，不能剪辑。<paramref name="seconds"/> 是重新开始之前的时间。</summary>
internal sealed class SourceTimestampException(double seconds) : Exception($"The source timestamps start over after {seconds:F3} s.")
{
    public double Seconds { get; } = seconds;

    /// <summary>来源是 FLV 且时间戳中途重新开始时抛出。</summary>
    public static void ThrowIfRestarted(string path, CancellationToken token)
    {
        if (FlvTimestampUtil.FindRestart(path, token.ThrowIfCancellationRequested) is { } seconds)
            throw new SourceTimestampException(seconds);
    }
}

/// <summary>片段跨过了画面或声音参数改变的位置，例如直播中途切换了分辨率。<paramref name="seconds"/> 是改变的时间。</summary>
internal sealed class SourceConfigurationException(double seconds) : Exception($"The codec configuration changes at {seconds:F3} s.")
{
    public double Seconds { get; } = seconds;
}

internal sealed class RemuxExportException(RemuxExportError code, string detail = "") : Exception(detail)
{
    public RemuxExportError Code { get; } = code;
    /// <summary>起点不能使用时，附近可以作为起点的关键帧时间（与片段起点同一时间轴，秒）。</summary>
    public IReadOnlyList<double> UsableStarts { get; init; } = [];
}
