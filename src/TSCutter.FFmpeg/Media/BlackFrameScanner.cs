using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Editing;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// 扫描到的一帧：PTS、是否几乎全黑（见 <see cref="ContactSheet.IsBlack"/>），以及几乎全黑的画面中是否隐约看得到内容
/// （见 <see cref="ContactSheet.HasFaintPicture"/>）。
/// </summary>
internal readonly record struct ScannedFrame(long Pts, bool Black, bool Faint = false);

/// <summary>
/// 逐帧扫描视频时间轴上一段时间内的黑场。节目与插播之间的黑场常常只有一两帧，只看关键帧或按间隔取样会漏掉，
/// 所以从范围之前的关键帧起解码每一帧。每帧缩成很小的 BGRA 画面后按与网格图相同的标准判断；
/// 只看明暗，关闭环路滤波以加快解码。
/// </summary>
internal static unsafe class BlackFrameScanner
{
    /// <summary>判断用的画面宽度（像素）：足以容下黑场上的小台标而不把它算作内容，缩放也很快。</summary>
    private const int SampleWidth = 160;

    private const int MaxInvalidPackets = 16;

    /// <summary>
    /// 扫描 PTS 在 [<paramref name="fromPts"/>, <paramref name="toPts"/>] 内的画面，按 PTS 顺序返回。
    /// 解码不了的画面不在结果中；<paramref name="progress"/> 报告已扫描的比例（0–1）。
    /// </summary>
    public static IReadOnlyList<ScannedFrame> Scan(MediaClipIndex index, long fromPts, long toPts, Action<double>? progress,
        CancellationToken token)
    {
        if (toPts < fromPts)
            throw new ArgumentOutOfRangeException(nameof(toPts));
        using var input = MediaInputFile.Open(index.SourcePath, () => token.IsCancellationRequested);
        input.LoadStreamInfo();
        if (index.VideoIndex >= input.Streams.Count)
            throw new InvalidDataException("The selected video track is not available.");
        var stream = input.Streams[index.VideoIndex];
        AVFormatContext* raw = input;
        for (var i = 0; i < raw->nb_streams; i++)
            if (i != index.VideoIndex)
                raw->streams[i]->discard = AVDiscard.AVDISCARD_ALL;
        var parameters = stream.Codecpar ?? throw new InvalidDataException("The selected video track is not available.");
        // 与截图相同地用软件解码；只能配合硬件加速的解码器排在其他同类解码器之后。
        var software = Codec.FindDecoders(parameters.CodecId).Where(item => !item.RequiresHardwareAcceleration).ToArray();
        using var decoder = new CodecContext(software.Length > 0 ? software[0] : Codec.FindDecoderById(parameters.CodecId));
        decoder.FillParameters(parameters);
        decoder.PacketTimeBase = stream.TimeBase;
        decoder.ThreadCount = 0;
        decoder.SkipLoopFilter = AVDiscard.AVDISCARD_ALL;
        decoder.Open();
        using var converter = new VideoFrameConverter { EnableSdrToneMapping = false };

        // TS 定位不精确，与截图相同地向前预留余量，再从不晚于范围起点的关键帧开始送包。
        var decodeStart = index.KeyFrameAtOrBefore(fromPts).Pts;
        var seekMargin = index.IsTransportStream && index.TimeBase.num > 0
            ? Math.Max(1, index.TimeBase.den / index.TimeBase.num) : 0;
        input.SeekFrame(decodeStart - seekMargin, index.VideoIndex);

        var frames = new List<ScannedFrame>();
        Frame? sample = null;
        var started = false;
        var finished = false;
        var invalid = 0;
        var span = Math.Max(1, toPts - fromPts);
        try
        {
            using var decoded = new Frame();
            // 返回 false 表示画面已越过范围终点，停止扫描。
            bool Take(Frame frame)
            {
                var pts = frame.Pts != FF.AV_NOPTS_VALUE ? frame.Pts : frame.BestEffortTimestamp;
                if (pts == FF.AV_NOPTS_VALUE || pts < fromPts)
                    return true;
                if (pts > toPts)
                    return false;
                AVFrame* rawFrame = frame;
                if (rawFrame->crop_top != 0 || rawFrame->crop_bottom != 0 || rawFrame->crop_left != 0 || rawFrame->crop_right != 0)
                    FFmpegException.Check(FF.av_frame_apply_cropping(rawFrame, 1));
                var height = Math.Max(1, (int)Math.Round(SampleWidth * frame.Height / (double)Math.Max(1, frame.Width)));
                if (sample is null || sample.Height != height)
                {
                    sample?.Dispose();
                    sample = Frame.CreateVideo(SampleWidth, height, AVPixelFormat.AV_PIX_FMT_BGRA);
                }
                converter.ConvertFrame(frame, sample);
                var black = ContactSheet.IsBlack(sample);
                frames.Add(new ScannedFrame(pts, black, black && ContactSheet.HasFaintPicture(sample)));
                progress?.Invoke(Math.Clamp((pts - fromPts) / (double)span, 0, 1));
                return true;
            }

            foreach (var packet in input.ReadPackets())
            {
                token.ThrowIfCancellationRequested();
                if (packet.StreamIndex != index.VideoIndex || !started && packet.Pts != decodeStart)
                    continue;
                started = true;
                try
                {
                    foreach (var frame in decoder.DecodePacket(packet, decoded))
                        if (!Take(frame))
                        {
                            finished = true;
                            break;
                        }
                    invalid = 0;
                }
                catch (FFmpegException exception) when (exception.ErrorCode == FF.AVERROR_INVALIDDATA
                                                        && ++invalid < MaxInvalidPackets)
                {
                    // 损坏的包解码不了，跳过；后面的画面照常扫描。
                }
                if (finished)
                    break;
            }
            if (started && !finished)
                foreach (var frame in decoder.DecodePacket(null, decoded))
                    if (!Take(frame))
                        break;
        }
        finally
        {
            sample?.Dispose();
        }
        token.ThrowIfCancellationRequested();
        // 解码输出按显示顺序，个别损坏处可能乱序或重复，按 PTS 整理。
        return frames.DistinctBy(frame => frame.Pts).OrderBy(frame => frame.Pts).ToArray();
    }
}
