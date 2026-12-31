using System;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Media;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Transcoding;

/// <summary>修正 VideoToolbox 编码器输出的 Annex B 码流。</summary>
internal static unsafe class VideoToolboxBitstream
{
    private const int HevcDolbyVision = 62;

    /// <summary>H.264 的 SPS 没有定时信息，读取 TS 时无法从码流得知帧率；在全局头中补上编码器的帧率。</summary>
    public static void AddFrameRate(AVCodecContext* context)
    {
        if (AddFrameRate(new ReadOnlySpan<byte>(context->extradata, context->extradata_size), context->framerate) is not { } data)
            return;
        var buffer = (byte*)FF.av_mallocz((ulong)data.Length + ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE);
        if (buffer == null)
            throw new OutOfMemoryException();
        data.CopyTo(new Span<byte>(buffer, data.Length));
        FF.av_free(context->extradata);
        context->extradata = buffer;
        context->extradata_size = data.Length;
    }

    /// <summary>没有全局头时，SPS 重复存放在每个关键帧中，同样补上帧率。</summary>
    public static void AddFrameRate(AVPacket* packet, AVRational rate)
    {
        if ((packet->flags & ffmpeg.AV_PKT_FLAG_KEY) == 0 ||
            AddFrameRate(new ReadOnlySpan<byte>(packet->data, packet->size), rate) is not { } data)
            return;
        VideoBitstream.Insert(packet, packet->size, new byte[data.Length - packet->size]);
        data.CopyTo(new Span<byte>(packet->data, packet->size));
    }

    private static byte[]? AddFrameRate(ReadOnlySpan<byte> data, AVRational rate)
    {
        byte[]? result = null;
        var ranges = VideoBitstream.SplitNals(data, 0);
        // 从后往前替换，前面各个 NAL 的位置不变。
        for (var i = ranges.Count - 1; i >= 0; i--)
        {
            var nal = data[ranges[i]];
            if (VideoBitstream.NalType(nal, false) == 7 && H264Splice.WithFrameRate(nal, rate) is { } sps)
                result = [.. data[..ranges[i].Start], .. sps, .. (result ?? data)[ranges[i].End..]];
        }
        return result;
    }

    /// <summary>
    /// macOS 会给 HDR 画面自动加上杜比视界的逐帧元数据。来源不是杜比视界时成品没有相应的配置记录，
    /// 来源是杜比视界时另外写入来源的元数据，所以都去掉。
    /// </summary>
    public static void RemoveDolbyVision(AVPacket* packet)
    {
        if (!VideoBitstream.Contains(new ReadOnlySpan<byte>(packet->data, packet->size), 0, true, static type => type == HevcDolbyVision))
            return;
        FFmpegException.Check(FF.av_packet_make_writable(packet));
        var data = new Span<byte>(packet->data, packet->size);
        int kept = 0, position = 0;
        foreach (var range in VideoBitstream.SplitNals(data, 0))
        {
            // 起始码随后面的 NAL 一起保留或去掉。
            var unit = data[position..range.End];
            position = range.End.Value;
            if (VideoBitstream.NalType(data[range], true) == HevcDolbyVision)
                continue;
            unit.CopyTo(data[kept..]);
            kept += unit.Length;
        }
        // 包后的填充区须为 0。
        data[kept..].Clear();
        packet->size = kept;
    }
}
