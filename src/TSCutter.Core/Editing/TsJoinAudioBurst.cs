using System;
using System.Collections.Generic;
using TSCutter.Core.TransportStream.Packets;

namespace TSCutter.Core.Editing;

// 根据源流的发包节奏限制音频 TS 包的突发量。PES 在缓冲区的停留时间和解码截止时间另行检查。
// 每个包都按完整的 188 字节计算，不假定解码器的缓冲区大小。
internal sealed class TsJoinAudioBurst
{
    private readonly long packetWork;
    private readonly int decay;
    private readonly long capacity;
    private long balance;
    private long? previousCeiling;

    private TsJoinAudioBurst(long packetWork, int decay, long capacity)
    {
        this.packetWork = packetWork;
        this.decay = decay;
        this.capacity = capacity;
    }

    internal static TsJoinAudioBurst? Create(IReadOnlyList<TsJoinPacedClock> leftClocks, IReadOnlyList<long> leftPackets,
        IReadOnlyList<TsJoinPacedClock> rightClocks, IReadOnlyList<long> rightPackets, long origin)
    {
        long work = 0;
        int decay = 0;
        var left = ReadNative(leftClocks, leftPackets);
        var right = ReadNative(rightClocks, rightPackets);
        if (decay == 0)
            return null;
        return new(work, decay, Math.Max(NativePeak(left), NativePeak(right)) + work);

        List<(long Floor, long Ceiling)> ReadNative(IReadOnlyList<TsJoinPacedClock> clocks, IReadOnlyList<long> packets)
        {
            var arrivals = new List<(long Floor, long Ceiling)>();
            var packetIndex = 0;
            for (var clockIndex = 1; clockIndex < clocks.Count; clockIndex++)
            {
                var previous = clocks[clockIndex - 1];
                var next = clocks[clockIndex];
                var count = 0;
                while (packetIndex < packets.Count && packets[packetIndex] < next.Position)
                {
                    var position = packets[packetIndex++];
                    if (!TsJoinSeamPacing.TryInterpolateTicks(previous, next, position, origin, out var arrival))
                        continue;
                    arrivals.Add(arrival);
                    count++;
                }
                if (count == 0)
                    continue;
                var ticks = TsJoinPcrSeam.Difference(next.Ticks, previous.Ticks);
                // 取各 PCR 间隔内的最大发包速率，保留包数与时钟周期数的比值，避免取整后高估排空速率。
                if (decay == 0 || count * work > decay * ticks)
                    (work, decay) = (ticks, count);
            }
            return arrivals;
        }

        long NativePeak(List<(long Floor, long Ceiling)> arrivals)
        {
            long peak = 0, backlog = 0;
            long? previousFloor = null;
            foreach (var arrival in arrivals)
            {
                var elapsed = previousFloor is { } previous ? Math.Max(0, arrival.Ceiling - previous) : 0;
                backlog = Math.Max(0, backlog - elapsed * decay) + work;
                peak = Math.Max(peak, backlog);
                previousFloor = arrival.Floor;
            }
            return peak;
        }
    }

    internal void CarryIn(long at)
    {
        balance = capacity;
        previousCeiling = at;
    }

    internal bool CanAdd((long Floor, long Ceiling) arrival) => At(arrival.Floor) <= capacity;

    internal void Add((long Floor, long Ceiling) arrival)
    {
        balance = At(arrival.Floor);
        previousCeiling = arrival.Ceiling;
    }

    private long At(long arrival)
    {
        var elapsed = previousCeiling is { } previous ? Math.Max(0, arrival - previous) : 0;
        return Math.Max(0, balance - elapsed * decay) + packetWork;
    }
}
