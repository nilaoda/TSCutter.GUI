using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Muxing;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Transcoding;

/// <summary>
/// 转码前解码来源开头与中间的少量画面，得到首个画面、帧率与是否隔行；只输出其中几段时，开头指首段的起点。
/// 帧率由画面的实际间隔确定：场编码、软下拉与可变帧率的来源，容器声明的帧率可能是两倍或平均值。
/// </summary>
internal sealed unsafe class VideoTranscodeProbe : IDisposable
{
    private const int LeadingFrames = 100;
    private const int MiddleFrames = 30;
    // 广播录像的片段之间可能混有逐行画面，超过这一比例即按隔行来源处理。
    private const double InterlacedShare = 0.1;

    private static readonly AVRational[] StandardRates =
    [
        Rate(24000, 1001), Rate(24, 1), Rate(25, 1), Rate(30000, 1001), Rate(30, 1), Rate(48000, 1001), Rate(48, 1), Rate(50, 1),
        Rate(60000, 1001), Rate(60, 1), Rate(100, 1), Rate(120000, 1001), Rate(120, 1)
    ];

    public Frame First { get; } = new();
    /// <summary>解码画面（隔行时为整帧）的帧率。</summary>
    public AVRational FrameRate { get; private set; }
    public bool Interlaced { get; private set; }
    /// <summary>首个隔行画面的场序，没有隔行画面时为 PROGRESSIVE。</summary>
    public AVFieldOrder FieldOrder { get; private set; } = AVFieldOrder.AV_FIELD_PROGRESSIVE;

    public static VideoTranscodeProbe Run(string path, int streamIndex, CancellationToken token, MediaRangePlan? plan = null)
    {
        var probe = new VideoTranscodeProbe();
        try
        {
            probe.Read(path, streamIndex, plan, token);
            return probe;
        }
        catch
        {
            probe.Dispose();
            throw;
        }
    }

    private void Read(string path, int streamIndex, MediaRangePlan? plan, CancellationToken token)
    {
        using var input = MediaInputFile.Open(path, () => token.IsCancellationRequested);
        input.LoadStreamInfo();
        AVFormatContext* raw = input;
        for (var i = 0; i < raw->nb_streams; i++)
            if (i != streamIndex)
                raw->streams[i]->discard = AVDiscard.AVDISCARD_ALL;
        var stream = raw->streams[streamIndex];
        var times = new List<long>();
        var frames = 0;
        var interlaced = 0;
        var leadingRange = plan?.Leading;
        leadingRange?.Seek(input, streamIndex);
        Decode(input, stream, LeadingFrames, leadingRange?.SkippedPackets ?? 0, leadingRange?.StartPts ?? long.MinValue, frame =>
        {
            if (frames == 0)
                FFmpegException.Check(FF.av_frame_ref(First, frame));
            if (Time(frame) is var time && time != FF.AV_NOPTS_VALUE)
                times.Add(time);
            Count(frame);
        }, token);
        if (frames == 0)
            throw new TranscodeException(TranscodeError.NoPicture);
        FrameRate = Measure(interlaced > frames * InterlacedShare);
        // 开头可能是逐行的片头，再看中间的画面；定位失败时只以开头为准。
        if (interlaced == 0 && Middle() is { } middle)
        {
            try
            {
                input.SeekFrame(middle, streamIndex);
            }
            catch (FFmpegException) when (!token.IsCancellationRequested)
            {
                return;
            }
            (frames, var leading) = (0, FrameRate);
            times.Clear();
            Decode(input, stream, MiddleFrames, 0, long.MinValue, frame =>
            {
                if (Time(frame) is var time && time != FF.AV_NOPTS_VALUE)
                    times.Add(time);
                Count(frame);
            }, token);
            if (frames > 0 && interlaced > frames * InterlacedShare)
                FrameRate = Measure(true);
            else
                FrameRate = leading;
        }
        Interlaced = frames > 0 && interlaced > frames * InterlacedShare;

        long? Middle()
        {
            if (leadingRange is not null)
                return plan!.MiddlePts;
            var start = raw->start_time == FF.AV_NOPTS_VALUE ? 0 : raw->start_time;
            return raw->duration <= 60L * FF.AV_TIME_BASE ? null
                : MediaTime.Rescale(start + raw->duration / 2, new AVRational { num = 1, den = FF.AV_TIME_BASE }, stream->time_base);
        }

        AVRational Measure(bool fields) =>
            MeasureRate(times, stream->time_base, fields, stream->avg_frame_rate, stream->r_frame_rate);

        void Count(AVFrame* frame)
        {
            frames++;
            var order = FrameAccurateExportService.FieldOrder(frame);
            if (order == AVFieldOrder.AV_FIELD_PROGRESSIVE)
                return;
            if (interlaced++ == 0)
                FieldOrder = order;
        }
    }

    private delegate void FrameHandler(AVFrame* frame);

    /// <param name="skipped">开始解码之前跳过的包数。</param>
    /// <param name="start">早于这一时间的画面不计。</param>
    private static void Decode(FormatContext input, AVStream* stream, int count, int skipped, long start, FrameHandler handler,
        CancellationToken token)
    {
        using var decoder = VideoTranscoder.OpenDecoder(stream);
        using var frame = new Frame();
        using var packet = new Packet();
        var remaining = count;
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            packet.Unref();
            var ended = input.ReadPacket(packet) < 0;
            if (!ended && (packet.StreamIndex != stream->index || skipped-- > 0))
                continue;
            try
            {
                foreach (var item in decoder.DecodePacket(ended ? null : packet, frame))
                {
                    if (Time(item) is var time && time != FF.AV_NOPTS_VALUE && time < start)
                        continue;
                    handler(item);
                    if (--remaining == 0)
                        break;
                }
            }
            catch (FFmpegException)
            {
                // 损坏的包解码不了，继续看后面的画面。
            }
            if (ended)
                return;
        }
    }

    internal static long Time(AVFrame* frame) => frame->pts != FF.AV_NOPTS_VALUE ? frame->pts : frame->best_effort_timestamp;

    /// <summary>
    /// 由画面间隔得出帧率：平均间隔接近标准帧率时取标准值（软下拉的间隔长短交替，平均值才是原帧率）；
    /// 隔行画面与可变帧率取最常见的间隔。画面太少时使用容器声明的帧率。
    /// </summary>
    internal static AVRational MeasureRate(IReadOnlyList<long> times, AVRational timeBase, bool interlaced,
        params ReadOnlySpan<AVRational> declaredRates)
    {
        var intervals = times.Order().Distinct().ToArray();
        intervals = intervals.Zip(intervals.Skip(1), (left, right) => right - left).ToArray();
        if (intervals.Length >= 8)
        {
            var median = intervals.Order().ElementAt(intervals.Length / 2);
            // 丢失画面或时间跳变处的间隔不参与平均。
            var regular = intervals.Where(interval => interval <= median * 3).ToArray();
            var ticks = (double)timeBase.den / timeBase.num;
            if (!interlaced && Standard(ticks / regular.Average(), 0.01) is { } average)
                return average;
            if (Standard(ticks / median, 0.03) is { } typical)
                return typical;
        }
        foreach (var declared in declaredRates)
            if (declared is { num: > 0, den: > 0 } && (double)declared.num / declared.den is >= 1 and <= 240)
                return Standard((double)declared.num / declared.den, 0.0003) ?? declared;
        return Rate(25, 1);
    }

    /// <summary>误差不超过 <paramref name="tolerance"/> 的标准帧率。</summary>
    internal static AVRational? Standard(double value, double tolerance)
    {
        var nearest = StandardRates.MinBy(rate => Math.Abs((double)rate.num / rate.den - value));
        return Math.Abs((double)nearest.num / nearest.den / value - 1) <= tolerance ? nearest : null;
    }

    private static AVRational Rate(int numerator, int denominator) => new() { num = numerator, den = denominator };

    public void Dispose() => First.Dispose();
}
