using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Editing.Joiner;

/// <summary>只转码用户已确认的输出轨道。切点处理、其余轨道的压缩包复制和文件写入仍由封装服务负责。</summary>
internal sealed partial class JoinerTranscodeService : IDisposable
{
    private readonly HashSet<int> slots;
    private readonly CancellationToken token;
    private readonly Dictionary<int, NormalizedTrack> tracks = [];
    private RemuxExportSegment? pendingPreroll;
    private SegmentWindow window;

    private JoinerTranscodeService(HashSet<int> slots, CancellationToken token)
    {
        this.slots = slots;
        this.token = token;
    }

    public static async Task<ExportModifiers> ExportAsync(RemuxExportRequest request, IReadOnlySet<int> transcodeSlots,
        IProgress<double>? progress = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        RemuxExportService.Validate(request);
        var slots = new HashSet<int>(transcodeSlots);
        if (slots.Count == 0 || slots.Any(slot => slot < 0) || request.Segments.Any(segment =>
                slots.Any(slot => slot >= segment.Settings.StreamIndices.Count)))
            throw new RemuxExportException(RemuxExportError.InvalidRequest);
        if (request.Segments[0].Settings.Container is not ("mp4" or "mkv") ||
            request.Segments.Any(segment => segment.Settings.Disc is not null))
            throw new RemuxExportException(RemuxExportError.UnsupportedContainer, "Joiner normalization requires MP4/MKV output and file inputs.");

        using var normalizer = new JoinerTranscodeService(slots, token);
        return await new RemuxExportService().ExportNormalizedAsync(request, normalizer,
            progress is null ? null : new ProgressAdapter(progress), token).ConfigureAwait(false);
    }

    internal IReadOnlySet<int> TranscodeSlots => slots;
    internal bool Transcodes(int slot) => slots.Contains(slot);

    internal unsafe void ConfigureStream(int slot, AVStream* source, AVStream* destination)
    {
        NormalizedTrack track = source->codecpar->codec_type switch
        {
            AVMediaType.AVMEDIA_TYPE_AUDIO => new AudioTrack(slot, token),
            AVMediaType.AVMEDIA_TYPE_VIDEO when IsSupportedVideo(source) => new VideoTrack(slot, token),
            _ => throw Unsupported(slot, "Only audio and progressive SDR H.264/HEVC (8-bit 4:2:0) can be normalized.")
        };
        try
        {
            track.OpenEncoder(source, destination);
            tracks.Add(slot, track);
        }
        catch
        {
            track.Dispose();
            throw;
        }
    }

    internal unsafe void BeginSegment(RemuxExportSegment segment, FormatContext input, double start, double end, double outputOffset)
    {
        var hasAudio = tracks.Values.Any(track => track is AudioTrack);
        if (hasAudio && segment.Settings.AudioDelayMs != 0)
            throw new RemuxExportException(RemuxExportError.UnsupportedTrack, "Normalized audio does not support an additional audio delay.");
        window = new SegmentWindow(start, segment.EndSeconds is null ? null : end, outputOffset,
            segment.ExactTranscodedVideo, segment.EndAtVideoEof);
        foreach (var (slot, track) in tracks)
            track.BeginSegment(input.Streams[segment.Settings.StreamIndices[slot]], window);
        pendingPreroll = hasAudio ? segment : null;
    }

    internal unsafe bool ConsumePacket(int slot, AVPacket* packet, AVStream* source, AVFormatContext* output)
    {
        if (!tracks.TryGetValue(slot, out var track))
            return false;
        if (track is AudioTrack audio)
        {
            PrimeAudio(output);
            // 音视频包的交织间隔可能超过预读上限。主循环只跳过已预解码的音频包，
            // 避免漏掉跨越切点但未被预读的音频帧。
            if (PacketTime(packet, source) <= audio.LastPrerollTime)
                return true;
        }
        if (!track.SegmentFinished)
            track.Decode(packet, output);
        return true;
    }

    internal bool IsSegmentSlotFinished(int slot) => tracks.TryGetValue(slot, out var track) && track.SegmentFinished;

    internal unsafe double EndSegment(AVFormatContext* output, double actualEnd)
    {
        PrimeAudio(output);
        foreach (var track in tracks.Values)
        {
            track.EndSegment(output);
            if (window.End is null)
                actualEnd = Math.Max(actualEnd, track.SourceEnd);
        }
        foreach (var track in tracks.Values)
            track.CompleteSegment(output, actualEnd);
        return actualEnd;
    }

    internal unsafe void Finish(AVFormatContext* output)
    {
        foreach (var track in tracks.Values)
            track.Finish(output);
    }

    private unsafe void PrimeAudio(AVFormatContext* output)
    {
        if (pendingPreroll is not { } segment)
            return;
        pendingPreroll = null;
        // 另开输入上下文，补读跨越片段起点的音频帧及解码所需的预滚数据，不影响视频和字幕的定位。
        // 预读时只解码时间戳早于片段起点的音频包。
        using var input = MediaInputFile.Open(segment.SourcePath, () => token.IsCancellationRequested);
        input.LoadStreamInfo();
        AVStream* reference = input.Streams[segment.Settings.ReferenceVideoIndex];
        const double lookback = 0.25;
        if (window.Start - lookback > segment.Settings.TimelineOriginSeconds)
            input.SeekFrame(ToTicks(window.Start - lookback, reference->time_base), reference->index);

        var sources = tracks.Where(entry => entry.Value is AudioTrack)
            .ToDictionary(entry => segment.Settings.StreamIndices[entry.Key], entry => (AudioTrack)entry.Value);
        foreach (var packet in input.ReadPackets())
        {
            token.ThrowIfCancellationRequested();
            AVPacket* raw = packet;
            if (raw->stream_index == reference->index && raw->dts != FF.AV_NOPTS_VALUE &&
                Seconds(raw->dts, reference->time_base) > window.Start + lookback)
                break;
            if (!sources.TryGetValue(raw->stream_index, out var track))
                continue;
            var time = PacketTime(raw, input.Streams[raw->stream_index]);
            if (time >= window.Start)
            {
                sources.Remove(raw->stream_index);
                if (sources.Count == 0)
                    break;
            }
            else if (double.IsFinite(time))
            {
                track.Decode(raw, output);
                track.LastPrerollTime = time;
            }
        }
    }

    private static unsafe double PacketTime(AVPacket* packet, AVStream* source)
    {
        var pts = packet->pts != FF.AV_NOPTS_VALUE ? packet->pts : packet->dts;
        return pts == FF.AV_NOPTS_VALUE ? double.NaN : Seconds(pts, source->time_base);
    }

    private static double Seconds(long ticks, AVRational timeBase) => ticks * (double)timeBase.num / timeBase.den;
    private static long ToTicks(double time, AVRational timeBase) => checked((long)Math.Round(time * timeBase.den / timeBase.num));
    private static RemuxExportException Unsupported(int slot, string detail) =>
        new(RemuxExportError.UnsupportedTrack, $"{slot + 1}: {detail}");

    public void Dispose()
    {
        foreach (var track in tracks.Values)
            track.Dispose();
        tracks.Clear();
    }

    private sealed class ProgressAdapter(IProgress<double> target) : IProgress<RemuxExportProgress>
    {
        public void Report(RemuxExportProgress value) => target.Report(value.Percent);
    }

    private readonly record struct SegmentWindow(double Start, double? End, double Offset, bool ExactVideo, bool EndAtVideoEof);

    private abstract unsafe class NormalizedTrack(int slot, CancellationToken token) : IDisposable
    {
        private readonly Frame decoded = new();
        private readonly Packet encoded = new();
        private AVCodecContext* decoder;
        private long lastDts = FF.AV_NOPTS_VALUE;
        protected AVCodecContext* Encoder;
        public EncodedPacketHandler? PatchOutput { get; init; }
        protected AVRational SourceTimeBase;
        protected SegmentWindow Window;
        protected CancellationToken Token => token;
        protected int Slot => slot;

        public bool SegmentFinished { get; protected set; }
        public abstract double SourceEnd { get; }
        public abstract void OpenEncoder(AVStream* source, AVStream* destination);

        protected void OpenEncoder(AVCodec* codec, AVStream* destination)
        {
            FFmpegException.Check(FF.avcodec_open2(Encoder, codec, null));
            if (destination == null)
                return;
            FFmpegException.Check(FF.avcodec_parameters_from_context(destination->codecpar, Encoder));
            destination->time_base = Encoder->time_base;
        }

        public void BeginSegment(AVStream* source, SegmentWindow window)
        {
            token.ThrowIfCancellationRequested();
            if (source->codecpar->codec_type != Encoder->codec_type || source->time_base.num <= 0 || source->time_base.den <= 0)
                throw Unsupported(slot, "Unexpected source track type or time base.");
            ValidateSource(source);
            var codec = FF.avcodec_find_decoder(source->codecpar->codec_id);
            if (codec == null)
                throw Unsupported(slot, $"Decoder unavailable: {CodecNames.Get(source->codecpar->codec_id)}");
            decoder = FF.avcodec_alloc_context3(codec);
            if (decoder == null)
                throw new OutOfMemoryException();
            FFmpegException.Check(FF.avcodec_parameters_to_context(decoder, source->codecpar));
            decoder->pkt_timebase = SourceTimeBase = source->time_base;
            FFmpegException.Check(FF.avcodec_open2(decoder, codec, null));
            Window = window;
            SegmentFinished = false;
            StartSegment();
        }

        public void Decode(AVPacket* packet, AVFormatContext* output)
        {
            var result = FF.avcodec_send_packet(decoder, packet);
            if (result != FF.AVERROR_EOF)
                FFmpegException.Check(result);
            while (!SegmentFinished)
            {
                token.ThrowIfCancellationRequested();
                decoded.Unref();
                result = FF.avcodec_receive_frame(decoder, decoded);
                if (result == FF.AVERROR_EAGAIN || result == FF.AVERROR_EOF)
                    break;
                FFmpegException.Check(result);
                AVFrame* frame = decoded;
                var pts = frame->pts != FF.AV_NOPTS_VALUE ? frame->pts : frame->best_effort_timestamp;
                if (pts == FF.AV_NOPTS_VALUE)
                    throw new RemuxExportException(RemuxExportError.MissingTimestamp, $"#{slot + 1}");
                ProcessFrame(frame, pts, output);
            }
        }

        public void EndSegment(AVFormatContext* output)
        {
            if (!SegmentFinished)
                Decode(null, output);
            decoded.Unref();
            var context = decoder;
            FF.avcodec_free_context(&context);
            decoder = null;
            FlushSegment(output);
        }

        protected virtual void ValidateSource(AVStream* source) { }
        protected abstract void StartSegment();
        protected abstract void ProcessFrame(AVFrame* frame, long pts, AVFormatContext* output);
        protected abstract void FlushSegment(AVFormatContext* output);
        public virtual void CompleteSegment(AVFormatContext* output, double actualEnd) { }

        public virtual void Finish(AVFormatContext* output) => Encode(null, output);

        protected virtual void PrepareEncodedPacket(AVPacket* packet) { }

        protected void Encode(AVFrame* frame, AVFormatContext* output)
        {
            var result = FF.avcodec_send_frame(Encoder, frame);
            if (result != FF.AVERROR_EOF)
                FFmpegException.Check(result);
            AVPacket* packet = encoded;
            var timeBase = PatchOutput is null ? output->streams[slot]->time_base : Encoder->time_base;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                result = FF.avcodec_receive_packet(Encoder, packet);
                if (result == FF.AVERROR_EAGAIN || result == FF.AVERROR_EOF)
                    break;
                FFmpegException.Check(result);
                if (packet->pts == FF.AV_NOPTS_VALUE || packet->dts == FF.AV_NOPTS_VALUE)
                    throw new RemuxExportException(RemuxExportError.MissingTimestamp, $"#{slot + 1}");
                if (Encoder->codec_id == AVCodecID.AV_CODEC_ID_H264)
                    FrameAccurateVideoEncoder.RemoveEncoderInfo(packet);
                if (PatchOutput is not null)
                {
                    try { PatchOutput(packet); }
                    finally { FF.av_packet_unref(packet); }
                    continue;
                }
                PrepareEncodedPacket(packet);
                var pts = ToTicks(Seconds(packet->pts, Encoder->time_base), timeBase);
                packet->duration = ToTicks(Seconds(packet->pts + packet->duration, Encoder->time_base), timeBase) - pts;
                packet->pts = pts;
                packet->dts = ToTicks(Seconds(packet->dts, Encoder->time_base), timeBase);
                if (packet->dts <= lastDts)
                    throw new RemuxExportException(RemuxExportError.NonMonotonicTimestamp, $"#{slot + 1}");
                lastDts = packet->dts;
                packet->stream_index = slot;
                packet->pos = -1;
                FFmpegException.Check(FF.av_interleaved_write_frame(output, packet));
            }
        }

        public virtual void Dispose()
        {
            var decodeContext = decoder;
            FF.avcodec_free_context(&decodeContext);
            decoder = null;
            var encodeContext = Encoder;
            FF.avcodec_free_context(&encodeContext);
            Encoder = null;
            decoded.Dispose();
            encoded.Dispose();
        }
    }
}
