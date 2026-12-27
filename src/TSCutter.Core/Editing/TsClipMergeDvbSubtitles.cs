using System;
using System.Collections.Generic;
using System.Linq;
using TSCutter.Core.TransportStream.Packets;

namespace TSCutter.Core.Editing;

/// <summary>
/// 合并时一个区间的 DVB 字幕：<paramref name="Start"/> 在区间的其他包之前写入；<paramref name="Pids"/> 是处理的字幕 PID，
/// 显示时间不早于 <paramref name="EndPts"/>（源时间戳，90 kHz）的字幕属于区间之后，不写出；null 表示写到源文件末尾。
/// </summary>
public sealed record TsClipMergeDvbSubtitles(IReadOnlyList<TsDvbSubtitle> Start, IReadOnlyCollection<int> Pids, long? EndPts)
{
    // 与终点相差更多时，读到的是时间戳跳变之后的另一段。
    private const long MaximumDifference = 60 * 90_000;

    /// <summary>
    /// 该包是否属于显示时间在区间之后的字幕；从第一个这样的 PES 起，该 PID 余下的内容都是，记录在 <paramref name="ended"/>。
    /// 读不出时间戳时视为在区间内。
    /// </summary>
    internal bool IsAfterEnd(ReadOnlySpan<byte> packet, HashSet<int> ended)
    {
        var pid = (packet[1] & 0x1F) << 8 | packet[2];
        if (EndPts is not { } end || !Pids.Contains(pid))
            return false;
        // 带传输错误标志的包内容不可靠，不据此判断。
        const long wrap = 1L << 33;
        if ((packet[1] & 0xC0) == 0x40 && TsTimestampFieldCodec.TryLocatePesTimestamps(packet, out var pts, out _) &&
            (TsTimestampFieldCodec.ReadPesTimestamp(packet.Slice(pts, 5)) - end & wrap - 1) < MaximumDifference)
            ended.Add(pid);
        return ended.Contains(pid);
    }
}
