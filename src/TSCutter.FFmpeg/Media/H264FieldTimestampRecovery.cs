using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// H.264 场编码的一帧可以把两个场放在同一个 PES 中：PES 头只带第一场的时间戳，解析器拆出的第二场
/// 没有自己的时间戳（位置可能为 -1，也可能沿用该 PES 的位置）。紧跟在带时间戳的第一场之后、能从切片头
/// 确认是它的互补场时，按第一场的时间戳加一个场的时长补上 PTS 和 DTS，与两个场各占一个 PES 时一致；
/// 其他没有时间戳的包保持原样。
/// 场的时长取第一场的包时长，没有时按平均帧率的一半推算。
/// </summary>
internal sealed unsafe class H264FieldTimestampRecovery(long fallbackFieldDuration, ReadOnlySpan<byte> extradata)
{
    private readonly H264Splice.ParameterSets sets = Load(extradata);
    private readonly List<H264Splice.Mmco> scratch = [];
    private H264Splice.PictureInfo? firstField;
    private long firstPts = FF.AV_NOPTS_VALUE;
    private long firstDts = FF.AV_NOPTS_VALUE;
    private long firstPosition = -1;
    private long fieldDuration;

    /// <summary>
    /// 为 TS 中可能含场编码的 H.264 视频流各建一个实例，按流序号存放；其他输入格式、声明为逐行的流
    /// 和其他编码不处理，没有需要处理的流时返回 null。
    /// </summary>
    public static H264FieldTimestampRecovery?[]? Create(AVFormatContext* context)
    {
        if (context->iformat == null || Marshal.PtrToStringUTF8((IntPtr)context->iformat->name) != "mpegts")
            return null;
        H264FieldTimestampRecovery?[]? streams = null;
        for (var i = 0; i < context->nb_streams; i++)
        {
            var stream = context->streams[i];
            var codec = stream->codecpar;
            if (codec->codec_id != AVCodecID.AV_CODEC_ID_H264 || codec->field_order == AVFieldOrder.AV_FIELD_PROGRESSIVE)
                continue;
            var rate = stream->avg_frame_rate.num > 0 && stream->avg_frame_rate.den > 0 ? stream->avg_frame_rate : stream->r_frame_rate;
            var fallback = rate.num > 0 && rate.den > 0 && stream->time_base.num > 0
                ? (long)Math.Round((double)rate.den * stream->time_base.den / (2.0 * rate.num * stream->time_base.num))
                : 0;
            streams ??= new H264FieldTimestampRecovery?[context->nb_streams];
            streams[i] = new H264FieldTimestampRecovery(fallback, new ReadOnlySpan<byte>(codec->extradata, codec->extradata_size));
        }
        return streams;
    }

    private static H264Splice.ParameterSets Load(ReadOnlySpan<byte> extradata)
    {
        var nals = new List<byte[]>();
        VideoBitstream.ReadParameterSets(extradata, hevc: false, nals);
        var sets = new H264Splice.ParameterSets();
        sets.AddAll(nals);
        return sets;
    }

    public void Reset()
    {
        firstField = null;
        firstPts = firstDts = FF.AV_NOPTS_VALUE;
        firstPosition = -1;
        fieldDuration = 0;
    }

    public void Observe(AVPacket* packet)
    {
        // 码流中的参数集随切片头解析一起登记；读不出画面信息的包不能作为场对的任何一场。
        var picture = packet->data == null || packet->size <= 0 ? null
            : H264Splice.ReadPicture(new ReadOnlySpan<byte>(packet->data, packet->size), 0, sets, scratch);
        if (picture is not { } current)
        {
            Reset();
            return;
        }
        var hasFirst = firstPts != FF.AV_NOPTS_VALUE;
        var secondField = H264Splice.IsSecondField(current, ref firstField);
        if (packet->pts != FF.AV_NOPTS_VALUE)
        {
            (firstPts, firstDts) = firstField is null ? (FF.AV_NOPTS_VALUE, FF.AV_NOPTS_VALUE) : (packet->pts, packet->dts);
            firstPosition = firstField is null ? -1 : packet->pos;
            fieldDuration = packet->duration > 0 ? packet->duration : fallbackFieldDuration;
            return;
        }
        // 只补同一 PES 中紧跟第一场的第二场：解析器拆出的后续包可能没有位置（-1），也可能沿用该 PES 的位置。
        if (secondField && hasFirst && (packet->pos < 0 || packet->pos == firstPosition) && fieldDuration > 0)
        {
            packet->pts = firstPts + fieldDuration;
            if (packet->dts == FF.AV_NOPTS_VALUE && firstDts != FF.AV_NOPTS_VALUE)
                packet->dts = firstDts + fieldDuration;
        }
        firstPts = firstDts = FF.AV_NOPTS_VALUE;
        firstPosition = -1;
    }
}
