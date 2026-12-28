using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using TSCutter.GUI.Models.TransportStream.Analysis;
using TSCutter.GUI.Models.TransportStream.Repair;
using TSCutter.GUI.Services.TransportStream.Analysis;
using TSCutter.GUI.Services.TransportStream.Repair;
using TSCutter.GUI.Utils.TransportStream.Packets;

namespace TSCutter.GUI.Tests.TransportStream.Repair;

public sealed class TsTimelineRepairServiceTests
{
    [Theory]
    [InlineData(1_800)]
    [InlineData(3_600)]
    public void StableClockWithVariablePacketSpacingDoesNotCreateRepairPlan(long interval90k)
    {
        long packet = 0;
        var samples = new List<TsTimelineRepairService.PcrSample>();
        for (var index = 0; index < 500; index++)
        {
            packet += index % 3 == 0 ? 5_862 : index % 3 == 1 ? 1 : 253;
            // 40ms 的流同时模拟时基换算带来的一个 tick 抖动。
            var pcr = index * interval90k + (interval90k == 3_600 ? index % 2 : 0);
            samples.Add(new(packet, pcr, false, pcr + 7_200));
        }

        Assert.Empty(BuildAnalysis(samples).Issues);
    }

    [Theory]
    [InlineData(450_000L)]
    [InlineData(22_500L)]
    public void ForwardMediaGapIsNotCompressedIntoContinuousClock(long gap90k)
    {
        var samples = Enumerable.Range(0, 200).Select(index =>
        {
            var pcr = index * 9_000L + (index >= 50 ? gap90k : 0);
            return new TsTimelineRepairService.PcrSample(index * 10, pcr, false, pcr + 7_200);
        }).ToList();

        Assert.Empty(BuildAnalysis(samples).Issues);
    }

    /// <summary>
    /// PCR 与同包 DTS 一起倒退一段时间后又一起回到原时间线：恢复处的同步正向跨越闭合前面的倒退，修正只覆盖倒退期间，
    /// 恢复之后不再修正。
    /// </summary>
    [Fact]
    public void SynchronizedBackwardStepEndsWhereTheClockRecovers()
    {
        var samples = Enumerable.Range(0, 200).Select(index =>
        {
            var pcr = index * 9_000L - (index is >= 50 and < 100 ? 450_000 : 0);
            return new TsTimelineRepairService.PcrSample(index * 10, pcr, false, pcr + 7_200);
        }).ToList();

        var analysis = BuildAnalysis(samples, SynchronizedStepCheck(samples));
        var issue = Assert.Single(analysis.Issues);
        Assert.Equal(TsTimelineIssueKind.TemporaryPcrOffset, issue.Kind);
        Assert.True(issue.AffectsStreamTimestamps);
        Assert.Equal(500, issue.StartPacket);
        Assert.Equal(1_000, issue.EndPacket);
        Assert.Equal(5, issue.CorrectionSeconds, 3);
        AssertCorrectedCadence(samples, analysis);
    }

    /// <summary>同步倒退持续超过普通配对的 120 秒上限：PCR 与 DTS 一起回到原时间线的恢复点仍闭合倒退，恢复之后不再修正。</summary>
    [Fact]
    public void SynchronizedRecoveryEndsTheCorrectionAfterMoreThanTwoMinutes()
    {
        var samples = Enumerable.Range(0, 1_600).Select(index =>
        {
            var pcr = index * 9_000L - (index is >= 50 and < 1_400 ? 450_000 : 0);
            return new TsTimelineRepairService.PcrSample(index * 10, pcr, false, pcr + 7_200);
        }).ToList();

        var analysis = BuildAnalysis(samples, SynchronizedStepCheck(samples));
        var issue = Assert.Single(analysis.Issues);
        Assert.Equal(TsTimelineIssueKind.TemporaryPcrOffset, issue.Kind);
        Assert.Equal(14_000, issue.EndPacket);
        Assert.True(issue.EndTimeSeconds - issue.StartTimeSeconds > 120);
        AssertCorrectedCadence(samples, analysis);
    }

    /// <summary>倒退之后的同步正向跨越与倒退量不符时不是恢复点：倒退按持续跳变修复，之后的正向跨越仍按媒体缺口保留。</summary>
    [Fact]
    public void ForwardGapThatDoesNotCancelTheStepIsKeptAsMediaGap()
    {
        var samples = Enumerable.Range(0, 200).Select(index =>
        {
            var pcr = index * 9_000L - (index >= 50 ? 450_000 : 0) + (index >= 100 ? 900_000 : 0);
            return new TsTimelineRepairService.PcrSample(index * 10, pcr, false, pcr + 7_200);
        }).ToList();

        var analysis = BuildAnalysis(samples, SynchronizedStepCheck(samples));
        var issue = Assert.Single(analysis.Issues);
        Assert.Equal(TsTimelineIssueKind.PersistentClockDiscontinuity, issue.Kind);
        Assert.Equal(500, issue.StartPacket);
        var corrected = samples.Select(sample =>
            sample.Pcr90k + analysis.Segments.Sum(segment => segment.GetCorrection90k(sample.PacketIndex))).ToArray();
        Assert.Equal(49 * 9_000L, corrected[49]);
        Assert.Equal(50 * 9_000L, corrected[50]);
        // 第 100 个采样处的 10 秒正向跨越原样保留，不被压缩。
        Assert.Equal(9_000L + 900_000, corrected[100] - corrected[99]);
    }

    /// <summary>
    /// 录制中途经过多套时钟、切换处都有丢包：时钟回到原时间线时，中间各段逐段接回；恢复之后不再修正。
    /// 经过另一套时钟后又直接换到第三套，以及一去一回的切换，同样处理。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClockThatReturnsAfterVisitingOtherServersIsRejoined(bool omittedEvents)
    {
        long[] offsets = [0, 18_000_000, 0, -1_200_000_000, 2_000_000_000, 1_800_000_000, 18_000_000, 0];
        var (samples, check) = SwitchingClock(offsets);
        check.OmittedEventCount = omittedEvents ? 1 : 0;

        var analysis = BuildAnalysis(samples, check);

        AssertCorrectedCadence(samples, analysis);
        Assert.Empty(analysis.KeptGaps);
        Assert.Equal(5, analysis.Issues.Count);
        Assert.All(analysis.Issues, issue => Assert.True(issue.AffectsStreamTimestamps));
        // 列出的位置按修正后的时间线计算。
        Assert.Equal([5, 15, 20, 25, 30], analysis.Issues.Select(issue => Math.Round(issue.StartTimeSeconds, 3)));
        Assert.Equal([10, 20, 25, 30, 35], analysis.Issues.Select(issue => Math.Round(issue.EndTimeSeconds, 3)));
    }

    /// <summary>
    /// 依次换到相差很大的几套时钟再回来时，33 位时间戳展开后可能多绕一整圈：同样算回到原时间线，
    /// 恢复之后的 PCR 与 PTS/DTS 不需要改写。
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void ClockThatReturnsThroughAWholeTimestampCycleIsRejoined(int direction)
    {
        const long wrap = 1L << 33;
        var (samples, check) = SwitchingClock([0, direction * 3_240_000_000, direction * 6_480_000_000, direction * wrap]);

        var analysis = BuildAnalysis(samples, check);

        AssertCorrectedCadence(samples, analysis);
        Assert.Empty(analysis.KeptGaps);
        // 一直向后跳时，每次跳变各自按持续跳变修正，累计后同样是整圈。
        Assert.Equal(direction > 0 ? 2 : 3, analysis.Issues.Count);
        var rewriter = new TsTimelineRepairService.OutputPacketRewriter(analysis);
        foreach (var sample in samples)
        {
            var packet = CreatePacket(0, (sample.Pcr90k % wrap + wrap) % wrap);
            var original = packet.ToArray();
            rewriter.ProcessPacket(packet, sample.PacketIndex * TsStreamAnalyzer.PacketSize, true, true);
            Assert.True(TsTimestampFieldCodec.TryReadPcr(packet, out var pcr, out _, out _));
            Assert.Equal(sample.PacketIndex / 10 * 9_000, pcr);
            if (sample.PacketIndex >= 1_500)
                Assert.Equal(original, packet);
        }
        Assert.Equal(100, rewriter.RewrittenPcrCount);
        Assert.Equal(0, rewriter.RemainingPcrErrorCount);
        var media = CreateAudioPes(1_800_000);
        media[1] = 0x41; media[2] = 0x00;
        rewriter.ProcessPacket(media, 1_990 * TsStreamAnalyzer.PacketSize, true, true);
        Assert.Equal(1_800_000, TsTimestampFieldCodec.ReadPesTimestamp(media.AsSpan(13, 5)));
        Assert.Equal(0, rewriter.RewrittenTimestampCount);
    }

    /// <summary>多源修复按补入范围取消单个校正段，不启用首尾相接的时钟切换方案。</summary>
    [Fact]
    public void ClockSwitchesAreLeftOutWhenNotRequested()
    {
        var (samples, check) = SwitchingClock([0, 18_000_000, -90_000_000, 0]);

        var analysis = TsTimelineRepairService.BuildAnalysisFromPcrSamples(check.FilePath, check,
            new Dictionary<int, List<TsTimelineRepairService.PcrSample>> { [0x0100] = samples }, joinClockSwitches: false);

        Assert.Equal(1_000, Assert.Single(analysis.Issues).StartPacket);
        Assert.Equal(TsTimelineIssueKind.PersistentClockDiscontinuity, analysis.Issues[0].Kind);
        Assert.Equal([500, 1_500], analysis.KeptGaps.Select(gap => gap.PacketIndex));
    }

    /// <summary>检测详情被截断、不知道媒体时间戳有没有一起跳变时，不能只改 PCR。</summary>
    [Fact]
    public void ClockSwitchWithTruncatedEvidenceIsNotApplied()
    {
        var (samples, check) = SwitchingClock([0, 18_000_000, 0]);
        for (var index = 0; index < samples.Count; index++)
            samples[index] = new TsTimelineRepairService.PcrSample(samples[index].PacketIndex, samples[index].Pcr90k, false);
        check.Events.RemoveAll(item => item.Type == TsCheckEventType.PtsJump);
        check.OmittedEventCount = 1;

        var analysis = BuildAnalysis(samples, check);

        Assert.DoesNotContain(analysis.Segments, segment => segment.StartPacket == 500);
        Assert.Equal(200, Assert.Single(analysis.KeptGaps).GapSeconds, 3);
    }

    /// <summary>切换期间只有 PCR 出现的短暂偏移单独修正，不带动媒体时间戳。</summary>
    [Fact]
    public void PcrGlitchInsideAClockSwitchDoesNotMoveMediaTimestamps()
    {
        var (samples, check) = SwitchingClock([0, 18_000_000, 0], glitch: (60, 62, -180_000));

        var analysis = BuildAnalysis(samples, check);

        AssertCorrectedCadence(samples, analysis);
        Assert.Equal([true, false], analysis.Issues.Select(issue => issue.AffectsStreamTimestamps));
        Assert.Equal(-200, analysis.Issues[0].CorrectionSeconds, 3);
        Assert.Equal(2, analysis.Issues[1].CorrectionSeconds, 3);
    }

    /// <summary>回到原时间线时略有出入：不留下倒退；差得多时不算回来，向前跳变保留并列出。</summary>
    [Theory]
    [InlineData(-45_000, 9_000)]
    [InlineData(18_000, 27_000)]
    [InlineData(90_000, 9_000)]
    public void SmallDifferenceAfterReturningLeavesNoBackwardStepOrLongInterval(long difference, long expectedInterval)
    {
        var (samples, check) = SwitchingClock([0, 18_000_000, difference]);

        var corrected = Corrected(samples, BuildAnalysis(samples, check));

        Assert.Equal(expectedInterval, corrected[100] - corrected[99]);
        Assert.All(corrected.Zip(corrected.Skip(1)), pair => Assert.InRange(pair.Second - pair.First, 1, 45_000));
    }

    /// <summary>多处零碎丢包留下的小跨越与之后的倒退碰巧抵消时，不当作时钟切换：各处缺口保留，只修正倒退。</summary>
    [Fact]
    public void ScatteredLossesThatHappenToCancelAStepAreKept()
    {
        long[] offsets = [0, 270_000, 540_000, 810_000, 1_080_000, -270_000, -270_000];
        var (samples, check) = SwitchingClock(offsets);

        var corrected = Corrected(samples, BuildAnalysis(samples, check));

        for (var part = 1; part <= 4; part++)
            Assert.Equal(279_000, corrected[part * 50] - corrected[part * 50 - 1]);
        Assert.Equal(9_000, corrected[250] - corrected[249]);
    }

    /// <summary>始终没有回来的向前跳变可能是缺少内容：保留原始间隔，超过 10 秒时列出位置和时长。</summary>
    [Theory]
    [InlineData(1_800_000, 1)]
    [InlineData(450_000, 0)]
    public void ForwardJumpThatNeverReturnsIsKeptAndReported(long gap, int reported)
    {
        var (samples, check) = SwitchingClock([0, gap, gap, gap]);

        var analysis = BuildAnalysis(samples, check);

        Assert.Empty(analysis.Issues);
        Assert.Equal(reported, analysis.KeptGaps.Count);
        if (reported == 0)
            return;
        Assert.Equal(20, analysis.KeptGaps[0].GapSeconds, 3);
        Assert.Equal(25, analysis.KeptGaps[0].TimeSeconds, 3);
        Assert.Equal(500, analysis.KeptGaps[0].PacketIndex);
    }

    /// <summary>显式不连续标记两侧的时钟没有关系，不能据此认定回到了原时间线。</summary>
    [Fact]
    public void ClockSwitchIsNotMatchedAcrossADiscontinuityFlag()
    {
        var (samples, check) = SwitchingClock([0, 18_000_000, 18_000_000, 0]);
        samples[100] = samples[100] with { Discontinuity = true };

        var analysis = BuildAnalysis(samples, check);

        Assert.Equal(500, Assert.Single(analysis.KeptGaps).PacketIndex);
        Assert.Equal(TsTimelineIssueKind.PersistentClockDiscontinuity, Assert.Single(analysis.Issues).Kind);
    }

    /// <summary>媒体时间戳的跳变没有依据时，切换方案不能只改 PCR，向前跳变仍按缺口列出。</summary>
    [Fact]
    public void ClockSwitchWithoutMediaEvidenceIsNotApplied()
    {
        var (samples, check) = SwitchingClock([0, 18_000_000, 0]);
        check.Events.RemoveAll(item => !item.Type.IsTransportDamage());

        var analysis = BuildAnalysis(samples, check);

        Assert.Empty(analysis.Segments);
        Assert.Equal(200, Assert.Single(analysis.KeptGaps).GapSeconds, 3);
    }

    /// <summary>相邻两段使用不同时钟时，边界之后仍属于上一段的音频采用上一段的修正量，而不是去掉本段的修正量。</summary>
    [Fact]
    public void LateAudioBetweenTwoForeignClocksUsesThePreviousCorrection()
    {
        const long first = 18_000_000, second = -90_000_000;
        var (samples, check) = SwitchingClock([0, first, second, 0]);
        check.Programs[1].Streams.Add(0x0101, TsStreamTypes.Mpeg1Audio);
        var rewriter = new TsTimelineRepairService.OutputPacketRewriter(BuildAnalysis(samples, check));

        long Rewrite(long packetIndex, long pts)
        {
            var packet = CreateAudioPes((pts + (1L << 33)) % (1L << 33));
            rewriter.ProcessPacket(packet, packetIndex * TsStreamAnalyzer.PacketSize, true, true);
            return TsTimestampFieldCodec.ReadPesTimestamp(packet.AsSpan(13, 5));
        }

        Assert.Equal(480_000, Rewrite(480, 480_000));
        Assert.Equal(482_160, Rewrite(505, 482_160));
        Assert.Equal(960_000, Rewrite(960, 960_000 + first));
        Assert.Equal(962_160, Rewrite(1_005, 962_160 + first));
        Assert.Equal(964_320, Rewrite(1_010, 964_320 + second));
        Assert.Equal(1_440_000, Rewrite(1_440, 1_440_000 + second));
        Assert.Equal(1_442_160, Rewrite(1_505, 1_442_160 + second));
        Assert.Equal(1_444_320, Rewrite(1_510, 1_444_320));
    }

    [Fact]
    public void PcrSampleUsesExistingAlignmentSpaceForDamageAndDecodeOffset()
    {
        Assert.Equal(24, System.Runtime.CompilerServices.Unsafe.SizeOf<TsTimelineRepairService.PcrSample>());
    }

    [Theory]
    [InlineData(TsCheckEventType.ContinuityGap)]
    [InlineData(TsCheckEventType.ConflictingDuplicate)]
    [InlineData(TsCheckEventType.TransportError)]
    [InlineData(TsCheckEventType.SyncLoss)]
    public void TransportDamageWithoutSamePacketDtsDoesNotCompressMissingTime(TsCheckEventType type)
    {
        var samples = Enumerable.Range(0, 200).Select(index =>
            new TsTimelineRepairService.PcrSample(index * 10,
                index * 9_000L + (index >= 50 ? 450_000 : 0), false)).ToList();
        var check = CreateTransportDamageCheck(type, type == TsCheckEventType.SyncLoss ? -1 : 0x0100);

        Assert.Empty(BuildAnalysis(samples, check).Issues);
        Assert.Equal(450_000, samples[^1].Pcr90k - 199 * 9_000L);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TransportDamageOnlyProtectsCorrespondingProgram(bool sameProgram)
    {
        var samples = Enumerable.Range(0, 200).Select(index =>
            new TsTimelineRepairService.PcrSample(index * 10,
                index * 9_000L + (index >= 50 ? 450_000 : 0), false)).ToList();
        var check = CreateTransportDamageCheck(TsCheckEventType.ContinuityGap, 0x0101);
        var program = new TsCheckProgramSummary
        {
            ProgramNumber = 1, PmtPid = 0x0080, PcrPid = sameProgram ? 0x0100 : 0x0200
        };
        program.Streams.Add(0x0101, TsStreamTypes.Aac);
        check.Programs.Add(1, program);

        var analysis = BuildAnalysis(samples, check);
        if (sameProgram)
            Assert.Empty(analysis.Issues);
        else
            Assert.Single(analysis.Issues);
    }

    [Fact]
    public void MissingMediaDoesNotHideLaterIndependentClockDamage()
    {
        var samples = Enumerable.Range(0, 200).Select(index =>
            new TsTimelineRepairService.PcrSample(index * 10,
                index * 9_000L + (index >= 50 ? 450_000 : 0) + (index >= 100 ? 450_000 : 0), false)).ToList();
        var analysis = BuildAnalysis(samples, CreateTransportDamageCheck(TsCheckEventType.ContinuityGap, 0x0100));

        Assert.Single(analysis.Issues);
        Assert.Equal(0, analysis.Segments.Sum(item => item.GetCorrection90k(500)));
        Assert.Equal(-450_000, analysis.Segments.Sum(item => item.GetCorrection90k(1_000)));
    }

    [Fact]
    public void OmittedTransportEventsPreventAutomaticCompressionOfUnprovenGap()
    {
        var samples = Enumerable.Range(0, 200).Select(index =>
            new TsTimelineRepairService.PcrSample(index * 10,
                index * 9_000L + (index >= 50 ? 450_000 : 0), false)).ToList();
        var check = CreateTransportDamageCheck(TsCheckEventType.ContinuityGap, 0x0200);
        check.OmittedEventCount = 1;

        Assert.Empty(BuildAnalysis(samples, check).Issues);
    }

    [Fact]
    public void PlanThatWouldSeparateMediaClockIsRejected()
    {
        var samples = Enumerable.Range(0, 200).Select(index =>
        {
            var pcr = index * 9_000L - (index >= 50 ? 450_000 : 0);
            return new TsTimelineRepairService.PcrSample(index * 10, pcr, false, pcr + 7_200);
        }).ToList();

        // 没有匹配的媒体时间戳校正依据时，不能只修 PCR 而留下 DTS。
        Assert.Empty(BuildAnalysis(samples).Issues);
    }

    [Fact]
    public void DiscontinuityEndsPersistentCorrection()
    {
        var samples = Enumerable.Range(0, 200).Select(index =>
            new TsTimelineRepairService.PcrSample(index * 10,
                index * 9_000L + (index is >= 50 and < 100 ? 450_000 : 0), index == 100)).ToList();
        var analysis = BuildAnalysis(samples);
        var segment = Assert.Single(analysis.Segments);

        Assert.Equal(1_000, segment.EndPacketExclusive);
        Assert.Equal(-450_000, segment.GetCorrection90k(990));
        Assert.Equal(0, segment.GetCorrection90k(1_000));
    }

    [Fact]
    public void MultiplePersistentAndFiniteCorrectionsEndAtTheirOwnBoundaries()
    {
        var samples = Enumerable.Range(0, 600).Select(index =>
        {
            long offset = index is >= 50 and < 400 ? 450_000 : 0;
            if (index is >= 100 and < 400)
                offset += 900_000;
            if (index is >= 150 and < 180)
                offset += 450_000;
            if (index is >= 220 and < 270)
                offset += (index - 220) * 9_000;
            if (index >= 450)
                offset -= 450_000;
            return new TsTimelineRepairService.PcrSample(index * 10, index * 9_000L + offset, index == 400);
        }).ToList();
        var analysis = BuildAnalysis(samples);

        Assert.Equal(5, analysis.Issues.Count);
        AssertCorrectedCadence(samples, analysis);
    }

    [Theory]
    [InlineData(false, 250)]
    [InlineData(true, 499)]
    public void ManyCorrectionsPreserveAllIndependentSteps(bool persistent, int expectedIssues)
    {
        var samples = Enumerable.Range(0, 10_000).Select(index =>
            new TsTimelineRepairService.PcrSample(index * 10,
                index * 9_000L + (persistent ? index / 20 : index / 20 % 2) * 450_000L, false)).ToList();
        var analysis = BuildAnalysis(samples);

        Assert.Equal(expectedIssues, analysis.Issues.Count);
        // 抽查进入、退出和最后未闭合的持续段，避免测试自身遍历 N×方案数。
        foreach (var index in new[] { 0, 19, 20, 39, 40, 4_999, 5_000, 9_979, 9_980, 9_999 })
        {
            var sample = samples[index];
            Assert.Equal(index * 9_000L, sample.Pcr90k +
                analysis.Segments.Sum(segment => segment.GetCorrection90k(sample.PacketIndex)));
        }
    }

    [Fact]
    public void MultipleSynchronizedBackwardStepsExpireAtDiscontinuity()
    {
        var samples = Enumerable.Range(0, 500).Select(index =>
        {
            var pcr = index * 9_000L - (index is >= 50 and < 400 ? 450_000 : 0) -
                      (index is >= 100 and < 400 ? 900_000 : 0);
            return new TsTimelineRepairService.PcrSample(index * 10, pcr, index == 400, pcr + 7_200);
        }).ToList();
        var check = new TsCheckResult
        {
            FilePath = Path.Combine(Path.GetTempPath(), "timeline-clock-test.ts"),
            FileSize = 5_000 * TsStreamAnalyzer.PacketSize, SyncOffset = 0
        };
        var program = new TsCheckProgramSummary { ProgramNumber = 1, PmtPid = 0x80, PcrPid = 0x0100 };
        program.Streams.Add(0x0100, TsStreamTypes.Hevc);
        check.Programs.Add(1, program);
        foreach (var (packet, seconds) in new[] { (500L, 4.9), (1_000L, 9.9) })
            check.Events.Add(new TsCheckEvent
            {
                Severity = TsCheckSeverity.Error, Type = TsCheckEventType.DtsBackward, Pid = 0x0100,
                StartPacket = packet, FileOffset = packet * TsStreamAnalyzer.PacketSize,
                MessageCode = TsCheckMessageCode.DtsBackward, MessageArguments = [seconds]
            });
        var analysis = BuildAnalysis(samples, check);

        Assert.Equal(2, analysis.Issues.Count);
        Assert.All(analysis.Issues, issue => Assert.True(issue.AffectsStreamTimestamps));
        AssertCorrectedCadence(samples, analysis);
    }

    [Fact]
    public void TemporaryOffsetDoesNotInterpolateVideoBitrate()
    {
        long packet = 0;
        var samples = Enumerable.Range(0, 200).Select(index =>
        {
            packet += index % 3 == 0 ? 200 : 10;
            return new TsTimelineRepairService.PcrSample(packet,
                index * 9_000L + (index is >= 50 and < 80 ? 450_000 : 0), false);
        }).ToList();
        var analysis = BuildAnalysis(samples);
        Assert.Equal(TsTimelineIssueKind.TemporaryPcrOffset, Assert.Single(analysis.Issues).Kind);
        AssertCorrectedCadence(samples, analysis);
    }

    [Fact]
    public void GradualCorrectionAddsToExistingPersistentCorrection()
    {
        long packet = 0;
        var samples = Enumerable.Range(0, 200).Select(index =>
        {
            packet += index % 3 == 0 ? 200 : 10;
            var offset = index >= 50 ? 450_000 : 0;
            if (index is >= 100 and < 150)
                offset += (index - 100) * 9_000;
            return new TsTimelineRepairService.PcrSample(packet, index * 9_000L + offset, false);
        }).ToList();
        var analysis = BuildAnalysis(samples);

        Assert.Equal(2, analysis.Issues.Count);
        Assert.Contains(analysis.Issues, item => item.Kind == TsTimelineIssueKind.PersistentClockDiscontinuity);
        Assert.Contains(analysis.Issues, item => item.Kind == TsTimelineIssueKind.GradualPcrDrift);
        AssertCorrectedCadence(samples, analysis);
    }

    [Fact]
    public void ExtraShortPcrSamplesDoNotHideGradualDrift()
    {
        var samples = Enumerable.Range(0, 2_000).Select(index =>
            new TsTimelineRepairService.PcrSample(index * 10,
                index * 9_000L - index / 50 * 8_500L +
                (index is >= 1_000 and < 1_400 ? (index - 1_000) * 900L : 0), false)).ToList();
        var analysis = BuildAnalysis(samples);
        Assert.Equal(TsTimelineIssueKind.GradualPcrDrift, Assert.Single(analysis.Issues).Kind);
        long? previous = null;
        foreach (var sample in samples)
        {
            var corrected = sample.Pcr90k + analysis.Segments.Sum(segment => segment.GetCorrection90k(sample.PacketIndex));
            if (previous is { } clock)
                Assert.InRange(corrected - clock, 1, 45_000);
            previous = corrected;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TimestampCorrectionRequiresMatchingProgram(bool matchingProgram)
    {
        var samples = Enumerable.Range(0, 200).Select(index =>
        {
            var pcr = index * 9_000L - (index >= 50 ? 450_000 : 0);
            return new TsTimelineRepairService.PcrSample(index * 10, pcr, false, pcr + 7_200);
        }).ToList();
        var check = new TsCheckResult
        {
            FilePath = Path.Combine(Path.GetTempPath(), "timeline-clock-test.ts"),
            FileSize = (samples[^1].PacketIndex + 1) * TsStreamAnalyzer.PacketSize,
            SyncOffset = 0
        };
        var program = new TsCheckProgramSummary
        {
            ProgramNumber = 1, PmtPid = 0x0080, PcrPid = matchingProgram ? 0x0100 : 0x0101
        };
        program.Streams.Add(0x0100, TsStreamTypes.Hevc);
        check.Programs.Add(1, program);
        check.Events.Add(new TsCheckEvent
        {
            Severity = TsCheckSeverity.Error, Type = TsCheckEventType.DtsBackward,
            Pid = 0x0100, StartPacket = 500, FileOffset = 500 * TsStreamAnalyzer.PacketSize,
            MessageCode = TsCheckMessageCode.DtsBackward, MessageArguments = [4.9]
        });
        var analysis = BuildAnalysis(samples, check);
        if (matchingProgram)
            Assert.True(Assert.Single(analysis.Issues).AffectsStreamTimestamps);
        else
            Assert.Empty(analysis.Issues);
    }

    /// <summary>
    /// 音频 PES 在文件中常比同一时刻的视频晚：PCR 跳变点之后还会出现时间戳仍属于跳变前的 PES，
    /// 它们不能按包位置加上跳变后的修正量；真正属于新时间线的 PES 照常修正。
    /// </summary>
    [Fact]
    public void PesAfterTheBoundaryKeepsItsOwnTimeline()
    {
        var samples = Enumerable.Range(0, 200).Select(index =>
        {
            var pcr = index * 9_000L - (index >= 50 ? 450_000 : 0);
            return new TsTimelineRepairService.PcrSample(index * 10, pcr, false, pcr + 7_200);
        }).ToList();
        var check = new TsCheckResult
        {
            FilePath = Path.Combine(Path.GetTempPath(), "timeline-clock-test.ts"),
            FileSize = (samples[^1].PacketIndex + 1) * TsStreamAnalyzer.PacketSize,
            SyncOffset = 0
        };
        var program = new TsCheckProgramSummary { ProgramNumber = 1, PmtPid = 0x0080, PcrPid = 0x0100 };
        program.Streams.Add(0x0100, TsStreamTypes.Hevc);
        program.Streams.Add(0x0101, TsStreamTypes.Mpeg1Audio);
        check.Programs.Add(1, program);
        check.Events.Add(new TsCheckEvent
        {
            Severity = TsCheckSeverity.Error, Type = TsCheckEventType.DtsBackward,
            Pid = 0x0100, StartPacket = 500, FileOffset = 500 * TsStreamAnalyzer.PacketSize,
            MessageCode = TsCheckMessageCode.DtsBackward, MessageArguments = [4.9]
        });
        var analysis = BuildAnalysis(samples, check);
        Assert.True(Assert.Single(analysis.Issues).AffectsStreamTimestamps);
        var rewriter = new TsTimelineRepairService.OutputPacketRewriter(analysis);

        long Rewrite(long packetIndex, long pts)
        {
            var packet = CreateAudioPes(pts);
            rewriter.ProcessPacket(packet, packetIndex * TsStreamAnalyzer.PacketSize, true, true);
            return TsTimestampFieldCodec.ReadPesTimestamp(packet.AsSpan(13, 5));
        }

        // 跳变前：不变。
        Assert.Equal(480_000, Rewrite(480, 480_000));
        // 跳变点之后，但仍是跳变前的时间（晚复用的音频）：不加修正量。
        Assert.Equal(482_160, Rewrite(505, 482_160));
        // 新时间线上的 PES：加上 5 秒，与前面衔接。
        Assert.Equal(484_320, Rewrite(510, 484_320 - 450_000));
        Assert.Equal(486_480, Rewrite(515, 486_480 - 450_000));
    }

    [Fact]
    public async Task PersistentAndGradualRepairOutputKeepsContinuousPcr()
    {
        var fixture = await CreateFixtureAsync(static sample =>
            (sample >= 50 ? 450_000 : 0) + (sample is >= 100 and < 150 ? (sample - 100) * 9_000L : 0));
        var output = fixture.Path + ".fixed.ts";
        try
        {
            var analysis = await AnalyzeAsync(fixture);
            Assert.Equal(2, analysis.Issues.Count);
            var result = await new TsTimelineRepairService().RepairAsync(analysis, output, true);
            Assert.Equal(0, result.RemainingPcrErrorCount);
            Assert.Equal(0, result.RemainingPcrWarningCount);
            var verification = await new TsStreamAnalyzer().AnalyzeAsync(output);
            Assert.DoesNotContain(verification.Events,
                item => item.Type is TsCheckEventType.PcrBackward or TsCheckEventType.PcrJump or TsCheckEventType.PcrGap);
            AssertOnlyPcrBaseChanged(await File.ReadAllBytesAsync(fixture.Path), await File.ReadAllBytesAsync(output));
        }
        finally
        {
            DeleteFixture(fixture);
            File.Delete(output);
        }
    }

    [Fact]
    public async Task CleanPcrDoesNotCreateRepairPlan()
    {
        var fixture = await CreateFixtureAsync(static _ => 0);
        try
        {
            var analysis = await AnalyzeAsync(fixture);
            Assert.Empty(analysis.Issues);
        }
        finally
        {
            DeleteFixture(fixture);
        }
    }

    [Fact]
    public async Task NonPcrDiscontinuityDoesNotHideLaterClockDamage()
    {
        var fixture = await CreateFixtureAsync(static sample =>
            (sample >= 100 ? 27_000 : 0) +
            (sample is >= 120 and < 145 ? (sample - 120) * 9_000L : 0) +
            (sample >= 150 ? 450_000 : 0));
        try
        {
            var bytes = await File.ReadAllBytesAsync(fixture.Path);
            // 合法相位切换先在不带 PCR 的同 PID 包中声明。
            var offset = 999 * TsStreamAnalyzer.PacketSize;
            bytes[offset + 3] = 0x26;
            bytes[offset + 4] = 183;
            bytes[offset + 5] = 0x80;
            // 损坏的 adaptation field 不能冒充合法切换，掩盖随后真正的时钟跳变。
            offset = 1499 * TsStreamAnalyzer.PacketSize;
            bytes[offset + 3] = 0x26;
            bytes[offset + 4] = 184;
            bytes[offset + 5] = 0x80;
            await File.WriteAllBytesAsync(fixture.Path, bytes);
            var analysis = await AnalyzeAsync(fixture);
            Assert.Equal(2, analysis.Issues.Count);
            Assert.Contains(analysis.Issues, issue => issue.Kind == TsTimelineIssueKind.GradualPcrDrift);
            var persistent = Assert.Single(analysis.Issues, issue =>
                issue.Kind == TsTimelineIssueKind.PersistentClockDiscontinuity);
            Assert.Equal(1500, persistent.StartPacket);
            Assert.Equal(-5, persistent.CorrectionSeconds);
        }
        finally { DeleteFixture(fixture); }
    }

    [Fact]
    public async Task TemporaryPcrStepIsRepairedWithoutChangingFileSize()
    {
        var fixture = await CreateFixtureAsync(static sample => sample is >= 50 and < 80 ? 450_000 : 0);
        var output = fixture.Path + ".fixed.ts";
        try
        {
            var service = new TsTimelineRepairService();
            var analysis = await AnalyzeAsync(fixture);
            var issue = Assert.Single(analysis.Issues);
            Assert.Equal(TsTimelineIssueKind.TemporaryPcrOffset, issue.Kind);

            var result = await service.RepairAsync(analysis, output, true);
            Assert.Equal(fixture.Length, result.FileSize);
            Assert.True(result.RewrittenPcrCount > 0);
            Assert.Equal(0, result.RemainingPcrErrorCount);
            Assert.Equal(0, result.RemainingPcrWarningCount);
            AssertOnlyPcrBaseChanged(await File.ReadAllBytesAsync(fixture.Path),
                await File.ReadAllBytesAsync(output));
        }
        finally
        {
            DeleteFixture(fixture);
            File.Delete(output);
        }
    }

    [Fact]
    public async Task GradualPcrDriftUsesInterpolatedRepair()
    {
        var fixture = await CreateFixtureAsync(static sample => sample switch
        {
            >= 50 and < 100 => (sample - 50) * 9_000L,
            _ => 0
        });
        var output = fixture.Path + ".fixed.ts";
        try
        {
            var service = new TsTimelineRepairService();
            var analysis = await AnalyzeAsync(fixture);
            Assert.Equal(TsTimelineIssueKind.GradualPcrDrift, Assert.Single(analysis.Issues).Kind);

            var result = await service.RepairAsync(analysis, output, true);
            Assert.Equal(0, result.RemainingPcrErrorCount);
            Assert.Equal(0, result.RemainingPcrWarningCount);
        }
        finally
        {
            DeleteFixture(fixture);
            File.Delete(output);
        }
    }

    [Fact]
    public async Task VirtualTimestampCorrectionIgnoresPcrOnlySegments()
    {
        var fixture = await CreateFixtureAsync(static sample => sample >= 50 ? 450_000 : 0);
        try
        {
            var analysis = await AnalyzeAsync(fixture);
            var issue = Assert.Single(analysis.Issues);
            Assert.Equal(TsTimelineIssueKind.PersistentClockDiscontinuity, issue.Kind);
            Assert.False(issue.AffectsStreamTimestamps);

            Assert.Equal(0, TsTimelineRepairService.GetVirtualTimestampCorrection90k(
                analysis, issue.PcrPid, issue.StartPacket + 1));
        }
        finally
        {
            DeleteFixture(fixture);
        }
    }

    [Fact]
    public async Task CancelledRepairDeletesIncompleteOutput()
    {
        var fixture = await CreateFixtureAsync(static sample => sample >= 50 ? 450_000 : 0);
        var output = fixture.Path + ".cancelled.ts";
        try
        {
            var service = new TsTimelineRepairService();
            var analysis = await AnalyzeAsync(fixture);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                service.RepairAsync(analysis, output, true, cancellationToken: cancellation.Token));
            Assert.False(File.Exists(output));
        }
        finally
        {
            DeleteFixture(fixture);
            File.Delete(output);
        }
    }

    [Fact]
    public async Task RepairPreservesUnrelatedTransportError()
    {
        var fixture = await CreateFixtureAsync(static sample => sample is >= 50 and < 80 ? 450_000 : 0);
        var output = fixture.Path + ".fixed.ts";
        try
        {
            const int damagedPacket = 777;
            var source = await File.ReadAllBytesAsync(fixture.Path);
            source[damagedPacket * TsStreamAnalyzer.PacketSize + 1] |= 0x80;
            await File.WriteAllBytesAsync(fixture.Path, source);

            var service = new TsTimelineRepairService();
            var analysis = await AnalyzeAsync(fixture);
            await service.RepairAsync(analysis, output, true);

            var repaired = await File.ReadAllBytesAsync(output);
            Assert.NotEqual(0, repaired[damagedPacket * TsStreamAnalyzer.PacketSize + 1] & 0x80);
            var verification = await new TsStreamAnalyzer().AnalyzeAsync(output, options: new TsStreamAnalyzeOptions
            {
                Features = TsStreamAnalyzeFeatures.ContinuityValidation |
                           TsStreamAnalyzeFeatures.DetailedEvents
            });
            Assert.Contains(verification.Events, item => item.Type == TsCheckEventType.TransportError);
        }
        finally
        {
            DeleteFixture(fixture);
            File.Delete(output);
        }
    }

    [Fact]
    public async Task OutputPacketRewriterRepairsReferencePacketsWithoutRewritingMappedDonorAgain()
    {
        var fixture = await CreateFixtureAsync(static sample => sample is >= 50 and < 80 ? 450_000 : 0);
        try
        {
            var analysis = await AnalyzeAsync(fixture);
            Assert.Single(analysis.Issues);
            var original = await File.ReadAllBytesAsync(fixture.Path);
            var source = original.ToArray();
            var rewriter = new TsTimelineRepairService.OutputPacketRewriter(analysis);

            for (var offset = 0; offset < source.Length; offset += TsStreamAnalyzer.PacketSize)
            {
                rewriter.ProcessPacket(
                    source.AsSpan(offset, TsStreamAnalyzer.PacketSize), offset,
                    applyPcrCorrection: true, applyTimestampCorrection: true);
            }

            Assert.True(rewriter.RewrittenPcrCount > 0);
            Assert.Equal(0, rewriter.RemainingPcrErrorCount);
            Assert.Equal(0, rewriter.RemainingPcrWarningCount);

            var mappedDonorPacket = original.AsSpan(
                600 * TsStreamAnalyzer.PacketSize, TsStreamAnalyzer.PacketSize).ToArray();
            var donorRewriter = new TsTimelineRepairService.OutputPacketRewriter(analysis);
            donorRewriter.ProcessPacket(
                mappedDonorPacket, 600L * TsStreamAnalyzer.PacketSize,
                applyPcrCorrection: true, applyTimestampCorrection: false);

            Assert.Equal(
                source.AsSpan(600 * TsStreamAnalyzer.PacketSize, TsStreamAnalyzer.PacketSize).ToArray(),
                mappedDonorPacket);
            Assert.Equal(1, donorRewriter.RewrittenPcrCount);
        }
        finally
        {
            DeleteFixture(fixture);
        }
    }

    [Fact]
    public async Task OutputPacketRewriterSkipsTimelineBoundaryCoveredByLongGapReplacement()
    {
        var fixture = await CreateFixtureAsync(static sample => sample >= 50 ? 450_000 : 0);
        try
        {
            var analysis = await AnalyzeAsync(fixture);
            var issue = Assert.Single(analysis.Issues);
            var boundaryOffset = issue.StartPacket * TsStreamAnalyzer.PacketSize;
            var rewriter = new TsTimelineRepairService.OutputPacketRewriter(
                analysis,
                [(issue.PcrPid, boundaryOffset - TsStreamAnalyzer.PacketSize,
                    boundaryOffset)]);
            var source = await File.ReadAllBytesAsync(fixture.Path);

            for (var offset = 0; offset < source.Length; offset += TsStreamAnalyzer.PacketSize)
            {
                rewriter.ProcessPacket(
                    source.AsSpan(offset, TsStreamAnalyzer.PacketSize), offset,
                    applyPcrCorrection: true, applyTimestampCorrection: true);
            }

            Assert.Equal(0, rewriter.RepairedIssueCount);
            Assert.Equal(0, rewriter.RewrittenPcrCount);
        }
        finally
        {
            DeleteFixture(fixture);
        }
    }

    [Fact]
    public async Task OutputPacketRewriterSkipsTimelineBoundaryWhenPreviousPcrAnchorWasReplaced()
    {
        var fixture = await CreateFixtureAsync(static sample => sample >= 50 ? 450_000 : 0);
        try
        {
            var analysis = await AnalyzeAsync(fixture);
            var issue = Assert.Single(analysis.Issues);
            var segment = Assert.Single(analysis.Segments);
            var anchorOffset = segment.StartAnchorPacket * TsStreamAnalyzer.PacketSize;
            var rewriter = new TsTimelineRepairService.OutputPacketRewriter(
                analysis,
                [(issue.PcrPid, anchorOffset, anchorOffset + TsStreamAnalyzer.PacketSize)]);
            var source = await File.ReadAllBytesAsync(fixture.Path);

            for (var offset = 0; offset < source.Length; offset += TsStreamAnalyzer.PacketSize)
            {
                rewriter.ProcessPacket(
                    source.AsSpan(offset, TsStreamAnalyzer.PacketSize), offset,
                    applyPcrCorrection: true, applyTimestampCorrection: true);
            }

            Assert.Equal(0, rewriter.RepairedIssueCount);
            Assert.Equal(0, rewriter.RewrittenPcrCount);
        }
        finally
        {
            DeleteFixture(fixture);
        }
    }

    [Fact]
    public async Task ElementaryPayloadReplacementDoesNotSuppressTimelineRepair()
    {
        var fixture = await CreateFixtureAsync(static sample => sample >= 50 ? 450_000 : 0);
        try
        {
            var timelineAnalysis = await AnalyzeAsync(fixture);
            var segment = Assert.Single(timelineAnalysis.Segments);
            var anchorOffset = segment.StartAnchorPacket * TsStreamAnalyzer.PacketSize;
            var catalog = new TsCheckResult
            {
                FilePath = fixture.Path,
                FileSize = fixture.Length,
                SyncOffset = 0
            };
            var reference = new TsRepairSourceAnalysis
            {
                FilePath = fixture.Path,
                Catalog = catalog,
                IsReference = true,
                TimelineAnalysis = timelineAnalysis
            };
            var multiSourceAnalysis = new TsMultiSourceAnalysisResult
            {
                ReferenceSource = reference
            };
            multiSourceAnalysis.Sources.Add(reference);
            var plan = new TsRepairOutputPlan
            {
                Analysis = multiSourceAnalysis,
                RepairTimelineOnOutput = true
            };
            plan.Replacements.Add(new TsPacketReplacement
            {
                SourcePath = fixture.Path,
                SourcePid = 0x0100,
                TargetPid = 0x0100,
                ReferenceStartOffset = anchorOffset,
                ReferenceEndOffset = anchorOffset + TsStreamAnalyzer.PacketSize,
                StartContinuityCounter = 0,
                ReferencePacketCount = 1,
                SourceStartOffset = anchorOffset,
                SourceEndOffset = anchorOffset + TsStreamAnalyzer.PacketSize,
                PacketCount = 1,
                TimestampOffset90k = 0,
                PcrTimestampOffset90k = 0,
                ElementaryPayloadOnly = true,
                ElementaryLength = 1
            });
            plan.Replacements.Add(new TsPacketReplacement
            {
                SourcePath = fixture.Path,
                SourcePid = 0x0101,
                TargetPid = 0x0101,
                ReferenceStartOffset = 0,
                ReferenceEndOffset = TsStreamAnalyzer.PacketSize,
                StartContinuityCounter = 0,
                ReferencePacketCount = 1,
                SourceStartOffset = 0,
                SourceEndOffset = TsStreamAnalyzer.PacketSize,
                PacketCount = 1,
                TimestampOffset90k = 0,
                PcrTimestampOffset90k = 0
            });

            var replacedRanges = TsMultiSourceRepairService.BuildReplacedTimelineRanges(plan);
            var replacedRange = Assert.Single(replacedRanges);
            Assert.Equal(0x0101, replacedRange.Pid);
            Assert.Equal(0, replacedRange.StartOffset);
            Assert.Equal(TsStreamAnalyzer.PacketSize, replacedRange.EndOffset);
            var rewriter = new TsTimelineRepairService.OutputPacketRewriter(
                timelineAnalysis, replacedRanges);
            var source = await File.ReadAllBytesAsync(fixture.Path);
            for (var offset = 0; offset < source.Length; offset += TsStreamAnalyzer.PacketSize)
            {
                rewriter.ProcessPacket(
                    source.AsSpan(offset, TsStreamAnalyzer.PacketSize), offset,
                    applyPcrCorrection: true, applyTimestampCorrection: true);
            }

            Assert.Equal(1, rewriter.RepairedIssueCount);
            Assert.True(rewriter.RewrittenPcrCount > 0);
            Assert.Equal(0, rewriter.RemainingPcrErrorCount);
        }
        finally
        {
            DeleteFixture(fixture);
        }
    }

    [Fact]
    public async Task OutputPacketRewriterDoesNotSuppressTimelineForDifferentReplacedPid()
    {
        var fixture = await CreateFixtureAsync(static sample => sample >= 50 ? 450_000 : 0);
        try
        {
            var analysis = await AnalyzeAsync(fixture);
            var issue = Assert.Single(analysis.Issues);
            var boundaryOffset = issue.StartPacket * TsStreamAnalyzer.PacketSize;
            var rewriter = new TsTimelineRepairService.OutputPacketRewriter(
                analysis,
                [(issue.PcrPid + 1, boundaryOffset - TsStreamAnalyzer.PacketSize,
                    boundaryOffset)]);
            var source = await File.ReadAllBytesAsync(fixture.Path);

            for (var offset = 0; offset < source.Length; offset += TsStreamAnalyzer.PacketSize)
            {
                rewriter.ProcessPacket(
                    source.AsSpan(offset, TsStreamAnalyzer.PacketSize), offset,
                    applyPcrCorrection: true, applyTimestampCorrection: true);
            }

            Assert.Equal(1, rewriter.RepairedIssueCount);
            Assert.True(rewriter.RewrittenPcrCount > 0);
            Assert.Equal(0, rewriter.RemainingPcrErrorCount);
        }
        finally
        {
            DeleteFixture(fixture);
        }
    }

    [Fact]
    public async Task OutputPacketRewriterSkipsGradualRepairEndingAtLongGapBoundary()
    {
        var fixture = await CreateFixtureAsync(static sample => sample switch
        {
            >= 50 and < 100 => (sample - 50) * 9_000L,
            _ => 0
        });
        try
        {
            var analysis = await AnalyzeAsync(fixture);
            var issue = Assert.Single(analysis.Issues);
            Assert.Equal(TsTimelineIssueKind.GradualPcrDrift, issue.Kind);
            var boundaryOffset = issue.EndPacket * TsStreamAnalyzer.PacketSize;
            var rewriter = new TsTimelineRepairService.OutputPacketRewriter(
                analysis, [(issue.PcrPid, boundaryOffset, boundaryOffset)]);
            var source = await File.ReadAllBytesAsync(fixture.Path);

            for (var offset = 0; offset < source.Length; offset += TsStreamAnalyzer.PacketSize)
            {
                rewriter.ProcessPacket(
                    source.AsSpan(offset, TsStreamAnalyzer.PacketSize), offset,
                    applyPcrCorrection: true, applyTimestampCorrection: true);
            }

            Assert.Equal(0, rewriter.RepairedIssueCount);
            Assert.Equal(0, rewriter.RewrittenPcrCount);
        }
        finally
        {
            DeleteFixture(fixture);
        }
    }

    private static async Task<TsTimelineRepairAnalysis> AnalyzeAsync(Fixture fixture)
    {
        var existingResult = new TsCheckResult
        {
            FilePath = fixture.Path,
            FileSize = fixture.Length,
            SyncOffset = 0
        };
        return await new TsTimelineRepairService().AnalyzeAsync(fixture.Path, existingResult);
    }

    private static TsTimelineRepairAnalysis BuildAnalysis(
        List<TsTimelineRepairService.PcrSample> samples, TsCheckResult? check = null) =>
        TsTimelineRepairService.BuildAnalysisFromPcrSamples(
            Path.Combine(Path.GetTempPath(), "timeline-clock-test.ts"),
            check ?? new TsCheckResult
            {
                FilePath = Path.Combine(Path.GetTempPath(), "timeline-clock-test.ts"),
                FileSize = (samples[^1].PacketIndex + 1) * TsStreamAnalyzer.PacketSize,
                SyncOffset = 0
            }, new Dictionary<int, List<TsTimelineRepairService.PcrSample>> { [0x0100] = samples });

    private static TsCheckResult CreateTransportDamageCheck(TsCheckEventType type, int pid)
    {
        var check = new TsCheckResult
        {
            FilePath = Path.Combine(Path.GetTempPath(), "timeline-clock-test.ts"),
            FileSize = 2_000 * TsStreamAnalyzer.PacketSize,
            SyncOffset = 0
        };
        check.Events.Add(new TsCheckEvent
        {
            Severity = TsCheckSeverity.Error, Type = type, Pid = pid,
            StartPacket = 495, EndPacket = 500, FileOffset = 495 * TsStreamAnalyzer.PacketSize,
            MessageCode = TsCheckMessageCode.ContinuityGap
        });
        return check;
    }

    /// <summary>PCR 与视频 DTS 在第 500 包处一起倒退：节目 1 的 PCR 在视频 PID 0x0100 上，检测报告该处的 DTS 倒退。</summary>
    private static TsCheckResult SynchronizedStepCheck(List<TsTimelineRepairService.PcrSample> samples)
    {
        var check = new TsCheckResult
        {
            FilePath = Path.Combine(Path.GetTempPath(), "timeline-clock-test.ts"),
            FileSize = (samples[^1].PacketIndex + 1) * TsStreamAnalyzer.PacketSize,
            SyncOffset = 0
        };
        var program = new TsCheckProgramSummary { ProgramNumber = 1, PmtPid = 0x0080, PcrPid = 0x0100 };
        program.Streams.Add(0x0100, TsStreamTypes.Hevc);
        check.Programs.Add(1, program);
        check.Events.Add(new TsCheckEvent
        {
            Severity = TsCheckSeverity.Error, Type = TsCheckEventType.DtsBackward,
            Pid = 0x0100, StartPacket = 500, FileOffset = 500 * TsStreamAnalyzer.PacketSize,
            MessageCode = TsCheckMessageCode.DtsBackward, MessageArguments = [4.9]
        });
        return check;
    }

    /// <summary>
    /// 每 50 个采样（5 秒）换一套时钟，<paramref name="offsets"/> 是各段相对原时间线的偏移。视频 DTS 随 PCR 一起跳变，
    /// 切换处都有丢包；<paramref name="glitch"/> 区间内只有 PCR 偏移。
    /// </summary>
    private static (List<TsTimelineRepairService.PcrSample> Samples, TsCheckResult Check) SwitchingClock(
        long[] offsets, (int Start, int End, long Offset)? glitch = null)
    {
        var samples = Enumerable.Range(0, offsets.Length * 50).Select(index =>
        {
            var clock = index * 9_000L + offsets[index / 50];
            var pcr = clock + (glitch is { } range && index >= range.Start && index < range.End ? range.Offset : 0);
            return new TsTimelineRepairService.PcrSample(index * 10, pcr, false, clock + 7_200);
        }).ToList();
        var check = new TsCheckResult
        {
            FilePath = Path.Combine(Path.GetTempPath(), "timeline-clock-test.ts"),
            FileSize = (samples[^1].PacketIndex + 1) * TsStreamAnalyzer.PacketSize,
            SyncOffset = 0
        };
        var program = new TsCheckProgramSummary { ProgramNumber = 1, PmtPid = 0x0080, PcrPid = 0x0100 };
        program.Streams.Add(0x0100, TsStreamTypes.Hevc);
        check.Programs.Add(1, program);
        for (var part = 1; part < offsets.Length; part++)
        {
            var step = offsets[part] - offsets[part - 1];
            if (step == 0)
                continue;
            var packet = part * 500L;
            check.Events.Add(new TsCheckEvent
            {
                Severity = TsCheckSeverity.Error, Type = TsCheckEventType.ContinuityGap, Pid = 0x0100,
                StartPacket = packet - 5, EndPacket = packet, FileOffset = (packet - 5) * TsStreamAnalyzer.PacketSize,
                MessageCode = TsCheckMessageCode.ContinuityGap
            });
            check.Events.Add(new TsCheckEvent
            {
                Severity = TsCheckSeverity.Error, Type = step > 0 ? TsCheckEventType.PtsJump : TsCheckEventType.DtsBackward,
                Pid = 0x0100, StartPacket = packet, FileOffset = packet * TsStreamAnalyzer.PacketSize,
                MessageCode = step > 0 ? TsCheckMessageCode.PtsJump : TsCheckMessageCode.DtsBackward,
                MessageArguments = [Math.Abs(step) / 90_000.0]
            });
        }
        return (samples, check);
    }

    private static long[] Corrected(List<TsTimelineRepairService.PcrSample> samples, TsTimelineRepairAnalysis analysis) =>
        samples.Select(sample => sample.Pcr90k +
            analysis.Segments.Sum(segment => segment.GetCorrection90k(sample.PacketIndex))).ToArray();

    private static void AssertCorrectedCadence(
        List<TsTimelineRepairService.PcrSample> samples, TsTimelineRepairAnalysis analysis)
    {
        for (var index = 0; index < samples.Count; index++)
        {
            var sample = samples[index];
            var correction = analysis.Segments.Sum(segment => segment.GetCorrection90k(sample.PacketIndex));
            Assert.Equal(index * 9_000L, sample.Pcr90k + correction);
        }
    }

    private static async Task<Fixture> CreateFixtureAsync(Func<int, long> offset90k)
    {
        var path = Path.Combine(Path.GetTempPath(), $"timeline-repair-{Guid.NewGuid():N}.ts");
        var packets = new List<byte[]>(2_000);
        var pcrSample = 0;
        for (var packetIndex = 0; packetIndex < 2_000; packetIndex++)
        {
            long? pcr = null;
            if (packetIndex % 10 == 0)
            {
                pcr = pcrSample * 9_000L + offset90k(pcrSample);
                pcrSample++;
            }
            packets.Add(CreatePacket(packetIndex & 0x0F, pcr));
        }

        await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            foreach (var packet in packets)
                await stream.WriteAsync(packet);
        }
        return new Fixture(path, new FileInfo(path).Length);
    }

    private static byte[] CreatePacket(int continuityCounter, long? pcr90k)
    {
        var packet = Enumerable.Repeat((byte)0x55, TsStreamAnalyzer.PacketSize).ToArray();
        packet[0] = 0x47;
        packet[1] = 0x01;
        packet[2] = 0x00;
        packet[3] = (byte)((pcr90k.HasValue ? 0x30 : 0x10) | continuityCounter);
        if (pcr90k is not { } pcr)
            return packet;

        packet[4] = 7;
        packet[5] = 0x10;
        packet[6] = (byte)(pcr >> 25);
        packet[7] = (byte)(pcr >> 17);
        packet[8] = (byte)(pcr >> 9);
        packet[9] = (byte)(pcr >> 1);
        packet[10] = (byte)(((pcr & 1) << 7) | 0x7E);
        packet[11] = 0;
        return packet;
    }

    /// <summary>PID 0x0101 上只带 PTS 的音频 PES 起始包。</summary>
    private static byte[] CreateAudioPes(long pts)
    {
        var packet = Enumerable.Repeat((byte)0xFF, TsStreamAnalyzer.PacketSize).ToArray();
        packet[0] = 0x47;
        packet[1] = 0x41;
        packet[2] = 0x01;
        packet[3] = 0x10;
        byte[] header = [0x00, 0x00, 0x01, 0xC0, 0x00, 0x00, 0x80, 0x80, 0x05];
        header.CopyTo(packet, 4);
        packet[13] = (byte)(0x21 | ((pts >> 29) & 0x0E));
        packet[14] = (byte)(pts >> 22);
        packet[15] = (byte)(0x01 | ((pts >> 14) & 0xFE));
        packet[16] = (byte)(pts >> 7);
        packet[17] = (byte)(0x01 | ((pts << 1) & 0xFE));
        return packet;
    }

    private static void DeleteFixture(Fixture fixture) => File.Delete(fixture.Path);

    private static void AssertOnlyPcrBaseChanged(byte[] source, byte[] output)
    {
        Assert.Equal(source.Length, output.Length);
        for (var index = 0; index < source.Length; index++)
        {
            if (source[index] == output[index])
                continue;
            var packetOffset = index % TsStreamAnalyzer.PacketSize;
            Assert.InRange(packetOffset, 6, 10);
        }
    }

    private readonly record struct Fixture(string Path, long Length);
}
