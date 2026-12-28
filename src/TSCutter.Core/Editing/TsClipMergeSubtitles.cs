using System;
using System.Collections.Generic;
using TSCutter.Core.TransportStream.Packets;

namespace TSCutter.Core.Editing;

/// <summary>一条补写的字幕：<paramref name="Pts"/> 为源时间戳（90 kHz），<paramref name="Data"/> 为 DVB 或 PGS 的各字幕段。</summary>
public sealed record TsClipMergeSubtitle(int Pid, long Pts, byte[] Data, bool IsPgs)
{
    /// <summary>封为一个或多个 PES，显示时间为 <paramref name="pts"/>。</summary>
    internal IReadOnlyList<byte[]> CreatePes(long pts) => IsPgs ? TsSubtitlePes.CreatePgs(Data, pts) : [TsSubtitlePes.CreateDvb(Data, pts)];
}

/// <summary>
/// 合并时一个区间的 DVB 与 PGS 字幕：<paramref name="start"/> 在区间的其他包之前写入；<paramref name="pids"/> 是处理的字幕 PID，
/// 其中 <paramref name="pgsPids"/> 为 PGS。显示时间不早于 <paramref name="endPts"/>（源时间戳，90 kHz）的字幕属于区间之后，不写出；
/// null 表示写到源文件末尾。
/// </summary>
public sealed class TsClipMergeSubtitles(IReadOnlyList<TsClipMergeSubtitle> start, IReadOnlyCollection<int> pids,
    IReadOnlyCollection<int> pgsPids, long? endPts)
{
    // 与终点相差更多时，读到的是时间戳跳变之后的另一段。
    private const long MaximumDifference = 60 * 90_000;
    private const byte PresentationSegment = 0x16;

    private readonly HashSet<int> pids = [.. pids];
    private readonly HashSet<int> pgsPids = [.. pgsPids];
    // 还没有遇到完整显示集合的 PGS，以及已经到达终点的字幕。
    private readonly HashSet<int> waiting = [.. pgsPids];
    private readonly HashSet<int> ended = [];

    public IReadOnlyList<TsClipMergeSubtitle> Start => start;
    public IReadOnlyCollection<int> Pids => pids;

    /// <summary>
    /// 按顺序检查区间内的包，返回它是否属于区间之外的字幕：显示时间在终点之后的，以及起点之前开始的 PGS 显示集合余下的部分
    /// （整个集合已经补写）。读不出时间戳时视为在区间内；带传输错误标志的包内容不可靠，不据此判断。
    /// </summary>
    internal bool IsOutside(ReadOnlySpan<byte> packet)
    {
        var pid = (packet[1] & 0x1F) << 8 | packet[2];
        if (!pids.Contains(pid) || (packet[1] & 0x80) != 0)
            return ended.Contains(pid);
        if ((packet[1] & 0x40) != 0 && StartsSubtitle(packet, pid))
        {
            waiting.Remove(pid);
            const long wrap = 1L << 33;
            if (endPts is { } end && TsTimestampFieldCodec.TryLocatePesTimestamps(packet, out var pts, out _) &&
                (TsTimestampFieldCodec.ReadPesTimestamp(packet.Slice(pts, 5)) - end & wrap - 1) < MaximumDifference)
                ended.Add(pid);
        }
        return ended.Contains(pid) || waiting.Contains(pid);
    }

    // PGS 的一个显示集合分为多个 PES，只有第一个（PCS）带显示时间；读不到段类型时按集合的开头处理。
    private bool StartsSubtitle(ReadOnlySpan<byte> packet, int pid)
    {
        if (!pgsPids.Contains(pid))
            return true;
        var payload = (packet[3] & 0x20) != 0 ? 5 + packet[4] : 4;
        if (payload + 9 > packet.Length)
            return true;
        var segment = payload + 9 + packet[payload + 8];
        return segment >= packet.Length || packet[segment] == PresentationSegment;
    }
}
