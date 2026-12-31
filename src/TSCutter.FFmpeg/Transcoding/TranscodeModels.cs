using System;
using FFmpeg.AutoGen.Abstractions;

namespace TSCutter.FFmpeg.Transcoding;

/// <summary>混流时一条轨道的转码设置；轨道没有设置时照常复制。</summary>
public abstract record TrackTranscodeSettings;

public enum TranscodeVideoCodec { H264, Hevc, Av1 }

/// <summary>画质档位，从最高画质到最小体积。</summary>
public enum TranscodeQuality { Highest, Higher, Balanced, Smaller, Smallest }

public enum TranscodeSpeed { Slowest, Slow, Balanced, Fast, Fastest }

public enum TranscodeBitDepth
{
    /// <summary>与来源相同；H.264 输出 8 位。</summary>
    Automatic,
    Eight,
    /// <summary>10 位的 H.264 只能用软件编码。</summary>
    Ten
}

/// <summary>按画面内容调整软件编码器的内部参数，只用于 H.264 与 HEVC；<see cref="Film"/> 只用于 H.264。</summary>
public enum TranscodeTune { None, Film, Animation, Grain }

/// <summary>执行视频编码的设备。</summary>
public enum TranscodeVideoEncoder
{
    /// <summary>
    /// 显卡能编码时用显卡，按 NVIDIA、Intel、Apple 芯片的顺序，不能用或编码中途失败时改用软件编码。
    /// 来源是带有杜比视界的 AV1 时直接用软件编码，显卡编码只能保留 HEVC 来源的杜比视界。
    /// 实验性的显卡编码（见 <see cref="HardwareEncoderSupport.IsExperimental"/>）不参与自动选择。
    /// </summary>
    Automatic,
    Software,
    /// <summary>NVIDIA 显卡；不能用或编码中途失败时报错，不改用其他编码器。</summary>
    Nvidia,
    /// <summary>Intel 显卡；不能用或编码中途失败时报错，不改用其他编码器。</summary>
    Intel,
    /// <summary>AMD 显卡；不能用或编码中途失败时报错，不改用其他编码器。</summary>
    Amd,
    /// <summary>Apple 芯片，只有 H.264 与 HEVC；不能用或编码中途失败时报错，不改用其他编码器。</summary>
    Apple
}

/// <summary>
/// 视频转码设置。画质取值的优先顺序：<see cref="BitrateKbps"/>（平均码率）、<see cref="ConstantQuality"/>（软件编码器的 CRF 值，NVIDIA 显卡的 CQ 值，Intel 显卡的 ICQ 值，AMD 显卡的 QP 值，
/// Apple 芯片的画质数值，只有它越大画质越高；软件编码与 NVIDIA 以外取整数）、
/// <see cref="Quality"/>。<see cref="MaximumHeight"/> 只缩小不放大，保持画面比例，竖屏画面按短边计算；为空时与来源相同。
/// <see cref="Deinterlace"/> 只处理隔行画面，每场输出一帧。HDR 画面固定输出 10 位，不受 <see cref="BitDepth"/> 影响。
/// 有的编码器不支持其中一些设置，见 <see cref="IsSupportedBy"/>。
/// </summary>
public sealed record VideoTranscodeSettings(TranscodeVideoCodec Codec) : TrackTranscodeSettings
{
    public TranscodeVideoEncoder Encoder { get; init; } = TranscodeVideoEncoder.Software;
    public TranscodeQuality Quality { get; init; } = TranscodeQuality.Balanced;
    public double? ConstantQuality { get; init; }
    public int? BitrateKbps { get; init; }
    /// <summary>码率上限，按一秒的缓冲计算；可以和画质或平均码率一起使用。</summary>
    public int? MaximumBitrateKbps { get; init; }
    /// <summary>
    /// 编码两遍，只用于平均码率。软件编码先分析整个视频再编码，按各处画面的复杂程度分配码率；NVIDIA 显卡没有整个视频的分析，改为每帧编码两遍。
    /// </summary>
    public bool TwoPass { get; init; }
    public TranscodeSpeed Speed { get; init; } = TranscodeSpeed.Balanced;
    public int? MaximumHeight { get; init; }
    public bool Deinterlace { get; init; } = true;
    public TranscodeBitDepth BitDepth { get; init; }
    public TranscodeTune Tune { get; init; }
    /// <summary>关键帧的最大间隔。</summary>
    public int KeyFrameSeconds { get; init; } = 4;
    /// <summary>输出帧率，与标准帧率几乎相同时取标准值；为空时与来源相同，去隔行后为两倍。时长不变，重复或丢弃画面。</summary>
    public double? FrameRate { get; init; }

    /// <summary>NVIDIA 显卡按画质编码时，最大码率低于这个值不起作用。</summary>
    public const int LowestNvidiaMaximumKbps = 2000;

    internal bool UsesTwoPass => TwoPass && BitrateKbps is not null;

    /// <summary>编码器支持这些设置；没有检查本机是否有这种显卡。</summary>
    public bool IsSupportedBy(TranscodeVideoEncoder encoder) => encoder switch
    {
        TranscodeVideoEncoder.Automatic or TranscodeVideoEncoder.Software => Codec != TranscodeVideoCodec.Av1
            ? Tune != TranscodeTune.Film || Codec == TranscodeVideoCodec.H264
            // SVT-AV1 没有内容优化，码率上限也只是大致的目标，实际会超出很多，不提供。
            : Tune == TranscodeTune.None && MaximumBitrateKbps is null,
        TranscodeVideoEncoder.Apple when Codec == TranscodeVideoCodec.Av1 => false,
        _ => Tune == TranscodeTune.None && (Codec != TranscodeVideoCodec.H264 || BitDepth != TranscodeBitDepth.Ten) &&
             // Intel、AMD 显卡和 Apple 芯片没有两遍编码，按画质编码时也不能限制码率。
             (encoder == TranscodeVideoEncoder.Nvidia
                 ? BitrateKbps is not null || MaximumBitrateKbps is null or >= LowestNvidiaMaximumKbps
                 : !UsesTwoPass && (BitrateKbps is not null || MaximumBitrateKbps is null))
    };

    public AVCodecID CodecId => Codec switch
    {
        TranscodeVideoCodec.H264 => AVCodecID.AV_CODEC_ID_H264,
        TranscodeVideoCodec.Hevc => AVCodecID.AV_CODEC_ID_HEVC,
        _ => AVCodecID.AV_CODEC_ID_AV1
    };
}

/// <summary>音频转码设置；<see cref="BitrateKbps"/> 为空时按编码与声道数取默认码率，无损编码忽略。</summary>
public sealed record AudioTranscodeSettings(AudioOutputCodec Codec) : TrackTranscodeSettings
{
    public int? BitrateKbps { get; init; }
    public AudioOutputLayout Layout { get; init; } = AudioOutputLayout.Original;

    public AVCodecID CodecId => Codec switch
    {
        AudioOutputCodec.Ac3 => AVCodecID.AV_CODEC_ID_AC3,
        AudioOutputCodec.Eac3 => AVCodecID.AV_CODEC_ID_EAC3,
        AudioOutputCodec.Flac => AVCodecID.AV_CODEC_ID_FLAC,
        AudioOutputCodec.Aac => AVCodecID.AV_CODEC_ID_AAC,
        _ => AVCodecID.AV_CODEC_ID_NONE
    };
}

public enum TranscodeError
{
    /// <summary>运行库没有该编码的软件解码器。</summary>
    DecoderUnavailable,
    /// <summary>编码器不存在，或不接受这些设置。</summary>
    EncoderUnavailable,
    /// <summary>来源没有能解码的画面。</summary>
    NoPicture,
    /// <summary>来源中找不到片段起点的画面。</summary>
    RangeNotFound,
    /// <summary>HDR 画面不能输出为 H.264。</summary>
    HdrRequiresTenBit,
    /// <summary>杜比视界的基础层没有兼容格式，去掉元数据后颜色错误；其中 Profile 5 可以输出为 HEVC。</summary>
    DolbyVisionBaseLayerIncompatible,
    /// <summary>编码过程中出错。</summary>
    EncodeFailed,
    /// <summary>显卡编码器不能用、不接受这些设置，或编码中途出错；可以改用软件编码重试。</summary>
    HardwareEncoderFailed
}

public sealed class TranscodeException(TranscodeError code, string detail = "") : Exception(detail)
{
    public TranscodeError Code { get; } = code;
}
