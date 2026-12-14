using TSCutter.Core.TransportStream.Packets;

namespace TSCutter.Core.Editing;

/// <summary>单片段复制的边界规则。</summary>
public static class TsClipRange
{
    /// <summary>
    /// 188 字节 TS 按字节范围原样返回，由复制时的范围校验处理越界。
    /// 192 字节 M2TS：起点为 0 时取第一个包的附加头起点，终点为负数时取按包对齐的源结尾；
    /// 两端必须落在包边界、在源长度内且终点大于起点，否则返回 null。
    /// </summary>
    public static (long Start, long End)? Resolve(TsPacketLayout layout, long sourceLength, long start, long end)
    {
        if (!layout.IsM2ts)
            return (start, end);
        if (start == 0)
            start = layout.PacketOffset;
        if (end < 0)
            end = layout.AlignPosition(sourceLength);
        if (start < layout.PacketOffset || end <= start || end > sourceLength ||
            !layout.IsAligned(start) || !layout.IsAligned(end))
            return null;
        return (start, end);
    }
}
