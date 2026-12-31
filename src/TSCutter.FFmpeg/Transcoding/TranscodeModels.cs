using System;
using FFmpeg.AutoGen.Abstractions;

namespace TSCutter.FFmpeg.Transcoding;

/// <summary>混流时一条轨道的转码设置；轨道没有设置时照常复制。</summary>
public abstract record TrackTranscodeSettings;

public enum TranscodeVideoCodec { H264, Hevc, Av1 }

/// <summary>画质档位，从最高画质到最小体积。</summary>
public enum TranscodeQuality { Highest, Higher, Balanced, Smaller, Smallest }

public enum TranscodeSpeed { Slow, Balanced, Fast }

/// <summary>执行视频编码的设备。</summary>
public enum TranscodeVideoEncoder
{
    /// <summary>
    /// 显卡能编码时用显卡，NVIDIA 优先于 Intel，不能用或编码中途失败时改用软件编码。来源的杜比视界能保留时直接用软件编码，因为显卡编码只能去掉它。
    /// </summary>
    Automatic,
    Software,
    /// <summary>NVIDIA 显卡；不能用或编码中途失败时报错，不改用其他编码器。</summary>
    Nvidia,
    /// <summary>Intel 显卡，只支持 H.264 与 HEVC；不能用或编码中途失败时报错，不改用其他编码器。</summary>
    Intel
}

/// <summary>
/// 视频转码设置。画质取值的优先顺序：<see cref="BitrateKbps"/>（平均码率）、<see cref="ConstantQuality"/>（软件编码器的 CRF 值，NVIDIA 显卡的 CQ 值，Intel 显卡的 ICQ 值，取整数）、
/// <see cref="Quality"/>。<see cref="MaximumHeight"/> 只缩小不放大，保持画面比例，竖屏画面按短边计算；为空时与来源相同。
/// <see cref="Deinterlace"/> 只处理隔行画面，每场输出一帧。
/// </summary>
public sealed record VideoTranscodeSettings(TranscodeVideoCodec Codec) : TrackTranscodeSettings
{
    public TranscodeVideoEncoder Encoder { get; init; } = TranscodeVideoEncoder.Software;
    public TranscodeQuality Quality { get; init; } = TranscodeQuality.Balanced;
    public double? ConstantQuality { get; init; }
    public int? BitrateKbps { get; init; }
    public TranscodeSpeed Speed { get; init; } = TranscodeSpeed.Balanced;
    public int? MaximumHeight { get; init; }
    public bool Deinterlace { get; init; } = true;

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
