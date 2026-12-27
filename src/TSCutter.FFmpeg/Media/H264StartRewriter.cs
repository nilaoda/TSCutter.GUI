using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// 关键帧剪辑从开放 GOP 的普通 I 帧开始时，丢弃的前导画面可能作参考。只丢弃它们会在 frame_num 中留下空缺，
/// 解码器补出的画面会打乱其后画面的参考顺序。此处把 I 帧改写为 IDR，其后画面的编号、参考列表与标记随之重写，
/// 到源码流自己的 IDR 为止；画面数据没有重新编码。起点须先逐帧验证其后的画面不依赖被丢弃的画面。
/// </summary>
internal sealed unsafe class H264StartRewriter
{
    private readonly H264Splice.CopyRewriter rewriter;
    private readonly int lengthSize;
    private readonly int idrPicId;
    private bool started;

    /// <param name="source">来源轨道的参数，决定包的格式与参数集。</param>
    /// <param name="idrPicId">改写出的 IDR 的编号；相邻的两个 IDR 不能相同。</param>
    public H264StartRewriter(AVCodecParameters* source, int idrPicId)
    {
        var nals = new List<byte[]>();
        lengthSize = VideoBitstream.ReadParameterSets(
            new ReadOnlySpan<byte>(source->extradata, source->extradata_size), hevc: false, nals);
        var sets = new H264Splice.ParameterSets();
        sets.AddAll(nals);
        rewriter = new H264Splice.CopyRewriter(sets);
        this.idrPicId = idrPicId;
    }

    /// <summary>记录一个不写出的前导画面。不支持的结构抛出 <see cref="InvalidDataException"/>。</summary>
    public void SkipLeading(AVPacket* packet) =>
        rewriter.SkipLeading(new ReadOnlySpan<byte>(packet->data, packet->size), lengthSize);

    /// <summary>按写出顺序改写一个包，第一个包是起点的 I 帧。包的格式不变。不支持的结构抛出 <see cref="InvalidDataException"/>。</summary>
    public void Process(AVPacket* packet)
    {
        if (!rewriter.Active)
            return;
        var data = new ReadOnlySpan<byte>(packet->data, packet->size);
        var buffer = ArrayPool<byte>.Shared.Rent(H264Splice.CopyRewriter.OutputBound(data, lengthSize, null));
        try
        {
            var length = rewriter.Rewrite(data, lengthSize, !started, idrPicId, null, buffer);
            started = true;
            Replace(packet, buffer.AsSpan(0, length));
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    /// <summary>以改写后的 Annex B 数据替换包的内容；来源用长度前缀时换回长度前缀。</summary>
    private void Replace(AVPacket* packet, ReadOnlySpan<byte> annexB)
    {
        var size = annexB.Length;
        if (lengthSize > 0)
        {
            size = 0;
            foreach (var range in VideoBitstream.EnumerateNals(annexB, 0))
                size += lengthSize + range.End.Value - range.Start.Value;
        }
        using var replacement = new Packet();
        AVPacket* target = replacement;
        FFmpegException.Check(FF.av_new_packet(target, size));
        FFmpegException.Check(FF.av_packet_copy_props(target, packet));
        var output = new Span<byte>(target->data, target->size);
        if (lengthSize == 0)
            annexB.CopyTo(output);
        else
            foreach (var range in VideoBitstream.EnumerateNals(annexB, 0))
            {
                var nal = annexB[range];
                for (var index = 0; index < lengthSize; index++)
                    output[index] = (byte)(nal.Length >> ((lengthSize - 1 - index) * 8));
                nal.CopyTo(output[lengthSize..]);
                output = output[(lengthSize + nal.Length)..];
            }
        FF.av_packet_unref(packet);
        FF.av_packet_move_ref(packet, target);
    }
}
