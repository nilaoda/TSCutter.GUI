using System;
using System.IO;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// 推算 MKV 中 H.264 画面的解码时间。MKV 只存显示时间，解复用器按重排序深度推算解码时间，有两种情况推不对：
/// <list type="bullet">
/// <item>场编码画面的两个场各占一个包。深度以帧计，解复用器却把每个包当作一帧，有 B 帧时解码时间会超过后面画面的显示时间。</item>
/// <item>码流没有声明深度。解复用器在探测时才逐步得到，文件开头会给出重复的解码时间。</item>
/// </list>
/// 这里按帧推算：第一场或整帧取最近“深度 + 1”帧中最早的显示时间，第二场随之晚一个场，与其他封装中记录的一致。
/// 定位后开头几帧无从推算，与解复用器一样不给出。解复用器的结果正常递增时沿用它。
/// </summary>
internal sealed unsafe class MatroskaH264DecodeTimes
{
    private readonly H264Splice.FieldPairDetector pairs;
    private readonly int lengthSize;
    private readonly long[] latest;
    private long firstPts, firstDts, lastDts;
    // 单独的场占一个包时为 true，两场同在一个包或只有帧画面时为 false；可能有场画面但还没有读到时未知。
    private bool? separateFields;

    private MatroskaH264DecodeTimes(AVCodecParameters* codec)
    {
        var extradata = new ReadOnlySpan<byte>(codec->extradata, codec->extradata_size);
        pairs = new H264Splice.FieldPairDetector(extradata);
        separateFields = H264Splice.AllowsFields(extradata, out lengthSize) ? null : false;
        latest = new long[codec->video_delay + 1];
        Reset();
    }

    /// <summary>为 MKV 中有重排序的 H.264 视频流各建一个实例，按流序号存放；没有时返回 null。</summary>
    public static MatroskaH264DecodeTimes?[]? Create(AVFormatContext* context)
    {
        if (context->iformat == null || Marshal.PtrToStringUTF8((IntPtr)context->iformat->name) != "matroska,webm")
            return null;
        MatroskaH264DecodeTimes?[]? streams = null;
        for (var i = 0; i < context->nb_streams; i++)
        {
            var codec = context->streams[i]->codecpar;
            if (codec->codec_id != AVCodecID.AV_CODEC_ID_H264 || codec->video_delay <= 0)
                continue;
            streams ??= new MatroskaH264DecodeTimes?[context->nb_streams];
            streams[i] = new MatroskaH264DecodeTimes(codec);
        }
        return streams;
    }

    /// <summary>定位后重新开始推算；是否为单独的场包不会改变。</summary>
    public void Reset()
    {
        pairs.Reset();
        Array.Fill(latest, FF.AV_NOPTS_VALUE);
        firstDts = lastDts = FF.AV_NOPTS_VALUE;
    }

    public void Observe(AVPacket* packet)
    {
        if (packet->pts == FF.AV_NOPTS_VALUE || packet->data == null)
            return;
        var secondField = false;
        if (separateFields != false)
        {
            var data = new ReadOnlySpan<byte>(packet->data, packet->size);
            secondField = pairs.Read(data);
            if (pairs.AwaitsSecondField)
                separateFields ??= CountPictures(data) == 1;
        }
        var dts = firstDts;
        if (secondField)
        {
            if (dts != FF.AV_NOPTS_VALUE)
                dts += packet->pts - firstPts;
        }
        else
        {
            latest[0] = packet->pts;
            for (var i = 0; i + 1 < latest.Length && latest[i] > latest[i + 1]; i++)
                (latest[i], latest[i + 1]) = (latest[i + 1], latest[i]);
            firstPts = packet->pts;
            firstDts = dts = latest[0];
        }
        // 没有时间戳的值小于任何时间，不会当作倒退。
        if (separateFields == true || packet->dts != FF.AV_NOPTS_VALUE && packet->dts <= lastDts && dts > lastDts)
            packet->dts = dts;
        if (packet->dts != FF.AV_NOPTS_VALUE)
            lastDts = packet->dts;
    }

    /// <summary>包中的画面（场或帧）个数：每个画面的首个切片 first_mb_in_slice 为 0，编码为一个 1。</summary>
    private int CountPictures(ReadOnlySpan<byte> data)
    {
        var count = 0;
        try
        {
            foreach (var range in VideoBitstream.EnumerateNals(data, lengthSize))
                if (data[range] is [var type, >= 0x80, ..] && (type & 0x1F) is 1 or 5)
                    count++;
        }
        catch (InvalidDataException) { }
        return count;
    }
}
