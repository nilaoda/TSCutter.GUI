using System;
using System.IO;
using System.Linq;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.Media;
using TSCutter.FFmpeg.Editing;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

public enum SnapshotImageFormat
{
    Png,
    Jpeg
}

/// <summary>截图的编码格式、JPG 质量（1–100）与输出尺寸；宽高只给一个时另一边按比例计算，都不给时用方形像素的原尺寸。</summary>
public sealed record SnapshotImageOptions(
    SnapshotImageFormat Format,
    int Quality = JpegFrameEncoder.DefaultQuality,
    int? Width = null,
    int? Height = null);

/// <summary>编码好的截图：画面的显示时间戳、是否关键帧、图片尺寸与文件内容。</summary>
public sealed record SnapshotImage(long Pts, bool KeyFrame, int Width, int Height, byte[] Data);

/// <summary>
/// 按帧索引截取画面，与桌面端截图相同：HDR 与杜比视界画面映射为 SDR，非方形像素按采样宽高比校正为方形像素，不做去隔行。
/// 每张图从不晚于目标的关键帧开始解码，直到显示时间戳等于目标的画面。
/// </summary>
public sealed unsafe class FrameSnapshotReader : IDisposable
{
    private readonly MediaClipIndex index;
    private readonly CancellationToken token;
    private readonly MediaInputFile input;
    private readonly MediaStream stream;
    private readonly CodecContext decoder;
    private readonly VideoFrameConverter converter = new();
    private readonly long seekMargin;
    private SwsContext* scaler;

    public FrameSnapshotReader(MediaClipIndex index, CancellationToken token = default)
    {
        this.index = index;
        this.token = token;
        input = MediaInputFile.Open(index.SourcePath, () => token.IsCancellationRequested);
        try
        {
            input.LoadStreamInfo();
            if (index.VideoIndex >= input.Streams.Count)
                throw new InvalidDataException("The selected video track is not available.");
            stream = input.Streams[index.VideoIndex];
            AVFormatContext* raw = input;
            for (var i = 0; i < raw->nb_streams; i++)
                if (i != index.VideoIndex)
                    raw->streams[i]->discard = AVDiscard.AVDISCARD_ALL;
            // TS 定位不精确，与帧精确导出相同地向前预留余量，再按 PTS 找到解码起点。
            seekMargin = index.IsTransportStream && index.TimeBase.num > 0
                ? Math.Max(1, index.TimeBase.den / index.TimeBase.num) : 0;

            var parameters = stream.Codecpar ?? throw new InvalidDataException("The selected video track is not available.");
            // 软件解码；只能配合硬件加速的解码器（FFmpeg 自带的 AV1）排在其他同类解码器之后。
            var software = Codec.FindDecoders(parameters.CodecId).Where(item => !item.RequiresHardwareAcceleration).ToArray();
            decoder = new CodecContext(software.Length > 0 ? software[0] : Codec.FindDecoderById(parameters.CodecId));
            decoder.FillParameters(parameters);
            decoder.PacketTimeBase = stream.TimeBase;
            decoder.ThreadCount = 0;
            decoder.Open();
        }
        catch
        {
            decoder?.Dispose();
            input.Dispose();
            converter.Dispose();
            throw;
        }
    }

    /// <summary>截取 <paramref name="target"/>（须是索引中的画面）并编码。</summary>
    public SnapshotImage Capture(ClipFrame target, SnapshotImageOptions options)
    {
        using var image = CaptureBgra(target, (width, height) => OutputSize(width, height, options.Width, options.Height));
        var output = new MemoryStream();
        if (options.Format == SnapshotImageFormat.Png)
            PngWriter.WriteBgra(output, new ReadOnlySpan<byte>(image.Data[0], image.Linesize[0] * image.Height),
                image.Width, image.Height, image.Linesize[0]);
        else
            JpegFrameEncoder.Encode(image, options.Quality, output);
        return new SnapshotImage(target.Pts, target.KeyFrame, image.Width, image.Height, output.ToArray());
    }

    /// <summary>截取 <paramref name="target"/>，按比例缩小到不超过 <paramref name="maxWidth"/>×<paramref name="maxHeight"/>（不放大），返回 BGRA 画面。</summary>
    public Frame CaptureFitted(ClipFrame target, int maxWidth, int maxHeight) =>
        CaptureBgra(target, (width, height) => FitSize(width, height, maxWidth, maxHeight));

    /// <summary>截取 <paramref name="target"/> 并按 <paramref name="size"/> 缩放：参数为方形像素的宽高，返回输出尺寸。</summary>
    public Frame CaptureScaled(ClipFrame target, Func<int, int, (int Width, int Height)> size) => CaptureBgra(target, size);

    /// <summary>保持比例放进 <paramref name="maxWidth"/>×<paramref name="maxHeight"/> 的尺寸，不放大，四舍五入且至少为 1。</summary>
    public static (int Width, int Height) FitSize(int width, int height, int maxWidth, int maxHeight)
    {
        var scale = Math.Min(1, Math.Min(maxWidth / (double)width, maxHeight / (double)height));
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    /// <summary>解码目标画面并转换为方形像素的 BGRA，再按 <paramref name="size"/>（参数为方形像素的宽高）缩放。</summary>
    private Frame CaptureBgra(ClipFrame target, Func<int, int, (int Width, int Height)> size)
    {
        using var frame = Decode(target.Pts);
        AVFrame* raw = frame;
        if (raw->crop_top != 0 || raw->crop_bottom != 0 || raw->crop_left != 0 || raw->crop_right != 0)
            FFmpegException.Check(FF.av_frame_apply_cropping(raw, 1));

        var (displayWidth, displayHeight, requiresCorrection) = VideoDisplayGeometry.Resolve(frame, stream);
        var bgra = Frame.CreateVideo(frame.Width, frame.Height, AVPixelFormat.AV_PIX_FMT_BGRA);
        try
        {
            converter.ConvertFrame(frame, bgra);
            var squareWidth = DisplayGeometry.CorrectedWidth(frame.Width, frame.Height, displayWidth, displayHeight,
                requiresCorrection);
            var (width, height) = size(squareWidth, frame.Height);
            if (width == bgra.Width && height == bgra.Height)
                return bgra;
            var scaled = Scale(bgra, width, height);
            bgra.Dispose();
            return scaled;
        }
        catch
        {
            bgra.Dispose();
            throw;
        }
    }

    /// <summary>宽高只给一个时另一边按方形像素尺寸的比例计算，四舍五入且至少为 1。</summary>
    public static (int Width, int Height) OutputSize(int width, int height, int? requestedWidth, int? requestedHeight)
    {
        if (requestedWidth is { } w && requestedHeight is { } h)
            return (w, h);
        if (requestedWidth is { } onlyWidth)
            return (onlyWidth, Math.Max(1, (int)Math.Round(height * (double)onlyWidth / width)));
        if (requestedHeight is { } onlyHeight)
            return (Math.Max(1, (int)Math.Round(width * (double)onlyHeight / height)), onlyHeight);
        return (width, height);
    }

    private Frame Decode(long targetPts)
    {
        var decodeStart = index.KeyFrameAtOrBefore(targetPts).Pts;
        FF.avcodec_flush_buffers(decoder);
        input.SeekFrame(decodeStart - seekMargin, index.VideoIndex);
        using var decoded = new Frame();
        var started = false;
        foreach (var packet in input.ReadPackets())
        {
            token.ThrowIfCancellationRequested();
            if (packet.StreamIndex != index.VideoIndex || !started && packet.Pts != decodeStart)
                continue;
            started = true;
            foreach (var frame in decoder.DecodePacket(packet, decoded))
                if (Match(frame, decodeStart, targetPts) is { } found)
                    return found ? frame.CloneReference() : throw FrameNotFound(targetPts);
        }
        if (started)
            foreach (var frame in decoder.DecodePacket(null, decoded))
                if (Match(frame, decodeStart, targetPts) is { } found)
                    return found ? frame.CloneReference() : throw FrameNotFound(targetPts);
        throw FrameNotFound(targetPts);
    }

    // 命中目标时为 true；解码顺序已越过目标时为 false；起点关键帧之前的前导画面等其他画面为 null，继续解码。
    private static bool? Match(Frame frame, long decodeStart, long targetPts)
    {
        var pts = frame.Pts != FF.AV_NOPTS_VALUE ? frame.Pts : frame.BestEffortTimestamp;
        if (pts == targetPts)
            return true;
        return pts > targetPts && pts >= decodeStart ? false : null;
    }

    private static InvalidDataException FrameNotFound(long pts) =>
        new($"The frame at PTS {pts} could not be decoded.");

    private Frame Scale(Frame source, int width, int height)
    {
        scaler = FF.sws_getCachedContext(scaler, source.Width, source.Height, AVPixelFormat.AV_PIX_FMT_BGRA,
            width, height, AVPixelFormat.AV_PIX_FMT_BGRA, 4 /* SWS_BICUBIC */, null, null, null);
        if (scaler == null)
            throw new OutOfMemoryException("Cannot create swscale context.");
        var destination = Frame.CreateVideo(width, height, AVPixelFormat.AV_PIX_FMT_BGRA);
        try
        {
            AVFrame* src = source;
            AVFrame* dst = destination;
            FFmpegException.Check(FF.sws_scale(scaler, (byte**)&src->data, (int*)&src->linesize, 0, src->height,
                (byte**)&dst->data, (int*)&dst->linesize));
            return destination;
        }
        catch
        {
            destination.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        FF.sws_freeContext(scaler);
        scaler = null;
        converter.Dispose();
        decoder.Dispose();
        input.Dispose();
    }
}
