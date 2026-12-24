using System;
using System.Collections.Generic;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// 只解关键帧时补齐 H.264 场编码画面：TS 中一帧的两个场是两个包，第二场通常不带关键帧标记。只送第一场时，
/// 硬解输出的画面隔行发黑，解码器刚打开时还会丢掉前面的关键帧。关键包是第一场时向后读到下一个视频包，
/// 确认是它的互补场后接成一个包；帧画面（逐行、MBAFF）不向后读。
/// </summary>
internal sealed unsafe class H264FieldPairReader : IDisposable
{
    private readonly H264Splice.ParameterSets sets = new();
    private readonly List<H264Splice.Mmco> scratch = [];
    private readonly Packet next = new();
    private readonly Packet joined = new();

    private H264FieldPairReader(ReadOnlySpan<byte> extradata)
    {
        var nals = new List<byte[]>();
        VideoBitstream.ReadParameterSets(extradata, hevc: false, nals);
        sets.AddAll(nals);
    }

    /// <summary>只处理 TS：其他封装的一个包就是一整帧，两个场都在其中。其他编码和封装返回 null。</summary>
    public static H264FieldPairReader? Create(FormatContext input, AVCodecParameters* codec) =>
        codec->codec_id != AVCodecID.AV_CODEC_ID_H264 || input.InputFormat?.Name != "mpegts"
            ? null : new H264FieldPairReader(new ReadOnlySpan<byte>(codec->extradata, codec->extradata_size));

    /// <summary>
    /// <paramref name="key"/> 是第一场时返回两个场接成的包，时间戳、位置与标记取自第一场，下次调用前有效；
    /// 不是场画面，或后面没有它的第二场时返回 null。
    /// </summary>
    public Packet? Join(Packet key, FormatContext input)
    {
        AVPacket* first = key;
        if (Read(first) is not { Field: true } picture)
            return null;
        AVPacket* second = next;
        try
        {
            do
            {
                next.Unref();
                // 读取出错或中断时按没有第二场处理，由调用方继续读取时报告。
                if (input.ReadPacket(next) < 0)
                    return null;
            }
            while (second->stream_index != first->stream_index);
            H264Splice.PictureInfo? firstField = picture;
            if (Read(second) is not { } following || !H264Splice.IsSecondField(following, ref firstField))
            {
                // 可能已是下一个关键帧，退回去由调用方照常读取。
                input.ReturnPacket(next);
                return null;
            }
            joined.Unref();
            AVPacket* output = joined;
            FFmpegException.Check(FF.av_new_packet(output, checked(first->size + second->size)));
            FFmpegException.Check(FF.av_packet_copy_props(output, first));
            new ReadOnlySpan<byte>(first->data, first->size).CopyTo(new Span<byte>(output->data, first->size));
            new ReadOnlySpan<byte>(second->data, second->size).CopyTo(new Span<byte>(output->data + first->size, second->size));
            return joined;
        }
        finally { next.Unref(); }
    }

    private H264Splice.PictureInfo? Read(AVPacket* packet) => packet->data == null || packet->size <= 0 ? null
        : H264Splice.ReadPicture(new ReadOnlySpan<byte>(packet->data, packet->size), 0, sets, scratch);

    public void Dispose()
    {
        next.Dispose();
        joined.Dispose();
    }
}
