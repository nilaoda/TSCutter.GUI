using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// 读取 AVI 的数据包。AVI 按解码顺序给画面编号，没有显示时间：解复用器只给出 DTS，画面需要重排序时 PTS 缺失。
/// 这里按解码器的输出规则推出 PTS：每读入一帧，就输出待显示画面中最早的一帧，显示时间为此刻的 DTS。
/// 为此最多向后多读几帧，各轨数据包的先后顺序不变。
/// <para>部分 DivX、Xvid 文件把 P 帧和随后的 B 帧放在同一个数据块，再用空画面占位；读取时先拆成一包一帧。</para>
/// </summary>
internal sealed unsafe class AviPacketReader : IDisposable
{
    private const int AvIndexKeyFrame = 1;
    private const int ParserCompleteFrames = 1;

    // 查找 B 帧时最多向后读的数据：约十秒，且不超过解复用器自身的探测量。
    private const int ProbePackets = 500;
    private const long ProbeBytes = 5_000_000;

    private readonly AVFormatContext* input;
    private readonly VideoTrack?[] tracks;
    private readonly Queue<Pending> probed = [];
    private readonly Queue<Pending> queue = [];
    private readonly Stack<Pending> spare = [];
    private int endResult;

    private sealed class Pending
    {
        public Packet Packet { get; } = new();
        public bool Ready { get; set; }
    }

    private AviPacketReader(AVFormatContext* input)
    {
        this.input = input;
        tracks = new VideoTrack?[input->nb_streams];
        try
        {
            for (var index = 0; index < tracks.Length; index++)
                tracks[index] = VideoTrack.Create(input->streams[index]);
            FindBFrames();
            foreach (var track in tracks)
                track?.DelayStart();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>不是 AVI 时返回 null。须在探测流参数之后、读取流列表之前调用。</summary>
    public static AviPacketReader? Create(FormatContext input) =>
        input.InputFormat?.Name == "avi" ? new AviPacketReader(input) : null;

    /// <summary>
    /// 早期的 DivX 文件头不说明是否使用 B 帧，解复用器按没有处理。向后读一段，遇到 B 帧就改为需要重排序；读过的包留给 <see cref="Read"/>。
    /// </summary>
    private void FindBFrames()
    {
        var bytes = 0L;
        while (probed.Count < ProbePackets && bytes < ProbeBytes && tracks.Any(track => track?.MayHaveBFrames == true) &&
               TryFetch(out var pending, out _))
        {
            probed.Enqueue(pending);
            AVPacket* packet = pending.Packet;
            bytes += packet->size;
            TrackOf(pending)?.FindBFrame(packet);
        }
    }

    private VideoTrack? TrackOf(Pending pending) =>
        (uint)pending.Packet.StreamIndex < tracks.Length ? tracks[pending.Packet.StreamIndex] : null;

    /// <summary>从文件读一个包，并拆开打包的 B 帧。</summary>
    private bool TryFetch([NotNullWhen(true)] out Pending? pending, out int result)
    {
        pending = spare.Count > 0 ? spare.Pop() : new Pending();
        result = FF.av_read_frame(input, pending.Packet);
        if (result >= 0 && TrackOf(pending) is { } track)
            result = track.Unpack(pending.Packet);
        if (result >= 0)
            return true;
        Recycle(pending);
        pending = null;
        return false;
    }

    private void Recycle(Pending pending)
    {
        pending.Packet.Unref();
        spare.Push(pending);
    }

    /// <summary>读取下一个包，返回值与 av_read_frame 相同。</summary>
    public int Read(AVPacket* packet)
    {
        while (queue.Count == 0 || !queue.Peek().Ready)
        {
            if (endResult < 0)
                return endResult;
            var result = 0;
            if (!probed.TryDequeue(out var pending) && !TryFetch(out pending, out result))
            {
                // 读取被中断时保留已读的包，之后可以接着读。
                if (result == FF.AVERROR_EXIT)
                    return result;
                endResult = result;
                foreach (var item in tracks)
                    item?.Finish();
                continue;
            }
            var track = TrackOf(pending);
            pending.Ready = track is null;
            queue.Enqueue(pending);
            track?.Add(pending);
        }
        var next = queue.Dequeue();
        FF.av_packet_move_ref(packet, next.Packet);
        spare.Push(next);
        return 0;
    }

    /// <summary>
    /// 把按显示时间定位的目标换成 AVI 索引使用的解码序号，并限制在第一个关键帧之后：目标更早时 AVI 解复用器直接报错。
    /// </summary>
    public long SeekTarget(long timestamp, int streamIndex)
    {
        if ((uint)streamIndex >= tracks.Length)
            return Math.Max(0, timestamp);
        var first = 0L;
        for (var index = 0; FF.avformat_index_get_entry(input->streams[streamIndex], index) is var entry && entry != null; index++)
        {
            // AVIndexEntry 的低两位为 flags。
            if ((entry->flags2_size30 & AvIndexKeyFrame) == 0)
                continue;
            first = entry->timestamp;
            break;
        }
        return Math.Max(first, timestamp - (tracks[streamIndex]?.Delay ?? 0));
    }

    /// <summary>定位后丢弃多读的包。</summary>
    public void Reset()
    {
        endResult = 0;
        while (probed.TryDequeue(out var pending) || queue.TryDequeue(out pending))
            Recycle(pending);
        foreach (var track in tracks)
            track?.Reset();
    }

    public void Dispose()
    {
        foreach (var pending in probed.Concat(queue).Concat(spare))
            pending.Packet.Dispose();
        foreach (var track in tracks)
            track?.Dispose();
    }

    /// <summary>一条缺少显示时间的视频轨。</summary>
    private sealed class VideoTrack : IDisposable
    {
        private readonly AVStream* stream;
        private readonly CodecParameters parameters;
        private readonly List<(long Sequence, long Order, Pending Pending)> waiting = [];
        private AVCodecContext* context;
        private AVCodecParserContext* parser;
        private AVBSFContext* unpacker;
        private long sequence;
        private long order;
        private long lastDts;

        private VideoTrack(AVStream* stream)
        {
            this.stream = stream;
            parameters = new CodecParameters(stream->codecpar);
        }

        /// <summary>画面从解码到显示相差的帧数。</summary>
        public int Delay => stream->codecpar->video_delay;

        /// <summary>文件头没有要求重排序，但仍可能带有 B 帧。</summary>
        public bool MayHaveBFrames => stream->codecpar->codec_id == AVCodecID.AV_CODEC_ID_MPEG4 && Delay <= 0;

        public static VideoTrack? Create(AVStream* stream)
        {
            var parameters = stream->codecpar;
            // H.264 与 HEVC 即使不重排序，解复用器也不给出 PTS；其他编码只在有 B 帧时缺失，其中 MPEG-4 不能只看文件头。
            if (parameters->codec_type != AVMediaType.AVMEDIA_TYPE_VIDEO || parameters->video_delay <= 0 &&
                parameters->codec_id != AVCodecID.AV_CODEC_ID_MPEG4 && !HasPictureOrder(parameters->codec_id))
                return null;
            var track = new VideoTrack(stream);
            try
            {
                track.context = FF.avcodec_alloc_context3(null);
                if (track.context == null)
                    throw new OutOfMemoryException();
                if (parameters->codec_id == AVCodecID.AV_CODEC_ID_MPEG4)
                    track.OpenUnpacker();
                FFmpegException.Check(FF.avcodec_parameters_to_context(track.context, parameters));
                if (!track.OpenParser())
                {
                    track.Dispose();
                    return null;
                }
                return track;
            }
            catch
            {
                track.Dispose();
                throw;
            }
        }

        /// <summary>解复用器按第一个 DTS 记录起始时间，第一帧实际要等重排序后才显示。</summary>
        public void DelayStart()
        {
            if (stream->start_time != FF.AV_NOPTS_VALUE)
                stream->start_time += Delay;
        }

        /// <summary>包中的画面是 B 帧时，按需要重排序处理。</summary>
        public void FindBFrame(AVPacket* packet)
        {
            var data = new ReadOnlySpan<byte>(packet->data, packet->size);
            // 图像头的起始码之后两位是帧类型，2 为 B 帧。
            var picture = data.IndexOf([(byte)0, (byte)0, (byte)1, (byte)0xB6]);
            if (MayHaveBFrames && picture >= 0 && picture + 4 < data.Length && data[picture + 4] >> 6 == 2)
                stream->codecpar->video_delay = 1;
        }

        private bool OpenParser()
        {
            parser = FF.av_parser_init((int)stream->codecpar->codec_id);
            if (parser == null)
                return false;
            parser->flags |= ParserCompleteFrames;
            return true;
        }

        private void OpenUnpacker()
        {
            var filter = FF.av_bsf_get_by_name("mpeg4_unpack_bframes");
            if (filter == null)
                return;
            AVBSFContext* opened = null;
            FFmpegException.Check(FF.av_bsf_alloc(filter, &opened));
            unpacker = opened;
            FFmpegException.Check(FF.avcodec_parameters_copy(unpacker->par_in, stream->codecpar));
            unpacker->time_base_in = stream->time_base;
            FFmpegException.Check(FF.av_bsf_init(unpacker));
            // 拆开后参数中的打包标记也已去掉，解码器和输出文件都不再按打包格式处理。
            FFmpegException.Check(FF.avcodec_parameters_copy(stream->codecpar, unpacker->par_out));
        }

        public int Unpack(AVPacket* packet)
        {
            if (unpacker == null)
                return 0;
            var result = FF.av_bsf_send_packet(unpacker, packet);
            return result < 0 ? result : FF.av_bsf_receive_packet(unpacker, packet);
        }

        public void Add(Pending pending)
        {
            AVPacket* packet = pending.Packet;
            lastDts = packet->dts;
            Observe(pending.Packet);
            waiting.Add((sequence, order, pending));
            while (waiting.Count > Delay)
                ReleaseFirst(lastDts);
        }

        /// <summary>码流是否带有图像顺序号。这两种编码的 B 帧可以互相参考，不能只按帧类型排序。</summary>
        private static bool HasPictureOrder(AVCodecID codec) => codec is AVCodecID.AV_CODEC_ID_H264 or AVCodecID.AV_CODEC_ID_HEVC;

        /// <summary>
        /// 取得画面的显示顺序，只用于比较先后：H.264 与 HEVC 按图像顺序号，每个 IDR 或 BLA 重新开始；其他编码的 B 帧排在前一个参考帧之前。
        /// </summary>
        private void Observe(Packet source)
        {
            AVPacket* packet = source;
            byte* output = null;
            var size = 0;
            FF.av_parser_parse2(parser, context, &output, &size, packet->data, packet->size, packet->pts, packet->dts, packet->pos);
            if (HasPictureOrder(stream->codecpar->codec_id))
            {
                if (KeyFrameTypeReader.Read(source, parameters) is "IDR" or "BLA")
                    sequence++;
                order = parser->output_picture_number;
            }
            else if (parser->pict_type == (int)AVPictureType.AV_PICTURE_TYPE_B)
                order = sequence * 2 - 1;
            else
                order = ++sequence * 2;
        }

        private void ReleaseFirst(long time)
        {
            var first = 0;
            for (var index = 1; index < waiting.Count; index++)
                if ((waiting[index].Sequence, waiting[index].Order).CompareTo((waiting[first].Sequence, waiting[first].Order)) < 0)
                    first = index;
            var pending = waiting[first].Pending;
            waiting.RemoveAt(first);
            ((AVPacket*)pending.Packet)->pts = time;
            pending.Ready = true;
        }

        /// <summary>文件结束：剩余画面按显示顺序逐帧接在后面。</summary>
        public void Finish()
        {
            while (waiting.Count > 0)
                ReleaseFirst(++lastDts);
        }

        public void Reset()
        {
            waiting.Clear();
            sequence = order = 0;
            if (unpacker != null)
                FF.av_bsf_flush(unpacker);
            if (parser == null)
                return;
            FF.av_parser_close(parser);
            if (!OpenParser())
                throw new OutOfMemoryException();
        }

        public void Dispose()
        {
            waiting.Clear();
            if (parser != null)
                FF.av_parser_close(parser);
            parser = null;
            if (unpacker != null)
            {
                var filter = unpacker;
                FF.av_bsf_free(&filter);
                unpacker = null;
            }
            if (context != null)
            {
                var codec = context;
                FF.avcodec_free_context(&codec);
                context = null;
            }
        }
    }
}
