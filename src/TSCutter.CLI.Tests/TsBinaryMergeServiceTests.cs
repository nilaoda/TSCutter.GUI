using System.Buffers.Binary;
using Xunit;
using TSCutter.Core.TransportStream.Processing;
using TSCutter.Core.TransportStream.Analysis;

namespace TSCutter.CLI.Tests;

public sealed class TsBinaryMergeServiceTests
{
    private const int PacketSize = TsStreamAnalyzer.PacketSize;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectCcChoicePreservesPayloadAndInternalCounterGaps(bool joinCc)
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var first = Path.Combine(directory, "live.ts");
            var second = Path.Combine(directory, "replay.ts");
            var output = Path.Combine(directory, "out.ts");
            var before = CreatePackets(3, 5);
            var after = CreatePackets(100, 5);
            int[] incoming = [12, 13, 15, 0, 1];
            int[] joined = [8, 9, 11, 12, 13];
            for (var index = 0; index < incoming.Length; index++)
                after[index * PacketSize + 3] = (byte)(0x10 | incoming[index]);
            await File.WriteAllBytesAsync(first, before);
            await File.WriteAllBytesAsync(second, after);

            await new TsBinaryMergeService().MergeAsync(new TsBinaryMergeRequest(
                [first, second], output, JoinContinuityCounters: joinCc));

            var expected = before.Concat(after).ToArray();
            if (joinCc)
            {
                for (var index = 0; index < joined.Length; index++)
                    expected[before.Length + index * PacketSize + 3] = (byte)(0x10 | joined[index]);
            }
            Assert.Equal(expected, await File.ReadAllBytesAsync(output));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task CcJoiningHandlesAdaptationOnlyNullAndPreviouslyUnseenPids()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var first = Path.Combine(directory, "first.ts");
            var second = Path.Combine(directory, "second.ts");
            var output = Path.Combine(directory, "out.ts");
            var before = CreatePackets(3, 5);
            var after = CreatePackets(100, 5);
            after[3] = 0x2C;
            after[4] = 183;
            after[5] = 0;
            after[PacketSize + 3] = 0x1D;
            after[2 * PacketSize + 3] = 0x1F;
            after[3 * PacketSize + 1] = 0x5F;
            after[3 * PacketSize + 2] = 0xFF;
            after[3 * PacketSize + 3] = 0x19;
            after[4 * PacketSize + 2] = 1;
            after[4 * PacketSize + 3] = 0x14;
            await File.WriteAllBytesAsync(first, before);
            await File.WriteAllBytesAsync(second, after);
            await new TsBinaryMergeService().MergeAsync(new TsBinaryMergeRequest(
                [first, second], output, JoinContinuityCounters: true));
            var expected = before.Concat(after).ToArray();
            expected[before.Length + 3] = 0x27;
            expected[before.Length + PacketSize + 3] = 0x18;
            expected[before.Length + 2 * PacketSize + 3] = 0x1A;
            Assert.Equal(expected, await File.ReadAllBytesAsync(output));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData("range")]
    [InlineData("alignment")]
    [InlineData("reference")]
    [InlineData("status")]
    public async Task InvalidAnalysisCannotPublishOutput(string kind)
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var first = Path.Combine(directory, "first.ts");
            var second = Path.Combine(directory, "second.ts");
            var output = Path.Combine(directory, "out.ts");
            await File.WriteAllBytesAsync(first, CreatePackets(0, 80));
            await File.WriteAllBytesAsync(second, CreatePackets(40, 80));
            var service = new TsBinaryMergeService();
            var analysis = await service.AnalyzeOverlapsAsync([first, second]);
            var offset = kind switch { "range" => 81L * PacketSize, "alignment" => 40L * PacketSize + 1, _ => 40L * PacketSize };
            var join = new TsBinaryMergeJoinAnalysis
            {
                SourceIndex = 1,
                PreviousSourceIndex = kind == "reference" ? 1 : 0,
                OverlapBytes = offset,
                AppendOffset = offset,
                HasReliableOverlap = kind != "status"
            };
            var invalid = new TsBinaryMergeAnalysis(analysis.Mode, analysis.Sources, [join], analysis.EstimatedOutputBytes);
            var error = await Assert.ThrowsAsync<TsBinaryMergeException>(() =>
                service.MergeAsync([first, second], output, invalid, true));
            Assert.Equal(TsBinaryMergeErrorCode.InvalidAnalysis, error.Code);
            Assert.Equal(["first.ts", "second.ts"], Directory.GetFiles(directory).Select(Path.GetFileName).Order());
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task DirectMergePreservesEveryInputByte()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var first = CreatePackets(0, 40);
            var second = CreatePackets(40, 30);
            var firstPath = Path.Combine(directory, "1.ts");
            var secondPath = Path.Combine(directory, "2.ts");
            var outputPath = Path.Combine(directory, "merged.ts");
            await File.WriteAllBytesAsync(firstPath, first);
            await File.WriteAllBytesAsync(secondPath, second);

            var result = await new TsBinaryMergeService().MergeAsync(
                [firstPath, secondPath], outputPath, null, false);

            Assert.Equal(first.Length + second.Length, result.OutputBytes);
            Assert.Equal(first.Concat(second), await File.ReadAllBytesAsync(outputPath));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task OverlapAnalysisRemovesOnlyVerifiedSuffixPrefixMatch()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var firstPath = Path.Combine(directory, "part1.ts");
            var secondPath = Path.Combine(directory, "part2.ts");
            var outputPath = Path.Combine(directory, "merged.ts");
            await File.WriteAllBytesAsync(firstPath, CreatePackets(0, 200));
            await File.WriteAllBytesAsync(secondPath, CreatePackets(120, 180));

            var service = new TsBinaryMergeService();
            var analysis = await service.AnalyzeOverlapsAsync(
                [firstPath, secondPath], 200L * PacketSize);
            var join = Assert.Single(analysis.Joins);
            Assert.True(join.HasReliableOverlap);
            Assert.Equal(80L * PacketSize, join.OverlapBytes);

            var result = await service.MergeAsync(
                [firstPath, secondPath], outputPath, analysis, false);

            Assert.Equal(80L * PacketSize, result.RemovedOverlapBytes);
            Assert.Equal(CreatePackets(0, 300), await File.ReadAllBytesAsync(outputPath));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ContentOverlapAcceptsDifferentContinuityCountersAndRewritesJoin()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var firstPath = Path.Combine(directory, "first.ts");
            var secondPath = Path.Combine(directory, "second.ts");
            var outputPath = Path.Combine(directory, "merged.ts");
            await File.WriteAllBytesAsync(firstPath, CreatePackets(0, 200));
            var second = CreatePackets(120, 180);
            for (var offset = 0; offset < second.Length; offset += PacketSize)
                second[offset + 3] = (byte)((second[offset + 3] & 0xF0) |
                    ((second[offset + 3] + 5) & 0x0F));
            await File.WriteAllBytesAsync(secondPath, second);

            var service = new TsBinaryMergeService();
            var exact = await service.AnalyzeOverlapsAsync(
                [firstPath, secondPath], 200L * PacketSize);
            Assert.True(exact.HasUnmatchedJoins);

            var analysis = await service.AnalyzeOverlapsAsync(
                [firstPath, secondPath], 200L * PacketSize,
                mode: TsBinaryMergeMode.ContentOverlap);
            var join = Assert.Single(analysis.Joins);
            Assert.True(join.HasReliableOverlap);
            Assert.Equal(80L * PacketSize, join.AppendOffset);

            await service.MergeAsync([firstPath, secondPath], outputPath, analysis, false);
            Assert.Equal(CreatePackets(0, 300), await File.ReadAllBytesAsync(outputPath));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ContentOverlapFindsMatchAfterDifferentRecordingPrefix()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var firstPath = Path.Combine(directory, "first.ts");
            var secondPath = Path.Combine(directory, "second.ts");
            await File.WriteAllBytesAsync(firstPath, CreatePackets(0, 15_000));
            var second = CreatePackets(8_000, 13_000);
            for (var index = 0; index < 100; index++)
                second[index * PacketSize + 4] ^= 0x7F;
            await File.WriteAllBytesAsync(secondPath, second);

            var analysis = await new TsBinaryMergeService().AnalyzeOverlapsAsync(
                [firstPath, secondPath], 8_000L * PacketSize,
                mode: TsBinaryMergeMode.ContentOverlap);

            var join = Assert.Single(analysis.Joins);
            Assert.True(join.HasReliableOverlap);
            Assert.Equal(7_000L * PacketSize, join.AppendOffset);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ContentOverlapRejectsChangedPayloadWithinTheJoin()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var firstPath = Path.Combine(directory, "first.ts");
            var secondPath = Path.Combine(directory, "second.ts");
            await File.WriteAllBytesAsync(firstPath, CreatePackets(0, 200));
            var second = CreatePackets(120, 180);
            second[50 * PacketSize + 4] ^= 0x7F;
            await File.WriteAllBytesAsync(secondPath, second);

            var analysis = await new TsBinaryMergeService().AnalyzeOverlapsAsync(
                [firstPath, secondPath], 200L * PacketSize,
                mode: TsBinaryMergeMode.ContentOverlap);

            Assert.True(analysis.HasUnmatchedJoins);
            Assert.False(Assert.Single(analysis.Joins).HasReliableOverlap);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ContentOverlapFallsBackToStartForShortOverlap()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var firstPath = Path.Combine(directory, "first.ts");
            var secondPath = Path.Combine(directory, "second.ts");
            await File.WriteAllBytesAsync(firstPath, CreatePackets(0, 10_000));
            var second = CreatePackets(9_000, 15_000);
            for (var offset = 0; offset < second.Length; offset += PacketSize)
                second[offset + 3] ^= 0x05;
            await File.WriteAllBytesAsync(secondPath, second);

            var analysis = await new TsBinaryMergeService().AnalyzeOverlapsAsync(
                [firstPath, secondPath], 2_000L * PacketSize,
                mode: TsBinaryMergeMode.ContentOverlap);

            Assert.Equal(1_000L * PacketSize, Assert.Single(analysis.Joins).AppendOffset);
            Assert.False(analysis.HasUnmatchedJoins);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task UnmatchedJoinRequiresExplicitDirectAppendFallback()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var firstPath = Path.Combine(directory, "first.ts");
            var secondPath = Path.Combine(directory, "second.ts");
            var outputPath = Path.Combine(directory, "merged.ts");
            await File.WriteAllBytesAsync(firstPath, CreatePackets(0, 80));
            await File.WriteAllBytesAsync(secondPath, CreatePackets(200, 80));

            var service = new TsBinaryMergeService();
            var analysis = await service.AnalyzeOverlapsAsync(
                [firstPath, secondPath], 80L * PacketSize);
            Assert.True(analysis.HasUnmatchedJoins);

            var exception = await Assert.ThrowsAsync<TsBinaryMergeException>(() =>
                service.MergeAsync(
                    [firstPath, secondPath], outputPath, analysis, false));
            Assert.Equal(TsBinaryMergeErrorCode.UnmatchedJoin, exception.Code);

            var result = await service.MergeAsync(
                [firstPath, secondPath], outputPath, analysis, true);
            Assert.Equal(0, result.RemovedOverlapBytes);
            Assert.Equal(1, result.UnmatchedJoinCount);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnmatchedContentAppendPreservesBytesAndStillAlignsTheNextMatchedSeam(bool joinCc)
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var first = Path.Combine(directory, "first.ts");
            var second = Path.Combine(directory, "second.ts");
            var third = Path.Combine(directory, "third.ts");
            var output = Path.Combine(directory, "out.ts");
            await File.WriteAllBytesAsync(first, CreatePackets(0, 80));
            await File.WriteAllBytesAsync(second, CreatePackets(200, 80));
            var packets = CreatePackets(240, 80);
            for (var offset = 0; offset < packets.Length; offset += PacketSize)
                packets[offset + 3] = (byte)((packets[offset + 3] & 0xF0) | ((packets[offset + 3] + 5) & 0x0F));
            await File.WriteAllBytesAsync(third, packets);
            var service = new TsBinaryMergeService();
            var analysis = await service.AnalyzeOverlapsAsync([first, second, third], mode: TsBinaryMergeMode.ContentOverlap);

            var result = await service.MergeAsync([first, second, third], output, analysis, true, joinContinuityCounters: joinCc);

            Assert.Equal(1, result.UnmatchedJoinCount);
            Assert.Equal(40L * PacketSize, result.RemovedOverlapBytes);
            var expectedTail = CreatePackets(200, 120);
            if (joinCc)
            {
                for (var offset = 0; offset < expectedTail.Length; offset += PacketSize)
                    expectedTail[offset + 3] = (byte)((expectedTail[offset + 3] & 0xF0) | ((expectedTail[offset + 3] + 8) & 0x0F));
            }
            Assert.Equal(CreatePackets(0, 80).Concat(expectedTail), await File.ReadAllBytesAsync(output));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task FullyCoveredFileDoesNotReplaceTheNextJoinReference()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var firstPath = Path.Combine(directory, "1.ts");
            var coveredPath = Path.Combine(directory, "2.ts");
            var thirdPath = Path.Combine(directory, "3.ts");
            var outputPath = Path.Combine(directory, "merged.ts");
            await File.WriteAllBytesAsync(firstPath, CreatePackets(0, 200));
            await File.WriteAllBytesAsync(coveredPath, CreatePackets(136, 64));
            await File.WriteAllBytesAsync(thirdPath, CreatePackets(160, 140));

            var service = new TsBinaryMergeService();
            var analysis = await service.AnalyzeOverlapsAsync(
                [firstPath, coveredPath, thirdPath], 200L * PacketSize);

            Assert.True(analysis.Joins[0].IsFullyContained);
            Assert.Equal(0, analysis.Joins[1].PreviousSourceIndex);
            Assert.Equal(40L * PacketSize, analysis.Joins[1].OverlapBytes);
            await service.MergeAsync(
                [firstPath, coveredPath, thirdPath], outputPath, analysis, false);
            Assert.Equal(CreatePackets(0, 300), await File.ReadAllBytesAsync(outputPath));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task DirectMergeHandlesOneThousandSmallHlsSegments()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var paths = new string[1000];
            for (var index = 0; index < paths.Length; index++)
            {
                paths[index] = Path.Combine(directory, $"segment{index + 1}.ts");
                await File.WriteAllBytesAsync(paths[index], CreatePackets(index * 5, 5));
            }
            var outputPath = Path.Combine(directory, "merged.ts");

            var result = await new TsBinaryMergeService().MergeAsync(
                paths, outputPath, null, false);

            Assert.Equal(paths.Length, result.SourceCount);
            Assert.Equal(1000L * 5 * PacketSize, result.OutputBytes);
            Assert.Equal(CreatePackets(0, 5000), await File.ReadAllBytesAsync(outputPath));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task CancellationDuringValidationPreservesExistingOutput()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var firstPath = Path.Combine(directory, "first.ts");
            var missingPath = Path.Combine(directory, "missing.ts");
            var outputPath = Path.Combine(directory, "merged.ts");
            await File.WriteAllBytesAsync(firstPath, CreatePackets(0, 5));
            byte[] originalOutput = [1, 2, 3];
            await File.WriteAllBytesAsync(outputPath, originalOutput);
            using var cancellation = new CancellationTokenSource();
            var progress = new CancelDuringValidation(cancellation);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                new TsBinaryMergeService().MergeAsync(
                    [firstPath, missingPath], outputPath, null, false, progress, cancellation.Token));

            Assert.Equal(originalOutput, await File.ReadAllBytesAsync(outputPath));
            Assert.Equal(2, Directory.GetFiles(directory).Length);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private sealed class CancelDuringValidation(CancellationTokenSource cancellation)
        : IProgress<TsBinaryMergeProgress>
    {
        public void Report(TsBinaryMergeProgress value)
        {
            if (value.Phase == TsBinaryMergeProgressPhase.Validating && value.CurrentSourceIndex == 1)
                cancellation.Cancel();
        }
    }

    [Fact]
    public async Task CancellationDuringCopyRemovesTemporaryOutput()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var first = Path.Combine(directory, "first.ts");
            var second = Path.Combine(directory, "second.ts");
            var output = Path.Combine(directory, "out.ts");
            await File.WriteAllBytesAsync(first, CreatePackets(0, 40));
            await File.WriteAllBytesAsync(second, CreatePackets(40, 40));
            using var cancellation = new CancellationTokenSource();
            var progress = new OnProgress(value =>
            {
                if (value.Phase == TsBinaryMergeProgressPhase.Writing)
                    cancellation.Cancel();
            });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                new TsBinaryMergeService().MergeAsync([first, second], output, null, false, progress, cancellation.Token));
            Assert.Equal(["first.ts", "second.ts"], Directory.GetFiles(directory).Select(Path.GetFileName).Order());
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedInputsRejectAnalysisOrPublishing(bool duringCopy)
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var first = Path.Combine(directory, "first.ts");
            var second = Path.Combine(directory, "second.ts");
            var output = Path.Combine(directory, "out.ts");
            await File.WriteAllBytesAsync(first, CreatePackets(0, 80));
            await File.WriteAllBytesAsync(second, CreatePackets(40, 80));
            var service = new TsBinaryMergeService();
            var analysis = await service.AnalyzeOverlapsAsync([first, second]);
            void ChangeSource() => File.SetLastWriteTimeUtc(first, analysis.Sources[0].LastWriteTimeUtc.AddSeconds(2));
            if (!duringCopy)
                ChangeSource();
            var progress = new OnProgress(value =>
            {
                if (duringCopy && value.Phase == TsBinaryMergeProgressPhase.Writing)
                    ChangeSource();
            });
            var error = await Assert.ThrowsAsync<TsBinaryMergeException>(() =>
                service.MergeAsync([first, second], output, analysis, false, progress));
            Assert.Equal(duringCopy ? TsBinaryMergeErrorCode.SourceChanged : TsBinaryMergeErrorCode.AnalysisSourceMismatch, error.Code);
            Assert.Equal(["first.ts", "second.ts"], Directory.GetFiles(directory).Select(Path.GetFileName).Order());
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private sealed class OnProgress(Action<TsBinaryMergeProgress> report) : IProgress<TsBinaryMergeProgress>
    {
        public void Report(TsBinaryMergeProgress value) => report(value);
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ts-binary-merge-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    internal static byte[] CreatePackets(int startIndex, int count)
    {
        var result = new byte[count * PacketSize];
        for (var packetIndex = 0; packetIndex < count; packetIndex++)
        {
            var value = startIndex + packetIndex;
            var packet = result.AsSpan(packetIndex * PacketSize, PacketSize);
            packet[0] = 0x47;
            packet[1] = 0x41;
            packet[2] = 0;
            packet[3] = (byte)(0x10 | (value & 0x0F));
            BinaryPrimitives.WriteInt32LittleEndian(packet[4..8], value);
            for (var index = 8; index < packet.Length; index++)
                packet[index] = (byte)(value * 31 + index * 17);
        }
        return result;
    }
}
