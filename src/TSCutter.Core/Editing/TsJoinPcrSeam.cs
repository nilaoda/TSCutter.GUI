using System;
using System.Collections.Generic;
using System.IO;
using TSCutter.Core.TransportStream.Packets;

namespace TSCutter.Core.Editing;

// 在拼接处单独调整 PCR，避免因两段的解码缓冲延迟不同而推迟音视频播放。
internal sealed class TsJoinPcrSeam
{
    private const long Wrap = (1L << 33) * 300;
    internal const long MaximumInterval = 27_000_000 / 10;
    private const long MaximumAdvance = 27_000_000;
    private readonly Dictionary<int, long> deadlines = [];
    private readonly HashSet<int> encoded = [];
    private long? lastOutput;
    private long lastInterval;
    private long lastInput;
    private long mediaCorrection;
    private long advance;
    private bool first;
    private long? pendingDeadline;
    private string source = "";

    public void Begin(long input, long correction90k, string path, bool regenerateClock = false)
    {
        source = path;
        deadlines.Clear();
        encoded.Clear();
        pendingDeadline = null;
        first = true;
        mediaCorrection = correction90k % (1L << 33) * 300;
        advance = 0;
        if (lastOutput is not { } previous)
            return;

        var delta = Difference(input + mediaCorrection, previous);
        // 补片重新交织时，输出 PCR 由 TsJoinPacketMux 按解码时间重新采样，仍拒绝超出时钟相位上限的跳变。
        if (delta > (regenerateClock ? MaximumAdvance : MaximumInterval))
            throw UnsafeClock(TsJoinError.PcrGap, "the gap between PCR samples is too large");
        if (delta > 0)
            return;
        var interval = lastInterval is > 0 and <= MaximumInterval ? lastInterval : MaximumInterval / 3;
        advance = interval - delta;
        if (advance > MaximumAdvance)
            throw UnsafeClock(TsJoinError.PcrPhase, "the two PCR phases are too far apart");
    }

    public bool Write(Span<byte> packet, long input, bool sourceDiscontinuity)
    {
        var atSeam = first && lastOutput.HasValue;
        // 只缩短接缝附近已确认向前推进的 PCR 间隔，最多缩短一半。追上源时钟后，恢复原采样间隔。
        var adjusting = advance > 0;
        if (adjusting)
        {
            if (sourceDiscontinuity)
                throw UnsafeClock(TsJoinError.PcrReset, "a source clock reset intersects the PCR transition");
            if (!first)
            {
                var interval = Difference(input, lastInput);
                if (interval is < 0 or > MaximumInterval)
                    throw UnsafeClock(TsJoinError.PcrInterval, "a source PCR interval cannot be used for the transition");
                advance -= Math.Min(advance, interval / 2);
            }
        }

        var value = WrapClock(input + mediaCorrection + advance);
        if (pendingDeadline is { } deadline && Difference(deadline, value) <= 0)
            throw UnsafeClock(TsJoinError.LatePes, "an audio or video PES would arrive too late for its DTS");
        pendingDeadline = null;
        if (lastOutput is { } previous && !sourceDiscontinuity)
        {
            var delta = Difference(value, previous);
            if (adjusting && (delta < 0 || delta > MaximumInterval))
                throw UnsafeClock(TsJoinError.PcrDiscontinuity, "rewriting the PCR would create a new clock discontinuity");
            if (delta > 0)
                lastInterval = delta;
        }
        lastInput = input;
        lastOutput = value;
        first = false;
        if (value != input)
        {
            var extension = (int)(value % 300);
            TsTimestampFieldCodec.WritePcrBase(packet[6..11], value / 300);
            packet[10] = (byte)((packet[10] & 0xFE) | (extension >> 8));
            packet[11] = (byte)extension;
        }
        return atSeam;
    }

    public void ObservePayload(int pid, bool startsPes, long? dts, bool atSeamClock, bool encodedVideo)
    {
        if (startsPes)
        {
            if (dts is { } value)
                deadlines[pid] = WrapClock(value * 300 + mediaCorrection);
            else
                deadlines.Remove(pid);
            if (encodedVideo)
                encoded.Add(pid);
            else
                encoded.Remove(pid);
        }
        var afterPreviousRange = first && lastOutput.HasValue;
        if (advance == 0 && !afterPreviousRange && !atSeamClock && !encoded.Contains(pid))
            return;
        if (!deadlines.TryGetValue(pid, out var deadline))
            throw UnsafeClock(TsJoinError.DtsUnknown, $"cannot verify the decoding time of PID 0x{pid:X4}", pid);
        // 包到达的时间不能早于已写出的 PCR，也不能早于自身携带的 PCR。段内直拷保留的源时钟异常不在这里修复。
        if (lastOutput is { } previous && Difference(deadline, previous) <= 0)
            throw UnsafeClock(TsJoinError.DtsPassed, "an audio or video PES is already past its DTS", pid);
        if (advance == 0)
            return;
        // 下一 PCR 的采样位置是此前载荷到达时间的保守上界，不按平均码率猜测包到达时间。
        if (pendingDeadline is not { } pending || Difference(deadline, pending) < 0)
            pendingDeadline = deadline;
    }

    public void Complete()
    {
        if (pendingDeadline is not null)
            throw UnsafeClock(TsJoinError.MissingPcrSample, "a PES in the PCR transition has no following verified clock sample");
    }

    public static bool TryRead(ReadOnlySpan<byte> packet, TsPacketInfo info, out long value)
    {
        value = 0;
        if (!info.IsValid || info.TransportError || !info.HasPcr)
            return false;
        var extension = ((packet[10] & 1) << 8) | packet[11];
        if (extension >= 300)
            return false;
        value = TsTimestampFieldCodec.ReadPcrBase(packet[6..11]) * 300 + extension;
        return true;
    }

    private static long WrapClock(long value) => (value % Wrap + Wrap) % Wrap;

    internal static long Difference(long next, long previous)
    {
        var delta = WrapClock(next - previous);
        return delta > Wrap / 2 ? delta - Wrap : delta;
    }

    private InvalidDataException UnsafeClock(TsJoinError code, string reason, int? pid = null) =>
        TsJoinFailure.Create(code, source, $"Cannot safely join the TS clock: {reason}. ({source})", pid);
}
