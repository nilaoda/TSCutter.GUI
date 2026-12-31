using System;
using System.IO;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// 编码杜比视界 Profile 5 时，编码器总是在 SPS 中写入 IPT-C2 矩阵，而来源可能没有声明。两种声明混在同一轨道中时
/// 颜色描述会中途改变，而且不少工具不支持对该矩阵缩放。这里把 SPS 中的颜色描述改回要求编码器使用的值，画面数据不变。
/// </summary>
internal sealed unsafe class EncodedColorDescription
{
    private readonly byte primaries;
    private readonly byte transfer;
    private readonly byte matrix;

    private EncodedColorDescription(AVCodecContext* context) => (primaries, transfer, matrix) =
        ((byte)context->color_primaries, (byte)context->color_trc, (byte)context->colorspace);

    /// <summary>
    /// 改写已打开的 Profile 5 编码器的全局头，返回用于改写各个包的对象；来源声明了矩阵时保留编码器写入的值，返回空。
    /// </summary>
    public static EncodedColorDescription? Create(AVCodecContext* context)
    {
        if (context->colorspace != AVColorSpace.AVCOL_SPC_UNSPECIFIED)
            return null;
        var description = new EncodedColorDescription(context);
        description.Restore(new Span<byte>(context->extradata, context->extradata_size));
        return description;
    }

    /// <summary>改写关键帧中重复的参数集，包的大小不变。</summary>
    public void Restore(AVPacket* packet)
    {
        if ((packet->flags & ffmpeg.AV_PKT_FLAG_KEY) == 0)
            return;
        FFmpegException.Check(FF.av_packet_make_writable(packet));
        Restore(new Span<byte>(packet->data, packet->size));
    }

    private void Restore(Span<byte> annexB)
    {
        foreach (var range in VideoBitstream.EnumerateNals(annexB, 0))
        {
            var nal = annexB[range];
            if (VideoBitstream.NalType(nal, true) != 33)
                continue;
            try
            {
                HevcParameterSetRenumbering.RewriteSpsColorDescription(nal, primaries, transfer, matrix).CopyTo(nal);
            }
            catch (InvalidDataException)
            {
                // SPS 没有颜色描述，已经等同于未声明。
            }
        }
    }
}
