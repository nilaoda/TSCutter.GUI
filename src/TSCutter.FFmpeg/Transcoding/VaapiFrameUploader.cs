using System;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Transcoding;

/// <summary>VAAPI 编码器只接受显存中的画面，由这里把内存中的画面传进 AMD 显卡。</summary>
internal sealed unsafe class VaapiFrameUploader : IDisposable
{
    private const string AmdVendor = "0x1002";
    private readonly AVCodecContext* context;
    private readonly Frame surface = new();

    /// <summary>打开本机的 AMD 显卡并设为 <paramref name="context"/> 的画面来源；须在打开编码器之前创建，尺寸和像素格式已经填好。</summary>
    /// <exception cref="FFmpegException">没有 AMD 显卡，或系统缺少驱动和 VAAPI 库。</exception>
    public VaapiFrameUploader(AVCodecContext* context)
    {
        this.context = context;
        AVBufferRef* device = null;
        AVBufferRef* frames = null;
        AVDictionary* options = null;
        try
        {
            // 电脑可能同时有别的显卡，按厂商选择。
            FFmpegException.Check(FF.av_dict_set(&options, "connection_type", "drm", 0));
            FFmpegException.Check(FF.av_dict_set(&options, "vendor_id", AmdVendor, 0));
            FFmpegException.Check(FF.av_hwdevice_ctx_create(&device, AVHWDeviceType.AV_HWDEVICE_TYPE_VAAPI, null, options, 0));
            frames = FF.av_hwframe_ctx_alloc(device);
            if (frames == null)
                throw new OutOfMemoryException();
            var description = (AVHWFramesContext*)frames->data;
            description->format = AVPixelFormat.AV_PIX_FMT_VAAPI;
            description->sw_format = context->pix_fmt;
            description->width = context->width;
            description->height = context->height;
            FFmpegException.Check(FF.av_hwframe_ctx_init(frames));
            context->pix_fmt = AVPixelFormat.AV_PIX_FMT_VAAPI;
            // 由编码上下文持有，随它释放。
            context->hw_frames_ctx = frames;
            frames = null;
        }
        finally
        {
            FF.av_dict_free(&options);
            FF.av_buffer_unref(&frames);
            FF.av_buffer_unref(&device);
        }
    }

    /// <summary>把 <paramref name="picture"/> 换成显存中的同一画面，在下一次调用前有效。返回 FFmpeg 的结果，负数为错误。</summary>
    public int Upload(ref AVFrame* picture)
    {
        surface.Unref();
        AVFrame* target = surface;
        var result = FF.av_hwframe_get_buffer(context->hw_frames_ctx, target, 0);
        if (result >= 0)
            result = FF.av_hwframe_transfer_data(target, picture, 0);
        if (result >= 0)
            result = FF.av_frame_copy_props(target, picture);
        picture = target;
        return result;
    }

    public void Dispose() => surface.Dispose();
}
