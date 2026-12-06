using System;
using System.Buffers.Binary;

namespace TSCutter.Core.TransportStream.Psi;

/// <summary>PSI 分段末尾的 CRC-32/MPEG-2 计算与校验。</summary>
public static class TsPsiCrc
{
    /// <summary>按分段除末尾 4 字节外的内容计算 CRC，并写入末尾 4 字节。</summary>
    public static void Write(Span<byte> section)
    {
        var crc = Compute(section[..^4]);
        BinaryPrimitives.WriteUInt32BigEndian(section[^4..], crc);
    }

    /// <summary>含末尾 CRC 的完整分段校验结果为 0 时有效。</summary>
    public static bool IsValid(ReadOnlySpan<byte> section) => Compute(section) == 0;

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        foreach (var value in data)
        {
            crc ^= (uint)value << 24;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
        }
        return crc;
    }
}
