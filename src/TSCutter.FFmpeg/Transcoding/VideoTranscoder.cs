using System;
using System.Linq;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Media.Colors;
using TSCutter.FFmpeg.Muxing;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Transcoding;

/// <summary>
/// 视频轨转码：软件解码，按需去隔行、缩放，排成恒定帧率后编码。打开时先另行解码来源的少量画面，
/// 确定帧率、是否隔行与输出规格，因此写文件头之前编码器已经就绪。
/// </summary>
internal sealed unsafe class VideoTranscoder : ITrackTranscoder
{
    // 解码器按画面并行时每个线程都保存整帧，线程过多只增加内存。
    private const int DecoderThreads = 8;

    private readonly AVStream* source;
    private readonly CancellationToken token;
    private readonly AVRational rate;
    private readonly long frameTicks;
    private readonly int lengthSize;
    private readonly TranscodePictureFormat format;
    private readonly Frame decoded = new();
    private readonly Packet hdrPacket = new();
    private readonly ClosedCaptionQueue closedCaptions = new();
    private DolbyVisionRpuTransfer? dolbyVision;
    private CodecContext? decoder;
    private VideoTranscodeFilter? filter;
    private ConstantFrameRateStage? stage;
    private VideoTranscodeEncoder? encoder;
    private TwoPassStatistics? statistics;
    private TranscodedPacketHandler? write;
    private AVRational outputTimeBase;
    private long delta;
    private long lastTime = FF.AV_NOPTS_VALUE;
    // 当前段的起点；没有分段时不限制。
    private long rangeStart = long.MinValue;
    private bool drained;

    /// <param name="stream">来源轨道，在转码期间保持有效。</param>
    /// <param name="analyze">
    /// 需要两遍编码时调用一次，按给定的设置完成第一遍并返回统计；用不到时不调用。
    /// </param>
    /// <param name="firstPass">不为空时只做第一遍：统计写入其中，编码的画面没有用处。</param>
    /// <param name="plan">只输出来源中的几段时为各段的位置，规格由首段确定。</param>
    public VideoTranscoder(string path, AVStream* stream, VideoTranscodeSettings settings, string container, CancellationToken token,
        Func<VideoTranscodeSettings, TwoPassStatistics>? analyze = null, TwoPassStatistics? firstPass = null, MediaRangePlan? plan = null)
    {
        source = stream;
        this.token = token;
        try
        {
            using var probe = VideoTranscodeProbe.Run(path, stream->index, token, plan);
            AVFrame* first = probe.First;
            var hdr = VideoTranscodeEncoder.IsHdr(VideoTranscodeEncoder.Transfer(first, stream->codecpar));
            if (hdr && settings.Codec == TranscodeVideoCodec.H264)
                throw new TranscodeException(TranscodeError.HdrRequiresTenBit);
            if (!settings.IsSupportedBy(settings.Encoder))
                throw new TranscodeException(settings.Encoder is TranscodeVideoEncoder.Automatic or TranscodeVideoEncoder.Software
                    ? TranscodeError.EncoderUnavailable : TranscodeError.HardwareEncoderFailed, "unsupported settings");
            var deinterlace = settings.Deinterlace && probe.Interlaced;
            rate = settings.FrameRate is { } chosen
                ? VideoTranscodeProbe.Standard(chosen, 0.0005) ?? new() { num = (int)Math.Round(chosen * 1000), den = 1000 }
                : deinterlace ? Double(probe.FrameRate) : probe.FrameRate;
            frameTicks = MediaTime.Rescale(1, new AVRational { num = probe.FrameRate.den, den = probe.FrameRate.num }, stream->time_base);
            var depth = FF.av_pix_fmt_desc_get((AVPixelFormat)first->format)->comp[0].depth;
            // 杜比视界 5 的流参数可能没有写明 HDR，同样需要 10 位。
            var tenBit = hdr || VideoTranscodeEncoder.NeedsDolbyVision(stream->codecpar) || settings.BitDepth == TranscodeBitDepth.Ten ||
                         settings.BitDepth == TranscodeBitDepth.Automatic && depth > 8 && settings.Codec != TranscodeVideoCodec.H264;
            format = TranscodePictureFormat.Create(first->width, first->height, first->sample_aspect_ratio, settings.MaximumHeight,
                VideoTranscodeEncoder.PixelFormat(TranscodeVideoEncoder.Software, tenBit));
            // H.264 按隔行方式编码才能保持场结构；改变高度后两场已不再对应原来的行。
            var fieldOrder = probe.Interlaced && !settings.Deinterlace && format.Height == first->height
                ? probe.FieldOrder : AVFieldOrder.AV_FIELD_PROGRESSIVE;
            var globalHeader = container != "ts";
            var choices = settings.Encoder switch
            {
                TranscodeVideoEncoder.Automatic when stream->codecpar->codec_id != AVCodecID.AV_CODEC_ID_HEVC && VideoTranscodeEncoder.CanKeepDolbyVision(
                    settings with { Encoder = TranscodeVideoEncoder.Software }, first, stream->codecpar) => [TranscodeVideoEncoder.Software],
                TranscodeVideoEncoder.Automatic => AutomaticEncoders(settings),
                _ => [settings.Encoder]
            };
            foreach (var choice in choices)
            {
                format = format with { PixelFormat = VideoTranscodeEncoder.PixelFormat(choice, tenBit) };
                try
                {
                    var actual = settings with { Encoder = choice };
                    if (choice == TranscodeVideoEncoder.Software && settings.UsesTwoPass && firstPass is null)
                        statistics = analyze?.Invoke(actual);
                    encoder = OpenEncoder(actual, probe.First, deinterlace, fieldOrder, globalHeader,
                        (firstPass ?? statistics) is { } data ? new VideoTranscodePass(data, firstPass is not null) : null);
                    Encoder = choice;
                    break;
                }
                catch (TranscodeException exception) when (settings.Encoder == TranscodeVideoEncoder.Automatic &&
                    exception.Code == TranscodeError.HardwareEncoderFailed)
                {
                }
            }
            if (stream->codecpar->codec_id == AVCodecID.AV_CODEC_ID_HEVC)
                lengthSize = VideoBitstream.ReadParameterSets(
                    new ReadOnlySpan<byte>(stream->codecpar->extradata, stream->codecpar->extradata_size), true, []);
            if (encoder!.DolbyVisionConfigurationRecord is { Length: > 0 } record)
                dolbyVision = new DolbyVisionRpuTransfer(lengthSize, record);
            decoder = OpenDecoder(stream);
            stage = new ConstantFrameRateStage(rate, Encode);
            filter = new VideoTranscodeFilter(format, deinterlace, stream->time_base, stage.Push);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>自动选择时依次尝试的编码器，不含不支持这些设置的显卡，最后一个是软件编码。</summary>
    internal static TranscodeVideoEncoder[] AutomaticEncoders(VideoTranscodeSettings settings) =>
    [
        .. new[] { TranscodeVideoEncoder.Nvidia, TranscodeVideoEncoder.Intel, TranscodeVideoEncoder.Apple }
            .Where(encoder => settings.IsSupportedBy(encoder) && !HardwareEncoderSupport.IsExperimentalEncoder(encoder, settings.Codec) &&
                              // Apple 芯片的画质数值越大画质越高，不能套用按其他编码器填写的数值。
                              (encoder != TranscodeVideoEncoder.Apple || settings.ConstantQuality is null)),
        TranscodeVideoEncoder.Software
    ];

    private static AVRational Double(AVRational value) => value.den % 2 == 0
        ? new() { num = value.num, den = value.den / 2 } : new() { num = checked(value.num * 2), den = value.den };

    /// <summary>用经过相同处理的首个画面打开编码器，像素格式与颜色描述与之后送入的画面一致。</summary>
    private VideoTranscodeEncoder OpenEncoder(VideoTranscodeSettings settings, Frame first, bool deinterlace, AVFieldOrder fieldOrder,
        bool globalHeader, VideoTranscodePass? pass)
    {
        VideoTranscodeEncoder? opened = null;
        using var sample = new VideoTranscodeFilter(format, deinterlace, source->time_base, (frame, _, _) =>
            opened ??= VideoTranscodeEncoder.Open(settings, frame, source->codecpar, rate, fieldOrder, globalHeader, pass));
        try
        {
            sample.Push(first, 0);
            sample.Complete();
            return opened ?? throw new TranscodeException(TranscodeError.NoPicture);
        }
        catch
        {
            opened?.Dispose();
            throw;
        }
    }

    internal static CodecContext OpenDecoder(AVStream* stream)
    {
        var id = stream->codecpar->codec_id;
        // 稳定排序：同类解码器保持注册顺序，FFmpeg 自带的在前。
        var codecs = Codec.FindDecoders(id).Where(item => !item.RequiresHardwareAcceleration)
            .OrderBy(item => item.SoftwareDecodingOrder).ToArray();
        if (codecs.Length == 0)
            throw new TranscodeException(TranscodeError.DecoderUnavailable, id.ToString());
        var decoder = new CodecContext(codecs[0]);
        try
        {
            decoder.FillParameters(new CodecParameters(stream->codecpar));
            decoder.PacketTimeBase = stream->time_base;
            decoder.ThreadCount = Math.Min(DecoderThreads, Environment.ProcessorCount);
            decoder.Open();
            return decoder;
        }
        catch
        {
            decoder.Dispose();
            throw;
        }
    }

    /// <summary>输出中每个画面的时长（秒）。</summary>
    public double FrameSeconds => (double)rate.den / rate.num;

    /// <summary>已写出的画面的总时长（秒）。</summary>
    public double EncodedSeconds => stage!.Written * FrameSeconds;

    /// <summary>实际使用的编码器，不会是 <see cref="TranscodeVideoEncoder.Automatic"/>。</summary>
    public TranscodeVideoEncoder Encoder { get; private set; }

    /// <summary>来源一个画面的时长，以来源时基计。</summary>
    public long SourceFrameTicks => frameTicks;

    /// <summary>当前段在此时间结束，不含这一时刻的画面；读到终点之前可能还不知道。</summary>
    public long RangeEnd { get; set; } = long.MaxValue;

    public void Describe(AVStream* output, string container)
    {
        encoder!.Describe(output, source->codecpar);
        output->codecpar->codec_tag = RemuxCodecTag.Select(container, output->codecpar);
        // MP4 的时间刻度取帧间隔，每帧时长完全相同。
        output->time_base = new AVRational { num = rate.den, den = rate.num };
    }

    public void Start(AVRational timeBase, long delta, TranscodedPacketHandler write)
    {
        outputTimeBase = timeBase;
        this.delta = delta;
        this.write = write;
    }

    public void Transcode(AVPacket* packet)
    {
        if (source->codecpar->codec_id == AVCodecID.AV_CODEC_ID_HEVC)
        {
            try
            {
                packet = HevcDynamicHdrMetadata.Attach(packet, hdrPacket, lengthSize);
            }
            catch (FrameAccurateExportException)
            {
                // 该帧的动态元数据损坏，画面照常转码。
            }
        }
        Decode(dolbyVision is null ? packet : dolbyVision.Expand(packet));
        hdrPacket.Unref();
    }

    /// <summary>
    /// 来源分为几段时在每段之前调用。之后送入的包，时间已经平移到各段首尾相接的时间轴上；早于 <paramref name="start"/> 的画面只用于解码。
    /// </summary>
    public void BeginRange(long start)
    {
        if (drained)
        {
            // 与上一段之间的参考关系已经中断，重新打开解码器。
            decoder!.Dispose();
            decoder = null;
            decoder = OpenDecoder(source);
            drained = false;
        }
        (rangeStart, RangeEnd, lastTime) = (start, long.MaxValue, FF.AV_NOPTS_VALUE);
        stage!.BeginRange(source->time_base);
    }

    /// <summary>
    /// 结束一段，返回下一段首个画面的位置（以输出的画面计）。<paramref name="end"/> 是这一段应当结束的位置，为空时到最后一个画面为止。
    /// </summary>
    public long CompleteRange(long? end)
    {
        Drain();
        return stage!.CompleteRange(end);
    }

    private void Drain()
    {
        if (drained)
            return;
        Decode(null);
        filter!.Complete();
        drained = true;
    }

    public void Complete()
    {
        Drain();
        stage!.Complete();
        encoder!.Send(null, 0, [], Write);
        encoder.CompleteFirstPass();
    }

    private void Decode(AVPacket* packet)
    {
        // 损坏的包解码不了，跳过；缺少的画面由恒定帧率输出重复前一个画面补上。
        if (FF.avcodec_send_packet(decoder!, packet) < 0 && packet != null)
            token.ThrowIfCancellationRequested();
        AVFrame* frame = decoded;
        // 出错后可能仍有画面可取；一直出错时等待下一个包。
        for (var failures = 0; failures < 32;)
        {
            decoded.Unref();
            var result = FF.avcodec_receive_frame(decoder!, frame);
            if (result == FF.AVERROR_EAGAIN || result == FF.AVERROR_EOF)
                return;
            if (result < 0)
            {
                failures++;
                continue;
            }
            token.ThrowIfCancellationRequested();
            var time = VideoTranscodeProbe.Time(frame);
            if (time == FF.AV_NOPTS_VALUE)
                time = lastTime == FF.AV_NOPTS_VALUE ? 0 : lastTime + frameTicks;
            lastTime = time;
            if (time < rangeStart || time >= RangeEnd)
                continue;
            if (encoder!.DolbyVision && frame->height > 0 && format.Fit(frame->width, frame->height, frame->sample_aspect_ratio) is var size &&
                size != (frame->width, frame->height))
            {
                var (horizontal, vertical) = ((double)size.Width / frame->width, (double)size.Height / frame->height);
                if (dolbyVision is null)
                    DolbyVisionMetadata.ScaleActiveArea(frame, horizontal, vertical);
                else
                    DolbyVisionRpuTransfer.ScaleActiveArea(frame, horizontal, vertical);
            }
            closedCaptions.Add(time, ClosedCaptionMetadata.Read(frame));
            filter!.Push(decoded, time);
        }
    }

    private void Encode(Frame frame, long index)
    {
        token.ThrowIfCancellationRequested();
        // 与排帧一致：字幕归入时间最接近的位置，即不晚于这个位置与下一个位置的中点。
        var (origin, originTimeBase) = stage!.Origin!.Value;
        var end = MediaTime.Rescale(origin, originTimeBase, source->time_base) +
                  MediaTime.Rescale(2 * index + 1, new AVRational { num = rate.den, den = checked(rate.num * 2) }, source->time_base);
        encoder!.Send(frame, index, closedCaptions.Take(end), Write);
    }

    // 编码器的时间以帧间隔计，加上首个画面的时间后换算；起点只取整一次，各帧间隔保持恒定。
    private void Write(AVPacket* packet)
    {
        // 结束时取出编码器中剩余的画面也可能需要数秒。
        token.ThrowIfCancellationRequested();
        var (origin, originTimeBase) = stage!.Origin!.Value;
        var interval = new AVRational { num = rate.den, den = rate.num };
        var start = MediaTime.Rescale(origin, originTimeBase, outputTimeBase) + delta;
        packet->duration = MediaTime.Rescale(packet->pts + 1, interval, outputTimeBase) - MediaTime.Rescale(packet->pts, interval, outputTimeBase);
        packet->pts = start + MediaTime.Rescale(packet->pts, interval, outputTimeBase);
        packet->dts = start + MediaTime.Rescale(packet->dts, interval, outputTimeBase);
        write!(packet);
    }

    public void Dispose()
    {
        filter?.Dispose();
        stage?.Dispose();
        encoder?.Dispose();
        // 编码器关闭后才能删除它读取的统计文件。
        statistics?.Dispose();
        decoder?.Dispose();
        dolbyVision?.Dispose();
        decoded.Dispose();
        hdrPacket.Dispose();
    }
}
