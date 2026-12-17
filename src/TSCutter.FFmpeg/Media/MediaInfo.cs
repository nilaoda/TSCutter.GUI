using System.Collections.Generic;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.Discs;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// 媒体信息。<see cref="MediaInfoBuilder"/> 只读取并填充这些字段，文字报告和结构化输出各自决定怎么显示。
/// 未知或不适用的项为空。
/// </summary>
public sealed record MediaInfo(MediaInfoGeneral General, IReadOnlyList<MediaInfoStream> Streams,
    IReadOnlyList<MediaInfoProgram> Programs, MediaInfoDisc? Disc = null);

/// <summary>整个文件的概要。</summary>
public sealed record MediaInfoGeneral
{
    public required string Path { get; init; }

    /// <summary>FFmpeg 识别出的容器名，例如 mpegts、matroska,webm。</summary>
    public string? Container { get; init; }

    /// <summary>已按传输流读取 PAT、PMT、SDT 等表。</summary>
    public bool IsTransportStream { get; init; }

    public long? FileSize { get; init; }
    public int? TransportStreamId { get; init; }
    public IReadOnlyList<string> NetworkNames { get; init; } = [];

    /// <summary>时长，单位为微秒。</summary>
    public long? Duration { get; init; }

    public long? OverallBitRate { get; init; }

    /// <summary>第一条未加扰轨道的平均帧率。</summary>
    public double? FrameRate { get; init; }

    /// <summary>传输流中至少一条节目轨道含有加扰数据；各轨道的状态由 <see cref="MediaInfoStream.Encrypted"/> 表示。</summary>
    public bool Encrypted { get; init; }
}

/// <summary>光盘标题。<see cref="Angle"/> 是界面上显示的视角编号。</summary>
public sealed record MediaInfoDisc(DiscKind Kind, bool IsFolder, long? ImageSize, int TitleNumber, int Angle,
    int? AngleCount, double Duration, int ChapterCount, int? PlayItemCount, IReadOnlyList<DiscChapter> Chapters);

/// <summary>一条轨道。视频、音频各自的字段只在对应类型上填充。</summary>
public sealed record MediaInfoStream
{
    /// <summary>FFmpeg 的流索引；仅有节目表信息时按 PID 列出，没有索引。</summary>
    public int? Index { get; init; }

    /// <summary>轨道 ID：传输流是 PID，其他容器是轨道号。</summary>
    public required int Id { get; init; }

    /// <summary>传输流里的 PID。</summary>
    public int? Pid { get; init; }

    public required AVMediaType Type { get; init; }

    /// <summary>所属节目的节目号。</summary>
    public IReadOnlyList<int> Programs { get; init; } = [];

    /// <summary>格式名；加密传输流按 PMT 里的流类型给出，可能有多个。</summary>
    public IReadOnlyList<string> Formats { get; init; } = [];

    /// <summary>FFmpeg 的编码名；FFmpeg 不认识的编码为空。</summary>
    public string? Codec { get; init; }

    public string? FormatInfo { get; init; }
    public string? CommercialName { get; init; }
    public IReadOnlyList<string> Profiles { get; init; } = [];
    public string? HdrFormat { get; init; }
    public string? CodecId { get; init; }

    /// <summary>PMT 里登记的流类型。</summary>
    public IReadOnlyList<int> StreamTypes { get; init; } = [];

    /// <summary>时长，单位为秒。</summary>
    public double? Duration { get; init; }

    public long? BitRate { get; init; }

    public int? Width { get; init; }
    public int? Height { get; init; }
    public MediaInfoRatio? DisplayAspectRatio { get; init; }
    public double? FrameRate { get; init; }

    /// <summary>像素格式的色彩模型：YUV、RGB 或 Gray。</summary>
    public string? ColorSpace { get; init; }

    /// <summary>色度抽样，例如 4:2:0。</summary>
    public string? ChromaSubsampling { get; init; }

    public int? BitDepth { get; init; }
    public ScanDescription Scan { get; init; }
    public AVColorRange? ColorRange { get; init; }
    public AVColorPrimaries? ColorPrimaries { get; init; }
    public AVColorTransferCharacteristic? TransferCharacteristics { get; init; }
    public AVColorSpace? MatrixCoefficients { get; init; }
    public double? BitsPerPixelFrame { get; init; }

    /// <summary>按码率与时长估算的字节数；不知道文件大小时为空。</summary>
    public long? StreamSize { get; init; }

    public int? Channels { get; init; }
    public string? ChannelLayout { get; init; }

    /// <summary>菁彩声（AV3A）的对象数。</summary>
    public int? Objects { get; init; }

    public int? SampleRate { get; init; }
    public string? CompressionMode { get; init; }

    /// <summary>相对第一条视频的起始延迟，单位为毫秒。</summary>
    public long? DelayRelativeToVideo { get; init; }

    /// <summary>容器元数据里的语言。</summary>
    public string? Language { get; init; }

    /// <summary>PMT 里的 ISO 639 语言代码。</summary>
    public IReadOnlyList<string> Languages { get; init; } = [];

    /// <summary>PMT 前后登记的语言不止一种。</summary>
    public bool LanguagesChanged { get; init; }

    /// <summary>轨道标题：容器的标题或 MP4 轨道名，MP4 还可取自非默认的处理器名称。</summary>
    public string? Title { get; init; }

    /// <summary>AC-3 的服务类型。</summary>
    public string? ServiceKind { get; init; }

    /// <summary>容器里的其他元数据（语言、标题等已单列的除外）。</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Metadata { get; init; } = [];

    public bool Encrypted { get; init; }
}

public readonly record struct MediaInfoRatio(int Numerator, int Denominator);

/// <summary>一个节目。</summary>
public sealed record MediaInfoProgram
{
    public required int Number { get; init; }
    public int? PmtPid { get; init; }

    /// <summary>时长，单位为微秒。</summary>
    public long? Duration { get; init; }

    public IReadOnlyList<string> ServiceNames { get; init; } = [];
    public IReadOnlyList<string> ServiceProviders { get; init; } = [];
    public IReadOnlyList<int> ServiceTypes { get; init; } = [];

    /// <summary>节目包含的 FFmpeg 流索引。</summary>
    public IReadOnlyList<int> StreamIndices { get; init; } = [];
}
