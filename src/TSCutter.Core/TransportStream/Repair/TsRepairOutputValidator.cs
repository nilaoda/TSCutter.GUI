using System;
using System.Collections.Generic;
using System.Linq;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Psi;
using TSCutter.Core.TransportStream.Processing;

namespace TSCutter.Core.TransportStream.Repair;

/// <summary>
/// 在修复结果写盘时同步检查实际输出 PID，不保存事件、时间轴或媒体负载。
/// </summary>
internal sealed class TsRepairOutputValidator(IReadOnlySet<int> selectedPids)
{
    private const int PacketSize = TsStreamAnalyzer.PacketSize;
    private readonly Dictionary<int, PidState> _states = [];
    private readonly Dictionary<int, TimestampState> _timestampStates = [];

    public long ContinuityErrors { get; private set; }
    public long TransportErrors { get; private set; }
    public long PesSizeErrors { get; private set; }
    public long TotalErrors => ContinuityErrors + TransportErrors + PesSizeErrors;
    /// <summary>参考源与补入内容相接处解码时间倒退的次数，说明同一段内容写了两遍；不计入 <see cref="TotalErrors"/>。</summary>
    public long RepeatedJoinCount => _timestampStates.Values
        .Sum(state => state.DecodeTimeJoins + (state.IsPresentationTimeUnordered ? 0 : state.PresentationTimeJoins));

    public void ProcessPackets(ReadOnlySpan<byte> packets)
    {
        if (packets.Length % PacketSize != 0)
            throw new TsRepairException(TsRepairErrorCode.InvalidRepairData);

        for (var offset = 0; offset < packets.Length; offset += PacketSize)
            ProcessPacket(packets.Slice(offset, PacketSize));
    }

    /// <summary>
    /// 按写出顺序记录各轨道的解码时间。只比较来源切换处，录像自身的时间戳异常不在这里统计。
    /// 有些带 B 帧的视频不写 DTS，只有 PTS 时顺序本就有前有后，这样的轨道不作判断。
    /// </summary>
    public void ObserveTimestamp(ReadOnlySpan<byte> packet, bool fromReference)
    {
        var pid = ((packet[1] & 0x1F) << 8) | packet[2];
        // 带传输错误标记的包内容不可信，其中的时间戳也不参与判断。
        if ((packet[1] & 0x80) != 0 || !selectedPids.Contains(pid) ||
            !TsTimestampFieldCodec.TryLocatePesTimestamps(packet, out var ptsOffset, out var dtsOffset))
        {
            return;
        }
        var timestampOffset = dtsOffset >= 0 ? dtsOffset : ptsOffset;
        if (timestampOffset < 0)
            return;
        var timestamp90k = TsTimestampFieldCodec.ReadPesTimestamp(packet.Slice(timestampOffset, 5));
        if (!_timestampStates.TryGetValue(pid, out var state))
            _timestampStates[pid] = state = new TimestampState();
        else if (TsTimelineRepairService.Difference(timestamp90k, state.Last90k) < 0)
        {
            if (dtsOffset < 0 && state.FromReference == fromReference)
                state.IsPresentationTimeUnordered = true;
            else if (state.FromReference != fromReference && dtsOffset < 0)
                state.PresentationTimeJoins++;
            else if (state.FromReference != fromReference)
                state.DecodeTimeJoins++;
        }
        state.Last90k = timestamp90k;
        state.FromReference = fromReference;
    }

    private void ProcessPacket(ReadOnlySpan<byte> packet)
    {
        if (packet[0] != 0x47)
            throw new TsRepairException(TsRepairErrorCode.InvalidRepairData);

        var pid = ((packet[1] & 0x1F) << 8) | packet[2];
        if (!selectedPids.Contains(pid))
            return;

        if (!_states.TryGetValue(pid, out var state))
        {
            state = new PidState();
            _states[pid] = state;
        }

        var transportError = (packet[1] & 0x80) != 0;
        var payloadStart = (packet[1] & 0x40) != 0;
        var adaptationControl = (packet[3] >> 4) & 0x03;
        var continuityCounter = packet[3] & 0x0F;
        var hasAdaptation = (adaptationControl & 0x02) != 0;
        var hasPayload = (adaptationControl & 0x01) != 0;

        if (adaptationControl == 0)
        {
            state.DiscardPes();
            return;
        }

        var payloadOffset = 4;
        var discontinuity = false;
        if (hasAdaptation)
        {
            var adaptationLength = packet[4];
            if (adaptationLength > 183)
            {
                state.DiscardPes();
                return;
            }
            payloadOffset += adaptationLength + 1;
            if (adaptationLength > 0)
                discontinuity = (packet[5] & 0x80) != 0;
        }

        if (transportError)
        {
            TransportErrors++;
            state.DiscardPes();
            // 与参考源分析保持同一计数口径：带 payload 的 TEI 包已经代表一次损坏，
            // 后续首个有效 payload 的 CC 跳变不能再重复计为另一处丢包。若 TEI 已被
            // 候选替换，干净补包仍会按正常连续性路径接受检查。
            if (hasPayload && payloadOffset < PacketSize)
                state.HasPendingTransportError = true;
            return;
        }

        if (discontinuity)
        {
            state.HasContinuity = false;
            state.DiscardPes();
        }

        if (!hasPayload || payloadOffset >= PacketSize)
            return;

        if (state.HasPendingTransportError)
        {
            state.HasPendingTransportError = false;
            state.HasContinuity = false;
        }
        if (!ProcessContinuity(packet[payloadOffset..], state, continuityCounter))
            return;

        ProcessPesSize(packet[payloadOffset..], payloadStart, state);
    }

    private static bool IsDuplicate(ReadOnlySpan<byte> payload, PidState state, int counter) =>
        counter == state.LastContinuityCounter &&
        payload.SequenceEqual(state.LastPayload.AsSpan(0, state.LastPayloadLength));

    private bool ProcessContinuity(ReadOnlySpan<byte> payload, PidState state, int counter)
    {
        if (state.HasContinuity)
        {
            var expected = (state.LastContinuityCounter + 1) & 0x0F;
            // 与参考源分析保持同一计数口径：负载相同才是重复包；CC 相同而负载不同时按丢包计数。
            if (IsDuplicate(payload, state, counter))
                return false;
            if (counter != expected)
            {
                ContinuityErrors++;
                state.DiscardPes();
            }
        }

        state.HasContinuity = true;
        state.LastContinuityCounter = counter;
        payload.CopyTo(state.LastPayload);
        state.LastPayloadLength = payload.Length;
        return true;
    }

    private void ProcessPesSize(ReadOnlySpan<byte> payload, bool payloadStart, PidState state)
    {
        if (payloadStart)
        {
            FinishPes(state);
            state.PesActive = true;
            state.PesExpectedLength = -1;
            state.PesActualLength = 0;
            state.PesPrefix = 0;
            state.PesPrefixLength = 0;
        }
        else if (!state.PesActive)
        {
            return;
        }

        state.PesActualLength += payload.Length;
        if (state.PesExpectedLength >= 0)
            return;

        // PES 起始的 6 字节可能跨 TS 包，使用定长整数拼接，不为每个 PES 分配缓冲区。
        var needed = 6 - state.PesPrefixLength;
        var copyLength = Math.Min(needed, payload.Length);
        for (var index = 0; index < copyLength; index++)
            state.PesPrefix = (state.PesPrefix << 8) | payload[index];
        state.PesPrefixLength += copyLength;
        if (state.PesPrefixLength < 6)
            return;

        if ((state.PesPrefix >> 24) != 0x000001)
        {
            state.DiscardPes();
            return;
        }

        var declaredLength = (int)(state.PesPrefix & 0xFFFF);
        state.PesExpectedLength = declaredLength == 0 ? 0 : declaredLength + 6;
    }

    private void FinishPes(PidState state)
    {
        if (!state.PesActive)
            return;

        var expectedLength = state.PesExpectedLength;
        var actualLength = state.PesActualLength;
        state.DiscardPes();
        // 文件尾的最后一个未闭合 PES 与快速检查一样不结算，只有遇到下一 PUSI 才能确认边界。
        if (expectedLength > 0 && actualLength != expectedLength)
            PesSizeErrors++;
    }

    private sealed class TimestampState
    {
        public long Last90k;
        public bool FromReference;
        public long DecodeTimeJoins;
        public long PresentationTimeJoins;
        public bool IsPresentationTimeUnordered;
    }

    private sealed class PidState
    {
        public bool HasContinuity;
        public bool HasPendingTransportError;
        public int LastContinuityCounter;
        public byte[] LastPayload { get; } = new byte[PacketSize - 4];
        public int LastPayloadLength;
        public bool PesActive;
        public int PesExpectedLength = -1;
        public long PesActualLength;
        public ulong PesPrefix;
        public int PesPrefixLength;

        public void DiscardPes()
        {
            PesActive = false;
            PesExpectedLength = -1;
            PesActualLength = 0;
            PesPrefix = 0;
            PesPrefixLength = 0;
        }
    }
}
