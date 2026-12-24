using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// 补全探测时没有读到数据的音轨参数（采样率、声道等）。高码率 TS（8K HEVC、x264 ultrafast 录制等）的首个音频包
/// 可能落在 FFmpeg 默认探测范围（5 MB）之后，探测结束时这类音轨缺少采样率与声道数，复用器写文件头时以 EINVAL 拒绝。
/// 继续读取这些音轨，解码首个可解码的包取得参数。
/// </summary>
internal static unsafe class AudioStreamParameters
{
    /// <summary>
    /// 向后读取的范围（秒，按视频时间戳计）；超过时仍没有可解码的音频包则保留原参数，由调用方按原参数处理。
    /// </summary>
    internal const double SearchSeconds = 10;

    /// <summary>音轨缺少采样率或声道数（编码已识别）。</summary>
    public static bool IsIncomplete(AVCodecParameters* parameters) =>
        parameters->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO && parameters->codec_id != AVCodecID.AV_CODEC_ID_NONE &&
        (parameters->sample_rate <= 0 || parameters->ch_layout.nb_channels <= 0);

    /// <summary>
    /// 补全 <paramref name="indices"/> 中缺少参数的音轨。TS 文件在读取范围内没有找到时，再到文件其他位置抽查。
    /// </summary>
    /// <returns>读取过输入时返回 true；调用方继续读包前需要重新定位。</returns>
    public static bool Recover(FormatContext input, IEnumerable<int> indices, CancellationToken token)
    {
        var selected = indices.ToArray();
        var read = RecoverNearStart(input, selected, token);
        if (input is MediaInputFile { InputPath: { } path } && input.InputFormat?.Name == "mpegts")
            LateAudioParameters.CompleteFromSamples(input, selected, path, token);
        return read;
    }

    private static bool RecoverNearStart(FormatContext input, IEnumerable<int> indices, CancellationToken token)
    {
        AVFormatContext* raw = input;
        var targets = indices.Distinct()
            .Where(index => index >= 0 && index < raw->nb_streams && IsIncomplete(raw->streams[index]->codecpar))
            .ToList();
        if (targets.Count == 0)
            return false;
        var decoders = new Dictionary<int, nint>();
        var discards = new AVDiscard[raw->nb_streams];
        for (var i = 0; i < discards.Length; i++)
            discards[i] = raw->streams[i]->discard;
        var frame = FF.av_frame_alloc();
        try
        {
            if (frame == null)
                throw new OutOfMemoryException();
            foreach (var index in targets)
            {
                var stream = raw->streams[index];
                var codec = FF.avcodec_find_decoder(stream->codecpar->codec_id);
                if (codec == null)
                    continue;
                var context = FF.avcodec_alloc_context3(codec);
                if (context == null)
                    throw new OutOfMemoryException();
                decoders[index] = (nint)context;
                FFmpegException.Check(FF.avcodec_parameters_to_context(context, stream->codecpar));
                context->pkt_timebase = stream->time_base;
                context->thread_count = 1;
                if (FF.avcodec_open2(context, codec, null) < 0)
                    Close(decoders, index);
            }
            if (decoders.Count == 0)
                return false;
            // 只解复用待补全的音轨与第一路视频；视频时间戳用来限定读取范围（没有视频时不跳过其他轨道，按任一轨道计）。
            var reference = -1;
            for (var i = 0; i < raw->nb_streams && reference < 0; i++)
                if (raw->streams[i]->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO &&
                    (raw->streams[i]->disposition & AV_DISPOSITION_ATTACHED_PIC) == 0)
                    reference = i;
            if (reference >= 0)
            {
                for (var i = 0; i < raw->nb_streams; i++)
                    raw->streams[i]->discard = i == reference || decoders.ContainsKey(i)
                        ? AVDiscard.AVDISCARD_DEFAULT : AVDiscard.AVDISCARD_ALL;
                var start = raw->streams[reference]->start_time;
                if (start != FF.AV_NOPTS_VALUE)
                    input.SeekFrame(start, reference);
            }
            double? first = null;
            foreach (var packet in input.ReadPackets())
            {
                token.ThrowIfCancellationRequested();
                AVPacket* item = packet;
                var stream = raw->streams[item->stream_index];
                if (decoders.TryGetValue(item->stream_index, out var context))
                {
                    if (Decode((AVCodecContext*)context, item, frame))
                    {
                        FFmpegException.Check(FF.avcodec_parameters_from_context(stream->codecpar, (AVCodecContext*)context));
                        if (!IsIncomplete(stream->codecpar))
                        {
                            Close(decoders, item->stream_index);
                            input.MarkCompletedAudio(item->stream_index);
                        }
                        if (decoders.Count == 0)
                            break;
                    }
                    continue;
                }
                if (reference >= 0 && item->stream_index != reference)
                    continue;
                var timestamp = item->dts != FF.AV_NOPTS_VALUE ? item->dts : item->pts;
                if (timestamp == FF.AV_NOPTS_VALUE)
                    continue;
                var seconds = timestamp * (double)stream->time_base.num / stream->time_base.den;
                first ??= seconds;
                if (seconds - first > SearchSeconds)
                    break;
            }
            return true;
        }
        finally
        {
            for (var i = 0; i < discards.Length; i++)
                raw->streams[i]->discard = discards[i];
            foreach (var index in decoders.Keys.ToList())
                Close(decoders, index);
            FF.av_frame_free(&frame);
        }
    }

    private const int AV_DISPOSITION_ATTACHED_PIC = 1024;

    private static bool Decode(AVCodecContext* context, AVPacket* packet, AVFrame* frame)
    {
        // 首个包可能不完整或解码失败，继续尝试后续的包。
        if (FF.avcodec_send_packet(context, packet) < 0)
            return false;
        var decoded = false;
        while (FF.avcodec_receive_frame(context, frame) >= 0)
        {
            decoded |= frame->sample_rate > 0 && frame->ch_layout.nb_channels > 0;
            FF.av_frame_unref(frame);
        }
        return decoded;
    }

    private static void Close(Dictionary<int, nint> decoders, int index)
    {
        var context = (AVCodecContext*)decoders[index];
        decoders.Remove(index);
        FF.avcodec_free_context(&context);
    }
}
