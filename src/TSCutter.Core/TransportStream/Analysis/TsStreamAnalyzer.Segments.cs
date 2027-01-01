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

    private void ObserveSegmentReset(ReadOnlySpan<byte> packet, TsPacketInfo info, PidState state, long fileOffset)
    {
        if (_segmentReset is { } pending &&
            (_packetIndex - pending.StartPacket > SegmentResetPacketLimit ||
             _lastKnownPcr90k - pending.Pcr90k > SegmentResetClockLimit90k ||
             !info.IsValid || info.TransportError || info.Discontinuity || info.ScramblingControl != 0))
            FinishSegmentReset(confirmed: false);

        // 每段只有一组节目表时，表的计数一直是 0，看不出重新开始，所以不要求 PAT 的计数跳变；
        // 边界处的 PAT 重复发送时，沿用已有的候选。
        if (info.Pid == 0 && info.ContinuityCounter == 0 && state.HasContinuity && _detectSegmentResets &&
            (_segmentReset is null || state.LastContinuityCounter != 0))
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
            _segmentReset.RequiredJumps = state.LastContinuityCounter == 0 ? 1 : 2;
            state.SegmentResetPacket = _packetIndex;
            return;
        }

        if (_segmentReset is not { } candidate || !info.HasPayload || state.SegmentResetPacket != -2)
            return;
        // 复用已有的负载包计数，确认这是边界后的首包；中途出现过续包时不能补认后来的 PES 起点。
        if (state.Summary.PayloadPacketCount != state.SegmentResetPayloadCount)
        {
            FinishSegmentReset(confirmed: false);
            return;
        }
        if (info.Pid == candidate.Program.PmtPid)
        {
            if (!state.HasContinuity || info.ContinuityCounter != 0 || !MatchesSegmentTable(packet, state))
                FinishSegmentReset(confirmed: false);
            else
            {
                state.SegmentResetPacket = _packetIndex;
                candidate.RemainingPids--;
            }
            return;
        }
        if (GetPidState(candidate.Program.PmtPid).SegmentResetPacket < candidate.StartPacket || info.ContinuityCounter != 0 ||
            !HasNoKnownPesTruncation(state) || state.StableDecodeIntervals < 3 ||
            !TsTimestampFieldCodec.TryLocatePesTimestamps(packet, out var ptsOffset, out var dtsOffset))
        {
            FinishSegmentReset(confirmed: false);
            return;
        }
        var payload = packet[info.PayloadOffset..];
        if ((payload[6] & 0xC0) != 0x80 || payload[8] < (dtsOffset >= 0 ? 10 : 5) ||
            9 + payload[8] > payload.Length)
        {
            FinishSegmentReset(confirmed: false);
            return;
        }
        var video = TsStreamTypes.IsVideo(state.Summary.StreamType!.Value);
        // 视频必须用 DTS 验证解码顺序，避免 B 帧重排序造成假连续；音频没有 DTS 时使用 PTS。
        if (video && dtsOffset < 0)
        {
            FinishSegmentReset(confirmed: false);
            return;
        }
        var timestampOffset = dtsOffset >= 0 ? dtsOffset : ptsOffset;
        if ((packet[timestampOffset] & 1) == 0 || (packet[timestampOffset + 2] & 1) == 0 ||
            (packet[timestampOffset + 4] & 1) == 0)
        {
            FinishSegmentReset(confirmed: false);
            return;
        }
        var previous = state.LastDecodeTimestamp90k;
        var raw = TsTimestampFieldCodec.ReadPesTimestamp(packet.Slice(timestampOffset, 5));
        var rawPrevious = previous & ((1L << 33) - 1);
        var timestamp = TsTimestampFieldCodec.UnwrapTimestamp(raw, rawPrevious, previous - rawPrevious);
        if (Math.Abs(timestamp - previous - state.DecodeInterval90k) > 90)
        {
            FinishSegmentReset(confirmed: false);
            return;
        }
        if (info.Pid == candidate.Program.PcrPid)
        {
            if (!info.HasPcr)
            {
                FinishSegmentReset(confirmed: false);
                return;
            }
            var pcr = TsTimestampFieldCodec.UnwrapTimestamp(TsTimestampFieldCodec.ReadPcrBase(packet.Slice(6, 5)),
                state.LastRawPcr, state.PcrWrapOffset);
            if (Math.Abs(pcr - candidate.Pcr90k - candidate.PcrInterval90k) > 90)
            {
                FinishSegmentReset(confirmed: false);
                return;
            }
        }
        state.SegmentResetPacket = _packetIndex;
        candidate.RemainingPids--;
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
        confirmed &= candidate.Events.Count >= candidate.RequiredJumps;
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
        /// <summary>
        /// 至少有多少个 PID（含节目表）的计数跳变才能确认。普通录像的计数也会恰好都走到 0，此时只有一个 PID 跳变
        /// 更可能是丢包；PAT 的计数停在 0 说明它已重新开始，只需另有一个 PID 跳变。
        /// </summary>
        public int RequiredJumps { get; set; }
        public List<SegmentContinuityEvent> Events { get; } = [];
    }

    private readonly record struct SegmentContinuityEvent(int Pid, long PacketIndex, long FileOffset,
        int Previous, int Counter, int Expected, bool Conflict, double? TimeSeconds, double? TimelineTimeSeconds);
}
