using System;
using System.Buffers.Binary;
using System.Globalization;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

/// <summary>HDR10 静态元数据（母带显示器与内容亮度）的读取；指针在流参数与画面有效期间可用。</summary>
internal readonly unsafe struct Hdr10Metadata
{
    private readonly AVMasteringDisplayMetadata* mastering;
    private readonly AVContentLightMetadata* light;

    /// <summary>优先取流参数，缺失时取画面解码出的 SEI。</summary>
    public Hdr10Metadata(AVCodecParameters* parameters, AVFrame* frame)
    {
        for (var i = 0; i < parameters->nb_coded_side_data; i++)
        {
            var side = parameters->coded_side_data[i];
            if (side.type == AVPacketSideDataType.AV_PKT_DATA_MASTERING_DISPLAY_METADATA &&
                side.size >= (ulong)sizeof(AVMasteringDisplayMetadata))
                mastering = (AVMasteringDisplayMetadata*)side.data;
            else if (side.type == AVPacketSideDataType.AV_PKT_DATA_CONTENT_LIGHT_LEVEL &&
                     side.size >= (ulong)sizeof(AVContentLightMetadata))
                light = (AVContentLightMetadata*)side.data;
        }
        if (frame == null)
            return;
        if (mastering == null &&
            FF.av_frame_get_side_data(frame, AVFrameSideDataType.AV_FRAME_DATA_MASTERING_DISPLAY_METADATA) is var frameMastering &&
            frameMastering != null)
            mastering = (AVMasteringDisplayMetadata*)frameMastering->data;
        if (light == null &&
            FF.av_frame_get_side_data(frame, AVFrameSideDataType.AV_FRAME_DATA_CONTENT_LIGHT_LEVEL) is var frameLight &&
            frameLight != null)
            light = (AVContentLightMetadata*)frameLight->data;
    }

    /// <summary>取编码上下文中登记的元数据。</summary>
    public Hdr10Metadata(AVCodecContext* context)
    {
        for (var i = 0; i < context->nb_decoded_side_data; i++)
        {
            var side = context->decoded_side_data[i];
            if (side->type == AVFrameSideDataType.AV_FRAME_DATA_MASTERING_DISPLAY_METADATA)
                mastering = (AVMasteringDisplayMetadata*)side->data;
            else if (side->type == AVFrameSideDataType.AV_FRAME_DATA_CONTENT_LIGHT_LEVEL)
                light = (AVContentLightMetadata*)side->data;
        }
    }

    /// <summary>带起始码的 HEVC SEI，用于编码器不写入这些元数据时补进关键帧；没有元数据时为空。</summary>
    public byte[] HevcSei()
    {
        Span<byte> data = stackalloc byte[33];
        var length = 0;
        if (mastering != null && mastering->has_primaries != 0 && mastering->has_luminance != 0)
        {
            data[length++] = 137;
            data[length++] = 24;
            var p = mastering->display_primaries;
            ReadOnlySpan<AVRational> chroma = [p[1][0], p[1][1], p[2][0], p[2][1], p[0][0], p[0][1],
                mastering->white_point[0], mastering->white_point[1]];
            foreach (var value in chroma)
            {
                BinaryPrimitives.WriteUInt16BigEndian(data[length..], (ushort)Chroma(value));
                length += 2;
            }
            ReadOnlySpan<AVRational> luma = [mastering->max_luminance, mastering->min_luminance];
            foreach (var value in luma)
            {
                BinaryPrimitives.WriteUInt32BigEndian(data[length..], (uint)Luma(value));
                length += 4;
            }
        }
        if (light != null)
        {
            data[length++] = 144;
            data[length++] = 4;
            BinaryPrimitives.WriteUInt16BigEndian(data[length..], (ushort)light->MaxCLL);
            BinaryPrimitives.WriteUInt16BigEndian(data[(length + 2)..], (ushort)light->MaxFALL);
            length += 4;
        }
        if (length == 0)
            return [];
        data[length++] = 0x80;
        // 防竞争字节的规则与 H.264 相同；前缀 SEI 的类型为 39。
        Span<byte> escaped = stackalloc byte[length * 2];
        return [0, 0, 1, 0x4e, 1, .. escaped[..H264Splice.Escape(data[..length], escaped)]];
    }

    private static long Chroma(AVRational value) => (long)Math.Round(value.num * 50000.0 / value.den);

    private static long Luma(AVRational value) => (long)Math.Round(value.num * 10000.0 / value.den);

    /// <summary>写入 SEI 的 x265 参数，以冒号开头；没有元数据时为空。</summary>
    public string X265Parameters()
    {
        var parameters = "";
        if (mastering != null && mastering->has_primaries != 0 && mastering->has_luminance != 0)
        {
            var p = mastering->display_primaries;
            parameters += string.Create(CultureInfo.InvariantCulture,
                $":hdr10=1:master-display=G({Chroma(p[1][0])},{Chroma(p[1][1])})B({Chroma(p[2][0])},{Chroma(p[2][1])})" +
                $"R({Chroma(p[0][0])},{Chroma(p[0][1])})WP({Chroma(mastering->white_point[0])},{Chroma(mastering->white_point[1])})" +
                $"L({Luma(mastering->max_luminance)},{Luma(mastering->min_luminance)})");
        }
        if (light != null)
            parameters += string.Create(CultureInfo.InvariantCulture, $":max-cll={light->MaxCLL},{light->MaxFALL}");
        return parameters;
    }

    /// <summary>写入封装的流参数；已有同类数据时不重复。</summary>
    public void CopyTo(AVCodecParameters* parameters)
    {
        if (mastering != null)
            Add(parameters, AVPacketSideDataType.AV_PKT_DATA_MASTERING_DISPLAY_METADATA, mastering, sizeof(AVMasteringDisplayMetadata));
        if (light != null)
            Add(parameters, AVPacketSideDataType.AV_PKT_DATA_CONTENT_LIGHT_LEVEL, light, sizeof(AVContentLightMetadata));
    }

    private static void Add(AVCodecParameters* parameters, AVPacketSideDataType type, void* data, int size)
    {
        for (var i = 0; i < parameters->nb_coded_side_data; i++)
            if (parameters->coded_side_data[i].type == type)
                return;
        var side = FF.av_packet_side_data_new(&parameters->coded_side_data, &parameters->nb_coded_side_data, type, (ulong)size, 0);
        if (side == null)
            throw new OutOfMemoryException();
        new ReadOnlySpan<byte>(data, size).CopyTo(new Span<byte>(side->data, size));
    }
}
