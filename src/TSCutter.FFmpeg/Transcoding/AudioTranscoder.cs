using System;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Transcoding;

/// <summary>
/// 音频轨转码。输出声道数固定为来源声明的布局（或下混后的布局），中途改变声道时转换到该布局。
/// 时间按样本数推进：来源缺失的时段补静音，重叠的部分丢弃，因此输出始终连续并与画面对应。
/// 来源分为几段时，每段按样本裁剪到起止时间。
/// </summary>
internal sealed unsafe class AudioTranscoder : ITrackTranscoder
{
    /// <summary>内部时间的刻度：每秒 90000。</summary>
    public const int Clock = 90_000;
    // 时间戳与样本数的偏差在此范围内时视为取整误差，不调整。
    private const int ToleranceTicks = Clock / 25;

    private static readonly AVRational ClockTimeBase = new() { num = 1, den = Clock };

    private readonly AudioTranscodeSettings settings;
    private readonly AVRational sourceTimeBase;
    private readonly int rate;
    private readonly Frame frame = new();
    private readonly Packet output = new();
    private AVCodecContext* decoder;
    private AudioOutputChain? chain;
    private TranscodedPacketHandler? write;
    private AVRational outputTimeBase;
    private long delta;
    private long start = FF.AV_NOPTS_VALUE;
    private double samples;
    // 当前段的起止时间（90 kHz）；没有分段时不限制。
    private long? rangeStart;
    private long rangeEnd = long.MaxValue;
    private bool isFirstRange = true;
    private bool atRangeStart;

    public AudioTranscoder(AVStream* stream, AudioTranscodeSettings settings)
    {
        this.settings = settings;
        sourceTimeBase = stream->time_base;
        try
        {
            var source = stream->codecpar;
            var codec = FF.avcodec_find_decoder(source->codec_id);
            if (codec == null || settings.CodecId == AVCodecID.AV_CODEC_ID_NONE)
                throw new TranscodeException(TranscodeError.DecoderUnavailable, new CodecParameters(source).CodecName);
            decoder = FF.avcodec_alloc_context3(codec);
            if (decoder == null)
                throw new OutOfMemoryException();
            FFmpegException.Check(FF.avcodec_parameters_to_context(decoder, source));
            decoder->pkt_timebase = stream->time_base;
            if (FF.avcodec_open2(decoder, codec, null) < 0)
                throw new TranscodeException(TranscodeError.DecoderUnavailable, new CodecParameters(source).CodecName);
            var layout = SourceLayout(source, settings.Codec);
            rate = OutputRate(settings.Codec, source->sample_rate);
            var channels = AudioOutputCodecInfo.OutputChannels(settings.Codec, settings.Layout, layout.ChannelCount);
            chain = new AudioOutputChain(new AudioOutput
            {
                Codec = settings.Codec, Layout = settings.Layout,
                BitrateKbps = settings.BitrateKbps ?? AudioOutputCodecInfo.DefaultBitrate(settings.Codec, channels)
            }, 0, layout, null, rate, rawAac: true);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    // 有损编码只支持 32、44.1、48 kHz；无损编码保持原采样率。
    private static int OutputRate(AudioOutputCodec codec, int source) =>
        source is 32_000 or 44_100 or 48_000 || codec == AudioOutputCodec.Flac && source is >= 8_000 and <= 192_000
            ? source : AudioOutputChain.OutputRate;

    private static AudioSourceLayout SourceLayout(AVCodecParameters* source, AudioOutputCodec codec)
    {
        var count = source->ch_layout.nb_channels > 0 ? source->ch_layout.nb_channels : 2;
        var mask = source->ch_layout.order == AVChannelOrder.AV_CHANNEL_ORDER_NATIVE ? source->ch_layout.u.mask : 0;
        if (mask == 0)
            (count, mask) = DefaultLayout(count);
        // AAC 的声道配置只有后环绕的 5.0，没有侧环绕。
        if (codec == AudioOutputCodec.Aac && mask == 0x607)
            mask = 0x37;
        return new AudioSourceLayout(count, mask, mask == 0x60F);
    }

    // 没有标准布局的声道数（如带对象的三维声）按 7.1 接收，由重采样器转换。
    private static (int Count, ulong Mask) DefaultLayout(int channels)
    {
        channels = Math.Min(channels, 8);
        AVChannelLayout layout = default;
        FF.av_channel_layout_default(&layout, channels);
        return layout.order == AVChannelOrder.AV_CHANNEL_ORDER_NATIVE ? (channels, layout.u.mask) : (2, 0x3);
    }

    public void Describe(AVStream* stream, string container)
    {
        var (channels, mask, configuration, frameSize) = chain!.EncoderParameters();
        var parameters = stream->codecpar;
        parameters->codec_type = AVMediaType.AVMEDIA_TYPE_AUDIO;
        parameters->codec_id = settings.CodecId;
        parameters->codec_tag = 0;
        parameters->sample_rate = rate;
        parameters->frame_size = frameSize;
        parameters->ch_layout.order = AVChannelOrder.AV_CHANNEL_ORDER_NATIVE;
        parameters->ch_layout.nb_channels = channels;
        parameters->ch_layout.u.mask = mask;
        if (settings.Codec == AudioOutputCodec.Flac)
            parameters->bits_per_raw_sample = 24;
        else
            parameters->bit_rate = chain.Output.BitrateKbps * 1000L;
        if (settings.Codec == AudioOutputCodec.Aac)
            parameters->profile = 1;
        if (configuration.Length > 0)
        {
            parameters->extradata = (byte*)FF.av_mallocz((ulong)configuration.Length + ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE);
            if (parameters->extradata == null)
                throw new OutOfMemoryException();
            configuration.CopyTo(new Span<byte>(parameters->extradata, configuration.Length));
            parameters->extradata_size = configuration.Length;
        }
        stream->time_base = new AVRational { num = 1, den = rate };
    }

    public void Start(AVRational timeBase, long delta, TranscodedPacketHandler write)
    {
        outputTimeBase = timeBase;
        this.delta = delta;
        this.write = write;
    }

    public void Transcode(AVPacket* packet) => Decode(packet);

    /// <summary>当前段在此时间（90 kHz）结束；读到终点之前可能还不知道。</summary>
    public long RangeEnd { set => rangeEnd = value; }

    /// <summary>
    /// 来源分为几段时在每段之前调用。之后送入的包，时间已经平移到各段首尾相接的时间轴上；早于 <paramref name="start"/>（90 kHz）的声音
    /// 只用于解码。
    /// </summary>
    public void BeginRange(long start)
    {
        if (rangeStart is not null)
        {
            FF.avcodec_flush_buffers(decoder);
            isFirstRange = false;
        }
        (rangeStart, rangeEnd, atRangeStart) = (start, long.MaxValue, true);
    }

    /// <summary>结束一段；<paramref name="end"/> 不为空时把声音补足到这一时间，下一段从这里接上。</summary>
    public void CompleteRange(long? end)
    {
        Decode(null);
        if (end is { } time && start != FF.AV_NOPTS_VALUE)
            FillSilence(time, 0);
    }

    public void Complete()
    {
        // 各段结束时已经取出解码器中的内容。
        if (rangeStart is null)
            Decode(null);
        chain!.Finish(Write);
    }

    private void Decode(AVPacket* packet)
    {
        // 损坏的包解码不了，跳过；缺少的时段补静音。
        FF.avcodec_send_packet(decoder, packet);
        while (true)
        {
            frame.Unref();
            if (FF.avcodec_receive_frame(decoder, frame) < 0)
                return;
            AVFrame* raw = frame;
            if (raw->nb_samples > 0 && raw->sample_rate > 0)
                Push(raw);
        }
    }

    private void Push(AVFrame* raw)
    {
        if (raw->ch_layout.order != AVChannelOrder.AV_CHANNEL_ORDER_NATIVE)
        {
            var channels = raw->ch_layout.nb_channels;
            FF.av_channel_layout_uninit(&raw->ch_layout);
            FF.av_channel_layout_default(&raw->ch_layout, channels);
        }
        var time = VideoTranscodeProbe.Time(raw);
        if (rangeStart is { } first)
        {
            // 没有时间的声音接在前一帧之后；段的开头无从判断，不输出。
            if (time == FF.AV_NOPTS_VALUE)
            {
                if (atRangeStart)
                    return;
                time = Expected;
            }
            else
                time = MediaTime.Rescale(time, sourceTimeBase, ClockTimeBase);
            if (Trim(raw, ref time, first, rangeEnd) == 0)
                return;
            // 首段的声音晚于画面开始时保持原来的时间，之后各段从接缝起补静音。
            if (start == FF.AV_NOPTS_VALUE)
                start = isFirstRange ? time : first;
            // 段的开头与上一段的结尾对齐，不留误差。
            if (atRangeStart)
                FillSilence(time, 0);
            atRangeStart = false;
        }
        else
        {
            if (start == FF.AV_NOPTS_VALUE)
                start = time == FF.AV_NOPTS_VALUE ? 0 : MediaTime.Rescale(time, sourceTimeBase, ClockTimeBase);
            time = time == FF.AV_NOPTS_VALUE ? Expected : MediaTime.Rescale(time, sourceTimeBase, ClockTimeBase);
        }
        if (time < Expected - ToleranceTicks)
            return;
        FillSilence(time, ToleranceTicks);
        chain!.Push(frame, 0, Expected, false, Write);
        samples += (double)raw->nb_samples * rate / raw->sample_rate;
    }

    /// <summary>缺少的声音超过 <paramref name="tolerance"/> 时补静音。</summary>
    private void FillSilence(long time, int tolerance)
    {
        while (Expected is var expected && time - expected > tolerance)
        {
            // 每次最多一秒，长时间没有声音时不一次分配大量内存。
            var count = (int)Math.Min(rate, (time - expected) * rate / Clock);
            if (count == 0)
                return;
            chain!.Push(null, count, expected, false, Write);
            samples += count;
        }
    }

    /// <summary>去掉一帧中不在起止时间内的样本，返回剩余的样本数，<paramref name="time"/> 改为剩余部分的开始时间。</summary>
    private static int Trim(AVFrame* raw, ref long time, long start, long end)
    {
        var skipped = (int)Math.Clamp(Samples(start - time), 0, raw->nb_samples);
        var kept = (int)Math.Clamp(end == long.MaxValue ? raw->nb_samples : Samples(end - time), 0, raw->nb_samples) - skipped;
        if (kept <= 0)
            return 0;
        if (skipped > 0)
        {
            var format = (AVSampleFormat)raw->format;
            var planar = FF.av_sample_fmt_is_planar(format) != 0;
            var offset = skipped * FF.av_get_bytes_per_sample(format) * (planar ? 1 : raw->ch_layout.nb_channels);
            // 声道不超过 8 个时 extended_data 就是 data，两者一起改变。
            for (var plane = 0; plane < (planar ? raw->ch_layout.nb_channels : 1); plane++)
                raw->extended_data[plane] += offset;
            time += (long)Math.Round((double)skipped * Clock / raw->sample_rate);
        }
        raw->nb_samples = kept;
        return kept;

        long Samples(long ticks) => (long)Math.Round((double)ticks * raw->sample_rate / Clock);
    }

    /// <summary>已送入的内容结束的时间。</summary>
    private long Expected => start + (long)Math.Round(samples * Clock / rate);

    private void Write(EncodedAudioUnit unit)
    {
        AVPacket* packet = output;
        FF.av_packet_unref(packet);
        FFmpegException.Check(FF.av_new_packet(packet, unit.Data.Length));
        unit.Data.CopyTo(new Span<byte>(packet->data, unit.Data.Length));
        packet->pts = packet->dts = MediaTime.Rescale(unit.Pts90k, ClockTimeBase, outputTimeBase) + delta;
        packet->duration = unit.Samples > 0
            ? MediaTime.Rescale(unit.Samples, new AVRational { num = 1, den = rate }, outputTimeBase) : 0;
        packet->flags |= ffmpeg.AV_PKT_FLAG_KEY;
        write!(packet);
    }

    public void Dispose()
    {
        chain?.Dispose();
        var context = decoder;
        decoder = null;
        FF.avcodec_free_context(&context);
        frame.Dispose();
        output.Dispose();
    }
}
