using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using TSCutter.Core.TransportStream.Packets;

namespace TSCutter.Core.Editing;

/// <summary>把补写的字幕封为 PES。</summary>
public static class TsSubtitlePes
{
    private const int HeaderSize = 14;
    private const int SegmentHeaderSize = 3;
    /// <summary>一个 PES 能放下的 DVB 字幕数据长度。</summary>
    public const int MaximumDvbDataSize = ushort.MaxValue - (HeaderSize + 3 - 6);

    /// <summary>以 0x0F 开头的各 DVB 字幕段封为一个 PES。</summary>
    public static byte[] CreateDvb(ReadOnlySpan<byte> data, long pts)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(data.Length, MaximumDvbDataSize);
        // DVB 字幕的数据标识与流编号，末尾为结束标记。
        return Create([0x20, 0, .. data, 0xFF], pts);
    }

    /// <summary>
    /// 一个 PGS 显示集合的每一段各封为一个 PES。时间依次占一个 90 kHz 刻度，最后一段早于 <paramref name="pts"/> 一个刻度：
    /// 时间都不相同，也早于此刻开始的下一个集合。
    /// </summary>
    public static IReadOnlyList<byte[]> CreatePgs(ReadOnlySpan<byte> data, long pts)
    {
        var segments = new List<byte[]>();
        while (data.Length >= SegmentHeaderSize)
        {
            var size = SegmentHeaderSize + BinaryPrimitives.ReadUInt16BigEndian(data[1..]);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(size, data.Length, nameof(data));
            segments.Add(data[..size].ToArray());
            data = data[size..];
        }
        var result = new byte[segments.Count][];
        for (var index = 0; index < result.Length; index++)
            result[index] = Create(segments[index], pts - result.Length + index);
        return result;
    }

    private static byte[] Create(ReadOnlySpan<byte> payload, long pts)
    {
        var pes = new byte[HeaderSize + payload.Length];
        // 超出长度字段的范围时写 0，表示长度不定。
        var length = pes.Length - 6 <= ushort.MaxValue ? pes.Length - 6 : 0;
        ReadOnlySpan<byte> header = [0, 0, 1, 0xBD, (byte)(length >> 8), (byte)length, 0x84, 0x80, 5, 0x21];
        header.CopyTo(pes);
        TsTimestampFieldCodec.WritePesTimestamp(pes.AsSpan(9, 5), pts & (1L << 33) - 1, preserveFirstMarkerBit: false);
        payload.CopyTo(pes.AsSpan(HeaderSize));
        return pes;
    }
}
