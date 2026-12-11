using System;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

/// <summary>解码后的音频画面中采样绝对值的最大值（满刻度为 1），各声道取最大；支持 FFmpeg 的各种整数与浮点采样格式。</summary>
internal static unsafe class AudioSamplePeak
{
    /// <summary>整个画面的峰值。</summary>
    public static double Of(Frame decoded)
    {
        AVFrame* frame = decoded;
        return Of(decoded, 0, frame->nb_samples);
    }

    /// <summary>从第 <paramref name="first"/> 个采样起 <paramref name="count"/> 个采样（每个采样含全部声道）的峰值；超出画面的部分忽略。</summary>
    public static double Of(Frame decoded, int first, int count)
    {
        AVFrame* frame = decoded;
        var channels = frame->ch_layout.nb_channels;
        first = Math.Max(0, first);
        count = Math.Min(count, frame->nb_samples - first);
        if (channels <= 0 || count <= 0)
            return 0;
        var format = (AVSampleFormat)frame->format;
        var planar = FF.av_sample_fmt_is_planar(format) != 0;
        var planes = planar ? channels : 1;
        var offset = planar ? first : first * channels;
        var values = planar ? count : count * channels;
        var size = format switch
        {
            AVSampleFormat.AV_SAMPLE_FMT_U8 or AVSampleFormat.AV_SAMPLE_FMT_U8P => 1,
            AVSampleFormat.AV_SAMPLE_FMT_S16 or AVSampleFormat.AV_SAMPLE_FMT_S16P => 2,
            AVSampleFormat.AV_SAMPLE_FMT_DBL or AVSampleFormat.AV_SAMPLE_FMT_DBLP or
                AVSampleFormat.AV_SAMPLE_FMT_S64 or AVSampleFormat.AV_SAMPLE_FMT_S64P => 8,
            _ => 4
        };
        double peak = 0;
        for (var plane = 0; plane < planes; plane++)
        {
            var data = frame->extended_data[plane];
            if (data == null)
                continue;
            data += (long)offset * size;
            peak = Math.Max(peak, format switch
            {
                AVSampleFormat.AV_SAMPLE_FMT_U8 or AVSampleFormat.AV_SAMPLE_FMT_U8P => U8(data, values),
                AVSampleFormat.AV_SAMPLE_FMT_S16 or AVSampleFormat.AV_SAMPLE_FMT_S16P => S16((short*)data, values),
                AVSampleFormat.AV_SAMPLE_FMT_S32 or AVSampleFormat.AV_SAMPLE_FMT_S32P => S32((int*)data, values),
                AVSampleFormat.AV_SAMPLE_FMT_FLT or AVSampleFormat.AV_SAMPLE_FMT_FLTP => Float((float*)data, values),
                AVSampleFormat.AV_SAMPLE_FMT_DBL or AVSampleFormat.AV_SAMPLE_FMT_DBLP => Double((double*)data, values),
                AVSampleFormat.AV_SAMPLE_FMT_S64 or AVSampleFormat.AV_SAMPLE_FMT_S64P => S64((long*)data, values),
                _ => 0
            });
        }
        return Math.Min(peak, 1);
    }

    private static double U8(byte* data, int count)
    {
        var peak = 0;
        for (var i = 0; i < count; i++)
            peak = Math.Max(peak, Math.Abs(data[i] - 128));
        return peak / 128.0;
    }

    private static double S16(short* data, int count)
    {
        var peak = 0;
        for (var i = 0; i < count; i++)
            peak = Math.Max(peak, Math.Abs((int)data[i]));
        return peak / 32768.0;
    }

    private static double S32(int* data, int count)
    {
        long peak = 0;
        for (var i = 0; i < count; i++)
            peak = Math.Max(peak, Math.Abs((long)data[i]));
        return peak / 2147483648.0;
    }

    private static double S64(long* data, int count)
    {
        double peak = 0;
        for (var i = 0; i < count; i++)
            peak = Math.Max(peak, Math.Abs((double)data[i]));
        return peak / 9223372036854775808.0;
    }

    /// <summary>浮点采样中 NaN、无穷大等非有限值是损坏的数据，跳过不计，不影响同一段中其他采样的峰值。</summary>
    public static double Float(float* data, int count)
    {
        float peak = 0;
        for (var i = 0; i < count; i++)
            if (float.IsFinite(data[i]))
                peak = Math.Max(peak, Math.Abs(data[i]));
        return peak;
    }

    private static double Double(double* data, int count)
    {
        double peak = 0;
        for (var i = 0; i < count; i++)
            if (double.IsFinite(data[i]))
                peak = Math.Max(peak, Math.Abs(data[i]));
        return peak;
    }
}
