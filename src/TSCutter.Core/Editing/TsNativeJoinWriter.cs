using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Processing;
using static TSCutter.Core.Editing.TsJoinService;

namespace TSCutter.Core.Editing;

/// <summary>衔接各片段的输出时钟。需要重新交织时，复用同一份片段暂存数据。</summary>
internal sealed class TsNativeJoinWriter(Stream output, Stream? interleavedOutput = null) : IDisposable
{
    private static readonly TsPacketLayout Layout = new(TsPacket.Size, 0);
    private readonly Stream output = output;
    private readonly byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
    private readonly TsSplitPesHeaderReader headerReader = new();
    private readonly TsJoinPcrSeam clock = new();
    private readonly int[] counters = Enumerable.Repeat(-1, 8192).ToArray();
    private readonly Dictionary<int, (long Dts, long? EndPts)> previousAudio = [];
    private TsJoinPacketMux? mux;
    private PreparedSpan? first;
    private (int Pid, byte[] Data)[]? tables;
    private (long Pts, long Dts)? previousVideo;
    private bool previousPatch;

    public RangeStream BeginRange(TsJoinSpan span, CancellationToken token,
        (long? Start, long? End)? copyWithinNativeRange) => new(this, span, token, copyWithinNativeRange);

    public async Task CompleteRangeAsync(RangeStream range, IProgress<double>? progress, CancellationToken token)
    {
        range.VerifyPacketBoundary();
        range.Flush();
        if (range.SourceProgram is null)
            throw range.Error(TsJoinError.MissingProgramTables, "no valid PAT/PMT was written before the media");
        var end = output.Position;
        var program = first!.Program;
        var videoPid = first.Range.VideoPid;
        var tracks = range.SourceProgram.Tracks.Values.ToDictionary(track => track.OutputPid,
            track => new Track(track.OutputPid, track.OutputPid, verifyVideoClock: track.OutputPid == videoPid));
        var audio = tracks.Keys.Where(pid => program.StreamDefinitions.TryGetValue(pid, out var stream) &&
            TsStreamAnalyzer.IsAudioStream(stream)).ToHashSet();
        var lastAudioPes = new Dictionary<int, long>();
        var audioCorrections = new Dictionary<int, long>();
        long? firstPcr = null;
        (long Origin, long Floor, long End)? preroll = null;
        await ScanAsync(rewrite: false).ConfigureAwait(false);
        foreach (var (sourcePid, track) in range.SourceProgram.Tracks)
        {
            var pid = track.OutputPid;
            // 直拷片段不会像智能剪辑那样逐个报告访问单元，因此直接检查末尾完整的 ADTS 音频 PES。
            if (!range.AudioEnds.ContainsKey(sourcePid) && lastAudioPes.TryGetValue(pid, out var start) &&
                program.StreamDefinitions[pid].StreamType == TsStreamTypes.Aac &&
                await TsClipMergeAudioFrames.VerifyJoinAdtsEndAsync(output, pid, Layout, start, end, token).ConfigureAwait(false) is { } audioEnd)
                range.ObserveAudioEnd(sourcePid, audioEnd);
        }
        var video = tracks[videoPid].Timeline;
        if (!video.HasPts || !video.HasDts || tracks.Values.Any(track => track.HasClockReset))
            throw range.Error(TsJoinError.NativeVideoEpoch, "cannot verify the video timestamp epoch");
        if (TsProgramTableTracker.HasPcr(program.PcrPid) && firstPcr is null)
            throw range.Error(TsJoinError.NoPcr, "the range contains no verified PCR");

        var correction = 0L;
        if (previousVideo is { } previous)
        {
            correction = previous.Pts - video.MinimumPts;
            // 两侧编码器的重排深度可能不同。重新交织时，只压缩下一段首帧显示前的解码时间窗口，
            // 不把预解码时长之差累加到后续所有视频帧和音轨的 PTS 上。
            if (interleavedOutput is not null && video.MinimumDts + correction <= previous.Dts &&
                previous.Dts < previous.Pts && video.MinimumPts - video.MinimumDts <= 90_000)
            {
                var duration = Math.Clamp(range.Span.VideoLastFrameDuration90k ?? 1, 1, 90_000);
                preroll = (video.MinimumDts - duration, previous.Dts - correction, video.MinimumPts);
            }
            else
                correction = TsClipMerger.LaterCorrection(correction, previous.Dts + 1 - video.MinimumDts);
            foreach (var pid in audio)
            {
                var timeline = tracks[pid].Timeline;
                if (!timeline.HasDts || !previousAudio.TryGetValue(pid, out var last))
                    continue;
                var shift = TsClipMerger.LaterCorrection(correction, last.Dts + 1 - timeline.MinimumDts);
                if (last.EndPts is { } audioEnd)
                    shift = TsClipMerger.LaterCorrection(shift, audioEnd - timeline.MinimumPts);
                if (interleavedOutput is null)
                    correction = shift;
                else
                {
                    // 只移动发生重叠的音轨，不延长视频或其他音轨。完整覆盖的 AU 已由 KeepAudio 排除。
                    if (range.FirstAudioDurations.TryGetValue(pid, out var duration) && shift - correction > duration)
                        throw range.Error(TsJoinError.AudioInterleave, "audio overlap exceeds one access unit", pid);
                    audioCorrections[pid] = shift;
                }
            }
        }
        var patch = range.Span.EncodedVideo is not null || range.Span.EncodedAudio is not null;
        if (firstPcr is { } pcr)
            clock.Begin(pcr, correction, range.Span.SourcePath, interleavedOutput is not null && (patch || previousPatch));
        previousPatch = patch;
        if (interleavedOutput is not null)
            mux ??= new TsJoinPacketMux(interleavedOutput, first, tables!, token);
        mux?.BeginRange(range.Span.SourcePath);
        await ScanAsync(rewrite: true, correction).ConfigureAwait(false);
        clock.Complete();
        previousVideo = (video.EndOfVideoPts(range.Span.VideoLastFrameDuration90k) + correction,
            DecodeTime(video.MaximumDts) + correction);
        foreach (var track in range.SourceProgram.Tracks)
        {
            var pid = track.Value.OutputPid;
            if (!audio.Contains(pid) || !tracks[pid].Timeline.HasDts)
                continue;
            var timing = tracks[pid].Timeline;
            var audioShift = audioCorrections.GetValueOrDefault(pid, correction);
            long? verifiedEnd = range.AudioEnds.TryGetValue(track.Key, out var rawEnd)
                ? AtEpoch(rawEnd, timing.EndPts) + audioShift : null;
            previousAudio[pid] = (timing.MaximumDts + audioShift, verifiedEnd);
        }
        output.Position = mux is null ? end : 0;
        progress?.Report(100);

        long DecodeTime(long dts)
        {
            if (preroll is not { } window || dts >= window.End)
                return dts;
            return window.Floor + (dts - window.Origin) * (window.End - window.Floor) / (window.End - window.Origin);
        }

        async Task ScanAsync(bool rewrite, long correction = 0)
        {
            var offsets = rewrite ? tracks.Values.ToDictionary(track => track.OutputPid, track =>
            {
                var last = counters[track.OutputPid];
                if (last < 0)
                    return 0;
                if (track.FirstPayloadCounter >= 0)
                    return (last + 1 - track.FirstPayloadCounter) & 15;
                return track.FirstAdaptationCounter < 0 ? 0 : (last - track.FirstAdaptationCounter) & 15;
            }) : null;
            var splitRewriter = new TsSplitPesTimestampRewriter();
            var sourceCounters = Enumerable.Repeat(-1, 8192).ToArray();
            for (var position = range.Start; position < end;)
            {
                token.ThrowIfCancellationRequested();
                var count = (int)Math.Min(BufferSize, end - position);
                output.Position = position;
                await output.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                for (var offset = 0; offset < count; offset += TsPacket.Size)
                {
                    var packet = buffer.AsSpan(offset, TsPacket.Size);
                    var info = TsPacketParser.Parse(packet);
                    if (!tracks.TryGetValue(info.Pid, out var track))
                        continue; // 已按输出节目生成的 PAT 和 PMT 无需再次改写。
                    var trusted = info.IsValid && !info.TransportError;
                    if (info.Discontinuity || info.TransportError)
                        sourceCounters[info.Pid] = -1;
                    var repeatsCounter = trusted && info.HasPayload && sourceCounters[info.Pid] == info.ContinuityCounter;
                    if (trusted && info.HasPayload)
                        sourceCounters[info.Pid] = info.ContinuityCounter;
                    long? splitDts = null;
                    TsSplitPesHeader header = default;
                    var startsPes = trusted && info.HasPayload && info.PayloadStart;
                    if (trusted && info.ScramblingControl == 0)
                    {
                        var continuation = rewrite && splitRewriter.RewriteContinuation(packet);
                        if (continuation)
                            startsPes = false;
                        if (startsPes)
                        {
                            var split = TsSplitPesHeaderReader.NeedsRead(packet);
                            if (split)
                            {
                                header = await ReadSplitHeaderAsync(headerReader, output, buffer, position, count,
                                    offset, end, token).ConfigureAwait(false);
                                packet = buffer.AsSpan(offset, TsPacket.Size);
                            }
                            else
                                header = TsSplitPesHeader.Create(info.Pid, packet[info.PayloadOffset..]);
                            if (rewrite && header.HasValidTimestampFields)
                            {
                                var shift = audioCorrections.GetValueOrDefault(info.Pid, correction);
                                if (split)
                                {
                                    splitDts = Timestamp(header, decode: true) + shift;
                                    if (shift != 0)
                                        splitRewriter.Start(packet, header, shift);
                                }
                                if (!split && shift != 0)
                                    TsTimestampFieldCodec.RewritePesTimestamps(packet, shift, info.PayloadOffset + 9,
                                        header.Length == 19 ? info.PayloadOffset + 14 : -1);
                                if (!split && preroll is { } window && info.Pid == videoPid && header.Length == 19)
                                {
                                    var dts = AtEpoch(Timestamp(header, decode: true), window.End);
                                    if (dts < window.End)
                                        TsTimestampFieldCodec.WritePesTimestamp(packet[(info.PayloadOffset + 14)..],
                                            DecodeTime(dts) + correction, preserveFirstMarkerBit: true);
                                }
                            }
                        }
                    }
                    if (!rewrite)
                    {
                        track.ObserveContinuity(info);
                        // 无论重复包的内容是否一致，都照常复制，但不计入接缝处时间戳的最大值和最小值。
                        if (!repeatsCounter && startsPes && audio.Contains(info.Pid))
                            lastAudioPes[info.Pid] = position + offset;
                        if (!repeatsCounter && header.HasValidTimestampFields)
                            ObserveHeader(track, header);
                        if (info.Pid == program.PcrPid && firstPcr is null && TsJoinPcrSeam.TryRead(packet, info, out var head))
                            firstPcr = head;
                        continue;
                    }

                    var atSeamClock = info.Pid == program.PcrPid && TsJoinPcrSeam.TryRead(packet, info, out var sample) &&
                        clock.Write(packet, sample, info.Discontinuity);
                    if (mux is null && trusted && !repeatsCounter && info.HasPayload && (info.Pid == videoPid || audio.Contains(info.Pid)))
                        clock.ObservePayload(info.Pid, startsPes, header.HasValidTimestampFields ? Timestamp(header, decode: true) : null,
                            atSeamClock, info.Pid == videoPid && header.HasValidTimestampFields && range.IsEncoded(Timestamp(header, decode: false)));
                    var counter = (info.ContinuityCounter + offsets![info.Pid]) & 15;
                    packet[3] = (byte)((packet[3] & 0xF0) | counter);
                    if (trusted && (info.HasPayload || counters[info.Pid] < 0))
                        counters[info.Pid] = counter;
                    mux?.Push(packet, splitDts: splitDts);
                }
                if (rewrite && mux is null)
                {
                    output.Position = position;
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                }
                position += count;
                if (!rewrite || position < end)
                    progress?.Report((rewrite ? 50 : 0) + 50.0 * (position - range.Start) / (end - range.Start));
            }
            splitRewriter.CompleteSegment();
        }
    }

    private static void ObserveHeader(Track track, TsSplitPesHeader header)
    {
        Span<byte> data = stackalloc byte[19];
        header.CopyTo(data);
        track.ObserveHeader(data[..header.Length], hasDts: header.Length == 19, includeImplicitDts: true);
    }

    private static long Timestamp(TsSplitPesHeader header, bool decode)
    {
        Span<byte> data = stackalloc byte[19];
        header.CopyTo(data);
        return TsTimestampFieldCodec.ReadPesTimestamp(data.Slice(decode && header.Length == 19 ? 14 : 9, 5));
    }

    private static long AtEpoch(long value, long reference)
    {
        const long mask = (1L << 33) - 1;
        return TsTimestampFieldCodec.UnwrapTimestamp(value & mask, reference & mask, reference & ~mask);
    }

    public void Complete() => mux?.Complete();

    public void Dispose()
    {
        mux?.Dispose();
        headerReader.Dispose();
        ArrayPool<byte>.Shared.Return(buffer);
    }

    // 接收已有原生写出器的分块字节流；只路由选中的包。PTS、PCR 和 CC 待整段实际选包完毕后改写。
    internal sealed class RangeStream(TsNativeJoinWriter owner, TsJoinSpan span, CancellationToken token,
        (long? Start, long? End)? copyWithinNativeRange) : Stream
    {
        private readonly TsProgramTableTracker tracker = new(new TsCheckResult { FilePath = span.SourcePath, FileSize = 0 }, seedStreams: false);
        private readonly byte[] packet = new byte[TsPacket.Size];
        private readonly byte[] block = new byte[TsPacket.Size * 512];
        private int packetLength;
        private int blockLength;
        private bool wroteMedia;
        public long Start { get; } = owner.output.Position;
        public TsJoinSpan Span => span;
        public PreparedSpan? SourceProgram { get; private set; }
        public Dictionary<int, long> AudioEnds { get; } = [];

        public bool IsEncoded(long rawPts)
        {
            if (copyWithinNativeRange is not { } copy)
                return false;
            if (copy.Start is not { } start)
                return true;
            var pts = AtEpoch(rawPts, start);
            return pts < start || copy.End is { } end && pts >= end;
        }

        public Dictionary<int, long> FirstAudioDurations { get; } = [];

        public bool KeepAudio(int pid, long pts, long duration, long startPts)
        {
            if (!AudioEnds.ContainsKey(pid) && owner.mux is not null && owner.previousVideo is { } video &&
                span.MatchTracksByOrder && owner.first is { } first)
            {
                for (var slot = 0; slot < span.TrackPids.Count; slot++)
                {
                    if (span.TrackPids[slot] != pid || slot >= first.SelectedPids.Count)
                        continue;
                    var outputPid = first.SelectedPids[slot];
                    if (owner.previousAudio.TryGetValue(outputPid, out var last) && last.EndPts is { } end &&
                        AtEpoch(end, video.Pts) - video.Pts >= pts - startPts + duration)
                        return false;
                    FirstAudioDurations[outputPid] = duration;
                    break;
                }
            }
            ObserveAudioEnd(pid, pts + duration);
            return true;
        }

        public void ObserveAudioEnd(int pid, long end)
        {
            if (AudioEnds.TryGetValue(pid, out var previous))
                end = Math.Max(previous, AtEpoch(end, previous));
            AudioEnds[pid] = end;
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> input)
        {
            token.ThrowIfCancellationRequested();
            while (!input.IsEmpty)
            {
                var count = Math.Min(input.Length, TsPacket.Size - packetLength);
                input[..count].CopyTo(packet.AsSpan(packetLength));
                input = input[count..];
                packetLength += count;
                if (packetLength != TsPacket.Size)
                    continue;
                RoutePacket();
                packetLength = 0;
            }
        }

        private void RoutePacket()
        {
            if (packet[0] != TsPacket.SyncByte)
                throw Error(TsJoinError.NativePackets, "the native writer did not supply complete, aligned TS packets");
            var pid = ((packet[1] & 31) << 8) | packet[2];
            if (tracker.IsTablePid(pid))
            {
                if ((packet[3] & 0xC0) == 0 && tracker.Observe(packet))
                {
                    if (SourceProgram is { } bound)
                        CheckCurrentProgram(bound, tracker);
                    else if (tracker.Programs.TryGetValue(span.ProgramId, out var program) && program.StreamDefinitions.Count > 0)
                    {
                        SourceProgram = new PreparedSpan(span, 0, default, tracker.TransportStreamId, program);
                        BindTracks(SourceProgram, owner.first, tracker);
                        owner.first ??= SourceProgram;
                        owner.tables ??= BuildTables(owner.first);
                        WriteTables();
                    }
                }
                if (pid == 0 && wroteMedia && (packet[1] & 0xC0) == 0x40)
                    WriteTables();
                return;
            }
            if (SourceProgram is not { } sourceProgram)
            {
                if (span.TrackPids.Contains(pid))
                    throw Error(TsJoinError.MissingProgramTables, "no current PAT/PMT establishes the selected tracks");
                return;
            }
            if (!sourceProgram.Tracks.TryGetValue(pid, out var track))
                return;
            var info = TsPacketParser.Parse(packet);
            if (info.IsValid && !info.TransportError && info.HasPayload &&
                (info.ScramblingControl != 0 || !span.TrackPids.Contains(pid)))
                throw Error(TsJoinError.ScrambledOrUnselectedPcr,
                    "the selected program has scrambled payload or an unselected PCR stream", pid);
            SetPid(packet, track.OutputPid);
            packet.CopyTo(block, blockLength);
            blockLength += TsPacket.Size;
            if (blockLength == block.Length)
                Drain();
            wroteMedia = true;
        }

        private void WriteTables()
        {
            Drain();
            owner.output.Write(TsProgramTablePacketizer.Create(owner.tables!, Layout, 0, owner.counters));
            wroteMedia = false;
        }

        private void Drain()
        {
            if (blockLength == 0)
                return;
            owner.output.Write(block.AsSpan(0, blockLength));
            blockLength = 0;
        }

        public override void Flush() => Drain();
        public void VerifyPacketBoundary()
        {
            if (packetLength != 0)
                throw Error(TsJoinError.IncompletePacket, "the native writer ended with an incomplete TS packet");
        }
        public InvalidDataException Error(TsJoinError code, string reason, int? pid = null) =>
            TsJoinFailure.Create(code, span.SourcePath, $"Cannot safely join TS range: {reason}. ({span.SourcePath})", pid);

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(data.Span);
            return ValueTask.CompletedTask;
        }
    }
}
