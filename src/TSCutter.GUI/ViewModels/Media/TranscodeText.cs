using System;
using System.Collections.Generic;
using System.Globalization;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Transcoding;
using TSCutter.GUI.Models.Media;
using TSCutter.GUI.Utils;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.ViewModels.Media;

/// <summary>转码设置和结果在界面中的名称（使用当前界面语言）。</summary>
internal static class TranscodeText
{
    private static LocalizationManager Strings => LocalizationManager.Instance;

    public static string Codec(TranscodeVideoCodec codec) => codec switch
    {
        TranscodeVideoCodec.H264 => "H.264",
        TranscodeVideoCodec.Hevc => "HEVC",
        _ => "AV1"
    };

    public static string Codec(MediaMuxStream stream) => stream.CodecId switch
    {
        AVCodecID.AV_CODEC_ID_H264 => "H.264",
        AVCodecID.AV_CODEC_ID_MPEG2VIDEO => "MPEG-2",
        AVCodecID.AV_CODEC_ID_CAVS => "AVS",
        _ => stream.Codec.ToUpperInvariant()
    };

    public static string Quality(TranscodeQuality quality) => quality switch
    {
        TranscodeQuality.Highest => Strings.String_Transcoder_Quality_Highest,
        TranscodeQuality.Higher => Strings.String_Transcoder_Quality_Higher,
        TranscodeQuality.Balanced => Strings.String_Transcoder_Quality_Balanced,
        TranscodeQuality.Smaller => Strings.String_Transcoder_Quality_Smaller,
        _ => Strings.String_Transcoder_Quality_Smallest
    };

    public static string Speed(TranscodeSpeed speed) => speed switch
    {
        TranscodeSpeed.Slowest => Strings.String_Transcoder_Speed_Slowest,
        TranscodeSpeed.Fastest => Strings.String_Transcoder_Speed_Fastest,
        TranscodeSpeed.Slow => Strings.String_Transcoder_Speed_Slow,
        TranscodeSpeed.Fast => Strings.String_Transcoder_Speed_Fast,
        _ => Strings.String_Transcoder_Speed_Balanced
    };

    public static string BitDepth(TranscodeBitDepth depth) => depth switch
    {
        TranscodeBitDepth.Eight => string.Format(Strings.String_Transcoder_BitDepth_Value, 8),
        TranscodeBitDepth.Ten => string.Format(Strings.String_Transcoder_BitDepth_Value, 10),
        _ => Strings.String_Transcoder_BitDepth_Automatic
    };

    public static string Tune(TranscodeTune tune) => tune switch
    {
        TranscodeTune.Film => Strings.String_Transcoder_Tune_Film,
        TranscodeTune.Animation => Strings.String_Transcoder_Tune_Animation,
        TranscodeTune.Grain => Strings.String_Transcoder_Tune_Grain,
        _ => Strings.String_Transcoder_Tune_None
    };

    public static string Layout(AudioOutputLayout layout) => layout switch
    {
        AudioOutputLayout.Stereo => Strings.String_AudioOutput_Layout_Stereo,
        AudioOutputLayout.Mono => Strings.String_AudioOutput_Layout_Mono,
        _ => Strings.String_Transcoder_Resolution_Source
    };

    public static string FrameRate(double rate) => rate.ToString("0.###", CultureInfo.InvariantCulture) + " fps";

    public static string Bitrate(int kbps) => $"{kbps} kb/s";

    /// <summary>音轨转成的编码、码率与声道。</summary>
    public static string Audio(AudioTranscodeSettings audio, int sourceChannels)
    {
        var text = AudioOutputCodecInfo.Name(audio.Codec);
        if (!AudioOutputCodecInfo.IsLossless(audio.Codec))
            text += " · " + Bitrate(audio.BitrateKbps ?? AudioOutputCodecInfo.DefaultBitrate(audio.Codec,
                AudioOutputCodecInfo.OutputChannels(audio.Codec, audio.Layout, sourceChannels)));
        return audio.Layout == AudioOutputLayout.Original ? text : text + " · " + Layout(audio.Layout);
    }

    /// <summary>编码器按显卡名称显示；没有用真实显卡核对过的注明实验性。</summary>
    public static string Encoder(TranscodeVideoEncoder encoder, TranscodeVideoCodec codec)
    {
        var name = encoder switch
        {
            TranscodeVideoEncoder.Automatic => Strings.String_Transcoder_Encoder_Automatic,
            TranscodeVideoEncoder.Nvidia => Strings.String_Transcoder_Encoder_Nvidia,
            TranscodeVideoEncoder.Intel => Strings.String_Transcoder_Encoder_Intel,
            TranscodeVideoEncoder.Amd => Strings.String_Transcoder_Encoder_Amd,
            TranscodeVideoEncoder.Apple => Strings.String_Transcoder_Encoder_Apple,
            _ => Strings.String_Transcoder_Encoder_Software
        };
        return HardwareEncoderSupport.IsExperimentalEncoder(encoder, codec)
            ? string.Format(Strings.String_Transcoder_Encoder_Experimental, name) : name;
    }

    /// <summary>任务列表中的输出规格。</summary>
    public static string Summary(TranscodeTaskSettings settings)
    {
        var parts = new List<string> { settings.Container.ToUpperInvariant(), Codec(settings.VideoCodec) };
        if (settings.MaximumHeight is { } height)
            parts.Add($"{height}p");
        if (settings.FrameRate is { } rate)
            parts.Add(FrameRate(rate));
        if (settings.BitDepth != TranscodeBitDepth.Automatic)
            parts.Add(BitDepth(settings.BitDepth));
        parts.Add(settings.BitrateKbps is { } bitrate ? CommonUtil.FormatBitrate(bitrate * 1000d)
            : settings.ConstantQuality is { } quality ? string.Format(Strings.String_Transcoder_Summary_Value, quality)
            : string.Format(Strings.String_Transcoder_Summary_Quality, Quality(settings.Quality)));
        if (settings.TwoPass)
            parts.Add("2-pass");
        if (settings.AudioCodec is { } audio)
            parts.Add(AudioOutputCodecInfo.Name(audio));
        return string.Join(" · ", parts);
    }

    public static string Problem(TranscodeProblem problem, TranscodeTaskSettings settings) => problem switch
    {
        TranscodeProblem.HdrWithH264 => Strings.String_Transcoder_Problem_HdrWithH264,
        TranscodeProblem.DolbyVisionNeedsHevc => Strings.String_Transcoder_Problem_DolbyVision,
        TranscodeProblem.EncoderUnavailable => string.Format(Strings.String_Transcoder_Problem_EncoderUnavailable,
            Encoder(settings.Encoder, settings.VideoCodec), Codec(settings.VideoCodec)),
        TranscodeProblem.InterlacedNeedsSoftware => Strings.String_Transcoder_Problem_Interlaced,
        _ => ""
    };

    /// <summary>片段的起止；由几段组成时写明段数与合计时长。</summary>
    public static string Ranges(TranscodeClip clip) => clip.Ranges is [var range]
        ? $"{CommonUtil.FormatSeconds(range.Start.Time)} – {(range.End is { } end ? CommonUtil.FormatSeconds(end.Time) : Strings.String_Transcoder_Clip_End)}"
        : string.Format(Strings.String_Transcoder_Clip_Ranges, clip.Ranges.Count, Duration(TimeSpan.FromSeconds(clip.Seconds)));

    public static string Duration(TimeSpan value) => $"{(int)value.TotalHours}:{value.Minutes:D2}:{value.Seconds:D2}";
}
