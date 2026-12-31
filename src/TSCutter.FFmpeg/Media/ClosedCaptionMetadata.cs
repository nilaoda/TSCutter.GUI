using System;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// 画面附带的隐藏字幕（CEA-608/708），每三个字节一组。编码器有的不写，有的漏写，由这里写进编码后的包。
/// </summary>
internal static unsafe class ClosedCaptionMetadata
{
    /// <summary>一个画面最多附带的字节数。</summary>
    public const int MaximumBytes = 31 * 3;

    /// <summary>画面附带的字幕数据，没有时为空；画面释放后失效。</summary>
    public static ReadOnlySpan<byte> Read(AVFrame* frame)
    {
        var side = FF.av_frame_get_side_data(frame, AVFrameSideDataType.AV_FRAME_DATA_A53_CC);
        return side == null ? [] : new ReadOnlySpan<byte>(side->data, checked((int)side->size));
    }

    /// <summary>生成写入码流的单元：H.264 与 HEVC 为带起始码的 SEI，AV1 为元数据 OBU。没有字幕时为空，超过上限的部分舍去。</summary>
    public static byte[] Create(ReadOnlySpan<byte> captions, AVCodecID codec)
    {
        var count = Math.Min(captions.Length, MaximumBytes) / 3;
        if (count == 0)
            return [];
        // ATSC A/53 注册的用户数据：国家码、提供者、GA94、类型 3，随后是字幕。
        ReadOnlySpan<byte> message =
        [
            0xb5, 0, 0x31, (byte)'G', (byte)'A', (byte)'9', (byte)'4', 3, (byte)(0x40 | count), 0xff, .. captions[..(count * 3)], 0xff
        ];
        // 元数据 OBU：类型 5，带长度；ITU-T T.35 元数据的类型为 4，末尾是停止位。
        if (codec == AVCodecID.AV_CODEC_ID_AV1)
            return [5 << 3 | 2, (byte)(message.Length + 2), 4, .. message, 0x80];
        // 防竞争字节的规则在 H.264 与 HEVC 中相同。
        ReadOnlySpan<byte> payload = [4, (byte)message.Length, .. message, 0x80];
        Span<byte> escaped = stackalloc byte[payload.Length * 2];
        ReadOnlySpan<byte> header = codec == AVCodecID.AV_CODEC_ID_HEVC ? [0, 0, 1, 0x4e, 1] : [0, 0, 1, 6];
        return [.. header, .. escaped[..H264Splice.Escape(payload, escaped)]];
    }

    /// <summary>把 <see cref="Create"/> 生成的单元插到画面数据之前；包中没有画面时不改动。</summary>
    public static void Insert(AVPacket* packet, ReadOnlySpan<byte> unit, AVCodecID codec)
    {
        if (codec == AVCodecID.AV_CODEC_ID_AV1)
            Av1Bitstream.InsertBeforeShownFrame(packet, unit);
        else
            VideoBitstream.InsertBeforePicture(packet, unit, codec == AVCodecID.AV_CODEC_ID_HEVC);
    }
}
