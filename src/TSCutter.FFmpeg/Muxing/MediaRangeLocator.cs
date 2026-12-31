using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Media;
using TSCutter.FFmpeg.Transcoding;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Muxing;

/// <summary>按段输出时各段在来源中的位置，读取、探测与两遍编码的第一遍共用。</summary>
/// <param name="Ranges">依次输出的各段；试转时只有取样的一段。</param>
/// <param name="Leading">探测帧率等规格时读取的首段；从文件开头探测时为空。</param>
/// <param name="MiddlePts">探测时另外查看的中间位置（视频轨的 PTS），时长较短或无法确定时为空。</param>
internal sealed record MediaRangePlan(IReadOnlyList<LocatedMediaRange> Ranges, LocatedMediaRange? Leading, long? MiddlePts);

/// <summary>已在来源中找到起点的一段，时间均为视频轨的原始 PTS。</summary>
/// <param name="StartPts">起点画面的时间。</param>
/// <param name="EndPts">终点画面的时间，为空时到文件结尾。</param>
/// <param name="SeekTarget">开始读取的位置：<paramref name="SeeksByPosition"/> 时为字节位置，否则为时间；为空时从文件开头读取。</param>
/// <param name="SkippedPackets">定位之后、解码起点的关键帧之前的视频包数。</param>
internal sealed unsafe record LocatedMediaRange(long StartPts, long? EndPts, bool EndExclusive, long? SeekTarget, bool SeeksByPosition,
    int SkippedPackets)
{
    public void Seek(FormatContext input, int videoIndex) => MediaRangeLocator.Seek(input, videoIndex, SeekTarget, SeeksByPosition);
}

/// <summary>
/// 查找各段的起点画面，以及开始解码的关键帧。只读视频包，不解码；一次打开来源，依次查找全部段，
/// 找不到时在编码开始之前报告。
/// </summary>
internal static unsafe class MediaRangeLocator
{
    // 起点之前除关键帧外还要读到同一时刻的声音，TS 的声音通常比画面晚到。
    private const double MinimumMargin = 2;
    // 关键帧间隔很长的来源继续往前找，超过这么远时只要有一个可用的关键帧就不再扩大。
    private const double PreferredMargin = 8;
    // 按字节位置查找时，起点画面不会比记录的位置晚这么多。
    private const long PositionSlack = 8L << 20;
    // 试转取样的起点最多偏离中间位置这么久，超出时说明按时间定位不可靠。
    private const double SampleTolerance = 10;

    /// <param name="Ordinal">定位之后的第几个视频包。</param>
    /// <param name="Refresh">逐行刷新的恢复点，从这里解码要经过一个刷新周期画面才完整。</param>
    private readonly record struct Entry(int Ordinal, long Pts, bool Refresh);

    /// <param name="lookback">起点之前需要读到的内容（秒），用于仍在显示的字幕与推后的声音。</param>
    public static MediaRangePlan Locate(MediaMuxSource source, IReadOnlyList<MediaMuxRange> ranges, double? sampleSeconds, int videoIndex,
        double lookback, CancellationToken token)
    {
        using var input = MediaInputFile.Open(source.Path, () => token.IsCancellationRequested);
        input.LoadStreamInfo();
        AVFormatContext* raw = input;
        if (videoIndex >= raw->nb_streams)
            throw new MediaMuxException(MediaMuxError.SourceChanged, source.Path);
        for (var i = 0; i < raw->nb_streams; i++)
            if (i != videoIndex)
                raw->streams[i]->discard = AVDiscard.AVDISCARD_ALL;
        var context = new Context(input, videoIndex, source, lookback, token);
        var located = ranges.Select(context.Find).ToArray();
        var (first, last) = context.Bounds();
        // 用于取样与探测的一段：最长的一段，没有指定段时为整个文件。
        var longest = located.Length == 0 ? (Start: first, End: last)
            : located.Select(range => (Start: range.StartPts, End: range.EndPts ?? last)).MaxBy(range => range.End - range.Start);
        var length = Math.Max(0, longest.End - longest.Start);
        long? middle = located.Length > 0 && context.Seconds(length) > 60 ? longest.Start + length / 2 : null;
        if (sampleSeconds is not { } seconds)
            return new(located, located.FirstOrDefault(), middle);
        var sample = context.Ticks(seconds);
        var total = located.Length == 0 ? length : located.Sum(range => Math.Max(0, (range.EndPts ?? last) - range.StartPts));
        // 内容不比取样长时全部输出；没有时长信息时从开头取样。
        if (length > 0 && total <= sample)
            return new(located, located.FirstOrDefault(), middle);
        var chosen = length > sample ? context.FindNear(longest.Start + (length - sample) / 2, longest.End - sample) : null;
        chosen ??= located.Length == 0 ? context.FindFirst()
            : located.First(range => range.StartPts == longest.Start && (range.EndPts ?? last) == longest.End);
        return new([chosen with { EndPts = Math.Min(chosen.StartPts + sample, chosen.EndPts ?? long.MaxValue),
            EndExclusive = chosen.EndPts is not { } end || end >= chosen.StartPts + sample || chosen.EndExclusive }],
            located.FirstOrDefault(), middle);
    }

    /// <summary>移动到开始读取的位置。</summary>
    public static void Seek(FormatContext input, int videoIndex, long? target, bool byPosition)
    {
        AVFormatContext* raw = input;
        var transport = input.InputFormat?.Name == "mpegts";
        if (byPosition || target is null && transport)
            input.SeekFrame(target ?? 0, videoIndex, AVSEEK_FLAG.Byte);
        else if (target is { } time)
            input.SeekFrame(time, videoIndex);
        else
            input.SeekFrame(raw->start_time == FF.AV_NOPTS_VALUE ? 0 : raw->start_time, -1);
    }

    private sealed class Context(FormatContext input, int videoIndex, MediaMuxSource source, double lookback, CancellationToken token)
    {
        private readonly AVStream* video = ((AVFormatContext*)input)->streams[videoIndex];
        private readonly bool transport = input.InputFormat?.Name == "mpegts";
        // H.264 与少见的编码在关键帧之后仍可能参考更早的画面，从再前一个关键帧开始解码。
        private readonly bool needsEarlierKey = ((AVFormatContext*)input)->streams[videoIndex]->codecpar->codec_id is not
            (AVCodecID.AV_CODEC_ID_HEVC or AVCodecID.AV_CODEC_ID_AV1 or AVCodecID.AV_CODEC_ID_VP9 or AVCodecID.AV_CODEC_ID_VP8 or
             AVCodecID.AV_CODEC_ID_MPEG2VIDEO or AVCodecID.AV_CODEC_ID_PRORES);
        private readonly int lengthSize = LengthSize(((AVFormatContext*)input)->streams[videoIndex]->codecpar);

        private static int LengthSize(AVCodecParameters* parameters) => parameters->codec_id != AVCodecID.AV_CODEC_ID_H264 ? 0
            : VideoBitstream.ReadParameterSets(new ReadOnlySpan<byte>(parameters->extradata, parameters->extradata_size), false, []);

        public long Ticks(double seconds) => (long)Math.Round(seconds * video->time_base.den / video->time_base.num);

        public double Seconds(long ticks) => MediaTime.Seconds(ticks, video->time_base);

        private long Origin => video->start_time == FF.AV_NOPTS_VALUE ? 0 : video->start_time;

        /// <summary>文件的首尾时间。</summary>
        public (long First, long Last) Bounds() => (Origin, Origin + Ticks(Math.Max(0, source.Duration)));

        /// <summary>文件开头的一段。</summary>
        public LocatedMediaRange FindFirst()
        {
            Seek(input, videoIndex, null, false);
            foreach (var packet in input.ReadPackets())
            {
                token.ThrowIfCancellationRequested();
                if (packet.StreamIndex != videoIndex)
                    continue;
                var time = Time(packet);
                if (time != FF.AV_NOPTS_VALUE)
                    return new(Math.Min(time, Origin), null, false, null, false, 0);
            }
            throw new TranscodeException(TranscodeError.NoPicture);
        }

        public LocatedMediaRange Find(MediaMuxRange range)
        {
            // 录像中途重新计时，同样的时间可能出现几次：先在记录的位置附近找时间完全相同的画面。
            if (transport && range.StartPosition > 0 && source.Duration > 0 &&
                Search(range, margin => Math.Max(0, range.StartPosition - (long)(source.Size / source.Duration * margin) - PositionSlack / 8), true) is { } exact)
                return exact;
            return Search(range, margin => range.StartPts - Ticks(margin), false) ?? throw NotFound(range);
        }

        private TranscodeException NotFound(MediaMuxRange range) =>
            new(TranscodeError.RangeNotFound, string.Create(CultureInfo.InvariantCulture, $"{Seconds(range.StartPts - Origin):0.###} s"));

        /// <summary>
        /// <paramref name="target"/> 之后不久的关键帧，不晚于 <paramref name="latest"/>；没有合适的关键帧时取
        /// <paramref name="target"/> 处的画面。按时间定位不可靠时返回 null。
        /// </summary>
        public LocatedMediaRange? FindNear(long target, long latest)
        {
            try
            {
                Seek(input, videoIndex, target, false);
                var limit = Math.Min(latest, target + Ticks(SampleTolerance / 2));
                long? picture = null;
                foreach (var packet in input.ReadPackets())
                {
                    token.ThrowIfCancellationRequested();
                    if (packet.StreamIndex != videoIndex)
                        continue;
                    var time = Time(packet);
                    if (time == FF.AV_NOPTS_VALUE)
                        continue;
                    if (time > target + Ticks(SampleTolerance))
                        break;
                    if (time < target)
                        continue;
                    if ((packet.Flags & ffmpeg.AV_PKT_FLAG_KEY) != 0 && time <= limit)
                    {
                        picture = time;
                        break;
                    }
                    picture ??= time;
                }
                return picture is { } start ? Search(new(start, null), margin => start - Ticks(margin), false) : null;
            }
            catch (FFmpegException) when (!token.IsCancellationRequested)
            {
                return null;
            }
        }

        private LocatedMediaRange? Search(MediaMuxRange range, Func<double, long> position, bool byPosition)
        {
            for (var margin = MinimumMargin; ; margin *= 2)
            {
                long? target = position(margin + lookback);
                if (target <= (byPosition ? 0 : Origin))
                    target = null;
                try
                {
                    Seek(input, videoIndex, target, byPosition);
                }
                catch (FFmpegException) when (target is not null && !token.IsCancellationRequested)
                {
                    // 索引不完整的文件可能无法定位，从开头读取。
                    target = null;
                    Seek(input, videoIndex, null, false);
                }
                if (Scan(range, byPosition, target is null) is not { } found)
                {
                    if (target is null || byPosition)
                        return null;
                    continue;
                }
                if (SelectEntry(found.Entries, found.Start, target is null, margin >= PreferredMargin) is { } first)
                    return new(found.Start, range.EndPts, range.EndExclusive, target, byPosition && target is not null, first);
            }
        }

        /// <summary>开始解码的包；还需要从更早的位置读取时为空。</summary>
        private int? SelectEntry(List<Entry> entries, long start, bool fromBeginning, bool acceptsSingle)
        {
            var keys = entries.Where(entry => !entry.Refresh).ToArray();
            if (keys.Length > 1 || keys.Length == 1 && (!needsEarlierKey || acceptsSingle && !fromBeginning))
                return keys[needsEarlierKey && keys.Length > 1 ? ^2 : ^1].Ordinal;
            if (fromBeginning)
                return 0;
            // 只有逐行刷新的恢复点时，与预览一样提前一段时间开始解码。
            var limit = start - Ticks(FrameAccurateExportService.GradualRefreshPrerollSeconds);
            return keys.Length == 0 && entries.FindLast(entry => entry.Pts <= limit) is { Refresh: true } refresh ? refresh.Ordinal : null;
        }

        /// <summary>
        /// 从当前位置读到起点画面，返回起点的时间与此前显示时间不晚于起点的关键帧和恢复点。<paramref name="exact"/> 时只接受时间完全相同的画面，
        /// 否则起点落在两个画面之间时保持原来的时间。没有找到时为空，此时应从更早的位置读取。
        /// </summary>
        private (long Start, List<Entry> Entries)? Scan(MediaMuxRange range, bool exact, bool fromBeginning)
        {
            var entries = new List<Entry>();
            var ordinal = -1;
            var reached = false;
            long? later = null;
            var stop = range.StartPts + Ticks(2);
            foreach (var packet in input.ReadPackets())
            {
                token.ThrowIfCancellationRequested();
                if (packet.StreamIndex != videoIndex)
                    continue;
                ordinal++;
                AVPacket* raw = packet;
                var time = Time(packet);
                if (time == FF.AV_NOPTS_VALUE || time <= range.StartPts)
                {
                    reached = true;
                    if (ReadEntry(raw) is { } refresh)
                        entries.Add(new(ordinal, time, refresh));
                    if (time == range.StartPts)
                        return (range.StartPts, entries);
                    if (exact && raw->pos > range.StartPosition + PositionSlack)
                        return null;
                    continue;
                }
                if (exact)
                {
                    if (raw->pos > range.StartPosition + PositionSlack)
                        return null;
                    continue;
                }
                later = Math.Min(later ?? long.MaxValue, time);
                if ((raw->dts == FF.AV_NOPTS_VALUE ? time : raw->dts) > stop)
                    break;
            }
            if (exact)
                return null;
            if (later is not { } next)
                return reached ? throw NotFound(range) : null;
            if (reached)
                return (range.StartPts, entries);
            // 起点早于全部画面：从首个画面开始。
            return fromBeginning && next <= stop ? (next, []) : null;
        }

        /// <summary>能否从这个包开始解码：不能时为空，逐行刷新的恢复点为 true。</summary>
        private bool? ReadEntry(AVPacket* packet)
        {
            var codec = video->codecpar->codec_id;
            var key = (packet->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0;
            if ((codec == AVCodecID.AV_CODEC_ID_MPEG2VIDEO && !key || codec == AVCodecID.AV_CODEC_ID_H264 && key) &&
                KeyFrameTypeReader.Read(new ReadOnlySpan<byte>(packet->data, packet->size), codec, lengthSize) == KeyFrameTypeReader.RecoveryPoint)
                return true;
            return key ? false : null;
        }

        private static long Time(AVPacket* packet) => packet->pts != FF.AV_NOPTS_VALUE ? packet->pts : packet->dts;
    }
}
