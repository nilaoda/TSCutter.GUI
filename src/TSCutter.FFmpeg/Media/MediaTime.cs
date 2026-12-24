using System;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

/// <summary>FFmpeg 时间戳在不同时基之间的换算。</summary>
internal static class MediaTime
{
    /// <summary>用整数换算并四舍五入，避免长片和分数帧率经过 double 后产生重复时间戳；没有时间戳时原样返回。</summary>
    public static long Rescale(long value, AVRational from, AVRational to)
    {
        if (value == FF.AV_NOPTS_VALUE)
            return value;
        var numerator = (Int128)value * from.num * to.den;
        var denominator = (Int128)from.den * to.num;
        var half = denominator / 2;
        return checked((long)(numerator >= 0 ? (numerator + half) / denominator : -((-numerator + half) / denominator)));
    }

    public static double Seconds(long value, AVRational timeBase) => value * (double)timeBase.num / timeBase.den;
}
