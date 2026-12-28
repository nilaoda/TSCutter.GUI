using TSCutter.Core.Editing;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Psi;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Media;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>
/// 关键帧模式合并多段：后一段从非 IDR 关键帧开始时接着前一段编号，解码器不会丢弃画面。
/// 只改切片头中的编号，画面数据、其他轨道和源文件中原有的错误保持不变。
/// </summary>
[Collection("Media file access")]
public sealed class VideoSeamMergeTests
{
    private const int PacketSize = TsPacket.Size;
    private const int VideoPid = 0x100;
    private const int AudioPid = 0x101;

    [NativeMediaTheory("frameaccurate")]
    [InlineData("open-gop-flat.ts", "ts")]
    [InlineData("open-gop-flat.ts", "mkv")]
    [InlineData("open-gop-cavlc.ts", "ts")]
    [InlineData("open-gop-flat.mp4", "mp4")]
    [InlineData("open-gop-flat.mp4", "mkv")]
    [InlineData("hevc-cra.ts", "ts")]
    [InlineData("hevc-cra.mp4", "mp4")]
    public async Task MergedOpenGopClipsShowEveryPicture(string name, string container)
    {
        using var directory = new TemporaryDirectory();
        var output = Path.Combine(directory.Path, "out." + container);
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name);
        Assert.Equal(0, await TSCutter.CLI.CommandLine.RunAsync(["cut", source, "-o", output,
            "--range", "0:1.1", "--range", "2.1:4.1", "--range", "6.1:", "--format", "json"], CancellationToken.None));

        // 段首显示更早的前导画面缺少参考，TS 中仍原样保留，解码后的内容不确定，可能与接缝前的画面相同，不参加比较。
        int[] expected = [.. Enumerable.Range(0, 26), .. Enumerable.Range(50, 51), .. Enumerable.Range(150, 50)];
        var shown = FrameAccurateExportTests.Decode(output, out var errors).Select(frame => frame.Number).ToList();
        Assert.Equal(expected, shown.Where((number, index) => expected.Contains(number) && (index == 0 || shown[index - 1] != number)));
        Assert.InRange(shown.Count - expected.Length, 0, 2);
        Assert.Equal(0, errors);
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData("open-gop-flat.ts", true)]
    [InlineData("hevc-cra.ts", true)]
    [InlineData("h264.ts", false)]
    [InlineData("h264.m2ts", false)]
    [InlineData("mpeg2.ts", false)]
    public async Task OnlySliceHeadersOfAffectedClipsChange(string name, bool rewritten)
    {
        var path = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name);
        var video = await FindVideoPidAsync(path);
        var keys = KeyFramePositions(await File.ReadAllBytesAsync(path), video, TsPacketLayout.Detect(path));
        TsClipMergeRange[] ranges = [new(keys[0], keys[1], 0, 1), new(keys[2], keys[3], 2, 3)];

        var (output, result) = await MergeAsync(path, video, ranges);
        Assert.Equal(output.Length, result.OutputBytes);
        Assert.Equal(rewritten, result.RewrittenVideoHeaders > 0);
        var plain = await MergeWithoutSeamsAsync(path, video, ranges);
        if (rewritten)
            AssertOnlyPayloadChanged(plain, output, video);
        else
            Assert.Equal(plain, output);
    }

    [NativeMediaFact("frameaccurate")]
    public async Task ResultReportsContinuedNumbering()
    {
        using var directory = new TemporaryDirectory();
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "open-gop-flat.mp4");
        var service = new RemuxExportService();
        var settings = new RemuxExportSettings { Container = "mp4", StreamIndices = [0] };
        var first = new RemuxExportSegment(source, 0.08, 1.08, settings);
        var second = new RemuxExportSegment(source, 2.08, 3.08, settings);

        Assert.True((await service.ExportAsync(new(Path.Combine(directory.Path, "merged.mp4"), [first, second])))
            .HasFlag(ExportModifiers.VideoOrderContinued));
        Assert.False((await service.ExportAsync(new(Path.Combine(directory.Path, "single.mp4"), [second])))
            .HasFlag(ExportModifiers.VideoOrderContinued));
    }

    /// <summary>改写后编号可能与前后的零字节组成起始码，需要增加或减少防竞争字节；长度变化不能影响其他数据。</summary>
    [Theory]
    [InlineData(65_516, 300, 3)]
    [InlineData(65_516, 300, 4)]
    [InlineData(200, 65_530, 3)]
    [InlineData(200, 65_530, 4)]
    [InlineData(65_530, 65_530, 3)]
    public async Task EmulationPreventionBytesMayChange(int firstNumber, int secondNumber, int startCode)
    {
        using var directory = new TemporaryDirectory();
        var first = Pictures(firstNumber, 12, startCode, seed: firstNumber);
        var second = Pictures(secondNumber, 40, startCode, seed: secondNumber);
        var (data, positions) = Stream([.. first, .. second]);
        var path = Path.Combine(directory.Path, "source.ts");
        await File.WriteAllBytesAsync(path, data);

        var (output, result) = await MergeAsync(path, VideoPid,
            [new(positions[0], positions[10], 0, 1), new(positions[12], data.Length, 2, 3)]);
        Assert.Equal(output.Length, result.OutputBytes);
        Assert.Equal(80, result.RewrittenVideoHeaders);

        // 其他轨道逐包不变，视频包的连续计数没有跳号。
        Assert.Equal(Packets(data, AudioPid).Where((_, index) => index is < 10 or >= 12).SelectMany(packet => packet[4..]),
            Packets(output, AudioPid).SelectMany(packet => packet[4..]));
        var counters = Packets(output, VideoPid).Select(packet => packet[3] & 15).ToArray();
        Assert.All(Enumerable.Range(1, counters.Length - 1), index => Assert.Equal(counters[index - 1] + 1 & 15, counters[index]));

        Picture[] kept = [.. first[..10], .. second];
        var slices = Slices(output);
        Assert.Equal(kept.Length * 2, slices.Count);
        for (var index = 0; index < slices.Count; index++)
        {
            var (number, order, rest) = slices[index];
            Assert.Equal((firstNumber + index / 2) % 65_536, number);
            Assert.Equal((firstNumber + index / 2) * 2 % 65_536, order);
            Assert.Equal(kept[index / 2].Slices[index % 2], rest);
        }
    }

    /// <summary>源文件原有的 TEI、跳号、重复包、丢包和多余字节原样保留，其后的画面仍按同一差值改写。</summary>
    [Theory]
    [InlineData("tei")]
    [InlineData("tei-header")]
    [InlineData("counter")]
    [InlineData("duplicate")]
    [InlineData("lost")]
    [InlineData("junk")]
    [InlineData("zeros")]
    public async Task ExistingErrorsAreKeptAndDoNotAffectLaterPictures(string damage)
    {
        using var directory = new TemporaryDirectory();
        var (data, positions) = Stream([.. Pictures(100, 12, 4, seed: 1), .. Pictures(900, 40, 4, seed: 2)]);
        var (start, end) = ((int)positions[12], (int)positions[30]);
        byte[] damaged = [.. data[..end], .. Damage(data[end..(int)positions[31]], damage), .. data[(int)positions[31]..]];
        var path = Path.Combine(directory.Path, "source.ts");
        await File.WriteAllBytesAsync(path, damaged);
        TsClipMergeRange[] ranges = [new(positions[0], positions[10], 0, 1), new(start, damaged.Length, 2, 3)];

        var (output, _) = await MergeAsync(path, VideoPid, ranges);
        AssertOnlyPayloadChanged(await MergeWithoutSeamsAsync(path, VideoPid, ranges), output, VideoPid);
        // 损坏处之后的 21 个画面。
        var slices = Slices(output)[^42..];
        for (var index = 0; index < slices.Count; index++)
            Assert.Equal((110 + 19 + index / 2, (110 + 19 + index / 2) * 2), (slices[index].Number, slices[index].Order));
    }

    private static byte[] Damage(byte[] picture, string kind)
    {
        var packets = picture.Chunk(PacketSize).ToList();
        var video = packets.FindIndex(packet => Pid(packet) == VideoPid);
        switch (kind)
        {
            case "tei":
                packets[video + 1][1] |= 0x80;
                packets[video + 1][120] ^= 0x55;
                break;
            case "tei-header":
                packets[video][1] |= 0x80;
                break;
            case "counter":
                packets[video + 1][3] ^= 0x05;
                break;
            case "duplicate":
                packets.Insert(video + 1, [.. packets[video]]);
                break;
            case "lost":
                packets.RemoveAt(video + 1);
                break;
            case "junk":
                packets.Insert(video + 1, [0x47, 0, 0, 1, 0x61, 0x88, 0x80, 0, 0x47, 5, 6]);
                break;
            case "zeros":
                packets[video + 1].AsSpan(20, 100).Clear();
                break;
        }
        return packets.SelectMany(packet => packet).ToArray();
    }

    private static async Task<(byte[] Data, TsClipMergeResult Result)> MergeAsync(string source, int video, TsClipMergeRange[] ranges)
    {
        using var directory = new TemporaryDirectory();
        var output = Path.Combine(directory.Path, "out.ts");
        var result = await new TsClipMergeService().MergeAsync(new TsClipMergeRequest
        {
            SourcePath = source, OutputPath = output, VideoPid = video, Ranges = ranges
        });
        return (await File.ReadAllBytesAsync(output), result);
    }

    private static async Task<byte[]> MergeWithoutSeamsAsync(string path, int video, TsClipMergeRange[] ranges)
    {
        await using var source = File.OpenRead(path);
        var merger = await TsClipMerger.PrepareAsync(source, TsPacketLayout.Detect(path), ranges, new TsClipMergeOptions { VideoPid = video });
        using var output = new MemoryStream();
        await merger.WriteAsync(new TsClipMergeStreamOutput(output), null, null, CancellationToken.None);
        return output.ToArray();
    }

    private static async Task<int> FindVideoPidAsync(string path)
    {
        await using var source = File.OpenRead(path);
        return await TsClipMerger.FindVideoPidAsync(source, 0, null);
    }

    /// <summary>长度相同，且只有视频包的载荷有少量字节不同；包头（TEI、连续计数）、PCR 和其他数据都不变。</summary>
    private static void AssertOnlyPayloadChanged(byte[] expected, byte[] actual, int video)
    {
        Assert.Equal(expected.Length, actual.Length);
        var changed = 0;
        var offset = 0;
        while (offset + PacketSize <= expected.Length)
        {
            // 跳过包之间的多余字节。
            if (expected[offset] != TsPacket.SyncByte || offset + PacketSize < expected.Length && expected[offset + PacketSize] != TsPacket.SyncByte)
            {
                Assert.Equal(expected[offset], actual[offset]);
                offset++;
                continue;
            }
            var before = expected.AsSpan(offset, PacketSize);
            var after = actual.AsSpan(offset, PacketSize);
            var info = TsPacketParser.Parse(before);
            var fixedBytes = info.Pid == video && info.HasPayload ? info.PayloadOffset : PacketSize;
            Assert.True(before[..fixedBytes].SequenceEqual(after[..fixedBytes]));
            for (var index = fixedBytes; index < PacketSize; index++)
                changed += before[index] == after[index] ? 0 : 1;
            offset += PacketSize;
        }
        Assert.InRange(changed, 1, 6 * Slices(actual, video).Count + 6);
    }

    /// <summary>首包中带有序列参数集（H.264、HEVC）或序列头（MPEG-2）的 PES 位置。</summary>
    private static List<long> KeyFramePositions(byte[] data, int pid, TsPacketLayout layout)
    {
        var positions = new List<long>();
        for (var offset = layout.PacketOffset; offset + layout.PacketSize <= data.Length; offset += layout.PacketSize)
        {
            var packet = layout.GetPacketBody(data.AsSpan(), (int)offset);
            var info = TsPacketParser.Parse(packet);
            if (info.Pid == pid && info.PayloadStart && (packet.IndexOf<byte>([0, 0, 1, 0x67]) >= 0 ||
                    packet.IndexOf<byte>([0, 0, 1, 0x42, 1]) >= 0 || packet.IndexOf<byte>([0, 0, 1, 0xB3]) >= 0))
                positions.Add(offset);
        }
        return positions;
    }

    private static int Pid(byte[] packet) => (packet[1] & 0x1F) << 8 | packet[2];

    private static List<byte[]> Packets(byte[] data, int pid) => data.Chunk(PacketSize).Where(packet => Pid(packet) == pid).ToList();

    /// <summary>每个画面两个切片，内容为去掉两个编号后的 RBSP 位串。</summary>
    private sealed record Picture(byte[] Payload, string[] Slices);

    private static Picture[] Pictures(int number, int count, int startCode, int seed)
    {
        var random = new Random(seed);
        return Enumerable.Range(number, count).Select(index =>
        {
            var payload = new List<byte>();
            var slices = new string[2];
            Append(4, 0x67, "0100001000000000" + "00011110" + "1" + "0001101" + "1" + "0001101" + "010" + "0" + "0001011" + "0001001" + "1100" + "1");
            Append(4, 0x68, "1" + "1" + "00" + "1" + "1" + "1" + "0" + "00" + "111" + "000" + "1");
            for (var part = 0; part < 2; part++)
            {
                // 数据中多放小数值，使防竞争字节经常出现。
                var data = string.Concat(Enumerable.Range(0, random.Next(120, 400))
                    .Select(_ => Convert.ToString(random.Next(3) == 0 ? random.Next(256) : random.Next(4), 2).PadLeft(8, '0')));
                var start = (part == 0 ? "1" : "00110") + "0001000" + "1";
                var end = "0" + "1" + data + "1";
                slices[part] = Pad(start + end);
                Append(startCode, 0x61, start + Bits(index) + Bits(index * 2) + end);
            }
            return new Picture([.. payload], slices);

            void Append(int zeros, byte header, string bits)
            {
                var raw = Pad(bits).Chunk(8).Select(item => Convert.ToByte(new string(item), 2)).ToArray();
                var escaped = new byte[raw.Length * 3 / 2 + 2];
                var length = H264Splice.Escape(raw, escaped);
                payload.AddRange([.. new byte[zeros - 1], 1, header, .. escaped[..length]]);
            }
        }).ToArray();

        static string Bits(int value) => Convert.ToString(value & 0xFFFF, 2).PadLeft(16, '0');
    }

    private static string Pad(string bits) => bits.PadRight((bits.Length + 7) / 8 * 8, '0');

    private static (byte[] Data, List<long> Positions) Stream(Picture[] pictures)
    {
        var data = new List<byte>();
        var positions = new List<long>();
        data.AddRange(TableProbeData.Section(0, TsPsiSectionBuilder.BuildPat(1, 0, [new(1, 0x1000)])));
        data.AddRange(TableProbeData.Section(0x1000, TsPsiSectionBuilder.BuildPmt(1, 0, VideoPid, [],
            [new(VideoPid, new TsStreamDefinition { StreamType = TsStreamTypes.H264 })])));
        var counter = 0;
        for (var index = 0; index < pictures.Length; index++)
        {
            positions.Add(data.Count);
            var pts = 90_000L + index * 3_600;
            byte[] pes = [0, 0, 1, 0xE0, 0, 0, 0x80, 0x80, 5, .. Timestamp(pts), .. pictures[index].Payload];
            for (var offset = 0; offset < pes.Length;)
            {
                var pcr = offset == 0;
                var room = pcr ? 176 : 184;
                var count = Math.Min(room, pes.Length - offset);
                var adaptation = 184 - count;
                var packet = new byte[PacketSize];
                Array.Fill(packet, (byte)0xFF);
                packet[0] = TsPacket.SyncByte;
                packet[1] = (byte)(VideoPid >> 8 | (pcr ? 0x40 : 0));
                packet[2] = VideoPid & 0xFF;
                packet[3] = (byte)((adaptation > 0 ? 0x30 : 0x10) | counter++ & 15);
                if (adaptation > 0)
                    packet[4] = (byte)(adaptation - 1);
                if (adaptation > 1)
                    packet[5] = (byte)(pcr ? 0x10 : 0);
                if (pcr)
                    TsTimestampFieldCodec.WritePcrBase(packet.AsSpan(6, 6), pts - 9_000);
                pes.AsSpan(offset, count).CopyTo(packet.AsSpan(PacketSize - count));
                data.AddRange(packet);
                offset += count;
            }
            var other = new byte[PacketSize];
            new Random(index).NextBytes(other);
            new byte[] { TsPacket.SyncByte, AudioPid >> 8, AudioPid & 0xFF, (byte)(0x10 | index & 15) }.CopyTo(other, 0);
            data.AddRange(other);
        }
        return ([.. data], positions);

        static byte[] Timestamp(long value) =>
        [
            (byte)(0x21 | value >> 29 & 0x0E), (byte)(value >> 22), (byte)(value >> 14 | 1), (byte)(value >> 7), (byte)(value << 1 | 1)
        ];
    }

    /// <summary>拼出视频码流并读出各切片的 frame_num、pic_order_cnt_lsb 与其余内容。</summary>
    private static List<(int Number, int Order, string Content)> Slices(byte[] data, int pid = VideoPid)
    {
        var elementary = new List<byte>();
        var last = -1;
        for (var offset = 0; offset + PacketSize <= data.Length;)
        {
            if (data[offset] != TsPacket.SyncByte || offset + PacketSize < data.Length && data[offset + PacketSize] != TsPacket.SyncByte)
            {
                offset++;
                continue;
            }
            var packet = data.AsSpan(offset, PacketSize);
            offset += PacketSize;
            var info = TsPacketParser.Parse(packet);
            if (info.Pid != pid || !info.HasPayload || info.ContinuityCounter == last)
                continue;
            last = info.ContinuityCounter;
            var start = info.PayloadOffset + (info.PayloadStart ? 9 + packet[info.PayloadOffset + 8] : 0);
            elementary.AddRange(packet[start..]);
        }
        var stream = elementary.ToArray();
        var sets = new H264Splice.ParameterSets();
        var result = new List<(int, int, string)>();
        var starts = Enumerable.Range(0, Math.Max(0, stream.Length - 3))
            .Where(index => stream[index] == 0 && stream[index + 1] == 0 && stream[index + 2] == 1).Append(stream.Length).ToArray();
        for (var index = 0; index + 1 < starts.Length; index++)
        {
            var nal = stream.AsSpan(starts[index] + 3, starts[index + 1] - starts[index] - 3).TrimEnd((byte)0);
            if (nal.Length < 2)
                continue;
            if ((nal[0] & 0x1F) is 7 or 8)
                sets.Add(nal);
            if ((nal[0] & 0x1F) is not (1 or 5))
                continue;
            var raw = new byte[nal.Length];
            var length = H264Splice.Unescape(nal[1..], raw);
            if (!H264Splice.TryParseSlice(raw.AsSpan(0, length), nal[0], sets, [], out var header) || header.Sps.PocType != 0)
                continue;
            var bits = string.Concat(raw.Take(length).Select(value => Convert.ToString(value, 2).PadLeft(8, '0')));
            result.Add((header.FrameNum, header.PocLsb, Pad((bits[..header.FrameNumBit] +
                bits[(header.PocLsbBit + header.Sps.Log2MaxPocLsb)..]).TrimEnd('0'))));
        }
        return result;
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("video-seam-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
