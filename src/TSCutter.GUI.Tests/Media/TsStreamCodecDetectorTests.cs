using TSCutter.GUI.Tests.FFmpeg;
using Xunit;

namespace TSCutter.GUI.Tests.Media;

public sealed class TsStreamCodecDetectorTests
{
    [Fact]
    public async Task IdentifiesSubtitlePagesOnlyFromCompletePrivatePes()
    {
        byte[] subtitle = [0x20, 0, 0x0F, 0x10, 0, 7, 0, 2, 30, 3,
            0x0F, 0x80, 0, 7, 0, 0, 0xFF];
        var result = await DetectPrivatePes(subtitle);
        Assert.Equal(TsRemuxStreamCodec.DvbSubtitle, result.Codec);
        Assert.Equal(new TsRemuxSubtitlePage(7, 7), result.SubtitlePage);
        Assert.Null((await DetectPrivatePes(subtitle[..^1])).Codec);

        // 图文字幕页 123，地址和页码为 Hamming(8,4) 码字。
        byte[] teletext = [0x10, 0x03, 44, 0xE7, 0xE4, 0x40, 0xA8, 0x7A, 0x92, .. new byte[38]];
        result = await DetectPrivatePes(teletext);
        Assert.Equal(TsRemuxStreamCodec.DvbTeletext, result.Codec);
        Assert.Equal(new TsRemuxSubtitlePage(0x123, 0), result.SubtitlePage);
        teletext[1] = 0x02;
        result = await DetectPrivatePes(teletext);
        Assert.Equal(TsRemuxStreamCodec.DvbTeletext, result.Codec);
        Assert.Null(result.SubtitlePage);

        static async Task<TsCodecDetectionResult> DetectPrivatePes(byte[] body)
        {
            var packets = Packetize(body, 0x101, streamId: 0xBD);
            using var input = new MemoryStream(packets.SelectMany(packet => packet).ToArray());
            var results = await TsStreamCodecDetector.DetectAsync(input, TsPacketLayout.FromPacketOffset(188, 0), [0x101]);
            return results[0x101];
        }
    }

    [Theory]
    [InlineData("22668F0021C1485953D8800200002B04C4A10C4499A0452248118483", TsRemuxStreamCodec.Avs2)]
    [InlineData("22668BC0143814A2D13E1200240815F9F820C282020CE0780221", TsRemuxStreamCodec.Avs3)]
    public async Task DistinguishesAvsSequencesWithTheSameProfileAndLevel(string header, TsRemuxStreamCodec expected)
    {
        // 两者均为 0x22 / 0x66，且 PES 中没有 PMT 提示。
        byte[] data = [0, 0, 1, 0xB0, .. Convert.FromHexString(header), 0, 0, 1, 0xB3,
            0xFF, 0xFF, 0xFF, 0xFF, 0x31, 0x92, 0x32, 0xB4, 0x21, 0x25];
        using var input = new MemoryStream(Packetize(data, 0x101).SelectMany(packet => packet).ToArray());
        var results = await TsStreamCodecDetector.DetectAsync(input, TsPacketLayout.FromPacketOffset(188, 0), [0x101]);
        Assert.Equal(expected, results[0x101].Codec);
        Assert.Null(AvsGopJoinProbe.IdentifySequence(data.AsSpan(4, 10)));
    }

    [NativeMediaFact]
    public async Task StopsAfterIdentifyingTracksAndCapsReadsForMissingPids()
    {
        var packets = Packetize(MpegAudioFrames(), 0x101);
        using var input = new LargeRecording(packets.SelectMany(packet => packet).ToArray());
        var layout = TsPacketLayout.FromPacketOffset(TsPacket.Size, 0);
        var results = await TsStreamCodecDetector.DetectAsync(input, layout, [0x101]);
        Assert.Equal(TsRemuxStreamCodec.Mpeg1Audio, results[0x101].Codec);
        Assert.InRange(input.Position, 1L, 1024 * 1024L);

        results = await TsStreamCodecDetector.DetectAsync(input, layout, [0x101, 0x102]);
        Assert.Equal(TsRemuxStreamCodec.Mpeg1Audio, results[0x101].Codec);
        Assert.Equal(TsCodecDetectionStatus.NoPayload, results[0x102].Status);
        Assert.InRange(input.Position, TsStreamCodecDetector.MaximumReadBytes - TsPacket.Size + 1,
            TsStreamCodecDetector.MaximumReadBytes);
    }

    // 只在内存中保存少量真实包，其余位置用空包填充，越过探测上限就立即失败。
    private sealed class LargeRecording(byte[] prefix) : MemoryStream
    {
        public override long Length => 100L * 1024 * 1024 * 1024;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Assert.True(Position + buffer.Length <= 20 * 1024 * 1024);
            buffer.Span.Fill(0xFF);
            for (var offset = 0; offset < buffer.Length; offset += TsPacket.Size)
            {
                buffer.Span[offset] = 0x47;
                buffer.Span[offset + 1] = 0x1F;
                buffer.Span[offset + 3] = 0x10;
            }
            if (Position == 0)
                prefix.CopyTo(buffer);
            Position += buffer.Length;
            return ValueTask.FromResult(buffer.Length);
        }
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts", TsRemuxStreamCodec.H264)]
    [InlineData("hevc-idr.ts", TsRemuxStreamCodec.Hevc)]
    [InlineData("mpeg2.ts", TsRemuxStreamCodec.Mpeg2Video)]
    public async Task DetectsVideoFromPayloadWithoutUsingItsDeclaration(string name, TsRemuxStreamCodec codec)
    {
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name);
        var catalog = await new TsStreamAnalyzer().AnalyzeAsync(source);
        var pid = catalog.Programs.Values.SelectMany(program => program.StreamDefinitions)
            .First(stream => TsStreamTypes.IsVideo(stream.Value.StreamType)).Key;
        var results = await TsStreamCodecDetector.DetectAsync(source, [pid]);
        Assert.Equal(new(TsCodecDetectionStatus.Detected, codec), results[pid]);
    }

    [NativeMediaFact]
    public async Task HandlesSplitPesHeadersCrossPesFramesDuplicatesAndWrongTables()
    {
        var path = Path.Combine(Path.GetTempPath(), $"codec-detection-{Guid.NewGuid():N}.ts");
        try
        {
            var frames = MpegAudioFrames();
            var packets = Packetize(frames, 0x101, duplicate: true);
            var tables = TsProgramTablePacketizer.Create(
                [(0, TsPsiSectionBuilder.BuildPat(1, 0, [new(1, 0x100)])),
                 (0x100, TsPsiSectionBuilder.BuildPmt(1, 0, 0x101, [],
                     [new(0x101, new TsStreamDefinition { StreamType = TsStreamTypes.Hevc })]))],
                TsPacketLayout.FromPacketOffset(188, 0), 0, new int[8192]);
            await File.WriteAllBytesAsync(path, [.. tables, .. packets.SelectMany(packet => packet)]);
            var results = await TsStreamCodecDetector.DetectAsync(path, [0x101, 0x102]);
            Assert.Equal(new(TsCodecDetectionStatus.Detected, TsRemuxStreamCodec.Mpeg1Audio, TsMpegAudioLayer.LayerII),
                results[0x101]);
            Assert.Equal(TsCodecDetectionStatus.NoPayload, results[0x102].Status);

            var encrypted = packets.Select(packet => (byte[])packet.Clone()).ToArray();
            encrypted[^1][3] |= 0x80;
            await File.WriteAllBytesAsync(path, encrypted.SelectMany(packet => packet).ToArray());
            results = await TsStreamCodecDetector.DetectAsync(path, [0x101]);
            Assert.Equal(new(TsCodecDetectionStatus.Scrambled, null), results[0x101]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [NativeMediaFact]
    public async Task DoesNotJoinAudioAcrossLostPacketsAndReportsCodecChanges()
    {
        var path = Path.Combine(Path.GetTempPath(), $"codec-detection-{Guid.NewGuid():N}.ts");
        try
        {
            var packets = Packetize(MpegAudioFrames(), 0x101);
            var damaged = packets.Where((_, index) => index % 5 != 0).ToArray();
            await File.WriteAllBytesAsync(path, damaged.SelectMany(packet => packet).ToArray());
            var results = await TsStreamCodecDetector.DetectAsync(path, [0x101]);
            Assert.Equal(new(TsCodecDetectionStatus.Unknown, null), results[0x101]);

            // 从 AAC 半帧开始，随后在同一连续 PES 序列内切换为 MPEG Audio。
            var aac = new byte[31];
            new byte[] { 0xFF, 0xF1, 0x4C, 0x80, 0x03, 0xFF, 0xFC }.CopyTo(aac, 0);
            byte[] audio = [.. aac[5..], .. Enumerable.Repeat(aac, 64).SelectMany(frame => frame)];
            var second = Packetize(audio, 0x101);
            await File.WriteAllBytesAsync(path, second.SelectMany(packet => packet).ToArray());
            results = await TsStreamCodecDetector.DetectAsync(path, [0x101]);
            Assert.Equal(new(TsCodecDetectionStatus.Detected, TsRemuxStreamCodec.Aac), results[0x101]);

            var mixed = Packetize([.. audio, .. MpegAudioFrames()], 0x101);
            await File.WriteAllBytesAsync(path, mixed.SelectMany(packet => packet).ToArray());
            results = await TsStreamCodecDetector.DetectAsync(path, [0x101]);
            Assert.Equal(new(TsCodecDetectionStatus.ConflictingCodecs, null), results[0x101]);

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                TsStreamCodecDetector.DetectAsync(path, [0x101], cancellationToken: cancelled.Token));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AcceptsEquivalentPrivateAudioDeclarations()
    {
        Assert.True(TsStreamCodecDetector.MatchesDeclaration(new TsStreamDefinition
        {
            StreamType = TsStreamTypes.PrivateData, Descriptors = [0x6A, 1, 0]
        }, TsRemuxStreamCodec.Ac3));
        Assert.False(TsStreamCodecDetector.MatchesDeclaration(new TsStreamDefinition
        {
            StreamType = TsStreamTypes.Mpeg1Audio, Descriptors = [0x6A, 1, 0]
        }, TsRemuxStreamCodec.Ac3));
        Assert.True(TsStreamCodecDetector.MatchesDeclaration(new TsStreamDefinition
        {
            StreamType = TsStreamTypes.Eac3
        }, TsRemuxStreamCodec.Eac3));
        Assert.True(TsStreamCodecDetector.MatchesDeclaration(new TsStreamDefinition
        {
            StreamType = TsStreamTypes.AacLatm, Descriptors = [0x7C, 1, 0x51]
        }, TsRemuxStreamCodec.AacLatm));
        Assert.False(TsStreamCodecDetector.MatchesDeclaration(new TsStreamDefinition
        {
            StreamType = TsStreamTypes.PrivateData, Descriptors = [0x7A, 1, 0, 0x6A, 1, 0]
        }, TsRemuxStreamCodec.Ac3));
        Assert.True(TsStreamCodecDetector.MatchesDeclaration(new TsStreamDefinition
        {
            StreamType = TsStreamTypes.DtsHdMaster
        }, TsRemuxStreamCodec.Dts));
        Assert.False(TsStreamCodecDetector.MatchesDeclaration(new TsStreamDefinition
        {
            StreamType = TsStreamTypes.PrivateData, Descriptors = [0x6A, 1, 0]
        }, TsRemuxStreamCodec.Av3a));
    }

    private static byte[] MpegAudioFrames()
    {
        // MPEG-1 Layer II，128 kb/s、48 kHz，每帧 384 字节；仅用帧结构测试探测，无需解码。
        var frame = new byte[384];
        new byte[] { 0xFF, 0xFD, 0x84, 0 }.CopyTo(frame, 0);
        return Enumerable.Repeat(frame, 64).SelectMany(value => value).ToArray();
    }

    private static List<byte[]> Packetize(byte[] body, int pid, bool duplicate = false, byte streamId = 0xC0)
    {
        var packets = new List<byte[]>();
        var counter = 0;
        // PES 载荷长度不是音频帧长的整倍数，且每个 PES 头分到多个 TS 包。
        for (var start = 0; start < body.Length; start += 1000)
        {
            var length = Math.Min(1000, body.Length - start);
            byte[] pes = [0, 0, 1, streamId, (byte)((length + 3) >> 8), (byte)(length + 3), 0x80, 0, 0,
                .. body.AsSpan(start, length)];
            for (var offset = 0; offset < pes.Length;)
            {
                var count = Math.Min(offset < 9 ? 3 : 184, pes.Length - offset);
                var packet = new byte[188];
                Array.Fill(packet, (byte)0xFF);
                packet[0] = 0x47;
                packet[1] = (byte)((pid >> 8) | (offset == 0 ? 0x40 : 0));
                packet[2] = (byte)pid;
                packet[3] = (byte)((count < 184 ? 0x30 : 0x10) | counter);
                counter = (counter + 1) & 15;
                if (count < 184)
                {
                    packet[4] = (byte)(183 - count);
                    if (packet[4] > 0)
                        packet[5] = 0;
                }
                pes.AsSpan(offset, count).CopyTo(packet.AsSpan(188 - count));
                packets.Add(packet);
                if (duplicate)
                    packets.Add((byte[])packet.Clone());
                offset += count;
            }
        }
        return packets;
    }
}
