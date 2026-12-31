using System;
using System.Collections.Generic;
using System.Globalization;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Media.Colors;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Transcoding;

/// <summary>整段转码用的视频编码器，软件或显卡编码：带 B 帧与预读，按画质档位或平均码率编码，输出恒定帧率。</summary>
internal sealed unsafe class VideoTranscodeEncoder : IDisposable
{
    private const int KeyFrameSeconds = 4;
    private const int HardwareBFrames = 3;
    private const int AV_CODEC_FLAG_CLOSED_GOP = 1 << 31;
    private const int AV_CODEC_FLAG_INTERLACED_DCT = 1 << 18;
    private const int AV_CODEC_FLAG_INTERLACED_ME = 1 << 29;

    private readonly VideoTranscodeSettings settings;
    private readonly Packet output = new();
    private readonly Dictionary<long, byte[]> dynamicHdr = [];
    private readonly Dictionary<long, byte[]> closedCaptions = [];
    private readonly Frame lastDolbyVision = new();
    private AVCodecContext* context;
    private EncodedColorDescription? colorDescription;
    private long? decodeShift;
    private byte[] staticHdr = [];

    private VideoTranscodeEncoder(VideoTranscodeSettings settings) => this.settings = settings;

    /// <summary>编码结果保留了杜比视界。</summary>
    public bool DolbyVision { get; private set; }

    public static bool IsHdr(AVColorTransferCharacteristic transfer) =>
        transfer is AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084 or AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67;

    /// <summary>来源的杜比视界可以在编码后保留；只有软件 HEVC 编码能重新生成杜比视界。</summary>
    public static bool CanKeepDolbyVision(VideoTranscodeSettings settings, AVFrame* first, AVCodecParameters* source)
    {
        var metadata = FF.av_frame_get_side_data(first, AVFrameSideDataType.AV_FRAME_DATA_DOVI_METADATA);
        return settings.Codec == TranscodeVideoCodec.Hevc && metadata != null &&
               FrameAccurateVideoEncoder.DolbyVisionConfiguration(source) switch
               {
                   { } record => record is { Profile: 5 or 8, EnhancementLayer: false },
                   null => IsHdr(Transfer(first, source)) && DolbyVisionMetadata.IsProfile8Rpu(metadata)
               };
    }

    /// <summary>编码器接受的 4:2:0 像素格式。</summary>
    public static AVPixelFormat PixelFormat(TranscodeVideoEncoder encoder, bool tenBit) => !tenBit
        ? encoder == TranscodeVideoEncoder.Intel ? AVPixelFormat.AV_PIX_FMT_NV12 : AVPixelFormat.AV_PIX_FMT_YUV420P
        : encoder == TranscodeVideoEncoder.Software ? AVPixelFormat.AV_PIX_FMT_YUV420P10LE : AVPixelFormat.AV_PIX_FMT_P010LE;

    /// <param name="settings">编码器须已确定，不能是 <see cref="TranscodeVideoEncoder.Automatic"/>。</param>
    /// <param name="first">处理后的首个画面，编码器的颜色描述与 HDR 元数据以它为准，缺少的取来源的流参数。</param>
    /// <param name="interlaced">来源画面的场序；画面已是逐行时为 PROGRESSIVE。</param>
    /// <param name="globalHeader">封装要求参数集存放在文件头中。</param>
    public static VideoTranscodeEncoder Open(VideoTranscodeSettings settings, AVFrame* first, AVCodecParameters* source,
        AVRational rate, AVFieldOrder interlaced, bool globalHeader)
    {
        // 较早的显卡支持的功能较少，换用下一组设置再试。
        var attempts = settings.Encoder switch
        {
            TranscodeVideoEncoder.Nvidia => 3,
            TranscodeVideoEncoder.Intel => 2,
            _ => 1
        };
        for (var attempt = 0;; attempt++)
        {
            try
            {
                return Open(settings, first, source, rate, interlaced, globalHeader, attempt);
            }
            catch (TranscodeException exception) when (exception.Code == TranscodeError.HardwareEncoderFailed && attempt + 1 < attempts) { }
        }
    }

    /// <param name="attempt">显卡编码时使用第几组设置，从 0 开始。</param>
    private static VideoTranscodeEncoder Open(VideoTranscodeSettings settings, AVFrame* first, AVCodecParameters* source,
        AVRational rate, AVFieldOrder interlaced, bool globalHeader, int attempt)
    {
        var name = (settings.Encoder, settings.Codec) switch
        {
            (TranscodeVideoEncoder.Nvidia, TranscodeVideoCodec.H264) => "h264_nvenc",
            (TranscodeVideoEncoder.Nvidia, TranscodeVideoCodec.Hevc) => "hevc_nvenc",
            (TranscodeVideoEncoder.Nvidia, _) => "av1_nvenc",
            (TranscodeVideoEncoder.Intel, TranscodeVideoCodec.H264) => "h264_qsv",
            (TranscodeVideoEncoder.Intel, TranscodeVideoCodec.Hevc) => "hevc_qsv",
            (TranscodeVideoEncoder.Intel, _) => "av1_qsv",
            (_, TranscodeVideoCodec.H264) => "libx264",
            (_, TranscodeVideoCodec.Hevc) => "libx265",
            _ => "libsvtav1"
        };
        var encoder = new VideoTranscodeEncoder(settings);
        var codec = FF.avcodec_find_encoder_by_name(name);
        if (codec == null)
            throw new TranscodeException(encoder.OpenError, name);
        encoder.context = FF.avcodec_alloc_context3(codec);
        try
        {
            var context = encoder.context;
            if (context == null)
                throw new OutOfMemoryException();
            context->width = first->width;
            context->height = first->height;
            context->pix_fmt = (AVPixelFormat)first->format;
            context->time_base = context->pkt_timebase = new AVRational { num = rate.den, den = rate.num };
            context->framerate = rate;
            context->sample_aspect_ratio = first->sample_aspect_ratio;
            context->color_range = first->color_range != AVColorRange.AVCOL_RANGE_UNSPECIFIED ? first->color_range : source->color_range;
            context->color_primaries = first->color_primaries != AVColorPrimaries.AVCOL_PRI_UNSPECIFIED
                ? first->color_primaries : source->color_primaries;
            context->color_trc = Transfer(first, source);
            context->colorspace = first->colorspace != AVColorSpace.AVCOL_SPC_UNSPECIFIED ? first->colorspace : source->color_space;
            context->chroma_sample_location = first->chroma_location;
            context->gop_size = Math.Max(1, (int)Math.Round((double)rate.num / rate.den * KeyFrameSeconds));
            context->thread_count = 0;
            if (globalHeader)
                context->flags |= FF.AV_CODEC_FLAG_GLOBAL_HEADER;
            if (settings.BitrateKbps is { } bitrate)
                context->bit_rate = bitrate * 1000L;
            encoder.ConfigureDolbyVision(first, source);
            if (encoder.IsHardware && settings.Codec == TranscodeVideoCodec.H264 && interlaced != AVFieldOrder.AV_FIELD_PROGRESSIVE)
                throw new TranscodeException(encoder.OpenError, $"{name}: interlaced");
            switch (settings.Encoder, settings.Codec)
            {
                case (TranscodeVideoEncoder.Nvidia, _): encoder.ConfigureNvenc(first, attempt); break;
                case (TranscodeVideoEncoder.Intel, _): encoder.ConfigureQsv(attempt); break;
                case (_, TranscodeVideoCodec.H264): encoder.ConfigureH264(interlaced); break;
                case (_, TranscodeVideoCodec.Hevc): encoder.ConfigureHevc(new Hdr10Metadata(source, first)); break;
                default: encoder.ConfigureAv1(first); break;
            }
            var result = FF.avcodec_open2(context, codec, null);
            if (result < 0)
                throw new TranscodeException(encoder.OpenError, $"{name}: {FFmpegException.FromErrorCode(result).Message}");
            if (encoder.IsHardware && settings.Codec == TranscodeVideoCodec.Hevc && IsHdr(context->color_trc))
            {
                // 编码器打开后再登记，供写入输出轨道；NVIDIA 编码器不把这些元数据写入码流，由这里补进关键帧。
                encoder.AttachHdr10(first);
                if (settings.Encoder == TranscodeVideoEncoder.Nvidia)
                    encoder.staticHdr = new Hdr10Metadata(source, first).HevcSei();
            }
            if (FrameAccurateVideoEncoder.DolbyVisionConfiguration(source) is { Profile: 5 } && encoder.DolbyVision)
                encoder.colorDescription = EncodedColorDescription.Create(context);
            return encoder;
        }
        catch
        {
            encoder.Dispose();
            throw;
        }
    }

    public static AVColorTransferCharacteristic Transfer(AVFrame* frame, AVCodecParameters* source) =>
        frame->color_trc != AVColorTransferCharacteristic.AVCOL_TRC_UNSPECIFIED ? frame->color_trc : source->color_trc;

    /// <summary>
    /// 杜比视界由 x265 按每帧的元数据重新生成，支持单层的 Profile 5 与 8；其他配置和显卡编码只输出兼容的基础层。
    /// 基础层没有兼容格式时，去掉元数据会使颜色完全错误，不能按其他编码输出。
    /// </summary>
    private void ConfigureDolbyVision(AVFrame* first, AVCodecParameters* source)
    {
        var record = FrameAccurateVideoEncoder.DolbyVisionConfiguration(source);
        var metadata = FF.av_frame_get_side_data(first, AVFrameSideDataType.AV_FRAME_DATA_DOVI_METADATA);
        var compatible = record is not { Compatibility: 0, EnhancementLayer: false };
        DolbyVision = settings.Encoder == TranscodeVideoEncoder.Software && CanKeepDolbyVision(settings, first, source);
        if (!DolbyVision && !compatible)
            throw new TranscodeException(TranscodeError.DolbyVisionBaseLayerIncompatible);
        if (!DolbyVision)
            return;
        Set("dolbyvision", "1");
        FFmpegException.Check(FF.av_frame_side_data_clone(&context->decoded_side_data, &context->nb_decoded_side_data, metadata, 0));
    }

    private bool IsHardware => settings.Encoder != TranscodeVideoEncoder.Software;

    private TranscodeError OpenError => IsHardware ? TranscodeError.HardwareEncoderFailed : TranscodeError.EncoderUnavailable;

    private bool IsLargePicture => (long)context->width * context->height > 1920 * 1088;

    private string Quality(ReadOnlySpan<double> levels) =>
        (settings.ConstantQuality ?? levels[(int)settings.Quality]).ToString("0.##", CultureInfo.InvariantCulture);

    private void ConfigureH264(AVFieldOrder interlaced)
    {
        Set("preset", settings.Speed switch { TranscodeSpeed.Slow => "slow", TranscodeSpeed.Fast => "veryfast", _ => "medium" });
        Set("profile", "high");
        if (settings.BitrateKbps is null)
            Set("crf", Quality([16, 18, 20, 23, 26]));
        var parameters = "force-cfr=1";
        if (interlaced != AVFieldOrder.AV_FIELD_PROGRESSIVE)
        {
            context->field_order = interlaced;
            context->flags |= AV_CODEC_FLAG_INTERLACED_DCT | AV_CODEC_FLAG_INTERLACED_ME;
            parameters += interlaced == AVFieldOrder.AV_FIELD_TT ? ":tff=1" : ":bff=1";
        }
        Set("x264-params", parameters);
    }

    private void ConfigureHevc(Hdr10Metadata hdr10)
    {
        Set("preset", settings.Speed switch { TranscodeSpeed.Slow => "slow", TranscodeSpeed.Fast => "fast", _ => "medium" });
        Set("profile", context->pix_fmt == AVPixelFormat.AV_PIX_FMT_YUV420P10LE ? "main10" : "main");
        if (settings.BitrateKbps is null)
            Set("crf", Quality([16, 18, 21, 24, 27]));
        var parameters = "log-level=error:info=0:open-gop=0";
        // 预读和并行编码的画面都要整帧保存；x265 申请不到内存时会直接崩溃，4K 时限制这两项。
        if (IsLargePicture)
            parameters += ":frame-threads=3:rc-lookahead=15";
        // 杜比视界要求声明码率缓冲；没有指定码率时取级别 5.1 High tier 的上限，不影响画质。
        if (DolbyVision && settings.BitrateKbps is null)
            parameters += ":vbv-maxrate=160000:vbv-bufsize=160000";
        Set("x265-params", parameters + hdr10.X265Parameters());
    }

    /// <summary>
    /// NVIDIA 显卡编码。各档的数值与软件编码的同一档画质相当，包括镜头切换后和暗部的画面。
    /// 较早的显卡不支持把 B 帧用作参考，更早的不支持 HEVC 的 B 帧，依次去掉后再试。
    /// </summary>
    private void ConfigureNvenc(AVFrame* first, int attempt)
    {
        if (settings.Codec == TranscodeVideoCodec.Av1)
            AttachHdr10(first);
        Set("preset", settings.Speed switch { TranscodeSpeed.Slow => "p7", TranscodeSpeed.Fast => "p3", _ => "p5" });
        Set("tune", "hq");
        Set("rc", "vbr");
        if (settings.Codec == TranscodeVideoCodec.H264)
            Set("profile", "high");
        else if (settings.Codec == TranscodeVideoCodec.Hevc)
            Set("profile", context->pix_fmt == AVPixelFormat.AV_PIX_FMT_P010LE ? "main10" : "main");
        if (settings.BitrateKbps is null)
        {
            context->bit_rate = 0;
            Set("cq", Quality(settings.Codec switch
            {
                TranscodeVideoCodec.H264 => [19, 21, 24, 27, 29],
                TranscodeVideoCodec.Hevc => [19, 21, 24, 28, 30],
                _ => [27, 30, 33, 37, 41]
            }));
        }
        // 不设上限时按普通级别的码率上限编码，复杂的画面和镜头切换后的画面会明显变差。
        var ceiling = Math.Max(IsLargePicture ? 100_000_000L : 40_000_000L, context->bit_rate * 2);
        context->rc_max_rate = ceiling;
        context->rc_buffer_size = (int)Math.Min(int.MaxValue, ceiling);
        // 预读的画面都要整帧保存，4K 时每 16 帧约占 1.2 GB。
        Set("rc-lookahead", IsLargePicture ? "16" : "32");
        context->max_b_frames = attempt < 2 ? HardwareBFrames : 0;
        Set("b_ref_mode", attempt == 0 ? "middle" : "disabled");
    }

    /// <summary>
    /// Intel 显卡编码。较新的显卡只有低功耗编码，较早的只有普通编码，都有时用低功耗编码，它快得多；
    /// 两者的数值含义不同，各档分别与软件编码的同一档画质相当。
    /// </summary>
    private void ConfigureQsv(int attempt)
    {
        // AV1 编码的画质档位没有校准，不开放。
        if (settings.Codec == TranscodeVideoCodec.Av1)
            throw new TranscodeException(OpenError, "av1_qsv");
        var lowPower = attempt == 0;
        Set("low_power", lowPower ? "1" : "0");
        Set("preset", settings.Speed switch { TranscodeSpeed.Slow => "veryslow", TranscodeSpeed.Fast => "veryfast", _ => "medium" });
        Set("profile", settings.Codec == TranscodeVideoCodec.H264 ? "high"
            : context->pix_fmt == AVPixelFormat.AV_PIX_FMT_P010LE ? "main10" : "main");
        if (settings.BitrateKbps is null)
        {
            ReadOnlySpan<double> levels = (settings.Codec, lowPower) switch
            {
                (TranscodeVideoCodec.H264, true) => [18, 20, 22, 26, 29],
                (_, true) => [17, 19, 22, 27, 30],
                _ => [14, 16, 18, 21, 24]
            };
            // 帧率较高时软件编码会降低每帧的码率，ICQ 不会，加大数值才能保持在同一档。
            var highRate = context->framerate.num >= 40L * context->framerate.den;
            context->global_quality = (int)Math.Round(settings.ConstantQuality ?? levels[(int)settings.Quality] + (highRate ? 2 : 0));
        }
        else
        {
            context->rc_max_rate = context->bit_rate * 2;
            context->rc_buffer_size = (int)Math.Min(int.MaxValue, context->rc_max_rate);
        }
        context->max_b_frames = HardwareBFrames;
        context->flags |= AV_CODEC_FLAG_CLOSED_GOP;
        // 由 H.264 编码器写入隐藏字幕时驱动会偶发出错，HEVC 编码器则不写，都由 ClosedCaptionSei 写入。
        if (settings.Codec == TranscodeVideoCodec.H264)
            Set("a53cc", "0");
    }

    private void ConfigureAv1(AVFrame* first)
    {
        AttachHdr10(first);
        Set("preset", settings.Speed switch { TranscodeSpeed.Slow => "6", TranscodeSpeed.Fast => "10", _ => "8" });
        if (settings.BitrateKbps is null)
            Set("crf", Quality([20, 25, 30, 36, 42]));
        // 默认并行度随处理器核心数增加，并行度越高同时保存的画面越多，4K 时可达 5 GB 以上。它只影响速度，不影响画质。
        Set("svtav1-params", IsLargePicture ? "lp=3" : "lp=4");
    }

    /// <summary>在编码上下文中登记 HDR10 静态元数据，由 SVT-AV1 写入码流，并写入输出轨道。</summary>
    private void AttachHdr10(AVFrame* first)
    {
        ReadOnlySpan<AVFrameSideDataType> types =
            [AVFrameSideDataType.AV_FRAME_DATA_MASTERING_DISPLAY_METADATA, AVFrameSideDataType.AV_FRAME_DATA_CONTENT_LIGHT_LEVEL];
        foreach (var type in types)
            if (FF.av_frame_get_side_data(first, type) is var side && side != null)
                FFmpegException.Check(FF.av_frame_side_data_clone(&context->decoded_side_data, &context->nb_decoded_side_data, side, 0));
    }

    /// <summary>把编码器的参数写入输出轨道；没有进入码流的 HDR10 元数据与旋转信息从来源补上。</summary>
    public void Describe(AVStream* stream, AVCodecParameters* source)
    {
        FFmpegException.Check(FF.avcodec_parameters_from_context(stream->codecpar, context));
        if (IsHdr(context->color_trc))
        {
            new Hdr10Metadata(source, null).CopyTo(stream->codecpar);
            new Hdr10Metadata(context).CopyTo(stream->codecpar);
        }
        for (var i = 0; i < source->nb_coded_side_data; i++)
        {
            var side = source->coded_side_data[i];
            if (side.type != AVPacketSideDataType.AV_PKT_DATA_DISPLAYMATRIX)
                continue;
            var copy = FF.av_packet_side_data_new(&stream->codecpar->coded_side_data, &stream->codecpar->nb_coded_side_data,
                side.type, side.size, 0);
            if (copy == null)
                throw new OutOfMemoryException();
            new ReadOnlySpan<byte>(side.data, checked((int)side.size)).CopyTo(new Span<byte>(copy->data, (int)side.size));
        }
        stream->avg_frame_rate = stream->r_frame_rate = context->framerate;
        stream->sample_aspect_ratio = context->sample_aspect_ratio;
    }

    /// <summary>送入第 <paramref name="index"/> 个画面；<paramref name="frame"/> 为空时取出编码器中剩余的包。包的时间以帧间隔计。</summary>
    public void Send(Frame? frame, long index, TranscodedPacketHandler write)
    {
        AVFrame* raw = null;
        if (frame is not null)
        {
            raw = frame;
            raw->pts = index;
            raw->duration = 1;
            // 解码帧带有原来的画面类型，保留时编码器会照搬原来的 GOP 结构。
            raw->pict_type = AVPictureType.AV_PICTURE_TYPE_NONE;
            raw->flags &= ~FF.AV_FRAME_FLAG_KEY;
            if (DolbyVision)
                KeepDolbyVision(frame);
            if (settings.Codec == TranscodeVideoCodec.Hevc && ReadDynamicHdr(raw) is { Length: > 0 } hdr)
                dynamicHdr[index] = hdr;
            if (settings.Encoder == TranscodeVideoEncoder.Intel &&
                ClosedCaptionSei.Create(raw, settings.Codec == TranscodeVideoCodec.Hevc) is { Length: > 0 } captions)
                closedCaptions[index] = captions;
        }
        Check(FF.avcodec_send_frame(context, raw));
        AVPacket* packet = output;
        while (true)
        {
            var result = FF.avcodec_receive_packet(context, packet);
            if (result == FF.AVERROR_EAGAIN || result == FF.AVERROR_EOF)
                return;
            Check(result);
            try
            {
                if (IsHardware)
                    AlignDecodeTime(packet);
                colorDescription?.Restore(packet);
                if (dynamicHdr.Remove(packet->pts, out var hdr))
                    HevcDynamicHdrMetadata.Insert(packet, hdr);
                if (staticHdr.Length > 0 && (packet->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0)
                    HevcDynamicHdrMetadata.Insert(packet, staticHdr);
                if (closedCaptions.Remove(packet->pts, out var captions))
                    VideoBitstream.InsertBeforePicture(packet, captions, settings.Codec == TranscodeVideoCodec.Hevc);
                write(packet);
            }
            finally { FF.av_packet_unref(packet); }
        }
    }

    /// <summary>
    /// 显卡编码器按连续 B 帧的数量提前解码时间，多于实际需要。MP4 封装器会因此把画面的起点算早，与声音错开，
    /// 所以与软件编码一样只提前两帧，足以排好以 B 帧作参考的顺序；AV1 的包按显示顺序输出，不需要提前。
    /// </summary>
    private void AlignDecodeTime(AVPacket* packet)
    {
        decodeShift ??= Math.Max(0, packet->pts - packet->dts - (settings.Codec == TranscodeVideoCodec.Av1 ? 0 : 2));
        packet->dts = Math.Min(packet->pts, packet->dts + decodeShift.Value);
    }

    // 杜比视界输出的每一帧都必须带有元数据；来源损坏处缺少时沿用前一帧的。
    private void KeepDolbyVision(Frame frame)
    {
        AVFrame* raw = frame;
        if (FF.av_frame_get_side_data(raw, AVFrameSideDataType.AV_FRAME_DATA_DOVI_METADATA) != null)
        {
            lastDolbyVision.Unref();
            FFmpegException.Check(FF.av_frame_ref(lastDolbyVision, raw));
        }
        else if (FF.av_frame_get_side_data(lastDolbyVision, AVFrameSideDataType.AV_FRAME_DATA_DOVI_METADATA) is var side && side != null)
            FFmpegException.Check(FF.av_frame_side_data_clone(&raw->side_data, &raw->nb_side_data, side, 0));
    }

    private static byte[] ReadDynamicHdr(AVFrame* frame)
    {
        try
        {
            return HevcDynamicHdrMetadata.ReadFrame(frame, AVCodecID.AV_CODEC_ID_HEVC).ToArray();
        }
        catch (FrameAccurateExportException)
        {
            // 该帧的动态元数据损坏，没有原始消息可写。
            return [];
        }
    }

    private void Check(int result)
    {
        if (result < 0)
            throw new TranscodeException(IsHardware ? TranscodeError.HardwareEncoderFailed : TranscodeError.EncodeFailed,
                FFmpegException.FromErrorCode(result).Message);
    }

    private void Set(string name, string value)
    {
        var result = FF.av_opt_set(context->priv_data, name, value, 0);
        if (result < 0)
            throw new TranscodeException(OpenError,
                $"{name}={value}: {FFmpegException.FromErrorCode(result).Message}");
    }

    public void Dispose()
    {
        output.Dispose();
        lastDolbyVision.Dispose();
        if (context != null)
        {
            var raw = context;
            FF.avcodec_free_context(&raw);
            context = null;
        }
    }
}
