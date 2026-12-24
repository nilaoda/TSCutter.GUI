using System;
using System.Collections.Generic;
using System.IO;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

/// <summary>写出前转换一条视频轨的压缩包；返回的包由转换器持有，下次转换前有效。</summary>
internal unsafe interface IVideoPacketConverter : IDisposable
{
    AVPacket* Convert(AVPacket* source);
}

/// <summary>
/// MP4、MKV 等来源的视频写入 TS：H.264、HEVC 由长度前缀改为起始码，并在每个没有参数集的关键帧前补上样本描述中的参数集；
/// MPEG-1/2、MPEG-4 等在没有序列头的关键帧前补上附加数据中的序列头。TS 没有独立的样本描述，
/// 从任意关键帧开始播放或再次剪辑都要靠码流中的这些数据。
/// </summary>
internal sealed unsafe class TsVideoPacketConverter : IVideoPacketConverter
{
    private readonly Packet converted = new();
    private readonly bool nal;
    private readonly bool hevc;
    private int lengthSize;
    private List<byte[]> parameterSets = [];
    private byte[] header = [];

    private TsVideoPacketConverter(AVCodecID codec)
    {
        hevc = codec == AVCodecID.AV_CODEC_ID_HEVC;
        nal = hevc || codec == AVCodecID.AV_CODEC_ID_H264;
    }

    /// <summary>按源视频的参数建立转换器，并把 <paramref name="parameters"/> 的附加数据改为起始码格式。</summary>
    public static TsVideoPacketConverter Create(AVCodecParameters* parameters)
    {
        var converter = new TsVideoPacketConverter(parameters->codec_id);
        converter.ReadConfiguration(new ReadOnlySpan<byte>(parameters->extradata, parameters->extradata_size));
        if (converter.nal)
            SetExtradata(parameters, VideoBitstream.ToAnnexB([], 0, converter.hevc, converter.parameterSets));
        return converter;
    }

    private void ReadConfiguration(ReadOnlySpan<byte> extradata)
    {
        if (!nal)
        {
            header = extradata.Length > 4 && extradata.StartsWith((ReadOnlySpan<byte>)[0, 0, 1]) ? extradata.ToArray() : [];
            return;
        }
        // 母版显示、内容亮度等 SEI 可能只放在 hvcC 中，随参数集一起写入码流。
        var sets = new List<byte[]>();
        var sei = new List<byte[]>();
        lengthSize = VideoBitstream.ReadParameterSets(extradata, hevc, sets, configurationSei: sei);
        parameterSets = [.. sets, .. sei];
    }

    public AVPacket* Convert(AVPacket* source)
    {
        // 样本描述在文件中途切换时，解复用器随首个使用新描述的包给出新的附加数据。
        for (var index = 0; index < source->side_data_elems; index++)
            if (source->side_data[index] is { type: AVPacketSideDataType.AV_PKT_DATA_NEW_EXTRADATA } side && side.size > 0)
                ReadConfiguration(new ReadOnlySpan<byte>(side.data, checked((int)side.size)));
        var data = new ReadOnlySpan<byte>(source->data, source->size);
        var key = (source->flags & 1) != 0;
        if (!nal)
        {
            // 附加数据的首个起始码表示它包含的头（序列头、视频对象头等）；包内已有同一个头时不重复写入。
            if (!key || header.Length == 0 || data.IndexOf(header.AsSpan(0, 4)) >= 0)
                return source;
            var output = Allocate(source, checked(header.Length + data.Length));
            header.CopyTo(output);
            data.CopyTo(output[header.Length..]);
            return converted;
        }
        var prefix = key && parameterSets.Count > 0 && !VideoBitstream.ContainsSps(data, lengthSize, hevc) ? parameterSets : null;
        if (prefix is null && lengthSize == 0)
            return source;
        if (prefix is null && lengthSize == 4)
        {
            FFmpegException.Check(FF.av_packet_make_writable(source));
            VideoBitstream.ConvertToAnnexBInPlace(new Span<byte>(source->data, source->size));
            return source;
        }
        var target = Allocate(source, VideoBitstream.AnnexBSize(data, lengthSize, prefix));
        VideoBitstream.WriteAnnexB(data, lengthSize, hevc, prefix, target);
        return converted;
    }

    private Span<byte> Allocate(AVPacket* source, int size)
    {
        converted.Unref();
        AVPacket* packet = converted;
        FFmpegException.Check(FF.av_new_packet(packet, size));
        FFmpegException.Check(FF.av_packet_copy_props(packet, source));
        return new Span<byte>(packet->data, size);
    }

    private static void SetExtradata(AVCodecParameters* parameters, ReadOnlySpan<byte> data)
    {
        var replacement = (byte*)FF.av_mallocz(checked((ulong)data.Length + ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE));
        if (replacement == null)
            throw new OutOfMemoryException();
        data.CopyTo(new Span<byte>(replacement, data.Length));
        FF.av_free(parameters->extradata);
        parameters->extradata = replacement;
        parameters->extradata_size = data.Length;
    }

    public void Dispose() => converted.Dispose();
}
