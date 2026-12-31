using System;
using System.Collections.Generic;
using System.Linq;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Transcoding;

namespace TSCutter.FFmpeg.Muxing;

public sealed record MediaMuxStream(int Index, AVMediaType Type, AVCodecID CodecId, string Codec,
    string Parameters, string Language, string Title, int Disposition, IReadOnlyList<string> Containers)
{
    public IReadOnlyDictionary<string, AVCodecID> SubtitleConversions { get; init; } = new Dictionary<string, AVCodecID>();
    public int? Pid { get; init; }
    /// <summary>所属节目的编号；来源没有节目信息时为空。</summary>
    public IReadOnlyList<int> Programs { get; init; } = [];
    /// <summary>视频轨的画面规格；其他轨道和封面为 null。</summary>
    public MediaMuxVideoFormat? Video { get; init; }
    /// <summary>音轨的声道数；其他轨道和不能确定时为 0。</summary>
    public int Channels { get; init; }
    public bool IsSelectable => CodecId != AVCodecID.AV_CODEC_ID_NONE && Type is
        AVMediaType.AVMEDIA_TYPE_VIDEO or AVMediaType.AVMEDIA_TYPE_AUDIO or
        AVMediaType.AVMEDIA_TYPE_SUBTITLE or AVMediaType.AVMEDIA_TYPE_ATTACHMENT;
    public bool IsAttachment => Type == AVMediaType.AVMEDIA_TYPE_ATTACHMENT;
    public bool IsCover => (Disposition & 1024) != 0;
    public bool IsTimed => !IsAttachment && !IsCover;

    /// <summary>不经转码即可写入该容器；<see cref="Containers"/> 还包含需要转换文字字幕才能写入的容器。</summary>
    public bool CanCopyTo(string container) => Containers.Contains(container) && !SubtitleConversions.ContainsKey(container);

    internal bool CanMuxTo(string container, bool copyOnly) =>
        copyOnly ? CanCopyTo(container) : Containers.Contains(container);
}

/// <summary>
/// 按流参数得出的画面规格，不解码画面。<paramref name="DolbyVisionProfile"/> 没有杜比视界时为 null；
/// <paramref name="NeedsDolbyVision"/> 表示基础层没有兼容格式，去掉杜比视界后颜色错误。
/// </summary>
public sealed record MediaMuxVideoFormat(int Width, int Height, bool IsInterlaced, int BitDepth, bool IsHdr,
    int? DolbyVisionProfile, bool NeedsDolbyVision);

public sealed record MediaMuxSource(string Path, long Size, DateTime Modified, string Format,
    double Duration, IReadOnlyList<MediaMuxStream> Streams)
{
    public IReadOnlyList<MediaMuxStream> AllStreams { get; init; } = Streams;
    public string Name => System.IO.Path.GetFileName(Path);
}

public sealed record MediaMuxTrack(MediaMuxSource Source, MediaMuxStream Stream, string Language,
    string Title, decimal OffsetMilliseconds, bool Default, bool Forced)
{
    /// <summary>重新编码这条音轨或视频轨，设置的种类须与轨道一致；为空时复制码流。</summary>
    public TrackTranscodeSettings? Transcode { get; init; }
}

/// <param name="CopyOnly">只允许复制码流：任一轨道需要转码（如字幕转换）时拒绝整个请求。</param>
public sealed record MediaMuxRequest(string OutputPath, string Container, IReadOnlyList<MediaMuxTrack> Tracks,
    bool Shortest = false, bool ShortestIncludesSubtitles = false, bool FastStart = false, bool CopyOnly = false);
/// <param name="IsFirstPass">正在做两遍编码的第一遍；之后的正式输出重新从 0 计算进度。</param>
public readonly record struct MediaMuxProgress(double Percent, long Bytes, double BytesPerSecond, bool IsFirstPass = false);

/// <summary>
/// 混流结果；<see cref="Av3aConfigurationRecovered"/> 表示写 MP4 前按码流补全了 AV3A 配置，
/// <see cref="TracksExcluded"/> 表示按源 PID 排除了来源中实际存在的轨道。
/// </summary>
public sealed record MediaMuxResult(bool Av3aConfigurationRecovered, bool TracksExcluded = false)
{
    /// <summary>自动选择的显卡编码中途失败、从头改用软件编码时为失败的原因，否则为 null。</summary>
    public string? HardwareEncoderFailure { get; init; }
}

public enum MediaMuxError
{
    InvalidRequest, SameFile, SourceChanged, UnsupportedTrack, MissingTimestamp, NonMonotonicTimestamp, NoPackets
}

public sealed class MediaMuxException(MediaMuxError code, string detail = "") : Exception(detail)
{
    public MediaMuxError Code { get; } = code;
}

public enum MediaMuxOperation
{
    OpenInput, PrepareTracks, CreateOutput, WriteHeader, WritePackets, ConvertSubtitle, FinalizeOutput
}

public sealed class MediaMuxFailureException(MediaMuxOperation operation, string container, string track,
    string diagnostic, Exception cause) : Exception(cause.Message, cause)
{
    public MediaMuxOperation Operation { get; } = operation;
    public string Container { get; } = container;
    public string Track { get; } = track;
    public string Diagnostic { get; } = diagnostic;
}

public enum MediaMuxSelectionError { DuplicateIndex, UnavailableIndex }

/// <param name="position">出问题的选择在请求中的位置（从 0 开始）。</param>
public sealed class MediaMuxSelectionException(MediaMuxSelectionError code, int index, int position = 0) : Exception
{
    public MediaMuxSelectionError Code { get; } = code;
    public int Index { get; } = index;
    public int Position { get; } = position;
}
