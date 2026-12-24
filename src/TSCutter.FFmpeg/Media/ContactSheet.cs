using System;
using System.Collections.Generic;
using System.IO;
using FFmpeg.AutoGen.Abstractions;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// 把若干 BGRA 画面排成网格并编码为 JPEG：按行从左到右排列，每格内画面保持比例居中、空余处为黑色，
/// 格与格之间留出灰色间隔，便于一次查看一段时间内的多个画面并区分各格；可在每格左上角叠加序号与时间等短标签。
/// </summary>
/// <summary>格子的边框：保留在片段内（绿色）、剪掉（红色），或空格（只留底色，不画画面、叉和标签）。</summary>
public enum TileBorder
{
    None,
    Kept,
    Removed,
    Empty
}

public static unsafe class ContactSheet
{
    /// <summary>格与格之间、网格四周的默认间隔（像素）。</summary>
    public const int DefaultGap = 4;

    private const byte GapLevel = 0x60;

    /// <summary>网格图的尺寸；JPEG 按 4:2:0 编码，宽高取偶数。</summary>
    public static (int Width, int Height) Size(int count, int columns, int tileWidth, int tileHeight, int gap = DefaultGap)
    {
        var rows = (count + columns - 1) / columns;
        var cols = Math.Min(count, columns);
        return (Even(cols * tileWidth + (cols + 1) * gap), Even(rows * tileHeight + (rows + 1) * gap));
    }

    /// <summary>
    /// 按格放置 <paramref name="tiles"/>（每个画面都不大于一格）并编码为 JPEG。给出 <paramref name="labels"/> 时，
    /// 每格左上角叠加对应的标签（见 <see cref="DrawLabel"/>）；按格子而不是画面的尺寸放置，比例不同、两侧留黑的画面也能放下。
    /// 画面为 null 的格子表示没有画面（例如解码失败），画成深灰底上的浅灰叉，与黑场区分开。
    /// 给出 <paramref name="borders"/> 时，按格在画面内侧画绿色或红色边框，标为空格的格子只留底色。
    /// </summary>
    public static byte[] Compose(IReadOnlyList<Frame?> tiles, int columns, int tileWidth, int tileHeight, int quality,
        int gap = DefaultGap, IReadOnlyList<string>? labels = null, IReadOnlyList<TileBorder>? borders = null)
    {
        if (tiles.Count == 0)
            throw new ArgumentException("At least one tile is required.", nameof(tiles));
        var (width, height) = Size(tiles.Count, columns, tileWidth, tileHeight, gap);
        using var sheet = Frame.CreateVideo(width, height, AVPixelFormat.AV_PIX_FMT_BGRA);
        var stride = sheet.Linesize[0];
        var pixels = new Span<byte>(sheet.Data[0], stride * height);
        Fill(pixels, stride, 0, 0, width, height, GapLevel);
        for (var i = 0; i < tiles.Count; i++)
        {
            var cellX = gap + i % columns * (tileWidth + gap);
            var cellY = gap + i / columns * (tileHeight + gap);
            var border = borders is not null && i < borders.Count ? borders[i] : TileBorder.None;
            if (border == TileBorder.Empty)
                continue;
            if (tiles[i] is not { } tile)
                DrawMissing(pixels, stride, cellX, cellY, tileWidth, tileHeight);
            else
            {
                if (tile.Format != (int)AVPixelFormat.AV_PIX_FMT_BGRA || tile.Width > tileWidth || tile.Height > tileHeight)
                    throw new ArgumentException("Tiles must be BGRA and fit in a cell.", nameof(tiles));
                Fill(pixels, stride, cellX, cellY, tileWidth, tileHeight, 0);
                var x = cellX + (tileWidth - tile.Width) / 2;
                var y = cellY + (tileHeight - tile.Height) / 2;
                var source = new ReadOnlySpan<byte>(tile.Data[0], tile.Linesize[0] * tile.Height);
                for (var row = 0; row < tile.Height; row++)
                    source.Slice(row * tile.Linesize[0], tile.Width * 4).CopyTo(pixels.Slice((y + row) * stride + x * 4));
            }
            if (border != TileBorder.None)
                DrawBorder(pixels, stride, cellX, cellY, tileWidth, tileHeight, border == TileBorder.Kept);
            if (labels is not null && i < labels.Count)
                DrawLabel(pixels, stride, cellX, cellY, tileWidth, tileHeight, labels[i]);
        }
        using var output = new MemoryStream();
        JpegFrameEncoder.Encode(sheet, quality, output);
        return output.ToArray();
    }

    /// <summary>把矩形区域填成不透明的灰度色。</summary>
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

    /// <summary>在格子内侧画约格高 1/30 粗（至少 3 像素）的边框：保留为绿色，剪掉为红色。</summary>
    internal static void DrawBorder(Span<byte> pixels, int stride, int x, int y, int width, int height, bool kept)
    {
        var thickness = Math.Max(3, height / 30);
        // BGRA：绿色 (0, 200, 0)，红色 (220, 0, 0)。
        ReadOnlySpan<byte> color = kept ? [0x00, 0xc8, 0x00, 0xff] : [0x00, 0x00, 0xdc, 0xff];
        for (var row = y; row < y + height; row++)
        {
            var edge = row < y + thickness || row >= y + height - thickness;
            for (var column = x; column < x + width; column++)
                if (edge || column < x + thickness || column >= x + width - thickness)
                    color.CopyTo(pixels.Slice(row * stride + column * 4, 4));
        }
    }

    private const byte MissingLevel = 0x30;
    private const byte MissingCrossLevel = 0xa0;

    /// <summary>没有画面的格子：深灰底，两条对角线画成约格高 1/30粗（至少 3 像素）的浅灰叉。</summary>
    internal static void DrawMissing(Span<byte> pixels, int stride, int x, int y, int width, int height)
    {
        Fill(pixels, stride, x, y, width, height, MissingLevel);
        var half = Math.Max(1, height / 60);
        for (var row = 0; row < height; row++)
        {
            var along = (int)Math.Round(row * (width - 1) / (double)Math.Max(1, height - 1));
            foreach (var center in new[] { along, width - 1 - along })
            {
                var from = Math.Max(0, center - half);
                var to = Math.Min(width - 1, center + half);
                pixels.Slice((y + row) * stride + (x + from) * 4, (to - from + 1) * 4).Fill(MissingCrossLevel);
            }
        }
    }

    private static int Even(int value) => value + (value & 1);

    /// <summary>黑场判断：亮度高于此值（0–255）的像素算作有内容。</summary>
    private const int BlackLumaThreshold = 40;

    /// <summary>有内容的像素不超过画面的这一比例时算作黑场，留出余量给黑场上仍叠着的台标。</summary>
    private const double BlackContentFraction = 0.02;

    /// <summary>
    /// BGRA 画面是否几乎全黑（黑场）。节目与插播之间通常隔着黑场或淡入淡出，标出黑场便于定位交界；
    /// 黑场上叠着的小台标不影响判断，淡入淡出中较暗但看得出内容的画面不算黑场。
    /// </summary>
    public static bool IsBlack(Frame frame) => !HasMorePixels(frame, BlackLumaThreshold, byte.MaxValue, BlackContentFraction);

    /// <summary>微亮像素的亮度下限（0–255）：高于压缩噪声，低于暗部画面的常见亮度；上限为 <see cref="BlackLumaThreshold"/>。</summary>
    private const int FaintLumaThreshold = 8;

    /// <summary>微亮的像素超过画面的这一比例时算作隐约有画面，留出余量给台标边缘的过渡像素。</summary>
    private const double FaintContentFraction = 0.01;

    /// <summary>
    /// 几乎全黑的画面中是否隐约看得到内容，例如夜景。真正的黑场除了台标几乎没有亮度，暗画面则有成片的微亮像素。
    /// 只对 <see cref="IsBlack"/> 判为黑场的画面有意义。只有一小块灯光、其余全黑的画面与带台标的黑场分不开，可能判为没有。
    /// </summary>
    public static bool HasFaintPicture(Frame frame) => HasMorePixels(frame, FaintLumaThreshold, BlackLumaThreshold, FaintContentFraction);

    /// <summary>亮度高于 <paramref name="above"/>、不高于 <paramref name="upTo"/> 的像素是否超过 BGRA 画面的给定比例。</summary>
    private static bool HasMorePixels(Frame frame, int above, int upTo, double fraction)
    {
        if (frame.Format != (int)AVPixelFormat.AV_PIX_FMT_BGRA)
            throw new ArgumentException("The frame must be BGRA.", nameof(frame));
        var stride = frame.Linesize[0];
        var pixels = new ReadOnlySpan<byte>(frame.Data[0], stride * frame.Height);
        var limit = (long)(frame.Width * (long)frame.Height * fraction);
        var count = 0L;
        for (var row = 0; row < frame.Height; row++)
        {
            var line = pixels.Slice(row * stride, frame.Width * 4);
            for (var offset = 0; offset < line.Length; offset += 4)
            {
                // BT.601 亮度，整数运算：B、G、R 的权重约为 0.114、0.587、0.299。
                var luma = (line[offset] * 29 + line[offset + 1] * 150 + line[offset + 2] * 77) >> 8;
                if (luma > above && luma <= upTo && ++count > limit)
                    return true;
            }
        }
        return false;
    }

    /// <summary>提亮暗部的伽马值：亮度 8 提到约 53，纯黑仍是纯黑。</summary>
    private const double BrightenGamma = 2.2;

    /// <summary>
    /// 就地提亮 BGRA 画面的暗部，让几乎全黑的画面中隐约的内容看得出来；真正的黑场提亮后仍是黑的。
    /// </summary>
    public static void Brighten(Frame frame)
    {
        if (frame.Format != (int)AVPixelFormat.AV_PIX_FMT_BGRA)
            throw new ArgumentException("The frame must be BGRA.", nameof(frame));
        Span<byte> levels = stackalloc byte[256];
        for (var i = 0; i < levels.Length; i++)
            levels[i] = (byte)Math.Round(255 * Math.Pow(i / 255.0, 1 / BrightenGamma));
        var stride = frame.Linesize[0];
        var pixels = new Span<byte>(frame.Data[0], stride * frame.Height);
        for (var row = 0; row < frame.Height; row++)
        {
            var line = pixels.Slice(row * stride, frame.Width * 4);
            for (var offset = 0; offset < line.Length; offset += 4)
            {
                line[offset] = levels[line[offset]];
                line[offset + 1] = levels[line[offset + 1]];
                line[offset + 2] = levels[line[offset + 2]];
            }
        }
    }

    /// <summary>标签字形的宽高（像素，放大前）与字间距。</summary>
    private const int GlyphWidth = 5;
    private const int GlyphHeight = 7;
    private const int GlyphSpacing = 1;
    private const int LabelPadding = 2;

    /// <summary>画面宽于此值时标签放大一倍，大格子里也看得清。</summary>
    private const int LargeLabelTileWidth = 240;

    /// <summary>
    /// 在 BGRA 画面区域（左上角 <paramref name="x"/>,<paramref name="y"/>，宽 <paramref name="width"/>、高 <paramref name="height"/>）的左上角
    /// 画出白色标签，底色把原画面压暗，画面内容仍隐约可见。只支持数字、冒号、句点、空格和 #，其他字符画成空白。
    /// 标签只占左上角一小块，避开常在右上角的台标和常在左下角的节目时间角标。区域放不下时不画，返回 false。
    /// </summary>
    public static bool DrawLabel(Span<byte> pixels, int stride, int x, int y, int width, int height, string text)
    {
        if (text.Length == 0)
            return false;
        var scale = width > LargeLabelTileWidth ? 2 : 1;
        int BoxWidth(int s) => (text.Length * (GlyphWidth + GlyphSpacing) - GlyphSpacing + LabelPadding * 2) * s;
        if (BoxWidth(scale) > width)
            scale = 1;
        var boxWidth = BoxWidth(scale);
        var boxHeight = (GlyphHeight + LabelPadding * 2) * scale;
        if (boxWidth > width || boxHeight > height)
            return false;

        for (var row = y; row < y + boxHeight; row++)
        {
            var line = pixels.Slice(row * stride + x * 4, boxWidth * 4);
            for (var offset = 0; offset < line.Length; offset += 4)
            {
                line[offset] = (byte)(line[offset] / 4);
                line[offset + 1] = (byte)(line[offset + 1] / 4);
                line[offset + 2] = (byte)(line[offset + 2] / 4);
            }
        }
        for (var index = 0; index < text.Length; index++)
        {
            if (Glyph(text[index]) is not { } glyph)
                continue;
            var left = x + (LabelPadding + index * (GlyphWidth + GlyphSpacing)) * scale;
            var top = y + LabelPadding * scale;
            for (var row = 0; row < GlyphHeight; row++)
            for (var column = 0; column < GlyphWidth; column++)
            {
                if ((glyph[row] >> (GlyphWidth - 1 - column) & 1) == 0)
                    continue;
                for (var dy = 0; dy < scale; dy++)
                    pixels.Slice((top + row * scale + dy) * stride + (left + column * scale) * 4, scale * 4).Fill(0xff);
            }
        }
        return true;
    }

    /// <summary>5×7 点阵字形，每行 5 位，高位在左。</summary>
    private static byte[]? Glyph(char character) => character switch
    {
        '0' => [0b01110, 0b10001, 0b10011, 0b10101, 0b11001, 0b10001, 0b01110],
        '1' => [0b00100, 0b01100, 0b00100, 0b00100, 0b00100, 0b00100, 0b01110],
        '2' => [0b01110, 0b10001, 0b00001, 0b00010, 0b00100, 0b01000, 0b11111],
        '3' => [0b11111, 0b00010, 0b00100, 0b00010, 0b00001, 0b10001, 0b01110],
        '4' => [0b00010, 0b00110, 0b01010, 0b10010, 0b11111, 0b00010, 0b00010],
        '5' => [0b11111, 0b10000, 0b11110, 0b00001, 0b00001, 0b10001, 0b01110],
        '6' => [0b00110, 0b01000, 0b10000, 0b11110, 0b10001, 0b10001, 0b01110],
        '7' => [0b11111, 0b00001, 0b00010, 0b00100, 0b01000, 0b01000, 0b01000],
        '8' => [0b01110, 0b10001, 0b10001, 0b01110, 0b10001, 0b10001, 0b01110],
        '9' => [0b01110, 0b10001, 0b10001, 0b01111, 0b00001, 0b00010, 0b01100],
        ':' => [0b00000, 0b01100, 0b01100, 0b00000, 0b01100, 0b01100, 0b00000],
        '.' => [0b00000, 0b00000, 0b00000, 0b00000, 0b00000, 0b01100, 0b01100],
        '#' => [0b01010, 0b01010, 0b11111, 0b01010, 0b11111, 0b01010, 0b01010],
        _ => null
    };
}
