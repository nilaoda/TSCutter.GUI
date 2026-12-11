using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

namespace TSCutter.Core.Media;

// 把 BGRA 像素写成 8 位 RGB 的 PNG：每行按差值绝对值之和最小选择滤波方式，再整体 zlib 压缩。
public static class PngWriter
{
    private const int IdatChunkSize = 1 << 20;
    private static readonly byte[] Signature = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly uint[] CrcTable = CreateCrcTable();

    /// <summary>bgra 每行 stride 字节，前 width*4 字节为 B、G、R、A；透明度不写入。</summary>
    public static void WriteBgra(Stream output, ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (stride < width * 4 || bgra.Length < (long)stride * (height - 1) + width * 4)
            throw new ArgumentException("Pixel buffer is smaller than the image.", nameof(bgra));

        output.Write(Signature);
        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        header[8] = 8;  // 位深
        header[9] = 2;  // 真彩色 RGB
        header[10] = 0; // deflate
        header[11] = 0; // 自适应滤波
        header[12] = 0; // 不隔行
        WriteChunk(output, "IHDR"u8, header);

        var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            WriteFilteredRows(zlib, bgra, width, height, stride);
        var data = compressed.GetBuffer().AsSpan(0, (int)compressed.Length);
        for (var offset = 0; offset < data.Length; offset += IdatChunkSize)
            WriteChunk(output, "IDAT"u8, data.Slice(offset, Math.Min(IdatChunkSize, data.Length - offset)));
        WriteChunk(output, "IEND"u8, []);
    }

    private static void WriteFilteredRows(Stream zlib, ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        var rowBytes = width * 3;
        var pool = ArrayPool<byte>.Shared;
        var previous = pool.Rent(rowBytes);
        var current = pool.Rent(rowBytes);
        var candidate = pool.Rent(rowBytes + 1);
        var best = pool.Rent(rowBytes + 1);
        try
        {
            Array.Clear(previous, 0, rowBytes);
            for (var y = 0; y < height; y++)
            {
                var source = bgra.Slice(y * stride, width * 4);
                for (int x = 0, s = 0, d = 0; x < width; x++, s += 4, d += 3)
                {
                    current[d] = source[s + 2];
                    current[d + 1] = source[s + 1];
                    current[d + 2] = source[s];
                }

                var bestScore = long.MaxValue;
                for (byte filter = 0; filter <= 4; filter++)
                {
                    var score = Filter(filter, current.AsSpan(0, rowBytes), previous.AsSpan(0, rowBytes),
                        candidate.AsSpan(0, rowBytes + 1));
                    if (score < bestScore)
                    {
                        bestScore = score;
                        (best, candidate) = (candidate, best);
                    }
                }
                zlib.Write(best, 0, rowBytes + 1);
                (previous, current) = (current, previous);
            }
        }
        finally
        {
            pool.Return(previous);
            pool.Return(current);
            pool.Return(candidate);
            pool.Return(best);
        }
    }

    // 输出首字节为滤波类型；返回值把每个字节看作有符号数后取绝对值求和，越小越利于压缩。
    private static long Filter(byte type, ReadOnlySpan<byte> row, ReadOnlySpan<byte> above, Span<byte> output)
    {
        const int bpp = 3;
        output[0] = type;
        long score = 0;
        for (var i = 0; i < row.Length; i++)
        {
            int left = i >= bpp ? row[i - bpp] : 0;
            int up = above[i];
            int upLeft = i >= bpp ? above[i - bpp] : 0;
            var predictor = type switch
            {
                1 => left,
                2 => up,
                3 => (left + up) >> 1,
                4 => Paeth(left, up, upLeft),
                _ => 0
            };
            var value = (byte)(row[i] - predictor);
            output[i + 1] = value;
            score += value < 128 ? value : 256 - value;
        }
        return score;
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        var pa = Math.Abs(p - a);
        var pb = Math.Abs(p - b);
        var pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc)
            return a;
        return pb <= pc ? b : c;
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buffer, data.Length);
        output.Write(buffer);
        output.Write(type);
        output.Write(data);
        var crc = UpdateCrc(UpdateCrc(0xFFFFFFFFu, type), data) ^ 0xFFFFFFFFu;
        BinaryPrimitives.WriteUInt32BigEndian(buffer, crc);
        output.Write(buffer);
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }
}
