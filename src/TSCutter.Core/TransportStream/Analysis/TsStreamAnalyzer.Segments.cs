using System;
using System.Collections.Generic;
using System.Linq;
using TSCutter.Core.TransportStream.Packets;

namespace TSCutter.Core.TransportStream.Analysis;

public sealed partial class TsStreamAnalyzer
{
    // 仅保留一个候选边界及少量事件，不缓存包；包数与媒体时间任一超限就按原规则结算。
    private const int SegmentResetPacketLimit = 8_192;
    private const long SegmentResetClockLimit90k = 22_500;
    private SegmentResetCandidate? _segmentReset;

    private bool _detectSegmentResets;
    // 边界附近有轨道的时间或长度对不上时，到此包为止不再凭其他轨道确认。
    private long _segmentResetBlockedUntil;

    private void ObserveSegmentReset(ReadOnlySpan<byte> packet, TsPacketInfo info, PidState state, long fileOffset)
    {
        FinishExpiredSegmentReset();
        if (_segmentReset is not null &&
            (!info.IsValid || info.TransportError || info.Discontinuity || info.ScramblingControl != 0))
            FinishSegmentReset(confirmed: false);

        // 每段只有一组节目表时，表的计数一直是 0，看不出重新开始，所以不要求 PAT 的计数跳变；
        // 边界处的 PAT 重复发送，或已在核对各轨道的跳变时，沿用已有的候选。
        if (info.Pid == 0 && info.ContinuityCounter == 0 && state.HasContinuity && _detectSegmentResets &&
            (_segmentReset is null || _segmentReset.CountersRestart && state.LastContinuityCounter != 0))
        {
            FinishSegmentReset(confirmed: false);
            // 当前仅识别单节目、完整单节 PAT/PMT、视频携带 PCR 且各音视频轨道已建立稳定时钟的情况。
            if (!info.IsValid || info.TransportError || info.Discontinuity || info.ScramblingControl != 0 ||
                state.LastPsiSection.Length != 16 || !MatchesSegmentTable(packet, state) || _result.Programs.Count != 1)
                return;
            var program = _result.Programs.Values.First();
            if (program.Streams.Count is < 2 or > 16 ||
                !program.Streams.TryGetValue(program.PcrPid, out var pcrType) || !TsStreamTypes.IsVideo(pcrType))
                return;
            var hasAudio = false;
            foreach (var (pid, type) in program.Streams)
            {
                var media = GetPidState(pid);
                var audio = TsStreamTypes.IsAudio(type, media.Summary.SupplementaryStreamType);
                if ((!audio && !TsStreamTypes.IsVideo(type)) || !media.HasContinuity ||
                    media.StableDecodeIntervals < 3 || !HasNoKnownPesTruncation(media))
                    return;
                hasAudio |= audio;
            }
            var pcrState = GetPidState(program.PcrPid);
            if (!hasAudio || pcrState.LastPcr90k == long.MinValue ||
                !pcrState.PcrCadence.TryGetInterval(out var pcrInterval))
                return;
            _segmentReset = new SegmentResetCandidate(program, _packetIndex, fileOffset,
                GetPacketEventTime(state), GetTimelineDisplayTime(), pcrState.LastPcr90k, pcrInterval);
            foreach (var pid in _segmentReset.MediaPids)
            {
                var media = GetPidState(pid);
                media.SegmentResetPacket = -2;
                media.SegmentResetPayloadCount = media.Summary.PayloadPacketCount;
            }
            var pmt = GetPidState(program.PmtPid);
            pmt.SegmentResetPacket = -2;
            pmt.SegmentResetPayloadCount = pmt.Summary.PayloadPacketCount;
            _segmentReset.CountersRestart = true;
            _segmentReset.RequiredJumps = state.LastContinuityCounter == 0 ? 1 : 2;
            state.SegmentResetPacket = _packetIndex;
            return;
        }

        // 复用已有的负载包计数，确认这是边界后的首包；中途出现过续包时不能补认后来的 PES 起点。
        // 计数不是都从 0 开始时，已暂存的跳变改由前一个 PES 的长度确认。
        if (_segmentReset is { CountersRestart: true } restart && info.HasPayload && state.SegmentResetPacket == -2 &&
            (info.ContinuityCounter != 0 || state.Summary.PayloadPacketCount != state.SegmentResetPayloadCount ||
             info.Pid != restart.Program.PmtPid &&
             GetPidState(restart.Program.PmtPid).SegmentResetPacket < restart.StartPacket))
        {
            if (restart.Events.Count == 0)
                FinishSegmentReset(confirmed: false);
            else
                restart.CountersRestart = false;
        }
        if (_segmentReset is null && IsMediaCounterJump(info, state))
            BeginRenumberedSegment(state, fileOffset);

        if (_segmentReset is not { } candidate || !info.HasPayload || state.SegmentResetPacket != -2)
            return;
        if (info.Pid == candidate.Program.PmtPid)
        {
            if (!state.HasContinuity || !MatchesSegmentTable(packet, state))
                RejectSegmentReset();
            else
            {
                state.SegmentResetPacket = _packetIndex;
                candidate.RemainingPids--;
            }
            return;
        }
        // 不再凭计数从 0 开始确认时，没有跳变的轨道不需要核对；它可能稍后才到边界，继续等待。
        if (!candidate.CountersRestart && info.ContinuityCounter == ((state.LastContinuityCounter + 1) & 15))
            return;
        if (!HasNoKnownPesTruncation(state) || state.StableDecodeIntervals < 3 ||
            !TsTimestampFieldCodec.TryLocatePesTimestamps(packet, out var ptsOffset, out var dtsOffset))
        {
            RejectSegmentReset();
            return;
        }
        var payload = packet[info.PayloadOffset..];
        if ((payload[6] & 0xC0) != 0x80 || payload[8] < (dtsOffset >= 0 ? 10 : 5) ||
            9 + payload[8] > payload.Length)
        {
            RejectSegmentReset();
            return;
        }
        // PES 省略 DTS 表示它与 PTS 相同。该写 DTS 却省略的视频间隔不稳定，不会走到这里。
        var timestampOffset = dtsOffset >= 0 ? dtsOffset : ptsOffset;
        if ((packet[timestampOffset] & 1) == 0 || (packet[timestampOffset + 2] & 1) == 0 ||
            (packet[timestampOffset + 4] & 1) == 0)
        {
            RejectSegmentReset();
            return;
        }
        var previous = state.LastDecodeTimestamp90k;
        var raw = TsTimestampFieldCodec.ReadPesTimestamp(packet.Slice(timestampOffset, 5));
        var rawPrevious = previous & ((1L << 33) - 1);
        var timestamp = TsTimestampFieldCodec.UnwrapTimestamp(raw, rawPrevious, previous - rawPrevious);
        if (Math.Abs(timestamp - previous - state.DecodeInterval90k) > 90)
        {
            RejectSegmentReset();
            return;
        }
        // 合并时 PCR 可能移到单独的包中，此时不要求首包带 PCR；PCR 自身的跳变另行报告。
        if (candidate.CountersRestart && info.Pid == candidate.Program.PcrPid)
        {
            if (!info.HasPcr)
            {
                RejectSegmentReset();
                return;
            }
            var pcr = TsTimestampFieldCodec.UnwrapTimestamp(TsTimestampFieldCodec.ReadPcrBase(packet.Slice(6, 5)),
                state.LastRawPcr, state.PcrWrapOffset);
            if (Math.Abs(pcr - candidate.Pcr90k - candidate.PcrInterval90k) > 90)
            {
                RejectSegmentReset();
                return;
            }
        }
        state.SegmentResetPacket = _packetIndex;
        candidate.RemainingPids--;
    }

    private bool IsMediaCounterJump(TsPacketInfo info, PidState state) =>
        _detectSegmentResets && _packetIndex >= _segmentResetBlockedUntil && info is
            { IsValid: true, HasPayload: true, TransportError: false, Discontinuity: false, ScramblingControl: 0 } &&
        state.HasContinuity && state.Summary.StreamType.HasValue &&
        info.ContinuityCounter != ((state.LastContinuityCounter + 1) & 15);

    /// <summary>
    /// 合并后的录像会重新编排节目表，音视频也不从 0 开始计数。从首个跳变处开始核对各轨道的下一个 PES，不依赖节目表。
    /// </summary>
    private void BeginRenumberedSegment(PidState state, long fileOffset)
    {
        if (_result.Programs.Count != 1 || _lastKnownPcr90k == long.MinValue)
            return;
        var program = _result.Programs.Values.First();
        if (program.Streams.Count is < 2 or > 16 || !program.Streams.ContainsKey(state.Summary.Pid))
            return;
        foreach (var (pid, type) in program.Streams)
            if (!TsStreamTypes.IsVideo(type) &&
                !TsStreamTypes.IsAudio(type, GetPidState(pid).Summary.SupplementaryStreamType))
                return;
        _segmentReset = new SegmentResetCandidate(program, _packetIndex, fileOffset,
            GetPacketEventTime(state), GetTimelineDisplayTime(), _lastKnownPcr90k, 0);
        _segmentReset.RemainingPids--;
        foreach (var pid in _segmentReset.MediaPids)
            GetPidState(pid).SegmentResetPacket = -2;
    }

    // 已证明没有丢包的跳变不需要等齐其他轨道；仅凭计数从 0 开始时必须等齐。
    private void FinishExpiredSegmentReset(bool ended = false)
    {
        if (_segmentReset is { } candidate &&
            (ended || _packetIndex - candidate.StartPacket > SegmentResetPacketLimit ||
             _lastKnownPcr90k - candidate.Pcr90k > SegmentResetClockLimit90k))
            FinishSegmentReset(!candidate.CountersRestart && candidate.HasProvenJump);
    }

    private void RejectSegmentReset()
    {
        _segmentResetBlockedUntil = _packetIndex + SegmentResetPacketLimit;
        FinishSegmentReset(confirmed: false);
    }

    // 视频 PES 长度为 0 时只能用解码时钟佐证，结论仍为“疑似”，不视为检测通过。
    private static bool HasNoKnownPesTruncation(PidState state) => state.PesActive &&
        (state.PesExpectedLength == 0 || state.PesExpectedLength > 0 && state.PesActualLength == state.PesExpectedLength);

    private static bool MatchesSegmentTable(ReadOnlySpan<byte> packet, PidState state)
    {
        if (state.LastPsiSection.Length == 0 || !IsValidRepeatedTable(packet))
            return false;
        var payloadOffset = (packet[3] & 0x20) == 0 ? 4 : 5 + packet[4];
        var sectionOffset = payloadOffset + 1 + packet[payloadOffset];
        var length = 3 + ((packet[sectionOffset + 1] & 15) << 8) + packet[sectionOffset + 2];
        var section = packet.Slice(sectionOffset, length);
        return (section[5] & 1) != 0 && section[6] == 0 && section[7] == 0 &&
               section.SequenceEqual(state.LastPsiSection);
    }

    private bool TryDeferSegmentContinuity(int pid, PidState state, int counter, long fileOffset)
    {
        if (_segmentReset is not { } candidate || state.SegmentResetPacket != _packetIndex)
            return false;
        var previous = state.LastContinuityCounter;
        var expected = (previous + 1) & 15;
        var conflict = counter == previous;
        candidate.Events.Add(new SegmentContinuityEvent(pid, _packetIndex, fileOffset, previous, counter,
            expected, conflict, GetPacketEventTime(state), GetTimelineDisplayTime()));
        // 时间已核对过。前一个 PES 也按声明长度收齐时，两个 PES 之间没有地方丢包；没有时间戳的 PES 丢失后
        // 看不出来，所以出现过这种 PES 的轨道不能作证。
        candidate.HasProvenJump |= state is { PesActive: true, PesExpectedLength: > 0, HasUntimedPes: false } &&
                                   state.PesActualLength == state.PesExpectedLength;
        return true;
    }

    private void FinishSegmentReset(bool confirmed)
    {
        if (_segmentReset is not { } candidate)
            return;
        _segmentReset = null;
        foreach (var pid in candidate.MediaPids)
            GetPidState(pid).SegmentResetPacket = -1;
        GetPidState(candidate.Program.PmtPid).SegmentResetPacket = -1;
        confirmed &= candidate.HasProvenJump ||
                     candidate.CountersRestart && candidate.Events.Count >= candidate.RequiredJumps;
        if (confirmed)
        {
            // 一处拼接只显示一条警告，消息保留各 PID 的原 CC、实际/预期值与原始包索引。
            var details = string.Join("; ", candidate.Events.Select(e =>
                $"0x{e.Pid:X4}: {e.Previous}→{e.Counter}/{e.Expected} @#{e.PacketIndex}"));
            AddEvent(TsCheckSeverity.Warning, TsCheckEventType.SegmentContinuityReset, -1,
                candidate.StartPacket, candidate.FileOffset, TsCheckMessageCode.SegmentContinuityReset,
                [candidate.Program.ProgramNumber, candidate.Events.Count, details], candidate.TimeSeconds, true,
                candidate.TimelineTimeSeconds);
            return;
        }
        foreach (var item in candidate.Events)
        {
            AddEvent(TsCheckSeverity.Error,
                item.Conflict ? TsCheckEventType.ConflictingDuplicate : TsCheckEventType.ContinuityGap,
                item.Pid, item.PacketIndex, item.FileOffset,
                item.Conflict ? TsCheckMessageCode.ConflictingDuplicate : TsCheckMessageCode.ContinuityGap,
                item.Conflict ? [item.Counter] : [item.Expected, item.Counter, (item.Counter - item.Expected + 16) & 15],
                item.TimeSeconds, true, item.TimelineTimeSeconds);
        }
    }

    private sealed class SegmentResetCandidate(TsCheckProgramSummary program, long startPacket, long fileOffset,
        double? timeSeconds, double? timelineTimeSeconds, long pcr90k, long pcrInterval90k)
    {
        public TsCheckProgramSummary Program { get; } = program;
        public int[] MediaPids { get; } = program.Streams.Keys.ToArray();
        public long StartPacket { get; } = startPacket;
        public long FileOffset { get; } = fileOffset;
        public double? TimeSeconds { get; } = timeSeconds;
        public double? TimelineTimeSeconds { get; } = timelineTimeSeconds;
        public long Pcr90k { get; } = pcr90k;
        public long PcrInterval90k { get; } = pcrInterval90k;
        public int RemainingPids = program.Streams.Count + 1;
        /// <summary>节目表与已核对的轨道都从 0 开始计数。</summary>
        public bool CountersRestart { get; set; }
        /// <summary>至少有一个轨道能证明跳变处没有丢包，其他轨道的跳变由它佐证。</summary>
        public bool HasProvenJump { get; set; }
        /// <summary>
        /// 仅凭计数从 0 开始时，至少有多少个 PID（含节目表）跳变才能确认。普通录像的计数也会恰好都走到 0，此时只有一个 PID 跳变
        /// 更可能是丢包；PAT 的计数停在 0 说明它已重新开始，只需另有一个 PID 跳变。
        /// </summary>
        public int RequiredJumps { get; set; }
        public List<SegmentContinuityEvent> Events { get; } = [];
    }

    private readonly record struct SegmentContinuityEvent(int Pid, long PacketIndex, long FileOffset,
        int Previous, int Counter, int Expected, bool Conflict, double? TimeSeconds, double? TimelineTimeSeconds);
}
