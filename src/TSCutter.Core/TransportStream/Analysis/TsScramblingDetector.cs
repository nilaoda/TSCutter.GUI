using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Psi;

namespace TSCutter.Core.TransportStream.Analysis;

/// <param name="Layout">探测窗口内找到的包布局；未找到时为 default。</param>
/// <param name="HasScrambledPackets">窗口内有任何带载荷的包设置了加扰标志（包级）。</param>
/// <param name="HasScrambledPayload">
/// 节目使用的基本流中有加扰载荷（节目级结论）。探测窗口内节目表不完整时，任何加扰 PID 都计入。
/// </param>
public readonly record struct TsScramblingResult(TsPacketLayout Layout, bool HasScrambledPackets, bool HasScrambledPayload)
{
    public bool Is188ByteTransportStream => Layout.PacketSize == TsPacket.Size;
    public bool IsSupportedTransportStream => Layout.IsSupported;
    public long SyncOffset => Layout.SyncOffset;
}

/// <summary>在有界窗口内扫描 TS 包的加扰标志，并按 PAT/PMT 判断加扰流是否属于节目。</summary>
public static class TsScramblingDetector
{
    public const int MaximumProbeBytes = TsPacketLayout.MaximumDetectBytes;
    public const int ProbeBufferBytes = TsPacketLayout.DetectBufferBytes;

    private enum ScanMode
    {
        Scrambling,
        Layout,
        Details
    }

    /// <summary>从流的当前位置起最多读取 <see cref="MaximumProbeBytes"/> 字节，不要求流可定位，也不恢复位置。</summary>
    public static TsScramblingResult Probe(Stream input, CancellationToken cancellationToken = default)
        => Scan(input, ScanMode.Scrambling, cancellationToken).Summary;

    /// <summary>从可定位流的开头探测，确认 TS 布局后立即返回，无法确认时返回 default。探测后恢复流位置。</summary>
    public static TsPacketLayout ProbeLayout(Stream input, CancellationToken cancellationToken = default)
    {
        var evidence = ProbeContent(input, ScanMode.Layout, cancellationToken);
        return evidence.IsTransportStream ? evidence.Summary.Layout : default;
    }

    /// <summary>有界内容确认及 PID 证据；不把 PMT 声明当作明文载荷，也不在首个加扰 PID 处停止。</summary>
    public static TsProbeEvidence ProbeDetails(Stream input, CancellationToken cancellationToken = default)
        => ProbeContent(input, ScanMode.Details, cancellationToken);

    private static TsProbeEvidence ProbeContent(Stream input, ScanMode mode, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var savedPosition = input.Position;
        try
        {
            if (HasContainerHeader(input))
                return new(default, false, [], [], knownContainer: true);
            input.Position = 0;
            return Scan(input, mode, cancellationToken);
        }
        finally
        {
            input.Position = savedPosition;
        }
    }

    /// <summary>流的开头是 MP4、MKV 等容器的文件头。不恢复流位置。</summary>
    internal static bool HasContainerHeader(Stream input)
    {
        input.Position = 0;
        Span<byte> header = stackalloc byte[16];
        var read = input.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        return HasContainerHeader(header[..read], input.Length);
    }

    // 正向容器头优先于其载荷里的 TS 同步序列；这里只确认有界头部，不解析媒体内容。
    private static bool HasContainerHeader(ReadOnlySpan<byte> header, long length)
    {
        if (header.StartsWith((ReadOnlySpan<byte>)[0x1A, 0x45, 0xDF, 0xA3]) && header.Length >= 5 && header[4] != 0)
            return true;
        if (header.Length >= 12 && (header[4..8].SequenceEqual("ftyp"u8) ||
            header[4..8].SequenceEqual("moov"u8) || header[4..8].SequenceEqual("mdat"u8) ||
            header[4..8].SequenceEqual("free"u8) || header[4..8].SequenceEqual("wide"u8)))
        {
            var size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header);
            if (size == 0 || size >= 8 && size <= length)
                return true;
            if (size == 1 && header.Length >= 16)
            {
                var large = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(header[8..]);
                if (large >= 16 && large <= (ulong)length)
                    return true;
            }
        }
        return header.StartsWith("RIFF"u8) && header.Length >= 12 &&
            (header[8..12].SequenceEqual("WAVE"u8) || header[8..12].SequenceEqual("AVI "u8)) ||
            header.StartsWith("fLaC"u8) || header.StartsWith("OggS"u8);
    }

    private static TsProbeEvidence Scan(Stream input, ScanMode mode, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var confirmLayout = mode != ScanMode.Scrambling;
        var details = mode == ScanMode.Details;
        var buffer = ArrayPool<byte>.Shared.Rent(ProbeBufferBytes);
        try
        {
            var length = input.ReadAtLeast(buffer.AsSpan(0, ProbeBufferBytes),
                ProbeBufferBytes, throwOnEndOfStream: false);
            var bytesRead = length;
            long syncOffset = -1;
            var packetSize = 0;
            long nextSyncOffset = -1;
            // 部分录制只解密了节目使用的流，节目表之外的 PID 仍带加扰标志；这些包不会被解复用，不影响预览。
            // 因此先收集加扰 PID，读完窗口后再与 PAT/PMT 列出的基本流比对。
            var tables = mode == ScanMode.Layout ? null : new ProgramTableTracker();
            var scrambledPids = new HashSet<int>();
            var clearPesPids = new HashSet<int>();
            var longestRun = 0;
            var run = 0;
            var requiredRun = 32;
            long displaySyncOffset = -1;
            TsProbeEvidence Result() => new(new(new(packetSize, displaySyncOffset), scrambledPids.Count > 0,
                tables?.AffectsPrograms(scrambledPids) ?? false), longestRun >= requiredRun, scrambledPids, clearPesPids);
            void ResetProgramEvidence()
            {
                if (tables is null)
                    return;
                tables = new ProgramTableTracker();
                scrambledPids.Clear();
                clearPesPids.Clear();
            }

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var data = buffer.AsSpan(0, length);
                // 允许损坏前缀和非零起点；在探测上限内按块寻找包同步。
                if (syncOffset < 0)
                {
                    var layout = TsPacketLayout.FindLayout(data);
                    if (layout.PacketSize == 0 && length < ProbeBufferBytes)
                        layout = TsPacketLayout.FindShortLayout(data);
                    if (layout.PacketSize != 0)
                    {
                        syncOffset = bytesRead - length + layout.SyncOffset;
                        displaySyncOffset = syncOffset;
                        packetSize = layout.PacketSize;
                        if (confirmLayout)
                        {
                            // 完整短输入允许少量损坏；较长输入须有持续包头证据，不能仅凭四个同步字节。
                            requiredRun = (int)Math.Min(32, Math.Max(1, (input.Length - syncOffset) / packetSize * 3 / 4));
                            var candidate = TsPacketLayout.FindLayout(data, validateHeaders: false);
                            if (candidate.PacketSize == packetSize && candidate.SyncOffset <= layout.SyncOffset &&
                                (layout.SyncOffset - candidate.SyncOffset) % packetSize == 0)
                                displaySyncOffset = bytesRead - length + candidate.SyncOffset;
                        }
                        nextSyncOffset = syncOffset;
                        data = data[layout.SyncOffset..];
                    }
                }
                if (syncOffset >= 0)
                {
                    // 每个缓冲的起点可能落在包中间，按绝对偏移恢复同步相位。
                    var first = (int)((nextSyncOffset - (bytesRead - data.Length)) % packetSize);
                    if (first < 0) first += packetSize;
                    for (var offset = first; offset + TsPacket.Size <= data.Length; offset += packetSize)
                    {
                        if (data[offset] != TsPacket.SyncByte)
                        {
                            run = 0;
                            if (confirmLayout && longestRun < requiredRun)
                            {
                                // 短伪接缝不能锁定步长；持续证据建立前继续搜索所有支持的布局。
                                var candidate = TsPacketLayout.FindLayout(data[offset..]);
                                if (candidate.PacketSize == 0)
                                {
                                    syncOffset = -1;
                                    longestRun = 0;
                                    ResetProgramEvidence();
                                    break;
                                }
                                var position = bytesRead - data.Length + offset + candidate.SyncOffset;
                                if (candidate.PacketSize != packetSize || (position - displaySyncOffset) % packetSize != 0)
                                {
                                    displaySyncOffset = position;
                                    ResetProgramEvidence();
                                }
                                syncOffset = position;
                                packetSize = candidate.PacketSize;
                                requiredRun = (int)Math.Min(32, Math.Max(1, (input.Length - syncOffset) / packetSize * 3 / 4));
                                longestRun = 0;
                                offset += candidate.SyncOffset;
                            }
                            else
                            {
                                var resync = TsPacket.FindSync(data[offset..], packetSize);
                                if (resync < 0)
                                    break;
                                offset += resync;
                            }
                        }
                        nextSyncOffset = bytesRead - data.Length + offset + packetSize;
                        var packet = data.Slice(offset, TsPacket.Size);
                        var info = TsPacketParser.Parse(packet);
                        if (!info.IsValid)
                        {
                            run = 0;
                            continue;
                        }
                        longestRun = Math.Max(longestRun, ++run);
                        if (tables is null)
                        {
                            if (longestRun >= requiredRun)
                                return Result();
                            continue;
                        }
                        if (info.Pid == 0x1fff || !info.HasPayload)
                            continue;
                        if (info.ScramblingControl < 2)
                        {
                            tables.Push(packet, info);
                            var payload = packet[info.PayloadOffset..];
                            if (details && !info.TransportError && info.ScramblingControl == 0 && info.PayloadStart && payload.Length >= 6 &&
                                payload.StartsWith((ReadOnlySpan<byte>)[0, 0, 1]) && payload[3] >= 0xBC)
                                clearPesPids.Add(info.Pid);
                        }
                        else
                        {
                            scrambledPids.Add(info.Pid);
                            // 布尔模式在首个已知加扰流处返回；详细模式继续覆盖其他 PID。
                            if (!details && tables.IsElementaryStream(info.Pid))
                                return Result();
                        }
                        if (details && longestRun >= requiredRun && tables.AllStreamsScrambled(scrambledPids))
                            return Result();
                    }
                }
                if (length < ProbeBufferBytes || bytesRead >= MaximumProbeBytes)
                    return Result();

                // 保留最大包步长的同步窗口，也覆盖跨块的加扰包。
                const int overlap = TsPacketLayout.SyncProbeOverlapBytes;
                buffer.AsSpan(length - overlap, overlap).CopyTo(buffer);
                var requested = Math.Min(ProbeBufferBytes - overlap, MaximumProbeBytes - bytesRead);
                var read = input.ReadAtLeast(buffer.AsSpan(overlap, requested),
                    requested, throwOnEndOfStream: false);
                bytesRead += read;
                length = overlap + read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>按 188 字节步长扫描缓冲中的包级加扰标志，包头无效时向后重新同步。</summary>
    public static bool HasScrambledPackets(ReadOnlySpan<byte> data)
    {
        var offset = 0;
        while (offset < data.Length)
        {
            var syncOffset = TsPacket.FindSync(data[offset..]);
            if (syncOffset < 0)
                break;
            offset += syncOffset;

            for (; offset + TsPacket.Size <= data.Length; offset += TsPacket.Size)
            {
                var info = TsPacketParser.Parse(data.Slice(offset, TsPacket.Size));
                if (!info.IsValid)
                {
                    offset++;
                    break;
                }
                if (info.Pid != 0x1fff && info.HasPayload && info.ScramblingControl >= 2)
                    return true;
            }
        }
        return false;
    }

    /// <summary>读取探测窗口内未加扰的 PAT/PMT，记录各节目列出的基本流 PID。</summary>
    private sealed class ProgramTableTracker
    {
        private readonly Dictionary<int, SectionState> sections = [];
        // 节目号 → PMT PID。
        private readonly Dictionary<int, int> pmtPids = [];
        private readonly HashSet<int> parsedPrograms = [];
        private readonly HashSet<int> elementaryPids = [];
        private readonly HashSet<int> patSections = [];
        private int patLastSection = -1;

        // PAT 各分段与其中每个节目的 PMT 都已读到，节目表才算完整。
        private bool IsComplete => patLastSection >= 0 && patSections.Count == patLastSection + 1 &&
            pmtPids.Count > 0 && pmtPids.Keys.All(parsedPrograms.Contains);

        public bool IsElementaryStream(int pid) => elementaryPids.Contains(pid);

        public bool AllStreamsScrambled(HashSet<int> pids) =>
            IsComplete && elementaryPids.Count > 0 && elementaryPids.IsSubsetOf(pids);

        /// <summary>节目表不完整时无法判断归属，把任何加扰 PID 都计入。</summary>
        public bool AffectsPrograms(HashSet<int> scrambledPids) =>
            scrambledPids.Count > 0 && (!IsComplete || scrambledPids.Overlaps(elementaryPids));

        public void Push(ReadOnlySpan<byte> packet, TsPacketInfo info)
        {
            var pid = info.Pid;
            if (info.TransportError || info.ScramblingControl != 0 || (pid != 0 && !pmtPids.ContainsValue(pid)))
                return;
            if (!sections.TryGetValue(pid, out var state))
                sections[pid] = state = new SectionState();
            if (info.Discontinuity)
            {
                state.Assembler.DiscardUntilPayloadStart();
                state.Continuity = -1;
            }
            // 重复包跳过；计数不连续时丢弃未完成的分段。读下一块时重叠区的包会再送一遍，
            // 最多丢掉跨边界的一个分段（节目表会重复发送），CRC 校验保证不会拼出错误的表。
            if (state.Continuity == info.ContinuityCounter)
                return;
            if (state.Continuity >= 0 && ((state.Continuity + 1) & 15) != info.ContinuityCounter)
                state.Assembler.DiscardUntilPayloadStart();
            state.Continuity = info.ContinuityCounter;
            state.Assembler.Push(packet[info.PayloadOffset..], info.PayloadStart, section => ReadSection(pid, section));
        }

        private void ReadSection(int pid, ReadOnlySpan<byte> section)
        {
            if (section.Length < 12 || (section[5] & 1) == 0 || !TsPsiCrc.IsValid(section))
                return;
            var end = section.Length - 4;
            if (pid == 0 && section[0] == 0)
            {
                for (var i = 8; i + 4 <= end; i += 4)
                {
                    var number = (section[i] << 8) | section[i + 1];
                    if (number != 0)
                        pmtPids[number] = ((section[i + 2] & 31) << 8) | section[i + 3];
                }
                patSections.Add(section[6]);
                patLastSection = section[7];
            }
            else if (section[0] == 2 && section.Length >= 16)
            {
                var number = (section[3] << 8) | section[4];
                if (!pmtPids.TryGetValue(number, out var pmtPid) || pmtPid != pid)
                    return;
                var i = 12 + (((section[10] & 15) << 8) | section[11]);
                while (i + 5 <= end)
                {
                    elementaryPids.Add(((section[i + 1] & 31) << 8) | section[i + 2]);
                    i += 5 + (((section[i + 3] & 15) << 8) | section[i + 4]);
                }
                parsedPrograms.Add(number);
            }
        }

        private sealed class SectionState
        {
            public SectionState() => Assembler.DiscardUntilPayloadStart();
            public TsPsiSectionAssembler Assembler { get; } = new();
            public int Continuity { get; set; } = -1;
        }
    }
}
