using System;
using System.IO;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

// 用 FFmpeg 的 mjpeg 编码器把 BGRA 帧写成 JFIF：BT.601 全范围 4:2:0，
// 量化表取 JPEG 标准表并按常见的 1–100 质量缩放，质量数值的含义与常用图片编码器一致。
public static unsafe class JpegFrameEncoder
{
    public const int DefaultQuality = 90;

    // JPEG 标准附录 K 的亮度与色度量化表，按行优先顺序排列。
    private static readonly byte[] LuminanceTable =
    [
        16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55,
        14, 13, 16, 24, 40, 57, 69, 56, 14, 17, 22, 29, 51, 87, 80, 62,
        18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92,
        49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99
    ];

    private static readonly byte[] ChrominanceTable =
    [
        17, 18, 24, 47, 99, 99, 99, 99, 18, 21, 26, 66, 99, 99, 99, 99,
        24, 26, 56, 99, 99, 99, 99, 99, 47, 66, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99
    ];

    public static bool IsAvailable => FF.avcodec_find_encoder_by_name("mjpeg") != null;

    /// <summary>按质量缩放后的量化值，供测试核对写出的量化表。</summary>
    internal static int ScaledQuantizer(int baseValue, int quality)
    {
        quality = Math.Clamp(quality, 1, 100);
        var scale = quality < 50 ? 5000 / quality : 200 - quality * 2;
        return Math.Clamp((baseValue * scale + 50) / 100, 1, 255);
    }

    internal static ReadOnlySpan<byte> BaseLuminanceTable => LuminanceTable;
    internal static ReadOnlySpan<byte> BaseChrominanceTable => ChrominanceTable;

    public static void Encode(Frame bgra, int quality, Stream output)
    {
        if (bgra.Format != (int)AVPixelFormat.AV_PIX_FMT_BGRA)
            throw new ArgumentException("JPEG input must be BGRA.", nameof(bgra));
        var codec = FF.avcodec_find_encoder_by_name("mjpeg");
        if (codec == null)
            throw new InvalidOperationException("Encoder unavailable: mjpeg");

        var context = FF.avcodec_alloc_context3(codec);
        if (context == null)
            throw new OutOfMemoryException();
        try
        {
            context->width = bgra.Width;
            context->height = bgra.Height;
            context->pix_fmt = AVPixelFormat.AV_PIX_FMT_YUV420P;
            context->color_range = AVColorRange.AVCOL_RANGE_JPEG;
            context->colorspace = AVColorSpace.AVCOL_SPC_BT470BG;
            context->time_base = new AVRational { num = 1, den = 25 };
            // 固定量化参数 8 时编码器直接使用给定矩阵，矩阵即为写入文件的量化表。
            context->flags |= ffmpeg.AV_CODEC_FLAG_QSCALE;
            context->global_quality = 8 * ffmpeg.FF_QP2LAMBDA;
            context->intra_matrix = AllocateMatrix(LuminanceTable, quality);
            context->chroma_intra_matrix = AllocateMatrix(ChrominanceTable, quality);
            FFmpegException.Check(FF.avcodec_open2(context, codec, null));

            using var yuv = Frame.CreateVideo(bgra.Width, bgra.Height, AVPixelFormat.AV_PIX_FMT_YUV420P);
            AVFrame* raw = yuv;
            raw->color_range = AVColorRange.AVCOL_RANGE_JPEG;
            raw->colorspace = AVColorSpace.AVCOL_SPC_BT470BG;
            using (var converter = new VideoFrameConverter { EnableSdrToneMapping = false })
                converter.ConvertFrame(bgra, yuv);
            raw->pts = 0;
            raw->quality = context->global_quality;

            FFmpegException.Check(FF.avcodec_send_frame(context, yuv));
            FFmpegException.Check(FF.avcodec_send_frame(context, null));
            using var packet = new Packet();
            var written = false;
            while (true)
            {
                var result = FF.avcodec_receive_packet(context, packet);
                if (result == FF.AVERROR_EOF)
                    break;
                FFmpegException.Check(result);
                AVPacket* data = packet;
                output.Write(new ReadOnlySpan<byte>(data->data, data->size));
                written = true;
                packet.Unref();
            }
            if (!written)
                throw new InvalidOperationException("mjpeg produced no output.");
        }
        finally
        {
            FF.avcodec_free_context(&context);
        }
    }

    // 编码上下文释放时用 av_free 回收矩阵，必须由 av_malloc 分配。
    private static ushort* AllocateMatrix(ReadOnlySpan<byte> table, int quality)
    {
        var matrix = (ushort*)FF.av_malloc(64 * sizeof(ushort));
        if (matrix == null)
            throw new OutOfMemoryException();
        for (var i = 0; i < 64; i++)
            matrix[i] = (ushort)ScaledQuantizer(table[i], quality);
        return matrix;
    }
}
