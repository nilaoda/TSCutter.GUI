using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using TSCutter.GUI.Models.TransportStream.Analysis;
using TSCutter.GUI.Models.TransportStream.Repair;
using TSCutter.GUI.Services.TransportStream.Analysis;
using TSCutter.GUI.Services.TransportStream.Processing;
using TSCutter.GUI.Services.TransportStream.Repair;

namespace TSCutter.GUI.Tests.TransportStream.Repair;

public sealed class TsMultiSourceLargeGapRepairTests
{
    [Fact]
    public async Task SparseSubtitleDamageUsesCorrelatedVideoRepairRange()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), $"ts-dense-subtitle-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        var outputPath = Path.Combine(directory, "output.ts");
        try
        {
            await WriteDenseSubtitleDamageStreamAsync(donorPath, damaged: false);
            await WriteDenseSubtitleDamageStreamAsync(referencePath, damaged: true);

            var service = new TsMultiSourceRepairService();
            var analysis = await service.AnalyzeAsync(
                [referencePath, donorPath], referencePath, normalizeTimeline: false);
            Assert.InRange(
                analysis.TimelineEndPts90k - analysis.TimelineStartPts90k,
                1, 10L * 90_000);
            var subtitleTrack = Assert.Single(analysis.Tracks, item =>
                item.ReferencePid == SubtitlePid);
            var subtitleRegion = Assert.Single(subtitleTrack.PesRegions, item =>
                item.Reason == TsRepairPesRegionReason.DenseTransportDamage);
            Assert.Equal(subtitleRegion.ReferenceFirstPts90k,
                subtitleRegion.ReferenceLastPts90k);

            var selectedPids = analysis.Tracks.Select(item => item.ReferencePid).ToHashSet();
            var plan = service.BuildOutputPlan(
                analysis, selectedPids, includeServiceInformation: true);
            var videoReplacement = Assert.Single(plan.Replacements, item =>
                item.TargetPid == VideoPid);
            var subtitleReplacement = Assert.Single(plan.Replacements, item =>
                item.TargetPid == SubtitlePid);
            Assert.Equal(videoReplacement.SourceStartOffset,
                subtitleReplacement.SourceStartOffset);
            Assert.Equal(videoReplacement.SourceEndOffset,
                subtitleReplacement.SourceEndOffset);
            Assert.True(subtitleReplacement.PacketCount > 1);

            var result = await service.OutputAsync(plan, outputPath);
            Assert.Equal(0, result.RemainingErrorCount);
            var verification = await new TsStreamAnalyzer().AnalyzeAsync(outputPath);
            Assert.Equal(0, verification.ErrorCount);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // 测试清理失败不覆盖核心修复断言。
            }
        }
    }

    [Fact]
    public async Task DenseContinuityDamageIsPromotedToBoundedRegionReplacement()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), $"ts-dense-damage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        var outputPath = Path.Combine(directory, "output.ts");
        try
        {
            await WriteDenseDamageStreamAsync(donorPath, damaged: false);
            await WriteDenseDamageStreamAsync(referencePath, damaged: true);

            var service = new TsMultiSourceRepairService();
            var analysis = await service.AnalyzeAsync(
                [referencePath, donorPath], referencePath, normalizeTimeline: false);
            var track = Assert.Single(analysis.Tracks);
            var region = Assert.Single(track.PesRegions, item =>
                item.Reason == TsRepairPesRegionReason.DenseTransportDamage);
            Assert.True(region.MismatchCount >= 3);
            Assert.NotEmpty(region.Candidates);

            var plan = service.BuildOutputPlan(
                analysis, new HashSet<int> { VideoPid }, includeServiceInformation: true);
            Assert.Single(plan.Replacements);
            Assert.Empty(plan.Insertions);

            var result = await service.OutputAsync(plan, outputPath);
            Assert.Equal(0, result.RemainingErrorCount);
            var verification = await new TsStreamAnalyzer().AnalyzeAsync(outputPath);
            Assert.Equal(0, verification.Pids[VideoPid].ContinuityErrors);
            Assert.DoesNotContain(verification.Events, item =>
                item.Pid == VideoPid && item.Severity == TsCheckSeverity.Error);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // 测试清理失败不覆盖核心修复断言。
            }
        }
    }

    [Fact]
    public void DenseCandidateSelectionRequiresMatchingDonorPid()
    {
        const string sourcePath = "donor.ts";
        var region = new TsRepairPesRegion
        {
            ReferencePid = VideoPid,
            ReferenceStartOffset = 100,
            ReferenceEndOffset = 200,
            ReferenceStartContinuityCounter = 0,
            ReferencePacketCount = 1,
            ReferenceFirstPts90k = 0,
            ReferenceLastPts90k = 3_600,
            ReferencePts90k = [0, 3_600],
            MismatchCount = 3,
            Reason = TsRepairPesRegionReason.DenseTransportDamage,
            BeforeAnchor = [],
            ReferenceSignatures = [],
            AfterAnchor = []
        };
        region.Candidates.Add(new TsRepairPesRegionCandidate
        {
            SourcePath = sourcePath,
            SourcePid = AudioPid1,
            SourceStartOffset = 1_000,
            SourceEndOffset = 2_000,
            PacketCount = 1,
            TimestampOffset90k = 0,
            ElementaryLength = 0,
            FingerprintMatches = 10
        });
        var expected = new TsRepairPesRegionCandidate
        {
            SourcePath = sourcePath,
            SourcePid = AudioPid2,
            SourceStartOffset = 3_000,
            SourceEndOffset = 4_000,
            PacketCount = 1,
            TimestampOffset90k = 90_000,
            ElementaryLength = 0,
            FingerprintMatches = 1
        };
        region.Candidates.Add(expected);
        var match = new TsRepairTrackMatch
        {
            SourcePath = sourcePath,
            SourcePid = AudioPid2,
            TimestampOffset90k = 0
        };

        var selected = TsMultiSourceRepairService.SelectDenseCandidate(
            region, match, sourcePath);

        Assert.Same(expected, selected);
    }

    [Fact]
    public void PesRegionCandidateStopsAtPacketLimitWhenPtsIsMissing()
    {
        var region = new TsRepairPesRegion
        {
            ReferencePid = VideoPid,
            ReferenceStartOffset = 0,
            ReferenceEndOffset = TsStreamAnalyzer.PacketSize,
            ReferenceStartContinuityCounter = 0,
            ReferencePacketCount = 1,
            ReferenceFirstPts90k = 0,
            ReferenceLastPts90k = 3_600,
            ReferencePts90k = [0, 3_600],
            MismatchCount = 1,
            Reason = TsRepairPesRegionReason.PesSizeMismatch,
            BeforeAnchor = [],
            ReferenceSignatures = [],
            AfterAnchor = [new TsRepairPesSignature(1, 1)]
        };
        var candidate = new TsMultiSourceRepairService.ActivePesRegionCandidate(region);
        var stoppedAt = -1;
        for (var index = 1; index <= 5_000; index++)
        {
            var pes = new TsMultiSourceRepairService.DonorPesInfo(
                index * TsStreamAnalyzer.PacketSize, 0, long.MinValue)
            {
                EndOffset = (index + 1L) * TsStreamAnalyzer.PacketSize,
                PacketCount = 1,
                IsValid = true,
                Signature = new TsRepairPesSignature((ulong)index, 1)
            };
            if (!candidate.TryAppend(pes, "donor.ts", VideoPid))
                continue;
            stoppedAt = index;
            break;
        }

        Assert.Equal(4_097, stoppedAt);
    }

    [Fact]
    public async Task DirectPacketInsertionRewritesPesTimestampAtPayloadStart()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), $"ts-packet-insertion-timestamp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        var outputPath = Path.Combine(directory, "output.ts");
        try
        {
            await WriteStreamAsync(referencePath, missingStart: -1, missingCount: 0,
                frameCount: 4);
            await File.WriteAllBytesAsync(
                donorPath, CreateVideoPesPacket(VideoPid, 0, 90_000, 100));

            var catalog = await new TsStreamAnalyzer().AnalyzeAsync(referencePath);
            var filter = new TsStreamFilterService();
            var filterPlan = filter.BuildPlan(
                catalog, new HashSet<int> { VideoPid }, includeServiceInformation: false);
            var insertionOffset = 2L * TsStreamAnalyzer.PacketSize;
            var insertion = new TsPacketInsertion
            {
                SourcePath = donorPath,
                SourcePid = VideoPid,
                TargetPid = VideoPid,
                // 插入包后紧接参考源 CC=0 的首包，因此从 15 开始可保持连续。
                StartContinuityCounter = 15,
                SourcePacketOffsets = [0],
                TimestampOffset90k = 9_000,
                PcrTimestampOffset90k = 0
            };

            await filter.FilterWithInsertionsAsync(
                referencePath, outputPath, () => File.Create(outputPath), catalog, filterPlan,
                new Dictionary<long, List<TsPacketInsertion>>
                {
                    [insertionOffset] = [insertion]
                },
                new Dictionary<long, List<TsLargeGapInsertion>>(),
                [], new HashSet<long>(),
                new TsRepairOutputValidator(filterPlan.EffectivePids), null);

            var output = await File.ReadAllBytesAsync(outputPath);
            var insertedPacket = output.AsSpan(
                2 * TsStreamAnalyzer.PacketSize, TsStreamAnalyzer.PacketSize);
            Assert.NotEqual(0, insertedPacket[1] & 0x40);
            Assert.Equal(99_000, ReadPts(insertedPacket.Slice(13, 5)));
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // 测试清理失败不覆盖核心修复断言。
            }
        }
    }

    [Fact]
    public async Task DenseAudioVideoReplacementPreservesDonorPacketInterleaving()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), $"ts-interleaved-replacement-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        var outputPath = Path.Combine(directory, "output.ts");
        try
        {
            await WritePacketsAsync(referencePath,
            [
                CreatePsiPacket(0x0000, 0, BuildPatSection(PmtPid)),
                CreatePsiPacket(PmtPid, 0, BuildPmtSection(
                    VideoPid, (0x1B, VideoPid), (0x03, AudioPid1))),
                CreatePesPacket(VideoPid, 0, 0, 0, 0xE0),
                CreatePesPacket(AudioPid1, 0, 0, 0, 0xC0),
                // 模拟损坏参考区：各 PID 包位已失去正常的跨轨交织关系。
                CreatePesPacket(VideoPid, 1, 3_600, 1, 0xE0),
                CreatePesPacket(VideoPid, 2, 7_200, 2, 0xE0),
                CreatePesPacket(AudioPid1, 1, 3_600, 1, 0xC0),
                CreatePesPacket(AudioPid1, 2, 7_200, 2, 0xC0),
                CreatePesPacket(VideoPid, 3, 10_800, 3, 0xE0),
                CreatePesPacket(AudioPid1, 3, 10_800, 3, 0xC0)
            ]);
            await WritePacketsAsync(donorPath,
            [
                CreatePesPacket(VideoPid, 0, 3_600, 11, 0xE0),
                CreatePesPacket(AudioPid1, 0, 3_600, 21, 0xC0),
                CreatePesPacket(VideoPid, 1, 7_200, 12, 0xE0),
                CreatePesPacket(AudioPid1, 1, 7_200, 22, 0xC0)
            ]);

            var catalog = await new TsStreamAnalyzer().AnalyzeAsync(referencePath);
            var filter = new TsStreamFilterService();
            var filterPlan = filter.BuildPlan(
                catalog, new HashSet<int> { VideoPid, AudioPid1 },
                includeServiceInformation: false);
            var packetSize = TsStreamAnalyzer.PacketSize;
            var replacements = new TsPacketReplacement[]
            {
                new()
                {
                    SourcePath = donorPath,
                    SourcePid = VideoPid,
                    TargetPid = VideoPid,
                    ReferenceStartOffset = 4L * packetSize,
                    ReferenceEndOffset = 8L * packetSize,
                    StartContinuityCounter = 1,
                    ReferencePacketCount = 2,
                    SourceStartOffset = 0,
                    SourceEndOffset = 4L * packetSize,
                    PacketCount = 2,
                    TimestampOffset90k = 0,
                    PcrTimestampOffset90k = 0,
                    PreserveSourceInterleaving = true
                },
                new()
                {
                    SourcePath = donorPath,
                    SourcePid = AudioPid1,
                    TargetPid = AudioPid1,
                    ReferenceStartOffset = 6L * packetSize,
                    ReferenceEndOffset = 9L * packetSize,
                    StartContinuityCounter = 1,
                    ReferencePacketCount = 2,
                    SourceStartOffset = 0,
                    SourceEndOffset = 4L * packetSize,
                    PacketCount = 2,
                    TimestampOffset90k = 0,
                    PcrTimestampOffset90k = 0,
                    PreserveSourceInterleaving = true
                }
            };

            await filter.FilterWithInsertionsAsync(
                referencePath, outputPath, () => File.Create(outputPath), catalog, filterPlan,
                new Dictionary<long, List<TsPacketInsertion>>(),
                new Dictionary<long, List<TsLargeGapInsertion>>(),
                replacements, new HashSet<long>(),
                new TsRepairOutputValidator(filterPlan.EffectivePids), null);

            var output = await File.ReadAllBytesAsync(outputPath);
            var mediaPids = new List<int>();
            for (var offset = 0; offset < output.Length; offset += packetSize)
            {
                var pid = ((output[offset + 1] & 0x1F) << 8) | output[offset + 2];
                if (pid is VideoPid or AudioPid1)
                    mediaPids.Add(pid);
            }
            Assert.Equal(
                [VideoPid, AudioPid1, VideoPid, AudioPid1,
                    VideoPid, AudioPid1, VideoPid, AudioPid1],
                mediaPids);
            var verification = await new TsStreamAnalyzer().AnalyzeAsync(outputPath);
            Assert.Equal(0, verification.Pids[VideoPid].ContinuityErrors);
            Assert.Equal(0, verification.Pids[AudioPid1].ContinuityErrors);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // 测试清理失败不覆盖核心修复断言。
            }
        }
    }

    [Fact]
    public async Task DuplicateDonorPidFallsBackToIndependentReplacement()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), $"ts-duplicate-donor-pid-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        var outputPath = Path.Combine(directory, "output.ts");
        try
        {
            await WritePacketsAsync(referencePath,
            [
                CreatePsiPacket(0x0000, 0, BuildPatSection(PmtPid)),
                CreatePsiPacket(PmtPid, 0, BuildPmtSection(
                    VideoPid, (0x1B, VideoPid), (0x03, AudioPid1))),
                CreatePesPacket(VideoPid, 0, 0, 0, 0xE0),
                CreatePesPacket(AudioPid1, 0, 0, 0, 0xC0),
                CreatePesPacket(VideoPid, 1, 3_600, 1, 0xE0),
                CreatePesPacket(VideoPid, 2, 7_200, 2, 0xE0),
                CreatePesPacket(AudioPid1, 1, 3_600, 1, 0xC0),
                CreatePesPacket(AudioPid1, 2, 7_200, 2, 0xC0),
                CreatePesPacket(VideoPid, 3, 10_800, 3, 0xE0),
                CreatePesPacket(AudioPid1, 3, 10_800, 3, 0xC0)
            ]);
            await WritePacketsAsync(donorPath,
            [
                CreatePesPacket(VideoPid, 0, 3_600, 11, 0xE0),
                CreatePesPacket(VideoPid, 1, 7_200, 12, 0xE0)
            ]);

            var catalog = await new TsStreamAnalyzer().AnalyzeAsync(referencePath);
            var filter = new TsStreamFilterService();
            var filterPlan = filter.BuildPlan(
                catalog, new HashSet<int> { VideoPid, AudioPid1 },
                includeServiceInformation: false);
            var packetSize = TsStreamAnalyzer.PacketSize;
            var replacements = new TsPacketReplacement[]
            {
                new()
                {
                    SourcePath = donorPath,
                    SourcePid = VideoPid,
                    TargetPid = VideoPid,
                    ReferenceStartOffset = 4L * packetSize,
                    ReferenceEndOffset = 8L * packetSize,
                    StartContinuityCounter = 1,
                    ReferencePacketCount = 2,
                    SourceStartOffset = 0,
                    SourceEndOffset = 2L * packetSize,
                    PacketCount = 2,
                    TimestampOffset90k = 0,
                    PcrTimestampOffset90k = 0,
                    PreserveSourceInterleaving = true
                },
                new()
                {
                    SourcePath = donorPath,
                    SourcePid = VideoPid,
                    TargetPid = AudioPid1,
                    ReferenceStartOffset = 6L * packetSize,
                    ReferenceEndOffset = 9L * packetSize,
                    StartContinuityCounter = 1,
                    ReferencePacketCount = 2,
                    SourceStartOffset = 0,
                    SourceEndOffset = 2L * packetSize,
                    PacketCount = 2,
                    TimestampOffset90k = 0,
                    PcrTimestampOffset90k = 0,
                    PreserveSourceInterleaving = true
                }
            };

            await filter.FilterWithInsertionsAsync(
                referencePath, outputPath, () => File.Create(outputPath), catalog, filterPlan,
                new Dictionary<long, List<TsPacketInsertion>>(),
                new Dictionary<long, List<TsLargeGapInsertion>>(),
                replacements, new HashSet<long>(),
                new TsRepairOutputValidator(filterPlan.EffectivePids), null);

            var verification = await new TsStreamAnalyzer().AnalyzeAsync(outputPath);
            Assert.Equal(0, verification.Pids[VideoPid].ContinuityErrors);
            Assert.Equal(0, verification.Pids[AudioPid1].ContinuityErrors);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // 测试清理失败不覆盖核心修复断言。
            }
        }
    }

    [Fact]
    public async Task MissingPesIntervalCanBeRestoredFromCompleteDonor()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), $"ts-large-gap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        var outputPath = Path.Combine(directory, "output.ts");
        try
        {
            await WriteStreamAsync(donorPath, missingStart: -1, missingCount: 0);
            await WriteStreamAsync(referencePath, missingStart: 40, missingCount: 40);

            var service = new TsMultiSourceRepairService();
            var analysis = await service.AnalyzeAsync(
                [referencePath, donorPath], referencePath, normalizeTimeline: false);

            var largeGap = Assert.Single(analysis.LargeGaps);
            Assert.Empty(largeGap.Candidates);
            await service.MatchLargeGapsAsync(analysis);
            var candidate = Assert.Single(largeGap.Candidates);
            Assert.Single(candidate.Tracks);

            var selectedPids = analysis.Tracks
                .Select(track => track.ReferencePid).ToHashSet();
            var plan = service.BuildOutputPlan(
                analysis, selectedPids, includeServiceInformation: true,
                new HashSet<long> { largeGap.ReferenceInsertOffset });
            var result = await service.OutputAsync(plan, outputPath);

            Assert.Equal(1, result.RepairedLargeGapCount);
            Assert.Equal(0, result.RemainingErrorCount);
            var verification = await new TsStreamAnalyzer().AnalyzeAsync(outputPath);
            Assert.Equal(0, verification.Pids[VideoPid].ContinuityErrors);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // 测试清理失败不覆盖核心修复断言。
            }
        }
    }

    /// <summary>丢失的包数除以 16 余 15 时，缺口后首包的 CC 与缺口前末包相同，但内容不同，不能当作重复包。</summary>
    [Theory]
    [InlineData(63, false)]
    [InlineData(63, true)]
    [InlineData(79, true)]
    public async Task LossThatRepeatsTheCounterIsRepairedAsMissingPackets(int missingCount, bool cutInsidePes)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ts-repeated-counter-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        var outputPath = Path.Combine(directory, "output.ts");
        try
        {
            // 每帧两个包；cutInsidePes 时从一帧的第二个包开始丢失，留下没有声明长度的残帧。
            var donor = CreateTwoPacketFrames(120);
            var missingStart = 80 + (cutInsidePes ? 1 : 0);
            var reference = donor.Where((_, index) => index < missingStart || index >= missingStart + missingCount)
                .ToList();
            Assert.Equal(reference[missingStart - 1][3] & 0x0F, reference[missingStart][3] & 0x0F);
            await WritePacketsAsync(donorPath, [.. CreateTables(), .. donor]);
            await WritePacketsAsync(referencePath, [.. CreateTables(), .. reference]);

            var service = new TsMultiSourceRepairService();
            var analysis = await service.AnalyzeAsync(
                [referencePath, donorPath], referencePath, normalizeTimeline: false);
            Assert.Equal(1, Assert.Single(analysis.Tracks).ContinuityErrorCount);
            var largeGap = Assert.Single(analysis.LargeGaps);
            await service.MatchLargeGapsAsync(analysis);
            Assert.True(largeGap.IsFullyRepairable);

            var plan = service.BuildOutputPlan(
                analysis, new HashSet<int> { VideoPid }, includeServiceInformation: true,
                new HashSet<long> { largeGap.ReferenceInsertOffset });
            var result = await service.OutputAsync(plan, outputPath);

            Assert.Equal(1, result.ReferenceErrorCount);
            Assert.Equal(0, result.RemainingErrorCount);
            Assert.Equal(donor, ReadPidPackets(await File.ReadAllBytesAsync(outputPath), VideoPid));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>丢包从帧中间开始或在帧中间结束时，留下的半帧与补回的内容逐包相接，不重复也不缺少。</summary>
    [Theory]
    [InlineData(80, 61)]
    [InlineData(81, 61)]
    [InlineData(81, 62)]
    [InlineData(80, 65)]
    public async Task LargeGapInsideFramesIsRestoredPacketForPacket(int missingStart, int missingCount)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ts-large-gap-inside-frame-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        var outputPath = Path.Combine(directory, "output.ts");
        try
        {
            var donor = CreateTwoPacketFrames(120);
            await WritePacketsAsync(donorPath, [.. CreateTables(), .. donor]);
            await WritePacketsAsync(referencePath, [.. CreateTables(),
                .. donor.Where((_, index) => index < missingStart || index >= missingStart + missingCount)]);

            var service = new TsMultiSourceRepairService();
            var analysis = await service.AnalyzeAsync(
                [referencePath, donorPath], referencePath, normalizeTimeline: false);
            var largeGap = Assert.Single(analysis.LargeGaps);
            Assert.False(largeGap.IncludesPrecedingDamage);
            await service.MatchLargeGapsAsync(analysis);
            Assert.True(largeGap.IsFullyRepairable);

            var plan = service.BuildOutputPlan(
                analysis, new HashSet<int> { VideoPid }, includeServiceInformation: true,
                new HashSet<long> { largeGap.ReferenceInsertOffset });
            // 同一处缺口只由大段缺口补回，不再另行补包。
            Assert.Equal(0, plan.RepairedGapCount);
            var result = await service.OutputAsync(plan, outputPath);

            Assert.Equal(0, result.RemainingErrorCount);
            Assert.Equal(donor, ReadPidPackets(await File.ReadAllBytesAsync(outputPath), VideoPid));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>辅助源的分包方式不同，对不上丢包处的数据包时，仍按整帧补回。</summary>
    [Fact]
    public async Task LargeGapInsideFramesFallsBackToWholeFramesForDifferentPackets()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ts-large-gap-other-packets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        try
        {
            var original = CreateTwoPacketFrames(120);
            // 只把丢包处前后的几帧重新分包，其余各帧的内容与分包都不变。
            var donor = new List<byte[]>();
            for (var index = 0; index < original.Count; index += 2)
            {
                IEnumerable<byte[]> frame = index / 2 is (>= 37 and <= 40) or (>= 71 and <= 75)
                    ? [original[index], .. SplitPayload(original[index + 1])]
                    : [original[index], original[index + 1]];
                foreach (var packet in frame)
                {
                    var copy = packet.ToArray();
                    copy[3] = (byte)(copy[3] & 0xF0 | donor.Count & 0x0F);
                    donor.Add(copy);
                }
            }
            await WritePacketsAsync(donorPath, [.. CreateTables(), .. donor]);
            await WritePacketsAsync(referencePath, [.. CreateTables(),
                .. original.Where((_, index) => index is < 82 or >= 143)]);

            var service = new TsMultiSourceRepairService();
            var analysis = await service.AnalyzeAsync(
                [referencePath, donorPath], referencePath, normalizeTimeline: false);
            var largeGap = Assert.Single(analysis.LargeGaps);
            Assert.True(Assert.Single(largeGap.Tracks).ReferenceLossOffset >= 0);
            await service.MatchLargeGapsAsync(analysis);

            var candidate = Assert.Single(Assert.Single(largeGap.Candidates).Tracks);
            Assert.False(candidate.EndsAtReferenceLoss);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>静止画面各帧的大部分内容相同，补回的长度仍须按时间对齐，不能停在更早的相同内容处。</summary>
    [Theory]
    [InlineData(403, 300)]
    [InlineData(405, 303)]
    [InlineData(400, 306)]
    [InlineData(403, 307)]
    [InlineData(400, 310)]
    public async Task RepeatedPicturesDoNotShortenTheRestoredRange(int missingStart, int missingCount)
    {
        var packets = CreateStaticFrames(120, (_, part) => (byte)(part * 31));
        await AssertRestoredRangeAsync(packets, missingStart, missingCount, expectedExact: true);
    }

    /// <summary>缺口后是连续相同的填充数据时无法按包定位，改按整帧补回，而不是停在首个填充包。</summary>
    [Fact]
    public async Task IdenticalFillerPacketsAreNotUsedToLocateTheLoss()
    {
        var packets = CreateStaticFrames(120, (_, part) => (byte)(part >= 3 ? 0xAA : part * 31));
        await AssertRestoredRangeAsync(packets, 402, 303, expectedExact: false);
    }

    /// <summary>带 B 帧的视频里，显示时间更晚的帧会排在缺口后首个完整帧之前；按整帧补回时不能到它就停。</summary>
    [Fact]
    public async Task WholeFrameRestoreKeepsLaterPicturesBeforeTheNextFrame()
    {
        var packets = CreateStaticFrames(
            120,
            (_, part) => (byte)(part >= 3 ? 0xAA : part * 31),
            frame => frame % 3 == 0 ? frame + 2 : frame - 1);
        // 缺口从第 39 帧的可定位内容之后开始，止于第 69 帧（P 帧）的填充数据中间，
        // 后面的首个完整帧是显示时间更早的 B 帧。
        await AssertRestoredRangeAsync(packets, 393, 302, expectedExact: false);
    }

    /// <summary>时间戳在缺口之前很远处回绕归零时，仍能按同一时刻找到补回内容的起止位置。</summary>
    [Fact]
    public async Task WrappedTimestampsBeforeTheLossStillLocateIt()
    {
        // 匹配范围会向前多读 8 MB，回绕须在此之外才会使两次扫描展开出不同的时间。
        const int framesBefore = 4_700;
        var packets = CreateStaticFrames(
            framesBefore + 80,
            (_, part) => (byte)(part >= 3 ? 0xAA : part * 31),
            firstPts90k: (1L << 33) - 50 * 3_600L);
        await AssertRestoredRangeAsync(packets, framesBefore * 10 + 2, 303, expectedExact: false);
    }

    /// <summary>
    /// 缺口后是连续相同的填充数据时，少量填充包也能对上包锚点；下一帧的时间不符说明缺失的远不止这些，
    /// 不能补上几个包就当作修好。
    /// </summary>
    [Theory]
    [InlineData(402, 53, false)]
    [InlineData(404, 2, true)]
    public async Task FillerAfterShortLossIsCheckedAgainstTheNextFrame(
        int missingStart, int missingCount, bool expectedRepair)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ts-filler-short-loss-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        try
        {
            var donor = CreateStaticFrames(120, (_, part) => (byte)(part >= 3 ? 0xAA : part * 31));
            await WritePacketsAsync(donorPath, [.. CreateTables(), .. donor]);
            await WritePacketsAsync(referencePath, [.. CreateTables(),
                .. donor.Where((_, index) => index < missingStart || index >= missingStart + missingCount)]);

            var analysis = await new TsMultiSourceRepairService().AnalyzeAsync(
                [referencePath, donorPath], referencePath, normalizeTimeline: false);

            var gap = Assert.Single(Assert.Single(analysis.Tracks, track => track.ReferencePid == VideoPid).Gaps);
            Assert.Empty(analysis.LargeGaps);
            if (expectedRepair)
                Assert.Equal(missingCount, Assert.Single(gap.Candidates).SourcePacketOffsets.Length);
            else
                Assert.Empty(gap.Candidates);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// 音频先受损时，连同缺口前的损坏一起替换；插入点落在视频帧中间，插入点之后被丢弃的那几个视频包也要补回。
    /// </summary>
    [Fact]
    public async Task PrecedingAudioDamageDoesNotDropTheStartedPicture()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ts-preceding-audio-damage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        var outputPath = Path.Combine(directory, "output.ts");
        try
        {
            // 每个视频帧的第 6 个包之后插入一个 3～6 包的音频 PES，音频时间比同位置的视频早。
            // 缺口之后要留出足够多的完整音频 PES，才会确认前面那一个已经受损。
            const int frameCount = 160;
            var video = CreateStaticFrames(
                frameCount, (frame, part) => (byte)(frame * 7 + part * 31), firstPts90k: 5 * 3_600L);
            var donor = new List<byte[]>();
            var audioStarts = new List<int>();
            var audioCount = 0;
            for (var frame = 0; frame < frameCount; frame++)
            {
                donor.AddRange(video.GetRange(frame * 10, 6));
                audioStarts.Add(donor.Count);
                var audioPackets = 3 + frame % 4;
                for (var part = 0; part < audioPackets; part++, audioCount++)
                {
                    var packet = part == 0
                        ? CreatePesPacket(AudioPid1, audioCount & 0x0F, frame * 3_600L, frame, 0xC0)
                        : CreatePacket(AudioPid1, audioCount & 0x0F);
                    if (part == 0)
                        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(8), (ushort)(audioPackets * 184 - 6));
                    else
                        packet.AsSpan(4).Fill((byte)(frame * 11 + part * 37));
                    donor.Add(packet);
                }
                donor.AddRange(video.GetRange(frame * 10 + 6, 4));
            }
            // 音频恰好丢失 160 个包，计数仍然连续，只能从 PES 长度看出它在缺口之前已经受损。
            var missingStart = audioStarts[40] + 1;
            var missingEnd = audioStarts[75] + 5;
            Assert.Equal(160, donor.GetRange(missingStart, missingEnd - missingStart)
                .Count(packet => (((packet[1] & 0x1F) << 8) | packet[2]) == AudioPid1));
            byte[][] tables =
            [
                CreatePsiPacket(0x0000, 0, BuildPatSection(PmtPid)),
                CreatePsiPacket(PmtPid, 0, BuildPmtSection(VideoPid, (0x1B, VideoPid), (0x03, AudioPid1)))
            ];
            await WritePacketsAsync(donorPath, [.. tables, .. donor]);
            await WritePacketsAsync(referencePath, [.. tables,
                .. donor.Where((_, index) => index < missingStart || index >= missingEnd)]);

            var service = new TsMultiSourceRepairService();
            var analysis = await service.AnalyzeAsync(
                [referencePath, donorPath], referencePath, normalizeTimeline: false);
            var largeGap = Assert.Single(analysis.LargeGaps);
            Assert.True(largeGap.IncludesPrecedingDamage);
            await service.MatchLargeGapsAsync(analysis);
            var plan = service.BuildOutputPlan(
                analysis, new HashSet<int> { VideoPid, AudioPid1 }, includeServiceInformation: true,
                new HashSet<long> { largeGap.ReferenceInsertOffset });
            var result = await service.OutputAsync(plan, outputPath);

            var output = await File.ReadAllBytesAsync(outputPath);
            Assert.Equal(0, result.RemainingErrorCount);
            foreach (var pid in new[] { VideoPid, AudioPid1 })
            {
                Assert.Equal(
                    donor.Where(packet => (((packet[1] & 0x1F) << 8) | packet[2]) == pid),
                    ReadPidPackets(output, pid));
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task AssertRestoredRangeAsync(
        List<byte[]> donor, int missingStart, int missingCount, bool expectedExact)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ts-large-gap-repeated-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        var outputPath = Path.Combine(directory, "output.ts");
        try
        {
            await WritePacketsAsync(donorPath, [.. CreateTables(), .. donor]);
            await WritePacketsAsync(referencePath, [.. CreateTables(),
                .. donor.Where((_, index) => index < missingStart || index >= missingStart + missingCount)]);
            var service = new TsMultiSourceRepairService();
            var analysis = await service.AnalyzeAsync(
                [referencePath, donorPath], referencePath, normalizeTimeline: false);
            var largeGap = Assert.Single(analysis.LargeGaps);
            await service.MatchLargeGapsAsync(analysis);
            var candidate = Assert.Single(Assert.Single(largeGap.Candidates).Tracks);

            var plan = service.BuildOutputPlan(
                analysis, new HashSet<int> { VideoPid }, includeServiceInformation: true,
                new HashSet<long> { largeGap.ReferenceInsertOffset });
            await service.OutputAsync(plan, outputPath);

            var output = ReadPidPackets(await File.ReadAllBytesAsync(outputPath), VideoPid);
            if (expectedExact)
            {
                Assert.Equal(missingCount, candidate.SourcePayloadPacketCount);
            }
            else
            {
                Assert.False(candidate.EndsAtReferenceLoss);
                Assert.InRange(candidate.SourcePayloadPacketCount, missingCount, missingCount + 10);
            }
            Assert.Equal(donor, output);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// 缺口两侧的包内容已损坏、计数却正常时，用更外侧的完好包定位，并把坏包一起换掉。
    /// 两侧完好的缺口只补入缺失的包。
    /// </summary>
    [Theory]
    [InlineData(403, 7, 0, 0)]
    [InlineData(403, 7, 1, 0)]
    [InlineData(403, 7, 0, 1)]
    [InlineData(403, 9, 4, 4)]
    [InlineData(401, 7, 1, 0)]
    [InlineData(403, 7, 0, 1, true)]
    [InlineData(403, 7, 2, 1, true)]
    [InlineData(403, 301, 1, 0)]
    [InlineData(401, 301, 1, 1)]
    [InlineData(403, 297, 4, 4)]
    public async Task DamagedPacketsBesideTheLossAreReplacedWithIt(
        int missingStart, int missingCount, int damagedBefore, int damagedAfter, bool includePcrPackets = false)
    {
        var donor = CreateDistinctFrames(700, frameDuration90k: 1_500L);
        var reference = DamageAroundLoss(donor, missingStart, missingCount, damagedBefore, damagedAfter);
        if (includePcrPackets)
        {
            // 只有适配字段的包夹在要换掉的包之间，不能重复或丢失。
            donor.Insert(missingStart + missingCount + 1, CreateAdaptationOnlyPacket(donor[missingStart + missingCount]));
            reference.Insert(missingStart + 1, CreateAdaptationOnlyPacket(donor[missingStart + missingCount]));
        }

        var repaired = await RepairVideoAsync(donor, reference, matchLargeGaps: false);

        Assert.Empty(repaired.Analysis.LargeGaps);
        var candidate = Assert.Single(Assert.Single(Assert.Single(repaired.Analysis.Tracks).Gaps).Candidates);
        Assert.Equal(damagedBefore + damagedAfter == 0 ? 0 : 8, candidate.ReplacedEdgeOffsets.Length);
        Assert.Equal(0, repaired.RemainingErrorCount);
        Assert.Equal(donor.Where(HasPayload), repaired.Output.Where(HasPayload));
        Assert.Equal(donor.Count, repaired.Output.Count);

        static bool HasPayload(byte[] packet) => (packet[3] & 0x10) != 0;
    }

    /// <summary>大段缺口旁的包损坏时同样一起换掉；是否匹配大段缺口都不能多出或少掉画面。</summary>
    [Theory]
    [InlineData(403, 407, 1, 0)]
    [InlineData(403, 409, 0, 1)]
    [InlineData(401, 411, 1, 1)]
    [InlineData(405, 409, 4, 4)]
    public async Task DamagedPacketsBesideLargeGapAreReplacedWithIt(
        int missingStart, int missingCount, int damagedBefore, int damagedAfter)
    {
        var donor = CreateDistinctFrames(700);
        var reference = DamageAroundLoss(donor, missingStart, missingCount, damagedBefore, damagedAfter);

        var repaired = await RepairVideoAsync(donor, reference, matchLargeGaps: true);

        Assert.Single(repaired.Analysis.LargeGaps);
        Assert.Equal(0, repaired.RemainingErrorCount);
        Assert.Equal(donor, repaired.Output);
    }

    /// <summary>外侧的包在辅助源中不止出现一次时无法确定位置，不能替换任何包，也不能当作修好。</summary>
    [Fact]
    public async Task RepeatedPacketsAreNotUsedToReplaceDamagedEdges()
    {
        var donor = CreateStaticFrames(700, (_, part) => (byte)(part * 31));
        var reference = DamageAroundLoss(donor, 409, 7, damagedBefore: 1, damagedAfter: 0);

        var exception = await Assert.ThrowsAsync<TsRepairException>(
            () => RepairVideoAsync(donor, reference, matchLargeGaps: false));

        Assert.Equal(TsRepairErrorCode.NoImprovement, exception.Code);
    }

    /// <summary>
    /// 辅助源时钟不同时，音频包太少、算不出自己的时间差，要借用同一节目视频轨的时间差，
    /// 补入的音频才能与参考源的时间一致。静音时各个音频 PES 的内容相同，还要选中同一时刻的那一段，
    /// 补入的包数也要正确。辅助源从一个音频 PES 的中间开始，其中的静音没有时间，不能当作缺口所在的位置。
    /// </summary>
    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 3)]
    [InlineData(true, 5)]
    [InlineData(true, 11)]
    [InlineData(true, 11, true)]
    public async Task ShortOrSilentAudioTrackUsesTheVideoClockOffset(
        bool silent, int missingGroups, bool damagedAudio = false)
    {
        const int frameCount = 720;
        const long donorClockOffset90k = 1_234_567L;
        var original = CreateAudioVideoPackets(0);
        var donor = CreateAudioVideoPackets(donorClockOffset90k).Skip(6).ToList();
        byte[][] tables =
        [
            CreatePsiPacket(0x0000, 0, BuildPatSection(PmtPid)),
            CreatePsiPacket(PmtPid, 0, BuildPmtSection(VideoPid, (0x1B, VideoPid), (0x03, AudioPid1)))
        ];
        // 每 4 帧一组，组首的视频帧中间夹着 8 个音频包，共 48 个包；缺口从一组音频的中间到后面某组音频的中间。
        // 缺口前的音频包损坏时，缺口后用来定位的包越过下一个音频 PES 的开头，与更早的静音完全相同。
        const int missingStart = 100 * 48 + 10;
        var missingEnd = (100 + missingGroups) * 48 + (damagedAudio ? 10 : 9);
        var reference = original.Where((_, index) => index < missingStart || index >= missingEnd).ToList();
        if (damagedAudio)
        {
            reference[missingStart - 1] = reference[missingStart - 1].ToArray();
            reference[missingStart - 1].AsSpan(100).Fill(0x5A);
        }

        var repaired = await RepairAsync(
            [.. tables, .. donor], [.. tables, .. reference], [VideoPid, AudioPid1], matchLargeGaps: true);

        Assert.Equal(missingGroups > 6 ? 1 : 0, repaired.Analysis.LargeGaps.Count);
        Assert.Equal(0, repaired.RemainingErrorCount);
        foreach (var pid in new[] { VideoPid, AudioPid1 })
        {
            Assert.Equal(
                original.Where(packet => (((packet[1] & 0x1F) << 8) | packet[2]) == pid),
                ReadPidPackets(repaired.Output, pid));
        }

        List<byte[]> CreateAudioVideoPackets(long clockOffset90k)
        {
            var video = CreateDistinctFrames(frameCount, clockOffset90k);
            var packets = new List<byte[]>();
            for (var frame = 0; frame < frameCount; frame++)
            {
                packets.AddRange(video.GetRange(frame * 10, 5));
                for (var part = 0; frame % 4 == 0 && part < 8; part++)
                {
                    var continuityCounter = frame / 4 * 8 + part & 0x0F;
                    var packet = part == 0
                        ? CreatePesPacket(
                            AudioPid1, continuityCounter, clockOffset90k + frame * 3_600L, frame, 0xC0)
                        : CreatePacket(AudioPid1, continuityCounter);
                    if (part > 0)
                        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(8), silent ? part : frame * 8 + part);
                    packets.Add(packet);
                }
                packets.AddRange(video.GetRange(frame * 10 + 5, 5));
            }
            return packets;
        }
    }

    /// <summary>中间一段静止画面每帧的包相同，只有帧头不同：按时间选中缺口所在的那一帧，丢包较多时也要补齐。</summary>
    [Theory]
    [InlineData(23)]
    [InlineData(313)]
    public async Task RepeatedFramesAreRestoredAtTheirOwnTime(int missingCount)
    {
        var donor = CreateDistinctFrames(900, frameDuration90k: 1_800L);
        for (var index = 4_000; index < 6_000; index++)
        {
            if (index % 10 != 0)
                BinaryPrimitives.WriteInt32BigEndian(donor[index].AsSpan(8), index % 10);
        }
        const int missingStart = 5_005;
        var reference = donor.Where((_, index) => index < missingStart || index >= missingStart + missingCount).ToList();

        var repaired = await RepairVideoAsync(donor, reference, matchLargeGaps: false);

        Assert.Empty(repaired.Analysis.LargeGaps);
        Assert.Equal(0, repaired.RemainingErrorCount);
        Assert.Equal(donor, repaired.Output);
    }

    /// <summary>
    /// 相隔不远的几处大段缺失各补一次，不能把前一处当成后一处之前的损坏再补一遍。音频的复用位置常比画面晚近一秒。
    /// </summary>
    [Fact]
    public async Task NearbyLargeGapsAreEachRestoredOnce()
    {
        var repaired = await AssertAudioVideoRestoredAsync(
            index => index is < 663 or >= 1_104 and < 1_435 or >= 1_878, audioDelayFrames: 22);
        Assert.Equal(2, repaired.LargeGaps.Count);
    }

    /// <summary>
    /// 带 B 帧的视频在大段缺失前后几帧内另有短丢包时，连同两者之间的画面一起替换，每帧只出现一次。
    /// </summary>
    [Theory]
    [InlineData(583, 5)]
    [InlineData(594, 4)]
    [InlineData(1_012, 3)]
    [InlineData(1_037, 6)]
    public async Task ShortLossBesideLargeGapDoesNotRepeatPictures(int shortStart, int shortCount)
    {
        var donor = CreateDistinctFrames(300, displayIndex: frame => frame % 3 == 0 ? frame + 2 : frame - 1);
        var reference = donor.Where((_, index) =>
            (index is < 603 or >= 1_004) && (index < shortStart || index >= shortStart + shortCount)).ToList();

        var repaired = await RepairVideoAsync(donor, reference, matchLargeGaps: true);

        Assert.Equal(0, repaired.RemainingErrorCount);
        Assert.Equal(donor, repaired.Output);
    }

    /// <summary>缺口两侧都在画面边界、辅助源的时间基准又不同时，边界处的包含有时间戳而对不上，要改按整帧定位。</summary>
    [Fact]
    public async Task LargeGapBetweenPicturesIsRestoredFromADonorWithAnotherTimeBase()
    {
        var reference = CreateDistinctFrames(300);
        var donor = CreateDistinctFrames(300, firstPts90k: 9_000_000);
        // 缺口稍早处是连续的填充数据，更外侧的包不能用来定位。
        foreach (var packet in reference.Concat(donor).Where((_, index) => index % 3_000 is > 590 and < 596))
            packet.AsSpan(4).Fill(0xAA);

        var repaired = await RepairVideoAsync(
            donor, reference.Where((_, index) => index is < 600 or >= 1_010).ToList(), matchLargeGaps: true);

        Assert.Equal(0, repaired.RemainingErrorCount);
        Assert.Equal(reference, repaired.Output);
    }

    /// <summary>丢失的包数是 16 的倍数时计数仍然连续，缺口所在的画面也要当作受损来替换。</summary>
    [Theory]
    [InlineData(603, 400)]
    [InlineData(605, 400)]
    [InlineData(605, 416)]
    public async Task LargeGapThatKeepsTheCounterContinuousIsRestored(int missingStart, int missingCount)
    {
        var donor = CreateDistinctFrames(300);
        var reference = donor
            .Where((_, index) => index < missingStart || index >= missingStart + missingCount).ToList();

        var repaired = await RepairVideoAsync(donor, reference, matchLargeGaps: true);

        Assert.Empty(Assert.Single(repaired.Analysis.Tracks).Gaps);
        Assert.Equal(0, repaired.RemainingErrorCount);
        Assert.Equal(donor, repaired.Output);
    }

    /// <summary>各轨道从同一位置补入；音频在大段缺失之前先丢了包时，视频在这段时间的画面也不能少。</summary>
    [Fact]
    public Task EarlierAudioLossDoesNotDropPicturesBeforeTheLargeGap() =>
        // 先只丢第 58 帧的音频，再从第 60 帧中间起全部丢失。
        AssertAudioVideoRestoredAsync(index => index != 58 * 11 + 5 && index is < 663 or >= 1_104);

    /// <summary>每帧依次为 5 个视频包、1 个音频包、5 个视频包；按条件丢包后修复，音视频都须与完整录像一致。</summary>
    private static async Task<TsMultiSourceAnalysisResult> AssertAudioVideoRestoredAsync(
        Func<int, bool> keepPacket, int audioDelayFrames = 0)
    {
        var video = CreateDistinctFrames(300, firstPts90k: audioDelayFrames * 3_600L);
        var donor = new List<byte[]>();
        for (var index = 0; index < video.Count; index++)
        {
            donor.Add(video[index]);
            if (index % 10 == 4)
                donor.Add(CreatePesPacket(AudioPid1, index / 10 & 0x0F, index / 10 * 3_600L, index / 10 + 1000, 0xC0));
        }
        var reference = donor.Where((_, index) => keepPacket(index)).ToList();
        byte[][] tables =
        [
            CreatePsiPacket(0x0000, 0, BuildPatSection(PmtPid)),
            CreatePsiPacket(PmtPid, 0, BuildPmtSection(VideoPid, (0x1B, VideoPid), (0x03, AudioPid1)))
        ];

        var repaired = await RepairAsync(
            [.. tables, .. donor], [.. tables, .. reference], [VideoPid, AudioPid1], matchLargeGaps: true);

        Assert.Equal(0, repaired.RemainingErrorCount);
        Assert.Equal(ReadPidPackets([.. donor.SelectMany(packet => packet)], VideoPid),
            ReadPidPackets(repaired.Output, VideoPid));
        Assert.Equal(ReadPidPackets([.. donor.SelectMany(packet => packet)], AudioPid1),
            ReadPidPackets(repaired.Output, AudioPid1));
        return repaired.Analysis;
    }

    /// <summary>缺口后先出现独立时钟包、画面稍后才开始时，补入内容和之后的时钟都不能被当成时钟异常来校正。</summary>
    [Fact]
    public async Task ClockPacketsRightAfterTheLargeGapDoNotShiftTheRestoredClock()
    {
        var donor = new List<byte[]>();
        foreach (var packet in CreateTwoPacketFrames(300))
        {
            donor.Add(packet);
            // 每帧之后有一个只带时钟的包，时间在两帧之间。
            if (donor.Count % 3 != 2)
                continue;
            var clock = CreateAdaptationOnlyPacket(packet);
            clock[5] = 0x10;
            TsTimestampFieldCodec.WritePcrBase(clock.AsSpan(6, 5), donor.Count / 3 * 3_600L + 1_800);
            donor.Add(clock);
        }
        // 缺口止于第 120 帧的时钟包之前，它后面才是下一帧。
        var reference = donor.Where((_, index) => index is < 180 or >= 120 * 3 + 2).ToList();

        var repaired = await RepairAsync(
            [.. CreateTables(), .. donor], [.. CreateTables(), .. reference], [VideoPid],
            matchLargeGaps: true, repairTimeline: true);

        Assert.Equal(0, repaired.RemainingErrorCount);
        Assert.Equal(donor, ReadPidPackets(repaired.Output, VideoPid));
    }

    /// <summary>不写 DTS 的 B 帧视频，PTS 本就有前有后，相接处的倒退不能当成内容重复。</summary>
    [Fact]
    public void OutputCheckIgnoresUnorderedPresentationTimes()
    {
        var validator = new TsRepairOutputValidator(new HashSet<int> { VideoPid });
        foreach (var (frame, fromReference) in new[] { (3, true), (1, true), (2, true), (6, false), (4, true), (5, true) })
            validator.ObserveTimestamp(CreateVideoPesPacket(VideoPid, 0, frame * 3_600L, frame), fromReference);

        Assert.Equal(0, validator.RepeatedJoinCount);
    }

    /// <summary>补入内容与参考源相接处时间倒退说明内容重复，复检要能发现。</summary>
    [Fact]
    public void OutputCheckFindsRepeatedContentAtTheJoin()
    {
        var validator = new TsRepairOutputValidator(new HashSet<int> { VideoPid });
        foreach (var (frame, fromReference) in new[]
                 { (1, true), (2, true), (3, false), (5, false), (4, true), (5, true) })
        {
            validator.ObserveTimestamp(CreateVideoPesPacket(VideoPid, 0, frame * 3_600L, frame), fromReference);
        }

        Assert.Equal(1, validator.RepeatedJoinCount);
        Assert.Equal(0, validator.TotalErrors);
    }

    /// <summary>每个包的内容都不同；长度足以取得多个指纹样本，算出两份录像的时间差。</summary>
    private static List<byte[]> CreateDistinctFrames(
        int frameCount, long firstPts90k = 0, long frameDuration90k = 3_600L, Func<int, int>? displayIndex = null)
    {
        var packets = CreateStaticFrames(
            frameCount, (_, part) => (byte)(part * 31), displayIndex,
            firstPts90k: firstPts90k, frameDuration90k: frameDuration90k);
        for (var index = 0; index < packets.Count; index++)
        {
            if (index % 10 != 0)
                BinaryPrimitives.WriteInt32BigEndian(packets[index].AsSpan(8), index);
        }
        return packets;
    }

    private static List<byte[]> DamageAroundLoss(
        List<byte[]> donor, int missingStart, int missingCount, int damagedBefore, int damagedAfter)
    {
        var missingEnd = missingStart + missingCount;
        return donor
            .Select((packet, index) =>
                index >= missingStart - damagedBefore && index < missingEnd + damagedAfter
                    ? DamagePayload(packet, index)
                    : packet)
            .Where((_, index) => index < missingStart || index >= missingEnd)
            .ToList();

        static byte[] DamagePayload(byte[] packet, int seed)
        {
            var result = packet.ToArray();
            for (var index = 8; index < result.Length; index++)
                result[index] ^= (byte)(seed * 13 + index * 5 | 1);
            return result;
        }
    }

    /// <summary>沿用前一个包的计数、不含负载的包。</summary>
    private static byte[] CreateAdaptationOnlyPacket(byte[] previousPacket)
    {
        var packet = CreatePacket(VideoPid, previousPacket[3]);
        packet[3] = (byte)(0x20 | (previousPacket[3] & 0x0F));
        packet[4] = 183;
        packet[5] = 0;
        return packet;
    }

    private static async Task<(TsMultiSourceAnalysisResult Analysis, long RemainingErrorCount, List<byte[]> Output)>
        RepairVideoAsync(List<byte[]> donor, List<byte[]> reference, bool matchLargeGaps)
    {
        var repaired = await RepairAsync(
            [.. CreateTables(), .. donor], [.. CreateTables(), .. reference], [VideoPid], matchLargeGaps);
        return (repaired.Analysis, repaired.RemainingErrorCount, ReadPidPackets(repaired.Output, VideoPid));
    }

    private static async Task<(TsMultiSourceAnalysisResult Analysis, long RemainingErrorCount, byte[] Output)>
        RepairAsync(
            List<byte[]> donor, List<byte[]> reference, HashSet<int> pids, bool matchLargeGaps,
            bool repairTimeline = false)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ts-damaged-edges-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        var outputPath = Path.Combine(directory, "output.ts");
        try
        {
            await WritePacketsAsync(donorPath, donor);
            await WritePacketsAsync(referencePath, reference);
            var service = new TsMultiSourceRepairService();
            var analysis = await service.AnalyzeAsync(
                [referencePath, donorPath], referencePath, normalizeTimeline: repairTimeline);
            if (matchLargeGaps)
                await service.MatchLargeGapsAsync(analysis);
            var plan = service.BuildOutputPlan(
                analysis, pids, includeServiceInformation: true,
                analysis.LargeGaps.Select(gap => gap.ReferenceInsertOffset).ToHashSet(),
                repairTimelineOnOutput: repairTimeline);
            var result = await service.OutputAsync(plan, outputPath);
            return (analysis, result.RemainingErrorCount, await File.ReadAllBytesAsync(outputPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>短缺口同样按丢包补回；另一处辅助源也缺失的地方留在复检结果中，不能显示为已修复。</summary>
    [Fact]
    public async Task ShortLossThatRepeatsTheCounterIsFilledAndRemainingLossIsCounted()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ts-repeated-counter-short-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        var outputPath = Path.Combine(directory, "output.ts");
        try
        {
            var original = CreateTwoPacketFrames(120);
            await WritePacketsAsync(donorPath,
                [.. CreateTables(), .. original.Where((_, index) => index is < 161 or >= 176)]);
            await WritePacketsAsync(referencePath,
                [.. CreateTables(), .. original.Where((_, index) => index is (< 61 or >= 76) and (< 161 or >= 176))]);

            var service = new TsMultiSourceRepairService();
            var analysis = await service.AnalyzeAsync(
                [referencePath, donorPath], referencePath, normalizeTimeline: false);
            Assert.Equal(2, Assert.Single(analysis.Tracks).ContinuityErrorCount);
            Assert.Equal(1, analysis.Sources.Single(source => !source.IsReference).ContinuityErrors);

            var plan = service.BuildOutputPlan(
                analysis, new HashSet<int> { VideoPid }, includeServiceInformation: true);
            Assert.Equal(1, plan.RepairedGapCount);
            var result = await service.OutputAsync(plan, outputPath);

            Assert.Equal(2, result.ReferenceErrorCount);
            Assert.Equal(1, result.RemainingErrorCount);
            Assert.Equal(
                ReadPidPackets(await File.ReadAllBytesAsync(donorPath), VideoPid),
                ReadPidPackets(await File.ReadAllBytesAsync(outputPath), VideoPid));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>内容相同的重复包不是丢包；重发时只有适配字段（如 PCR）不同也一样。</summary>
    [Fact]
    public async Task RealDuplicatePacketsAreNotTreatedAsLoss()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ts-real-duplicate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        try
        {
            var original = CreateTwoPacketFrames(120);
            var withDuplicates = original.SelectMany((packet, index) =>
            {
                if (index % 20 != 6)
                    return new[] { packet };
                var duplicate = packet.ToArray();
                // 带 PCR 的包重发时，PCR 可以是新的时间。
                if (index % 40 == 6)
                    duplicate[10] ^= 0x80;
                return [packet, duplicate];
            }).ToArray();
            Assert.Equal(original.Count + 12, withDuplicates.Length);
            await WritePacketsAsync(donorPath, [.. CreateTables(), .. original]);
            await WritePacketsAsync(referencePath, [.. CreateTables(), .. withDuplicates]);

            var analysis = await new TsMultiSourceRepairService().AnalyzeAsync(
                [referencePath, donorPath], referencePath, normalizeTimeline: false);

            var track = Assert.Single(analysis.Tracks);
            Assert.Equal(0, track.ContinuityErrorCount);
            Assert.Empty(track.Gaps);
            Assert.Empty(analysis.LargeGaps);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task LargeGapStartsWithContinuityFromActualWrittenPackets()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), $"ts-large-gap-packetization-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        var outputPath = Path.Combine(directory, "output.ts");
        try
        {
            // 相同 PES 在辅助源中拆成两个 TS 包，使缺口段包数与参考源模 16 不同。
            await WriteStreamAsync(
                donorPath, missingStart: -1, missingCount: 0,
                splitPesStart: 40, splitPesCount: 40);
            await WriteStreamAsync(referencePath, missingStart: 40, missingCount: 40);

            var service = new TsMultiSourceRepairService();
            var analysis = await service.AnalyzeAsync(
                [referencePath, donorPath], referencePath, normalizeTimeline: false);
            var largeGap = Assert.Single(analysis.LargeGaps);
            await service.MatchLargeGapsAsync(analysis);
            Assert.Single(largeGap.Candidates);

            var selectedPids = analysis.Tracks
                .Select(track => track.ReferencePid).ToHashSet();
            var plan = service.BuildOutputPlan(
                analysis, selectedPids, includeServiceInformation: true,
                new HashSet<long> { largeGap.ReferenceInsertOffset });
            var result = await service.OutputAsync(plan, outputPath);

            Assert.Equal(0, result.RemainingErrorCount);
            var verification = await new TsStreamAnalyzer().AnalyzeAsync(outputPath);
            Assert.Equal(0, verification.Pids[VideoPid].ContinuityErrors);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // 测试清理失败不覆盖核心修复断言。
            }
        }
    }

    [Fact]
    public async Task RetainedServiceInformationContinuityIsRealignedAfterLargeGap()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), $"ts-large-gap-si-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        var outputPath = Path.Combine(directory, "output.ts");
        try
        {
            await WriteStreamAsync(
                donorPath, missingStart: -1, missingCount: 0,
                includeServiceInformation: true);
            await WriteStreamAsync(
                referencePath, missingStart: 40, missingCount: 40,
                includeServiceInformation: true);

            var service = new TsMultiSourceRepairService();
            var analysis = await service.AnalyzeAsync(
                [referencePath, donorPath], referencePath, normalizeTimeline: false);
            var largeGap = Assert.Single(analysis.LargeGaps);
            Assert.True(analysis.ReferenceSource.ServiceInformationContinuityErrors > 0);

            await service.MatchLargeGapsAsync(analysis);
            var selectedPids = analysis.Tracks
                .Select(track => track.ReferencePid).ToHashSet();
            var plan = service.BuildOutputPlan(
                analysis, selectedPids, includeServiceInformation: true,
                new HashSet<long> { largeGap.ReferenceInsertOffset });
            var result = await service.OutputAsync(plan, outputPath);

            var verification = await new TsStreamAnalyzer().AnalyzeAsync(outputPath);
            Assert.Equal(0, verification.Pids[0x0011].ContinuityErrors);
            Assert.Equal(0, verification.Pids[VideoPid].ContinuityErrors);
            Assert.Equal(0, result.RemainingErrorCount);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // 测试清理失败不覆盖核心修复断言。
            }
        }
    }

    [Fact]
    public async Task TransportDamageBeforeLargeGapIsReplacedAsSingleIncident()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), $"ts-large-gap-incident-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        var outputPath = Path.Combine(directory, "output.ts");
        try
        {
            await WriteStreamAsync(donorPath, missingStart: -1, missingCount: 0);
            await WriteStreamAsync(
                referencePath, missingStart: 40, missingCount: 40, damagedFrame: 10);

            var service = new TsMultiSourceRepairService();
            var analysis = await service.AnalyzeAsync(
                [referencePath, donorPath], referencePath, normalizeTimeline: false);

            var largeGap = Assert.Single(analysis.LargeGaps);
            Assert.True(largeGap.IncludesPrecedingDamage);
            Assert.True(largeGap.ReferenceMissingStartPts90k <
                        largeGap.ReferenceOriginalMissingStartPts90k);
            await service.MatchLargeGapsAsync(analysis);
            var candidate = Assert.Single(largeGap.Candidates);
            Assert.Single(candidate.Tracks);
            Assert.True(candidate.Tracks[0].SourcePacketCount > 0);

            var selectedPids = analysis.Tracks
                .Select(track => track.ReferencePid).ToHashSet();
            var plan = service.BuildOutputPlan(
                analysis, selectedPids, includeServiceInformation: true,
                new HashSet<long> { largeGap.ReferenceInsertOffset });
            var insertion = Assert.Single(Assert.Single(plan.LargeGapInsertions).Value);
            var trackInsertion = Assert.Single(insertion.Tracks);
            Assert.Empty(plan.Insertions);
            Assert.Empty(plan.Replacements);
            Assert.Equal(largeGap.ReferenceInsertOffset,
                trackInsertion.ReferenceDiscardStartOffset);
            Assert.True(trackInsertion.ReferenceDiscardEndOffset >
                        trackInsertion.ReferenceDiscardStartOffset);

            var result = await service.OutputAsync(plan, outputPath);

            Assert.Equal(1, result.RepairedLargeGapCount);
            Assert.Equal(0, result.RemainingErrorCount);
            var verification = await new TsStreamAnalyzer().AnalyzeAsync(outputPath);
            Assert.Equal(0, verification.ErrorCount);
            Assert.Equal(0, verification.Pids[VideoPid].ContinuityErrors);
            Assert.Equal(0, verification.Pids[VideoPid].TransportErrors);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // 测试清理失败不覆盖核心修复断言。
            }
        }
    }

    [Fact]
    public async Task DamagedDonorStartPesIsRejectedForIncidentReplacement()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), $"ts-large-gap-damaged-donor-start-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        try
        {
            // 两端负载指纹相同，但辅助源候选起始 PES 带 TEI，不能作为整段替换的健康边界。
            await WriteStreamAsync(
                donorPath, missingStart: -1, missingCount: 0, damagedFrame: 11);
            await WriteStreamAsync(
                referencePath, missingStart: 40, missingCount: 40, damagedFrame: 10);

            var service = new TsMultiSourceRepairService();
            var analysis = await service.AnalyzeAsync(
                [referencePath, donorPath], referencePath, normalizeTimeline: false);
            var largeGap = Assert.Single(analysis.LargeGaps);
            Assert.True(largeGap.IncludesPrecedingDamage);

            await service.MatchLargeGapsAsync(analysis);

            Assert.Empty(largeGap.Candidates);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // 测试清理失败不覆盖核心修复断言。
            }
        }
    }

    [Fact]
    public async Task IsolatedEarlierDamageIsNotMergedIntoLargeGap()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), $"ts-large-gap-isolated-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        try
        {
            await WriteStreamAsync(
                donorPath, missingStart: -1, missingCount: 0, frameCount: 300);
            await WriteStreamAsync(
                referencePath, missingStart: 200, missingCount: 40,
                damagedFrame: 10, frameCount: 300);

            var service = new TsMultiSourceRepairService();
            var analysis = await service.AnalyzeAsync(
                [referencePath, donorPath], referencePath, normalizeTimeline: false);

            var largeGap = Assert.Single(analysis.LargeGaps);
            Assert.False(largeGap.IncludesPrecedingDamage);
            Assert.Equal(
                largeGap.ReferenceOriginalMissingStartPts90k,
                largeGap.ReferenceMissingStartPts90k);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // 测试清理失败不覆盖核心修复断言。
            }
        }
    }

    [Fact]
    public async Task CorrelatedMultiTrackDamageCanBridgeLongIntervalBeforeLargeGap()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), $"ts-large-gap-correlated-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        var outputPath = Path.Combine(directory, "output.ts");
        try
        {
            const int frameCount = 1_800;
            const int damagedFrame = 350;
            const int missingStart = 1_500;
            const int missingCount = 100;
            await WriteMultiTrackStreamAsync(
                donorPath, damaged: false, frameCount, missingStart, missingCount,
                damagedFrame, damagedFrame);
            await WriteMultiTrackStreamAsync(
                referencePath, damaged: true, frameCount, missingStart, missingCount,
                damagedFrame, damagedFrame);

            var service = new TsMultiSourceRepairService();
            var analysis = await service.AnalyzeAsync(
                [referencePath, donorPath], referencePath, normalizeTimeline: false);

            var largeGap = Assert.Single(analysis.LargeGaps);
            Assert.True(largeGap.IncludesPrecedingDamage);
            Assert.True(
                largeGap.ReferenceOriginalMissingStartPts90k -
                largeGap.ReferenceMissingStartPts90k > 40L * 90_000);

            await service.MatchLargeGapsAsync(analysis);
            var candidate = Assert.Single(largeGap.Candidates);
            Assert.Equal(3, candidate.Tracks.Count);
            var selectedPids = analysis.Tracks
                .Select(track => track.ReferencePid).ToHashSet();
            var plan = service.BuildOutputPlan(
                analysis, selectedPids, includeServiceInformation: true,
                new HashSet<long> { largeGap.ReferenceInsertOffset });
            var result = await service.OutputAsync(plan, outputPath);

            Assert.Equal(0, result.RemainingErrorCount);
            var verification = await new TsStreamAnalyzer().AnalyzeAsync(outputPath);
            Assert.Equal(0, verification.ErrorCount);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // 测试清理失败不覆盖核心修复断言。
            }
        }
    }

    [Fact]
    public async Task MultiTrackDamageUsesEarliestIncidentBoundaryForWholeProgram()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), $"ts-large-gap-multitrack-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        var outputPath = Path.Combine(directory, "output.ts");
        try
        {
            await WriteMultiTrackStreamAsync(donorPath, damaged: false);
            await WriteMultiTrackStreamAsync(referencePath, damaged: true);

            var service = new TsMultiSourceRepairService();
            var analysis = await service.AnalyzeAsync(
                [referencePath, donorPath], referencePath, normalizeTimeline: false);
            var largeGap = Assert.Single(analysis.LargeGaps);
            Assert.True(largeGap.IncludesPrecedingDamage);
            Assert.Equal(3, largeGap.Tracks.Count);

            await service.MatchLargeGapsAsync(analysis);
            var candidate = Assert.Single(largeGap.Candidates);
            Assert.Equal(3, candidate.Tracks.Count);

            var selectedPids = analysis.Tracks
                .Select(track => track.ReferencePid).ToHashSet();
            var plan = service.BuildOutputPlan(
                analysis, selectedPids, includeServiceInformation: true,
                new HashSet<long> { largeGap.ReferenceInsertOffset });
            var insertion = Assert.Single(Assert.Single(plan.LargeGapInsertions).Value);
            Assert.Equal(3, insertion.Tracks.Count);
            Assert.All(insertion.Tracks, item =>
                Assert.Equal(largeGap.ReferenceInsertOffset, item.ReferenceDiscardStartOffset));
            Assert.Empty(plan.Insertions);
            Assert.Empty(plan.Replacements);

            var result = await service.OutputAsync(plan, outputPath);
            Assert.Equal(0, result.RemainingErrorCount);
            Assert.True(new FileInfo(outputPath).Length > 0);
            var verification = await new TsStreamAnalyzer().AnalyzeAsync(outputPath);
            foreach (var pid in new[] { VideoPid, AudioPid1, AudioPid2 })
            {
                Assert.Equal(0, verification.Pids[pid].ContinuityErrors);
                Assert.Equal(0, verification.Pids[pid].TransportErrors);
            }
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // 测试清理失败不覆盖核心修复断言。
            }
        }
    }

    [Fact]
    public async Task MissingPacketsJustBeforeLargeGapAreRestoredWithIt()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), $"ts-large-gap-adjacent-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        var outputPath = Path.Combine(directory, "output.ts");
        try
        {
            // 第 30、31 帧缺失后不到 2 秒又缺第 80–119 帧，两处合并为同一次故障。
            await WriteFramesAsync(referencePath, 160, frame => frame is not (30 or 31) and not (>= 80 and < 120));
            await WriteFramesAsync(donorPath, 160, _ => true);

            var service = new TsMultiSourceRepairService();
            var analysis = await service.AnalyzeAsync([referencePath, donorPath], referencePath);
            var largeGap = Assert.Single(analysis.LargeGaps);
            Assert.True(largeGap.IncludesPrecedingDamage);
            await service.MatchLargeGapsAsync(analysis);
            Assert.True(largeGap.IsFullyRepairable);

            var plan = service.BuildOutputPlan(
                analysis, analysis.Tracks.Select(track => track.ReferencePid).ToHashSet(),
                includeServiceInformation: true, new HashSet<long> { largeGap.ReferenceInsertOffset },
                repairTimelineOnOutput: true);
            // 前方缺口由大段缺口一并补回，不再另行补包。
            Assert.Equal(0, plan.RepairedGapCount);
            Assert.Equal(1, plan.RepairedLargeGapCount);
            var result = await service.OutputAsync(plan, outputPath);

            Assert.Equal(0, result.RemainingErrorCount);
            var donorVideo = ReadPidPackets(await File.ReadAllBytesAsync(donorPath), VideoPid);
            var outputVideo = ReadPidPackets(await File.ReadAllBytesAsync(outputPath), VideoPid);
            Assert.Equal(Enumerable.Range(0, 160), outputVideo.Select(ReadFrameNumber));
            Assert.Equal(donorVideo.Select(packet => packet[4..]), outputVideo.Select(packet => packet[4..]));
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // 测试清理失败不覆盖核心修复断言。
            }
        }
    }

    [Fact]
    public async Task PartialLargeGapCandidateRestoresTheTracksItCovers()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), $"ts-large-gap-partial-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        var outputPath = Path.Combine(directory, "output.ts");
        try
        {
            // 参考源视频先缺第 30、31 帧，随后视频与音频一起缺第 80–119 帧；辅助源的音频在缺口内
            // 自身也缺一包，只有视频能安全补齐。
            await WriteFramesAsync(referencePath, 160,
                frame => frame is not (30 or 31) and not (>= 80 and < 120),
                frame => frame is not (>= 80 and < 120));
            await WriteFramesAsync(donorPath, 160, _ => true, frame => frame != 100);

            var service = new TsMultiSourceRepairService();
            var analysis = await service.AnalyzeAsync([referencePath, donorPath], referencePath);
            var largeGap = Assert.Single(analysis.LargeGaps);
            Assert.Equal(2, largeGap.Tracks.Count);
            await service.MatchLargeGapsAsync(analysis);
            Assert.True(largeGap.IsPartiallyRepairable);
            Assert.Equal(VideoPid, Assert.Single(Assert.Single(largeGap.Candidates).Tracks).ReferencePid);

            var plan = service.BuildOutputPlan(
                analysis, analysis.Tracks.Select(track => track.ReferencePid).ToHashSet(),
                includeServiceInformation: true, new HashSet<long> { largeGap.ReferenceInsertOffset },
                repairTimelineOnOutput: true);
            Assert.Equal(1, plan.RepairedLargeGapCount);
            Assert.Equal(VideoPid, Assert.Single(Assert.Single(Assert.Single(plan.LargeGapInsertions).Value).Tracks).TargetPid);
            var result = await service.OutputAsync(plan, outputPath);

            Assert.True(result.RemainingErrorCount < result.ReferenceErrorCount);
            var output = await File.ReadAllBytesAsync(outputPath);
            Assert.Equal(Enumerable.Range(0, 160), ReadPidPackets(output, VideoPid).Select(ReadFrameNumber));
            // 未被候选覆盖的音频保持参考源原样：缺口仍在，其余帧顺序不变。
            Assert.Equal(Enumerable.Range(0, 160).Where(frame => frame is < 80 or >= 120),
                ReadPidPackets(output, AudioPid1).Select(packet => ReadFrameNumber(packet) - 1000));
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // 测试清理失败不覆盖核心修复断言。
            }
        }
    }

    [Theory]
    [InlineData(true, 0L)]
    [InlineData(false, 0L)]
    [InlineData(false, 900_000L)]
    public async Task PeriodicAudioLargeGapStartsAtTheReferenceTime(bool videoPacketsMissing, long donorPtsOffset90k)
    {
        var directory = Path.Combine(
            Path.GetTempPath(), $"ts-large-gap-periodic-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var donorPath = Path.Combine(directory, "donor.ts");
        var referencePath = Path.Combine(directory, "reference.ts");
        var outputPath = Path.Combine(directory, "output.ts");
        try
        {
            // 音频每 10 帧重复同一负载，起点 PES 之前的多个同指纹 PES 都在检查范围内。视频第 70、71 帧缺失或第 70 帧
            // 带传输错误，使故障簇从第 70 帧开始，音频轨按起点 PES 指纹定位。辅助源可整体平移 PTS，检验非零源间偏移；
            // 平移后带 PTS 的包负载不同，只用不依赖包负载的传输错误布局。
            Func<int, int> periodic = frame => frame % 10 + 1000;
            await WriteFramesAsync(referencePath, 160,
                frame => !(videoPacketsMissing && frame is 70 or 71) && frame is not (>= 80 and < 120),
                frame => frame is not (>= 80 and < 120), periodic,
                transportErrorVideoFrame: videoPacketsMissing ? -1 : 70);
            await WriteFramesAsync(donorPath, 160, _ => true, _ => true, periodic, donorPtsOffset90k);

            var service = new TsMultiSourceRepairService();
            var analysis = await service.AnalyzeAsync([referencePath, donorPath], referencePath);
            var largeGap = Assert.Single(analysis.LargeGaps);
            Assert.True(largeGap.IncludesPrecedingDamage);
            var audioBoundary = Assert.Single(largeGap.Tracks, item => item.ReferencePid == AudioPid1);
            Assert.NotNull(audioBoundary.ReferenceStartSignature);
            await service.MatchLargeGapsAsync(analysis);
            Assert.True(largeGap.IsFullyRepairable);

            var plan = service.BuildOutputPlan(
                analysis, analysis.Tracks.Select(track => track.ReferencePid).ToHashSet(),
                includeServiceInformation: true, new HashSet<long> { largeGap.ReferenceInsertOffset },
                repairTimelineOnOutput: true);
            await service.OutputAsync(plan, outputPath);

            var output = await File.ReadAllBytesAsync(outputPath);
            Assert.Equal(Enumerable.Range(0, 160), ReadPidPackets(output, VideoPid).Select(ReadFrameNumber));
            // 每帧恰好一个音频包：PTS 依次递增且落在参考时间轴上，负载按原周期排列，没有重复或缺失。
            var audio = ReadPidPackets(output, AudioPid1);
            Assert.Equal(Enumerable.Range(0, 160).Select(frame => frame * 3_600L),
                audio.Select(packet => ReadPts(packet.AsSpan(13, 5))));
            Assert.Equal(Enumerable.Range(0, 160).Select(periodic), audio.Select(ReadFrameNumber));
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // 测试清理失败不覆盖核心修复断言。
            }
        }
    }

    /// <summary>
    /// 每帧一个视频 PES 包，可选每帧一个音频 PES 包（负载序号默认为帧号加 1000，可用 <paramref name="audioContent"/> 指定，
    /// 相同序号得到相同负载）；未保留的帧直接跳过，后续包保留原 CC。<paramref name="ptsOffset90k"/> 平移全部 PTS，
    /// <paramref name="transportErrorVideoFrame"/> 的视频包带传输错误标志。
    /// </summary>
    private static async Task WriteFramesAsync(
        string path, int frameCount, Func<int, bool> keepVideo, Func<int, bool>? keepAudio = null,
        Func<int, int>? audioContent = null, long ptsOffset90k = 0, int transportErrorVideoFrame = -1)
    {
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0x0000, 0, BuildPatSection(PmtPid)),
            CreatePsiPacket(PmtPid, 0, keepAudio is null
                ? BuildPmtSection(VideoPid)
                : BuildPmtSection(VideoPid, (0x1B, VideoPid), (0x03, AudioPid1)))
        };
        for (var frame = 0; frame < frameCount; frame++)
        {
            if (keepVideo(frame))
            {
                var video = CreatePesPacket(VideoPid, frame & 0x0F, frame * 3_600L + ptsOffset90k, frame, 0xE0);
                if (frame == transportErrorVideoFrame)
                    video[1] |= 0x80;
                packets.Add(video);
            }
            if (keepAudio?.Invoke(frame) == true)
            {
                packets.Add(CreatePesPacket(AudioPid1, frame & 0x0F, frame * 3_600L + ptsOffset90k,
                    audioContent?.Invoke(frame) ?? frame + 1000, 0xC0));
            }
        }
        await WritePacketsAsync(path, packets);
    }

    /// <summary>每帧十个包：首包带 PTS 且每帧不同，其余各包的内容只由 <paramref name="content"/> 决定。</summary>
    private static List<byte[]> CreateStaticFrames(
        int frameCount, Func<int, int, byte> content, Func<int, int>? displayIndex = null, long firstPts90k = 0,
        long frameDuration90k = 3_600L)
    {
        var packets = new List<byte[]>();
        for (var frame = 0; frame < frameCount; frame++)
        {
            packets.Add(CreateVideoPesPacket(
                VideoPid, packets.Count & 0x0F,
                (firstPts90k + (displayIndex?.Invoke(frame) ?? frame) * frameDuration90k) & ((1L << 33) - 1), frame));
            for (var part = 1; part < 10; part++)
            {
                var packet = CreatePacket(VideoPid, packets.Count & 0x0F);
                packet.AsSpan(4).Fill(content(frame, part));
                packets.Add(packet);
            }
        }
        return packets;
    }

    /// <summary>把整包负载拆成两个包，用适配字段填满。</summary>
    private static byte[][] SplitPayload(byte[] packet)
    {
        var parts = new[] { packet.AsMemory(4, 100), packet.AsMemory(104) };
        return parts.Select(part =>
        {
            var result = CreatePacket(VideoPid, 0);
            result[3] |= 0x20;
            var adaptationLength = TsStreamAnalyzer.PacketSize - 5 - part.Length;
            result[4] = (byte)adaptationLength;
            result[5] = 0;
            part.Span.CopyTo(result.AsSpan(5 + adaptationLength));
            return result;
        }).ToArray();
    }

    private static byte[][] CreateTables() =>
    [
        CreatePsiPacket(0x0000, 0, BuildPatSection(PmtPid)),
        CreatePsiPacket(PmtPid, 0, BuildPmtSection(VideoPid))
    ];

    /// <summary>每帧两个包、首包带 PCR 的视频，PES 不声明长度。</summary>
    private static List<byte[]> CreateTwoPacketFrames(int frameCount)
    {
        var packets = new List<byte[]>();
        for (var frame = 0; frame < frameCount; frame++)
        {
            var source = CreateVideoPesPacket(VideoPid, 0, frame * 3_600L, frame);
            var first = CreatePacket(VideoPid, packets.Count & 0x0F);
            first[1] |= 0x40;
            first[3] |= 0x20;
            first[4] = 7;
            first[5] = 0x10;
            var pcr = frame * 3_600L;
            first[6] = (byte)(pcr >> 25);
            first[7] = (byte)(pcr >> 17);
            first[8] = (byte)(pcr >> 9);
            first[9] = (byte)(pcr >> 1);
            first[10] = (byte)((pcr & 1) << 7 | 0x7E);
            first[11] = 0;
            source.AsSpan(4, TsStreamAnalyzer.PacketSize - 12).CopyTo(first.AsSpan(12));
            packets.Add(first);
            var second = CreatePacket(VideoPid, packets.Count & 0x0F);
            for (var index = 4; index < second.Length; index++)
                second[index] = (byte)(frame * 29 + index * 3);
            packets.Add(second);
        }
        return packets;
    }

    private static List<byte[]> ReadPidPackets(byte[] data, int pid)
    {
        var packets = new List<byte[]>();
        for (var offset = 0; offset + TsStreamAnalyzer.PacketSize <= data.Length; offset += TsStreamAnalyzer.PacketSize)
        {
            if (((data[offset + 1] & 0x1F) << 8 | data[offset + 2]) == pid)
                packets.Add(data[offset..(offset + TsStreamAnalyzer.PacketSize)]);
        }
        return packets;
    }

    /// <summary>CreatePesPacket 在 PES 头后写入的帧号。</summary>
    private static int ReadFrameNumber(byte[] packet) =>
        BinaryPrimitives.ReadInt32BigEndian(packet.AsSpan(4 + 14, sizeof(int)));

    private const int PmtPid = 0x0100;
    private const int VideoPid = 0x0101;
    private const int AudioPid1 = 0x0102;
    private const int AudioPid2 = 0x0103;
    private const int SubtitlePid = 0x0104;

    private static async Task WritePacketsAsync(string path, IReadOnlyList<byte[]> packets)
    {
        await using var stream = new FileStream(
            path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        foreach (var packet in packets)
            await stream.WriteAsync(packet);
    }

    private static async Task WriteStreamAsync(
        string path,
        int missingStart,
        int missingCount,
        int damagedFrame = -1,
        int frameCount = 120,
        bool includeServiceInformation = false,
        int splitPesStart = -1,
        int splitPesCount = 0)
    {
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0x0000, 0, BuildPatSection(PmtPid)),
            CreatePsiPacket(PmtPid, 0, BuildPmtSection(VideoPid))
        };
        for (var frame = 0; frame < frameCount; frame++)
        {
            if (frame >= missingStart && frame < missingStart + missingCount)
                continue;
            if (includeServiceInformation && frame % 10 == 0)
                packets.Add(CreatePacket(0x0011, frame / 10 & 0x0F));
            var extraPacketsBeforeFrame = splitPesStart < 0
                ? 0
                : Math.Clamp(frame - splitPesStart, 0, splitPesCount);
            var continuityCounter = (frame + extraPacketsBeforeFrame) & 0x0F;
            var packet = CreateVideoPesPacket(
                VideoPid, continuityCounter, frame * 3_600L, frame);
            if (frame == damagedFrame)
                packet[1] |= 0x80;
            if (frame >= splitPesStart && frame < splitPesStart + splitPesCount)
                packets.AddRange(SplitPesPacket(packet, continuityCounter));
            else
                packets.Add(packet);
        }
        await using var stream = new FileStream(
            path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        foreach (var packet in packets)
            await stream.WriteAsync(packet);
    }

    private static async Task WriteDenseDamageStreamAsync(string path, bool damaged)
    {
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0x0000, 0, BuildPatSection(PmtPid)),
            CreatePsiPacket(PmtPid, 0, BuildPmtSection(VideoPid))
        };
        for (var frame = 0; frame < 120; frame++)
        {
            var continuityCounter = frame & 0x0F;
            if (damaged && frame is >= 40 and <= 44)
                continuityCounter = (continuityCounter + frame * 3 + 5) & 0x0F;
            var packet = CreateVideoPesPacket(
                VideoPid, continuityCounter, frame * 3_600L, frame);
            if (frame == 45)
                AddAdaptationField(packet, discontinuity: damaged);
            packets.Add(packet);
        }
        await using var stream = new FileStream(
            path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        foreach (var packet in packets)
            await stream.WriteAsync(packet);
    }

    private static async Task WriteDenseSubtitleDamageStreamAsync(string path, bool damaged)
    {
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0x0000, 0, BuildPatSection(PmtPid)),
            CreatePsiPacket(PmtPid, 0, BuildPmtWithDvbSubtitleSection())
        };
        var subtitleContinuityCounter = 0;
        const long invalidSubtitlePts90k = (1L << 33) - 1;
        for (var frame = 0; frame < 120; frame++)
        {
            var videoContinuityCounter = frame & 0x0F;
            if (damaged && frame is >= 40 and <= 44)
                videoContinuityCounter = (videoContinuityCounter + frame * 3 + 5) & 0x0F;
            var video = CreateVideoPesPacket(
                VideoPid, videoContinuityCounter, frame * 3_600L, frame);
            if (frame == 45)
                AddAdaptationField(video, discontinuity: damaged);
            packets.Add(video);

            if (frame % 10 == 0)
            {
                packets.Add(CreatePesPacket(
                    SubtitlePid, subtitleContinuityCounter++ & 0x0F,
                    invalidSubtitlePts90k, 7, 0xBD));
            }
            if (frame is < 41 or > 44)
                continue;

            var expectedCounter = subtitleContinuityCounter++ & 0x0F;
            var subtitle = CreatePacket(SubtitlePid, expectedCounter);
            if (damaged && frame < 44)
                subtitle[3] = (byte)(0x10 | ((expectedCounter + frame - 38) & 0x0F));
            if (frame == 44)
                AddAdaptationField(subtitle, discontinuity: damaged);
            packets.Add(subtitle);
        }
        await using var stream = new FileStream(
            path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        foreach (var packet in packets)
            await stream.WriteAsync(packet);
    }

    private static async Task WriteMultiTrackStreamAsync(
        string path,
        bool damaged,
        int frameCount = 120,
        int missingStart = 40,
        int missingCount = 40,
        int audioDamagedFrame = 10,
        int videoDamagedFrame = 20)
    {
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0x0000, 0, BuildPatSection(PmtPid)),
            CreatePsiPacket(PmtPid, 0, BuildPmtSection(
                VideoPid, (0x1B, VideoPid), (0x03, AudioPid1), (0x03, AudioPid2)))
        };
        for (var frame = 0; frame < frameCount; frame++)
        {
            if (damaged && frame >= missingStart && frame < missingStart + missingCount)
                continue;
            var video = CreatePesPacket(
                VideoPid, frame & 0x0F, frame * 3_600L, frame, 0xE0);
            var audio1 = CreatePesPacket(
                AudioPid1, frame & 0x0F, frame * 3_600L, frame + 31, 0xC0);
            var audio2 = CreatePesPacket(
                AudioPid2, frame & 0x0F, frame * 3_600L, frame + 67, 0xC0);
            if (damaged && frame == audioDamagedFrame)
            {
                audio1[1] |= 0x80;
                audio2[1] |= 0x80;
            }
            if (damaged && frame == videoDamagedFrame)
                video[1] |= 0x80;
            packets.Add(video);
            packets.Add(audio1);
            packets.Add(audio2);
        }
        await using var stream = new FileStream(
            path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        foreach (var packet in packets)
            await stream.WriteAsync(packet);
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

    private static byte[] CreateVideoPesPacket(
        int pid,
        int continuityCounter,
        long pts90k,
        int frame)
    {
        return CreatePesPacket(pid, continuityCounter, pts90k, frame, 0xE0);
    }

    private static byte[] CreatePesPacket(
        int pid,
        int continuityCounter,
        long pts90k,
        int frame,
        byte streamId)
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
        WritePts(payload.Slice(9, 5), pts90k);
        for (var index = 14; index < payload.Length; index++)
            payload[index] = (byte)(frame * 17 + index);
        BinaryPrimitives.WriteInt32BigEndian(payload.Slice(14, sizeof(int)), frame);
        return packet;
    }

    private static byte[] CreatePacket(int pid, int continuityCounter)
    {
        var packet = new byte[TsStreamAnalyzer.PacketSize];
        Array.Fill(packet, (byte)0xFF);
        packet[0] = 0x47;
        packet[1] = (byte)((pid >> 8) & 0x1F);
        packet[2] = (byte)pid;
        packet[3] = (byte)(0x10 | (continuityCounter & 0x0F));
        return packet;
    }

    private static byte[][] SplitPesPacket(byte[] source, int continuityCounter)
    {
        const int firstPayloadLength = 100;
        var sourcePayload = source.AsSpan(4);
        var first = CreatePacket(VideoPid, continuityCounter);
        var second = CreatePacket(VideoPid, (continuityCounter + 1) & 0x0F);
        WriteAdaptedPayload(first, sourcePayload[..firstPayloadLength], payloadStart: true);
        WriteAdaptedPayload(second, sourcePayload[firstPayloadLength..], payloadStart: false);
        return [first, second];
    }

    private static void WriteAdaptedPayload(byte[] packet, ReadOnlySpan<byte> payload, bool payloadStart)
    {
        if (payloadStart)
            packet[1] |= 0x40;
        packet[3] = (byte)(0x30 | (packet[3] & 0x0F));
        var adaptationLength = 183 - payload.Length;
        packet[4] = (byte)adaptationLength;
        if (adaptationLength > 0)
        {
            packet[5] = 0;
            packet.AsSpan(6, adaptationLength - 1).Fill(0xFF);
        }
        payload.CopyTo(packet.AsSpan(5 + adaptationLength));
    }

    private static void AddAdaptationField(byte[] packet, bool discontinuity)
    {
        // 辅助源和参考源保持相同负载长度；只有参考源在密集故障结束处设置
        // discontinuity_indicator，用于覆盖录制设备主动重置 CC 的真实场景。
        packet.AsSpan(4, 182).CopyTo(packet.AsSpan(6));
        packet[3] = (byte)(0x30 | (packet[3] & 0x0F));
        packet[4] = 1;
        packet[5] = discontinuity ? (byte)0x80 : (byte)0;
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
        params (int StreamType, int Pid)[] streams)
    {
        var sectionLength = 9 + streams.Length * 5 + 4;
        var section = new List<byte>
        {
            0x02, (byte)(0xB0 | (sectionLength >> 8)), (byte)sectionLength,
            0x00, 0x01, 0xC1, 0x00, 0x00,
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

    private static byte[] BuildPmtWithDvbSubtitleSection() => AppendCrc([
        0x02, 0xB0, 0x21, 0x00, 0x01, 0xC1, 0x00, 0x00,
        (byte)(0xE0 | (VideoPid >> 8)), (byte)(VideoPid & 0xFF), 0xF0, 0x00,
        0x1B, (byte)(0xE0 | (VideoPid >> 8)), (byte)(VideoPid & 0xFF), 0xF0, 0x00,
        0x06, (byte)(0xE0 | (SubtitlePid >> 8)), (byte)(SubtitlePid & 0xFF), 0xF0, 0x0A,
        0x59, 0x08, (byte)'e', (byte)'n', (byte)'g', 0x10,
        0x00, 0x01, 0x00, 0x01
    ]);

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

    private static long ReadPts(ReadOnlySpan<byte> value) =>
        ((long)(value[0] & 0x0E) << 29) |
        ((long)value[1] << 22) |
        ((long)(value[2] & 0xFE) << 14) |
        ((long)value[3] << 7) |
        ((long)value[4] >> 1);
}
