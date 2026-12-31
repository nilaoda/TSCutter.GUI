using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Media.Colors;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Transcoding;

/// <summary>整段转码用的视频编码器，软件或显卡编码：带 B 帧与预读，按画质档位或平均码率编码，输出恒定帧率。</summary>
internal sealed unsafe class VideoTranscodeEncoder : IDisposable
{
    private const int HardwareBFrames = 3;
    private const int AV_CODEC_FLAG_CLOSED_GOP = 1 << 31;
    private const int AV_CODEC_FLAG_QSCALE = 1 << 1;
    private const int FF_QP2LAMBDA = 118;
    private const int AV_CODEC_FLAG_INTERLACED_DCT = 1 << 18;
    private const int AV_CODEC_FLAG_INTERLACED_ME = 1 << 29;

    private readonly VideoTranscodeSettings settings;
    private readonly Packet output = new();
    private readonly Dictionary<long, byte[]> dynamicHdr = [];
    private readonly Dictionary<long, byte[]> closedCaptions = [];
    private readonly Dictionary<long, byte[]> dolbyVisionRpus = [];
    private readonly Frame lastDolbyVision = new();
    private byte[] lastDolbyVisionRpu = [];
    private AVCodecContext* context;
    private VaapiFrameUploader? uploader;
    private EncodedColorDescription? colorDescription;
    private long? decodeShift;
    private byte[] staticHdr = [];
    private VideoTranscodePass? pass;
    private nint statisticsText;

    private VideoTranscodeEncoder(VideoTranscodeSettings settings) => this.settings = settings;

    /// <summary>编码结果保留了杜比视界。</summary>
    public bool DolbyVision { get; private set; }

    /// <summary>显卡编码保留杜比视界时输出的配置记录，见 <see cref="DolbyVisionRpuTransfer"/>；其他情况为空。</summary>
    public byte[] DolbyVisionConfigurationRecord { get; private set; } = [];

    public static bool IsHdr(AVColorTransferCharacteristic transfer) =>
        transfer is AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084 or AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67;

    /// <summary>来源的杜比视界可以在编码后保留；只能输出为 HEVC。</summary>
    public static bool CanKeepDolbyVision(VideoTranscodeSettings settings, AVFrame* first, AVCodecParameters* source)
    {
        var metadata = FF.av_frame_get_side_data(first, AVFrameSideDataType.AV_FRAME_DATA_DOVI_METADATA);
        // 显卡编码写回来源的元数据，只有 HEVC 来源带有这种写法。
        return settings.Codec == TranscodeVideoCodec.Hevc && metadata != null &&
               (settings.Encoder == TranscodeVideoEncoder.Software || source->codec_id == AVCodecID.AV_CODEC_ID_HEVC) &&
               (settings.BitDepth != TranscodeBitDepth.Eight || IsHdr(Transfer(first, source)) || NeedsDolbyVision(source)) &&
               FrameAccurateVideoEncoder.DolbyVisionConfiguration(source) switch
               {
                   { } record => record is { Profile: 5 or 8, EnhancementLayer: false },
                   null => IsHdr(Transfer(first, source)) && DolbyVisionMetadata.IsProfile8Rpu(metadata)
               };
    }

    /// <summary>基础层没有兼容格式，去掉杜比视界后颜色错误。</summary>
    public static bool NeedsDolbyVision(AVCodecParameters* source) =>
        FrameAccurateVideoEncoder.DolbyVisionConfiguration(source) is { Compatibility: 0, EnhancementLayer: false };

    /// <summary>编码器中与 <paramref name="speed"/> 对应的预设。</summary>
    public static string PresetName(TranscodeVideoEncoder encoder, TranscodeVideoCodec codec, TranscodeSpeed speed)
    {
        ReadOnlySpan<string> names = (encoder, codec) switch
        {
            (TranscodeVideoEncoder.Nvidia, _) => ["p7", "p6", "p5", "p3", "p1"],
            (TranscodeVideoEncoder.Intel, _) => ["veryslow", "slower", "medium", "faster", "veryfast"],
            (TranscodeVideoEncoder.Amd, _) => ["quality", "quality", "balanced", "speed", "speed"],
            (TranscodeVideoEncoder.Apple, _) => ["quality", "quality", "quality", "speed", "speed"],
            (_, TranscodeVideoCodec.H264) => ["veryslow", "slow", "medium", "veryfast", "superfast"],
            (_, TranscodeVideoCodec.Hevc) => ["slower", "slow", "medium", "fast", "superfast"],
            _ => ["4", "6", "8", "10", "12"]
        };
        return names[(int)speed];
    }

    /// <summary>编码器接受的 4:2:0 像素格式。</summary>
    public static AVPixelFormat PixelFormat(TranscodeVideoEncoder encoder, bool tenBit) => !tenBit
        ? encoder is TranscodeVideoEncoder.Intel or TranscodeVideoEncoder.Amd or TranscodeVideoEncoder.Apple
            ? AVPixelFormat.AV_PIX_FMT_NV12 : AVPixelFormat.AV_PIX_FMT_YUV420P
        : encoder == TranscodeVideoEncoder.Software ? AVPixelFormat.AV_PIX_FMT_YUV420P10LE : AVPixelFormat.AV_PIX_FMT_P010LE;

    /// <param name="settings">编码器须已确定，不能是 <see cref="TranscodeVideoEncoder.Automatic"/>。</param>
    /// <param name="first">处理后的首个画面，编码器的颜色描述与 HDR 元数据以它为准，缺少的取来源的流参数。</param>
    /// <param name="interlaced">来源画面的场序；画面已是逐行时为 PROGRESSIVE。</param>
    /// <param name="globalHeader">封装要求参数集存放在文件头中。</param>
    /// <param name="pass">软件编码两遍中的一遍；只编码一遍时为空。</param>
    public static VideoTranscodeEncoder Open(VideoTranscodeSettings settings, AVFrame* first, AVCodecParameters* source,
        AVRational rate, AVFieldOrder interlaced, bool globalHeader, VideoTranscodePass? pass = null)
    {
        // 较早的显卡支持的功能较少，换用下一组设置再试。
        var attempts = settings.Encoder switch
        {
            TranscodeVideoEncoder.Nvidia => 3,
            TranscodeVideoEncoder.Amd when OperatingSystem.IsLinux() => 1,
            TranscodeVideoEncoder.Intel or TranscodeVideoEncoder.Amd => 2,
            _ => 1
        };
        for (var attempt = 0;; attempt++)
        {
            try
            {
                return Open(settings, first, source, rate, interlaced, globalHeader, attempt, pass);
            }
            catch (TranscodeException exception) when (exception.Code == TranscodeError.HardwareEncoderFailed && attempt + 1 < attempts) { }
        }
    }

    /// <param name="attempt">显卡编码时使用第几组设置，从 0 开始。</param>
    private static VideoTranscodeEncoder Open(VideoTranscodeSettings settings, AVFrame* first, AVCodecParameters* source,
        AVRational rate, AVFieldOrder interlaced, bool globalHeader, int attempt, VideoTranscodePass? pass)
    {
        var name = (settings.Encoder, settings.Codec) switch
        {
            (TranscodeVideoEncoder.Nvidia, TranscodeVideoCodec.H264) => "h264_nvenc",
            (TranscodeVideoEncoder.Nvidia, TranscodeVideoCodec.Hevc) => "hevc_nvenc",
            (TranscodeVideoEncoder.Nvidia, _) => "av1_nvenc",
            (TranscodeVideoEncoder.Intel, TranscodeVideoCodec.H264) => "h264_qsv",
            (TranscodeVideoEncoder.Intel, TranscodeVideoCodec.Hevc) => "hevc_qsv",
            (TranscodeVideoEncoder.Intel, _) => "av1_qsv",
            (TranscodeVideoEncoder.Amd, TranscodeVideoCodec.H264) when OperatingSystem.IsLinux() => "h264_vaapi",
            (TranscodeVideoEncoder.Amd, TranscodeVideoCodec.Hevc) when OperatingSystem.IsLinux() => "hevc_vaapi",
            (TranscodeVideoEncoder.Amd, _) when OperatingSystem.IsLinux() => "av1_vaapi",
            (TranscodeVideoEncoder.Amd, TranscodeVideoCodec.H264) => "h264_amf",
            (TranscodeVideoEncoder.Amd, TranscodeVideoCodec.Hevc) => "hevc_amf",
            (TranscodeVideoEncoder.Amd, _) => "av1_amf",
            (TranscodeVideoEncoder.Apple, TranscodeVideoCodec.H264) => "h264_videotoolbox",
            (TranscodeVideoEncoder.Apple, TranscodeVideoCodec.Hevc) => "hevc_videotoolbox",
            (TranscodeVideoEncoder.Apple, _) => "av1_videotoolbox",
            (_, TranscodeVideoCodec.H264) => "libx264",
            (_, TranscodeVideoCodec.Hevc) => "libx265",
            _ => "libsvtav1"
        };
        var encoder = new VideoTranscodeEncoder(settings) { pass = pass };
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
            context->gop_size = Math.Max(1, (int)Math.Round((double)rate.num / rate.den * settings.KeyFrameSeconds));
            context->thread_count = 0;
            if (globalHeader)
                context->flags |= FF.AV_CODEC_FLAG_GLOBAL_HEADER;
            if (settings.BitrateKbps is { } bitrate)
                context->bit_rate = bitrate * 1000L;
            if (settings.MaximumBitrateKbps is { } maximum)
            {
                context->rc_max_rate = Math.Max(maximum * 1000L, context->bit_rate);
                context->rc_buffer_size = (int)Math.Min(int.MaxValue, context->rc_max_rate);
            }
            encoder.ConfigureDolbyVision(first, source);
            if (encoder.IsHardware && settings.Codec == TranscodeVideoCodec.H264 && interlaced != AVFieldOrder.AV_FIELD_PROGRESSIVE)
                throw new TranscodeException(encoder.OpenError, $"{name}: interlaced");
            switch (settings.Encoder, settings.Codec)
            {
                case (TranscodeVideoEncoder.Nvidia, _): encoder.ConfigureNvenc(first, attempt); break;
                case (TranscodeVideoEncoder.Intel, _): encoder.ConfigureQsv(attempt); break;
                case (TranscodeVideoEncoder.Amd, _) when OperatingSystem.IsLinux(): encoder.ConfigureVaapi(name); break;
                case (TranscodeVideoEncoder.Amd, _): encoder.ConfigureAmf(attempt); break;
                case (TranscodeVideoEncoder.Apple, _): encoder.ConfigureVideoToolbox(); break;
                case (_, TranscodeVideoCodec.H264): encoder.ConfigureH264(interlaced); break;
                case (_, TranscodeVideoCodec.Hevc): encoder.ConfigureHevc(new Hdr10Metadata(source, first)); break;
                default: encoder.ConfigureAv1(first); break;
            }
            encoder.ConfigurePass();
            var result = encoder.OpenContext(codec);
            if (result < 0)
                throw new TranscodeException(encoder.OpenError, $"{name}: {FFmpegException.FromErrorCode(result).Message}");
            if (encoder.IsHardware && IsHdr(context->color_trc) &&
                (settings.Codec == TranscodeVideoCodec.Hevc || settings.Encoder != TranscodeVideoEncoder.Nvidia))
            {
                // 编码器打开后再登记，供写入输出轨道；Intel 以外的 HEVC 编码器不一定把这些元数据写入码流，由这里补进关键帧，内容相同的重复消息不影响播放。
                encoder.AttachHdr10(first);
                if (settings.Codec == TranscodeVideoCodec.Hevc && settings.Encoder != TranscodeVideoEncoder.Intel)
                    encoder.staticHdr = new Hdr10Metadata(source, first).HevcSei();
            }
            if (FrameAccurateVideoEncoder.DolbyVisionConfiguration(source) is { Profile: 5 } && encoder is { DolbyVision: true, IsHardware: false })
                encoder.colorDescription = EncodedColorDescription.Create(context);
            if (settings.Encoder == TranscodeVideoEncoder.Apple && settings.Codec == TranscodeVideoCodec.H264)
                VideoToolboxBitstream.AddFrameRate(context);
            return encoder;
        }
        catch
        {
            encoder.Dispose();
            throw;
        }
    }

    private int OpenContext(AVCodec* codec)
    {
        using var turn = settings.Encoder == TranscodeVideoEncoder.Intel ? IntelDriverGate.EnterEncoder() : default;
        return FF.avcodec_open2(context, codec, null);
    }

    private void FreeContext()
    {
        using var turn = settings.Encoder == TranscodeVideoEncoder.Intel ? IntelDriverGate.EnterEncoder() : default;
        fixed (AVCodecContext** raw = &context)
            FF.avcodec_free_context(raw);
    }

    public static AVColorTransferCharacteristic Transfer(AVFrame* frame, AVCodecParameters* source) =>
        frame->color_trc != AVColorTransferCharacteristic.AVCOL_TRC_UNSPECIFIED ? frame->color_trc : source->color_trc;

    /// <summary>
    /// 支持单层的 Profile 5 与 8，其他配置只输出兼容的基础层。软件编码由 x265 按每帧的元数据重新生成，显卡编码写回来源的元数据。
    /// 基础层没有兼容格式时，去掉元数据会使颜色完全错误，不能按其他编码输出。
    /// </summary>
    private void ConfigureDolbyVision(AVFrame* first, AVCodecParameters* source)
    {
        var metadata = FF.av_frame_get_side_data(first, AVFrameSideDataType.AV_FRAME_DATA_DOVI_METADATA);
        DolbyVision = CanKeepDolbyVision(settings, first, source);
        if (!DolbyVision && NeedsDolbyVision(source))
            throw new TranscodeException(TranscodeError.DolbyVisionBaseLayerIncompatible);
        if (!DolbyVision)
            return;
        if (IsHardware)
        {
            DolbyVisionConfigurationRecord = DolbyVisionRpuTransfer.CreateRecord(FrameAccurateVideoEncoder.DolbyVisionConfiguration(source),
                context->color_trc, context->width, context->height, context->framerate);
            return;
        }
        Set("dolbyvision", "1");
        FFmpegException.Check(FF.av_frame_side_data_clone(&context->decoded_side_data, &context->nb_decoded_side_data, metadata, 0));
    }

    // x264 与 x265 从文件读写统计；SVT-AV1 的统计由编码上下文传递。
    private void ConfigurePass()
    {
        if (pass is null)
            return;
        context->flags |= pass.IsFirst ? ffmpeg.AV_CODEC_FLAG_PASS1 : ffmpeg.AV_CODEC_FLAG_PASS2;
        if (settings.Codec != TranscodeVideoCodec.Av1)
            Set(settings.Codec == TranscodeVideoCodec.H264 ? "stats" : "x265-stats", pass.Statistics.FilePath);
        else if (!pass.IsFirst)
            context->stats_in = (byte*)(statisticsText = Marshal.StringToCoTaskMemUTF8(pass.Statistics.Text));
    }

    /// <summary>第一遍取出全部的包之后，保存编码上下文中的统计；其他情况不做任何事。</summary>
    public void CompleteFirstPass()
    {
        if (pass is { IsFirst: true } && settings.Codec == TranscodeVideoCodec.Av1)
            pass.Statistics.Text = Marshal.PtrToStringUTF8((nint)context->stats_out) ??
                                   throw new TranscodeException(TranscodeError.EncodeFailed, "no first pass statistics");
    }

    private void SetPreset() => Set("preset", PresetName(settings.Encoder, settings.Codec, settings.Speed));

    private void SetTune()
    {
        if (settings.Tune != TranscodeTune.None)
            Set("tune", settings.Tune switch { TranscodeTune.Film => "film", TranscodeTune.Animation => "animation", _ => "grain" });
    }

    private bool IsHardware => settings.Encoder != TranscodeVideoEncoder.Software;

    private TranscodeError OpenError => IsHardware ? TranscodeError.HardwareEncoderFailed : TranscodeError.EncoderUnavailable;

    private bool IsLargePicture => (long)context->width * context->height > 1920 * 1088;

    private string Quality(ReadOnlySpan<double> levels) =>
        (settings.ConstantQuality ?? levels[(int)settings.Quality]).ToString("0.##", CultureInfo.InvariantCulture);

    private void ConfigureH264(AVFieldOrder interlaced)
    {
        SetPreset();
        SetTune();
        Set("profile", context->pix_fmt == AVPixelFormat.AV_PIX_FMT_YUV420P10LE ? "high10" : "high");
        if (settings.BitrateKbps is null)
            Set("crf", Quality([16, 18, 20, 23, 26]));
        var parameters = "force-cfr=1";
        // 默认按处理器核心数并行，每个线程都保存整帧，4K 时可达 5 GB 以上。
        if (IsLargePicture)
            parameters += string.Create(CultureInfo.InvariantCulture, $":threads={Math.Min(16, Environment.ProcessorCount * 3 / 2)}");
        // 较快的预设本来就预读得更少。
        if (IsLargePicture && settings.Speed <= TranscodeSpeed.Balanced)
            parameters += ":rc-lookahead=25";
        // 这一预设的参考帧多达 16 个，超出播放设备的能力，也占用大量内存。
        if (settings.Speed == TranscodeSpeed.Slowest)
            parameters += ":ref=5";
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
        SetPreset();
        SetTune();
        Set("profile", context->pix_fmt == AVPixelFormat.AV_PIX_FMT_YUV420P10LE ? "main10" : "main");
        if (settings.BitrateKbps is null)
            Set("crf", Quality([16, 18, 21, 24, 27]));
        var parameters = "log-level=error:info=0:open-gop=0";
        // 预读和并行编码的画面都要整帧保存；x265 申请不到内存时会直接崩溃，4K 时限制这两项。
        if (IsLargePicture)
            parameters += ":frame-threads=3:rc-lookahead=15";
        // 杜比视界要求声明码率缓冲；没有指定最大码率时取级别 5.1 High tier 的上限，不影响画质。
        if (DolbyVision && settings.MaximumBitrateKbps is null)
            parameters += string.Create(CultureInfo.InvariantCulture,
                $":vbv-maxrate={Math.Max(160_000, settings.BitrateKbps ?? 0)}:vbv-bufsize={Math.Max(160_000, settings.BitrateKbps ?? 0)}");
        // 第一遍只需要统计，按较快的设置分析。
        if (pass is not null)
            parameters += ":slow-firstpass=0";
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
        SetPreset();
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
        if (settings.MaximumBitrateKbps is null)
        {
            var ceiling = Math.Max(IsLargePicture ? 100_000_000L : 40_000_000L, context->bit_rate * 2);
            context->rc_max_rate = ceiling;
            context->rc_buffer_size = (int)Math.Min(int.MaxValue, ceiling);
        }
        if (settings.UsesTwoPass)
            Set("multipass", "fullres");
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
        var lowPower = attempt == 0;
        Set("low_power", lowPower ? "1" : "0");
        SetPreset();
        Set("profile", settings.Codec == TranscodeVideoCodec.H264 ? "high"
            : settings.Codec == TranscodeVideoCodec.Hevc && context->pix_fmt == AVPixelFormat.AV_PIX_FMT_P010LE ? "main10" : "main");
        if (settings.BitrateKbps is null)
        {
            ReadOnlySpan<double> levels = (settings.Codec, lowPower) switch
            {
                (TranscodeVideoCodec.H264, true) => [18, 20, 22, 26, 29],
                // 估计值，没有支持 AV1 编码的显卡可以校准。
                (TranscodeVideoCodec.Av1, _) => [20, 23, 26, 30, 34],
                (_, true) => [17, 19, 22, 27, 30],
                _ => [14, 16, 18, 21, 24]
            };
            // 帧率较高时软件编码会降低每帧的码率，ICQ 不会，加大数值才能保持在同一档。
            var highRate = context->framerate.num >= 40L * context->framerate.den;
            context->global_quality = (int)Math.Round(settings.ConstantQuality ?? levels[(int)settings.Quality] + (highRate ? 2 : 0));
        }
        else
            LimitPeaks();
        context->max_b_frames = HardwareBFrames;
        context->flags |= AV_CODEC_FLAG_CLOSED_GOP;
    }

    // 没有指定最大码率时，按平均码率编码的峰值取它的两倍。
    private void LimitPeaks()
    {
        if (settings.MaximumBitrateKbps is not null)
            return;
        context->rc_max_rate = context->bit_rate * 2;
        context->rc_buffer_size = (int)Math.Min(int.MaxValue, context->rc_max_rate);
    }

    /// <summary>
    /// AMD 显卡编码。使用各代显卡都支持的固定 QP，各档为估计值，没有真实显卡可以校准。
    /// 较早的显卡没有 H.264 的 B 帧，去掉后再试。
    /// </summary>
    private void ConfigureAmf(int attempt)
    {
        Set("usage", "transcoding");
        Set("quality", PresetName(settings.Encoder, settings.Codec, settings.Speed));
        var tenBit = context->pix_fmt == AVPixelFormat.AV_PIX_FMT_P010LE;
        Set("profile", settings.Codec == TranscodeVideoCodec.H264 ? "high"
            : settings.Codec == TranscodeVideoCodec.Hevc && tenBit ? "main10" : "main");
        if (settings.BitrateKbps is null)
        {
            var quality = AmdQp().ToString(CultureInfo.InvariantCulture);
            Set("rc", "cqp");
            Set("qp_i", quality);
            Set("qp_p", quality);
            // HEVC 编码没有 B 帧。
            if (settings.Codec != TranscodeVideoCodec.Hevc)
                Set("qp_b", quality);
        }
        else
        {
            Set("rc", "vbr_peak");
            LimitPeaks();
        }
        context->max_b_frames = settings.Codec == TranscodeVideoCodec.H264 && attempt == 0 ? HardwareBFrames : 0;
    }

    // AV1 的 QP 范围是 0 到 255，其他编码是 0 到 51。
    private int AmdQp()
    {
        ReadOnlySpan<double> levels = settings.Codec switch
        {
            TranscodeVideoCodec.H264 => [18, 20, 22, 25, 28],
            TranscodeVideoCodec.Hevc => [19, 21, 23, 27, 30],
            _ => [70, 90, 110, 140, 170]
        };
        return (int)Math.Round(settings.ConstantQuality ?? levels[(int)settings.Quality]);
    }

    /// <summary>Linux 上的 AMD 显卡编码，经 VAAPI 使用系统的显卡驱动，各档 QP 与 <see cref="ConfigureAmf"/> 相同。</summary>
    private void ConfigureVaapi(string name)
    {
        Set("profile", settings.Codec == TranscodeVideoCodec.H264 ? "high"
            : settings.Codec == TranscodeVideoCodec.Hevc && context->pix_fmt == AVPixelFormat.AV_PIX_FMT_P010LE ? "main10" : "main");
        // HDR10 元数据由 staticHdr 写入每个关键帧，编码器不再重复写。
        if (settings.Codec == TranscodeVideoCodec.Hevc)
            Set("sei", "0");
        // AMD 驱动的取值：0 最快，1 为默认，5 为画质优先。
        context->compression_level = PresetName(settings.Encoder, settings.Codec, settings.Speed) switch { "quality" => 5, "speed" => 0, _ => 1 };
        if (settings.BitrateKbps is null)
        {
            // 以 QSCALE 方式指定时固定使用 CQP，关键帧与其他画面的 QP 相同。
            context->flags |= AV_CODEC_FLAG_QSCALE;
            context->global_quality = AmdQp() * FF_QP2LAMBDA;
            context->i_quant_factor = 1;
            context->i_quant_offset = 0;
        }
        else
        {
            Set("rc_mode", "VBR");
            LimitPeaks();
        }
        // 有的 VAAPI 驱动编码 B 帧时不报错，画面却是坏的。
        context->max_b_frames = 0;
        try
        {
            uploader = new VaapiFrameUploader(context);
        }
        catch (FFmpegException exception)
        {
            throw new TranscodeException(TranscodeError.HardwareEncoderFailed, $"{name}: {exception.Message}");
        }
    }

    /// <summary>
    /// Apple 芯片编码。画质数值为 1 到 100，越大画质越高，与其他编码器相反；各档与软件编码的同一档画质相当，
    /// 50/60 帧时各档相应降低 13。Intel 处理器的 Mac 不能按画质编码，打开时报错。
    /// </summary>
    private void ConfigureVideoToolbox()
    {
        Set("prio_speed", PresetName(settings.Encoder, settings.Codec, settings.Speed) == "speed" ? "1" : "0");
        Set("profile", settings.Codec == TranscodeVideoCodec.H264 ? "high"
            : context->pix_fmt == AVPixelFormat.AV_PIX_FMT_P010LE ? "main10" : "main");
        if (settings.BitrateKbps is null)
        {
            ReadOnlySpan<double> levels = [81, 77, 71, 64, 57];
            var highRate = context->framerate.num >= 40L * context->framerate.den;
            var quality = settings.ConstantQuality ?? (levels[(int)settings.Quality] - (highRate ? 13 : 0));
            // 以 QSCALE 方式指定时，编码器先确认本机能按画质编码；数值按 QP 的单位换算。
            context->flags |= AV_CODEC_FLAG_QSCALE;
            context->global_quality = (int)Math.Round(quality * FF_QP2LAMBDA);
        }
        else
            LimitPeaks();
        context->max_b_frames = HardwareBFrames;
        context->flags |= AV_CODEC_FLAG_CLOSED_GOP;
    }

    private void ConfigureAv1(AVFrame* first)
    {
        AttachHdr10(first);
        SetPreset();
        if (settings.BitrateKbps is null)
            Set("crf", Quality([20, 25, 30, 36, 42]));
        // 默认并行度随处理器核心数增加，并行度越高同时保存的画面越多，4K 时可达 5 GB 以上。它只影响速度，不影响画质。
        Set("svtav1-params", !IsLargePicture ? "lp=4" : settings.Speed == TranscodeSpeed.Slowest ? "lp=2" : "lp=3");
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
        // 画面在显存中时，编码上下文的格式不是画面本身的像素格式。
        if (context->hw_frames_ctx != null)
            stream->codecpar->format = (int)((AVHWFramesContext*)context->hw_frames_ctx->data)->sw_format;
        if (IsHdr(context->color_trc))
        {
            new Hdr10Metadata(source, null).CopyTo(stream->codecpar);
            new Hdr10Metadata(context).CopyTo(stream->codecpar);
        }
        if (DolbyVisionConfigurationRecord.Length > 0)
            DolbyVisionRpuTransfer.WriteRecord(stream->codecpar, DolbyVisionConfigurationRecord);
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
    /// <param name="captions">这个画面附带的隐藏字幕。</param>
    public void Send(Frame? frame, long index, ReadOnlySpan<byte> captions, TranscodedPacketHandler write)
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
            if (DolbyVisionConfigurationRecord.Length > 0)
            {
                // 每一帧都必须带有元数据；来源损坏处缺少时沿用前一帧的。
                if (DolbyVisionRpuTransfer.Read(raw) is { IsEmpty: false } rpu)
                    lastDolbyVisionRpu = rpu.ToArray();
                if (lastDolbyVisionRpu.Length > 0)
                    dolbyVisionRpus[index] = lastDolbyVisionRpu;
            }
            else if (DolbyVision)
                KeepDolbyVision(frame);
            if (settings.Codec == TranscodeVideoCodec.Hevc && ReadDynamicHdr(raw) is { Length: > 0 } hdr)
                dynamicHdr[index] = hdr;
            // 字幕由这里写入，不留在画面上：Intel 的 H.264 编码器写字幕时驱动会偶发出错，其他编码器有的不写，有的漏写。
            FF.av_frame_remove_side_data(raw, AVFrameSideDataType.AV_FRAME_DATA_A53_CC);
            if (ClosedCaptionMetadata.Create(captions, context->codec_id) is { Length: > 0 } unit)
                closedCaptions[index] = unit;
        }
        if (raw != null && uploader is not null)
            Check(uploader.Upload(ref raw));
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
                if (settings.Encoder == TranscodeVideoEncoder.Apple)
                {
                    if (settings.Codec == TranscodeVideoCodec.Hevc)
                        VideoToolboxBitstream.RemoveDolbyVision(packet);
                    else
                        VideoToolboxBitstream.AddFrameRate(packet, context->framerate);
                }
                colorDescription?.Restore(packet);
                if (dynamicHdr.Remove(packet->pts, out var hdr))
                    HevcDynamicHdrMetadata.Insert(packet, hdr);
                if (staticHdr.Length > 0 && (packet->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0)
                    HevcDynamicHdrMetadata.Insert(packet, staticHdr);
                if (closedCaptions.Remove(packet->pts, out var unit))
                    ClosedCaptionMetadata.Insert(packet, unit, context->codec_id);
                if (dolbyVisionRpus.Remove(packet->pts, out var rpu))
                    DolbyVisionRpuTransfer.Append(packet, rpu);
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
        decodeShift ??= settings is { Encoder: TranscodeVideoEncoder.Apple, Codec: TranscodeVideoCodec.H264 }
            // VideoToolbox 的 H.264 只提前一帧，B 帧会出现 DTS 晚于 PTS，需要再提前一帧。
            ? packet->pts - packet->dts - 2
            : Math.Max(0, packet->pts - packet->dts - (settings.Codec == TranscodeVideoCodec.Av1 ? 0 : 2));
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
        uploader?.Dispose();
        if (context != null)
            FreeContext();
        Marshal.FreeCoTaskMem(statisticsText);
        statisticsText = 0;
    }
}
