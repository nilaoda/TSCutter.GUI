using System;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Transcoding;

/// <summary>把画面附带的隐藏字幕（CEA-608/708）写成带起始码的 SEI，用于编码器不能可靠写入时。</summary>
internal static unsafe class ClosedCaptionSei
{
    private const int MaximumTriplets = 31;

    /// <summary>画面没有隐藏字幕时返回空。</summary>
    public static byte[] Create(AVFrame* frame, bool hevc)
    {
        var side = FF.av_frame_get_side_data(frame, AVFrameSideDataType.AV_FRAME_DATA_A53_CC);
        return side == null ? [] : Create(new ReadOnlySpan<byte>(side->data, checked((int)side->size)), hevc);
    }

    /// <param name="captions">每三个字节一组的字幕数据，超过格式上限的部分舍去。</param>
    /// <param name="hevc">写成 HEVC 的 SEI，否则为 H.264。</param>
    internal static byte[] Create(ReadOnlySpan<byte> captions, bool hevc)
    {
        var count = Math.Min(captions.Length / 3, MaximumTriplets);
        if (count == 0)
            return [];
        // ATSC A/53 注册的用户数据：国家码、提供者、GA94、类型 3，随后是字幕三元组。
        Span<byte> data =
        [
            4, (byte)(11 + count * 3), 0xb5, 0, 0x31, (byte)'G', (byte)'A', (byte)'9', (byte)'4', 3, (byte)(0x40 | count), 0xff,
            .. captions[..(count * 3)], 0xff, 0x80
        ];
        // 防竞争字节的规则在 H.264 与 HEVC 中相同。
        Span<byte> escaped = stackalloc byte[data.Length * 2];
        ReadOnlySpan<byte> header = hevc ? [0, 0, 1, 0x4e, 1] : [0, 0, 1, 6];
        return [.. header, .. escaped[..H264Splice.Escape(data, escaped)]];
    }
}
