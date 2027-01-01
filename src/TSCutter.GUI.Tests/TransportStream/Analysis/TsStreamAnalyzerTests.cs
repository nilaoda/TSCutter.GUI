using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using TSCutter.GUI.Models.TransportStream.Analysis;
using TSCutter.GUI.Services.TransportStream.Analysis;
using TSCutter.GUI.Services.TransportStream.Repair;

namespace TSCutter.GUI.Tests.TransportStream.Analysis;

public sealed class TsStreamAnalyzerTests
{
    [Fact]
    public async Task TransportErrorPacketsDoNotProduceCascadingHeaderClockOrContinuityErrors()
    {
        var packets = new List<byte[]>
        {
            CreatePacket(0x0100, 0, pcrBase: 90_000),
            CreatePacket(0x0100, 1, pcrBase: 93_000),
            CreatePacket(0x0100, 2),
            CreatePacket(0x0100, 3),
            CreatePacket(0x0100, 12, transportError: true, adaptationControl: 0),
            CreatePacket(0x0100, 14, transportError: true, pcrBase: 4_000_000_000),
            CreatePacket(0x0100, 6, pcrBase: 108_000),
            CreatePacket(0x0100, 7)
        };

        var result = await AnalyzeAsync(packets);

        Assert.Equal(2, Count(result, TsCheckEventType.TransportError));
        Assert.Equal(0, Count(result, TsCheckEventType.ContinuityGap));
        Assert.Equal(0, Count(result, TsCheckEventType.InvalidPacketHeader));
        Assert.Equal(0, Count(result, TsCheckEventType.SyncLoss));
        Assert.Equal(0, Count(result, TsCheckEventType.PcrBackward));
        Assert.Equal(0, Count(result, TsCheckEventType.PcrJump));
    }

    [Fact]
    public async Task ContinuityGapWithoutTransportErrorIsStillReported()
    {
        var packets = new[]
        {
            CreatePacket(0x0101, 0),
            CreatePacket(0x0101, 1),
            CreatePacket(0x0101, 2),
            CreatePacket(0x0101, 4),
            CreatePacket(0x0101, 5),
            CreatePacket(0x0101, 6)
        };

        var result = await AnalyzeAsync(packets);

        Assert.Equal(1, Count(result, TsCheckEventType.ContinuityGap));
    }

    [Fact]
    public async Task ScrambledPayloadPacketsAreCountedWithoutTreatingReservedValueAsEncryption()
    {
        const int pid = 0x0101;
        var clear = CreatePacket(pid, 0);
        var reserved = CreatePacket(pid, 1);
        reserved[3] |= 0x40;
        var evenKey = CreatePacket(pid, 2);
        evenKey[3] |= 0x80;
        var oddKey = CreatePacket(pid, 3);
        oddKey[3] |= 0xC0;

        var result = await AnalyzeAsync([clear, reserved, evenKey, oddKey]);

        Assert.Equal(2, result.Pids[pid].ScrambledPayloadPacketCount);
    }

    [Fact]
    public async Task ReliablePcrJumpAfterTransportErrorIsStillReported()
    {
        var packets = new[]
        {
            CreatePacket(0x0102, 0, pcrBase: 90_000),
            CreatePacket(0x0102, 1, pcrBase: 93_000),
            CreatePacket(0x0102, 2),
            CreatePacket(0x0102, 3),
            CreatePacket(0x0102, 4, transportError: true),
            CreatePacket(0x0102, 5, pcrBase: 2_000_000),
            CreatePacket(0x0102, 6)
        };

        var result = await AnalyzeAsync(packets);

        Assert.Equal(1, Count(result, TsCheckEventType.TransportError));
        Assert.Equal(1, Count(result, TsCheckEventType.PcrJump));
    }

    [Fact]
    public async Task InterleavedTransportErrorsAreMergedPerPid()
    {
        var packets = new[]
        {
            CreatePacket(0x0100, 0),
            CreatePacket(0x0100, 1),
            CreatePacket(0x0100, 2, transportError: true),
            CreatePacket(0x0101, 0, transportError: true),
            CreatePacket(0x0100, 3, transportError: true),
            CreatePacket(0x0101, 1, transportError: true),
            CreatePacket(0x0100, 4),
            CreatePacket(0x0101, 2)
        };

        var result = await AnalyzeAsync(packets);
        var events = result.Events.Where(item => item.Type == TsCheckEventType.TransportError).ToArray();

        Assert.Equal(4, events.Sum(item => item.Occurrences));
        Assert.Equal(2, events.Length);
        Assert.Equal(2, events.Single(item => item.Pid == 0x0100).Occurrences);
        Assert.Equal(2, events.Single(item => item.Pid == 0x0101).Occurrences);
    }

    [Fact]
    public async Task MetadataAndSubtitlePtsDoNotUseAudioMonotonicityOrGapRules()
    {
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0, 0, BuildPatSection(0x1000)),
            CreatePsiPacket(0x1000, 0, BuildPmtSection(0x101,
                (TsStreamTypes.H264, 0x101), (TsStreamTypes.Aac, 0x102),
                (TsStreamTypes.PrivateData, 0x103), (0x90, 0x104))),
            CreatePacket(0x101, 0, pcrBase: 0)
        };
        foreach (var pid in new[] { 0x102, 0x103, 0x104 })
        {
            packets.Add(CreatePesPacket(pid, 0, 90_000, pid == 0x102 ? (byte)0xC0 : (byte)0xFC));
            packets.Add(CreatePesPacket(pid, 1, 0, pid == 0x102 ? (byte)0xC0 : (byte)0xFC));
            packets.Add(CreatePesPacket(pid, 2, 1_800_000, pid == 0x102 ? (byte)0xC0 : (byte)0xFC));
        }
        var result = await AnalyzeAsync(packets);
        Assert.Contains(result.Events, item => item.Pid == 0x102 && item.Type == TsCheckEventType.PtsBackward);
        Assert.Contains(result.Events, item => item.Pid == 0x102 && item.Type == TsCheckEventType.PtsJump);
        Assert.DoesNotContain(result.Events, item => item.Pid is 0x103 or 0x104 &&
            item.Type is TsCheckEventType.PtsBackward or TsCheckEventType.PtsJump or TsCheckEventType.StreamGap);
    }

    [Fact]
    public async Task TimelineAvPayloadVariesWhenTransportPacketCountIsConstant()
    {
        const int pmtPid = 0x0100;
        const int videoPid = 0x0101;
        const int audioPid = 0x0102;
        const int pcrPid = 0x0103;
        const int dataPid = 0x0104;
        const int nullPid = 0x1FFF;

        var videoFiller = CreatePacket(videoPid, 0, adaptationControl: 2);
        videoFiller[4] = 183;
        videoFiller[5] = 0;
        var firstAudio = CreatePacket(audioPid, 0, adaptationControl: 3);
        firstAudio[4] = 99;
        firstAudio[5] = 0;
        var secondAudio = CreatePacket(audioPid, 1, adaptationControl: 3);
        secondAudio[4] = 99;
        secondAudio[5] = 0;

        var result = await AnalyzeAsync([
            CreatePsiPacket(0, 0, BuildPatSection(pmtPid)),
            CreatePsiPacket(pmtPid, 0, BuildPmtSection(pcrPid, (TsStreamTypes.H264, videoPid),
                (TsStreamTypes.Aac, audioPid), (TsStreamTypes.PrivateData, dataPid))),
            CreatePacket(pcrPid, 0, pcrBase: 0),
            CreatePacket(videoPid, 0),
            firstAudio,
            videoFiller,
            CreatePacket(dataPid, 0),
            CreatePacket(nullPid, 0),
            CreatePacket(pcrPid, 1, pcrBase: 90_000),
            CreatePacket(videoPid, 1),
            CreatePacket(videoPid, 2),
            secondAudio,
            CreatePacket(audioPid, 2, transportError: true),
            CreatePacket(nullPid, 0),
            CreatePacket(pcrPid, 2, pcrBase: 180_000),
            CreatePsiPacket(pmtPid, 1, BuildPmtSection(pcrPid, 1, [(TsStreamTypes.H264, videoPid)])),
            CreatePacket(videoPid, 3),
            CreatePacket(audioPid, 2),
            CreatePacket(dataPid, 1),
            CreatePacket(nullPid, 0),
            CreatePacket(pcrPid, 3, pcrBase: 270_000)
        ]);

        Assert.Collection(result.Timeline,
            bucket =>
            {
                Assert.Equal(6 * 188 * 8, bucket.TotalBitrate);
                Assert.Equal((184 + 84) * 8, bucket.AvPayloadBitrate);
            },
            bucket =>
            {
                Assert.Equal(6 * 188 * 8, bucket.TotalBitrate);
                Assert.Equal((184 * 2 + 84) * 8, bucket.AvPayloadBitrate);
            },
            bucket =>
            {
                Assert.Equal(6 * 188 * 8, bucket.TotalBitrate);
                Assert.Equal(184 * 8, bucket.AvPayloadBitrate);
            });
    }

    [Fact]
    public async Task PtsBeforeFirstTimelinePcrDoesNotCreateEstimatedTimeline()
    {
        const int pmtPid = 0x0100;
        const int videoPid = 0x0101;
        var packets = new[]
        {
            CreatePsiPacket(0x0000, 0, BuildPatSection(pmtPid)),
            CreatePsiPacket(pmtPid, 0, BuildPmtSection(videoPid)),
            CreatePesPacket(videoPid, 0, 200_000),
            CreatePacket(videoPid, 1, pcrBase: 199_000),
            CreatePacket(videoPid, 2, pcrBase: 199_300),
            CreatePacket(videoPid, 3, pcrBase: 199_600),
            CreatePacket(videoPid, 4, pcrBase: 199_900),
            CreatePacket(videoPid, 5, pcrBase: 200_200)
        };

        var result = await AnalyzeAsync(packets);

        Assert.Equal(videoPid, result.TimelineReferencePcrPid);
        Assert.False(result.TimelineUsesEstimatedClock);
        Assert.Equal(0, Count(result, TsCheckEventType.PcrBackward));
        Assert.Equal(0, Count(result, TsCheckEventType.PcrJump));
    }

    [Fact]
    public async Task IsolatedPcrSchedulingOutlierDoesNotCreateTimelineRepairCandidate()
    {
        var packets = new List<byte[]>();
        const int pid = 0x0101;
        var continuity = 0;
        for (var sample = 0; sample < 80; sample++)
        {
            var packetIndex = sample * 100;
            while (packets.Count < packetIndex)
                packets.Add(CreatePacket(pid, continuity++ & 0x0F));

            // 模拟 HLS 分片拼接边界：单次 PCR 采样间隔不均匀，但 PCR 时钟本身连续。
            var pcr = sample * 90_000L;
            packets.Add(CreatePacket(pid, continuity++ & 0x0F, pcrBase: pcr));
        }

        var result = await AnalyzeAsync(packets);

        Assert.False(result.TimelineHasRepairCandidate);
    }

    [Fact]
    public async Task LargePcrJumpKeepsTimelineRepairCandidate()
    {
        var packets = new List<byte[]>();
        const int pid = 0x0101;
        for (var sample = 0; sample < 12; sample++)
        {
            var pcr = sample == 6 ? 6 * 30_000L + 120_000L : sample * 30_000L;
            packets.Add(CreatePacket(pid, sample & 0x0F, pcrBase: pcr));
            for (var filler = 0; filler < 9; filler++)
                packets.Add(CreatePacket(pid, (sample * 10 + filler + 1) & 0x0F));
        }

        var result = await AnalyzeAsync(packets);

        Assert.True(result.TimelineHasRepairCandidate);
    }

    [Theory]
    [InlineData(1_800)]
    [InlineData(3_600)]
    public async Task VariableBitrateWithStablePcrDoesNotCreateTimelineRepairCandidate(long interval90k)
    {
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0, 0, BuildPatSection(0x0100)),
            CreatePsiPacket(0x0100, 0, BuildPmtSection(0x0101))
        };
        var continuity = 0;
        for (var sample = 0; sample < 100; sample++)
        {
            packets.Add(CreatePacket(0x0101, continuity++ & 15,
                pcrBase: sample * interval90k + (interval90k == 3_600 ? sample % 2 : 0)));
            packets.Add(CreatePesPacket(0x0101, continuity++ & 15, sample * interval90k + 9_000));
            var packetCount = sample % 3 == 0 ? 500 : sample % 3 == 1 ? 1 : 10;
            for (var filler = 1; filler < packetCount; filler++)
                packets.Add(CreatePacket(0x0101, continuity++ & 15));
        }

        var result = await AnalyzeAsync(packets);
        Assert.False(result.TimelineHasRepairCandidate);
        Assert.Equal(0, result.ErrorCount);
        Assert.Equal(0, Count(result, TsCheckEventType.PcrGap));
    }

    [Fact]
    public async Task IdenticalPatAndPmtAtSegmentBoundariesDoNotProduceWarnings()
    {
        const int pmtPid = 0x1000;
        var pat = CreatePsiPacket(0, 0, BuildPatSection(pmtPid));
        var pmt = CreatePsiPacket(pmtPid, 0, BuildPmtSection(0x0101));
        var packets = new List<byte[]>();
        for (var index = 0; index < 20; index++)
        {
            packets.Add(pat);
            packets.Add(pmt);
            packets.Add(CreatePesPacket(0x0101, index & 15, index * 3_600L));
        }
        var result = await AnalyzeAsync(packets);
        Assert.Equal(0, Count(result, TsCheckEventType.DuplicatePacket));
        Assert.Equal(0, Count(result, TsCheckEventType.ContinuityGap));
        Assert.Single(result.Programs);
        Assert.True(result.Pids[0].DuplicatePackets > 0);
    }

    [Theory]
    [InlineData(450_000L)]
    [InlineData(22_500L)]
    public async Task MatchingForwardPcrAndDtsGapDoesNotSuggestClockCompression(long gap90k)
    {
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0, 0, BuildPatSection(0x0100)),
            CreatePsiPacket(0x0100, 0, BuildPmtSection(0x0101))
        };
        for (var index = 0; index < 100; index++)
        {
            var pcr = index * 3_600L + (index >= 50 ? gap90k : 0);
            var packet = CreatePacket(0x0101, index & 15, pcrBase: pcr);
            packet[1] |= 0x40;
            var payload = packet.AsSpan(12);
            payload[..9].Clear();
            payload[2] = 1;
            payload[3] = 0xE0;
            payload[6] = 0x80;
            payload[7] = 0xC0;
            payload[8] = 10;
            WritePts(payload.Slice(9, 5), pcr + 10_800);
            WritePts(payload.Slice(14, 5), pcr + 7_200);
            payload[9] = (byte)((payload[9] & 15) | 0x30);
            payload[14] = (byte)((payload[14] & 15) | 0x10);
            packets.Add(packet);
        }

        var result = await AnalyzeAsync(packets);
        Assert.False(result.TimelineHasRepairCandidate);
        Assert.Equal(gap90k > 45_000 ? 1 : 0, Count(result, TsCheckEventType.PcrGap));
    }

    [Fact]
    public async Task TransportLossAtRepairThresholdDoesNotCreateCandidateOrRepairPlan()
    {
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0, 0, BuildPatSection(0x0100)),
            CreatePsiPacket(0x0100, 0, BuildPmtSection(0x0101))
        };
        var continuity = 0;
        for (var index = 0; index < 100; index++)
        {
            if (index == 50)
                continuity += 3;
            var pcr = index * 3_600L + (index >= 50 ? 22_500 : 0);
            packets.Add(CreatePacket(0x0101, continuity++ & 15, pcrBase: pcr));
            packets.Add(CreatePesPacket(0x0101, continuity++ & 15, pcr + 9_000));
        }
        var path = Path.Combine(Path.GetTempPath(), $"ts-threshold-loss-{Guid.NewGuid():N}.ts");
        try
        {
            await File.WriteAllBytesAsync(path, packets.SelectMany(packet => packet).ToArray());
            var check = await new TsStreamAnalyzer().AnalyzeAsync(path);
            var plan = await new TsTimelineRepairService().AnalyzeAsync(path, check);
            Assert.Equal(1, Count(check, TsCheckEventType.ContinuityGap));
            Assert.False(check.TimelineHasRepairCandidate);
            Assert.Empty(plan.Issues);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task MissingPacketsPreserveForwardGapButDoNotHideBackwardClock(bool lossBeforePcr, bool backward)
    {
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0, 0, BuildPatSection(0x0100)),
            CreatePsiPacket(0x0100, 0, BuildPmtSection(0x0101))
        };
        var continuity = 0;
        for (var index = 0; index < 100; index++)
        {
            if (index == 50)
            {
                continuity += 3;
                if (lossBeforePcr)
                    packets.Add(CreatePacket(0x0101, continuity++ & 15));
            }
            var pcr = index * 3_600L + (index >= 50 ? (backward ? -90_000 : 90_000) : 0);
            packets.Add(CreatePacket(0x0101, continuity++ & 15, pcrBase: pcr));
        }

        var result = await AnalyzeAsync(packets);
        Assert.Equal(backward, result.TimelineHasRepairCandidate);
        Assert.Equal(1, Count(result, TsCheckEventType.ContinuityGap));
        Assert.Equal(1, Count(result, backward ? TsCheckEventType.PcrBackward : TsCheckEventType.PcrGap));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LossOnAnotherProgramStreamDoesNotHideLaterClockDamage(bool laterClockDamage)
    {
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0, 0, BuildPatSection(0x0100)),
            CreatePsiPacket(0x0100, 0, BuildPmtSection(0x0101, (0x1B, 0x0101), (0x0F, 0x0102)))
        };
        var audioContinuity = 0;
        for (var index = 0; index < 100; index++)
        {
            if (index == 50)
                audioContinuity += 3;
            packets.Add(CreatePacket(0x0102, audioContinuity++ & 15));
            var pcr = index * 3_600L + (index >= 50 ? 90_000 : 0) +
                      (laterClockDamage && index >= 75 ? 450_000 : 0);
            packets.Add(CreatePacket(0x0101, index & 15, pcrBase: pcr));
        }

        var result = await AnalyzeAsync(packets);
        Assert.Equal(laterClockDamage, result.TimelineHasRepairCandidate);
        Assert.Equal(1, Count(result, TsCheckEventType.ContinuityGap));
        Assert.Equal(laterClockDamage ? 2 : 1, Count(result, TsCheckEventType.PcrGap));
    }

    [Theory]
    [InlineData(false, 450_000L, false)]
    [InlineData(true, 450_000L, false)]
    [InlineData(true, 90_000L, false)]
    [InlineData(true, 22_500L, false)]
    [InlineData(true, 90_000L, true)]
    public async Task MultiSourceReferenceKeepsLossGapWithSeparatePcrAndPesPackets(
        bool independentPcrPid, long gap90k, bool lossBeforePcr)
    {
        var pcrPid = independentPcrPid ? 0x0102 : 0x0101;
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0, 0, BuildPatSection(0x0100)),
            CreatePsiPacket(0x0100, 0, BuildPmtSection(pcrPid, (0x1B, 0x0101)))
        };
        var continuity = 0;
        for (var index = 0; index < 100; index++)
        {
            if (index == 50)
            {
                continuity += 3;
                if (lossBeforePcr)
                    packets.Add(CreatePacket(pcrPid, continuity++ & 15));
            }
            var pcr = index * 3_600L + (index >= 50 ? gap90k : 0);
            packets.Add(CreatePacket(pcrPid, continuity++ & 15, pcrBase: pcr));
            packets.Add(CreatePesPacket(0x0101, independentPcrPid ? index & 15 : continuity++ & 15, pcr + 9_000));
        }
        var referencePath = Path.Combine(Path.GetTempPath(), $"ts-reference-loss-{Guid.NewGuid():N}.ts");
        var donorPath = Path.Combine(Path.GetTempPath(), $"ts-donor-loss-{Guid.NewGuid():N}.ts");
        try
        {
            await File.WriteAllBytesAsync(referencePath, packets.SelectMany(packet => packet).ToArray());
            File.Copy(referencePath, donorPath);
            var result = await new TsMultiSourceRepairService().AnalyzeAsync(
                [referencePath, donorPath], referencePath, normalizeTimeline: true);

            Assert.NotNull(result.ReferenceSource.TimelineAnalysis);
            Assert.Empty(result.ReferenceSource.TimelineAnalysis.Issues);
            Assert.Equal(99 * 3_600L + gap90k, Assert.Single(result.Tracks).LastPts90k -
                Assert.Single(result.Tracks).FirstPts90k);
        }
        finally
        {
            File.Delete(referencePath);
            File.Delete(donorPath);
        }
    }

    [Fact]
    public async Task IndependentPcrAdaptationOnlyPacketsDoNotHideActualClockDamage()
    {
        const int pcrPid = 0x0102;
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0, 0, BuildPatSection(0x0100)),
            CreatePsiPacket(0x0100, 0, BuildPmtSection(pcrPid, (0x1B, 0x0101)))
        };
        for (var index = 0; index < 100; index++)
        {
            var beforePcr = CreatePacket(pcrPid, index & 15);
            if (index == 25)
            {
                beforePcr[3] |= 0x20;
                beforePcr[4] = 1;
                beforePcr[5] = 0x80;
            }
            packets.Add(beforePcr);
            var pcr = index * 3_600L + (index >= 25 ? 27_000 : 0) + (index >= 50 ? 450_000 : 0);
            var clockPacket = CreatePacket(pcrPid, index & 15, pcrBase: pcr);
            clockPacket[3] = (byte)(0x20 | (index & 15));
            clockPacket[4] = 183;
            packets.Add(clockPacket);
            packets.Add(CreatePesPacket(0x0101, index & 15, index * 3_600L + 9_000));
        }
        var referencePath = Path.Combine(Path.GetTempPath(), $"ts-adaptation-pcr-{Guid.NewGuid():N}.ts");
        var donorPath = Path.Combine(Path.GetTempPath(), $"ts-adaptation-donor-{Guid.NewGuid():N}.ts");
        try
        {
            await File.WriteAllBytesAsync(referencePath, packets.SelectMany(packet => packet).ToArray());
            File.Copy(referencePath, donorPath);
            var result = await new TsMultiSourceRepairService().AnalyzeAsync(
                [referencePath, donorPath], referencePath, normalizeTimeline: true);

            Assert.NotNull(result.ReferenceSource.TimelineAnalysis);
            Assert.Equal(-5, Assert.Single(result.ReferenceSource.TimelineAnalysis.Issues).CorrectionSeconds);
            Assert.Equal(99 * 3_600L, Assert.Single(result.Tracks).LastPts90k -
                Assert.Single(result.Tracks).FirstPts90k);
        }
        finally
        {
            File.Delete(referencePath);
            File.Delete(donorPath);
        }
    }

    [Fact]
    public async Task RepeatedMediaPayloadStillProducesDuplicateWarning()
    {
        var packet = CreatePacket(0x0101, 0);
        var result = await AnalyzeAsync([packet, packet, packet, packet]);
        Assert.Equal(3, Count(result, TsCheckEventType.DuplicatePacket));
    }

    [Fact]
    public async Task ChangedTableWithSameCounterStillProducesConflictError()
    {
        var first = CreatePsiPacket(0, 0, BuildPatSection(0x1000));
        var changed = CreatePsiPacket(0, 0, BuildPatSection(0x1001));
        var result = await AnalyzeAsync([first, changed, changed, changed]);
        Assert.True(Count(result, TsCheckEventType.ConflictingDuplicate) > 0);
    }

    [Fact]
    public async Task RepeatedInvalidTableIsNotTreatedAsValidRepetition()
    {
        var pat = CreatePsiPacket(0, 0, BuildPatSection(0x1000));
        pat[10] ^= 1;
        var result = await AnalyzeAsync([pat, pat, pat, pat]);
        Assert.True(Count(result, TsCheckEventType.PsiCrcError) > 0);
        Assert.True(Count(result, TsCheckEventType.DuplicatePacket) > 0);
    }

    [Fact]
    public async Task MidGopStartupOffsetDoesNotCreateAvSyncDrift()
    {
        var offsets90k = new[] { -81_000L, -9_000L, -10_800L, -8_100L, -9_900L,
            -9_000L, -10_800L, -8_100L, -9_900L, -9_000L };

        var result = await AnalyzeAsync(CreateAvSyncPackets(offsets90k));

        Assert.Equal(0, Count(result, TsCheckEventType.AvSyncDrift));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SustainedAvOffsetChangeAfterBaselineIsReported(bool audioHasDts)
    {
        var offsets90k = new[] { -9_000L, -9_000L, -9_000L, -9_000L, -9_000L,
            54_000L, 54_000L, 54_000L, 54_000L };

        var packets = CreateAvSyncPackets(offsets90k).ToArray();
        if (audioHasDts)
        {
            var audio = packets.Where(packet => ((packet[1] & 31) << 8 | packet[2]) == 0x0102).ToArray();
            for (var index = 0; index < audio.Length; index++)
            {
                audio[index][11] = 0xC0;
                audio[index][12] = 10;
                audio[index][13] |= 0x30;
                WritePts(audio[index].AsSpan(18, 5), 900_000 + index * 90_000L - 9_000);
                audio[index][18] = (byte)((audio[index][18] & 15) | 0x10);
            }
        }
        var result = await AnalyzeAsync(packets);

        var drift = Assert.Single(result.Events, item => item.Type == TsCheckEventType.AvSyncDrift);
        Assert.Equal(700d, drift.MessageArguments[2]);
    }

    [Fact]
    public async Task AlternatingPtsSamplingOffsetsDoNotCreateDriftWarnings()
    {
        var offsets = Enumerable.Range(0, 40).Select(index => index % 6 < 3 ? 90_000L : -90_000L).ToArray();

        var result = await AnalyzeAsync(CreateAvSyncPackets(offsets));

        Assert.Equal(0, Count(result, TsCheckEventType.AvSyncDrift));
    }

    [Fact]
    public async Task AudioEndingBeforeVideoDoesNotCreateDriftWarnings()
    {
        var offsets = new long[40];

        var result = await AnalyzeAsync(CreateAvSyncPackets(offsets, audioEnd: 20));

        Assert.Equal(0, Count(result, TsCheckEventType.AvSyncDrift));
    }

    [Fact]
    public async Task EachAudioTrackReportsItsOwnDriftAfterTheVideoPidChanges()
    {
        var first = Enumerable.Range(0, 60).Select(index => index >= 36 ? 135_000L : 0).ToArray();
        var second = first.Select(offset => offset == 0 ? 0 : -63_000L).ToArray();

        var result = await AnalyzeAsync(CreateAvSyncPackets(first, videoChangeSample: 20, secondAudioOffsets: second));

        var drifts = result.Events.Where(item => item.Type == TsCheckEventType.AvSyncDrift).OrderBy(item => item.Pid).ToArray();
        Assert.Equal(new[] { 0x0102, 0x0104 }, drifts.Select(item => item.Pid));
        Assert.Equal(new[] { 1500d, -700d }, drifts.Select(item => (double)item.MessageArguments[2]));
        Assert.All(drifts, item => Assert.Equal(1, item.Occurrences));
    }

    [Fact]
    public void MuxBufferDepthChangesDoNotCreateDriftWithContinuousMediaClocks()
    {
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0, 0, BuildPatSection(0x1000)),
            CreatePsiPacket(0x1000, 0, BuildPmtSection(0x0103, (0x1B, 0x0101), (0x0F, 0x0102)))
        };
        var video = 0;
        var audio = 0;
        var pcr = 0;
        for (var second = 0; second < 30; second++)
        {
            // 视频提前到达的帧数发生变化，各轨道自身仍始终每 20 ms 前进。
            var leadFrames = second is >= 10 and < 20 ? 70 : 105;
            while (video < (second + 1) * 50 + leadFrames)
            {
                packets.Add(CreatePesPacket(0x0101, video & 15, 900_000 + video * 1_800L));
                video++;
            }
            while (audio < (second + 1) * 50)
            {
                packets.Add(CreatePesPacket(0x0102, audio & 15, 900_000 + audio * 1_800L, 0xC0));
                audio++;
            }
            for (var quarter = 1; quarter <= 4; quarter++)
                packets.Add(CreatePacket(0x0103, pcr++ & 15,
                    pcrBase: 900_000 + second * 90_000L + quarter * 22_500L));
        }
        var result = AnalyzeInMemory(packets);
        Assert.Equal(0, result.ErrorCount);
        Assert.Equal(0, Count(result, TsCheckEventType.AvSyncDrift));
    }

    [Fact]
    public async Task GradualAudioClockDriftIsStillReported()
    {
        var offsets = Enumerable.Range(0, 40).Select(index => Math.Max(0, index - 9) * 9_000L).ToArray();
        var result = await AnalyzeAsync(CreateAvSyncPackets(offsets));
        Assert.True(Count(result, TsCheckEventType.AvSyncDrift) > 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VideoTimestampShiftIsStillReportedWithTheCorrectDirection(bool shiftDts)
    {
        var packets = CreateAvSyncPackets(new long[30]).ToArray();
        var video = packets.Where(packet => ((packet[1] & 31) << 8 | packet[2]) == 0x0101).ToArray();
        for (var index = 0; index < video.Length; index++)
        {
            var time = 900_000 + index * 90_000L;
            var offset = index >= 10 ? 63_000 : 0;
            video[index][11] = 0xC0;
            video[index][12] = 10;
            WritePts(video[index].AsSpan(13, 5), time + offset);
            video[index][13] |= 0x30;
            WritePts(video[index].AsSpan(18, 5), time + (shiftDts ? offset : 0));
            video[index][18] = (byte)((video[index][18] & 15) | 0x10);
        }
        var result = AnalyzeInMemory(packets);
        var drift = Assert.Single(result.Events, item => item.Type == TsCheckEventType.AvSyncDrift);
        Assert.Equal(-700d, drift.MessageArguments[2]);
    }

    [Fact]
    public async Task InventoryProbeHonorsMinimumBytesAfterCatalogIsStable()
    {
        const int pmtPid = 0x0100;
        const int videoPid = 0x0101;
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0x0000, 0, BuildPatSection(pmtPid)),
            CreatePsiPacket(pmtPid, 0, BuildPmtSection(videoPid))
        };
        for (var index = 0; index < 200; index++)
            packets.Add(CreatePacket(videoPid, index & 0x0F));

        var result = await AnalyzeAsync(packets, new TsStreamAnalyzeOptions
        {
            InventoryOnly = true,
            MinimumBytes = 100L * TsStreamAnalyzer.PacketSize,
            StablePacketCount = 10,
            Features = TsStreamAnalyzeFeatures.None
        });

        Assert.True(result.BytesScanned >= 100L * TsStreamAnalyzer.PacketSize);
        Assert.True(result.PacketCount < packets.Count);
        Assert.All(result.Pids.Values, item => Assert.Equal(0, item.Bitrate));
    }

    [Fact]
    public async Task InventoryProbeCalculatesPidBitratesFromPcrClock()
    {
        const int pmtPid = 0x0100;
        const int videoPid = 0x0101;
        const int audioPid = 0x0102;
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0x0000, 0, BuildPatSection(pmtPid)),
            CreatePsiPacket(pmtPid, 0, BuildPmtSection(
                videoPid, (TsStreamTypes.H264, videoPid), (TsStreamTypes.Mpeg1Audio, audioPid)))
        };
        for (var index = 0; index < 1_000; index++)
        {
            var pid = index % 4 == 3 ? audioPid : videoPid;
            packets.Add(CreatePacket(
                pid, index & 0x0F,
                pcrBase: pid == videoPid && index % 100 == 0 ? index * 90L : null));
        }

        var result = await AnalyzeAsync(packets, new TsStreamAnalyzeOptions
        {
            InventoryOnly = true,
            MinimumBytes = long.MaxValue,
            Features = TsStreamAnalyzeFeatures.Bitrate
        });

        var totalBitrate = result.Pids.Values.Sum(item => item.Bitrate);
        Assert.InRange(totalBitrate, 1_500_000, 1_508_000);
        Assert.InRange(result.Pids[videoPid].Bitrate / result.Pids[audioPid].Bitrate, 2.9, 3.1);
    }

    [Theory]
    [InlineData(0, 0, true, false, false)]
    [InlineData(90_000, 0, true, true, false)]
    [InlineData(90_000, 90_000, true, false, false)]
    [InlineData(90_000, 0, false, false, true)]
    public void TimelineOnlyUsesContinuousDtsToConfirmPcrJumps(
        long pcrJump, long dtsJump, bool includeDts, bool mediaClock, bool unreliable)
    {
        var packets = CreateTimelinePackets(pcrJump, dtsJump, includeDts).ToArray();
        var result = AnalyzeInMemory(packets);
        var withoutTimeline = AnalyzeInMemory(packets, TsStreamAnalyzeFeatures.Default & ~TsStreamAnalyzeFeatures.Timeline);

        Assert.Equal(mediaClock, result.TimelineUsesMediaClock);
        Assert.Equal(unreliable, result.TimelineClockUnreliable);
        var expectedSeconds = 119 * 0.02 + (mediaClock ? dtsJump : pcrJump) * 2 / 90_000.0;
        // PCR 与 DTS 分包到达，切换到媒体估算时允许一个采样周期的相位差。
        if (mediaClock)
            Assert.InRange(result.Timeline[^1].EndSeconds, expectedSeconds - 0.02, expectedSeconds + 0.02);
        else
            Assert.Equal(expectedSeconds, result.Timeline[^1].EndSeconds, 6);
        Assert.Equal(withoutTimeline.ErrorCount, result.ErrorCount);
        Assert.Equal(withoutTimeline.WarningCount, result.WarningCount);
        Assert.Equal(withoutTimeline.Events.Select(item => (item.Type, item.Occurrences)),
            result.Events.Select(item => (item.Type, item.Occurrences)));
        Assert.Equal(packets.Length - 4, result.Timeline.Sum(bucket => bucket.TotalPacketCount), 6);
        if (pcrJump == 0)
        {
            Assert.False(result.TimelineUsesEstimatedClock);
            // 稳定时钟允许包间距变化，重复的 discontinuity 不应把连续曲线切碎。
            Assert.Single(result.Timeline.Select(bucket => bucket.Segment).Distinct());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TimelineDoesNotCompressPcrJumpAcrossDamageOrBackwardDts(bool transportDamage)
    {
        var packets = CreateTimelinePackets(90_000, 0, true).ToArray();
        // 在首次可疑 PCR 之前破坏媒体时钟佐证，避免把真正损坏的边界当作可修正跳变。
        var pesIndex = Enumerable.Range(0, packets.Length).Where(index => packets[index][2] == 0x01 &&
            (packets[index][1] & 0x40) != 0).ElementAt(transportDamage ? 19 : 20);
        if (transportDamage)
            packets[pesIndex][1] |= 0x80;
        else
            WritePts(packets[pesIndex].AsSpan(18, 5), 0);

        var result = AnalyzeInMemory(packets);

        Assert.True(result.TimelineClockUnreliable);
        Assert.True(result.Timeline[^1].EndSeconds > 3.3);
        Assert.Equal(transportDamage ? 1 : 0, Count(result, TsCheckEventType.TransportError));
    }

    [Fact]
    public void TimelineDoesNotUseDtsFromVideoRemovedByPmtUpdate()
    {
        var packets = CreateTimelinePackets(90_000, 0, true).ToList();
        var updateIndex = Enumerable.Range(0, packets.Count).Where(index => packets[index][2] == 0x01 &&
            (packets[index][1] & 0x40) != 0).ElementAt(15);
        packets.Insert(updateIndex, CreatePsiPacket(0x1000, 1,
            BuildPmtSection(0x0103, 1, [(TsStreamTypes.H264, 0x0102)])));

        var result = AnalyzeInMemory(packets);

        Assert.False(result.TimelineUsesMediaClock);
        Assert.True(result.TimelineClockUnreliable);
        Assert.Equal(4.38, result.Timeline[^1].EndSeconds, 6);
    }

    [Fact]
    public void TimelineReportsDamageAfterTheLastPcrWhileUsingMediaClock()
    {
        var packets = CreateTimelinePackets(90_000, 0, true)
            .Append(CreatePacket(0x0101, 8, transportError: true));

        var result = AnalyzeInMemory(packets);

        Assert.True(result.TimelineUsesMediaClock);
        Assert.True(result.TimelineClockUnreliable);
        Assert.Equal(1, Count(result, TsCheckEventType.TransportError));
    }

    [Fact]
    public void TimelineDoesNotUseAnotherProgramsDtsEvenWhenPcrPidIsShared()
    {
        var packets = CreateTimelinePackets(90_000, 0, false).ToList();
        packets[0] = CreatePsiPacket(0, 0, AppendCrc([
            0x00, 0xB0, 0x11, 0x00, 0x01, 0xC1, 0x00, 0x00,
            0x00, 0x01, 0xF0, 0x00, 0x00, 0x02, 0xF0, 0x01
        ]));
        // 第二节目共用 PCR PID，但它的连续 DTS 不能替第一个节目证明时间轴连续。
        var secondPmt = BuildPmtSection(0x0103, (TsStreamTypes.H264, 0x0201));
        secondPmt[4] = 2;
        packets.Insert(2, CreatePsiPacket(0x1001, 0, AppendCrc(secondPmt[..^4])));
        var sample = 0;
        for (var index = 3; index < packets.Count; index++)
        {
            if (packets[index][2] != 0x01 || (packets[index][1] & 0x40) == 0)
                continue;
            var otherPes = CreatePesPacket(0x0201, sample, sample * 1_800L);
            otherPes[11] = 0xC0;
            otherPes[12] = 10;
            otherPes[13] |= 0x10;
            WritePts(otherPes.AsSpan(18, 5), sample++ * 1_800L);
            otherPes[18] = (byte)((otherPes[18] & 0x0F) | 0x10);
            packets.Insert(++index, otherPes);
        }

        var result = AnalyzeInMemory(packets);

        Assert.False(result.TimelineUsesMediaClock);
        Assert.True(result.TimelineClockUnreliable);
        Assert.Equal(4.38, result.Timeline[^1].EndSeconds, 6);
    }

    private static TsCheckResult AnalyzeInMemory(IEnumerable<byte[]> packets,
        TsStreamAnalyzeFeatures features = TsStreamAnalyzeFeatures.Default)
    {
        using var analyzer = new TsStreamAnalyzer();
        analyzer.BeginSession("timeline.ts", new TsStreamAnalyzeOptions { Features = features });
        analyzer.AppendOutput(packets.SelectMany(packet => packet).ToArray());
        return analyzer.CompleteSession();
    }

    private static IEnumerable<byte[]> CreateTimelinePackets(long pcrJump, long dtsJump, bool includeDts)
    {
        const int pcrPid = 0x0103;
        const int videoPid = 0x0101;
        // 从回绕前开始，覆盖 PCR 和 DTS 各自的 33 位回绕展开。
        const long origin = (1L << 33) - 9_000;
        yield return CreatePsiPacket(0, 0, BuildPatSection(0x1000));
        yield return CreatePsiPacket(0x1000, 0, BuildPmtSection(pcrPid, (TsStreamTypes.H264, videoPid)));
        var fillerCounter = 0;
        for (var sample = 0; sample < 120; sample++)
        {
            var jumps = (sample >= 20 ? 1 : 0) + (sample >= 60 ? 1 : 0);
            var timestamp = origin + sample * 1_800L + jumps * dtsJump;
            var pes = CreatePesPacket(videoPid, sample, timestamp);
            if (includeDts)
            {
                pes[11] = 0xC0;
                pes[12] = 10;
                pes[13] |= 0x10;
                WritePts(pes.AsSpan(18, 5), timestamp);
                pes[18] = (byte)((pes[18] & 0x0F) | 0x10);
            }
            yield return pes;
            // 包间距变化模拟 VBR，不依赖恒定包速率判断 PCR 是否异常。
            for (var filler = 0; filler < sample % 7; filler++)
                yield return CreatePacket(0x1FFF, fillerCounter++);
            var pcr = CreatePacket(pcrPid, sample, pcrBase: origin + sample * 1_800L + jumps * pcrJump);
            pcr[5] |= 0x80;
            yield return pcr;
            if (sample < 119)
            {
                // PCR 比 PES 更频繁，确认媒体时钟后需要等待新的 DTS，期间不能丢弃包计数。
                var extraPcr = CreatePacket(pcrPid, sample, pcrBase: origin + sample * 1_800L + jumps * pcrJump + 900);
                extraPcr[3] = 0x20;
                extraPcr[4] = 183;
                extraPcr[5] |= 0x80;
                yield return extraPcr;
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SegmentCounterResetsWithContinuousClocksProduceWarnings(bool incremental)
    {
        var packets = CreateCounterResetSegments(3);
        var bytes = packets.SelectMany(packet => packet).ToArray();
        using var analyzer = new TsStreamAnalyzer();
        analyzer.BeginSession("segments.ts");
        var chunkSize = incremental ? 317 : bytes.Length;
        for (var offset = 0; offset < bytes.Length; offset += chunkSize)
            analyzer.AppendOutput(bytes.AsSpan(offset, Math.Min(chunkSize, bytes.Length - offset)));
        var result = analyzer.CompleteSession();

        Assert.Equal(0, result.ErrorCount);
        Assert.Equal(2, result.WarningCount);
        Assert.Equal(2, Count(result, TsCheckEventType.SegmentContinuityReset));
        Assert.Equal(0, result.Pids[0x0101].ErrorCount);
        Assert.True(result.Pids[0x0102].DuplicatePackets > 0);
        var warning = result.Events.First(item => item.Type == TsCheckEventType.SegmentContinuityReset);
        Assert.Equal(29, warning.StartPacket);
        Assert.Equal(29 * TsStreamAnalyzer.PacketSize, warning.FileOffset);
        Assert.Contains("0x0102: 0→0/1 @#32", (string)warning.MessageArguments[2]);
    }

    /// <summary>
    /// 每段只有一组节目表时，表的计数一直是 0；每段恰好 16 组时自然回到 0。两种情况都看不出表的计数重新开始，
    /// 由音视频轨道的计数跳变判断。
    /// </summary>
    [Theory]
    [InlineData(1, false, false, 1, 0)]
    [InlineData(1, true, false, 1, 0)]
    [InlineData(1, true, true, 0, 0)]
    [InlineData(16, false, false, 1, 0)]
    [InlineData(16, true, false, 1, 0)]
    [InlineData(16, true, true, 0, 0)]
    public void SegmentCounterResetsAreRecognizedWhenTableCountersDoNotJump(int tables, bool videoContinues,
        bool audioContinues, int warnings, int errors)
    {
        var packets = CreateCounterResetSegments(2, tables);
        if (videoContinues)
            EndAtLastCounter(packets, 0x0101);
        if (audioContinues)
            EndAtLastCounter(packets, 0x0102);
        var result = AnalyzeInMemory(packets);
        Assert.Equal(errors, result.ErrorCount);
        Assert.Equal(warnings, result.WarningCount);
        Assert.Equal(warnings, Count(result, TsCheckEventType.SegmentContinuityReset));
    }

    /// <summary>
    /// 合并后的录像会重新编排节目表的计数，音视频的计数也不再从 0 开始。前一个 PES 按声明长度收齐、时间也接得上时，
    /// 仍能确认没有丢包；视频没有声明长度时，由同一处的音频佐证。
    /// </summary>
    [Theory]
    [InlineData(5, 9, true, true)]
    [InlineData(5, 9, false, true)]
    [InlineData(8, 9, true, true)]
    [InlineData(8, 9, false, true)]
    [InlineData(5, 1, true, true)]
    [InlineData(5, 1, false, false)]
    [InlineData(0, 0, false, true)]
    [InlineData(0, 9, false, true)]
    public void RenumberedSegmentCountersAreRecognized(int videoStart, int audioStart, bool videoHasLength,
        bool recognized)
    {
        // 前一段的视频以 7 结束、音频以 0 结束，所以 8 和 1 表示该轨道恰好没有跳变。
        var packets = CreateCounterResetSegments(2);
        ContinueTables(packets);
        ShiftSecondSegment(packets, 0x0101, videoStart);
        ShiftSecondSegment(packets, 0x0102, audioStart);
        if (!videoHasLength)
            ClearVideoLengths(packets);
        var result = AnalyzeInMemory(packets);
        Assert.Equal(recognized ? 0 : 1, result.ErrorCount);
        Assert.Equal(recognized ? 1 : 0, Count(result, TsCheckEventType.SegmentContinuityReset));
        Assert.Equal(recognized ? 1 : 0, result.WarningCount);
    }

    /// <summary>PTS 与 DTS 相同的视频帧可以省略 DTS，边界前后有这种帧时仍能核对时间。</summary>
    [Theory]
    [InlineData(-4)]
    [InlineData(2)]
    public void RenumberedSegmentIsRecognizedBesideVideoWithoutDts(int offset)
    {
        var packets = CreateCounterResetSegments(2);
        ContinueTables(packets);
        ShiftSecondSegment(packets, 0x0101, 5);
        ShiftSecondSegment(packets, 0x0102, 9);
        ClearVideoLengths(packets);
        var boundary = packets.Count / 2;
        var video = packets[boundary + offset];
        Assert.Equal(0x0101, (video[1] & 31) << 8 | video[2]);
        var dts = 900_000 + (offset < 0 ? 7 : 8) * 1_800;
        video[19] = 0x80;
        video[20] = 5;
        WritePts(video.AsSpan(21, 5), dts);
        var result = AnalyzeInMemory(packets);
        Assert.Equal(0, result.ErrorCount);
        Assert.Equal(1, Count(result, TsCheckEventType.SegmentContinuityReset));
    }

    [Theory]
    [InlineData("lost-video")]
    [InlineData("lost-audio")]
    [InlineData("lost-audio-tail")]
    [InlineData("lost-audio-head")]
    [InlineData("audio-without-length")]
    [InlineData("untimed-audio")]
    public void RenumberedSegmentCountersDoNotHideLoss(string damage)
    {
        var packets = CreateCounterResetSegments(2);
        ContinueTables(packets);
        ShiftSecondSegment(packets, 0x0101, 5);
        ShiftSecondSegment(packets, 0x0102, 9);
        ClearVideoLengths(packets);
        var boundary = packets.Count / 2;
        switch (damage)
        {
            case "lost-video":
                packets.RemoveAt(boundary + 2);
                break;
            case "lost-audio":
                packets.RemoveRange(boundary + 3, 2);
                break;
            case "lost-audio-tail":
                packets.RemoveAt(boundary - 1);
                break;
            case "lost-audio-head":
                packets.RemoveAt(boundary + 3);
                break;
            case "audio-without-length":
                packets[boundary - 3][8] = packets[boundary - 3][9] = 0;
                break;
            case "untimed-audio":
                // 没有时间戳的 PES 丢失后，前后时间仍然接得上，所以这条轨道不能证明没有丢包。
                Assert.Equal(0x0102, (packets[6][1] & 31) << 8 | packets[6][2]);
                packets[6][11] = 0;
                break;
        }
        var result = AnalyzeInMemory(packets);
        Assert.True(result.ErrorCount > 0);
        Assert.Equal(0, Count(result, TsCheckEventType.SegmentContinuityReset));
    }

    private static void ContinueTables(List<byte[]> packets)
    {
        var counters = new Dictionary<int, int>();
        foreach (var packet in packets)
        {
            var pid = (packet[1] & 31) << 8 | packet[2];
            if (pid is not (0 or 0x1000))
                continue;
            var counter = counters.GetValueOrDefault(pid, 3);
            packet[3] = (byte)((packet[3] & 0xF0) | counter);
            counters[pid] = (counter + 1) & 15;
        }
    }

    private static void ShiftSecondSegment(List<byte[]> packets, int pid, int shift)
    {
        foreach (var packet in packets.Skip(packets.Count / 2))
            if (((packet[1] & 31) << 8 | packet[2]) == pid)
                packet[3] = (byte)((packet[3] & 0xF0) | ((packet[3] + shift) & 15));
    }

    private static void ClearVideoLengths(List<byte[]> packets)
    {
        foreach (var packet in packets)
            if (((packet[1] & 31) << 8 | packet[2]) == 0x0101)
                packet[16] = packet[17] = 0;
    }

    [Theory]
    [InlineData(0x0000)]
    [InlineData(0x1000)]
    public void LostTablePacketIsReportedWhenAllCountersReachZeroTogether(int pid)
    {
        var packets = CreateCounterResetSegments(2, tables: 16);
        EndAtLastCounter(packets, 0x0101);
        EndAtLastCounter(packets, 0x0102);
        packets.RemoveAt(packets.FindLastIndex(packets.Count / 2 - 1,
            packet => ((packet[1] & 31) << 8 | packet[2]) == pid));
        var result = AnalyzeInMemory(packets);
        Assert.Equal(1, result.ErrorCount);
        Assert.Equal(1, Count(result, TsCheckEventType.ContinuityGap));
        Assert.Equal(0, Count(result, TsCheckEventType.SegmentContinuityReset));
    }

    // 让前一段的计数以 15 结束，下一段从 0 开始就是正常递增。
    private static void EndAtLastCounter(List<byte[]> packets, int pid)
    {
        var media = packets.Take(packets.Count / 2)
            .Where(packet => ((packet[1] & 31) << 8 | packet[2]) == pid).ToArray();
        var shift = 15 - (media[^1][3] & 15);
        foreach (var packet in media)
            packet[3] = (byte)((packet[3] & 0xF0) | ((packet[3] + shift) & 15));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void SegmentCounterResetIsRecognizedWhenItsFirstTableIsRepeated(int tables)
    {
        var packets = CreateCounterResetSegments(2, tables);
        var boundary = packets.Count / 2;
        packets.Insert(boundary + 1, packets[boundary].ToArray());
        var result = AnalyzeInMemory(packets);
        Assert.Equal(0, result.ErrorCount);
        Assert.Equal(1, Count(result, TsCheckEventType.SegmentContinuityReset));
    }

    [Theory]
    [InlineData("audio-gap")]
    [InlineData("video-gap")]
    [InlineData("pcr-gap")]
    [InlineData("changed-pmt")]
    [InlineData("truncated-pes")]
    [InlineData("transport-error")]
    [InlineData("counter-gap")]
    [InlineData("continued-pes")]
    public void SegmentResetRecognitionDoesNotHideTransportOrMediaDamage(string damage)
    {
        foreach (var tables in new[] { 1, 2, 16 })
            AssertDamageIsReported(damage, CreateCounterResetSegments(2, tables));
    }

    private static void AssertDamageIsReported(string damage, List<byte[]> packets)
    {
        var boundary = packets.Count / 2;
        var video = packets[boundary + 2];
        var audio = packets[boundary + 3];
        switch (damage)
        {
            case "audio-gap":
                WritePts(audio.AsSpan(13, 5), 900_000 + 9 * 1_920);
                break;
            case "video-gap":
                WritePts(video.AsSpan(26, 5), 900_000 + 9 * 1_800);
                video[26] = (byte)((video[26] & 15) | 0x10);
                break;
            case "pcr-gap":
                TSCutter.Core.TransportStream.Packets.TsTimestampFieldCodec.WritePcrBase(
                    video.AsSpan(6, 5), 900_000 + 9 * 1_800);
                break;
            case "changed-pmt":
                packets[boundary + 1] = CreatePsiPacket(0x1000, 0,
                    BuildPmtSection(0x0101, (0x1B, 0x0101), (0x03, 0x0102)));
                break;
            case "truncated-pes":
                // 模拟上一片音频 PES 的最后一个 TS 包缺失。
                packets.RemoveAt(boundary - 1);
                break;
            case "transport-error":
                video[1] |= 0x80;
                break;
            case "counter-gap":
                packets[boundary + 2] = CreatePacket(0x0101, 5);
                break;
            case "continued-pes":
                // CC 正常回绕的续包也不能被当作新分片的首个 PES。
                var previousVideo = packets.Take(boundary)
                    .Where(packet => ((packet[1] & 31) << 8 | packet[2]) == 0x0101).ToArray();
                foreach (var packet in previousVideo)
                    packet[3] = (byte)((packet[3] & 0xF0) | ((packet[3] + 8) & 15));
                previousVideo[^1][16] = previousVideo[^1][17] = 0;
                // 音频也不声明长度，避免单凭音频确认。
                packets[boundary - 3][8] = packets[boundary - 3][9] = 0;
                packets.InsertRange(boundary + 2,
                    Enumerable.Range(0, 16).Select(counter => CreatePacket(0x0101, counter)));
                break;
        }
        var result = AnalyzeInMemory(packets);
        Assert.True(result.ErrorCount > 0);
        Assert.Equal(0, Count(result, TsCheckEventType.SegmentContinuityReset));
        Assert.True(Count(result, TsCheckEventType.ContinuityGap) +
                    Count(result, TsCheckEventType.ConflictingDuplicate) > 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnconfirmedSegmentResetIsReportedAtEndOrCancellation(bool cancelled)
    {
        var packets = CreateCounterResetSegments(2);
        using var analyzer = new TsStreamAnalyzer();
        analyzer.BeginSession("partial-segment.ts");
        analyzer.AppendOutput(packets.Take(31).SelectMany(packet => packet).ToArray());
        var result = cancelled ? analyzer.AbortSession() : analyzer.CompleteSession();
        Assert.Equal(0, Count(result, TsCheckEventType.SegmentContinuityReset));
        Assert.Equal(2, Count(result, TsCheckEventType.ContinuityGap));
        Assert.Equal(29, result.Events.First(item => item.Type == TsCheckEventType.ContinuityGap).StartPacket);
    }

    [Fact]
    public void SegmentResetCandidateExpiresBeforeLateMediaStarts()
    {
        var packets = CreateCounterResetSegments(2);
        // 不声明 PES 长度，只能凭计数重新开始确认。
        ClearVideoLengths(packets);
        packets[packets.Count / 2 - 3][8] = packets[packets.Count / 2 - 3][9] = 0;
        packets.InsertRange(31, Enumerable.Range(0, 8_193).Select(_ => CreatePacket(0x1FFF, 0)));
        var result = AnalyzeInMemory(packets);
        Assert.True(result.ErrorCount > 0);
        Assert.Equal(0, Count(result, TsCheckEventType.SegmentContinuityReset));
        Assert.True(Count(result, TsCheckEventType.ContinuityGap) >= 2);
    }

    [Fact]
    public void SegmentResetCountsStayConsistentWithoutDetailsAndWithoutSupportingChecks()
    {
        var packets = CreateCounterResetSegments(2);
        var summary = AnalyzeInMemory(packets, TsStreamAnalyzeFeatures.Default & ~TsStreamAnalyzeFeatures.DetailedEvents);
        Assert.Equal(0, summary.ErrorCount);
        Assert.Equal(1, summary.WarningCount);
        Assert.Empty(summary.Events);
        var withoutPesValidation = AnalyzeInMemory(packets,
            TsStreamAnalyzeFeatures.Default & ~TsStreamAnalyzeFeatures.PesSizeValidation);
        Assert.True(withoutPesValidation.ErrorCount > 0);
        Assert.Equal(0, Count(withoutPesValidation, TsCheckEventType.SegmentContinuityReset));
    }

    private static List<byte[]> CreateCounterResetSegments(int count, int tables = 2)
    {
        var packets = new List<byte[]>();
        var pat = BuildPatSection(0x1000);
        var pmt = BuildPmtSection(0x0101, (0x1B, 0x0101), (0x0F, 0x0102));
        for (var segment = 0; segment < count; segment++)
        {
            packets.Add(CreatePsiPacket(0, 0, pat));
            packets.Add(CreatePsiPacket(0x1000, 0, pmt));
            var audioCounter = 0;
            for (var frame = 0; frame < 8; frame++)
            {
                for (var counter = 1; frame == 4 && counter < tables; counter++)
                {
                    packets.Add(CreatePsiPacket(0, counter, pat));
                    packets.Add(CreatePsiPacket(0x1000, counter, pmt));
                }
                var index = segment * 8 + frame;
                var dts = 900_000 + index * 1_800;
                var video = CreatePacket(0x0101, frame, pcrBase: dts);
                video[1] |= 0x40;
                var payload = video.AsSpan(12);
                CreatePesPacket(0x0101, frame, dts + 3_600).AsSpan(4, payload.Length).CopyTo(payload);
                var declared = payload.Length - 6;
                payload[4] = (byte)(declared >> 8);
                payload[5] = (byte)declared;
                payload[7] = 0xC0;
                payload[8] = 10;
                WritePts(payload.Slice(9, 5), dts + 3_600);
                payload[9] |= 0x30;
                WritePts(payload.Slice(14, 5), dts);
                payload[14] = (byte)((payload[14] & 15) | 0x10);
                packets.Add(video);

                // 每个音频 PES 两包，末帧三包，使下一片的 CC=0 与前一片末包相同。
                var audioPackets = frame == 7 ? 3 : 2;
                var audio = CreatePesPacket(0x0102, audioCounter++, 900_000 + index * 1_920, 0xC0);
                declared = audioPackets * 184 - 6;
                audio[8] = (byte)(declared >> 8);
                audio[9] = (byte)declared;
                packets.Add(audio);
                for (var continuation = 1; continuation < audioPackets; continuation++)
                    packets.Add(CreatePacket(0x0102, audioCounter++));
            }
        }
        return packets;
    }

    private static int Count(TsCheckResult result, TsCheckEventType type) => result.Events
        .Where(item => item.Type == type)
        .Sum(item => item.Occurrences);

    private static async Task<TsCheckResult> AnalyzeAsync(
        IEnumerable<byte[]> packets, TsStreamAnalyzeOptions? options = null)
    {
        var path = Path.Combine(Path.GetTempPath(), $"ts-check-{Guid.NewGuid():N}.ts");
        try
        {
            await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                foreach (var packet in packets)
                    await stream.WriteAsync(packet);
            }
            return await new TsStreamAnalyzer().AnalyzeAsync(path, options: options);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static IEnumerable<byte[]> CreateAvSyncPackets(IReadOnlyList<long> audioOffsets90k,
        int audioEnd = int.MaxValue, int videoChangeSample = int.MaxValue, IReadOnlyList<long>? secondAudioOffsets = null)
    {
        const int pmtPid = 0x0100;
        const int videoPid = 0x0101;
        const int audioPid = 0x0102;
        const int otherVideoPid = 0x0103;
        const int otherAudioPid = 0x0104;
        const int pcrPid = 0x0105;
        byte[] ProgramTable(int selectedVideo, byte version)
        {
            var streams = new List<(int StreamType, int Pid)> { (0x1B, selectedVideo), (0x03, audioPid) };
            if (secondAudioOffsets is not null)
                streams.Add((0x03, otherAudioPid));
            return BuildPmtSection(pcrPid, version, streams.ToArray());
        }

        yield return CreatePsiPacket(0x0000, 0, BuildPatSection(pmtPid));
        yield return CreatePsiPacket(pmtPid, 0, ProgramTable(videoPid, 0));

        const long startPts90k = 900_000;
        for (var index = 0; index < audioOffsets90k.Count; index++)
        {
            var videoPts = startPts90k + index * 90_000L;
            if (index == videoChangeSample)
                yield return CreatePsiPacket(pmtPid, 1, ProgramTable(otherVideoPid, 1));
            yield return CreatePesPacket(index < videoChangeSample ? videoPid : otherVideoPid,
                index & 0x0F, videoPts, 0xE0);
            if (index < audioEnd)
                yield return CreatePesPacket(audioPid, index & 0x0F, videoPts + audioOffsets90k[index], 0xC0);
            if (secondAudioOffsets is not null)
                yield return CreatePesPacket(otherAudioPid, index & 0x0F, videoPts + secondAudioOffsets[index], 0xC0);
            yield return CreatePacket(pcrPid, index & 0x0F, pcrBase: videoPts);
        }
    }

    private static byte[] CreatePacket(
        int pid,
        int continuityCounter,
        bool transportError = false,
        int adaptationControl = 1,
        long? pcrBase = null)
    {
        var packet = new byte[TsStreamAnalyzer.PacketSize];
        Array.Fill(packet, (byte)0x55);
        packet[0] = 0x47;
        packet[1] = (byte)((transportError ? 0x80 : 0) | ((pid >> 8) & 0x1F));
        packet[2] = (byte)pid;
        packet[3] = (byte)((adaptationControl << 4) | (continuityCounter & 0x0F));
        if (pcrBase is not { } pcr)
            return packet;

        packet[3] = (byte)(0x30 | (continuityCounter & 0x0F));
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

    private static byte[] CreatePsiPacket(int pid, int continuityCounter, byte[] section)
    {
        var packet = CreatePacket(pid, continuityCounter);
        packet[1] |= 0x40;
        packet[4] = 0;
        section.CopyTo(packet.AsSpan(5));
        packet.AsSpan(5 + section.Length).Fill(0xFF);
        return packet;
    }

    private static byte[] CreatePesPacket(
        int pid, int continuityCounter, long pts, byte streamId = 0xE0)
    {
        var packet = CreatePacket(pid, continuityCounter);
        packet[1] |= 0x40;
        var payload = packet.AsSpan(4);
        payload[0] = 0;
        payload[1] = 0;
        payload[2] = 1;
        payload[3] = streamId;
        payload[4] = 0;
        payload[5] = 0;
        payload[6] = 0x80;
        payload[7] = 0x80;
        payload[8] = 5;
        WritePts(payload.Slice(9, 5), pts);
        return packet;
    }

    private static byte[] BuildPatSection(int pmtPid) => AppendCrc([
        0x00, 0xB0, 0x0D, 0x00, 0x01, 0xC1, 0x00, 0x00,
        0x00, 0x01, (byte)(0xE0 | (pmtPid >> 8)), (byte)pmtPid
    ]);

    private static byte[] BuildPmtSection(int pcrPid) => AppendCrc([
        0x02, 0xB0, 0x12, 0x00, 0x01, 0xC1, 0x00, 0x00,
        (byte)(0xE0 | (pcrPid >> 8)), (byte)pcrPid, 0xF0, 0x00,
        0x1B, (byte)(0xE0 | (pcrPid >> 8)), (byte)pcrPid, 0xF0, 0x00
    ]);

    private static byte[] BuildPmtSection(
        int pcrPid,
        params (int StreamType, int Pid)[] streams) => BuildPmtSection(pcrPid, 0, streams);

    private static byte[] BuildPmtSection(int pcrPid, byte version, (int StreamType, int Pid)[] streams)
    {
        var sectionLength = 9 + streams.Length * 5 + 4;
        var section = new List<byte>
        {
            0x02, (byte)(0xB0 | (sectionLength >> 8)), (byte)sectionLength,
            0x00, 0x01, (byte)(0xC1 | version << 1), 0x00, 0x00,
            (byte)(0xE0 | (pcrPid >> 8)), (byte)pcrPid, 0xF0, 0x00
        };
        foreach (var stream in streams)
        {
            section.Add((byte)stream.StreamType);
            section.Add((byte)(0xE0 | (stream.Pid >> 8)));
            section.Add((byte)stream.Pid);
            section.Add(0xF0);
            section.Add(0x00);
        }
        return AppendCrc(section.ToArray());
    }

    private static byte[] AppendCrc(byte[] section)
    {
        uint crc = uint.MaxValue;
        foreach (var value in section)
            crc = UpdateCrc(crc, value);
        return [.. section, (byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc];
    }

    private static uint UpdateCrc(uint crc, byte value)
    {
        crc ^= (uint)value << 24;
        for (var bit = 0; bit < 8; bit++)
            crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
        return crc;
    }

    private static void WritePts(Span<byte> value, long pts)
    {
        value[0] = (byte)(0x21 | (((pts >> 30) & 0x07) << 1));
        value[1] = (byte)(pts >> 22);
        value[2] = (byte)(0x01 | (((pts >> 15) & 0x7F) << 1));
        value[3] = (byte)(pts >> 7);
        value[4] = (byte)(0x01 | ((pts & 0x7F) << 1));
    }
}
