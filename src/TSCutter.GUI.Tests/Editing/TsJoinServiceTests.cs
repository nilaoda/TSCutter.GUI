using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Editing;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Psi;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

public sealed class TsJoinServiceTests
{
    private const int PacketSize = TsPacket.Size;
    private const int Video = 0x100;
    private const int English = 0x101;
    private const int French = 0x102;
    private const int Pmt = 0x1000;
    private const int OtherVideo = 0x300;
    private const int OtherEnglish = 0x302;
    private const int OtherFrench = 0x301;

    [Theory]
    [InlineData(0)]
    [InlineData(349)]
    public async Task JoinsSelectedProgramsInOrderWithoutChangingTransportDamage(int gapBytes)
    {
        var firstTables = Tables(1, Pmt, Video, English, French);
        var tei = Pes(Video, 14, 117_000, 3_000, 0x44);
        tei[1] |= 0x80;
        var first = firstTables.Concat(new byte[][]
        {
            Pes(Video, 10, 90_000, 3_000, 0x41), Pes(English, 1, 91_000, 0, 0x51),
            Pes(Video, 11, 99_000, 3_000, 0x42), Pes(French, 5, 100_000, 0, 0x61),
            firstTables[0], Pes(Video, 13, 108_000, 3_000, 0x43), tei, Pes(Video, 15, 126_000, 3_000, 0x45)
        });

        var repeated = Pes(OtherVideo, 9, 9_000, 6_000, 0x47);
        var adaptationOnly = TableProbeData.Padding();
        adaptationOnly[1] = (byte)(OtherVideo >> 8);
        adaptationOnly[2] = (byte)(OtherVideo & 255);
        adaptationOnly[3] = 0x23;
        adaptationOnly[4] = 183;
        adaptationOnly[5] = 0;
        var frenchPes = Pes(OtherFrench, 15, 10_000, 0, 0x62).AsSpan(12);
        var frenchHead = Fragment(OtherFrench, 15, true, frenchPes[..12]);
        var frenchTail = Fragment(OtherFrench, 0, false, frenchPes[12..]);
        var second = Tables(7, Pmt + 6, OtherVideo, OtherEnglish, OtherFrench).Concat(new byte[][]
        {
            adaptationOnly, repeated, Pes(OtherEnglish, 11, 10_000, 0, 0x52), repeated.ToArray(),
            frenchHead, Pes(OtherVideo, 10, 18_000, 6_000, 0x48), frenchTail, frenchTail.ToArray(),
            Pes(0x600, 0, 18_000, 0, 0x6F) // 未选中的 PID
        });
        var data = first.SelectMany(packet => packet).ToArray();
        using var files = new TableProbeData.Files([.. data[..(5 * PacketSize)], .. new byte[gapBytes], .. data[(5 * PacketSize)..]]);
        var other = Path.Combine(files.DirectoryPath, "other.ts");
        await File.WriteAllBytesAsync(other, second.SelectMany(packet => packet).ToArray());
        var prepared = await new TsJoinService(NoOverwriteMediaFileAccess.Instance).PrepareAsync(
        [
            new(files.Source, 2 * PacketSize, -1, 1, Video, [Video, English, French]),
            new(other, 0, -1, 7, OtherVideo, [OtherFrench, OtherEnglish])
        ], CancellationToken.None);
        using var output = new MemoryStream();
        await prepared.WriteAsync(output, null, CancellationToken.None);
        Assert.True(output.CanWrite);

        var packets = output.ToArray().Chunk(PacketSize).ToArray();
        var pids = packets.Select(packet => TsPacketParser.Parse(packet).Pid).ToArray();
        Assert.Equal(new[] { 0, Pmt }, pids[..2]);
        Assert.Equal(new[] { 0, Video, English, French, Pmt }, pids.Distinct().Order());
        Assert.Equal(new[] { 0, 1, 2 }, packets.Where(packet => TsPacketParser.Parse(packet).Pid == 0)
            .Select(packet => packet[3] & 15));
        var video = Payloads(Video);
        Assert.Equal(new byte[] { 0x41, 0x42, 0x43, 0x44, 0x45, 0x47, 0x47, 0x48 }, video.Select(packet => packet[31]));
        Assert.Equal(new[] { 10, 11, 13, 14, 15, 0, 0, 1 }, video.Select(packet => packet[3] & 15));
        Assert.Equal(tei, video[3]);
        Assert.Equal(video[5], video[6]);
        var english = Payloads(English);
        Assert.Equal(new byte[] { 0x51, 0x52 }, english.Select(packet => packet[31]));
        Assert.Equal(2, english[1][3] & 15);
        var french = Payloads(French);
        Assert.Equal(new[] { 5, 6, 7, 7 }, french.Select(packet => packet[3] & 15));
        Assert.Equal(french[2], french[3]);
        byte[] joinedFrenchPes = [.. french[1].AsSpan(TsPacketParser.Parse(french[1]).PayloadOffset),
            .. french[2].AsSpan(TsPacketParser.Parse(french[2]).PayloadOffset)];
        Assert.Equal(0x62, joinedFrenchPes[19]);
        Assert.Equal(141_000, Timestamp(video[5], 26));
        Assert.Equal(6_000, Timestamp(video[5], 21) - Timestamp(video[5], 26));
        Assert.Equal(1_000, Timestamp(english[1], 21) - Timestamp(video[5], 21));
        Assert.Equal(Timestamp(english[1], 21), Timestamp(joinedFrenchPes, 9));
        Assert.Equal(Timestamp(english[1], 26), Timestamp(joinedFrenchPes, 14));
        Assert.True(TsTimestampFieldCodec.TryReadPcr(video[5], out var firstJoinedPcr, out _, out _));
        Assert.Equal(9_000, Timestamp(video[5], 21) - firstJoinedPcr);

        output.Position = 0;
        using var analyzer = new TsStreamAnalyzer();
        var result = await analyzer.AnalyzeAsync(output, "joined.ts");
        var program = Assert.Single(result.Programs).Value;
        Assert.Equal(1, program.ProgramNumber);
        Assert.Equal(Pmt, program.PmtPid);
        Assert.Equal(Video, program.PcrPid);
        Assert.Equal(new[] { Video, English, French }, program.StreamDefinitions.Keys.Order());
        Assert.Equal(1, result.Pids[Video].ContinuityErrors);
        Assert.Equal(1, result.Pids[Video].TransportErrors);
        Assert.Equal(1, result.Pids[Video].DuplicatePackets);
        Assert.DoesNotContain(result.Events, error => error.Type is TsCheckEventType.ConflictingDuplicate or
            TsCheckEventType.PcrBackward or TsCheckEventType.PtsBackward);

        byte[][] Payloads(int pid) => packets.Where(packet => TsPacketParser.Parse(packet) is { HasPayload: true } info &&
            info.Pid == pid).ToArray();
    }

    [Fact]
    public async Task RefusesAmbiguousTrackMappingBeforeWriting()
    {
        var first = Tables(1, Pmt, Video, English, French, sameLanguage: true).Append(Pes(Video, 0, 90_000, 3_000, 0));
        var second = Tables(7, Pmt + 6, OtherVideo, OtherEnglish, OtherFrench, sameLanguage: true)
            .Append(Pes(OtherVideo, 0, 90_000, 3_000, 0));
        using var files = new TableProbeData.Files(first.SelectMany(packet => packet).ToArray());
        var other = Path.Combine(files.DirectoryPath, "other.ts");
        await File.WriteAllBytesAsync(other, second.SelectMany(packet => packet).ToArray());

        await Assert.ThrowsAsync<InvalidDataException>(() => new TsJoinService(NoOverwriteMediaFileAccess.Instance).PrepareAsync(
        [
            new(files.Source, 0, -1, 1, Video, [English, French]),
            new(other, 0, -1, 7, OtherVideo, [OtherEnglish, OtherFrench])
        ], CancellationToken.None));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AudioCutsTrimOnlyReliableIncompletePes(bool damagedTail, bool missingContinuation)
    {
        var openingPes = Pes(English, 3, 82_000, 0, 0x70).AsSpan(12);
        var closingPes = Pes(English, 10, 900_000, 0, 0x75).AsSpan(12);
        var tei = Pes(English, 8, 109_000, 0, 0x73);
        tei[1] |= 0x80;
        var trailingAdaptation = TableProbeData.Padding();
        trailingAdaptation[1] = (byte)(English >> 8);
        trailingAdaptation[2] = (byte)(English & 255);
        trailingAdaptation[3] = 0x2A;
        trailingAdaptation[4] = 183;
        trailingAdaptation[5] = 0x02;
        trailingAdaptation[6] = 1;
        trailingAdaptation[7] = 0x44;
        byte[][] first =
        [
            .. Tables(1, Pmt, Video, English, French, audioType: TsStreamTypes.Aac),
            Fragment(English, 3, true, openingPes[..120]),
            Pes(Video, 0, 90_000, 3_000, 0x40), Fragment(English, 4, false, openingPes[120..]),
            Pes(English, 5, 91_000, 0, 0x71), Pes(Video, 1, 99_000, 3_000, 0x41),
            Pes(English, 7, 100_000, 0, 0x72), tei, Pes(English, 9, 118_000, 0, 0x74),
            Fragment(English, damagedTail ? 12 : 10, true, closingPes[..120]), trailingAdaptation, Pes(Video, 2, 117_000, 3_000, 0x42),
            missingContinuation ? Pes(English, 11, 910_000, 0, 0x77) : Fragment(English, 11, false, closingPes[120..])
        ];
        byte[][] second =
        [
            .. Tables(7, Pmt + 6, OtherVideo, OtherEnglish, OtherFrench, audioType: TsStreamTypes.Aac),
            Pes(OtherVideo, 8, 9_000, 3_000, 0x43), Pes(OtherEnglish, 13, 10_000, 0, 0x76)
        ];
        using var files = new TableProbeData.Files(first.SelectMany(packet => packet).ToArray());
        var other = Path.Combine(files.DirectoryPath, "other.ts");
        await File.WriteAllBytesAsync(other, second.SelectMany(packet => packet).ToArray());
        TsJoinSpan[] spans =
        [
            new(files.Source, 3 * PacketSize, (first.Length - 1) * PacketSize, 1, Video, [English]),
            new(other, 0, -1, 7, OtherVideo, [OtherEnglish])
        ];
        var service = new TsJoinService(NoOverwriteMediaFileAccess.Instance);
        if (damagedTail || missingContinuation)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareAsync(spans, CancellationToken.None));
            Assert.Contains("final audio PES", error.Message);
            return;
        }

        var prepared = await service.PrepareAsync(spans, CancellationToken.None);
        using var output = new MemoryStream();
        await prepared.WriteAsync(output, null, CancellationToken.None);
        var audioPackets = output.ToArray().Chunk(PacketSize).Where(packet => TsPacketParser.Parse(packet).Pid == English).ToArray();
        var adaptation = Assert.Single(audioPackets, packet => !TsPacketParser.Parse(packet).HasPayload);
        Assert.Equal(9, adaptation[3] & 15);
        Assert.Equal(trailingAdaptation[4..], adaptation[4..]);
        var audio = audioPackets.Where(packet => TsPacketParser.Parse(packet).HasPayload).ToArray();
        Assert.Equal(new byte[] { 0x71, 0x72, 0x73, 0x74, 0x76 }, audio.Select(packet => packet[31]));
        Assert.Equal(new[] { 5, 7, 8, 9, 10 }, audio.Select(packet => packet[3] & 15));
        Assert.Equal(tei, audio[2]);
        Assert.Equal(136_000, Timestamp(audio[^1], 21));
        output.Position = 0;
        using var analyzer = new TsStreamAnalyzer();
        var check = await analyzer.AnalyzeAsync(output, "joined-aac.ts");
        Assert.Equal(1, check.Pids[English].ContinuityErrors);
        Assert.Equal(1, check.Pids[English].TransportErrors);
        Assert.Equal(0, check.Pids[English].PesSizeErrors);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SparseSubtitlesDoNotMoveTheSeamAndMalformedPesIsUnchanged(bool invalidMarker)
    {
        var subtitle = new TsStreamDefinition
        {
            StreamType = TsStreamTypes.PrivateData,
            Descriptors = [0x59, 8, (byte)'e', (byte)'n', (byte)'g', 0x10, 0, 1, 0, 1]
        };
        byte[] clipped = TimestampedPes(2_792_000, [0x20, 0, 0x0F, 0x73]);
        byte[] orphan = TimestampedPes(8_000, [0x20, 0, 0x0F, 0x74]);
        var malformed = Pes(OtherVideo, 9, 13_500, 3_000, 0x46);
        if (invalidMarker)
            malformed[28] &= 0xFE; // 清除 DTS 标记位。PTS 和 DTS 必须同时有效才能改写。
        else
            malformed[20] = 0; // 将 PES 可选头长度设为 0，不给时间戳留空间。
        byte[][] first =
        [
            .. ProgramTables(1, Pmt, Video, new TsPsiSectionBuilder.PmtStream(English, subtitle)),
            Fragment(English, 3, true, TimestampedPes(90_000, [0x20, 0, 0x0F, 0x71])),
            Pes(Video, 0, 2_790_000, 3_000, 0x41),
            Fragment(English, 4, true, TimestampedPes(2_790_000, [0x20, 0, 0x0F, 0x72])),
            Fragment(English, 5, true, clipped[..16]), Fragment(English, 6, false, clipped[16..])
        ];
        byte[][] second =
        [
            .. ProgramTables(7, Pmt + 6, OtherVideo, new TsPsiSectionBuilder.PmtStream(OtherEnglish, subtitle)),
            Fragment(OtherEnglish, 7, true, orphan[..16]),
            Pes(OtherVideo, 8, 9_000, 3_000, 0x42), Fragment(OtherEnglish, 8, false, orphan[16..]),
            malformed, Fragment(OtherEnglish, 9, true, TimestampedPes(10_000, [0x20, 0, 0x0F, 0x75])),
            Pes(OtherVideo, 10, 18_000, 3_000, 0x43)
        ];
        using var files = new TableProbeData.Files(first.SelectMany(packet => packet).ToArray());
        var other = Path.Combine(files.DirectoryPath, "other.ts");
        await File.WriteAllBytesAsync(other, second.SelectMany(packet => packet).ToArray());
        var prepared = await new TsJoinService(NoOverwriteMediaFileAccess.Instance).PrepareAsync(
        [
            new(files.Source, 0, (first.Length - 1) * PacketSize, 1, Video, [English], VideoLastFrameDuration90k: 9_000),
            new(other, 3 * PacketSize, -1, 7, OtherVideo, [OtherEnglish])
        ], CancellationToken.None);
        using var output = new MemoryStream();
        await prepared.WriteAsync(output, null, CancellationToken.None);
        var video = TrackPayloads(output, Video);
        Assert.Equal(2_799_000, Timestamp(video[1], 21));
        Assert.Equal(2_796_000, Timestamp(video[1], 26));
        Assert.Equal(malformed[12..], video[2][12..]);
        var subtitlePackets = TrackPayloads(output, English);
        Assert.Equal(new byte[] { 0x71, 0x72, 0x75 }, subtitlePackets.Select(packet => packet[^1]));
        Assert.Equal(new[] { 3, 4, 5 }, subtitlePackets.Select(packet => packet[3] & 15));
        Assert.Equal(2_800_000, ReadPts(subtitlePackets[^1]));
    }

    [Fact]
    public async Task ExplicitTrackSlotsTakePrecedenceOverSourceLocalComponentTags()
    {
        static TsStreamDefinition Tagged(byte tag) => new()
        {
            StreamType = TsStreamTypes.Aac,
            Descriptors = [.. Audio("eng", TsStreamTypes.Aac).Descriptors, 0x52, 1, tag]
        };
        byte[][] first =
        [
            .. ProgramTables(1, Pmt, Video, new(English, Tagged(1)), new(French, Tagged(2))),
            Pes(Video, 0, 90_000, 3_000, 0x41), Pes(English, 0, 91_000, 0, 0x51), Pes(French, 0, 91_000, 0, 0x61)
        ];
        byte[][] second =
        [
            .. ProgramTables(7, Pmt + 6, OtherVideo, new(OtherFrench, Tagged(1)), new(OtherEnglish, Tagged(2))),
            Pes(OtherVideo, 0, 9_000, 3_000, 0x42), Pes(OtherEnglish, 0, 10_000, 0, 0x52), Pes(OtherFrench, 0, 10_000, 0, 0x62)
        ];
        using var files = new TableProbeData.Files(first.SelectMany(packet => packet).ToArray());
        var other = Path.Combine(files.DirectoryPath, "other.ts");
        await File.WriteAllBytesAsync(other, second.SelectMany(packet => packet).ToArray());
        var prepared = await new TsJoinService(NoOverwriteMediaFileAccess.Instance).PrepareAsync(
        [
            new(files.Source, 0, -1, 1, Video, [Video, English, French], MatchTracksByOrder: true),
            new(other, 0, -1, 7, OtherVideo, [OtherVideo, OtherEnglish, OtherFrench], MatchTracksByOrder: true)
        ], CancellationToken.None);
        using var output = new MemoryStream();
        await prepared.WriteAsync(output, null, CancellationToken.None);
        Assert.Equal(new byte[] { 0x51, 0x52 }, TrackPayloads(output, English).Select(packet => packet[31]));
        Assert.Equal(new byte[] { 0x61, 0x62 }, TrackPayloads(output, French).Select(packet => packet[31]));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task DvbAc3HintsCanBeFilledButNotChanged(bool conflictsWithinSpan, bool conflictsAcrossSpans)
    {
        const long firstPts = 90_000, secondPts = 45_000, duration = 2_880;
        static TsStreamDefinition Ac3Track(params byte[] descriptor) => new()
        {
            StreamType = TsStreamTypes.PrivateData,
            Descriptors = [0x05, 4, 0x41, 0x43, 0x2D, 0x33, .. descriptor, .. Audio("eng", TsStreamTypes.Ac3).Descriptors]
        };
        var initialTables = ProgramTables(1, Pmt, Video, new TsPsiSectionBuilder.PmtStream(English, Ac3Track(0x6A, 1, 0)));
        var details = Ac3Track(0x6A, 3, 0xC0, 0x42, 8);
        var differentDetails = Ac3Track(0x6A, 3, 0xC0, 0x42, 6);
        var updated = ProgramTables(1, Pmt, Video, new TsPsiSectionBuilder.PmtStream(English, details))[1];
        updated[3] |= 1;
        var conflict = ProgramTables(1, Pmt, Video, new TsPsiSectionBuilder.PmtStream(English, differentDetails))[1];
        conflict[3] |= 2;
        byte[][] first =
        [
            .. initialTables, Pes(Video, 4, firstPts, 3_000, 0x41), updated,
            .. (conflictsWithinSpan ? new[] { conflict } : []), Ac3(8, firstPts), PcrOnly(4, 82_000)
        ];
        byte[][] second =
        [
            .. ProgramTables(7, Pmt + 6, OtherVideo,
                new TsPsiSectionBuilder.PmtStream(OtherEnglish, conflictsAcrossSpans ? differentDetails : details)),
            Pes(OtherVideo, 0, secondPts, 3_000, 0x42), Ac3(1, secondPts, OtherEnglish), PcrOnly(0, 37_000, OtherVideo)
        ];
        using var files = new TableProbeData.Files(first.SelectMany(packet => packet).ToArray());
        var other = Path.Combine(files.DirectoryPath, "other.ts");
        await File.WriteAllBytesAsync(other, second.SelectMany(packet => packet).ToArray());
        TsJoinSpan[] spans =
        [
            new(files.Source, 0, -1, 1, Video, [English], MatchTracksByOrder: true, VideoLastFrameDuration90k: duration)
                { VideoPresentationWindow = (firstPts, firstPts + duration) },
            new(other, 0, -1, 7, OtherVideo, [OtherEnglish], MatchTracksByOrder: true, VideoLastFrameDuration90k: duration)
                { VideoPresentationWindow = (secondPts, secondPts + duration) }
        ];
        var service = new TsJoinService(NoOverwriteMediaFileAccess.Instance);
        if (conflictsWithinSpan || conflictsAcrossSpans)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareAsync(spans, default, alignAudio: true));
            Assert.Equal(conflictsWithinSpan ? TsJoinError.ProgramChanged : TsJoinError.TrackSlot, TsJoinFailure.From(error)?.Code);
            return;
        }

        var strict = await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareAsync(spans, default));
        Assert.Equal(TsJoinError.ProgramChanged, TsJoinFailure.From(strict)?.Code);
        var prepared = await service.PrepareAsync(spans, default, alignAudio: true);
        using var output = new MemoryStream();
        await prepared.WriteAsync(output, null, default);
        // 输出的首张 PMT 应与切点处的原表一致，不能用后来补充了 AC-3 信息的表替代。
        Assert.Equal(initialTables[1], output.ToArray()[PacketSize..(2 * PacketSize)]);
        Assert.Equal(new[] { firstPts, firstPts + duration }, TrackPayloads(output, English).Select(ReadPts));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DolbyCutRequiresCompleteFramesEvenBetweenCompletePes(bool enhanced)
    {
        var dolby = new TsStreamDefinition { StreamType = enhanced ? TsStreamTypes.Eac3 : TsStreamTypes.Ac3 };
        var frame = Enumerable.Repeat((byte)0x3C, 128).ToArray();
        byte[] header = enhanced ? [0x0B, 0x77, 0, 63, 0x30, 0x80, 0] : [0x0B, 0x77, 0, 0, 0, 0x40, 0];
        header.CopyTo(frame, 0);
        var dependent = frame.ToArray();
        dependent[2] = 0x40;
        byte[] firstBody = enhanced ? frame : frame[..100];
        byte[] nextBody = enhanced ? dependent : [.. frame[100..], .. frame];
        byte[][] first =
        [
            .. ProgramTables(1, Pmt, Video, new TsPsiSectionBuilder.PmtStream(English, dolby)),
            Pes(Video, 0, 90_000, 3_000, 0x41),
            Fragment(English, 0, true, TimestampedPes(91_000, firstBody)),
            Fragment(English, 1, true, TimestampedPes(enhanced ? 91_000 : 93_880, nextBody))
        ];
        byte[][] second =
        [
            .. ProgramTables(7, Pmt + 6, OtherVideo, new TsPsiSectionBuilder.PmtStream(OtherEnglish, dolby)),
            Pes(OtherVideo, 0, 9_000, 3_000, 0x42), Fragment(OtherEnglish, 0, true, TimestampedPes(10_000, frame))
        ];
        using var files = new TableProbeData.Files(first.SelectMany(packet => packet).ToArray());
        var other = Path.Combine(files.DirectoryPath, "other.ts");
        await File.WriteAllBytesAsync(other, second.SelectMany(packet => packet).ToArray());
        TsJoinSpan[] spans =
        [
            new(files.Source, 0, (first.Length - 1) * PacketSize, 1, Video, [English], VideoLastFrameDuration90k: 900),
            new(other, 0, -1, 7, OtherVideo, [OtherEnglish])
        ];
        var service = new TsJoinService(NoOverwriteMediaFileAccess.Instance);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareAsync(spans, CancellationToken.None));
        Assert.Contains("AC-3/E-AC-3", error.Message);

        spans[0] = spans[0] with { EndPosition = -1 };
        var prepared = await service.PrepareAsync(spans, CancellationToken.None);
        using var output = new MemoryStream();
        await prepared.WriteAsync(output, null, CancellationToken.None);
        var audio = TrackPayloads(output, English);
        Assert.Equal(3, audio.Length);
        Assert.Equal(enhanced ? 93_880 : 96_760, ReadPts(audio[^1]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ac3AlignmentKeepsSourcePacketOrderOnlyWhenTheClockAllowsIt(bool lateTail)
    {
        const long ac3Duration = 2_880;
        const long videoDuration = 2 * ac3Duration;
        const long startPts = 90_000;
        const long seamPts = startPts + videoDuration;
        const long endPts = seamPts + videoDuration;
        var firstTail = Ac3(6, startPts + ac3Duration);
        byte[][] seamClocks = [PcrOnly(11, 91_080), PcrOnly(11, 93_000)];
        // 按文件顺序，PTS 为 92,880 的音频 PES 排在第二段的首个视频包之后。
        // 放在 PCR 88,200 和 91,080 之间能按时解码，放在 PCR 93,000 之后则已超时。
        // 其余音频包的后续 PCR 也都早于解码时间：82,440 < 90,000、93,960 < 95,760、95,400 < 98,640。
        var duplicateTail = firstTail.ToArray();
        byte[][] tailPlacement = lateTail ? [.. seamClocks, firstTail, duplicateTail] : [firstTail, duplicateTail, .. seamClocks];
        var damagedVideo = Pes(Video, 11, startPts + 1_800, 3_000, 0x55);
        damagedVideo[1] |= 0x80;
        byte[][] prefix =
        [
            .. ProgramTables(1, Pmt, Video, new TsPsiSectionBuilder.PmtStream(English, new() { StreamType = TsStreamTypes.Ac3 })),
            PcrOnly(9, 79_560), Ac3(4, startPts - ac3Duration)
        ];
        byte[][] firstRange =
        [
            Pes(Video, 10, startPts, 3_000, 0x41), Ac3(5, startPts), damagedVideo,
            PcrOnly(10, 82_440), PcrOnly(10, 83_880), PcrOnly(10, 85_320)
        ];
        var outsideWindow = Ac3(9, endPts);
        byte[][] secondRange =
        [
            Pes(Video, 11, seamPts, 3_000, 0x42), PcrOnly(11, 88_200), .. tailPlacement,
            Ac3(7, seamPts), PcrOnly(11, 93_960), Ac3(8, seamPts + ac3Duration), PcrOnly(11, 95_400),
            outsideWindow // 包在选定的字节范围内，但 PTS 等于区间上限，应排除。
        ];
        var endVideo = Pes(Video, 12, endPts, 3_000, 0x43);
        TsTimestampFieldCodec.WritePcrBase(endVideo.AsSpan(6, 5), 96_840);
        byte[][] suffix = [endVideo, PcrOnly(12, 97_800)];
        using var files = new TableProbeData.Files(prefix.Concat(firstRange).Concat(secondRange).Concat(suffix)
            .SelectMany(packet => packet).ToArray());
        long start = prefix.Length * PacketSize;
        long seam = start + firstRange.Length * PacketSize;
        long end = seam + secondRange.Length * PacketSize;
        TsJoinSpan[] spans =
        [
            new(files.Source, start, seam, 1, Video, [English], VideoLastFrameDuration90k: videoDuration)
                { VideoPresentationWindow = (startPts, seamPts) },
            new(files.Source, seam, end, 1, Video, [English], VideoLastFrameDuration90k: videoDuration)
                { VideoPresentationWindow = (seamPts, endPts) }
        ];
        var service = new TsJoinService(NoOverwriteMediaFileAccess.Instance);
        if (lateTail)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                service.PrepareAsync(spans, CancellationToken.None, alignAudio: true));
            Assert.Equal(TsJoinError.AudioInterleave, Assert.IsType<TsJoinFailure>(TsJoinFailure.From(error)).Code);
            return;
        }

        var prepared = await service.PrepareAsync(spans, CancellationToken.None, alignAudio: true);
        using var output = new MemoryStream();
        await prepared.WriteAsync(output, null, CancellationToken.None);
        var packets = output.ToArray().Chunk(PacketSize)
            .Where(packet => TsPacketParser.Parse(packet).Pid is Video or English).ToArray();
        var expected = firstRange.Concat(secondRange.Where(packet => packet != outsideWindow)).ToArray();
        Assert.Equal(expected.Length, packets.Length);
        for (var index = 0; index < expected.Length; index++)
            Assert.Equal(expected[index], packets[index]);
    }

    [Fact]
    public async Task MixedMp2AndAdtsFollowTheVideoSeam()
    {
        const long firstPts = 90_000;
        const long secondPts = 45_000;
        const long duration = 2_160; // 按 90 kHz 时基，一帧 MP2 占 2,160 个时钟周期，一帧 AAC 占 1,920 个。
        var mp2 = Audio("eng", TsStreamTypes.Mpeg1Audio);
        var adts = Audio("fra", TsStreamTypes.Aac);
        byte[][] first =
        [
            .. ProgramTables(1, Pmt, Video, new(English, mp2), new(French, adts)),
            Pes(Video, 4, firstPts, 3_000, 0x51),
            Fragment(English, 8, true, TimestampedPes(firstPts, Mp2Frame(0x31), 0xC0)),
            Fragment(French, 12, true, TimestampedPes(firstPts, AdtsFrame(0x41), 0xC1)),
            PcrOnly(4, firstPts - 8_000),
            Fragment(English, 9, true, TimestampedPes(firstPts + duration, Mp2Frame(0x39), 0xC0)),
            Fragment(French, 13, true, TimestampedPes(firstPts + duration, AdtsFrame(0x49), 0xC1)),
            Pes(Video, 5, firstPts + duration, 3_000, 0x59)
        ];
        byte[][] second =
        [
            .. ProgramTables(7, Pmt + 6, OtherVideo, new(OtherEnglish, mp2), new(OtherFrench, adts)),
            Pes(OtherVideo, 0, secondPts, 3_000, 0x52),
            Fragment(OtherEnglish, 1, true, TimestampedPes(secondPts, Mp2Frame(0x32), 0xC0)),
            Fragment(OtherFrench, 3, true, TimestampedPes(secondPts, AdtsFrame(0x42), 0xC1)),
            PcrOnly(0, secondPts - 8_000, OtherVideo),
            Pes(OtherVideo, 1, secondPts + duration, 3_000, 0x5A)
        ];
        using var files = new TableProbeData.Files(first.SelectMany(packet => packet).ToArray());
        var other = Path.Combine(files.DirectoryPath, "other.ts");
        await File.WriteAllBytesAsync(other, second.SelectMany(packet => packet).ToArray());
        // 每段保留的音频包之后的 PCR 都早于该段所有保留帧的 DTS。校正后，接缝处的 PCR 递增 1,160 个时钟周期。
        var prepared = await new TsJoinService(NoOverwriteMediaFileAccess.Instance).PrepareAsync(
        [
            new(files.Source, 0, (first.Length - 1) * PacketSize, 1, Video, [English, French], VideoLastFrameDuration90k: duration)
                { VideoPresentationWindow = (firstPts, firstPts + duration) },
            new(other, 0, (second.Length - 1) * PacketSize, 7, OtherVideo, [OtherEnglish, OtherFrench], VideoLastFrameDuration90k: duration)
                { VideoPresentationWindow = (secondPts, secondPts + duration) }
        ], CancellationToken.None, alignAudio: true);
        using var output = new MemoryStream();
        await prepared.WriteAsync(output, null, CancellationToken.None);

        Assert.Equal(new[] { firstPts, firstPts + duration }, TrackPayloads(output, Video).Select(ReadPts));
        Assert.Collection(TrackPayloads(output, English),
            packet => AssertAudioPes(firstPts, Mp2Frame(0x31), packet),
            packet => AssertAudioPes(firstPts + duration, Mp2Frame(0x32), packet));
        Assert.Collection(TrackPayloads(output, French),
            packet => AssertAudioPes(firstPts, AdtsFrame(0x41), packet),
            packet => AssertAudioPes(firstPts + duration, AdtsFrame(0x42), packet));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task AudioHandoffUsesSharedNullSlotsWithoutChangingTheVideoClock(bool eac3AndLatm, bool onlyOneSlot)
    {
        const long firstPts = 90_000;
        const long secondPts = 45_000;
        const long duration = 4_800;
        const long seam = firstPts + duration;
        const long correction = seam - secondPts;
        const int leftCut = 43;
        const int rightCut = 92;
        var english = Audio("eng", eac3AndLatm ? TsStreamTypes.Eac3 : TsStreamTypes.Mpeg1Audio);
        var french = Audio("fra", eac3AndLatm ? TsStreamTypes.AacLatm : TsStreamTypes.Aac);
        var left = Enumerable.Range(0, 100).Select(_ => TableProbeData.Padding()).ToArray();
        var right = Enumerable.Range(0, 100).Select(_ => TableProbeData.Padding()).ToArray();
        // 这些包的 PID 未被选中，输出时可用空包填充，但不能算作源流中原有的空包。
        foreach (var packet in right)
            packet[2] = 0xFE;
        ProgramTables(1, Pmt, Video, new(English, english), new(French, french)).CopyTo(left, 0);
        var rightTables = ProgramTables(7, Pmt + 6, OtherVideo, new(OtherEnglish, english), new(OtherFrench, french));
        rightTables.CopyTo(right, 0);
        right[5] = rightTables[0].ToArray();
        right[6] = rightTables[1].ToArray();
        right[5][3] |= 1;
        right[6][3] |= 1;

        // 相邻 TS 包相隔 100 个时钟周期。若保留前段尾部直到 PCR 88,600，接到后段的 85,700 时就会回退。
        // 前段改以 PCR 为 85,500 的纯 PCR 包收尾，接缝处的时钟就能保持递增。
        left[2] = Pes(Video, 4, firstPts, 3_000, 0x51);
        left[12] = PcrOnly(4, 82_000);
        left[42] = PcrOnly(4, 85_000);
        left[leftCut] = Pes(Video, 5, seam, 3_000, 0x59);
        TsTimestampFieldCodec.WritePcrBase(left[leftCut].AsSpan(6, 5), 85_100);
        left[47] = PcrOnly(5, 85_500);
        left[78] = PcrOnly(5, 88_600);

        right[2] = Pes(OtherVideo, 0, secondPts, 3_000, 0x52);
        TsTimestampFieldCodec.WritePcrBase(right[2].AsSpan(6, 5), 85_700 - correction);
        foreach (var slot in new[] { 12, 22, 40, 60, 80, 90 })
            right[slot] = PcrOnly(0, 85_700 + (slot - 2) * 100 - correction, OtherVideo);
        right[rightCut] = Pes(OtherVideo, 1, secondPts + duration, 3_000, 0x5A);
        right[7] = Fragment(OtherVideo, 9, false, [0x55]);
        right[7][1] |= 0x80; // 调整后段开头的发包节奏时，原有的损坏视频包必须留在原位。
        right[15] = TableProbeData.Padding();
        if (!onlyOneSlot)
        {
            right[13] = TableProbeData.Padding();
            right[14] = TableProbeData.Padding();
        }

        byte[] leftEnglish = eac3AndLatm ? [.. Eac3Frame(0x31), .. Eac3Frame(0x32, dependent: true)] : Mp2Frame(0x31);
        byte[] rightEnglish = eac3AndLatm ? [.. Eac3Frame(0x33), .. Eac3Frame(0x34, dependent: true)] : Mp2Frame(0x33);
        if (eac3AndLatm)
        {
            left[60] = Fragment(English, 8, true, TimestampedPes(firstPts, leftEnglish.AsSpan(0, 72)));
            byte[] continuation = [0, 0, 1, 0xBD, 0, 59, 0x80, 0, 0, .. leftEnglish.AsSpan(72)];
            left[62] = Fragment(English, 9, true, continuation);
            left[10] = Fragment(French, 11, true, TimestampedPes(firstPts - 1_920, LatmFrame(0x40, withConfig: true)));
            right[10] = Fragment(OtherFrench, 2, true, TimestampedPes(secondPts - 1_920, LatmFrame(0x40, withConfig: true)));
        }
        else
            left[60] = Fragment(English, 8, true, TimestampedPes(firstPts, leftEnglish));
        left[61] = Fragment(French, 12, true, TimestampedPes(firstPts, eac3AndLatm ? LatmFrame(0x41) : AdtsFrame(0x41)));
        right[83] = Fragment(OtherEnglish, 1, true, TimestampedPes(secondPts, rightEnglish));
        var rightFrench = eac3AndLatm ? LatmFrame(0x42) : AdtsFrame(0x42);
        right[84] = Fragment(OtherFrench, 3, true, TimestampedPes(secondPts, rightFrench));

        using var files = new TableProbeData.Files(left.SelectMany(packet => packet).ToArray());
        var other = Path.Combine(files.DirectoryPath, "right.ts");
        await File.WriteAllBytesAsync(other, right.SelectMany(packet => packet).ToArray());
        TsJoinSpan[] spans =
        [
            new(files.Source, 2 * PacketSize, leftCut * PacketSize, 1, Video, [English, French], VideoLastFrameDuration90k: duration)
                { VideoPresentationWindow = (firstPts, seam) },
            new(other, 2 * PacketSize, rightCut * PacketSize, 7, OtherVideo, [OtherEnglish, OtherFrench], VideoLastFrameDuration90k: duration)
                { VideoPresentationWindow = (secondPts, secondPts + duration) }
        ];
        var service = new TsJoinService(NoOverwriteMediaFileAccess.Instance);
        if (onlyOneSlot)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareAsync(spans, default, alignAudio: true));
            Assert.Equal(TsJoinError.AudioInterleave, TsJoinFailure.From(error)?.Code);
            Assert.Contains("null slots", error.Message);
            return;
        }

        var prepared = await service.PrepareAsync(spans, default, alignAudio: true);
        using var output = new MemoryStream();
        await prepared.WriteAsync(output, null, default);
        var packets = output.ToArray().Chunk(PacketSize).ToArray();
        var clocks = packets.Select((packet, slot) => (Clock: TsPacketParser.Parse(packet), Packet: packet, Slot: slot))
            .Where(item => item.Clock is { Pid: Video, HasPcr: true })
            .ToDictionary(item => TsTimestampFieldCodec.ReadPcrBase(item.Packet.AsSpan(6, 5)), item => item.Slot);
        var rightStart = clocks[85_700];
        Assert.Equal(5, clocks[85_500] - clocks[85_000]);
        Assert.Equal(2, rightStart - clocks[85_500]);
        Assert.Equal(10, clocks[86_700] - rightStart); // 这 10 个包间隔包括改写后的 PAT 和 PMT 所占的位置。
        Assert.Equal(0, TsPacketParser.Parse(packets[rightStart + 3]).Pid);
        Assert.Equal(Pmt, TsPacketParser.Parse(packets[rightStart + 4]).Pid);
        Assert.True(TsPacketParser.Parse(packets[rightStart + 5]).TransportError);
        Assert.Equal(new[] { firstPts, seam }, TrackPayloads(output, Video).Where(packet => !TsPacketParser.Parse(packet).TransportError).Select(ReadPts));
        AssertAudioPes(firstPts, eac3AndLatm ? leftEnglish[..72] : leftEnglish, packets[rightStart + 11]);
        AssertAudioPes(firstPts, eac3AndLatm ? LatmFrame(0x41, withConfig: true) : AdtsFrame(0x41), packets[rightStart + 12]);
        if (eac3AndLatm)
            AssertAudioPes(null, leftEnglish[72..], packets[rightStart + 13]);
        var outputEnglish = TrackPayloads(output, English);
        Assert.Equal(eac3AndLatm ? 3 : 2, outputEnglish.Length);
        AssertAudioPes(seam, rightEnglish, outputEnglish[^1]);
        var outputFrench = TrackPayloads(output, French);
        Assert.Equal(2, outputFrench.Length);
        AssertAudioPes(seam, rightFrench, outputFrench[^1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdtsDoubleCutUsesOriginalSlotsUnlessThePesHasADuplicate(bool duplicateTail)
    {
        const long frameDuration = 1_920;
        const long startPts = 90_000;
        const long endPts = startPts + 2 * frameDuration;
        var firstKept = AdtsFrame(0x71);
        var lastKept = AdtsFrame(0x72);
        var pes = TimestampedPes(startPts - frameDuration, [.. AdtsFrame(0x70), .. firstKept, .. lastKept, .. AdtsFrame(0x73)], 0xC0);
        // 重组后的 PES 共 174 字节，仍能装入原来的两个 TS 包，且两个包都有有效载荷。
        const int firstSlotPayload = 168;
        var firstSlot = Fragment(English, 14, true, pes.AsSpan(0, firstSlotPayload));
        var lastSlot = Fragment(English, 15, false, pes.AsSpan(firstSlotPayload));
        byte[][] duplicates = duplicateTail ? [lastSlot.ToArray()] : [];
        byte[][] packets =
        [
            .. ProgramTables(1, Pmt, Video, new TsPsiSectionBuilder.PmtStream(English, Audio("eng", TsStreamTypes.Aac))),
            Pes(Video, 0, startPts, 3_000, 0x51), firstSlot, PcrOnly(0, 82_000), lastSlot, .. duplicates,
            PcrOnly(0, 83_000), Pes(Video, 1, endPts, 3_000, 0x52)
        ];
        // 两个保留的音频包之后的 PCR 分别为 82,000 和 83,000，均早于解码时间 90,000。
        var sourceBytes = packets.SelectMany(packet => packet).ToArray();
        using var files = new TableProbeData.Files(sourceBytes);
        TsJoinSpan[] spans =
        [
            new(files.Source, 0, (packets.Length - 1) * PacketSize, 1, Video, [English], VideoLastFrameDuration90k: endPts - startPts)
                { VideoPresentationWindow = (startPts, endPts) }
        ];
        var service = new TsJoinService(NoOverwriteMediaFileAccess.Instance);
        if (duplicateTail)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                service.PrepareAsync(spans, CancellationToken.None, alignAudio: true));
            var failure = Assert.IsType<TsJoinFailure>(TsJoinFailure.From(error));
            Assert.Equal(TsJoinError.AudioWindow, failure.Code);
            Assert.Equal(English, failure.Pid);
            Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(files.Source));
        }

        var prepared = await service.PrepareAsync(spans, CancellationToken.None, alignAudio: !duplicateTail);
        using var output = new MemoryStream();
        await prepared.WriteAsync(output, null, CancellationToken.None);
        var audio = TrackPayloads(output, English);
        if (duplicateTail)
        {
            Assert.Collection(audio, packet => Assert.Equal(firstSlot, packet), packet => Assert.Equal(lastSlot, packet),
                packet => Assert.Equal(lastSlot, packet));
            return;
        }

        Assert.Equal(new[] { 14, 15 }, audio.Select(packet => TsPacketParser.Parse(packet).ContinuityCounter));
        AssertAudioPes(startPts, [.. firstKept, .. lastKept], audio);
    }

    /// <summary>
    /// 分段封装后首尾相连的录像，每段开头的连续计数重新开始。切点旁的计数跳变处，前后的音频时间戳接得上就没有丢包；
    /// 接不上时，不能证明切点前后的音频完整。
    /// </summary>
    [Theory]
    [InlineData(true, 0, false, false)]
    [InlineData(true, 9, false, false)] // 新一段的计数恰好与前一个包相同。
    [InlineData(true, 0, true, false)]
    [InlineData(false, 0, false, false)]
    [InlineData(false, 8, false, false)]
    [InlineData(false, 0, true, false)]
    [InlineData(false, 0, false, true)]
    public async Task AudioCutsFollowTimestampsAcrossCounterRestarts(bool atEnd, int counter, bool discontinuity, bool lost)
    {
        const long step = 1_920;
        const long start = 90_000;
        const long end = start + 2 * step;
        // 起点前的一帧、片段内的两帧；计数在片段的最后一帧或第一帧处重新开始。
        byte[] Aac(int index, int value) => Fragment(English, value, true,
            TimestampedPes(start + (index - 1) * step - (lost && index == 0 ? step : 0), AdtsFrame((byte)(0x70 + index)), 0xC0));
        var audio = atEnd ? new[] { Aac(0, 8), Aac(1, 9), Aac(2, counter) } : [Aac(0, 8), Aac(1, counter), Aac(2, counter + 1)];
        if (discontinuity)
            audio[atEnd ? 2 : 1][5] |= 0x80;
        byte[][] packets =
        [
            .. ProgramTables(1, Pmt, Video, new TsPsiSectionBuilder.PmtStream(English, Audio("eng", TsStreamTypes.Aac))),
            audio[0], Pes(Video, 0, start, 3_000, 0x51), audio[1], PcrOnly(0, 82_000), audio[2], PcrOnly(0, 83_000)
        ];
        using var files = new TableProbeData.Files(packets.SelectMany(packet => packet).ToArray());
        var service = new TsJoinService(NoOverwriteMediaFileAccess.Instance);
        TsJoinSpan[] spans =
        [
            new(files.Source, 0, packets.Length * PacketSize, 1, Video, [English], VideoLastFrameDuration90k: 2 * step)
                { VideoPresentationWindow = (start, end) }
        ];
        if (lost)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                service.PrepareAsync(spans, CancellationToken.None, alignAudio: true));
            Assert.Equal(TsJoinError.AudioWindow, TsJoinFailure.From(error)?.Code);
            return;
        }

        var prepared = await service.PrepareAsync(spans, CancellationToken.None, alignAudio: true);
        using var output = new MemoryStream();
        await prepared.WriteAsync(output, null, CancellationToken.None);
        // 来源中的计数跳变和标志原样保留。
        Assert.Equal(audio[1..], TrackPayloads(output, English));
    }

    /// <summary>计数跳变后以依赖子流开头时，不能把它接到跳变前的主帧上。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Eac3FrameDoesNotContinueAcrossACounterRestart(bool dependentFirst)
    {
        const long duration = 2_880;
        const long start = 90_000;
        const long end = start + duration;
        var next = Eac3Frame(0x33);
        byte[][] packets =
        [
            .. ProgramTables(1, Pmt, Video, new TsPsiSectionBuilder.PmtStream(English, new() { StreamType = TsStreamTypes.Eac3 })),
            Pes(Video, 0, start, 3_000, 0x51),
            Fragment(English, 7, true, TimestampedPes(start, Eac3Frame(0x31))), PcrOnly(0, 82_000),
            Fragment(English, 0, true, TimestampedPes(end, dependentFirst ? [.. Eac3Frame(0x32, dependent: true), .. next] : next)),
            PcrOnly(0, 83_000), Pes(Video, 1, end, 3_000, 0x52)
        ];
        using var files = new TableProbeData.Files(packets.SelectMany(packet => packet).ToArray());
        var service = new TsJoinService(NoOverwriteMediaFileAccess.Instance);
        TsJoinSpan[] spans =
        [
            new(files.Source, 0, (packets.Length - 1) * PacketSize, 1, Video, [English], VideoLastFrameDuration90k: duration)
                { VideoPresentationWindow = (start, end) }
        ];
        if (dependentFirst)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                service.PrepareAsync(spans, CancellationToken.None, alignAudio: true));
            Assert.Equal(TsJoinError.AudioWindow, TsJoinFailure.From(error)?.Code);
            return;
        }

        var prepared = await service.PrepareAsync(spans, CancellationToken.None, alignAudio: true);
        using var output = new MemoryStream();
        await prepared.WriteAsync(output, null, CancellationToken.None);
        AssertAudioPes(start, Eac3Frame(0x31), Assert.Single(TrackPayloads(output, English)));
    }

    [Fact]
    public async Task AdjacentAudioCutsCannotRewriteTheSameOriginalPesTwice()
    {
        const long start = 90_000;
        const long step = 1_920;
        byte[][] prefix = ProgramTables(1, Pmt, Video,
            new TsPsiSectionBuilder.PmtStream(English, Audio("eng", TsStreamTypes.Aac)));
        var audio = TimestampedPes(start - step,
            [.. AdtsFrame(0x70), .. AdtsFrame(0x71), .. AdtsFrame(0x72), .. AdtsFrame(0x73)], 0xC0);
        byte[][] first =
        [
            Pes(Video, 0, start, 3_000, 0x51), Fragment(English, 14, true, audio.AsSpan(0, 168)), PcrOnly(0, 82_000)
        ];
        byte[][] next =
        [
            Pes(Video, 1, start + step, 3_000, 0x52), Fragment(English, 15, false, audio.AsSpan(168)), PcrOnly(1, 84_000)
        ];
        using var files = new TableProbeData.Files(prefix.Concat(first).Concat(next)
            .Append(Pes(Video, 2, start + 2 * step, 3_000, 0x53)).SelectMany(packet => packet).ToArray());
        var seam = (prefix.Length + first.Length) * PacketSize;
        var end = seam + next.Length * PacketSize;
        var service = new TsJoinService(NoOverwriteMediaFileAccess.Instance);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareAsync(
        [
            new(files.Source, 0, seam, 1, Video, [English], VideoLastFrameDuration90k: step)
                { VideoPresentationWindow = (start, start + step) },
            new(files.Source, seam, end, 1, Video, [English], VideoLastFrameDuration90k: step)
                { VideoPresentationWindow = (start + step, start + 2 * step) }
        ], CancellationToken.None, alignAudio: true));
        Assert.Equal(TsJoinError.AudioWindow, TsJoinFailure.From(error)?.Code);
        Assert.Contains("same original audio packet slots", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Eac3CutChecksTheDependentFrameAgainstItsPrimaryTimestamp(bool lateDependent)
    {
        const long startPts = 90_000;
        const long duration = 2_880;
        const long endPts = startPts + duration;
        var primary = Eac3Frame(0x31);
        var dependent = Eac3Frame(0x32, dependent: true);
        byte[][] packets =
        [
            .. ProgramTables(1, Pmt, Video, new TsPsiSectionBuilder.PmtStream(English, new() { StreamType = TsStreamTypes.Eac3 })),
            Pes(Video, 0, startPts, 3_000, 0x51),
            Fragment(English, 7, true, TimestampedPes(startPts, primary)), PcrOnly(0, 82_000),
            // 第二个 PES 先承载上一主帧的依赖子流，再承载新主帧。该 PES 的 PTS 对应新主帧。
            Fragment(English, 8, true, TimestampedPes(endPts, [.. dependent, .. Eac3Frame(0x33)])),
            PcrOnly(0, lateDependent ? 90_100 : 83_000), Pes(Video, 1, endPts, 3_000, 0x52)
        ];
        using var files = new TableProbeData.Files(packets.SelectMany(packet => packet).ToArray());
        var service = new TsJoinService(NoOverwriteMediaFileAccess.Instance);
        TsJoinSpan[] spans =
        [
            new(files.Source, 0, (packets.Length - 1) * PacketSize, 1, Video, [English], VideoLastFrameDuration90k: duration)
                { VideoPresentationWindow = (startPts, endPts) }
        ];
        if (lateDependent)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                service.PrepareAsync(spans, CancellationToken.None, alignAudio: true));
            var failure = Assert.IsType<TsJoinFailure>(TsJoinFailure.From(error));
            Assert.Equal(TsJoinError.AudioInterleave, failure.Code);
            Assert.Equal(English, failure.Pid);
            return;
        }

        var prepared = await service.PrepareAsync(spans, CancellationToken.None, alignAudio: true);
        using var output = new MemoryStream();
        await prepared.WriteAsync(output, null, CancellationToken.None);

        Assert.Collection(TrackPayloads(output, English), packet => AssertAudioPes(startPts, primary, packet),
            packet => AssertAudioPes(null, dependent, packet));
    }

    [Fact]
    public async Task LatmFirstRetainedFrameAnnouncesTheInheritedConfigOnlyOnce()
    {
        const long duration = 1_920;
        const long startPts = 90_000;
        const long seamPts = startPts + duration;
        const long endPts = seamPts + duration;
        byte[][] prefix =
        [
            .. ProgramTables(1, Pmt, Video, new TsPsiSectionBuilder.PmtStream(English, Audio("eng", TsStreamTypes.AacLatm))),
            Fragment(English, 4, true, TimestampedPes(startPts - duration, LatmFrame(0x61, withConfig: true), 0xC0))
        ];
        byte[][] first =
        [
            // 首个保留的音频 PES 可利用所在 TS 包适配字段中的填充空间补写配置。
            Pes(Video, 0, startPts, 3_000, 0x51), Fragment(English, 5, true, TimestampedPes(startPts, LatmFrame(0x62), 0xC0)),
            PcrOnly(0, startPts - 8_000)
        ];
        var secondAudio = Fragment(English, 6, true, TimestampedPes(seamPts, LatmFrame(0x63), 0xC0));
        byte[][] second = [Pes(Video, 1, seamPts, 3_000, 0x52), secondAudio, PcrOnly(1, seamPts - 8_000)];
        var endVideo = Pes(Video, 2, endPts, 3_000, 0x53);
        using var files = new TableProbeData.Files(prefix.Concat(first).Concat(second).Append(endVideo)
            .SelectMany(packet => packet).ToArray());
        long start = prefix.Length * PacketSize;
        long seam = start + first.Length * PacketSize;
        long end = seam + second.Length * PacketSize;
        var prepared = await new TsJoinService(NoOverwriteMediaFileAccess.Instance).PrepareAsync(
        [
            new(files.Source, start, seam, 1, Video, [English], VideoLastFrameDuration90k: duration)
                { VideoPresentationWindow = (startPts, seamPts) },
            new(files.Source, seam, end, 1, Video, [English], VideoLastFrameDuration90k: duration)
                { VideoPresentationWindow = (seamPts, endPts) }
        ], CancellationToken.None, alignAudio: true);
        using var output = new MemoryStream();
        await prepared.WriteAsync(output, null, CancellationToken.None);

        Assert.Collection(TrackPayloads(output, English),
            packet => AssertAudioPes(startPts, LatmFrame(0x62, withConfig: true), packet),
            packet => Assert.Equal(secondAudio, packet));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClockEpochRejectsLargeResetsButAcceptsWrapAndReorderedPts(bool resets)
    {
        const long wrap = 1L << 33;
        var firstPts = resets ? 180_000_000 : wrap - 18_000;
        var tei = Pes(Video, 1, 300_000_000, 3_000, 0x42);
        tei[1] |= 0x80;
        var next = Pes(Video, 2, 9_000, 3_000, 0x43);
        if (resets)
        {
            // 保持 PCR 连续，单独验证预检能否识别有效 PTS/DTS 的大幅回退。
            next[5] |= 0x80;
            TsTimestampFieldCodec.WritePcrBase(next.AsSpan(6, 5), firstPts);
        }
        else
        {
            TsTimestampFieldCodec.WritePcrBase(next.AsSpan(6, 5), wrap - 18_000);
            TsTimestampFieldCodec.RewritePesTimestamps(next, wrap - 18_000 - Timestamp(next, 26), 26, -1);
        }
        var leading = Pes(Video, 3, wrap - 9_000, 3_000, 0x44);
        TsTimestampFieldCodec.WritePcrBase(leading.AsSpan(6, 5), wrap - 9_000);
        byte[][] packets = [.. ProgramTables(1, Pmt, Video), Pes(Video, 0, firstPts, 3_000, 0x41), tei, next];
        if (!resets)
            packets = [.. packets, leading, Pes(Video, 4, 18_000, 3_000, 0x45)];
        using var files = new TableProbeData.Files(packets.SelectMany(packet => packet).ToArray());
        var service = new TsJoinService(NoOverwriteMediaFileAccess.Instance);
        TsJoinSpan[] spans = [new(files.Source, 0, -1, 1, Video, [])];
        if (resets)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareAsync(spans, CancellationToken.None));
            Assert.Contains("timestamp epoch", error.Message);
        }
        else
        {
            var prepared = await service.PrepareAsync(spans, CancellationToken.None);
            using var output = new MemoryStream();
            await prepared.WriteAsync(output, null, CancellationToken.None);
            Assert.Equal(tei, TrackPayloads(output, Video)[1]);
        }
    }

    [Fact]
    public async Task NativeRangeReportsBothScansByBytesWithinTheRange()
    {
        using var output = new MemoryStream { Position = 10 * PacketSize };
        using var writer = new TsNativeJoinWriter(output);
        using var range = writer.BeginRange(new("source.ts", 0, -1, 1, Video, [Video]), default, null);
        var tables = ProgramTables(1, Pmt, Video);
        foreach (var packet in tables)
            range.Write(packet);
        // 一整块加半块，首块在每遍扫描中占 2/3。
        var packetCount = TsJoinService.BufferSize / PacketSize * 3 / 2;
        for (var i = 0; i < packetCount - tables.Length; i++)
            range.Write(Pes(Video, i & 15, 90_000 + i * 3_000, 3_000, 0x41));

        var progress = new ProgressLog();
        await writer.CompleteRangeAsync(range, progress, default);

        Assert.Equal(new[] { 100.0 / 3, 50, 50 + 100.0 / 3, 100 }, progress);
    }

    private sealed class ProgressLog : List<double>, IProgress<double>
    {
        public void Report(double value) => Add(value);
    }

    private static byte[][] Tables(int program, int pmt, int video, int english, int french, bool sameLanguage = false,
        byte audioType = TsStreamTypes.Mpeg1Audio) => ProgramTables(program, pmt, video,
        new(english, Audio("eng", audioType)), new(french, Audio(sameLanguage ? "eng" : "fra", audioType)));

    private static byte[][] ProgramTables(int program, int pmt, int video, params TsPsiSectionBuilder.PmtStream[] tracks) =>
    [
        TableProbeData.Section(0, TsPsiSectionBuilder.BuildPat(program, 0, [new(program, pmt)])),
        TableProbeData.Section(pmt, TsPsiSectionBuilder.BuildPmt(program, 0, video, [],
            [new(video, new TsStreamDefinition { StreamType = TsStreamTypes.H264 }), .. tracks]))
    ];

    private static TsStreamDefinition Audio(string language, byte audioType) => new()
    {
        StreamType = audioType,
        Descriptors = [0x0A, 4, (byte)language[0], (byte)language[1], (byte)language[2], 0]
    };

    private static byte[] Pes(int pid, int counter, long pts, long decodeDelay, byte marker)
    {
        var video = decodeDelay != 0;
        var packet = TableProbeData.Padding();
        packet[1] = (byte)(0x40 | (pid >> 8));
        packet[2] = (byte)pid;
        packet[3] = (byte)(0x30 | counter);
        packet[4] = 7;
        packet[5] = (byte)(video ? 0x10 : 0);
        if (video)
        {
            packet[10] = 0x7E;
            packet[11] = 0;
            TsTimestampFieldCodec.WritePcrBase(packet.AsSpan(6, 5), pts - 9_000);
        }
        byte[] header = [0, 0, 1, video ? (byte)0xE0 : (byte)0xC0, 0, 170, 0x80, 0xC0, 10,
            0x31, 0, 1, 0, 1, 0x11, 0, 1, 0, 1];
        header.CopyTo(packet, 12);
        TsTimestampFieldCodec.RewritePesTimestamps(packet, pts, 21, -1);
        TsTimestampFieldCodec.RewritePesTimestamps(packet, pts - decodeDelay, 26, -1);
        packet[31] = marker;
        return packet;
    }

    private static byte[] Fragment(int pid, int counter, bool start, ReadOnlySpan<byte> payload)
    {
        var packet = TableProbeData.Padding();
        packet[1] = (byte)((start ? 0x40 : 0) | (pid >> 8));
        packet[2] = (byte)pid;
        packet[3] = (byte)(0x30 | counter);
        packet[4] = (byte)(183 - payload.Length);
        packet[5] = 0;
        payload.CopyTo(packet.AsSpan(PacketSize - payload.Length));
        return packet;
    }

    private static byte[] TimestampedPes(long pts, ReadOnlySpan<byte> body, byte streamId = 0xBD)
    {
        var length = 8 + body.Length;
        byte[] pes = [0, 0, 1, streamId, (byte)(length >> 8), (byte)length, 0x80, 0x80, 5, 0x21, 0, 1, 0, 1, .. body];
        TsTimestampFieldCodec.RewritePesTimestamps(pes, pts, 9, -1);
        return pes;
    }

    private static byte[] Mp2Frame(byte marker)
    {
        var frame = new byte[144];
        // MPEG-1 Layer II 单声道，48 kHz，48 kbit/s，每帧 1,152 个采样点。
        ReadOnlySpan<byte> header = [0xFF, 0xFD, 0x24, 0xC0];
        header.CopyTo(frame);
        frame[^1] = marker;
        return frame;
    }

    private static byte[] AdtsFrame(byte marker)
    {
        var frame = new byte[80];
        // 48 kHz 双声道 AAC-LC，每帧含一个原始数据块，不带 CRC，帧长 80 字节。
        ReadOnlySpan<byte> header = [0xFF, 0xF1, 0x4C, 0x80, 0x0A, 0x1F, 0xFC];
        header.CopyTo(frame);
        frame[^1] = marker;
        return frame;
    }

    private static byte[] Eac3Frame(byte marker, bool dependent = false)
    {
        var frame = new byte[64];
        // 采样率 48 kHz，每帧 6 个音频块，子流 ID 为 0，未写入可选的码流信息（BSI）字段。
        ReadOnlySpan<byte> header = [0x0B, 0x77, dependent ? (byte)0x40 : (byte)0, 31, 0x34, 0x87, 0xC0];
        header.CopyTo(frame);
        frame[^4] = marker;
        return frame;
    }

    // 48 kHz 双声道 AAC-LC，用一个标记字节代替音频数据。长度字段和标记各占 8 位，均未按字节对齐。
    private static byte[] LatmFrame(byte marker, bool withConfig = false) => withConfig
        ? [0x56, 0xE0, 8, 0x20, 0, 0x11, 0x90, 0, 0, (byte)(0x08 | (marker >> 5)), (byte)(marker << 3)]
        : [0x56, 0xE0, 3, 0x80, (byte)(0x80 | (marker >> 1)), (byte)(marker << 7)];

    private static void AssertAudioPes(long? pts, byte[] body, params byte[][] packets)
    {
        Assert.True(TsPacketParser.Parse(packets[0]).PayloadStart);
        Assert.DoesNotContain(packets.Skip(1), packet => TsPacketParser.Parse(packet).PayloadStart);
        var pes = packets.SelectMany(packet => packet[TsPacketParser.Parse(packet).PayloadOffset..]).ToArray();
        Assert.Equal(pes.Length - 6, (pes[4] << 8) | pes[5]);
        if (pts is { } expectedPts)
        {
            Assert.True(TsTimestampFieldCodec.HasValidPesTimestampHeader(pes, out _));
            Assert.Equal(expectedPts, Timestamp(pes, 9));
        }
        else
        {
            Assert.Equal(0, pes[7] >> 6);
            Assert.Equal(0, pes[8]);
        }
        Assert.Equal(body, pes[(9 + pes[8])..]);
    }

    private static byte[] Ac3(int counter, long pts, int pid = English)
    {
        var frame = Enumerable.Repeat((byte)0x3C, 128).ToArray();
        byte[] header = [0x0B, 0x77, 0, 0, 0, 0x40, 0]; // 采样率 48 kHz，每帧 1,536 个采样点，对应 2,880 个时钟周期。
        header.CopyTo(frame, 0);
        return Fragment(pid, counter, true, TimestampedPes(pts, frame));
    }

    private static byte[] PcrOnly(int counter, long pcr, int pid = Video)
    {
        var packet = TableProbeData.Padding();
        packet[1] = (byte)(pid >> 8);
        packet[2] = (byte)(pid & 255);
        packet[3] = (byte)(0x20 | counter);
        packet[4] = 183;
        packet[5] = 0x10;
        packet[10] = 0x7E;
        packet[11] = 0;
        TsTimestampFieldCodec.WritePcrBase(packet.AsSpan(6, 5), pcr);
        return packet;
    }

    private static byte[][] TrackPayloads(MemoryStream output, int pid) => output.ToArray().Chunk(PacketSize)
        .Where(packet => TsPacketParser.Parse(packet) is { HasPayload: true } info && info.Pid == pid).ToArray();

    private static long ReadPts(byte[] packet) => Timestamp(packet, TsPacketParser.Parse(packet).PayloadOffset + 9);

    private static long Timestamp(byte[] packet, int offset) => TsTimestampFieldCodec.ReadPesTimestamp(packet.AsSpan(offset, 5));
}
