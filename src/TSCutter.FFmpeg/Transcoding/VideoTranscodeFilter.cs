using System;
using System.Collections.Generic;
using System.Globalization;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Transcoding;

/// <summary>编码前统一的画面规格；录像中途改变分辨率时，之后的画面也调整到这一规格。</summary>
internal readonly record struct TranscodePictureFormat(int Width, int Height, AVRational SampleAspectRatio, AVPixelFormat PixelFormat)
{
    /// <summary>
    /// 按首个画面确定输出规格：超出 <paramref name="maximumHeight"/> 对应的 16:9 范围时等比缩小（竖屏按 9:16），像素宽高比不变，
    /// 宽高取偶数。
    /// </summary>
    public static TranscodePictureFormat Create(int width, int height, AVRational aspect, int? maximumHeight, AVPixelFormat format)
    {
        aspect = Normalize(aspect);
        var scale = 1.0;
        if (maximumHeight is { } limit)
        {
            var displayWidth = (double)width * aspect.num / aspect.den;
            var longSide = limit * 16 / 9.0;
            var (boxWidth, boxHeight) = displayWidth >= height ? (longSide, (double)limit) : (limit, longSide);
            scale = Math.Min(1, Math.Min(boxWidth / displayWidth, boxHeight / height));
        }
        return new(Even(width * scale), Even(height * scale), aspect, format);
    }

    /// <summary>
    /// 把规格不同的画面放进输出画面：显示比例相差不大时直接缩放到整个画面，否则保持比例并留黑边。
    /// </summary>
    public (int Width, int Height) Fit(int width, int height, AVRational aspect)
    {
        aspect = Normalize(aspect);
        var source = (double)width * aspect.num / aspect.den / height;
        var target = (double)Width * SampleAspectRatio.num / SampleAspectRatio.den / Height;
        if (Math.Abs(source / target - 1) < 0.02)
            return (Width, Height);
        return source > target ? (Width, Even(Height * target / source)) : (Even(Width * source / target), Height);
    }

    internal static AVRational Normalize(AVRational aspect) =>
        aspect.num > 0 && aspect.den > 0 ? aspect : new AVRational { num = 1, den = 1 };

    // 4:2:0 的宽高必须为偶数。
    private static int Even(double value) => Math.Max(2, (int)Math.Round(value / 2) * 2);
}

/// <summary>编码前的画面处理：去隔行、缩放与像素格式转换。画面规格中途改变时先取出剩余的画面，再重建滤镜。</summary>
internal sealed unsafe class VideoTranscodeFilter(TranscodePictureFormat target, bool deinterlace, AVRational timeBase,
    Action<Frame, long, AVRational> emit) : IDisposable
{
    private readonly Frame input = new();
    private readonly Frame output = new();
    private AVFilterGraph* graph;
    private AVFilterContext* source;
    private AVFilterContext* sink;
    private AVRational outputTimeBase;
    private (int Width, int Height, int Format, int Num, int Den, int Space, int Range) current;
    // 当前滤镜处理的 YUV 画面原有的矩阵；RGB 画面为空，矩阵由滤镜写入。
    private AVColorSpace? matrix;

    /// <param name="time">画面的显示时间，以来源时基计。</param>
    public void Push(Frame frame, long time)
    {
        FFmpegException.Check(FF.av_frame_ref(input, frame));
        try
        {
            AVFrame* raw = input;
            raw->pts = time;
            var aspect = TranscodePictureFormat.Normalize(raw->sample_aspect_ratio);
            var properties = (raw->width, raw->height, raw->format, aspect.num, aspect.den, (int)raw->colorspace, (int)raw->color_range);
            if (graph == null || properties != current)
            {
                Complete();
                Build(raw, aspect);
                current = properties;
            }
            if (matrix != null)
                raw->colorspace = AVColorSpace.AVCOL_SPC_UNSPECIFIED;
            FFmpegException.Check(FF.av_buffersrc_add_frame_flags(source, raw, FF.AV_BUFFERSRC_FLAG_KEEP_REF));
        }
        finally { input.Unref(); }
        Receive();
    }

    /// <summary>取出滤镜中剩余的画面；之后再送入画面时重新建立滤镜。</summary>
    public void Complete()
    {
        if (graph == null)
            return;
        FFmpegException.Check(FF.av_buffersrc_add_frame_flags(source, null, 0));
        Receive();
        Free();
    }

    private void Receive()
    {
        while (true)
        {
            output.Unref();
            var result = FF.av_buffersink_get_frame(sink, output);
            if (result == FF.AVERROR_EAGAIN || result == FF.AVERROR_EOF)
                return;
            FFmpegException.Check(result);
            if (matrix is { } original)
                ((AVFrame*)output)->colorspace = original;
            emit(output, output.Pts, outputTimeBase);
        }
    }

    private void Build(AVFrame* frame, AVRational aspect)
    {
        graph = FF.avfilter_graph_alloc();
        if (graph == null)
            throw new OutOfMemoryException();
        // 调色板中的颜色也是 RGB。
        var rgb = (FF.av_pix_fmt_desc_get((AVPixelFormat)frame->format)->flags &
                   (ffmpeg.AV_PIX_FMT_FLAG_RGB | ffmpeg.AV_PIX_FMT_FLAG_PAL)) != 0;
        // YUV 之间转换用不到矩阵，但缩放滤镜会拒绝它不支持的矩阵（如杜比视界的 IPT-C2），所以处理时不带矩阵，取出后还原。
        matrix = rgb ? null : frame->colorspace;
        var space = rgb ? frame->colorspace : AVColorSpace.AVCOL_SPC_UNSPECIFIED;
        source = Create("buffer", string.Create(CultureInfo.InvariantCulture,
            $"video_size={frame->width}x{frame->height}:pix_fmt={frame->format}:time_base={timeBase.num}/{timeBase.den}" +
            $":pixel_aspect={aspect.num}/{aspect.den}:colorspace={(int)space}:range={(int)frame->color_range}"));
        var filters = new List<(string Name, string Arguments)>();
        if (deinterlace)
            filters.Add(("bwdif", "mode=send_field:parity=auto:deint=interlaced"));
        var (width, height) = target.Fit(frame->width, frame->height, aspect);
        var resize = (width, height) != (frame->width, frame->height);
        if (resize || frame->format != (int)target.PixelFormat)
        {
            // interl=-1：不去隔行时，隔行画面的两场分别缩放和转换。
            // RGB 画面没有 YUV 矩阵，按输出尺寸取高清或标清的常用矩阵，并写入输出的颜色描述。
            var conversion = rgb ? $":out_color_matrix={(target.Height >= 720 ? "bt709" : "smpte170m")}:out_range=limited" : "";
            filters.Add(("scale", string.Create(CultureInfo.InvariantCulture,
                $"w={width}:h={height}:interl=-1:flags={(resize ? "lanczos" : "bicubic")}+accurate_rnd+full_chroma_int{conversion}")));
            filters.Add(("format", $"pix_fmts={PixelFormatName(target.PixelFormat)}"));
        }
        if ((width, height) != (target.Width, target.Height))
            filters.Add(("pad", string.Create(CultureInfo.InvariantCulture, $"{target.Width}:{target.Height}:(ow-iw)/2:(oh-ih)/2")));
        filters.Add(("setsar", string.Create(CultureInfo.InvariantCulture,
            $"{target.SampleAspectRatio.num}/{target.SampleAspectRatio.den}:max={int.MaxValue}")));
        var last = source;
        foreach (var (name, arguments) in filters)
        {
            var filter = Create(name, arguments);
            FFmpegException.Check(FF.avfilter_link(last, 0, filter, 0));
            last = filter;
        }
        sink = Create("buffersink", null);
        FFmpegException.Check(FF.avfilter_link(last, 0, sink, 0));
        FFmpegException.Check(FF.avfilter_graph_config(graph, null));
        var value = FF.av_buffersink_get_time_base(sink);
        outputTimeBase = new AVRational { num = value.Numerator, den = value.Denominator };
    }

    private static string PixelFormatName(AVPixelFormat format) => format switch
    {
        AVPixelFormat.AV_PIX_FMT_YUV420P => "yuv420p",
        AVPixelFormat.AV_PIX_FMT_YUV420P10LE => "yuv420p10le",
        AVPixelFormat.AV_PIX_FMT_NV12 => "nv12",
        AVPixelFormat.AV_PIX_FMT_P010LE => "p010le",
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };

    private AVFilterContext* Create(string name, string? arguments)
    {
        var filter = FF.avfilter_get_by_name(name);
        if (filter == null)
            throw new InvalidOperationException($"FFmpeg filter unavailable: {name}");
        AVFilterContext* context = null;
        FFmpegException.Check(FF.avfilter_graph_create_filter(&context, filter, name, arguments, null, graph));
        return context;
    }

    private void Free()
    {
        var owned = graph;
        graph = null;
        source = sink = null;
        FF.avfilter_graph_free(&owned);
    }

    public void Dispose()
    {
        Free();
        input.Dispose();
        output.Dispose();
    }
}
