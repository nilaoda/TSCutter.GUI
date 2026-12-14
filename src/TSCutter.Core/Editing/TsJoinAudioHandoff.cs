using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Packets;
using static TSCutter.Core.Editing.TsJoinService;

namespace TSCutter.Core.Editing;

internal sealed record TsJoinAudioSlotMove(long SourcePosition, int Pid, byte[] OriginalPacket, byte[] TargetSlot,
    byte[] Packet, long? Deadline90k);

// Moves 以后一段中目标包位的原始字节偏移为键。移入的音频包仍使用前一段校正后的时间戳。
internal sealed record TsJoinAudioHandoff(long TailPacedStart, long TailReadEnd, long HeadPacedEnd,
    int PaddingPackets, IReadOnlyDictionary<long, TsJoinAudioSlotMove> Moves, string ClockIdentity)
{
    private const int PacketSize = TsPacket.Size;
    private const int LocalProbeBytes = 8 * 1024 * 1024 / PacketSize * PacketSize;
    private const long TimestampMask = (1L << 33) - 1;

    public static async Task<TsJoinAudioHandoff> CreateAsync(IMediaFileAccess access, TsJoinAudioPlan.Carrier previous,
        TsJoinAudioPlan.Carrier next, int nextSpan, CancellationToken token)
    {
        var left = previous.Span;
        var right = next.Span;
        var cut = left.Range.EndPosition;
        if (previous.OverlapEnd > cut || next.Audio.Any(copy => copy.Owner != nextSpan) ||
            previous.Audio.Any(copy => copy.Owner != nextSpan - 1 && copy.End > cut))
            throw TsJoinAudioPlan.Error(left, "A handoff cannot displace an audio range already using byte-identical overlap.", left.Program.PcrPid);

        var tracks = new Dictionary<int, TailTrack>();
        foreach (var copy in previous.Audio.Where(copy => copy.Owner == nextSpan - 1))
        {
            var track = left.Tracks[copy.Pid];
            var receiving = next.Audio.FindIndex(audio => right.Tracks[audio.Pid].OutputPid == track.OutputPid &&
                right.Tracks[audio.Pid].AudioFormat == track.AudioFormat);
            if (track.AudioFormat is null || receiving < 0 || !tracks.TryAdd(copy.Pid, new(copy, next.Audio[receiving])))
                throw TsJoinAudioPlan.Error(left, "The outgoing audio has no unique matching receiving track.", copy.Pid);
        }
        var tails = tracks.Values.Where(track => track.Source.End > cut).ToArray();
        if (tails.Length == 0)
            throw TsJoinAudioPlan.Error(left, "There is no verified outgoing audio tail to hand off.", left.Program.PcrPid);
        var pid = tails[0].Source.Pid;
        if (tails.Max(track => track.Source.End) - cut > LocalProbeBytes)
            throw TsJoinAudioPlan.Error(left, "The outgoing audio tail exceeds the local handoff window.", pid);

        await using var leftSource = OpenSource(access, left.Range.SourcePath);
        await using var rightSource = OpenSource(access, right.Range.SourcePath);
        left.CheckSource(leftSource);
        right.CheckSource(rightSource);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            var leftClocks = new List<ClockSlot>();
            await ScanAsync(leftSource, Math.Max(previous.Start, cut - LocalProbeBytes), previous.End,
                buffer, (position, sourcePid, packet) =>
                {
                    if (sourcePid == left.Program.PcrPid && ClockAt(previous, position, packet) is { } clock)
                        leftClocks.Add(clock);
                    if (previous.Replacements.TryGetValue(position, out var edit) && !packet.SequenceEqual(edit.Original))
                        throw new TsClipMergeException(TsClipMergeErrorCode.SourceChanged, position);
                    if (tracks.TryGetValue(sourcePid, out var track))
                    {
                        if (IsNativeRatePacket(packet))
                            track.NativeLeft.Add(position);
                        if (position >= track.Source.Start && position < track.Source.End)
                            track.Packets.Add(new(position, packet.ToArray(), edit));
                    }
                }, token).ConfigureAwait(false);

            var straddlerEnd = cut;
            foreach (var track in tails)
            {
                var i = track.Packets.FindIndex(packet => packet.Position >= cut);
                if (i < 0)
                    throw TsJoinAudioPlan.Error(left, "The outgoing audio tail is missing its original packets.", track.Source.Pid);
                if (!StartsPes(track.Packets[i].Info) && (i == 0 || !track.Packets.Take(i).Any(packet => StartsPes(packet.Info))))
                    throw TsJoinAudioPlan.Error(left, "The PES that straddles the cut has no retained start.", track.Source.Pid);
                for (; i < track.Packets.Count && !StartsPes(track.Packets[i].Info); i++)
                    straddlerEnd = Math.Max(straddlerEnd, track.Packets[i].Position + PacketSize);
            }

            var lastInside = leftClocks.FindLastIndex(clock => clock.Retained &&
                clock.Position >= left.Range.StartPosition && clock.Position < cut);
            var witnessIndex = leftClocks.FindIndex(clock => clock.Position >= straddlerEnd && clock.IsPcrOnly);
            if (lastInside < 0 || witnessIndex < 0)
                throw TsJoinAudioPlan.Error(left, "No local PCR-only witness follows the retained audio at the cut.", pid);
            var witness = leftClocks[witnessIndex];
            var witnessTicks = witness.Ticks!.Value;
            var tailPacedStart = leftClocks[lastInside].Position;
            var tailReadEnd = witness.Position + PacketSize;
            var clockRunStart = lastInside;
            while (clockRunStart > 0 && IsClockInterval(leftClocks[clockRunStart - 1], leftClocks[clockRunStart]))
                clockRunStart--;
            var nativeLeftClocks = ReadClockRun(leftClocks, clockRunStart, leftClocks.Count);
            if (nativeLeftClocks.Count <= witnessIndex - clockRunStart)
                throw TsJoinAudioPlan.Error(left, "The outgoing PCR witness is not in a continuous source clock run.", left.Program.PcrPid);
            var pacingStart = Math.Max(clockRunStart, lastInside - 1);
            var leftPacing = leftClocks.Skip(pacingStart).Take(witnessIndex - pacingStart + 1)
                .Where(clock => clock.Retained).Select(clock => new TsJoinPacedClock(clock.Position, clock.Ticks!.Value)).ToArray();
            for (var index = lastInside + 1; index < witnessIndex; index++)
            {
                var clock = leftClocks[index];
                if (!clock.Retained && (!TryArrival(leftPacing, clock.Position, witnessTicks, out var arrival, out _) ||
                    !TsJoinSeamPacing.FitsOmittedSample(new(clock.Position, clock.Ticks!.Value), arrival, witnessTicks)))
                    throw TsJoinAudioPlan.Error(left, "The PCR on an omitted video packet conflicts with the paced tail.", left.Program.PcrPid);
            }

            foreach (var track in tracks.Values)
                ReadDonors(previous, track, tailReadEnd, token);
            var donating = tracks.Values.Where(track => track.Donors.Count != 0).ToArray();
            if (donating.Length == 0)
                throw TsJoinAudioPlan.Error(left, "No outgoing audio remains after the last retained PCR witness.", pid);

            var rightClocks = new List<ClockSlot>();
            var nullSlots = new List<SourceSlot>();
            var receivingTracks = tracks.Values.ToDictionary(track => track.Receiving.Pid);
            var lastReceivingStart = donating.Max(track => track.Receiving.Start);
            var rightScanEnd = next.Start + Math.Min(next.End - next.Start, LocalProbeBytes);
            await ScanAsync(rightSource, next.Start, rightScanEnd, buffer, (position, sourcePid, packet) =>
            {
                if (sourcePid == right.Program.PcrPid && ClockAt(next, position, packet) is { } clock)
                    rightClocks.Add(clock);
                if (next.Replacements.TryGetValue(position, out var edit) && !packet.SequenceEqual(edit.Original))
                    throw new TsClipMergeException(TsClipMergeErrorCode.SourceChanged, position);
                if (sourcePid == 0x1FFF && position < lastReceivingStart && IsNullSlot(packet) &&
                    edit is null && !next.Deadlines.ContainsKey(position))
                    nullSlots.Add(new(position, packet.ToArray(), null));
                if (!receivingTracks.TryGetValue(sourcePid, out var track))
                    return;
                if (IsNativeRatePacket(packet))
                    track.NativeRight.Add(position);
                if (position >= track.Receiving.Start && position < track.Receiving.End)
                {
                    var slot = new SourceSlot(position, packet.ToArray(), edit);
                    track.ReceivingPackets.Add(slot);
                    if (!track.FirstReceivingPesComplete)
                    {
                        if (position > track.Receiving.Start && StartsPes(slot.Info))
                            track.FirstReceivingPesComplete = true;
                        else
                            track.FirstReceivingPesLast = position;
                    }
                }
            }, token).ConfigureAwait(false);

            var nativeRightClocks = ReadClockRun(rightClocks, 0, rightClocks.Count);
            var firstRightClock = rightClocks.FindIndex(clock => clock.Retained);
            var rightPacing = firstRightClock < 0 ? [] : nativeRightClocks.Skip(firstRightClock)
                .TakeWhile((_, index) => rightClocks[firstRightClock + index].Retained).ToList();
            if (rightPacing.Count == 0 || TsJoinPcrSeam.Difference(rightPacing[0].Ticks, witnessTicks) <= 0)
                throw TsJoinAudioPlan.Error(right, "The receiving PCR does not follow the outgoing witness.", right.Program.PcrPid);
            int paddingPackets;
            try
            {
                paddingPackets = TsJoinSeamPacing.BridgePadding(leftPacing, rightPacing.Take(3).ToArray(),
                    (int)((rightPacing[0].Position - next.Start) / PacketSize), right.Range.SourcePath, right.Program.PcrPid);
            }
            catch (InvalidDataException error) when (TsJoinFailure.From(error) is not null)
            {
                throw TsJoinAudioPlan.Error(right, error.Message, right.Program.PcrPid);
            }
            // 将前段末尾的参考 PCR 换算到后段的字节坐标系。它占用接缝填充区之前的一个包位。
            // 对后段开头的媒体包，分别用源流和输出流中相邻的 PCR 检查到达时间。
            TsJoinPacedClock[] outputClocks = [new(next.Start - (paddingPackets + 1L) * PacketSize, witnessTicks), .. rightPacing];
            TsJoinPacedClock? nativeHeadStart = null;
            if (next.Start < rightPacing[0].Position)
            {
                ClockSlot? preceding = null;
                var probeStart = Math.Max(right.Layout.PacketOffset, next.Start - LocalProbeBytes);
                await ScanAsync(rightSource, probeStart, next.Start, buffer, (position, sourcePid, packet) =>
                {
                    if (sourcePid == right.Program.PcrPid && ClockAt(next, position, packet) is { } clock)
                        preceding = clock;
                }, token).ConfigureAwait(false);
                if (firstRightClock != 0 || preceding is not { Ticks: { } ticks } sample ||
                    !TsJoinSeamPacing.PreservesHead(new(sample.Position, ticks), outputClocks[0], rightPacing[0], next.Start))
                    throw TsJoinAudioPlan.Error(right, "The receiving prefix does not retain its original PCR pacing.", right.Program.PcrPid);
                nativeHeadStart = new(sample.Position, ticks);
            }
            foreach (var track in tracks.Values)
            {
                var burst = TsJoinAudioBurst.Create(nativeLeftClocks, track.NativeLeft, nativeRightClocks, track.NativeRight, witnessTicks)
                    ?? throw TsJoinAudioPlan.Error(left, "The audio PID has no complete native PCR interval for its packet rate.", track.Source.Pid);
                track.Burst = burst;
                if (track.Source.Start < nativeLeftClocks[0].Position)
                    burst.CarryIn(TsJoinPcrSeam.Difference(nativeLeftClocks[0].Ticks, witnessTicks));
                foreach (var slot in track.Packets)
                {
                    if (slot.Position >= tailReadEnd)
                        break;
                    var arrivalClocks = slot.Position < tailPacedStart ? (IReadOnlyList<TsJoinPacedClock>)nativeLeftClocks : leftPacing;
                    if (TryArrival(arrivalClocks, slot.Position, witnessTicks, out var arrival, out _))
                        burst.Add(arrival);
                }
            }
            var moves = PlaceDonors(previous, donating, nullSlots, nativeLeftClocks, outputClocks, witnessTicks, token);

            // 只要前一段的尾音频还可能与后一段音频同时留在缓冲区，就要保持原有的发包节奏。
            // 若能读到后段首个音频 PES 之后的 PCR，即使前段音频已耗尽，也要保持该 PES 的发包节奏。
            var lastMove = moves.Keys.Max();
            var outgoingEnd = tracks.Values.Max(track => RelativeTicks(track.Source.EndPts90k, previous.Correction, witnessTicks));
            var afterFirstReceivingPes = donating.Max(track => track.FirstReceivingPesComplete || track.Receiving.End <= rightScanEnd
                ? track.FirstReceivingPesLast : long.MaxValue);
            var guard = rightPacing.FindIndex(clock => Guards(clock, Math.Max(lastMove, afterFirstReceivingPes)));
            if (guard < 0)
                guard = rightPacing.FindIndex(clock => Guards(clock, Math.Max(lastMove, lastReceivingStart)));
            if (guard < 0)
                guard = rightPacing.FindIndex(clock => Guards(clock, lastMove));
            if (guard < 0)
                throw TsJoinAudioPlan.Error(right, "No real receiving PCR guards the combined audio queue.", right.Program.PcrPid);
            var headPacedEnd = rightPacing[guard].Position + PacketSize;
            foreach (var track in tracks.Values)
            foreach (var slot in track.ReceivingPackets)
            {
                if (slot.Position >= headPacedEnd)
                    break;
                if (!TryArrival(outputClocks, slot.Position, witnessTicks, out var arrival, out _) || !track.Burst!.CanAdd(arrival))
                    throw TsJoinAudioPlan.Error(right, "Incoming audio would exceed the local native packet burst at the handoff.", track.Receiving.Pid);
                track.Burst.Add(arrival);
            }
            VerifyBuffer(previous, next, tracks.Values, moves, nativeLeftClocks, outputClocks, witnessTicks,
                tailReadEnd, headPacedEnd, outgoingEnd, rightScanEnd, token);

            bool Guards(TsJoinPacedClock clock, long position) =>
                clock.Position > position && TsJoinPcrSeam.Difference(clock.Ticks, witnessTicks) >= outgoingEnd;
            var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (string.Equals(left.Range.SourcePath, right.Range.SourcePath, pathComparison) &&
                Math.Max(tailPacedStart, next.Start) < Math.Min(tailReadEnd, headPacedEnd))
                throw TsJoinAudioPlan.Error(right, "The two paced windows overlap in the same source.", right.Program.PcrPid);
            var clockIdentity = IdentifyClocks(leftPacing, nativeLeftClocks,
                nativeHeadStart is { } beforeHead ? [beforeHead, .. nativeRightClocks] : nativeRightClocks, outputClocks, guard + 2);
            return new(tailPacedStart, tailReadEnd, headPacedEnd, paddingPackets, moves, clockIdentity);
        }
        catch (EndOfStreamException)
        {
            throw new TsClipMergeException(TsClipMergeErrorCode.SourceChanged);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            left.CheckSource(leftSource);
            right.CheckSource(rightSource);
        }
    }

    private static void ReadDonors(TsJoinAudioPlan.Carrier carrier, TailTrack track, long tailReadEnd, CancellationToken token)
    {
        var slots = track.Packets;
        var first = slots.FindIndex(slot => slot.Position >= tailReadEnd);
        if (first < 0)
            return;
        var start = first;
        while (start > 0 && !StartsPes(slots[start].Info))
            start--;
        if (!StartsPes(slots[start].Info))
            throw Unsafe("No verified PES start precedes the outgoing continuation.");

        // 从上一个保留包开始检查连续性。重新封包可以调整载荷分布，但不能改动 PID、PUSI 或 CC。
        var lastCounter = start > 0 ? slots[start - 1].Info.ContinuityCounter : -1;
        Span<byte> prefix = stackalloc byte[19];
        while (start < slots.Count)
        {
            token.ThrowIfCancellationRequested();
            if (!carrier.Deadlines.TryGetValue(slots[start].Position, out var deadline))
                throw Unsafe("A moved audio PES has no verified access-unit decode deadline.");
            var end = start;
            var payloadLength = 0;
            var retainedLength = 0;
            do
            {
                var slot = slots[end];
                var info = slot.Info;
                var bytes = slot.Bytes.AsSpan();
                if (!info.IsValid || info.Pid != track.Source.Pid || info.TransportError || info.ScramblingControl != 0 ||
                    (info.AdaptationFlags & ~0x60) != 0 ||
                    (!info.HasPayload && (info.AdaptationControl != 2 || info.AdaptationLength != 183 ||
                        info.PayloadStart || info.AdaptationFlags != 0)) ||
                    (info.AdaptationLength > 1 && bytes.Slice(6, info.AdaptationLength - 1).ContainsAnyExcept(byte.MaxValue)))
                    throw Unsafe("The outgoing audio packet has source errors or adaptation data that cannot move.");
                if (slot.Edit is not null &&
                    (slot.Original[1] != bytes[1] || slot.Original[2] != bytes[2] ||
                        ((slot.Original[3] ^ bytes[3]) & 0xCF) != 0 ||
                        TsPacketParser.Parse(slot.Original).AdaptationFlags != info.AdaptationFlags))
                    throw Unsafe("The outgoing edit changes transport metadata.");
                if (lastCounter >= 0 && info.ContinuityCounter != ((lastCounter + (info.HasPayload ? 1 : 0)) & 15))
                    throw Unsafe("The outgoing audio packet has an unproved continuity counter.");
                lastCounter = info.ContinuityCounter;
                if (info.HasPayload)
                {
                    var payload = bytes[info.PayloadOffset..];
                    if (payloadLength < prefix.Length)
                        payload[..Math.Min(payload.Length, prefix.Length - payloadLength)].CopyTo(prefix[payloadLength..]);
                    payloadLength += payload.Length;
                    if (end < first)
                        retainedLength = payloadLength;
                }
                end++;
            } while (end < slots.Count && !StartsPes(slots[end].Info));

            if (payloadLength < 9 || !prefix[..3].SequenceEqual((ReadOnlySpan<byte>)[0, 0, 1]) ||
                prefix[3] is <= 0xBC or 0xBE or 0xBF or 0xF0 or 0xF1 or 0xF2 or 0xF8 or 0xFF ||
                (prefix[6] & 0xF0) != 0x80 || payloadLength != 6 + ((prefix[4] << 8) | prefix[5]) ||
                payloadLength <= 9 + prefix[8])
                throw Unsafe("The outgoing PES header and its original continuation do not form a complete PES.");
            if ((prefix[7] & 0x3F) != 0)
                throw Unsafe("The outgoing PES contains additional header data that cannot be moved safely.");
            var timestampLength = 0;
            if ((prefix[7] >> 6) != 0)
            {
                var header = TsSplitPesHeader.Create(track.Source.Pid, prefix[..Math.Min(prefix.Length, payloadLength)]);
                if (!header.HasValidTimestampFields)
                    throw Unsafe("The outgoing audio PES has invalid timestamp fields.");
                timestampLength = header.Length;
                if (retainedLength != 0 && retainedLength < timestampLength)
                    throw Unsafe("A split PES timestamp header crosses the outgoing PCR witness.");
                header.Rewrite(carrier.Correction);
                header.CopyTo(prefix);
            }

            var consumed = retainedLength;
            for (var i = Math.Max(first, start); i < end; i++)
            {
                var slot = slots[i];
                var info = slot.Info;
                var packet = slot.Bytes.AsSpan().ToArray();
                if (info.HasPayload)
                {
                    var next = consumed + PacketSize - info.PayloadOffset;
                    var from = Math.Max(9, consumed);
                    var to = Math.Min(next, timestampLength);
                    if (from < to)
                        prefix[from..to].CopyTo(packet.AsSpan(info.PayloadOffset + from - consumed));
                    consumed = next;
                }
                track.Donors.Add(new(slot, packet, deadline, i == start));
            }
            start = end;
        }

        InvalidDataException Unsafe(string message) => TsJoinAudioPlan.Error(carrier.Span, message, track.Source.Pid);
    }

    private static Dictionary<long, TsJoinAudioSlotMove> PlaceDonors(TsJoinAudioPlan.Carrier previous,
        TailTrack[] tracks, List<SourceSlot> nullSlots, IReadOnlyList<TsJoinPacedClock> nativeClocks,
        IReadOnlyList<TsJoinPacedClock> outputClocks, long witness, CancellationToken token)
    {
        var slots = new List<(SourceSlot Source, (long Floor, long Ceiling) Arrival, long FollowingTicks)>();
        foreach (var slot in nullSlots)
        {
            if (!TryArrival(outputClocks, slot.Position, witness, out var arrival, out var following))
                break;
            slots.Add((slot, arrival, following));
        }

        // 按 PID 从后往前预留包位，保持各自的先后顺序。用插值排除比原来更早到达的包位，
        // 再用下一次 PCR 确认包能在 DTS 前到达；跨包的 PES 头或访问单元的最后一部分也要检查。
        var queues = new List<DonorQueue>();
        foreach (var track in tracks)
        {
            var earliest = slots.Count - 1;
            var latest = slots.Count - 1;
            var requests = new SlotRequest[track.Donors.Count];
            for (var index = track.Donors.Count - 1; index >= 0; index--)
            {
                token.ThrowIfCancellationRequested();
                var donor = track.Donors[index];
                if (!TryArrival(nativeClocks, donor.Source.Position, witness, out var nativeArrival, out _))
                    throw TsJoinAudioPlan.Error(previous.Span, "The donor packet has no original PCR arrival bracket.", track.Source.Pid);
                while (earliest >= 0 && slots[earliest].Arrival.Floor >= nativeArrival.Ceiling)
                    earliest--;
                var deadline = RelativeTicks(donor.Deadline90k, previous.Correction, witness);
                while (latest >= 0 && (slots[latest].Source.Position >= track.Receiving.Start || slots[latest].FollowingTicks > deadline))
                    latest--;
                if (latest <= earliest)
                    throw TsJoinAudioPlan.Error(previous.Span, "No original null slot can carry the audio without advancing it or missing its decode deadline.", track.Source.Pid);
                requests[index] = new(donor, earliest + 1, latest--);
            }
            queues.Add(new(requests, track.Burst!));
        }

        var moves = new Dictionary<long, TsJoinAudioSlotMove>(tracks.Sum(track => track.Donors.Count));
        for (var target = 0; target < slots.Count && queues.Count > 0; target++)
        {
            token.ThrowIfCancellationRequested();
            var slot = slots[target];
            var best = -1;
            for (var i = 0; i < queues.Count; i++)
            {
                var queue = queues[i];
                var request = queue.Head;
                if (target > request.Latest)
                    throw TsJoinAudioPlan.Error(previous.Span, "There are not enough paced null slots for the local audio packet burst.", request.Donor.Source.Info.Pid);
                if (target < request.Earliest || !queue.Burst.CanAdd(slot.Arrival))
                    continue;
                if (best < 0 || request.Latest < queues[best].Head.Latest ||
                    (request.Latest == queues[best].Head.Latest && request.Donor.Source.Position < queues[best].Head.Donor.Source.Position))
                    best = i;
            }
            // 尽量按原有节奏发包，避免集中在截止时间前发送。若多个 PID 都满足各自的突发量限制，
            // 就比较各音轨最后可用的包位，优先发送最早会错过期限的音轨。
            if (best < 0)
                continue;
            var selected = queues[best];
            var donor = selected.Head.Donor;
            var source = donor.Source;
            selected.Burst.Add(slot.Arrival);
            if (!selected.Advance())
                queues.RemoveAt(best);
            moves.Add(slot.Source.Position, new(source.Position, source.Info.Pid, source.Original, slot.Source.Original, donor.Packet,
                donor.StartsPes ? donor.Deadline90k : null));
        }
        if (queues.Count > 0)
            throw TsJoinAudioPlan.Error(previous.Span, "The outgoing audio cannot fit in the original null slots at its verified packet rate.",
                queues[0].Head.Donor.Source.Info.Pid);
        return moves;
    }

    private static bool TryArrival(IReadOnlyList<TsJoinPacedClock> clocks, long position, long origin,
        out (long Floor, long Ceiling) arrival, out long following)
    {
        var low = 0;
        var high = clocks.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (clocks[middle].Position <= position)
                low = middle + 1;
            else
                high = middle;
        }
        following = 0;
        arrival = default;
        if (low == 0 || low == clocks.Count)
            return false;
        following = TsJoinPcrSeam.Difference(clocks[low].Ticks, origin);
        return TsJoinSeamPacing.TryInterpolateTicks(clocks[low - 1], clocks[low], position, origin, out arrival);
    }

    private static void VerifyBuffer(TsJoinAudioPlan.Carrier previous, TsJoinAudioPlan.Carrier next,
        IEnumerable<TailTrack> tracks, IReadOnlyDictionary<long, TsJoinAudioSlotMove> moves,
        IReadOnlyList<TsJoinPacedClock> leftClocks, IReadOnlyList<TsJoinPacedClock> rightClocks, long witness,
        long tailReadEnd, long headPacedEnd, long outgoingEnd, long rightScanEnd, CancellationToken token)
    {
        var destinations = moves.ToDictionary(pair => pair.Value.SourcePosition, pair => pair.Key);
        foreach (var track in tracks)
        {
            var nativeA = new List<BufferEvent>();
            var nativeB = new List<BufferEvent>();
            var candidate = new List<BufferEvent>();
            var first = track.Packets.FindIndex(slot => StartsPes(slot.Info) && previous.Deadlines.ContainsKey(slot.Position));
            if (first < 0 || (track.Packets[first].Position != track.Source.Start &&
                RelativeTicks(previous.Deadlines[track.Packets[first].Position], previous.Correction, witness) > 0))
                throw TsJoinAudioPlan.Error(previous.Span, "The outgoing audio carried into the handoff cannot be bounded.", track.Source.Pid);

            AddPes(track.Packets, first, track.Source, previous, nativeA, outgoing: true);
            if (track.Receiving.Start < headPacedEnd)
            {
                if (track.ReceivingPackets.Count == 0 || track.ReceivingPackets[0].Position != track.Receiving.Start ||
                    !StartsPes(track.ReceivingPackets[0].Info))
                    throw TsJoinAudioPlan.Error(next.Span, "The receiving audio carried into the handoff cannot be bounded.", track.Receiving.Pid);
                AddPes(track.ReceivingPackets, 0, track.Receiving, next, nativeB, outgoing: false);
            }
            if (Peak(candidate) > Math.Max(Peak(nativeA), Peak(nativeB)))
                throw TsJoinAudioPlan.Error(previous.Span, "The combined audio queue exceeds the local native queue model.", track.Source.Pid);

            void AddPes(List<SourceSlot> slots, int firstPes, TsJoinAudioCopy copy, TsJoinAudioPlan.Carrier carrier,
                List<BufferEvent> native, bool outgoing)
            {
                for (var start = firstPes; start < slots.Count && (outgoing || slots[start].Position < headPacedEnd);)
                {
                    token.ThrowIfCancellationRequested();
                    var end = start + 1;
                    while (end < slots.Count && !StartsPes(slots[end].Info))
                        end++;
                    if (!carrier.Deadlines.TryGetValue(slots[start].Position, out var firstDeadline))
                        throw TsJoinAudioPlan.Error(carrier.Span, "A local audio PES has no verified queue deadline.", copy.Pid);
                    var firstDts = RelativeTicks(firstDeadline, carrier.Correction, witness);
                    // 不能按首个访问单元的解码时间释放整个 PES。用下一个 PES 的解码截止时间估算当前载荷的缓冲占用。
                    // 若下一 PES 以续帧数据开头，它的截止时间仍由跨包的那一帧决定。
                    // 这里仅以源流为基准估算最长停留时间，不模拟 T-STD，也不保证每个访问单元的缓冲状态。
                    long removal;
                    if (end < slots.Count && carrier.Deadlines.TryGetValue(slots[end].Position, out var nextDeadline))
                        removal = RelativeTicks(nextDeadline, carrier.Correction, witness);
                    else if (end == slots.Count && (outgoing || copy.End <= rightScanEnd))
                        removal = RelativeTicks(copy.EndPts90k, carrier.Correction, witness);
                    else if (!outgoing)
                        removal = Math.Max(firstDts, outgoingEnd);
                    else
                        throw TsJoinAudioPlan.Error(carrier.Span, "The outgoing PES has no verified queue removal fence.", copy.Pid);
                    if (removal < firstDts)
                        throw TsJoinAudioPlan.Error(carrier.Span, "The local audio queue deadlines run backward.", copy.Pid);

                    for (var index = start; index < end && removal > 0; index++)
                    {
                        var slot = slots[index];
                        if (!slot.Info.HasPayload || (!outgoing && slot.Position >= headPacedEnd))
                            continue;
                        var carry = outgoing && slot.Position < tailReadEnd;
                        var nativeArrival = carry ? 0 : Arrival(outgoing ? leftClocks : rightClocks, slot.Position, carrier, copy.Pid);
                        var outputArrival = outgoing && !carry ? Arrival(rightClocks, destinations[slot.Position], next, copy.Pid) : nativeArrival;
                        var bytes = PacketSize - slot.Info.PayloadOffset;
                        Include(native, nativeArrival, removal, bytes);
                        Include(candidate, outputArrival, removal, bytes);
                    }
                    start = end;
                }
            }
        }

        long Arrival(IReadOnlyList<TsJoinPacedClock> clocks, long position, TsJoinAudioPlan.Carrier carrier, int pid) =>
            TryArrival(clocks, position, witness, out var time, out _) ? time.Floor :
                throw TsJoinAudioPlan.Error(carrier.Span, "An in-flight audio packet has no verified PCR bracket.", pid);

        void Include(List<BufferEvent> events, long arrival, long removal, int bytes)
        {
            if (arrival >= outgoingEnd || arrival >= removal)
                return;
            events.Add(new(arrival, bytes));
            events.Add(new(removal, -bytes));
        }

        static long Peak(List<BufferEvent> events)
        {
            events.Sort((left, right) => left.Ticks != right.Ticks ? left.Ticks.CompareTo(right.Ticks) : left.Bytes.CompareTo(right.Bytes));
            long current = 0, peak = 0;
            foreach (var entry in events)
            {
                current += entry.Bytes;
                peak = Math.Max(peak, current);
            }
            return peak;
        }
    }

    private static ClockSlot? ClockAt(TsJoinAudioPlan.Carrier carrier, long position, ReadOnlySpan<byte> packet)
    {
        var span = carrier.Span;
        var info = TsPacketParser.Parse(packet);
        if (!info.PcrFlag && !info.Discontinuity)
            return null;
        var inVideo = position >= span.Range.StartPosition && position < span.Range.EndPosition;
        var retained = inVideo || (!info.HasPayload && info.PcrFlag);
        if (info.ScramblingControl != 0 || info.Discontinuity ||
            !TsJoinPcrSeam.TryRead(packet, info, out var ticks) || (packet[10] & 0x7E) != 0x7E)
            return new(position, null, retained, false);
        var pcrOnly = info.AdaptationControl == 2 && info.AdaptationLength == 183 && info.AdaptationFlags == 0x10 &&
            !info.PayloadStart && !packet[12..].ContainsAnyExcept(byte.MaxValue);
        return new(position, ticks + (carrier.Correction & TimestampMask) * 300, retained, pcrOnly);
    }

    private static List<TsJoinPacedClock> ReadClockRun(List<ClockSlot> clocks, int start, int end)
    {
        var run = new List<TsJoinPacedClock>();
        for (var index = start; index < end; index++)
        {
            var clock = clocks[index];
            if (clock.Ticks is not { } ticks || (index > start && !IsClockInterval(clocks[index - 1], clock)))
                break;
            run.Add(new(clock.Position, ticks));
        }
        return run;
    }

    private static bool IsClockInterval(ClockSlot earlier, ClockSlot later) =>
        earlier.Ticks is { } start && later.Ticks is { } end &&
        TsJoinPcrSeam.Difference(end, start) is > 0 and <= TsJoinPcrSeam.MaximumInterval;

    private static string IdentifyClocks(IReadOnlyList<TsJoinPacedClock> leftTail, IReadOnlyList<TsJoinPacedClock> nativeA,
        IReadOnlyList<TsJoinPacedClock> nativeB, IReadOnlyList<TsJoinPacedClock> outputHead, int outputCount)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(leftTail, leftTail.Count);
        Append(nativeA, nativeA.Count);
        Append(nativeB, nativeB.Count);
        Append(outputHead, outputCount);
        return Convert.ToHexString(hash.GetHashAndReset());

        void Append(IReadOnlyList<TsJoinPacedClock> clocks, int count)
        {
            Span<byte> pair = stackalloc byte[2 * sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(pair, count);
            hash.AppendData(pair[..sizeof(long)]);
            for (var index = 0; index < count; index++)
            {
                var clock = clocks[index];
                BinaryPrimitives.WriteInt64LittleEndian(pair, clock.Position);
                BinaryPrimitives.WriteInt64LittleEndian(pair[sizeof(long)..], clock.Ticks);
                hash.AppendData(pair);
            }
        }
    }

    private static bool IsNullSlot(ReadOnlySpan<byte> packet) =>
        (packet[1] & 0xE0) == 0 && (packet[3] & 0xF0) == 0x10;

    private static bool IsNativeRatePacket(ReadOnlySpan<byte> packet) =>
        TsPacketParser.Parse(packet) is { IsValid: true, TransportError: false, Discontinuity: false, ScramblingControl: 0 };

    private static bool StartsPes(TsPacketInfo info) => info.HasPayload && info.PayloadStart;

    private static long RelativeTicks(long timestamp90k, long correction90k, long origin) =>
        TsJoinPcrSeam.Difference(((timestamp90k + correction90k) & TimestampMask) * 300, origin);

    private static async Task ScanAsync(FileStream source, long start, long end, byte[] buffer, PacketVisitor visit,
        CancellationToken token)
    {
        source.Position = start;
        for (var position = start; position < end;)
        {
            token.ThrowIfCancellationRequested();
            var count = (int)Math.Min(BufferSize, end - position);
            await source.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            for (var offset = 0; offset < count; offset += PacketSize)
            {
                var packet = buffer.AsSpan(offset, PacketSize);
                visit(position + offset, ReadPid(packet, position + offset), packet);
            }
            position += count;
        }
    }

    private delegate void PacketVisitor(long position, int pid, ReadOnlySpan<byte> packet);

    private sealed record SourceSlot(long Position, byte[] Original, TsJoinAudioPacket? Edit)
    {
        public byte[] Bytes => Edit?.Replacement ?? Original;
        public TsPacketInfo Info { get; } = TsPacketParser.Parse(Edit?.Replacement ?? Original);
    }

    private sealed record Donor(SourceSlot Source, byte[] Packet, long Deadline90k, bool StartsPes);
    private readonly record struct SlotRequest(Donor Donor, int Earliest, int Latest);

    private sealed class DonorQueue(SlotRequest[] requests, TsJoinAudioBurst burst)
    {
        private int index;
        public TsJoinAudioBurst Burst { get; } = burst;
        public SlotRequest Head => requests[index];
        public bool Advance() => ++index < requests.Length;
    }
    private readonly record struct ClockSlot(long Position, long? Ticks, bool Retained, bool IsPcrOnly);
    private readonly record struct BufferEvent(long Ticks, int Bytes);

    private sealed class TailTrack(TsJoinAudioCopy source, TsJoinAudioCopy receiving)
    {
        public TsJoinAudioCopy Source { get; } = source;
        public TsJoinAudioCopy Receiving { get; } = receiving;
        public List<SourceSlot> Packets { get; } = [];
        public List<SourceSlot> ReceivingPackets { get; } = [];
        public List<Donor> Donors { get; } = [];
        public List<long> NativeLeft { get; } = [];
        public List<long> NativeRight { get; } = [];
        public TsJoinAudioBurst? Burst { get; set; }
        public long FirstReceivingPesLast { get; set; } = long.MaxValue;
        public bool FirstReceivingPesComplete { get; set; }
    }
}
