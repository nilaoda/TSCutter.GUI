using System;
using System.Collections.Generic;
using System.IO;
using TSCutter.Core.TransportStream.Packets;

namespace TSCutter.Core.Editing;

// Position 是包的字节偏移；Ticks 是已修正的完整 27 MHz PCR（含扩展）。
internal readonly record struct TsJoinPacedClock(long Position, long Ticks);

internal static class TsJoinSeamPacing
{
    // 每次 PCR 采样允许 ±500 ns 的误差，因此两次采样的间隔误差最多为 27 个时钟周期（27 MHz）。
    private const long SampleDistanceTolerance = 27;
    // 即使源采样给出很高的码率，也把单个接缝限制在约 1.5 MiB 的包位内。
    private const int MaximumBridgeSlots = 8192;

    // 两组 PCR 按各自在源文件中的位置排列。接缝两端实际写出的是左组最后一个和右组第一个 PCR，中间的包位数已包含 PSI。
    internal static int BridgePadding(IReadOnlyList<TsJoinPacedClock> left, IReadOnlyList<TsJoinPacedClock> right,
        int interiorSlots, string path, int pid)
    {
        if (left.Count < 2 || right.Count < 2)
            throw Error(TsJoinError.MissingPcrSample, "The seam needs neighboring native PCR samples on both sides.");

        var gap = TsJoinPcrSeam.Difference(right[0].Ticks, left[^1].Ticks);
        if (gap <= 0)
            throw Error(TsJoinError.PcrDiscontinuity, "The final PCRs at the seam do not advance.");
        if (gap > TsJoinPcrSeam.MaximumInterval)
            throw Error(TsJoinError.PcrGap, "The gap between the final PCRs at the seam is too large.");

        double minimumTicksPerSlot = 0;
        double maximumTicksPerSlot = double.PositiveInfinity;
        Observe(left);
        Observe(right);

        // 各组 PCR 间隔推算出的码率范围必须有交集。只有交集内所有码率都对应相同的整数包数时，才能补空包。
        var shortestDistance = (gap - SampleDistanceTolerance) / maximumTicksPerSlot;
        var longestDistance = (gap + SampleDistanceTolerance) / minimumTicksPerSlot;
        var roundedDistance = Math.Round(shortestDistance);
        if (roundedDistance < 1 || roundedDistance > MaximumBridgeSlots ||
            shortestDistance <= roundedDistance - 0.5 || longestDistance >= roundedDistance + 0.5)
            throw Error(TsJoinError.PcrInterval, "The native PCR cadence does not determine one bounded packet distance at the seam.");

        var available = (int)roundedDistance - 1;
        if (interiorSlots < 0 || interiorSlots > available)
            throw Error(TsJoinError.PcrInterval, "The retained packets and program tables do not fit between the seam PCRs.");
        return available - interiorSlots;

        void Observe(IReadOnlyList<TsJoinPacedClock> samples)
        {
            for (var i = 1; i < samples.Count; i++)
            {
                var previous = samples[i - 1];
                var current = samples[i];
                var elapsed = TsJoinPcrSeam.Difference(current.Ticks, previous.Ticks);
                if (previous.Position < 0 || current.Position <= previous.Position ||
                    elapsed <= SampleDistanceTolerance || elapsed > TsJoinPcrSeam.MaximumInterval)
                    throw Error(TsJoinError.PcrInterval, "A neighboring native PCR interval is not usable for slot pacing.");

                var bytes = current.Position - previous.Position;
                if (bytes % TsPacket.Size != 0)
                    throw Error(TsJoinError.PcrInterval, "The neighboring native PCRs are not packet-aligned.");
                var slots = (double)(bytes / TsPacket.Size);
                minimumTicksPerSlot = Math.Max(minimumTicksPerSlot, (elapsed - SampleDistanceTolerance) / slots);
                maximumTicksPerSlot = Math.Min(maximumTicksPerSlot, (elapsed + SampleDistanceTolerance) / slots);
                if (minimumTicksPerSlot > maximumTicksPerSlot)
                    throw Error(TsJoinError.PcrInterval, "The neighboring native PCR samples disagree on the transport rate.");
            }
        }

        InvalidDataException Error(TsJoinError code, string diagnostic) =>
            TsJoinFailure.Create(code, path, $"{diagnostic} ({path})", pid);
    }

    internal static bool PreservesHead(TsJoinPacedClock nativePrevious, TsJoinPacedClock bridgeStart,
        TsJoinPacedClock first, long headStart)
    {
        // 两条插值线在首个 PCR 处相交，因此首个保留包的时间偏差最大。取整造成的延迟最多允许一个包的传输时间。
        return TryInterpolateTicks(nativePrevious, first, headStart, first.Ticks, out var native) &&
            TryInterpolateTicks(nativePrevious, first, headStart + TsPacket.Size, first.Ticks, out var next) &&
            TryInterpolateTicks(bridgeStart, first, headStart, first.Ticks, out var output) &&
            output.Floor >= native.Ceiling - SampleDistanceTolerance && output.Ceiling <= next.Floor + SampleDistanceTolerance;
    }

    internal static bool FitsOmittedSample(TsJoinPacedClock omitted, (long Floor, long Ceiling) emitted, long origin)
    {
        var ticks = TsJoinPcrSeam.Difference(omitted.Ticks, origin);
        return ticks >= emitted.Ceiling - SampleDistanceTolerance && ticks <= emitted.Floor + SampleDistanceTolerance;
    }

    // 只在相邻且连续的有效 PCR 之间按包位插值，不向外推算。仍用下一次实际采样的 PCR 检查解码截止时间。
    // 调用方须先将接缝两端换算到同一字节坐标系。比较源流和输出流时，用同一个邻近的 PCR 作为时间原点。
    internal static bool TryInterpolateTicks(TsJoinPacedClock previous, TsJoinPacedClock next, long position,
        long originTicks, out (long Floor, long Ceiling) ticks)
    {
        ticks = default;
        var elapsed = TsJoinPcrSeam.Difference(next.Ticks, previous.Ticks);
        if (elapsed is <= 0 or > TsJoinPcrSeam.MaximumInterval || position < previous.Position || position > next.Position)
            return false;

        var bytes = (Int128)next.Position - previous.Position;
        var offset = (Int128)position - previous.Position;
        if (bytes <= 0 || bytes % TsPacket.Size != 0 || offset % TsPacket.Size != 0)
            return false;

        var (whole, remainder) = Int128.DivRem(elapsed * offset, bytes);
        var floor = TsJoinPcrSeam.Difference(previous.Ticks, originTicks) + (long)whole;
        ticks = (floor, floor + (remainder == 0 ? 0 : 1));
        return true;
    }
}
