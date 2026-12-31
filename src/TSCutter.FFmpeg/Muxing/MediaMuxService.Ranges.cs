using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Media;
using TSCutter.FFmpeg.Transcoding;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Muxing;

// 只输出来源中的几段：依次定位到各段的起点附近，把各轨道在段内的内容平移到首尾相接的时间轴上，从 0 起算。
public sealed unsafe partial class MediaMuxService
{
    private static void ValidateRanges(MediaMuxRequest request)
    {
        var videos = request.Tracks.Where(track => track.Stream is { Type: AVMediaType.AVMEDIA_TYPE_VIDEO, IsCover: false }).ToArray();
        if (request.Shortest || videos is not [{ Transcode: not null }] ||
            request.SampleSeconds is { } seconds && !(seconds > 0 && double.IsFinite(seconds)) ||
            request.Tracks.Select(track => MediaFileUtil.CanonicalPath(track.Source.Path)).Distinct(MediaFileUtil.PathComparer).Count() != 1 ||
            // 只有声音可以相对画面平移。
            request.Tracks.Any(track => track.OffsetMilliseconds != 0 && track.Stream.Type != AVMediaType.AVMEDIA_TYPE_AUDIO) ||
            request.Ranges.Any(range => range.StartPts == FF.AV_NOPTS_VALUE))
            throw new MediaMuxException(MediaMuxError.InvalidRequest);
    }

    /// <summary>在来源中找到各段的位置；输出整个文件时为空。</summary>
    private static MediaRangePlan? LocateRanges(MediaMuxRequest request, CancellationToken token)
    {
        if (!request.UsesRanges)
            return null;
        var video = request.Tracks.First(track => track.Stream is { Type: AVMediaType.AVMEDIA_TYPE_VIDEO, IsCover: false });
        // 文字与 DVD 字幕可能在起点之前很久就开始显示；推后的声音取自起点之前。
        var lookback = Math.Max((double)request.Tracks.Max(track => track.OffsetMilliseconds) / 1000,
            request.Tracks.Any(track => ClipsToRange(track.Stream.CodecId)) ? SubtitleReadDefaults.LookbackSeconds : 0);
        var plan = MediaRangeLocator.Locate(video.Source, request.Ranges, request.SampleSeconds, video.Stream.Index, Math.Max(0, lookback), token);
        // 试转的内容不比来源长时与输出整个文件相同。
        return plan.Ranges.Count == 0 ? null : plan;
    }

    private static bool ClipsToRange(AVCodecID codec) =>
        FrameAccurateExportService.IsTextSubtitle(codec) || codec == AVCodecID.AV_CODEC_ID_DVD_SUBTITLE;

    private sealed partial class InputCursor
    {
        // 声音的解码从起点之前这么久开始，编码帧之间的重叠与比特池在到达起点时已经稳定。
        private const double AudioPreroll = 0.25;
        // 画面已到终点后，最多再读这么久等待其他轨道，超过时视为它们没有更多内容；提前的声音取自终点之后，另加提前的时间。
        private const double TrailingSeconds = 5;
        // 重新计时的录像在起点关键帧之前暂存的包数上限，足够容纳回看范围内的声音与字幕。
        private const int MaximumHeldPackets = 20_000;

        private readonly record struct ReadyPacket(Packet Packet, OutputTrack Track);

        private readonly Queue<ReadyPacket> ready = [];
        private readonly Dictionary<int, PgsSubtitleState> pgs = [];
        private readonly HashSet<int> keptPgsSets = [];
        private readonly Dictionary<int, DvbSubtitleState> dvb = [];
        // 当前段起点正在显示、需要补写的图形字幕。
        private readonly Dictionary<int, byte[]> displayed = [];
        private MediaRangePlan? plan;
        private VideoTranscoder rangeVideo = null!;
        private OutputTrack rangeVideoTrack = null!;
        private bool readsSubtitles;
        // 声音最多提前多少秒。
        private double audioAdvance;
        private int rangeIndex = -1;
        private bool rangeCompleted = true;
        private bool rangeStarted;
        private bool videoCompleted;
        // 最近读到的画面超过终点多少秒。
        private double videoTrailing;
        private int videoPackets;
        // 当前段的首个画面在输出中的位置，以输出画面计。
        private long firstPicture;
        // 当前段在来源中的起止（视频轨的时间，已接上中途跳变）；终点在读到之前可能未知。
        private long rangeStart;
        private long startOffset;
        private long? rangeEnd;
        private bool exactEnd;
        // 当前段在输出中的结束位置（画面数），终点未知时为空。
        private long? lastPicture;
        private double totalSeconds;
        private long packetOffset;

        /// <summary>一段已经读完：先调用 <see cref="CompleteRange"/>，再继续读取。</summary>
        public bool AtRangeEnd { get; private set; }

        private LocatedMediaRange Range => plan!.Ranges[rangeIndex];
        private AVStream* VideoStream => ((AVFormatContext*)Input)->streams[rangeVideoTrack.Track.Stream.Index];

        /// <summary>只读取这几段；在 <see cref="Initialize"/> 之前、视频的转码器就绪之后调用。</summary>
        /// <param name="readsSubtitles">补写各段起点正在显示的字幕；只编码画面时不需要。</param>
        public void UseRanges(MediaRangePlan ranges, bool readsSubtitles)
        {
            plan = ranges;
            this.readsSubtitles = readsSubtitles;
            rangeVideoTrack = Tracks.Values.First(state => state.Transcoder is VideoTranscoder);
            rangeVideo = (VideoTranscoder)rangeVideoTrack.Transcoder!;
            audioAdvance = Math.Max(0, -(double)Tracks.Values.Min(state => state.Track.OffsetMilliseconds) / 1000);
            var timeBase = VideoStream->time_base;
            var fileEnd = (VideoStream->start_time == FF.AV_NOPTS_VALUE ? 0 : Seconds(VideoStream->start_time, timeBase)) + Source.Duration;
            totalSeconds = ranges.Ranges.Sum(range => Math.Max(0,
                (range.EndPts is { } end ? Seconds(end, timeBase) : fileEnd) - Seconds(range.StartPts, timeBase)));
        }

        private void AdvanceInRanges()
        {
            Packet.Unref();
            (HasPacket, AtRangeEnd) = (false, false);
            while (!TakeReady())
            {
                if (rangeCompleted)
                {
                    if (rangeIndex + 1 == plan!.Ranges.Count)
                        return;
                    BeginRange();
                    continue;
                }
                if (!ReadPacket() || IsRangeRead())
                {
                    Packet.Unref();
                    (HasPacket, AtRangeEnd) = (true, true);
                    return;
                }
                AVPacket* raw = Packet;
                var state = Tracks[raw->stream_index];
                if (state != rangeVideoTrack && !rangeStarted)
                {
                    // 起点的时间在读到起点的关键帧之后才能确定。
                    if (ready.Count < MaximumHeldPackets)
                    {
                        var held = new Packet();
                        FF.av_packet_move_ref(held, raw);
                        ready.Enqueue(new(held, state));
                    }
                    continue;
                }
                if (state == rangeVideoTrack ? PlacePicture(raw) : Place(state, raw))
                {
                    Announce(state);
                    return;
                }
            }
        }

        // 取出一个已经排好的包。
        private bool TakeReady()
        {
            if (!rangeStarted && !rangeCompleted || !ready.TryDequeue(out var next))
                return false;
            FF.av_packet_move_ref(Packet, next.Packet);
            next.Packet.Dispose();
            Announce(next.Track);
            return true;
        }

        private void Announce(OutputTrack state)
        {
            AVPacket* raw = Packet;
            TimeBase = ((AVFormatContext*)Input)->streams[raw->stream_index]->time_base;
            var time = raw->dts != FF.AV_NOPTS_VALUE ? raw->dts : raw->pts;
            if (time != FF.AV_NOPTS_VALUE)
                PacketTime = Seconds(time, TimeBase);
            // 各段起点之前的包只用于解码，不使进度后退。
            if (state == rangeVideoTrack && totalSeconds > 0)
                ReadFraction = Math.Clamp(PacketTime / totalSeconds, ReadFraction ?? 0, 1);
            HasPacket = true;
        }

        private void BeginRange()
        {
            rangeIndex++;
            (rangeCompleted, rangeStarted, videoCompleted, videoPackets) = (false, false, false, 0);
            (rangeEnd, lastPicture, exactEnd, packetOffset) = (null, null, false, 0);
            foreach (var packet in ahead)
                packet.Dispose();
            ahead.Clear();
            foreach (var state in Tracks.Values)
                (state.NextDts, state.ShiftsFirstPes, state.Finished, state.AwaitsConfiguration) = (FF.AV_NOPTS_VALUE, false, false, true);
            if (timeline is not null)
                timeline = CreateTimeline();
            if (readsSubtitles)
                ReadDisplayedSubtitles();
            Range.Seek(Input, rangeVideoTrack.Track.Stream.Index);
            if (timeline is null)
                StartRange();
        }

        /// <summary>起点的时间已经确定：定下各轨道平移的时间，并取出此前暂存的包。</summary>
        private void StartRange()
        {
            startOffset = packetOffset;
            rangeStart = Range.StartPts - startOffset;
            rangeStarted = true;
            var start = firstPicture * rangeVideo.FrameSeconds;
            AVFormatContext* input = Input;
            foreach (var (index, state) in Tracks)
            {
                var timeBase = input->streams[index]->time_base;
                state.RangeShift = Ticks(start - Seconds(rangeStart, VideoStream->time_base) + (double)state.Track.OffsetMilliseconds / 1000, timeBase);
                (state.RangeStart, state.RangeEnd) = (Ticks(start, timeBase), long.MaxValue);
                if (state.Transcoder is AudioTranscoder audio)
                    audio.BeginRange((long)Math.Round(start * AudioTranscoder.Clock));
            }
            // 起点画面的时间须与解码得到的时间完全相等，不另外取整。
            rangeVideoTrack.RangeStart = rangeStart + rangeVideoTrack.RangeShift;
            rangeVideo.BeginRange(rangeVideoTrack.RangeStart);
            UpdateEnd(startOffset);
            var held = ready.ToArray();
            ready.Clear();
            foreach (var item in held)
                if (Place(item.Track, item.Packet))
                    ready.Enqueue(item);
                else
                    item.Packet.Dispose();
            foreach (var (index, data) in displayed)
                Enqueue(index, data, start);
            displayed.Clear();
        }

        /// <summary>按当前包所在的时间轴换算终点。录像中途重新计时后，终点可能在新的时间轴上。</summary>
        private void UpdateEnd(long offset)
        {
            if (exactEnd || Range.EndPts is not { } source || source - offset is var end && end < rangeStart)
                return;
            SetEnd(end);
        }

        private void SetEnd(long end)
        {
            if (rangeEnd == end)
                return;
            rangeEnd = end;
            var video = VideoStream->time_base;
            // 包含终点画面时，它的显示时间也属于这一段。
            var length = Seconds(end - rangeStart + (Range.EndExclusive ? 0 : rangeVideo.SourceFrameTicks), video);
            lastPicture = firstPicture + Math.Max(1, (long)Math.Round(length / rangeVideo.FrameSeconds));
            rangeVideo.RangeEnd = end + rangeVideoTrack.RangeShift + (Range.EndExclusive ? 0 : 1);
            AVFormatContext* input = Input;
            foreach (var (index, state) in Tracks)
            {
                state.RangeEnd = Ticks(lastPicture.Value * rangeVideo.FrameSeconds, input->streams[index]->time_base);
                if (state.Transcoder is AudioTranscoder audio)
                    audio.RangeEnd = (long)Math.Round(lastPicture.Value * rangeVideo.FrameSeconds * AudioTranscoder.Clock);
            }
        }

        private bool PlacePicture(AVPacket* raw)
        {
            if (videoPackets++ < Range.SkippedPackets)
                return false;
            if (!rangeStarted)
                StartRange();
            // 读到终点画面自己的包时，终点不再改变。
            if (!exactEnd && raw->pts != FF.AV_NOPTS_VALUE && Range.EndPts is { } source && raw->pts + packetOffset == source && raw->pts >= rangeStart)
            {
                SetEnd(raw->pts);
                exactEnd = true;
            }
            else
                UpdateEnd(packetOffset);
            var time = raw->dts != FF.AV_NOPTS_VALUE ? raw->dts : raw->pts;
            Shift(raw, rangeVideoTrack.RangeShift);
            if (rangeEnd is not { } end || time == FF.AV_NOPTS_VALUE)
                return !videoCompleted;
            // 按显示顺序在终点之前的画面，解码顺序也在终点之前；多读半秒，容纳时间不准的录像与同一画面的第二场。
            // 没有解码时间时只能看显示时间，再多读一些。
            var remaining = Seconds(time - end, VideoStream->time_base);
            videoCompleted |= remaining > (raw->dts != FF.AV_NOPTS_VALUE ? 0.5 : 2);
            videoTrailing = remaining;
            return !videoCompleted;
        }

        /// <summary>画面已经读完，并且各音轨也到达终点，或者已经等待足够久。</summary>
        private bool IsRangeRead()
        {
            var pending = Tracks.Values.Any(state => state.Track.Stream.Type == AVMediaType.AVMEDIA_TYPE_AUDIO && !state.Finished);
            return videoCompleted && (!pending || videoTrailing > TrailingSeconds + audioAdvance);
        }

        /// <summary>
        /// 结束一段：取出转码器中剩余的内容，声音补足到画面结束的时间，并清除仍在显示的字幕。
        /// </summary>
        public void CompleteRange()
        {
            AtRangeEnd = false;
            rangeCompleted = true;
            if (!rangeStarted)
                throw new TranscodeException(TranscodeError.RangeNotFound);
            var isLast = rangeIndex + 1 == plan!.Ranges.Count;
            // 到文件结尾的最后一段与输出整个文件时一样，各轨道在各自的结尾结束。
            var next = rangeVideo.CompleteRange(lastPicture);
            var end = next * rangeVideo.FrameSeconds;
            foreach (var state in Tracks.Values)
                if (state.Transcoder is AudioTranscoder audio)
                    audio.CompleteRange(isLast ? null : (long)Math.Round(end * AudioTranscoder.Clock));
            if (!isLast || lastPicture is not null)
            {
                foreach (var (index, state) in pgs)
                    if (state.IsVisible)
                        Enqueue(index, state.CreateClear(), end);
                foreach (var (index, state) in dvb)
                {
                    state.Finish(end);
                    if (isLast && new DvbSubtitleState().CreateStart(end, state) is { Length: > 0 } clear)
                        Enqueue(index, clear, end);
                }
            }
            firstPicture = next;
        }

        // ---------------- 声音与字幕 ----------------

        /// <summary>把包平移到输出的时间轴并裁剪到当前段，返回 false 时不输出。</summary>
        private bool Place(OutputTrack state, AVPacket* raw)
        {
            var codec = ((AVFormatContext*)Input)->streams[raw->stream_index]->codecpar;
            if (raw->pts == FF.AV_NOPTS_VALUE)
                raw->pts = raw->dts;
            if (raw->pts == FF.AV_NOPTS_VALUE)
                return false;
            if (raw->dts == FF.AV_NOPTS_VALUE)
                raw->dts = raw->pts;
            Shift(raw, state.RangeShift);
            return codec->codec_type == AVMediaType.AVMEDIA_TYPE_SUBTITLE ? PlaceSubtitle(state, raw, codec) : PlaceAudio(state, raw, codec);
        }

        private bool PlaceAudio(OutputTrack state, AVPacket* raw, AVCodecParameters* codec)
        {
            var timeBase = ((AVFormatContext*)Input)->streams[raw->stream_index]->time_base;
            if (state.Transcoder is not null)
            {
                state.Finished |= raw->pts >= state.RangeEnd;
                return !state.Finished && raw->pts + Math.Max(0, raw->duration) > state.RangeStart - Ticks(AudioPreroll, timeBase);
            }
            var duration = raw->duration > 0 ? raw->duration : codec->frame_size > 0 && codec->sample_rate > 0
                ? Rescale(codec->frame_size, new AVRational { num = 1, den = codec->sample_rate }, timeBase) : 0;
            // 复制的声音以完整的帧为单位，按中点归入一段，接缝处的偏差不超过半帧。
            var middle = raw->pts + duration / 2;
            state.Finished |= middle >= state.RangeEnd;
            if (state.Finished || middle < state.RangeStart || raw->pts < 0)
                return false;
            // LATM 的帧可能沿用此前的配置，从带有配置的帧开始。
            if (state.AwaitsConfiguration && codec->codec_id == AVCodecID.AV_CODEC_ID_AAC_LATM && raw->size > 3 && (raw->data[3] & 0x80) != 0)
                return false;
            state.AwaitsConfiguration = false;
            return true;
        }

        private bool PlaceSubtitle(OutputTrack state, AVPacket* raw, AVCodecParameters* codec)
        {
            var (start, end) = (state.RangeStart, state.RangeEnd);
            var timeBase = ((AVFormatContext*)Input)->streams[raw->stream_index]->time_base;
            var data = new ReadOnlySpan<byte>(raw->data, raw->size);
            if (FrameAccurateExportService.IsTextSubtitle(codec->codec_id))
            {
                var finish = raw->pts + Math.Max(0, raw->duration);
                if (raw->pts >= end || finish <= start && raw->pts < start)
                    return false;
                var (clippedStart, clippedEnd) = (Math.Max(raw->pts, start), Math.Min(finish, end));
                if (codec->codec_id is AVCodecID.AV_CODEC_ID_ASS or AVCodecID.AV_CODEC_ID_SSA && (clippedStart > raw->pts || clippedEnd < finish))
                    RemuxExportService.ClipAssEffects(raw, Seconds(clippedStart - raw->pts, timeBase), Seconds(finish - raw->pts, timeBase));
                raw->pts = raw->dts = clippedStart;
                raw->duration = Math.Max(0, clippedEnd - clippedStart);
                return true;
            }
            if (codec->codec_id == AVCodecID.AV_CODEC_ID_DVD_SUBTITLE)
                return ClipDvdSubtitle(raw, timeBase, start, end);
            if (raw->pts >= end)
                return false;
            if (codec->codec_id == AVCodecID.AV_CODEC_ID_HDMV_PGS_SUBTITLE)
                return PlacePgs(raw, start);
            if (raw->pts < start)
                return false;
            if (dvb.TryGetValue(raw->stream_index, out var page))
                page.Read(data, Seconds(raw->pts, timeBase));
            return true;
        }

        private static bool ClipDvdSubtitle(AVPacket* raw, AVRational timeBase, long start, long end)
        {
            VobSubtitlePacket.Clipped? clipped;
            try
            {
                // 到文件结尾的段没有终点，字幕按自己的时长显示。
                clipped = VobSubtitlePacket.Clip(new ReadOnlySpan<byte>(raw->data, raw->size), Seconds(raw->pts, timeBase),
                    Seconds(start, timeBase), end != long.MaxValue ? Seconds(end, timeBase)
                        : Seconds(Math.Max(raw->pts, start) + Math.Max(raw->duration, Ticks(SubtitleReadDefaults.LookbackSeconds, timeBase)), timeBase));
            }
            catch (InvalidDataException)
            {
                // 损坏的字幕不输出，不中止耗时很长的转码。
                return false;
            }
            if (clipped is null)
                return false;
            RemuxExportService.ReplaceData(raw, clipped.Bytes);
            raw->pts = raw->dts = Ticks(clipped.Start, timeBase);
            raw->duration = Ticks(clipped.Duration, timeBase);
            return true;
        }

        private bool PlacePgs(AVPacket* raw, long start)
        {
            var index = raw->stream_index;
            try
            {
                // 显示集合按首段的显示时间整体取舍；起点之前开始的集合已由起点补写的状态代替。
                if (RemuxExportService.StartsPgsDisplaySet(new ReadOnlySpan<byte>(raw->data, raw->size)))
                {
                    if (raw->pts < start)
                        keptPgsSets.Remove(index);
                    else
                        keptPgsSets.Add(index);
                }
                if (!keptPgsSets.Contains(index))
                    return false;
                if (PgsSubtitlePacket.Decompress(new ReadOnlySpan<byte>(raw->data, raw->size)) is { } decoded)
                    RemuxExportService.ReplaceData(raw, decoded);
                if (pgs.TryGetValue(index, out var state))
                    state.Read(new ReadOnlySpan<byte>(raw->data, raw->size));
            }
            catch (Exception exception) when (exception is RemuxExportException or InvalidDataException)
            {
                // 损坏的显示集合照常复制，从下一个完整的集合重新跟踪状态。
                pgs[index] = new PgsSubtitleState();
            }
            // 同一集合的后续各段可能早于起点。
            raw->pts = Math.Max(raw->pts, start);
            raw->dts = Math.Clamp(raw->dts, start, raw->pts);
            return true;
        }

        /// <summary>读取图形字幕在段起点的显示状态：PGS 重建完整的显示集合，DVB 同时清除上一段留下的画面。</summary>
        private void ReadDisplayedSubtitles()
        {
            pgs.Clear();
            keptPgsSets.Clear();
            displayed.Clear();
            var video = rangeVideoTrack.Track.Stream.Index;
            var indices = Tracks.Values.Where(state => state.Track.Stream.Type == AVMediaType.AVMEDIA_TYPE_SUBTITLE)
                .Select(state => state.Track.Stream.Index).ToArray();
            if (indices.Length == 0)
                return;
            foreach (var index in indices.Where(index => Tracks[index].Track.Stream.CodecId == AVCodecID.AV_CODEC_ID_HDMV_PGS_SUBTITLE))
                pgs[index] = new PgsSubtitleState();
            var seconds = Seconds(Range.StartPts, VideoStream->time_base);
            var start = firstPicture * rangeVideo.FrameSeconds;
            try
            {
                foreach (var (index, state) in PgsSubtitleState.ReadStarts(Input, video, indices, Range.StartPts, keepsDamage: true, token))
                {
                    pgs[index] = state.State;
                    if (state.Start.Length > 0)
                        displayed[index] = state.Start;
                }
                foreach (var (index, state) in DvbSubtitleState.ReadStarts(Input, video, indices, seconds, token))
                {
                    if (!state.Covered && state.State.CreateStart(seconds, dvb.GetValueOrDefault(index)) is { Length: > 0 } data)
                        displayed[index] = data;
                    // 之后的时间以输出的时间轴计。
                    state.State.Shift(start - seconds);
                    dvb[index] = state.State;
                }
            }
            catch (FFmpegException) when (!token.IsCancellationRequested)
            {
                // 无法定位到更早的位置，视为起点没有字幕。
            }
        }

        private void Enqueue(int index, byte[] data, double seconds)
        {
            var packet = new Packet();
            AVPacket* raw = packet;
            FFmpegException.Check(FF.av_new_packet(raw, data.Length));
            data.CopyTo(new Span<byte>(raw->data, data.Length));
            raw->pts = raw->dts = Ticks(seconds, ((AVFormatContext*)Input)->streams[index]->time_base);
            raw->stream_index = index;
            raw->flags |= ffmpeg.AV_PKT_FLAG_KEY;
            ready.Enqueue(new(packet, Tracks[index]));
        }

        private static void Shift(AVPacket* packet, long ticks)
        {
            if (packet->pts != FF.AV_NOPTS_VALUE)
                packet->pts = checked(packet->pts + ticks);
            if (packet->dts != FF.AV_NOPTS_VALUE)
                packet->dts = checked(packet->dts + ticks);
        }

        private static long Ticks(double seconds, AVRational timeBase) => (long)Math.Round(seconds * timeBase.den / timeBase.num);
    }
}
