using System;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.GUI.FFmpeg.NativeMethods;

namespace TSCutter.GUI.Utils.Media;

internal static unsafe class MuxTimestampCorrection
{
    /// <summary>
    /// 复制包经复用器写出时，按 ffmpeg 命令行的规则校正非法 PTS/DTS 与倒退的 DTS。
    /// 只供连续复制区使用；片段及重编码交界仍由调用方严格检查。
    /// </summary>
    public static bool Correct(AVPacket* packet, long previousDts, bool strict)
    {
        if (packet->dts == FF.AV_NOPTS_VALUE || strict && previousDts == long.MaxValue)
            return false;
        var pts = packet->pts;
        var dts = packet->dts;
        if (pts != FF.AV_NOPTS_VALUE && dts > pts)
        {
            // 与 ffmpeg mux_fixup_ts 一致，取 PTS、DTS、上一 DTS + 1 的中值；避免加减法溢出。
            var next = previousDts == FF.AV_NOPTS_VALUE ? pts : previousDts == long.MaxValue ? previousDts : previousDts + 1;
            packet->pts = packet->dts = Math.Max(Math.Min(pts, dts), Math.Min(Math.Max(pts, dts), next));
        }
        if (previousDts != FF.AV_NOPTS_VALUE)
        {
            var minimum = previousDts + (strict ? 1 : 0);
            if (packet->dts < minimum)
            {
                if (packet->pts != FF.AV_NOPTS_VALUE && packet->pts >= packet->dts)
                    packet->pts = Math.Max(packet->pts, minimum);
                packet->dts = minimum;
            }
        }
        return packet->pts != pts || packet->dts != dts;
    }

    public static void CorrectAndWarn(AVPacket* packet, long previousDts, bool strict, int index, ref bool warned)
    {
        var pts = packet->pts;
        var dts = packet->dts;
        if (!Correct(packet, previousDts, strict) || warned)
            return;
        Console.Error.WriteLine($"Copied stream #{index} has invalid timestamps: PTS/DTS {pts}/{dts}; " +
            $"corrected to {packet->pts}/{packet->dts}. Further timestamp corrections for this track will not be logged.");
        warned = true;
    }
}
