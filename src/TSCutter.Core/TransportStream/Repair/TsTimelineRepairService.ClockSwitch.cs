using System;
using System.Collections.Generic;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;

namespace TSCutter.Core.TransportStream.Repair;

// 录制中途换到另一台服务器时，PCR 与媒体时间戳一起换成另一套时钟，切换处通常还有丢包。单看一次正向跨越，
// 无法与真实的内容缺失区分；但时钟随后回到“跳变前的时间线加上已录时长”时，中间各段一定是连续录下的，
// 只是时钟不同，可以逐段接到原时间线上。中途可以经过多套时钟。
public sealed partial class TsTimelineRepairService
{
    private const int MaximumSwitchJumps = 256;
    private const long SwitchMaximumTolerance90k = 180_000;
    // 恢复处留下的正向余量超过此值时一并消除，避免在输出中产生新的长间隔。
    private const long SwitchMaximumResidual90k = 36_000;
    // 达到此值的正向跨越才可能是换了时钟，没有回来时单独提示；零碎丢包造成的小跨越相加可能碰巧抵消，不能当作切换。
    private const long LongGapThreshold90k = 900_000;

    /// <summary>一次时钟跳变。<see cref="Kept"/> 表示单独出现时按媒体缺口保留；<see cref="Break"/> 是显式不连续标记，不能跨过。</summary>
    private readonly record struct ClockJump(int Index, long Error90k, bool Kept, bool Break);

    private static List<ClockJump>? CollectClockJumps(List<PcrSample> samples, long interval90k)
    {
        List<ClockJump>? jumps = null;
        for (var index = 1; index < samples.Count; index++)
        {
            if (samples[index].Discontinuity)
            {
                (jumps ??= []).Add(new ClockJump(index, 0, false, true));
                continue;
            }
            var error = samples[index].Pcr90k - samples[index - 1].Pcr90k - interval90k;
            if (Math.Abs(error) >= BoundaryThreshold90k)
                (jumps ??= []).Add(new ClockJump(index, error,
                    error > 0 && GetIntervalError(samples, index, interval90k) == 0, false));
        }
        return jumps;
    }

    /// <summary>
    /// 找出时钟离开原时间线后又回来的区间并生成分段修正，返回各区间首末跳变的采样序号。
    /// 只处理含有“单独看会按缺口保留”的长时间正向跨越的区间，首末两次跳变也须达到同样的长度，其余交给普通配对。
    /// </summary>
    private static List<(int Start, int End)> AddClockSwitches(int pid, List<PcrSample> samples, List<ClockJump> jumps,
        long interval90k, TsCheckResult checkResult, TsTimelineRepairAnalysis analysis)
    {
        var ranges = new List<(int Start, int End)>();
        for (var first = 0; first < jumps.Count;)
        {
            if (Math.Abs(jumps[first].Error90k) < LongGapThreshold90k)
            {
                first++;
                continue;
            }
            var last = -1;
            var hasKept = false;
            long sum = 0;
            var tolerance = Math.Min(Math.Abs(jumps[first].Error90k) / 20, SwitchMaximumTolerance90k);
            for (var index = first; index < jumps.Count && index - first < MaximumSwitchJumps && !jumps[index].Break; index++)
            {
                sum += jumps[index].Error90k;
                hasKept |= jumps[index].Kept && jumps[index].Error90k >= LongGapThreshold90k;
                if (index > first && Math.Abs(jumps[index].Error90k) >= LongGapThreshold90k &&
                    Distance(sum, 0) <= tolerance)
                {
                    last = index;
                    break;
                }
            }
            if (last < 0)
            {
                first++;
                continue;
            }
            // 详情被截断时，查不到记录不代表媒体时间戳没有一起跳变，不能只改 PCR。
            if (hasKept && !(checkResult.OmittedEventCount > 0 && LacksMediaEvidence(pid, samples, jumps, first, last, checkResult)))
            {
                AddClockSwitch(pid, samples, jumps, first, last, sum, interval90k, checkResult, analysis);
                ranges.Add((jumps[first].Index, jumps[last].Index));
            }
            first = last + 1;
        }
        return ranges;
    }

    private static bool LacksMediaEvidence(
        int pid, List<PcrSample> samples, List<ClockJump> jumps, int first, int last, TsCheckResult checkResult)
    {
        for (var index = first; index <= last; index++)
        {
            var packet = samples[jumps[index].Index].PacketIndex;
            if (Math.Abs(jumps[index].Error90k) >= LongGapThreshold90k &&
                !HasMatchingTimestampIssue(checkResult, pid, packet, packet, jumps[index].Error90k))
                return true;
        }
        return false;
    }

    private static void AddClockSwitch(int pid, List<PcrSample> samples, List<ClockJump> jumps, int first, int last,
        long total90k, long interval90k, TsCheckResult checkResult, TsTimelineRepairAnalysis analysis)
    {
        // 媒体时间戳一起跳变的部分与只有 PCR 跳变的部分分别累计，各自生成首尾相接、互不重叠的常量段。
        long media = 0, clock = 0;
        int mediaStart = 0, clockStart = 0;
        var hasMedia = false;
        for (var index = first; index <= last; index++)
        {
            var jump = jumps[index];
            var packet = samples[jump.Index].PacketIndex;
            var affectsTimestamps = HasMatchingTimestampIssue(checkResult, pid, packet, packet, jump.Error90k);
            if (affectsTimestamps || index == last)
            {
                AddPart(mediaStart, jump.Index, media, true);
                media += jump.Error90k;
                mediaStart = jump.Index;
                hasMedia |= affectsTimestamps;
            }
            if (!affectsTimestamps || index == last)
            {
                AddPart(clockStart, jump.Index, clock, false);
                clock += jump.Error90k;
                clockStart = jump.Index;
            }
        }
        // 展开后的时间戳可能比原时间线多绕或少绕整圈；写回 33 位字段后数值不变，不算作一个问题。
        var cycles90k = (long)Math.Round(total90k / (double)TimestampWrap) * TimestampWrap;
        var residual90k = total90k - cycles90k;
        var end = samples.FindIndex(jumps[last].Index + 1, static sample => sample.Discontinuity);
        if (cycles90k != 0)
            analysis.Segments.Add(new TsTimelineCorrectionSegment
            {
                PcrPid = pid,
                StartPacket = samples[jumps[last].Index].PacketIndex,
                EndPacketExclusive = end < 0 ? long.MaxValue : samples[end].PacketIndex,
                StartAnchorPacket = samples[jumps[last].Index - 1].PacketIndex,
                EndAnchorPacket = end < 0 ? long.MaxValue : samples[end].PacketIndex,
                ConstantOffset90k = -cycles90k,
                UseInterpolation = false,
                AffectsStreamTimestamps = true
            });
        if (residual90k < -interval90k / 2 || residual90k > SwitchMaximumResidual90k)
            AddPersistentSegment(pid, samples, jumps[last].Index, end, residual90k, hasMedia, analysis);

        void AddPart(int start, int end, long offset90k, bool affectsTimestamps)
        {
            if (Math.Abs(offset90k) <= interval90k / 2)
                return;
            analysis.Segments.Add(new TsTimelineCorrectionSegment
            {
                PcrPid = pid,
                StartPacket = samples[start].PacketIndex,
                EndPacketExclusive = samples[end].PacketIndex,
                StartAnchorPacket = samples[start - 1].PacketIndex,
                EndAnchorPacket = samples[end].PacketIndex,
                ConstantOffset90k = -offset90k,
                UseInterpolation = false,
                AffectsStreamTimestamps = affectsTimestamps
            });
            analysis.Issues.Add(new TsTimelineRepairIssue
            {
                Kind = TsTimelineIssueKind.TemporaryPcrOffset,
                PcrPid = pid,
                StartPacket = samples[start].PacketIndex,
                EndPacket = samples[end].PacketIndex,
                CorrectionSeconds = -offset90k / 90_000.0,
                AffectsStreamTimestamps = affectsTimestamps
            });
        }
    }
}
