using System;
using System.IO;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// 可中断的媒体文件输入：打开时就安装中断回调（协议层在打开文件时复制回调，事后设置已来不及），
/// 读取前按 <see cref="MediaFileAccessHost"/> 的规则确认允许读取；受限时只接受本地文件协议和常见媒体格式。
/// </summary>
public unsafe class MediaInputFile : FormatContext
{
    private readonly AVIOInterruptCB_callback interruptCallback;
    internal string? InputPath { get; init; }
    /// <summary>打开时指定的 TS 起始偏移，见 <see cref="Open"/>。</summary>
    protected long TsSyncOffset { get; init; } = -1;
    internal bool IsInterrupted => interruptCallback(null) != 0;

    // MP4 的 mp4a 可共用 MPEG Audio 对象类型，MOV 解复用器会把 Layer II 也标为 MP3。
    // 从独立文件句柄核对首个样本，避免消耗解复用器缓存的音视频包。
    protected override void CompleteStreamInfo()
    {
        if (InputPath is not { } path || InputFormat?.Name.StartsWith("mov,", StringComparison.Ordinal) != true ||
            Pb == null || Pb->seekable == 0 || (!Path.IsPathFullyQualified(path) && path.Contains(':')))
            return;

        AVFormatContext* context = this;
        Span<byte> header = stackalloc byte[4];
        for (var i = 0; i < context->nb_streams; i++)
        {
            var stream = context->streams[i];
            var parameters = stream->codecpar;
            if (parameters->codec_id != AVCodecID.AV_CODEC_ID_MP3)
                continue;
            var entry = FF.avformat_index_get_entry(stream, 0);
            if (entry == null || entry->pos < 0)
                continue;
            try
            {
                using var file = MediaFileUtil.OpenRead(path, 1);
                if (RandomAccess.Read(file.SafeFileHandle, header, entry->pos) != header.Length)
                    continue;
                var length = TsClipMergeAudioFrames.ReadMpegAudioFrameLength(header, out var rate, out var layer);
                // AVIndexEntry 的低两位为 flags，其余 30 位为样本字节数。
                var sampleSize = entry->flags2_size30 >> 2;
                if (layer == 2 && rate == parameters->sample_rate && length == sampleSize)
                    parameters->codec_id = AVCodecID.AV_CODEC_ID_MP2;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // 无法重新打开时沿用解复用器的结果。
            }
        }
    }

    protected MediaInputFile(AVFormatContext* context, AVIOInterruptCB_callback callback) : base(context, isOwner: true) =>
        interruptCallback = callback;

    public static AVIOInterruptCB_callback CreateInterruptCallback(Func<bool> shouldInterrupt)
    {
        ArgumentNullException.ThrowIfNull(shouldInterrupt);
        return _ =>
        {
            try
            {
                return shouldInterrupt() ? 1 : 0;
            }
            // A failing cancellation predicate must stop I/O, never unwind
            // a managed exception across FFmpeg's native callback boundary.
            catch
            {
                return 1;
            }
        };
    }

    /// <summary>按相同的位置与选项另开一个输入，读取它不影响当前输入；已中断时返回 null。由调用方关闭。</summary>
    internal AVFormatContext* OpenForScanning() =>
        InputPath is { } path && !IsInterrupted ? OpenContext(path, interruptCallback, TsSyncOffset) : null;

    /// <summary>打开文件；<paramref name="tsSyncOffset"/> 不小于 0 时按 MPEG-TS 打开并跳过该偏移之前的字节。</summary>
    public static MediaInputFile Open(string path, Func<bool> shouldInterrupt, long tsSyncOffset = -1)
    {
        var callback = CreateInterruptCallback(shouldInterrupt);
        var context = OpenContext(path, callback, tsSyncOffset);
        return new MediaInputFile(context, callback) { InputPath = path, TsSyncOffset = tsSyncOffset };
    }

    protected override AVFormatContext* ReopenForProbing() => OpenForScanning();

    /// <summary>打开文件并返回原生输入上下文；失败时抛出异常，不留下上下文。调用方须在上下文存续期间保持回调存活。</summary>
    protected static AVFormatContext* OpenContext(string path, AVIOInterruptCB_callback callback, long tsSyncOffset)
    {
        var fileAccess = MediaFileAccessHost.Current;
        fileAccess.DemandReadable(path);
        AVFormatContext* context = FF.avformat_alloc_context();
        if (context == null)
            throw new OutOfMemoryException();

        AVDictionary* options = null;
        try
        {
            // The protocol layer copies this callback when opening the file.
            // Setting only AVFormatContext.interrupt_callback after opening is too late.
            context->interrupt_callback = new AVIOInterruptCB { callback = callback };
            if (fileAccess.IsRestricted)
            {
                FFmpegException.Check(FF.av_dict_set(&options, "protocol_whitelist", "file", 0));
                FFmpegException.Check(FF.av_dict_set(&options, "format_whitelist", "mov,mp4,m4a,3gp,3g2,mj2,matroska,webm,mpegts,mpeg,avi,flv,asf,mp3,wav,flac,aac,ac3,eac3,ogg", 0));
            }
            var result = FF.av_dict_set(&options, "scan_all_pmts", "1", 0);
            if (result < 0)
                throw FFmpegException.FromErrorCode(result, null);
            AVInputFormat* inputFormat = null;
            if (tsSyncOffset >= 0)
            {
                // 已确认 TS 布局后跳过损坏前缀；保留原文件的绝对包位置。
                inputFormat = FF.av_find_input_format("mpegts");
                if (inputFormat == null)
                    throw new NotSupportedException("The runtime does not support MPEG-TS input.");
                FFmpegException.Check(FF.av_opt_set_int(context, "skip_initial_bytes", tsSyncOffset, 0));
            }
            result = FF.avformat_open_input(&context, path, inputFormat, &options);
            if (result < 0)
                throw FFmpegException.FromErrorCode(result, null);

            var opened = context;
            context = null;
            return opened;
        }
        finally
        {
            FF.av_dict_free(&options);
            if (context != null)
                FF.avformat_close_input(&context);
            GC.KeepAlive(callback);
        }
    }

    protected override bool ReleaseHandle()
    {
        // 由基类统一释放输入上下文及可复用包，原生关闭完成前保持回调存活。
        var released = base.ReleaseHandle();
        GC.KeepAlive(interruptCallback);
        return released;
    }
}
