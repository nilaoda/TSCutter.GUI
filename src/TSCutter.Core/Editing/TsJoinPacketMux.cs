using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Processing;
using static TSCutter.Core.Editing.TsJoinService;

namespace TSCutter.Core.Editing;

// 原流中没有合适的空包位来安放前段的尾音频时，按各轨的解码时间重新交织完整的 PES。
// 沿用已核对的 PMT、PID、描述符、媒体包载荷和各轨连续计数器，不让通用复用器重新推断流类型。
internal sealed class TsJoinPacketMux : IDisposable
{
    private const int MaxBufferedBytes = 64 * 1024 * 1024;
    private const int PacketSize = TsPacket.Size;
    private const long Mask = (1L << 33) - 1;
    private const int ClockInterval = 3600; // 40 ms，90 kHz 时间基
    private readonly Stream output;
    private readonly PreparedSpan first;
    private readonly IReadOnlyList<(int Pid, byte[] Data)> tables;
    private readonly int[] counters = new int[8192];
    private readonly TsJoinPcrSeam clock = new();
    private readonly Dictionary<int, Pes?> current;
    private readonly PriorityQueue<Pes, (long Time, long Order)> pending = new();
    private readonly CancellationToken token;
    private string sourcePath;
    private long order;
    private int buffered;
    private int waiting;
    private long? epoch;
    private long? lastPcr;
    private long? lastTables;
    private int rangeIndex;
    private int syncRun;
    private int lastRange;
    private int lastRun;

    public TsJoinPacketMux(Stream output, PreparedSpan first, IReadOnlyList<(int Pid, byte[] Data)> tables,
        CancellationToken token)
    {
        this.output = output;
        this.first = first;
        this.tables = tables;
        this.token = token;
        sourcePath = first.Range.SourcePath;
        if (!TsProgramTableTracker.HasPcr(first.Program.PcrPid))
            throw TsJoinFailure.Create(TsJoinError.NoPcr, sourcePath, "Cannot remux a program without a PCR PID.");
        current = first.SelectedPids.ToDictionary(pid => pid, _ => (Pes?)null);
        waiting = current.Count;
    }

    public void BeginRange(string path)
    {
        sourcePath = path;
        rangeIndex++;
    }

    public void MarkSyncLoss() => syncRun++;

    // 对每个 PID，下一 PES 的起点标志着上一 PES 结束，其到达时间也限定了后续包最早能在何时写出。
    public void Push(Span<byte> packet, long? verifiedAudioDeadline = null, long? splitDts = null)
    {
        var info = TsPacketParser.Parse(packet);
        var pid = info.Pid;
        if (!info.IsValid || info.ScramblingControl != 0 || info.TransportError || info.Discontinuity)
            throw Error("A damaged or discontinuous packet cannot be rescheduled.", pid);
        if (pid == 0 || pid == first.Program.PmtPid)
            return;
        if (info.PcrFlag)
        {
            if (pid != first.Program.PcrPid || !TsJoinPcrSeam.TryRead(packet, info, out _))
                throw Error("The source clock cannot be verified for repacketization.", pid);
            // 移除 PCR 字段，保留随机访问标志以及后续适配字段，载荷起点不变。
            packet[5] &= 0xEF;
            packet.Slice(12, info.AdaptationLength - 7).CopyTo(packet[6..]);
            packet.Slice(info.AdaptationLength - 1, 6).Fill(0xFF);
        }
        if (!info.HasPayload && pid == first.Program.PcrPid && info.AdaptationLength > 0 && packet[5] == 0)
            return;
        if (!current.TryGetValue(pid, out var pes))
            throw Error("The packet does not belong to a reschedulable track.", pid);
        var header = info.HasPayload ? packet[info.PayloadOffset..] : default;
        // 剪掉最后一个访问单元后，末尾的 PES 可能只剩上一帧的尾部，不能为它补写新的 PTS。
        var continuation = verifiedAudioDeadline.HasValue && pid != first.Range.VideoPid && pes is not null &&
            pes.SourcePath == sourcePath && header.Length >= 9 &&
            header.StartsWith((ReadOnlySpan<byte>)[0, 0, 1]) && (header[7] & 0xC0) == 0;
        if (info.PayloadStart && info.HasPayload && !continuation)
        {
            long raw;
            if (splitDts is { } verified)
                raw = verified & Mask;
            else if (TsTimestampFieldCodec.HasValidPesTimestampHeader(header, out var hasDts))
                raw = TsTimestampFieldCodec.ReadPesTimestamp(header.Slice(hasDts ? 14 : 9, 5));
            else
                throw Error("A PES without a verified decoding timestamp cannot be rescheduled.", pid);
            var reference = pes?.Dts ?? epoch ?? raw;
            var dts = TsTimestampFieldCodec.UnwrapTimestamp(raw, reference & Mask, reference & ~Mask);
            epoch ??= dts;
            if (pes is not null)
            {
                if (dts <= pes.Dts)
                    throw Error($"Decoding timestamps do not advance on PID 0x{pid:X4}: {dts} <= {pes.Dts}.", pid);
                pes.Complete = true;
            }
            else
            {
                counters[pid] = (info.ContinuityCounter + 15) & 15;
                waiting--;
            }
            // 视频包要提前送入解码缓冲区。若音频 PES 开头是上一帧的尾部，按较早的解码截止时间排包。
            var deadline = verifiedAudioDeadline is { } limit
                ? Math.Min(dts, TsTimestampFieldCodec.UnwrapTimestamp(limit & Mask, dts & Mask, dts & ~Mask)) : dts;
            var arrival = deadline - (pid == first.Range.VideoPid ? 27_000 : 7_200);
            if (pes is not null && arrival < pes.Arrival || pending.Count >= 4096)
                throw Error("Cannot maintain PES order within the interleave window.", pid);
            current[pid] = pes = new Pes(pid, dts, deadline, arrival, sourcePath, rangeIndex, syncRun);
            pending.Enqueue(pes, (arrival, order++));
            Drain();
        }
        if (pes is null || buffered > MaxBufferedBytes - PacketSize)
            throw Error("The interleave exceeds the verified PES window.", pid);
        pes.Append(packet);
        buffered += PacketSize;
    }

    public void Complete()
    {
        foreach (var (pid, pes) in current)
        {
            if (pes is null)
                throw Error("A selected track has no complete PES.", pid);
            pes.Complete = true;
        }
        Drain();
        clock.Complete();
    }

    private void Drain()
    {
        while (waiting == 0 && pending.TryPeek(out var pes, out var key) && pes.Complete)
        {
            token.ThrowIfCancellationRequested();
            if (lastPcr is { } previous && key.Time - previous > 90_000)
            {
                // 只保留同一片段内已确认失步处的源时钟跳变，不跨接缝放宽校验，也不在空档合成大量 PCR。
                if (pes.Range != lastRange || pes.Run <= lastRun)
                    throw Error("The rescheduled stream has an unexplained clock gap.", pes.Pid, pes.SourcePath);
                WriteClock(key.Time, discontinuity: true);
            }
            lastRange = pes.Range;
            lastRun = pes.Run;
            if (lastTables is null || key.Time - lastTables >= 9_000)
            {
                output.Write(TsProgramTablePacketizer.Create(tables, new TsPacketLayout(PacketSize, 0), 0, counters));
                lastTables = key.Time;
            }
            if (lastPcr is null)
            {
                clock.Begin(key.Time * 300, 0, first.Range.SourcePath);
                WriteClock(key.Time);
            }
            while (lastPcr is { } tick && tick + ClockInterval <= key.Time)
                WriteClock(tick + ClockInterval);
            // 下一个时钟采样仍须早于整个 PES 的解码截止时间。
            if (lastPcr + ClockInterval >= pes.Deadline)
                throw Error("The rescheduled PES would miss its decoding deadline.", pes.Pid, pes.SourcePath);
            clock.ObservePayload(pes.Pid, true, pes.Deadline, atSeamClock: true, encodedVideo: false);
            var data = pes.Data;
            output.Write(data);
            counters[pes.Pid] = data[data.Length - PacketSize + 3] & 15;
            buffered -= data.Length;
            pending.Dequeue().Dispose();
        }
    }

    private void WriteClock(long time, bool discontinuity = false)
    {
        var pid = first.Program.PcrPid;
        Span<byte> packet = stackalloc byte[PacketSize];
        packet.Fill(0xFF);
        packet[0] = TsPacket.SyncByte;
        packet[1] = (byte)(pid >> 8);
        packet[2] = (byte)pid;
        packet[3] = (byte)(0x20 | counters[pid]);
        packet[4] = 183;
        packet[5] = discontinuity ? (byte)0x90 : (byte)0x10;
        packet[10] = 0x7E;
        packet[11] = 0;
        TsTimestampFieldCodec.WritePcrBase(packet[6..11], time & Mask);
        clock.Write(packet, (time & Mask) * 300, discontinuity);
        output.Write(packet);
        lastPcr = time;
    }

    private InvalidDataException Error(string reason, int pid, string? source = null) => TsJoinFailure.Create(
        TsJoinError.AudioInterleave, source ?? sourcePath, reason, pid, audio: pid != first.Range.VideoPid);

    public void Dispose()
    {
        while (pending.TryDequeue(out var pes, out _))
            pes.Dispose();
    }

    private sealed class Pes(int pid, long dts, long deadline, long arrival, string sourcePath, int range, int run) : IDisposable
    {
        public int Range { get; } = range;
        public int Run { get; } = run;
        private byte[] buffer = ArrayPool<byte>.Shared.Rent(4096);
        private int length;
        public string SourcePath => sourcePath;
        public int Pid => pid;
        public long Dts => dts;
        public long Deadline => deadline;
        public long Arrival => arrival;
        public bool Complete { get; set; }
        public ReadOnlySpan<byte> Data => buffer.AsSpan(0, length);

        public void Append(ReadOnlySpan<byte> packet)
        {
            if (length + packet.Length > buffer.Length)
            {
                var larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                Data.CopyTo(larger);
                ArrayPool<byte>.Shared.Return(buffer);
                buffer = larger;
            }
            packet.CopyTo(buffer.AsSpan(length));
            length += packet.Length;
        }

        public void Dispose() => ArrayPool<byte>.Shared.Return(buffer);
    }
}
