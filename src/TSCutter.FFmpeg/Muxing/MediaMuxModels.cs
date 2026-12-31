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

/// <summary>
/// 来源中要输出的一段，起止是视频轨画面的原始 PTS。<paramref name="EndPts"/> 为 null 表示到文件结尾，否则包含终点画面；
/// <paramref name="EndExclusive"/> 为 true 时终点画面不输出。
/// </summary>
/// <param name="StartPosition">起点画面在 TS 文件中的字节位置，录像中途重新计时也能据此找到起点；未知时为 -1，按时间查找。</param>
public sealed record MediaMuxRange(long StartPts, long? EndPts, bool EndExclusive = false, long StartPosition = -1);

/// <param name="CopyOnly">只允许复制码流：任一轨道需要转码（如字幕转换）时拒绝整个请求。</param>
public sealed record MediaMuxRequest(string OutputPath, string Container, IReadOnlyList<MediaMuxTrack> Tracks,
    bool Shortest = false, bool ShortestIncludesSubtitles = false, bool FastStart = false, bool CopyOnly = false)
{
    /// <summary>
    /// 只输出来源的这些段，按顺序首尾相接；为空时输出整个文件。所有轨道须来自同一个来源，其中只有一条视频轨，并且重新编码：
    /// 起止精确到画面，转码的音频精确到样本，复制的音频按完整的帧取舍。
    /// </summary>
    public IReadOnlyList<MediaMuxRange> Ranges { get; init; } = [];
    /// <summary>
    /// 只输出内容中间的这么多秒，用于试转；内容不够长时全部输出。对轨道的要求与 <see cref="Ranges"/> 相同。
    /// </summary>
    public double? SampleSeconds { get; init; }

    internal bool UsesRanges => Ranges.Count > 0 || SampleSeconds is not null;
}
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
    /// <summary>重新编码的视频在输出中的时长（秒）；没有时为 0。</summary>
    public double EncodedSeconds { get; init; }
    /// <summary>重新编码视频实际使用的编码器；没有重新编码视频时为 null。</summary>
    public TranscodeVideoEncoder? VideoEncoder { get; init; }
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
