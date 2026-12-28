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

// Carrier 决定从哪个源文件读包，Owner 标明这段音频属于哪个片段。
internal readonly record struct TsJoinAudioCopy(int Owner, int Pid, long Start, long End, long FirstPts90k, long EndPts90k);

internal sealed class TsJoinAudioPlan(TsJoinAudioPlan.Carrier[] carriers,
    IReadOnlyDictionary<int, TsJoinAudioHandoff>? handoffs = null)
{
    private const long Wrap90k = 1L << 33;
    private const int TailClockSearchBytes = BufferSize * 2;
    public IReadOnlyList<Carrier> Carriers { get; } = carriers;
    public string Identity { get; } = CalculateIdentity(carriers, handoffs);

    internal TsJoinAudioHandoff? HandoffTo(int nextSpan) => handoffs?.GetValueOrDefault(nextSpan);

    internal async Task<TsJoinAudioPlan> PlaceTailAsync(IMediaFileAccess access, int nextSpan, CancellationToken token)
    {
        var previous = Carriers[nextSpan - 1];
        var next = Carriers[nextSpan];
        if (nextSpan > 1 && Carriers[nextSpan - 2].Audio.Any(copy => copy.Owner == nextSpan - 1))
            throw Error(previous.Span, "A handoff cannot displace audio already sent in an earlier carrier.", previous.Span.Program.PcrPid);
        var handoff = await TsJoinAudioHandoff.CreateAsync(access, previous, next, nextSpan, token).ConfigureAwait(false);
        if (HandoffTo(nextSpan - 1) is { } earlier && earlier.HeadPacedEnd > handoff.TailPacedStart ||
            HandoffTo(nextSpan + 1) is { } later && handoff.HeadPacedEnd > later.TailPacedStart)
            throw Error(next.Span, "Adjacent audio placements would overlap in the same carrier.", next.Span.Range.VideoPid);

        var placements = handoffs is null ? new Dictionary<int, TsJoinAudioHandoff>() : new(handoffs);
        placements.Add(nextSpan, handoff);
        return new(Carriers.ToArray(), placements);
    }

    internal sealed class Carrier(PreparedSpan span, long correction)
    {
        public PreparedSpan Span { get; } = span;
        public long Correction { get; } = correction;
        public List<TsJoinAudioCopy> Audio { get; } = [];
        public Dictionary<long, TsJoinAudioPacket> Replacements { get; } = [];
        public Dictionary<long, long> Deadlines { get; } = [];
        public long Start { get; set; } = span.Range.StartPosition;
        public long End { get; set; } = span.Range.EndPosition;
        public long OverlapEnd { get; set; } = span.Range.EndPosition;

        public TsJoinAudioCopy? AudioAt(int pid, long position)
        {
            foreach (var copy in Audio)
                if (copy.Pid == pid && position >= copy.Start && position < copy.End)
                    return copy;
            return null;
        }
    }

    public static async Task<TsJoinAudioPlan> CreateAsync(IMediaFileAccess access, IReadOnlyList<PreparedSpan> spans,
        CancellationToken token, bool reinterleave = false)
    {
        var carriers = new Carrier[spans.Count];
        var audioEnds = new Dictionary<int, long>();
        var latmConfigurations = new Dictionary<int, TsJoinLatmConfig?>();
        long? previousVideoEnd = null;
        long? previousVideoDts = null;
        for (var index = 0; index < spans.Count; index++)
        {
            var span = spans[index];
            var range = span.Range;
            var audio = span.Tracks.Where(pair => pair.Value.AudioFormat is not null).ToArray();
            if (range.VideoPresentationWindow is not { } window || window.End90k <= window.Start90k || audio.Length == 0)
                throw Error(span, "No verified video presentation window for audio.", audio.FirstOrDefault().Key, TsJoinError.AudioWindow);

            var video = span.Tracks[range.VideoPid].Timeline;
            var correction = previousVideoEnd is { } end ? end - window.Start90k : 0;
            var firstDts = Near(video.HasDts ? video.MinimumDts : video.MinimumPts, window.Start90k);
            if (Near(video.MinimumPts, window.Start90k) != window.Start90k ||
                previousVideoDts is { } dts && firstDts + correction <= dts)
                throw Error(span, "Cannot keep the video presentation and decoding order without shifting the seam.", range.VideoPid);
            previousVideoEnd = window.End90k + correction;
            previousVideoDts = Near(video.HasDts ? video.MaximumDts : video.EndOfVideoPts(1) - 1, window.End90k) + correction;

            var carrier = carriers[index] = new Carrier(span, correction);
            await using var stream = OpenSource(access, range.SourcePath);
            span.CheckSource(stream);
            foreach (var (pid, track) in audio)
            {
                var previousConfig = latmConfigurations.GetValueOrDefault(track.OutputPid);
                // 上一段最后一个完整的访问单元可能越过视频出点。按输出音轨换算出它在本段覆盖的时间，
                // 从下一个完整的访问单元开始保留音频，避免为消除重叠而逐段推迟视频时钟。
                var start = window.Start90k;
                if (audioEnds.TryGetValue(track.OutputPid, out var audioEnd))
                    start = Math.Max(start, audioEnd - correction);
                var selected = await TsClipMergeAudioFrames.LocateJoinAudioWindowAsync(stream, range.SourcePath, span.Layout, pid,
                    track.AudioFormat!.Value, range.StartPosition, range.EndPosition, start, window.End90k,
                    previousConfig, token).ConfigureAwait(false);
                if (track.AudioFormat == TsJoinAudioFormat.Latm)
                {
                    if (previousConfig is not null && selected.FinalLatmConfig is { } configuration &&
                        !TsJoinLatmReader.SameConfiguration(previousConfig, configuration))
                        throw Error(span, "The verified LATM configuration differs between the clips.", pid, TsJoinError.AudioWindow);
                    latmConfigurations[track.OutputPid] = selected.FinalLatmConfig;
                }
                audioEnds[track.OutputPid] = selected.EndPts90k + correction;
                carrier.Audio.Add(new(index, pid, selected.StartPosition, selected.EndPosition, selected.FirstPts90k, selected.EndPts90k));
                foreach (var proof in selected.Deadlines)
                    carrier.Deadlines.Add(proof.Position, proof.Dts90k);
                foreach (var edit in selected.Edits)
                {
                    var packets = TsJoinAudioRepacketizer.Repack(edit, range.SourcePath, pid);
                    for (var slot = 0; slot < packets.Length; slot++)
                    {
                        var position = edit.Slots[slot].Position;
                        if (position < selected.StartPosition || position >= selected.EndPosition ||
                            !carrier.Replacements.TryAdd(position, packets[slot]))
                            throw Error(span, "The audio boundary PES conflicts with another packet edit.", pid, TsJoinError.AudioWindow);
                    }
                    carrier.Deadlines[edit.Slots[0].Position] = edit.Deadline90k;
                }
            }
            span.CheckSource(stream);
        }

        for (var index = 1; index < carriers.Length; index++)
            await ReuseOverlapAsync(access, carriers[index - 1], carriers[index], token).ConfigureAwait(false);
        foreach (var carrier in carriers)
        {
            foreach (var copy in carrier.Audio)
            {
                carrier.Start = Math.Min(carrier.Start, copy.Start);
                carrier.End = Math.Max(carrier.End, copy.End);
            }
            if (!reinterleave && carrier.End > carrier.Span.Range.EndPosition)
                carrier.End = await ReadThroughTailClockAsync(access, carrier, token).ConfigureAwait(false);
        }
        return new TsJoinAudioPlan(carriers);
    }

    private static async Task ReuseOverlapAsync(IMediaFileAccess access, Carrier previous, Carrier next,
        CancellationToken token)
    {
        var left = previous.Span;
        var right = next.Span;
        var leftEnd = left.Range.EndPosition;
        var rightStart = right.Range.StartPosition;
        if ((previous.Correction - next.Correction) % Wrap90k != 0 ||
            left.Program.ProgramNumber != right.Program.ProgramNumber || left.Program.PcrPid != right.Program.PcrPid)
            return;

        var delta = rightStart - leftEnd;
        if (previous.Replacements.Count != 0 || next.Replacements.Count != 0)
        {
            var sameSource = string.Equals(left.Range.SourcePath, right.Range.SourcePath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            var shift = sameSource ? 0 : delta;
            foreach (var outgoing in previous.Audio)
            foreach (var incoming in next.Audio)
            {
                if (outgoing.Pid != incoming.Pid || left.Tracks[outgoing.Pid].OutputPid != right.Tracks[incoming.Pid].OutputPid)
                    continue;
                var start = Math.Max(outgoing.Start, incoming.Start - shift);
                var end = Math.Min(outgoing.End, incoming.End - shift);
                if (start < end && (sameSource ||
                    await IdenticalAsync(access, left, start, right, start + shift, end - start, token).ConfigureAwait(false)))
                    throw Error(right, "The cuts would reuse the same original audio packet slots.", incoming.Pid, TsJoinError.AudioWindow);
            }
        }

        var tails = previous.Audio.Where(copy => copy.End > leftEnd).ToArray();
        if (tails.Length == 0)
            return;
        var overlapEnd = tails.Max(copy => copy.End);
        if (overlapEnd + delta > right.Range.EndPosition || tails.Any(copy =>
                !right.Tracks.TryGetValue(copy.Pid, out var track) || track.AudioFormat != left.Tracks[copy.Pid].AudioFormat ||
                track.OutputPid != left.Tracks[copy.Pid].OutputPid ||
                next.Audio.Any(other => other.Pid == copy.Pid && other.Start < copy.End + delta)))
            return;

        // 只有逐包一致才能改从另一个文件读取。仅 PTS 或基本流相同，并不代表 CC、TEI 和时钟也一致。
        if (!await IdenticalAsync(access, left, leftEnd, right, rightStart, overlapEnd - leftEnd, token).ConfigureAwait(false))
            return;
        previous.OverlapEnd = overlapEnd;
        foreach (var copy in tails)
        {
            previous.Audio.Remove(copy);
            if (copy.Start < leftEnd)
                previous.Audio.Add(copy with { End = leftEnd });
            next.Audio.Add(copy with { Start = Math.Max(copy.Start, leftEnd) + delta, End = copy.End + delta });
        }
        foreach (var (position, value) in previous.Replacements.Where(item => item.Key >= leftEnd).ToArray())
        {
            if (!next.Replacements.TryAdd(position + delta, value))
                throw Error(right, "Two audio ranges would rewrite the same original packet slot.", ReadPid(value.Original, position));
            previous.Replacements.Remove(position);
        }
        foreach (var (position, deadline) in previous.Deadlines.Where(item => item.Key >= leftEnd).ToArray())
        {
            if (!next.Deadlines.TryAdd(position + delta, deadline))
                throw Error(right, "Two audio ranges would supply conflicting timestamp evidence.", right.Range.VideoPid);
            previous.Deadlines.Remove(position);
        }
    }

    private static async Task<bool> IdenticalAsync(IMediaFileAccess access, PreparedSpan left, long leftStart,
        PreparedSpan right, long rightStart, long length, CancellationToken token)
    {
        if (leftStart == rightStart && string.Equals(left.Range.SourcePath, right.Range.SourcePath, StringComparison.Ordinal))
            return true;
        await using var a = OpenSource(access, left.Range.SourcePath);
        await using var b = OpenSource(access, right.Range.SourcePath);
        left.CheckSource(a);
        right.CheckSource(b);
        a.Position = leftStart;
        b.Position = rightStart;
        var buffer = ArrayPool<byte>.Shared.Rent(2 * BufferSize);
        try
        {
            while (length > 0)
            {
                var count = (int)Math.Min(length, BufferSize);
                await a.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                await b.ReadExactlyAsync(buffer.AsMemory(BufferSize, count), token).ConfigureAwait(false);
                if (!buffer.AsSpan(0, count).SequenceEqual(buffer.AsSpan(BufferSize, count)))
                    return false;
                length -= count;
            }
            left.CheckSource(a);
            right.CheckSource(b);
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static async Task<long> ReadThroughTailClockAsync(IMediaFileAccess access, Carrier carrier, CancellationToken token)
    {
        var span = carrier.Span;
        await using var source = OpenSource(access, span.Range.SourcePath);
        span.CheckSource(source);
        var end = Math.Min(source.Length, carrier.End + TailClockSearchBytes);
        end -= (end - carrier.End) % TsPacket.Size;
        source.Position = carrier.End;
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            for (var position = carrier.End; position < end;)
            {
                var count = (int)Math.Min(BufferSize, end - position);
                await source.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                for (var offset = 0; offset < count; offset += TsPacket.Size)
                {
                    var packet = buffer.AsSpan(offset, TsPacket.Size);
                    if (ReadPid(packet, position + offset) != span.Program.PcrPid)
                        continue;
                    var info = TsPacketParser.Parse(packet);
                    if (!info.HasPayload && TsJoinPcrSeam.TryRead(packet, info, out _))
                        return position + offset + TsPacket.Size;
                }
                position += count;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        throw Error(span, "No original PCR-only packet verifies the audio tail.", carrier.Audio[^1].Pid);
    }

    private static string CalculateIdentity(IEnumerable<Carrier> carriers, IReadOnlyDictionary<int, TsJoinAudioHandoff>? handoffs)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var carrier in carriers)
        {
            Add(carrier.Span.Range.StartPosition);
            Add(carrier.Span.Range.EndPosition);
            Add(carrier.Start);
            Add(carrier.End);
            Add(carrier.OverlapEnd);
            Add(carrier.Correction);
            Add(carrier.Audio.Count);
            foreach (var copy in carrier.Audio)
            {
                Add(copy.Owner);
                Add(copy.Pid);
                Add(carrier.Span.Tracks[copy.Pid].OutputPid);
                Add(copy.Start);
                Add(copy.End);
                Add(copy.FirstPts90k);
                Add(copy.EndPts90k);
            }
            Add(carrier.Deadlines.Count);
            foreach (var (position, deadline) in carrier.Deadlines.OrderBy(item => item.Key))
            {
                Add(position);
                Add(deadline);
            }
            Add(carrier.Replacements.Count);
            foreach (var (position, packet) in carrier.Replacements.OrderBy(item => item.Key))
            {
                Add(position);
                hash.AppendData(packet.Original);
                hash.AppendData(packet.Replacement);
            }
        }
        if (handoffs is not null)
        {
            Add(handoffs.Count);
            foreach (var (index, handoff) in handoffs.OrderBy(item => item.Key))
            {
                Add(index);
                Add(handoff.TailPacedStart);
                Add(handoff.TailReadEnd);
                Add(handoff.HeadPacedEnd);
                Add(handoff.PaddingPackets);
                hash.AppendData(Convert.FromHexString(handoff.ClockIdentity));
                Add(handoff.Moves.Count);
                foreach (var (target, move) in handoff.Moves.OrderBy(item => item.Key))
                {
                    Add(target);
                    Add(move.SourcePosition);
                    Add(move.Pid);
                    Add(move.Deadline90k ?? long.MinValue);
                    hash.AppendData(move.OriginalPacket);
                    hash.AppendData(move.TargetSlot);
                    hash.AppendData(move.Packet);
                }
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset());

        void Add(long value)
        {
            Span<byte> bytes = stackalloc byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
            hash.AppendData(bytes);
        }
    }

    private static long Near(long value, long reference)
    {
        var rawReference = (reference % Wrap90k + Wrap90k) % Wrap90k;
        var rawValue = (value % Wrap90k + Wrap90k) % Wrap90k;
        return TsTimestampFieldCodec.UnwrapTimestamp(rawValue, rawReference, reference - rawReference);
    }

    internal static InvalidDataException Error(PreparedSpan span, string message, int pid, TsJoinError code = TsJoinError.AudioInterleave) =>
        TsJoinFailure.Create(code, span.Range.SourcePath, message, pid, audio: true);
}
