using System;
using System.Collections.Generic;
using System.Linq;
using FFmpeg.AutoGen.Abstractions;

namespace TSCutter.FFmpeg.Transcoding;

/// <summary>本机可用的一种显卡编码。</summary>
public sealed record HardwareEncoderSupport(TranscodeVideoEncoder Encoder, TranscodeVideoCodec Codec, bool TenBit)
{
    public bool IsExperimental => IsExperimentalEncoder(Encoder, Codec);

    /// <summary>没有用真实显卡核对过画质和兼容性，画质各档为估计值；只在明确选择时使用。</summary>
    public static bool IsExperimentalEncoder(TranscodeVideoEncoder encoder, TranscodeVideoCodec codec) =>
        encoder == TranscodeVideoEncoder.Amd || encoder == TranscodeVideoEncoder.Intel && codec == TranscodeVideoCodec.Av1;
}

/// <summary>
/// 用每种显卡编码器试编一小段，得出本机能用哪些。显卡驱动可能长时间不返回，界面通过 <see cref="HardwareEncoderDetector"/> 使用。
/// </summary>
internal static unsafe class HardwareEncoderProbe
{
    // 各代显卡都接受的尺寸；AV1 编码器的最小尺寸较大。
    private const int Width = 640;
    private const int Height = 360;
    private const int Pictures = 8;

    /// <summary>逐项试编，每确认一种就给出一项，调用方可以立即记下。</summary>
    public static IEnumerable<HardwareEncoderSupport> Run() =>
        from encoder in OperatingSystem.IsMacOS() ? new[] { TranscodeVideoEncoder.Apple }
            : [TranscodeVideoEncoder.Nvidia, TranscodeVideoEncoder.Intel, TranscodeVideoEncoder.Amd]
        from codec in new[] { TranscodeVideoCodec.H264, TranscodeVideoCodec.Hevc, TranscodeVideoCodec.Av1 }
        from tenBit in codec == TranscodeVideoCodec.H264 ? [false] : new[] { false, true }
        let support = new HardwareEncoderSupport(encoder, codec, tenBit)
        where CanEncode(support)
        select support;

    internal static bool CanEncode(HardwareEncoderSupport support)
    {
        using var picture = Frame.CreateVideo(Width, Height, VideoTranscodeEncoder.PixelFormat(support.Encoder, support.TenBit));
        AVFrame* raw = picture;
        // AV1 编码器不接受没有颜色描述的参数。
        raw->color_range = AVColorRange.AVCOL_RANGE_MPEG;
        raw->color_primaries = AVColorPrimaries.AVCOL_PRI_BT709;
        raw->color_trc = AVColorTransferCharacteristic.AVCOL_TRC_BT709;
        raw->colorspace = AVColorSpace.AVCOL_SPC_BT709;
        // 中灰画面：8 位每个分量为 0x80，P010 每个分量为 0x8000。
        for (var index = 0u; index < 8; index++)
            if (raw->buf[index] is var buffer && buffer != null)
                if (support.TenBit)
                    new Span<ushort>(buffer->data, (int)buffer->size / 2).Fill(0x8000);
                else
                    new Span<byte>(buffer->data, (int)buffer->size).Fill(0x80);
        var packets = 0;
        AVCodecParameters source = default;
        try
        {
            using var encoder = VideoTranscodeEncoder.Open(new(support.Codec) { Encoder = support.Encoder }, raw, &source,
                new AVRational { num = 25, den = 1 }, AVFieldOrder.AV_FIELD_PROGRESSIVE, globalHeader: true);
            for (var index = 0; index < Pictures; index++)
                encoder.Send(picture, index, [], _ => packets++);
            encoder.Send(null, 0, [], _ => packets++);
        }
        catch (TranscodeException)
        {
            return false;
        }
        return packets == Pictures;
    }
}
