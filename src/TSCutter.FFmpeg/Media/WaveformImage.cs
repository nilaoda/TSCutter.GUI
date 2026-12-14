using System;
using System.Collections.Generic;
using System.IO;
using FFmpeg.AutoGen.Abstractions;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// 把一段音频的峰值画成波形图并编码为 JPEG：每列一个峰值，自底向上画成竖线，高度按分贝刻度（与桌面端导航条波形相同）；
/// 没有音频数据的列画成灰底，与静音区分开。顶部一条标签带，在给出的位置画竖线并标出时间等短标签。
/// </summary>
public static unsafe class WaveformImage
{
    /// <summary>顶部标签带的高度：放大一倍的标签恰好放下。</summary>
    public const int LabelStripHeight = 22;

    private const byte LabelStripLevel = 0x30;
    private const byte BackgroundLevel = 0x10;
    private const byte NoDataLevel = 0x48;
    private const byte DecibelLineLevel = 0x34;
    private const byte MarkLevel = 0x80;

    /// <summary>
    /// <paramref name="peaks"/> 每项一列（满刻度为 1，NaN 表示没有音频数据），图宽即列数（取偶数）；
    /// 高度 <paramref name="height"/> 含标签带。波形区底部为 -<paramref name="rangeDb"/> dBFS，顶部为 0 dBFS，
    /// 每 20 dB 画一条淡横线。<paramref name="marks"/> 给出竖线的横坐标与标签，标签放不下时只画竖线。
    /// </summary>
    public static byte[] Compose(IReadOnlyList<float> peaks, int height, double rangeDb,
        IReadOnlyList<(int X, string Label)> marks, int quality)
    {
        if (peaks.Count == 0 || height <= LabelStripHeight + 1 || rangeDb <= 0)
            throw new ArgumentException("At least one column and room for the waveform are required.");
        var width = peaks.Count + (peaks.Count & 1);
        height += height & 1;
        using var image = Frame.CreateVideo(width, height, AVPixelFormat.AV_PIX_FMT_BGRA);
        var stride = image.Linesize[0];
        var pixels = new Span<byte>(image.Data[0], stride * height);
        var top = LabelStripHeight;
        var bottom = height - 1;
        var waveHeight = bottom - top;
        Fill(pixels, stride, 0, 0, width, top, LabelStripLevel);
        Fill(pixels, stride, 0, top, width, height - top, BackgroundLevel);
        for (var column = 0; column < peaks.Count; column++)
            if (float.IsNaN(peaks[column]))
                Fill(pixels, stride, column, top, 1, height - top, NoDataLevel);
        for (var decibels = 20.0; decibels < rangeDb; decibels += 20)
        {
            var y = top + (int)Math.Round(decibels / rangeDb * waveHeight);
            for (var column = 0; column < peaks.Count; column++)
                if (!float.IsNaN(peaks[column]))
                    Fill(pixels, stride, column, y, 1, 1, DecibelLineLevel);
        }
        foreach (var (x, _) in marks)
            if (x >= 0 && x < width)
                Fill(pixels, stride, x, 0, 1, height, MarkLevel);
        for (var column = 0; column < peaks.Count; column++)
        {
            var peak = peaks[column];
            if (float.IsNaN(peak) || peak <= 0)
                continue;
            var level = Math.Clamp(1 + 20 * Math.Log10(peak) / rangeDb, 0, 1);
            var bar = (int)Math.Round(level * waveHeight);
            for (var y = bottom - bar + 1; y <= bottom; y++)
            {
                var pixel = pixels.Slice(y * stride + column * 4, 4);
                pixel[0] = 0x90;
                pixel[1] = 0xe0;
                pixel[2] = 0x90;
                pixel[3] = 0xff;
            }
        }
        foreach (var (x, label) in marks)
            if (x >= 0 && x + 1 < width)
                ContactSheet.DrawLabel(pixels, stride, x + 1, 0, width - x - 1, top, label);
        using var output = new MemoryStream();
        JpegFrameEncoder.Encode(image, quality, output);
        return output.ToArray();
    }

    private static void Fill(Span<byte> pixels, int stride, int x, int y, int width, int height, byte level)
    {
        for (var row = y; row < y + height; row++)
        {
            var line = pixels.Slice(row * stride + x * 4, width * 4);
            for (var offset = 0; offset < line.Length; offset += 4)
            {
                line[offset] = level;
                line[offset + 1] = level;
                line[offset + 2] = level;
                line[offset + 3] = 0xff;
            }
        }
    }
}
