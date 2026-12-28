using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Processing;
using static TSCutter.Core.Editing.TsJoinService;

namespace TSCutter.Core.Editing;

internal delegate void TsJoinVideoPacketObserver(int spanIndex, long sourcePosition, long correction90k, ReadOnlySpan<byte> packet);

/// <summary>按已验证的区间顺序输出一个节目。宿主提供并持有输出流；写出不要求该流可定位。</summary>
internal sealed class TsPreparedJoin(IMediaFileAccess mediaFileAccess, IReadOnlyList<PreparedSpan> spans,
    IReadOnlyList<(int Pid, byte[] Data)> tables, TsJoinAudioPlan? audioPlan = null, bool reinterleave = false)
{
    private static readonly TsPacketLayout Layout = new(TsPacket.Size, 0);
    private static readonly byte[] NullPacket = CreateNullPacket();

    private readonly record struct PlacementConflict(int IncomingSpan);

    internal static int? TailPlacementConflict(InvalidDataException error) =>
        error.Data[typeof(PlacementConflict)] is PlacementConflict placement ? placement.IncomingSpan : null;

    internal bool Reinterleave => reinterleave;
    internal string? AudioPlanIdentity => audioPlan?.Identity;

    // 0 是输出节目；其余序号对应各源节目（从 1 开始）。
    internal byte[] CreateProbeTables(int programIndex) => TsProgramTablePacketizer.Create(
        programIndex == 0 ? tables : BuildTables(spans[programIndex - 1]), Layout, 0, new int[8192]);

    internal long? SingleRangeAudioEnd(int pid)
    {
        if (spans.Count != 1 || !spans[0].Tracks.TryGetValue(pid, out var track))
            return null;
        if (audioPlan is not null)
            foreach (var copy in audioPlan.Carriers[0].Audio)
                if (copy.Pid == pid)
                    return copy.EndPts90k;
        return track.Timeline.VerifiedAudioEndPts;
    }

    /// <summary>写出并刷新完整 TS，输出流保持打开。进度以源区间处理的字节百分比（0–100）表示。</summary>
    public async Task WriteAsync(Stream output, IProgress<double>? progress, CancellationToken token,
        TsJoinVideoPacketObserver? observeVideo = null)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        using var headerReader = new TsSplitPesHeaderReader();
        var splitRewriter = new TsSplitPesTimestampRewriter();
        var pcrTimeline = new TsClipMergePcrTimeline(requireValidPcrExtension: true);
        (long Pts, long Dts)? previousVideoEnd = null;
        var previousAudioEnds = new Dictionary<int, long>();
        var lastCounters = new int[8192];
        var hasPayloadCounter = new bool[8192];
        var offsets = new int[8192];
        Array.Fill(lastCounters, -1);
        var outputVideoPid = spans[0].Range.VideoPid;
        var totalBytes = audioPlan is null ? spans.Sum(span => (double)(span.Range.EndPosition - span.Range.StartPosition))
            : audioPlan.Carriers.Select((carrier, index) =>
                (double)((audioPlan.HandoffTo(index + 1)?.TailReadEnd ?? carrier.End) - carrier.Start)).Sum();
        using var mux = reinterleave ? new TsJoinPacketMux(output, spans[0], tables, token) : null;
        var audioClock = audioPlan is null || reinterleave ? null : new AudioClock();
        var audioOwners = new Dictionary<int, int>();
        long processedBytes = 0;
        try
        {
            for (var index = 0; index < spans.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var span = spans[index];
                var range = span.Range;
                mux?.BeginRange(range.SourcePath);
                var carrier = audioPlan?.Carriers[index];
                var incoming = audioPlan?.HandoffTo(index);
                var outgoing = audioPlan?.HandoffTo(index + 1);
                var readStart = carrier?.Start ?? range.StartPosition;
                var readEnd = outgoing?.TailReadEnd ?? carrier?.End ?? range.EndPosition;
                await using var source = OpenSource(mediaFileAccess, range.SourcePath);
                span.CheckSource(source);
                if (outgoing is not null)
                    await CheckMovedSourcePacketsAsync(source, outgoing, buffer.AsMemory(0, TsPacket.Size), token).ConfigureAwait(false);
                var video = span.Tracks[range.VideoPid].Timeline;
                long correction;
                TsProgramTableTracker? programTables = null;
                var observedAc3 = span.DvbAc3Hints is { Count: > 0 } ? new Dictionary<int, DvbAc3Hints>() : null;
                var programEstablished = false;
                if (carrier is null)
                {
                    pcrTimeline.BeginHead();
                    if (span.FirstClockPacket is { } firstClockPacket)
                        pcrTimeline.ObserveHead(firstClockPacket);
                    if (span.FirstClockEvent is { } firstClockEvent && !ReferenceEquals(firstClockEvent, span.FirstClockPacket))
                        pcrTimeline.ObserveHead(firstClockEvent);
                    correction = pcrTimeline.ConstrainCorrection(GetCorrection(span, video, previousVideoEnd, previousAudioEnds));
                }
                else
                {
                    correction = carrier.Correction;
                    audioClock?.BeginCarrier(index);
                    if (observedAc3 is not null || incoming is not null || outgoing is not null ||
                        readStart < range.StartPosition || readEnd > range.EndPosition)
                    {
                        programTables = new(new TsCheckResult { FilePath = range.SourcePath, FileSize = source.Length }, seedStreams: false);
                        if (readStart > span.Layout.PacketOffset)
                            await programTables.LocateAsync(source, span.Layout, readStart, range.ProgramId, token).ConfigureAwait(false);
                        programEstablished = HasActiveProgram(programTables, range.ProgramId);
                        if (programEstablished)
                            CheckCurrentProgram(span, programTables, observedAc3, replay: true);
                    }
                }
                foreach (var track in span.Tracks.Values)
                {
                    if (carrier is not null && track.AudioFormat is not null)
                        continue;
                    var lastCounter = lastCounters[track.OutputPid];
                    // 按首个带载荷的包计算接缝处的 CC 偏移量。片头只有适配字段的包也使用此偏移量，但不递增 CC。
                    offsets[track.OutputPid] = 0;
                    if (lastCounter < 0)
                        continue;
                    if (track.FirstPayloadCounter >= 0)
                        offsets[track.OutputPid] = (lastCounter + 1 - track.FirstPayloadCounter) & 15;
                    else if (track.FirstAdaptationCounter >= 0)
                        offsets[track.OutputPid] = (lastCounter - track.FirstAdaptationCounter) & 15;
                }

                if (incoming is null)
                    await WriteTablesAsync().ConfigureAwait(false);
                else
                {
                    // 优先用接缝处预留的包位补发完整的 PSI，剩余位置填空包，不占用源媒体的包位。
                    var remaining = incoming.PaddingPackets;
                    var tableSlots = TsProgramTablePacketizer.PacketCount(tables);
                    if (tableSlots <= remaining)
                    {
                        await WriteTablesAsync().ConfigureAwait(false);
                        remaining -= tableSlots;
                    }
                    while (remaining > 0)
                    {
                        var count = Math.Min(remaining, BufferSize / TsPacket.Size);
                        for (var slot = 0; slot < count; slot++)
                            NullPacket.AsSpan().CopyTo(buffer.AsSpan(slot * TsPacket.Size, TsPacket.Size));
                        await output.WriteAsync(buffer.AsMemory(0, count * TsPacket.Size), token).ConfigureAwait(false);
                        remaining -= count;
                    }
                }
                if (carrier is null)
                {
                    uint unusedArrival = 0;
                    var switchPackets = pcrTimeline.CreateSwitchPrefix(Layout, outputVideoPid, lastCounters, ref unusedArrival, 0);
                    if (switchPackets.Length > 0)
                        await output.WriteAsync(switchPackets, token).ConfigureAwait(false);
                }

                source.Position = readStart;
                var headerEnd = Math.Max(readEnd, carrier?.OverlapEnd ?? readEnd);
                var wroteMediaSinceTables = false;
                var movedPackets = 0;
                for (var position = readStart; position < readEnd;)
                {
                    token.ThrowIfCancellationRequested();
                    var count = (int)Math.Min(BufferSize, readEnd - position);
                    count -= count % TsPacket.Size;
                    if (count == 0)
                        throw new TsClipMergeException(TsClipMergeErrorCode.InvalidRange);
                    await source.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    var keptBytes = 0;
                    for (var offset = 0; offset < count; offset += TsPacket.Size)
                    {
                        var packet = buffer.AsSpan(offset, TsPacket.Size);
                        var sourcePosition = position + offset;
                        if (packet[0] != TsPacket.SyncByte && sourcePosition != readStart)
                        {
                            await TsPacketRecovery.ResumeAsync(source, sourcePosition, readEnd, token).ConfigureAwait(false);
                            mux?.MarkSyncLoss();
                            break;
                        }
                        var pid = ReadPid(packet, sourcePosition);
                        var paced = incoming is not null && sourcePosition < incoming.HeadPacedEnd ||
                            outgoing is not null && sourcePosition >= outgoing.TailPacedStart;
                        if (incoming is not null && incoming.Moves.TryGetValue(sourcePosition, out var move))
                        {
                            if (!paced || !packet.SequenceEqual(move.TargetSlot))
                                throw new TsClipMergeException(TsClipMergeErrorCode.SourceChanged, sourcePosition);
                            if (programTables is not null && !programEstablished)
                                throw TsJoinAudioPlan.Error(span, "The audio placement has no verified program tables.", move.Pid);
                            var donor = audioPlan!.Carriers[index - 1];
                            var audioTrack = donor.Span.Tracks[move.Pid];
                            move.Packet.AsSpan().CopyTo(packet);
                            var movedInfo = TsPacketParser.Parse(packet);
                            BeginAudioOwner(donor.Span, audioTrack.OutputPid, index - 1, movedInfo);
                            audioClock!.ObservePayload(donor.Span, packet, movedInfo, audioTrack.OutputPid, true,
                                CorrectDts(move.Deadline90k, donor.Correction));
                            WritePacketAddress(packet, movedInfo, audioTrack.OutputPid, reuseLastCounter: false);
                            packet.CopyTo(buffer.AsSpan(keptBytes, TsPacket.Size));
                            keptBytes += TsPacket.Size;
                            movedPackets++;
                            wroteMediaSinceTables = true;
                            continue;
                        }

                        if (programTables is not null && programTables.IsTablePid(pid) && (packet[3] & 0xC0) == 0 &&
                            programTables.Observe(packet))
                        {
                            var active = HasActiveProgram(programTables, range.ProgramId);
                            if (programEstablished || active)
                                CheckCurrentProgram(span, programTables, observedAc3, replay: true);
                            programEstablished = active;
                        }
                        var table = pid == 0 ? 0 : pid == span.Program.PmtPid ? 1 : -1;
                        if (paced && table >= 0)
                        {
                            // 在需要维持发包节奏的区间内，只能复用原 PSI 包位发送固定表，不能额外插包改变两次 PCR 之间的字节数。
                            if (tables[table].Data.Length <= 183 && (packet[1] & 0xC0) == 0x40 &&
                                (packet[3] & 0xC0) == 0 && TsPacketParser.Parse(packet) is { IsValid: true, HasPayload: true })
                            {
                                var sectionPacket = TsProgramTablePacketizer.Create([tables[table]], Layout, 0, lastCounters);
                                sectionPacket.AsSpan().CopyTo(buffer.AsSpan(keptBytes, TsPacket.Size));
                                keptBytes += TsPacket.Size;
                            }
                            else
                                KeepPacedSlot(buffer, ref keptBytes, paced);
                            continue;
                        }

                        // 按源 PAT 的发送节奏补发固定表，便于在长片段中途起播或定位。源流的 PSI 不直接复制到输出。
                        if (pid == 0 && wroteMediaSinceTables && (packet[1] & 0xC0) == 0x40)
                        {
                            if (keptBytes != 0)
                                await output.WriteAsync(buffer.AsMemory(0, keptBytes), token).ConfigureAwait(false);
                            keptBytes = 0;
                            await WriteTablesAsync().ConfigureAwait(false);
                            wroteMediaSinceTables = false;
                            continue;
                        }
                        if (!span.Tracks.TryGetValue(pid, out var track))
                        {
                            KeepPacedSlot(buffer, ref keptBytes, paced);
                            continue;
                        }

                        var info = TsPacketParser.Parse(packet);
                        var outputPid = track.OutputPid;
                        var isWindowAudio = carrier is not null && track.AudioFormat is not null;
                        var clockOnlyOutsideVideo = false;
                        var boundary = track.PesBoundary;
                        if (carrier is not null && isWindowAudio)
                        {
                            if (carrier.AudioAt(pid, sourcePosition) is not { } copy)
                            {
                                KeepPacedSlot(buffer, ref keptBytes, paced);
                                continue;
                            }
                            if (info.IsValid && !info.TransportError && info.HasPayload && info.ScramblingControl != 0)
                                throw TsJoinFailure.Create(TsJoinError.ScrambledOrUnselectedPcr, range.SourcePath,
                                    $"The selected program contains scrambled payload. ({range.SourcePath})", pid);
                            if (carrier.Replacements.TryGetValue(sourcePosition, out var replacement))
                            {
                                if (!packet.SequenceEqual(replacement.Original))
                                    throw new TsClipMergeException(TsClipMergeErrorCode.SourceChanged, sourcePosition);
                                replacement.Replacement.AsSpan().CopyTo(packet);
                                info = TsPacketParser.Parse(packet);
                            }
                            BeginAudioOwner(span, outputPid, copy.Owner, info);
                            boundary = null;
                        }
                        else if (carrier is not null && (sourcePosition < range.StartPosition || sourcePosition >= range.EndPosition))
                        {
                            // 在音频窗口之外额外读取的包中，仅保留不带载荷的 PCR 包，避免引入片段外的画面或其他轨道数据。
                            if (pid != span.Program.PcrPid || info.HasPayload || !TsJoinPcrSeam.TryRead(packet, info, out _))
                            {
                                KeepPacedSlot(buffer, ref keptBytes, paced);
                                continue;
                            }
                            clockOnlyOutsideVideo = true;
                        }

                        var trimmed = boundary is not null && !boundary.KeepsPayloadAt(sourcePosition);
                        if (info.HasPayload && trimmed)
                        {
                            KeepPacedSlot(buffer, ref keptBytes, paced);
                            continue;
                        }
                        if (programTables is not null && !programEstablished)
                            throw TsJoinAudioPlan.Error(span, "The extended packet window has no verified program tables.", pid);

                        if (audioClock is not null)
                        {
                            if (pid == span.Program.PcrPid && TsJoinPcrSeam.TryRead(packet, info, out var pcr))
                                audioClock.ObserveClock(span, pid, pcr + correction % (1L << 33) * 300,
                                    sourcePosition >= range.EndPosition);
                            if (isWindowAudio || pid == range.VideoPid)
                            {
                                long? dts = null;
                                if (info.IsValid && !info.TransportError && info.PayloadStart && info.HasPayload && info.ScramblingControl == 0)
                                {
                                    // 跨 PES 的帧沿用其起始 PES 的解码截止时间，不能改用承载帧尾的 PES 的新 PTS。
                                    if (isWindowAudio && carrier!.Deadlines.TryGetValue(sourcePosition, out var audioDts))
                                        dts = audioDts;
                                    else if (TsSplitPesHeaderReader.NeedsRead(packet))
                                    {
                                        var header = await ReadSplitHeaderAsync(headerReader, source, buffer, position, count,
                                            offset, headerEnd, token).ConfigureAwait(false);
                                        packet = buffer.AsSpan(offset, TsPacket.Size);
                                        dts = DecodeTimestamp(header);
                                    }
                                    else
                                        dts = DecodeTimestamp(packet[info.PayloadOffset..]);
                                }
                                audioClock.ObservePayload(span, packet, info, outputPid, isWindowAudio, CorrectDts(dts, correction));
                            }
                        }
                        long? splitDts = null;
                        if ((correction != 0 || mux is not null) && info.IsValid && !info.TransportError)
                        {
                            // 跨包的 PES 头和重复包都要按原始 PID、CC 和包内容匹配，必须在改写传输层字段前处理。
                            if (info.ScramblingControl == 0 && !splitRewriter.RewriteContinuation(packet))
                            {
                                if (TsSplitPesHeaderReader.NeedsRead(packet))
                                {
                                    var header = await ReadSplitHeaderAsync(headerReader, source, buffer, position, count,
                                        offset, headerEnd, token).ConfigureAwait(false);
                                    packet = buffer.AsSpan(offset, TsPacket.Size);
                                    if (header.HasValidTimestampFields)
                                    {
                                        splitDts = DecodeTimestamp(header) + correction;
                                        if (correction != 0)
                                            splitRewriter.Start(packet, header, correction);
                                    }
                                }
                                else if (correction != 0 && info.PayloadStart && info.HasPayload &&
                                    TsTimestampFieldCodec.HasValidPesTimestampHeader(packet[info.PayloadOffset..], out var hasDts))
                                    TsTimestampFieldCodec.RewritePesTimestamps(packet, correction, info.PayloadOffset + 9,
                                        hasDts ? info.PayloadOffset + 14 : -1);
                            }
                            if (correction != 0 && TsJoinPcrSeam.TryRead(packet, info, out _))
                                TsTimestampFieldCodec.RewritePcr(packet, correction);
                        }

                        WritePacketAddress(packet, info, outputPid, clockOnlyOutsideVideo || trimmed, track.FirstPayloadCounter);
                        if (carrier is null && pid == span.Program.PcrPid)
                        {
                            pcrTimeline.MarkOutputStart(packet);
                            if (info.HasPcr || info.Discontinuity)
                                pcrTimeline.ObserveOutput(packet);
                        }
                        if (mux is not null)
                        {
                            long? deadline = isWindowAudio && info.PayloadStart && carrier!.Deadlines.TryGetValue(sourcePosition, out var limit)
                                ? limit + correction : null;
                            mux.Push(packet, deadline, splitDts);
                        }
                        // 预检使用最终将写出的 TS 包，包括实际的 PES 分包方式和改写后的时间戳，而非解复用后的 AVPacket 列表。
                        if (observeVideo is not null && !clockOnlyOutsideVideo && pid == range.VideoPid)
                            observeVideo(index, sourcePosition, correction, packet);
                        if (mux is not null)
                            continue;
                        if (keptBytes != offset)
                            packet.CopyTo(buffer.AsSpan(keptBytes, TsPacket.Size));
                        keptBytes += TsPacket.Size;
                        wroteMediaSinceTables = true;
                    }
                    if (keptBytes != 0)
                        await output.WriteAsync(buffer.AsMemory(0, keptBytes), token).ConfigureAwait(false);
                    processedBytes += source.Position - position;
                    position = source.Position;
                    if (processedBytes < totalBytes)
                        progress?.Report(processedBytes * 100.0 / totalBytes);
                }
                if (incoming is not null && movedPackets != incoming.Moves.Count)
                    throw TsJoinAudioPlan.Error(span, "The output did not use every planned audio packet slot.", range.VideoPid);
                if (carrier is null || carrier.OverlapEnd <= range.EndPosition)
                    splitRewriter.CompleteSegment();
                span.CheckSource(source);
                if (carrier is not null)
                    continue;
                var duration = range.VideoLastFrameDuration90k;
                var endPts = video.EndOfVideoPts(duration);
                var endDts = video.HasDts ? video.EndOfVideoDts(duration) : endPts;
                previousVideoEnd = (endPts + correction, endDts + correction);
                foreach (var track in span.Tracks.Values)
                {
                    if (track.Timeline.VerifiedAudioEndPts is { } audioEnd)
                        previousAudioEnds[track.OutputPid] = audioEnd + correction;
                    else if (track.Timeline.HasPts)
                        previousAudioEnds.Remove(track.OutputPid);
                }
            }
            token.ThrowIfCancellationRequested();
            audioClock?.Complete(spans[^1]);
            mux?.Complete();
            await output.FlushAsync(token).ConfigureAwait(false);
            progress?.Report(100);
        }
        catch (EndOfStreamException)
        {
            throw new TsClipMergeException(TsClipMergeErrorCode.SourceChanged);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        ValueTask WriteTablesAsync() => mux is not null ? ValueTask.CompletedTask :
            output.WriteAsync(TsProgramTablePacketizer.Create(tables, Layout, 0, lastCounters), token);

        void BeginAudioOwner(PreparedSpan span, int outputPid, int owner, TsPacketInfo info)
        {
            if (audioOwners.TryGetValue(outputPid, out var current) && current == owner)
                return;
            if (!info.IsValid || info.TransportError || !info.PayloadStart || !info.HasPayload)
                throw TsJoinAudioPlan.Error(span, "The retained audio window does not begin at a trusted PES.", info.Pid);
            offsets[outputPid] = lastCounters[outputPid] < 0 ? 0 :
                (lastCounters[outputPid] + 1 - info.ContinuityCounter) & 15;
            audioOwners[outputPid] = owner;
            audioClock?.BeginAudio(outputPid);
        }

        void WritePacketAddress(Span<byte> packet, TsPacketInfo info, int outputPid, bool reuseLastCounter,
            int firstPayloadCounter = -1)
        {
            SetPid(packet, outputPid);
            var counter = (info.ContinuityCounter + offsets[outputPid]) & 15;
            // 移除载荷的包不再递增 CC。若片头没有前一个包，就从首个保留的载荷包反推前面仅含适配字段的包的 CC。
            if (reuseLastCounter && info.IsValid && !info.TransportError && !info.HasPayload)
            {
                if (lastCounters[outputPid] >= 0)
                    counter = lastCounters[outputPid];
                else if (firstPayloadCounter >= 0)
                    counter = (firstPayloadCounter + offsets[outputPid] - 1) & 15;
            }
            packet[3] = (byte)((packet[3] & 0xF0) | counter);
            if (info.IsValid && !info.TransportError && (info.HasPayload || !hasPayloadCounter[outputPid]))
            {
                lastCounters[outputPid] = counter;
                hasPayloadCounter[outputPid] |= info.HasPayload;
            }
        }
    }

    private static bool HasActiveProgram(TsProgramTableTracker tables, int programId) =>
        tables.Programs.TryGetValue(programId, out var program) && program.StreamDefinitions.Count != 0;

    private static async Task CheckMovedSourcePacketsAsync(Stream source, TsJoinAudioHandoff outgoing,
        Memory<byte> scratch, CancellationToken token)
    {
        foreach (var move in outgoing.Moves.Values.OrderBy(move => move.SourcePosition))
        {
            source.Position = move.SourcePosition;
            await source.ReadExactlyAsync(scratch, token).ConfigureAwait(false);
            if (!scratch.Span.SequenceEqual(move.OriginalPacket))
                throw new TsClipMergeException(TsClipMergeErrorCode.SourceChanged, move.SourcePosition);
        }
    }

    private static byte[] CreateNullPacket()
    {
        var packet = new byte[TsPacket.Size];
        packet.AsSpan().Fill(byte.MaxValue);
        packet[0] = TsPacket.SyncByte;
        packet[1] = 0x1F;
        packet[3] = 0x10;
        return packet;
    }

    private static void KeepPacedSlot(byte[] buffer, ref int keptBytes, bool paced)
    {
        if (!paced)
            return;
        NullPacket.AsSpan().CopyTo(buffer.AsSpan(keptBytes, TsPacket.Size));
        keptBytes += TsPacket.Size;
    }

    private static long? CorrectDts(long? dts, long correction) =>
        dts is { } value ? ((value + correction) & ((1L << 33) - 1)) * 300 : null;

    private static long GetCorrection(PreparedSpan span, TsClipMergeTimeline video,
        (long Pts, long Dts)? previousVideoEnd, Dictionary<int, long> previousAudioEnds)
    {
        if (previousVideoEnd is not { } previous)
            return 0;
        var correction = previous.Pts - video.MinimumPts;
        correction = TsClipMerger.LaterCorrection(correction, previous.Dts - (video.HasDts ? video.MinimumDts : video.MinimumPts));
        // 字幕等稀疏轨的 PTS 间距不是帧时长。只有可核实的音频帧尾能推迟视频接缝。
        foreach (var track in span.Tracks.Values)
            if (track.Timeline.HasPts && previousAudioEnds.TryGetValue(track.OutputPid, out var audioEnd))
                correction = TsClipMerger.LaterCorrection(correction, audioEnd - track.Timeline.MinimumPts);
        return correction;
    }

    private static long? DecodeTimestamp(ReadOnlySpan<byte> pes) =>
        TsTimestampFieldCodec.HasValidPesTimestampHeader(pes, out var hasDts)
            ? TsTimestampFieldCodec.ReadPesTimestamp(pes[(hasDts ? 14 : 9)..]) : null;

    private static long? DecodeTimestamp(TsSplitPesHeader header)
    {
        if (!header.HasValidTimestampFields)
            return null;
        Span<byte> bytes = stackalloc byte[19];
        header.CopyTo(bytes);
        return TsTimestampFieldCodec.ReadPesTimestamp(bytes[(header.Length == 19 ? 14 : 9)..]);
    }

    // 保持原物理交织；可信的下一 PCR 给已保留载荷的到达时间一个上界，不用平均码率估计。
    private sealed class AudioClock
    {
        private readonly Dictionary<int, AudioEvidence> audio = [];
        private long? lastClock;
        private int carrierIndex;
        private int lastClockCarrier;
        private bool lastClockWasTail;
        private (PreparedSpan Span, int Pid, long Dts)? pending;
        private bool videoStarted;
        private bool videoHeadComplete;
        private long? videoDts;

        public void BeginCarrier(int index)
        {
            carrierIndex = index;
            videoStarted = false;
            videoHeadComplete = false;
            videoDts = null;
        }

        public void BeginAudio(int outputPid) => audio[outputPid] = new AudioEvidence();

        public void ObserveClock(PreparedSpan span, int pid, long clock, bool inAudioTail)
        {
            if (lastClock is { } previous)
            {
                var delta = TsJoinPcrSeam.Difference(clock, previous);
                if (delta == 0)
                    return; // 重复 PCR 不是下一次采样。
                if (delta < 0 || delta > TsJoinPcrSeam.MaximumInterval)
                    throw ClockError(span, "The selected interleave would make the program clock discontinuous.", pid);
            }
            if (pending is { } deadline && TsJoinPcrSeam.Difference(deadline.Dts, clock) < 0)
                throw ClockError(deadline.Span, "A retained PES cannot be shown to arrive by its DTS.", deadline.Pid);
            pending = null;
            lastClock = clock;
            lastClockCarrier = carrierIndex;
            lastClockWasTail = inAudioTail;
        }

        public void ObservePayload(PreparedSpan span, ReadOnlySpan<byte> packet, TsPacketInfo info, int outputPid,
            bool hasAudioWindow, long? dts)
        {
            if (!info.HasPayload)
                return;
            var trusted = info.IsValid && !info.TransportError && info.ScramblingControl == 0;
            if (hasAudioWindow)
            {
                var evidence = audio[outputPid];
                if (!trusted)
                {
                    if (info.PayloadStart)
                        evidence.Dts = null;
                    return;
                }
                if (evidence.LastCounter == info.ContinuityCounter && packet.SequenceEqual(evidence.Previous))
                    return; // 原样写出重复包，但不用它验证时钟。
                packet.CopyTo(evidence.Previous);
                evidence.LastCounter = info.ContinuityCounter;
                if (info.PayloadStart)
                    evidence.Dts = dts;
                dts = evidence.Dts;
            }
            else
            {
                if (!trusted || videoHeadComplete)
                    return;
                if (info.PayloadStart)
                {
                    if (videoStarted)
                    {
                        videoHeadComplete = true;
                        return;
                    }
                    videoStarted = true;
                    videoDts = dts ?? throw TsJoinAudioPlan.Error(span, "The first video PES has no verified decoding timestamp.", info.Pid);
                }
                dts = videoDts;
            }
            if (dts is not { } limit)
                return;
            if (lastClock is { } clock && TsJoinPcrSeam.Difference(limit, clock) <= 0)
                throw ClockError(span, "A retained PES follows a PCR past its DTS.", info.Pid);
            if (pending is not { } first || TsJoinPcrSeam.Difference(limit, first.Dts) < 0)
                pending = (span, info.Pid, limit);
        }

        private InvalidDataException ClockError(PreparedSpan span, string reason, int pid)
        {
            var error = TsJoinAudioPlan.Error(span, reason, pid);
            // 只有上一段额外读取的末尾 PCR 与本段开头冲突时，才尝试移动上一段的尾音频。
            if (lastClockWasTail && lastClockCarrier + 1 == carrierIndex)
                error.Data[typeof(PlacementConflict)] = new PlacementConflict(carrierIndex);
            return error;
        }

        public void Complete(PreparedSpan span)
        {
            if (lastClock is null)
                throw TsJoinAudioPlan.Error(span, "The interleave has no verified output PCR.", span.Program.PcrPid);
            if (pending is { } deadline)
                throw TsJoinAudioPlan.Error(deadline.Span, "There is no following verified PCR for the retained PES.", deadline.Pid);
        }

        private sealed class AudioEvidence
        {
            public byte[] Previous { get; } = new byte[TsPacket.Size];
            public int LastCounter { get; set; } = -1;
            public long? Dts { get; set; }
        }
    }
}
