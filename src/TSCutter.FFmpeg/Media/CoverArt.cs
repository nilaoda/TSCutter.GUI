using System;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// 写出封面图片。MP4 类由复用器写入封面字段；MKV 没有封面字段，封面是名为 cover 的图片附件，
/// 按视频轨写入会变成一条只有一个画面的视频，PNG 等图片还会被复用器拒绝。
/// </summary>
internal static unsafe class CoverArt
{
    private const int AttachedPicture = 1024;

    public static bool Is(AVStream* stream) => (stream->disposition & AttachedPicture) != 0;

    /// <summary>该容器能否保存这种图片格式的封面。</summary>
    public static bool Supports(string container, AVCodecID codec) => RemuxContainers.HoldsCover(container) &&
        (container == "mkv" ? Extension(codec) is not null
            : codec is AVCodecID.AV_CODEC_ID_MJPEG or AVCodecID.AV_CODEC_ID_PNG or AVCodecID.AV_CODEC_ID_BMP);

    /// <summary>设置输出的封面轨道；编码参数与元数据已从来源复制，写文件头之前调用。</summary>
    public static void Configure(string container, AVStream* output, AVStream* source)
    {
        if (container != "mkv")
        {
            FFmpegException.Check(FF.av_packet_ref(&output->attached_pic, &source->attached_pic));
            return;
        }
        var extension = Extension(source->codecpar->codec_id)!;
        HevcMp4PacketConverter.SetExtradata(output->codecpar,
            new ReadOnlySpan<byte>(source->attached_pic.data, source->attached_pic.size));
        output->codecpar->codec_type = AVMediaType.AVMEDIA_TYPE_ATTACHMENT;
        output->disposition = 0;
        // 来源是 MKV 时沿用原来的文件名与类型。
        SetDefault(output, "filename", "cover." + extension);
        SetDefault(output, "mimetype", "image/" + (extension == "jpg" ? "jpeg" : extension));
    }

    /// <summary>写文件头之后写出封面。MKV 的附件已随文件头写出。</summary>
    public static void Write(string container, AVFormatContext* output, int outputIndex, AVStream* source)
    {
        if (container == "mkv")
            return;
        using var packet = new Packet();
        AVPacket* raw = packet;
        FFmpegException.Check(FF.av_packet_ref(raw, &source->attached_pic));
        raw->stream_index = outputIndex;
        raw->pts = raw->dts = 0;
        raw->pos = -1;
        FFmpegException.Check(FF.av_interleaved_write_frame(output, raw));
    }

    private static string? Extension(AVCodecID codec) => codec switch
    {
        AVCodecID.AV_CODEC_ID_MJPEG => "jpg",
        AVCodecID.AV_CODEC_ID_PNG => "png",
        AVCodecID.AV_CODEC_ID_BMP => "bmp",
        AVCodecID.AV_CODEC_ID_GIF => "gif",
        AVCodecID.AV_CODEC_ID_TIFF => "tiff",
        _ => null
    };

    private static void SetDefault(AVStream* stream, string key, string value) =>
        FFmpegException.Check(FF.av_dict_set(&stream->metadata, key, value, (int)ffmpeg.AV_DICT_DONT_OVERWRITE));
}
