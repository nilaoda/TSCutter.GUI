using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

internal static class RemuxCodecTag
{
    internal const uint Hvc1 = 0x31637668;
    internal const uint Hev1 = 0x31766568;
    private const uint Dvhe = 0x65687664;
    private const uint Dvh1 = 0x31687664;

    public static unsafe uint Select(string container, AVCodecParameters* parameters, AVOutputFormat* format = null)
    {
        // MOV 的视频沿用复用器认识的源 FourCC：ProRes、DNxHD、XDCAM 等同一编码按 FourCC 区分档次与规格，
        // 清除后复用器只会写出该编码的默认标记。H.264 由复用器按码流选择。
        if (container == "mov" && format != null && parameters->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO &&
            parameters->codec_id is not (AVCodecID.AV_CODEC_ID_HEVC or AVCodecID.AV_CODEC_ID_H264) &&
            parameters->codec_tag != 0 &&
            FF.av_codec_get_id(format->codec_tag, parameters->codec_tag) == parameters->codec_id)
            return parameters->codec_tag;
        // MP4 类以外的输出清除源 FourCC；MKV 通过原生 CodecID 保存 HEVC。
        if (!RemuxContainers.IsMp4Family(container) || parameters->codec_id != AVCodecID.AV_CODEC_ID_HEVC)
            return 0;
        var dolbyOnly = parameters->codec_tag is Dvhe or Dvh1;
        // MKV 和部分 MP4 通过侧数据携带杜比配置，不能仅凭 dvhe／dvh1 标记识别。
        // 基础层兼容编号为 0（如 Profile 5）只能按杜比视界解码，标记 dvh1；基础层兼容 HDR10/SDR/HLG 的配置
        // （如 8.1/8.2/8.4）保留 hvc1，不支持杜比视界的播放器仍可按基础层播放，配置记录照常写入 dvcC/dvvC。
        for (var index = 0; parameters->coded_side_data != null && index < parameters->nb_coded_side_data; index++)
        {
            var side = parameters->coded_side_data[index];
            // FFmpeg 9 的配置记录为独立字节字段，第 8 个字节是 dv_bl_signal_compatibility_id。
            if (side.type == AVPacketSideDataType.AV_PKT_DATA_DOVI_CONF && side.data != null && side.size >= 8)
            {
                dolbyOnly = side.data[7] == 0;
                break;
            }
        }
        // 配置记录中没有参数集、参数集只在码流中时，只能沿用 hev1／dvhe：hvc1／dvh1 要求参数集都在样本描述中，
        // 带着空的配置记录改标 hvc1 会写出无法打开的文件。导出前可由 HevcInBandConfiguration 从码流补全配置记录。
        return ParameterSetsOnlyInBand(parameters) ? dolbyOnly ? Dvhe : Hev1 : dolbyOnly ? Dvh1 : Hvc1;
    }

    /// <summary>
    /// 配置记录（hvcC）中没有 SPS。Annex B 形式的附加数据（TS 等来源）不算：写出前由
    /// <see cref="HevcMp4PacketConverter"/> 生成含参数集的配置记录。配置记录无法解析时按原样处理。
    /// </summary>
    internal static unsafe bool ParameterSetsOnlyInBand(AVCodecParameters* parameters)
    {
        var extradata = new ReadOnlySpan<byte>(parameters->extradata, parameters->extradata_size);
        // HEVC 配置记录的固定字段共 23 字节；更短的数据按原样处理。
        if (!extradata.IsEmpty && (extradata[0] != 1 || extradata.Length < 23))
            return false;
        var sets = new List<byte[]>();
        try
        {
            VideoBitstream.ReadParameterSets(extradata, true, sets);
        }
        catch (InvalidDataException)
        {
            return false;
        }
        return !sets.Any(set => VideoBitstream.IsSps(VideoBitstream.NalType(set, true), true));
    }

    /// <summary>
    /// 音频只声明了声道数、没有声道布局时（相机 MOV 的 lpcm 常见）按声道数补上默认布局，与 ffmpeg 命令行的推测一致；
    /// MP4 写入 PCM（ipcm 与 chnl）时必须有明确的布局，否则写入失败（Invalid argument）。
    /// AC-3 等编码的码流自带布局，三声道以上时默认布局可能与实际不符（3.0 会被当成 2.1），保持未知，由播放器从码流读取。
    /// </summary>
    public static unsafe void FillChannelLayout(AVCodecParameters* parameters)
    {
        if (parameters->codec_type != AVMediaType.AVMEDIA_TYPE_AUDIO ||
            parameters->ch_layout.order != AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC || parameters->ch_layout.nb_channels <= 0)
            return;
        var channels = parameters->ch_layout.nb_channels;
        var pcm = parameters->codec_id is >= AVCodecID.AV_CODEC_ID_PCM_S16LE and < AVCodecID.AV_CODEC_ID_ADPCM_IMA_QT;
        if (channels > 2 && !pcm)
            return;
        FF.av_channel_layout_uninit(&parameters->ch_layout);
        FF.av_channel_layout_default(&parameters->ch_layout, channels);
    }
}
