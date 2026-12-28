using System;
using System.Collections.Concurrent;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Media;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Editing.AudioRebuild;

/// <summary>
/// 送往封装器的剪辑 TS 中的 FLAC 音轨。TS 没有 FLAC 的标准标识，这里用私有的流类型承载，每帧一个 PES，解复用器只当作数据流；
/// 写出方在写出节目表之前按 PID 登记编码参数，封装方据此还原为 FLAC 音轨。只用于内存中的 TS，写成文件时 FLAC 另存为独立文件。
/// </summary>
internal sealed unsafe class TransportFlacTracks
{
    /// <summary>FFmpeg 没有定义的私有流类型。</summary>
    public const int StreamType = 0xF0;
    /// <summary>每帧 24 ms，接缝处取舍声音时足够精细。</summary>
    public const int FrameSamples = 1152;

    private readonly ConcurrentDictionary<int, (int Channels, ulong Mask, byte[] Configuration)> tracks = [];

    /// <summary>登记一条音轨；<paramref name="configuration"/> 是编码器给出的 STREAMINFO。</summary>
    public void Add(int pid, int channels, ulong mask, byte[] configuration) => tracks[pid] = (channels, mask, configuration);

    /// <summary>探测之前标为数据流：FFmpeg 要读入很多包才能放弃识别未知编码，读过的包都留在内存中。</summary>
    public void Declare(TransportStreamInput input)
    {
        AVFormatContext* context = input;
        for (var index = 0; index < context->nb_streams; index++)
        {
            var stream = context->streams[index];
            if (!tracks.ContainsKey(stream->id))
                continue;
            stream->codecpar->codec_type = AVMediaType.AVMEDIA_TYPE_DATA;
            stream->codecpar->codec_id = AVCodecID.AV_CODEC_ID_BIN_DATA;
        }
    }

    /// <summary>
    /// 探测之后把登记的数据流标为 FLAC。探测时没有读到数据的先不填采样率，与其他音轨一样由调用方确认整个剪辑中有没有数据，
    /// 再以 <paramref name="complete"/> 补全。
    /// </summary>
    public void Identify(TransportStreamInput input, bool complete)
    {
        if (tracks.IsEmpty)
            return;
        AVFormatContext* context = input;
        for (var index = 0; index < context->nb_streams; index++)
        {
            var stream = context->streams[index];
            if (!tracks.TryGetValue(stream->id, out var track))
                continue;
            var parameters = stream->codecpar;
            parameters->codec_type = AVMediaType.AVMEDIA_TYPE_AUDIO;
            parameters->codec_id = AVCodecID.AV_CODEC_ID_FLAC;
            parameters->codec_tag = 0;
            input.ReadWithoutParser(index);
            if (parameters->sample_rate > 0 || !complete && stream->start_time == FF.AV_NOPTS_VALUE)
                continue;
            parameters->format = (int)AVSampleFormat.AV_SAMPLE_FMT_S32;
            parameters->bits_per_raw_sample = 24;
            parameters->sample_rate = AudioOutputChain.OutputRate;
            parameters->frame_size = FrameSamples;
            parameters->ch_layout.order = AVChannelOrder.AV_CHANNEL_ORDER_NATIVE;
            parameters->ch_layout.nb_channels = track.Channels;
            parameters->ch_layout.u.mask = track.Mask;
            HevcMp4PacketConverter.SetExtradata(parameters, track.Configuration);
        }
    }
}
