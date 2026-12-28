// 码流过滤器绑定：拆开 AVI 中打包存放的 B 帧。
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen.Abstractions;

namespace TSCutter.FFmpeg;

public static unsafe partial class NativeMethods
{
    [LibraryImport("tscutter.avcodec", EntryPoint = "av_bsf_get_by_name", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial AVBitStreamFilter* av_bsf_get_by_name(string name);

    [LibraryImport("tscutter.avcodec", EntryPoint = "av_bsf_alloc")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int av_bsf_alloc(AVBitStreamFilter* filter, AVBSFContext** context);

    [LibraryImport("tscutter.avcodec", EntryPoint = "av_bsf_init")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int av_bsf_init(AVBSFContext* context);

    [LibraryImport("tscutter.avcodec", EntryPoint = "av_bsf_send_packet")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int av_bsf_send_packet(AVBSFContext* context, AVPacket* packet);

    [LibraryImport("tscutter.avcodec", EntryPoint = "av_bsf_receive_packet")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int av_bsf_receive_packet(AVBSFContext* context, AVPacket* packet);

    [LibraryImport("tscutter.avcodec", EntryPoint = "av_bsf_flush")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void av_bsf_flush(AVBSFContext* context);

    [LibraryImport("tscutter.avcodec", EntryPoint = "av_bsf_free")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void av_bsf_free(AVBSFContext** context);
}
