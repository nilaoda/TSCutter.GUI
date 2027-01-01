using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.TransportStream.Packets;

namespace TSCutter.Core.Editing;

public sealed partial class TsClipMergeAudioFrames
{
    // 同一时刻的音频包可能比视频包晚几个 MiB 才出现，因此在切点附近预留有限的探测范围。
    private const int JoinAudioProbeBytes = 8 * 1024 * 1024;
    private const int MaximumJoinAudioPesBytes = ushort.MaxValue + 6;

    internal static async Task<TsJoinAudioWindow> LocateJoinAudioWindowAsync(Stream source, string path,
        TsPacketLayout layout, int pid, TsJoinAudioFormat format, long videoStartPosition, long videoEndPosition,
        long startPts90k, long endPts90k, TsJoinLatmConfig? outputLatmConfig, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var probe = new JoinAudioProbe(path, pid, format, startPts90k, endPts90k);
        if (!source.CanRead || !source.CanSeek || !layout.IsSupported || startPts90k >= endPts90k ||
            videoStartPosition < layout.PacketOffset ||
            videoStartPosition >= videoEndPosition || videoEndPosition > source.Length)
            throw probe.Error("Invalid source or video window for the audio probe.");

        var sourceLength = source.Length;
        var headStart = ScanStart(videoStartPosition);
        var headEnd = ScanEnd(videoStartPosition);
        var tailStart = ScanStart(videoEndPosition);
        var tailEnd = ScanEnd(videoEndPosition);
        var savedPosition = source.Position;
        try
        {
            // 首尾窗口重叠时合并读取，以跟踪跨 PES 的帧和沿用的 LATM 配置。窗口不重叠时跳过中间部分。
            var combined = tailStart <= headEnd;
            var headRuns = await probe.ReadAsync(source, layout, headStart, combined ? tailEnd : headEnd,
                sourceLength, startPts90k, token).ConfigureAwait(false);
            var first = probe.LocateEdge(headRuns, startPts90k, leading: true);
            if (first.Unit.Pts90k >= endPts90k)
                throw probe.Error("The PTS window contains no selectable audio access unit.");
            var tailRuns = combined ? headRuns : await probe.ReadAsync(source, layout, tailStart, tailEnd,
                sourceLength, endPts90k, token).ConfigureAwait(false);
            var last = probe.LocateEdge(tailRuns, endPts90k, leading: false);
            token.ThrowIfCancellationRequested();
            return probe.MakeWindow(first, last, headRuns, tailRuns, outputLatmConfig, token);
        }
        catch (EndOfStreamException)
        {
            throw probe.Error("The source ended before the audio PTS window could be verified.");
        }
        catch (OverflowException)
        {
            throw probe.Error("The audio PTS window exceeds the timing or PES limits.");
        }
        finally
        {
            source.Position = savedPosition;
        }

        // 首尾可能属于不同的同步区间，各自从已确认的视频切点按整包向两侧扩展。
        long ScanStart(long position) => Math.Max(layout.PacketOffset,
            position - JoinAudioProbeBytes / layout.PacketSize * layout.PacketSize);
        long ScanEnd(long position) => position +
            Math.Min(sourceLength - position, JoinAudioProbeBytes) / layout.PacketSize * layout.PacketSize;
    }

    private static bool IsPrimaryDolbyFrame(TsJoinAudioFrame frame) =>
        frame.SubstreamId == 0 && frame.StreamType is 0 or 2;

    private static bool IsDependentDolbyFrame(TsJoinAudioFrame primary, TsJoinAudioFrame next, int dependentId) =>
        primary.StreamType == 0 && next.StreamType == 1 && next.SubstreamId == dependentId &&
        next.SampleRate == primary.SampleRate && next.Samples == primary.Samples;

    // FFmpeg 已按访问单元拆包。E-AC-3 的依赖子流与独立子流一起保留，时长只计算一次。
    internal static bool IsCompleteJoinAudioUnit(TsJoinAudioFormat format, ReadOnlySpan<byte> data)
    {
        if (!TryReadJoinFrame(format, data, out var frame) || frame.Length <= 0 || frame.Length > data.Length)
            return false;
        if (format != TsJoinAudioFormat.Eac3)
            return frame.Length == data.Length;
        if (!IsPrimaryDolbyFrame(frame))
            return false;
        var dependentId = 0;
        data = data[frame.Length..];
        while (!data.IsEmpty)
        {
            if (!TryReadJoinFrame(format, data, out var next) || next.Length <= 0 || next.Length > data.Length ||
                !IsDependentDolbyFrame(frame, next, dependentId++))
                return false;
            data = data[next.Length..];
        }
        return true;
    }

    private sealed class JoinAudioProbe(string path, int pid, TsJoinAudioFormat format, long startPts90k, long endPts90k)
    {
        public InvalidDataException Error(string detail) => TsJoinFailure.Create(TsJoinError.AudioWindow, path,
            $"{detail} ({format}, PID 0x{pid:X4}, {path})", pid, audio: true);

        public async Task<List<JoinAudioRun>> ReadAsync(Stream source, TsPacketLayout layout, long start, long end,
            long sourceLength, long ptsReference, CancellationToken token)
        {
            var stride = layout.PacketSize;
            var packets = ArrayPool<byte>.Shared.Rent(stride * 512);
            var pesBuffer = ArrayPool<byte>.Shared.Rent(MaximumJoinAudioPesBytes);
            var scanner = new JoinAudioPesScanner(pid, stride, start == layout.PacketOffset, pesBuffer);
            try
            {
                source.Position = start;
                while (source.Position <= end - stride)
                {
                    token.ThrowIfCancellationRequested();
                    var position = source.Position;
                    var count = (int)Math.Min(stride * 512, end - position);
                    count -= count % stride;
                    await source.ReadExactlyAsync(packets.AsMemory(0, count), token).ConfigureAwait(false);
                    for (var offset = 0; offset < count; offset += stride)
                    {
                        var packet = layout.GetPacketBody(packets.AsSpan(), offset);
                        if (packet[0] != TsPacket.SyncByte)
                        {
                            scanner.LostSync();
                            await TsPacketRecovery.ResumeAsync(source, position + offset, end, token).ConfigureAwait(false);
                            break;
                        }
                        scanner.Observe(packet, position + offset);
                    }
                }
                // 达到扫描上限并不意味着 PES 结束。文件末尾若有不足一包的数据，只有确定它不属于本轨时才按文件结束处理。
                var atEof = source.Position == sourceLength;
                var tailLength = sourceLength - source.Position;
                var prefixSize = layout.PrefixSize;
                if (tailLength > prefixSize && tailLength < stride)
                {
                    const int fixedHeaderSize = 4;
                    var count = (int)Math.Min(tailLength, prefixSize + fixedHeaderSize);
                    await source.ReadExactlyAsync(packets.AsMemory(0, count), token).ConfigureAwait(false);
                    var header = packets.AsSpan(prefixSize, count - prefixSize);
                    atEof = header[0] != TsPacket.SyncByte || header.Length == fixedHeaderSize &&
                        (header[3] & 0x30) != 0 && (((header[1] & 0x1f) << 8) | header[2]) != pid;
                }
                scanner.Complete(atEof);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pesBuffer);
                ArrayPool<byte>.Shared.Return(packets);
            }

            var runs = new List<JoinAudioRun>();
            foreach (var run in scanner.Runs)
                ReadUnits(run, ptsReference, runs, token);
            return runs;
        }

        private void ReadUnits(JoinAudioTransportRun run, long ptsReference, List<JoinAudioRun> result,
            CancellationToken token)
        {
            var es = new JoinAudioEs(run.Packets);
            for (var anchor = 0; anchor < es.Pes.Count;)
            {
                token.ThrowIfCancellationRequested();
                // 不在来源不明的续帧数据中搜索同步字。只从带有效 PTS 的 PES 载荷起点重新解析。
                if (es.Pes[anchor].RawPts is null)
                {
                    anchor++;
                    continue;
                }
                var atSourceStart = run.AtSourceStart && anchor == 0;
                var units = new List<JoinAudioUnit>();
                var clock = new JoinAudioClock();
                var latm = format == TsJoinAudioFormat.Latm ? new TsJoinLatmReader() : null;
                var offset = es.Offsets[anchor];
                var head = anchor;
                var previousHead = anchor - 1;
                var reachedEof = false;
                while (offset < es.Body.Length)
                {
                    token.ThrowIfCancellationRequested();
                    head = es.PesAt(offset, head);
                    var at = offset;
                    if (!ReadUnit(es, at, head, run.AtEof, latm, out var next, out var tail, out var frame,
                        out var announcesConfig))
                        break;
                    var lastContinuation = next == es.Offsets[tail + 1] ? tail + 1 : tail;
                    if (!HasNoUnusedTimestamp(es.Pes, head + 1, lastContinuation))
                        break;

                    var resumes = units.Count != 0 && head != previousHead && es.Pes[head].AfterGap;
                    if (head != previousHead && es.Pes[head].RawPts is { } raw)
                    {
                        const long mask = (1L << 33) - 1;
                        var reference = units.Count == 0 ? ptsReference : clock.Pts90k;
                        var pts = TsTimestampFieldCodec.UnwrapTimestamp(raw, reference & mask, reference & ~mask);
                        if (units.Count != 0 && pts <= units[^1].Pts90k)
                            break;
                        // 分段封装后首尾相连的录像，每段开头的计数重新开始。时间戳与前一帧相差不到半帧才说明没有丢帧。
                        if (resumes && Math.Abs(pts - clock.Pts90k) * 2 >= units[^1].EndPts90k - units[^1].Pts90k)
                        {
                            // 缺口中可能有前一主帧的依赖子流，不能确认前一帧完整。
                            if (format == TsJoinAudioFormat.Eac3)
                                units.RemoveAt(units.Count - 1);
                            break;
                        }
                        // 若 PES 的 PTS 与采样时钟取整后的值一致，就保留不足一个时钟周期的余数，避免逐包累积误差。
                        if (units.Count == 0 || pts != clock.Pts90k)
                            clock.Anchor(pts);
                    }
                    else if (resumes)
                        break;
                    var start = clock.Pts90k;
                    clock.Advance(frame.Samples, frame.SampleRate);
                    units.Add(new(at, next, head, tail, start, clock.Pts90k, latm?.Configuration, announcesConfig));
                    offset = next;
                    previousHead = head;
                    if (offset == es.Body.Length)
                        reachedEof = run.AtEof;
                }

                if (units.Count > 0)
                    result.Add(new(es, units, atSourceStart, reachedEof));
                if (offset == es.Body.Length)
                    break;
                // 解析失败前读出的完整访问单元仍可用于判断较早的切点。下一次尝试必须从 PES 起点开始。
                anchor = es.Offsets[head] == offset && head > anchor ? head : head + 1;
            }
        }

        private bool ReadUnit(JoinAudioEs es, int start, int head, bool atEof, TsJoinLatmReader? latm,
            out int end, out int tail, out TsJoinAudioFrame frame, out bool announcesConfig)
        {
            end = start;
            tail = head;
            var body = es.Body.AsSpan(start);
            announcesConfig = false;
            if (!(latm is null ? TryReadJoinFrame(format, body, out frame) :
                latm.TryRead(body, out frame, out announcesConfig)) || !IsCompleteFrame(body, frame))
                return false;
            if (!AdvanceFrame(es, start, frame.Length, ref end, ref tail))
                return false;
            if (format != TsJoinAudioFormat.Eac3)
                return true;
            if (!IsPrimaryDolbyFrame(frame))
                return false;

            // ETSI TS 102 366 E.1.3.1：依赖子流紧随独立子流，编号从 0 连续递增，采样率和音频块数必须与独立子流一致。
            var dependentId = 0;
            while (end < es.Body.Length)
            {
                body = es.Body.AsSpan(end);
                if (!TryReadJoinFrame(format, body, out var next) || !IsCompleteFrame(body, next))
                    return false;
                if (IsPrimaryDolbyFrame(next))
                    return true;
                // 计数跳变后的依赖子流不一定属于跳变前的主帧。
                var nextPes = es.PesAt(end, tail);
                if (!IsDependentDolbyFrame(frame, next, dependentId) ||
                    es.Pes[nextPes].AfterGap && es.Offsets[nextPes] == end)
                    return false;
                dependentId++;
                if (!AdvanceFrame(es, end, next.Length, ref end, ref tail))
                    return false;
            }
            // 后面可能还有依赖子流的同步帧。未读到下一独立帧时，只有到达文件末尾才能确认本访问单元完整。
            return atEof;
        }

        private static bool IsCompleteFrame(ReadOnlySpan<byte> body, TsJoinAudioFrame frame) =>
            frame.Length > 0 && frame.Length <= body.Length && frame.SampleRate > 0 && frame.Samples > 0;

        private static bool AdvanceFrame(JoinAudioEs es, int start, int length, ref int end, ref int tail)
        {
            tail = es.PesAt(start, tail);
            end = start + length;
            var finalPes = es.PesAt(end - 1, tail);
            for (var index = tail + 1; index <= finalPes; index++)
                // 若 PES 从同步帧中间开始，其数据对齐标志就不能为 1；计数跳变处也不能证明两侧属于同一帧。
                if (es.Pes[index].DataAligned || es.Pes[index].AfterGap)
                    return false;
            tail = finalPes;
            return true;
        }

        private static bool HasNoUnusedTimestamp(IReadOnlyList<JoinAudioPes> pes, int first, int end)
        {
            for (var index = first; index < end; index++)
                if (pes[index].RawPts is not null)
                    return false; // 若 PES 中只有上一帧的剩余数据，就不能用它的 PTS 为新帧定位。
            return true;
        }

        public JoinAudioEdge LocateEdge(List<JoinAudioRun> runs, long cutPts, bool leading)
        {
            JoinAudioEdge? selected = null;
            foreach (var run in runs)
            {
                var next = run.Units.FindIndex(unit => unit.Pts90k >= cutPts);
                int index;
                if (next > 0 || next == 0 && leading && run.AtSourceStart)
                    index = leading ? next : next - 1;
                else if (next < 0 && !leading && run.AtEof)
                    index = run.Units.Count - 1;
                else
                {
                    // 若扫描从切点或更晚的位置开始，后续的时钟重置不能证明切点前没有音频。
                    if (next == 0 && selected is null)
                        break;
                    continue;
                }

                var candidate = new JoinAudioEdge(run, run.Units[index]);
                if (selected is { } earlier && earlier.Position != candidate.Position)
                    throw Error("More than one source timestamp epoch matches the audio cut.");
                selected ??= candidate;
            }
            return selected ?? throw Error(leading ? "Cannot verify the leading audio access unit." :
                "Cannot verify the trailing audio access unit.");
        }

        public TsJoinAudioWindow MakeWindow(JoinAudioEdge first, JoinAudioEdge last, List<JoinAudioRun> headRuns,
            List<JoinAudioRun> tailRuns, TsJoinLatmConfig? outputLatmConfig, CancellationToken token)
        {
            var headEs = first.Run.Es;
            var tailEs = last.Run.Es;
            var firstPes = headEs.Pes[first.Unit.Head];
            var lastPes = tailEs.Pes[last.Unit.Tail];
            var firstOffset = first.Unit.Start - headEs.Offsets[first.Unit.Head];
            var lastOffset = last.Unit.End - tailEs.Offsets[last.Unit.Tail];
            if (firstPes.Start > lastPes.Start || (firstPes.Start == lastPes.Start && firstOffset >= lastOffset) ||
                last.Unit.Pts90k < first.Unit.Pts90k || last.Unit.Pts90k < startPts90k)
                throw Error("The audio boundaries disagree in source position or PTS order.");

            var evidence = new SortedDictionary<long, JoinAudioProof>();
            Collect(headRuns);
            if (!ReferenceEquals(headRuns, tailRuns))
                Collect(tailRuns);

            var replacements = new SortedDictionary<long, byte[]>();
            if (firstOffset > 0 || firstPes.RawPts is null)
                replacements.Add(firstPes.Start, KeptBody(firstPes).ToArray());
            if (lastOffset < lastPes.Body.Length)
                replacements[lastPes.Start] = KeptBody(lastPes).ToArray();

            if (format == TsJoinAudioFormat.Latm && !first.Unit.AnnouncesConfig)
            {
                if (first.Unit.Configuration is not { } configuration)
                    throw Error("The first retained LATM access unit has no verified configuration.");
                if (outputLatmConfig is null || !TsJoinLatmReader.SameConfiguration(outputLatmConfig, configuration))
                    InjectLatmConfiguration(configuration);
            }

            var edits = new List<TsJoinAudioPesEdit>(replacements.Count);
            foreach (var (position, body) in replacements)
            {
                var proof = evidence[position];
                if (!proof.Pes.CanEdit || proof.VerifiedThrough != proof.Pes.Body.Length || proof.Deadline is not { } deadline ||
                    body.Length > EditBodyCapacity(proof) || body.Length < proof.Pes.Slots.Count - 1 ||
                    (!proof.StartsWithAccessUnit && TsPacketParser.Parse(proof.Pes.Slots[0].Packet).RandomAccess))
                    throw Error("The trimmed PES cannot be rewritten in its original clean TS slots.");
                edits.Add(new(proof.Pes.Header.ToArray(), body, proof.FirstPts, deadline, proof.Pes.Slots,
                    proof.StartsWithAccessUnit));
            }
            var deadlines = new List<TsJoinAudioDeadline>();
            foreach (var proof in evidence.Values)
                if (proof.Deadline is { } deadline)
                    deadlines.Add(new(proof.Pes.Start, deadline));
            return new(firstPes.Start, lastPes.End, first.Unit.Pts90k, last.Unit.EndPts90k, edits, deadlines,
                last.Unit.Configuration);

            int KeepStart(JoinAudioPes pes) => pes.Start == firstPes.Start ? firstOffset : 0;
            int KeepEnd(JoinAudioPes pes) => pes.Start == lastPes.Start ? lastOffset : pes.Body.Length;
            ReadOnlySpan<byte> KeptBody(JoinAudioPes pes) => pes.Body[KeepStart(pes)..KeepEnd(pes)];

            void Collect(List<JoinAudioRun> runs)
            {
                foreach (var run in runs)
                foreach (var unit in run.Units)
                {
                    token.ThrowIfCancellationRequested();
                    for (var index = unit.Head; index <= unit.Tail; index++)
                    {
                        var pes = run.Es.Pes[index];
                        if (pes.Start < firstPes.Start || pes.Start > lastPes.Start)
                            continue;
                        var origin = run.Es.Offsets[index];
                        var offset = Math.Max(unit.Start - origin, 0);
                        var end = Math.Min(unit.End - origin, pes.Body.Length);
                        if (!evidence.TryGetValue(pes.Start, out var proof))
                            evidence.Add(pes.Start, proof = new(pes));
                        if (offset <= proof.VerifiedThrough)
                            proof.VerifiedThrough = Math.Max(proof.VerifiedThrough, end);
                        if (Math.Max(offset, KeepStart(pes)) >= Math.Min(end, KeepEnd(pes)))
                            continue;
                        if (unit.Pts90k < startPts90k || unit.Pts90k >= endPts90k)
                            throw Error("A verified audio access unit falls outside the contiguous PTS window.");
                        proof.Deadline = Math.Min(proof.Deadline ?? unit.Pts90k, unit.Pts90k);
                        if (index == unit.Head && proof.FirstPts is null)
                        {
                            proof.FirstPts = unit.Pts90k;
                            proof.StartsWithAccessUnit = unit.Start - origin == KeepStart(pes);
                        }
                    }
                }
            }

            void InjectLatmConfiguration(TsJoinLatmConfig configuration)
            {
                var unit = first.Unit;
                var newFrame = TsJoinLatmReader.WithConfiguration(headEs.Body.AsSpan(unit.Start, unit.End - unit.Start), configuration);
                if (newFrame is null || newFrame.Length < unit.End - unit.Start)
                    throw Error("Cannot synthesize the first LATM access unit with its source configuration.");
                // LOAS 帧可能跨越多个 PES。补入配置后，原来承载该帧的每个 PES 至少保留一字节，后续访问单元的位置不变。
                var pieces = new (int OldLength, int Length, int Minimum, int Maximum)[unit.Tail - unit.Head + 1];
                var remaining = newFrame.Length;
                for (var piece = 0; piece < pieces.Length; piece++)
                {
                    var index = unit.Head + piece;
                    var pes = headEs.Pes[index];
                    var proof = evidence[pes.Start];
                    if (!pes.CanEdit)
                        throw Error("Cannot edit the first LATM access unit in a PES with source transport metadata or duplicates.");
                    var oldLength = Math.Min(unit.End, headEs.Offsets[index + 1]) -
                        Math.Max(unit.Start, headEs.Offsets[index]);
                    var suffixLength = KeptBody(pes).Length - oldLength;
                    var minimum = Math.Max(1, pes.Slots.Count - 1 - suffixLength);
                    var maximum = EditBodyCapacity(proof) - suffixLength;
                    if (minimum > maximum)
                        throw Error("The first LATM configuration does not fit in the retained PES slots.");
                    var length = Math.Clamp(oldLength, minimum, maximum);
                    pieces[piece] = (oldLength, length, minimum, maximum);
                    remaining -= length;
                }

                // 首个 PES 补入 PTS 后，可用空间可能变小。将放不下的 LOAS 数据移到后续仍有余量的 PES 中。
                for (var piece = 0; remaining != 0 && piece < pieces.Length; piece++)
                {
                    ref var allocation = ref pieces[piece];
                    var change = Math.Clamp(remaining, allocation.Minimum - allocation.Length,
                        allocation.Maximum - allocation.Length);
                    allocation.Length += change;
                    remaining -= change;
                }
                if (remaining != 0)
                    throw Error("The first LATM configuration does not fit in the retained PES slots.");

                var consumed = 0;
                for (var piece = 0; piece < pieces.Length; piece++)
                {
                    var pes = headEs.Pes[unit.Head + piece];
                    var allocation = pieces[piece];
                    var suffix = KeptBody(pes)[allocation.OldLength..];
                    var body = new byte[allocation.Length + suffix.Length];
                    newFrame.AsSpan(consumed, allocation.Length).CopyTo(body);
                    suffix.CopyTo(body.AsSpan(allocation.Length));
                    replacements[pes.Start] = body;
                    consumed += allocation.Length;
                }
            }
        }

        private static int EditBodyCapacity(JoinAudioProof proof)
        {
            var pes = proof.Pes;
            var headerLength = 9 + (proof.FirstPts is null ? 0 : pes.Header[7] >> 6 == 3 ? 10 : 5);
            var packetCapacity = 0;
            foreach (var slot in pes.Slots)
                packetCapacity += TsPacketParser.Parse(slot.Packet).AdaptationFlags == 0 ? 184 : 182;
            return Math.Min(MaximumJoinAudioPesBytes, packetCapacity) - headerLength;
        }
    }

    private sealed class JoinAudioPesScanner(int pid, int stride, bool atSourceStart, byte[] pesBuffer)
    {
        private readonly byte[] previousPacket = new byte[TsPacket.Size];
        private int lastCounter = -1;
        private int length;
        private long start = -1;
        private long end;
        private bool canEdit;
        private bool afterGap;
        private List<TsJoinAudioSlot> slots = [];
        private List<JoinAudioPes> run = [];
        private bool startsAtFileStart = atSourceStart;
        public List<JoinAudioTransportRun> Runs { get; } = [];

        public void LostSync()
        {
            BreakRun();
            lastCounter = -1;
        }

        public void Observe(ReadOnlySpan<byte> packet, long position)
        {
            if (((packet[1] & 0x1f) << 8 | packet[2]) != pid)
                return;
            var info = TsPacketParser.Parse(packet);
            if (!info.IsValid || info.TransportError || info.ScramblingControl != 0 || info.Discontinuity && !info.PayloadStart ||
                (!info.HasPayload && (info.PayloadStart || (info.AdaptationControl & 1) != 0)))
            {
                BreakRun();
                lastCounter = -1;
                return;
            }
            if (!info.HasPayload)
            {
                if (start >= 0)
                {
                    end = position + stride;
                    canEdit &= info.ContinuityCounter == lastCounter && info.AdaptationLength == 183 &&
                        info.AdaptationFlags == 0 && !packet[6..].ContainsAnyExcept(byte.MaxValue);
                }
                return;
            }
            if (info.ContinuityCounter == lastCounter)
            {
                if (packet.SequenceEqual(previousPacket))
                {
                    if (start >= 0)
                    {
                        end = position + stride;
                        canEdit = false;
                    }
                    return;
                }
                // 新 PES 的计数可能恰好与前一个包相同，按计数跳变处理。
                if (!info.PayloadStart)
                {
                    BreakRun();
                    return;
                }
            }

            var gap = info.Discontinuity || lastCounter >= 0 && info.ContinuityCounter != ((lastCounter + 1) & 15);
            lastCounter = info.ContinuityCounter;
            packet.CopyTo(previousPacket);
            if (info.PayloadStart)
                FinishPes();
            if (gap && !info.PayloadStart)
            {
                BreakRun();
                return;
            }
            if (info.PayloadStart)
            {
                // 计数在新 PES 的开头跳变时，这个 PES 本身仍然完整；是否丢过数据由读取音频帧时的时间戳判断。
                afterGap = gap && run.Count > 0;
                start = position;
                length = 0;
                canEdit = true;
            }
            if (start < 0)
                return; // 扫描可能从某个 PES 的续包开始。

            var payload = packet[info.PayloadOffset..];
            if (payload.Length > MaximumJoinAudioPesBytes - length)
            {
                BreakRun();
                return;
            }
            payload.CopyTo(pesBuffer.AsSpan(length));
            length += payload.Length;
            end = position + stride;
            slots.Add(new(position, packet.ToArray()));
            // 随机访问和基本流优先级标志（0x60）可留在原包位。若有其他适配字段标志，则不能重排这些包。
            canEdit &= (info.AdaptationFlags & 0x9f) == 0 &&
                (info.AdaptationLength <= 1 || !packet.Slice(6, info.AdaptationLength - 1).ContainsAnyExcept(byte.MaxValue));
        }

        public void Complete(bool atEof)
        {
            if (atEof)
                FinishPes();
            CloseRun(atEof);
        }

        private void FinishPes()
        {
            if (start < 0)
                return;
            var data = pesBuffer.AsSpan(0, length);
            if (!TryHeader(data, out var headerLength, out var pts))
            {
                BreakRun();
                return;
            }
            run.Add(new(start, end, data.ToArray(), headerLength, pts, slots, canEdit, afterGap));
            start = -1;
            slots = [];
        }

        private static bool TryHeader(ReadOnlySpan<byte> data, out int headerLength, out long? pts)
        {
            headerLength = 0;
            pts = null;
            if (data.Length < 9 || !data.StartsWith((ReadOnlySpan<byte>)[0, 0, 1]) ||
                data[3] is <= 0xBC or 0xBE or 0xBF or 0xF0 or 0xF1 or 0xF2 or 0xF8 or 0xFF ||
                (data[6] & 0xf0) != 0x80 || data.Length != 6 + ((data[4] << 8) | data[5]))
                return false;
            headerLength = 9 + data[8];
            if (headerLength >= data.Length)
                return false;
            if ((data[7] >> 6) == 0)
                return true;
            if (!TsTimestampFieldCodec.HasValidPesTimestampHeader(data, out var hasDts))
                return false;
            pts = TsTimestampFieldCodec.ReadPesTimestamp(data.Slice(9, 5));
            // 跨 PES 的帧必须按 DTS 及时到达。若显式 DTS 早于 PTS，不能只按 PTS 排包。
            return !hasDts || pts == TsTimestampFieldCodec.ReadPesTimestamp(data.Slice(14, 5));
        }

        private void BreakRun()
        {
            start = -1;
            slots = [];
            CloseRun(atEof: false);
        }

        private void CloseRun(bool atEof)
        {
            if (run.Count > 0)
                Runs.Add(new(run, startsAtFileStart, atEof));
            run = [];
            startsAtFileStart = false;
        }
    }

    private sealed class JoinAudioClock
    {
        private long ticks;
        private long fraction;
        private long denominator = 1;
        public long Pts90k => checked(ticks + ((Int128)fraction * 2 >= denominator ? 1 : 0));

        public void Anchor(long pts90k)
        {
            ticks = pts90k;
            fraction = 0;
            denominator = 1;
        }

        public void Advance(int samples, int rate)
        {
            // 按采样数 × 90000 ÷ 采样率累加时长，即使跨越 PES 或采样率改变也保留余数，只在比较或输出 PTS 时舍入。
            long gcd = denominator, right = rate;
            while (right != 0)
                (gcd, right) = (right, gcd % right);
            var factor = rate / gcd;
            var sum = (Int128)fraction * factor + (Int128)samples * 90_000 * (denominator / gcd);
            denominator = checked(denominator * factor);
            ticks = checked(ticks + (long)(sum / denominator));
            fraction = (long)(sum % denominator);
        }
    }

    private sealed record JoinAudioPes(long Start, long End, byte[] Data, int HeaderLength, long? RawPts,
        IReadOnlyList<TsJoinAudioSlot> Slots, bool CanEdit, bool AfterGap)
    {
        public ReadOnlySpan<byte> Header => Data.AsSpan(0, HeaderLength);
        public ReadOnlySpan<byte> Body => Data.AsSpan(HeaderLength);
        public bool DataAligned => (Data[6] & 4) != 0;
    }

    private sealed record JoinAudioTransportRun(IReadOnlyList<JoinAudioPes> Packets, bool AtSourceStart, bool AtEof);
    private sealed record JoinAudioRun(JoinAudioEs Es, List<JoinAudioUnit> Units, bool AtSourceStart, bool AtEof);
    private readonly record struct JoinAudioEdge(JoinAudioRun Run, JoinAudioUnit Unit)
    {
        public (long PesStart, int Offset) Position => (Run.Es.Pes[Unit.Head].Start, Unit.Start - Run.Es.Offsets[Unit.Head]);
    }
    private readonly record struct JoinAudioUnit(int Start, int End, int Head, int Tail, long Pts90k, long EndPts90k,
        TsJoinLatmConfig? Configuration, bool AnnouncesConfig);

    private sealed class JoinAudioEs
    {
        public JoinAudioEs(IReadOnlyList<JoinAudioPes> pes)
        {
            Pes = pes;
            Offsets = new int[pes.Count + 1];
            for (var index = 0; index < pes.Count; index++)
                Offsets[index + 1] = Offsets[index] + pes[index].Body.Length;
            Body = new byte[Offsets[^1]];
            for (var index = 0; index < pes.Count; index++)
                pes[index].Body.CopyTo(Body.AsSpan(Offsets[index]));
        }

        public IReadOnlyList<JoinAudioPes> Pes { get; }
        public int[] Offsets { get; }
        public byte[] Body { get; }

        public int PesAt(int offset, int index)
        {
            while (offset >= Offsets[index + 1])
                index++;
            return index;
        }
    }

    private sealed class JoinAudioProof(JoinAudioPes pes)
    {
        public JoinAudioPes Pes { get; } = pes;
        public int VerifiedThrough { get; set; }
        public long? Deadline { get; set; }
        public long? FirstPts { get; set; }
        public bool StartsWithAccessUnit { get; set; }
    }
}
