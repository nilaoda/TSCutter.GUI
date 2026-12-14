using System;

namespace TSCutter.Core.TransportStream.Packets;

/// <summary>188 字节传输包的基本常量与同步点定位。</summary>
public static class TsPacket
{
    public const int Size = 188;
    public const byte SyncByte = 0x47;

    /// <summary>
    /// 查找连续四个按 <paramref name="stride"/> 间隔出现 0x47 的位置，返回包起点（含附加头）；未找到时返回 -1。
    /// </summary>
    public static int FindSync(ReadOnlySpan<byte> data, int stride = Size, int prefixSize = 0,
        bool requireCompleteProbe = false)
    {
        if (stride <= 0 || prefixSize < 0 || prefixSize >= stride)
            return -1;
        var minimumProbeBytes = 3L * stride + prefixSize + 1;
        if (requireCompleteProbe && prefixSize > 0)
            minimumProbeBytes = Math.Max(minimumProbeBytes, TsPacketLayout.SyncProbeOverlapBytes);
        var limit = data.Length - minimumProbeBytes + 1;
        for (var index = 0; index < limit; index++)
        {
            var sync = index + prefixSize;
            if (data[sync] == SyncByte &&
                data[sync + stride] == SyncByte &&
                data[sync + stride * 2] == SyncByte &&
                data[sync + stride * 3] == SyncByte)
                return TsPacketLayout.PreferPacketSync(data, sync, stride) - prefixSize;
        }
        return -1;
    }
}
