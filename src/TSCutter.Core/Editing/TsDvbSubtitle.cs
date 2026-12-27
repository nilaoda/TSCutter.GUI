using System;
using TSCutter.Core.TransportStream.Packets;

namespace TSCutter.Core.Editing;

/// <summary>一条补写的 DVB 字幕：<paramref name="Pts"/> 为源时间戳（90 kHz），<paramref name="Data"/> 为以 0x0F 开头的各字幕段。</summary>
public sealed record TsDvbSubtitle(int Pid, long Pts, byte[] Data)
{
    private const int HeaderSize = 14;
    /// <summary>一个 PES 能放下的字幕数据长度。</summary>
    public const int MaximumDataSize = ushort.MaxValue - (HeaderSize + 3 - 6);

    /// <summary>封为 PES，显示时间为 <paramref name="pts"/>。</summary>
    public static byte[] CreatePes(ReadOnlySpan<byte> data, long pts)
    {
        var pes = new byte[HeaderSize + data.Length + 3];
        var length = pes.Length - 6;
        ArgumentOutOfRangeException.ThrowIfGreaterThan(data.Length, MaximumDataSize);
        ReadOnlySpan<byte> header = [0, 0, 1, 0xBD, (byte)(length >> 8), (byte)length, 0x84, 0x80, 5, 0x21];
        header.CopyTo(pes);
        TsTimestampFieldCodec.WritePesTimestamp(pes.AsSpan(9, 5), pts, preserveFirstMarkerBit: false);
        // DVB 字幕的数据标识与流编号，末尾为结束标记。
        pes[HeaderSize] = 0x20;
        data.CopyTo(pes.AsSpan(HeaderSize + 2));
        pes[^1] = 0xFF;
        return pes;
    }
}
