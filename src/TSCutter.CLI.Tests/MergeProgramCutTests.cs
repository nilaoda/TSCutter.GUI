using Xunit;
using static TSCutter.CLI.Tests.FilterTestPackets;

namespace TSCutter.CLI.Tests;

/// <summary>
/// 按节目多段导出时切点处的节目归属：音频 PID 0x0101 在 A 段属节目 1，B 段经有效 PMT 转给节目 2，C 段回到节目 1。
/// 切点位于两次节目表广播之间，<c>merge --program 1</c> 的区间从 B 或 C 的中间起写时，路由按切点处已生效的表：
/// 节目 2 的音频负载一个也不写出，节目 1 在切点处应有的视频与音频从切点起保留，且写出前输出中已有列出它们的 PAT 与 PMT。
/// </summary>
[Collection(nameof(ConsoleCollection))]
public sealed class MergeProgramCutTests : IDisposable
{
    private const int Video = 0x0100, Audio = 0x0101, OtherVideo = 0x0200, Table1 = 0x1000, Table2 = 0x1001;
    private const byte Program1Audio = 0x11, Program2Audio = 0x22;
    private const int PhasePackets = 3_000, CutIndex = 1_050, RangePackets = 800;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"tscutter-cut-{Guid.NewGuid():N}");

    public MergeProgramCutTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // 清理失败不覆盖测试断言。
        }
    }

    /// <param name="phases">各区间起点所在的段（0 为 A、1 为 B、2 为 C），区间都从该段第 1050 个包起，长 800 包。</param>
    [Theory]
    [InlineData(new[] { 1 })]
    [InlineData(new[] { 0, 1 })]
    [InlineData(new[] { 1, 2 })]
    public async Task EachCutUsesTheOwnershipInEffectThere(int[] phases)
    {
        var (source, packets) = await WriteSourceAsync();
        var target = Path.Combine(_directory, "out.ts");
        var args = new List<string> { "merge", source, "-o", target, "--program", "1" };
        foreach (var phase in phases)
        {
            var start = phase * PhasePackets + CutIndex;
            args.Add("--segment");
            args.Add(FormattableString.Invariant(
                $"{Offset(packets, start)}:{Offset(packets, start + RangePackets)}:{Seconds(start):0.####}:{Seconds(start + RangePackets):0.####}"));
        }
        await RunAsync([.. args]);

        var output = Read(target);
        Assert.DoesNotContain(output, packet => Pid(packet) == Audio && packet[185] == Program2Audio);
        // 每个音视频包写出时，输出中最近的 PAT 列出节目 1，最近的 PMT 列出该 PID。
        int[] listed = [];
        var patListsProgram = false;
        foreach (var packet in output)
        {
            var pid = Pid(packet);
            if (pid == 0)
                patListsProgram = PatPrograms(packet).Contains(1);
            else if (pid == Table1)
                listed = PmtStreams(packet);
            else if (pid is Video or Audio)
                Assert.True(patListsProgram && listed.Contains(pid), $"PID 0x{pid:X4} 写出时输出节目表未列出它");
        }
        // 每个区间从切点到下一次节目表广播之间，节目 1 当时拥有的视频与音频都已写出。
        var written = output.Where(packet => Pid(packet) is Video or Audio).Select(Sequence).ToHashSet();
        foreach (var phase in phases)
        {
            var start = phase * PhasePackets + CutIndex;
            var head = packets.Skip(start).Take(50).Where(item => item.Kept).Select(item => item.Sequence).ToArray();
            Assert.NotEmpty(head);
            Assert.All(head, sequence => Assert.Contains(sequence, written));
            Assert.Equal(phase != 1, head.Any(sequence => packets[sequence].Pid == Audio));
        }
    }

    [Fact]
    public async Task SegmentsAreTheOnlyRangeSyntaxAndTheOldAliasWritesNothing()
    {
        var (source, packets) = await WriteSourceAsync();
        var target = Path.Combine(_directory, "segments.ts");
        string Segment(int phase)
        {
            var start = phase * PhasePackets + CutIndex;
            return FormattableString.Invariant(
                $"{Offset(packets, start)}:{Offset(packets, start + RangePackets)}:{Seconds(start):0.####}:{Seconds(start + RangePackets):0.####}");
        }
        await RunAsync(["merge", source, "-o", target, "--program", "1", "--segment", Segment(0), "--segment", Segment(2)]);
        Assert.NotEmpty(File.ReadAllBytes(target));
        File.Delete(target);
        // merge 的区间只用 --segment；--range 属于 cut，在 merge 中是未知选项，写出之前就拒绝。
        await using var error = new StringWriter();
        var previous = Console.Error;
        Console.SetError(error);
        try
        {
            Assert.Equal(ExitCodes.InvalidArguments, await CommandLine.RunAsync(
                ["merge", source, "-o", target, "--program", "1", "--range", Segment(0), "--lang", "en-US"], CancellationToken.None));
        }
        finally
        {
            Console.SetError(previous);
        }
        Assert.Contains("--range", error.ToString());
        Assert.False(File.Exists(target));
    }

    /// <summary>
    /// 三段各 3000 包，每 100 包广播一次 PAT 与两个 PMT；每 4 包依次为节目 1 视频、0x0101 音频、节目 2 视频、0x0101 音频。
    /// 每包末尾两字节是全局序号，0x0101 包的第 185 字节标记它在源中的归属。
    /// </summary>
    private async Task<(string Path, List<SourcePacket> Packets)> WriteSourceAsync()
    {
        var pat = Pat((1, Table1), (2, Table2));
        (byte[] One, byte[] Two, byte Owner)[] phases =
        [
            (Pmt(1, 0, Video, (0x1B, Video), (0x0F, Audio)), Pmt(2, 0, OtherVideo, (0x1B, OtherVideo)), Program1Audio),
            (Pmt(1, 1, Video, (0x1B, Video)), Pmt(2, 1, OtherVideo, (0x1B, OtherVideo), (0x0F, Audio)), Program2Audio),
            (Pmt(1, 2, Video, (0x1B, Video), (0x0F, Audio)), Pmt(2, 2, OtherVideo, (0x1B, OtherVideo)), Program1Audio)
        ];
        var packets = new List<SourcePacket>();
        var counters = new int[8192];
        var tables = new List<byte[]>();
        var frame = 0;
        for (var phase = 0; phase < phases.Length; phase++)
        {
            for (var index = 0; index < PhasePackets; index++)
            {
                if (index % 100 == 0)
                {
                    tables.Add(Section(0, pat, counters[0]++));
                    tables.Add(Section(Table1, phases[phase].One, counters[Table1]++));
                    tables.Add(Section(Table2, phases[phase].Two, counters[Table2]++));
                }
                var pts = 900_000 + frame * 3003L;
                var (pid, packet) = (index % 4) switch
                {
                    0 => (Video, Pes(Video, counters[Video]++, 0xE0, pts + 3003, pts, pts, 0xA0)),
                    2 => (OtherVideo, Pes(OtherVideo, counters[OtherVideo]++, 0xE0, pts + 3003, pts, null, 0xB0)),
                    _ => (Audio, Pes(Audio, counters[Audio]++, 0xC0, pts, null, null, phases[phase].Owner))
                };
                if (pid == Video)
                    frame++;
                packets.Add(new SourcePacket(pid, packet, tables.Count == 0 ? [] : [.. tables],
                    pid == Video || pid == Audio && phases[phase].Owner == Program1Audio));
                tables.Clear();
            }
        }
        for (var index = 0; index < packets.Count; index++)
        {
            packets[index].Data[186] = (byte)(index >> 8);
            packets[index].Data[187] = (byte)index;
            packets[index] = packets[index] with { Sequence = index };
        }
        var path = Path.Combine(_directory, "source.ts");
        await File.WriteAllBytesAsync(path, packets.SelectMany(item => item.Tables.Append(item.Data)).SelectMany(bytes => bytes).ToArray());
        return (path, packets);
    }

    /// <summary>源中第 <paramref name="index"/> 个音视频包（含其前插入的节目表包）的字节偏移。</summary>
    private static long Offset(List<SourcePacket> packets, int index) =>
        188L * packets.Take(index).Sum(item => item.Tables.Length + 1) + 188L * packets[index].Tables.Length;

    private static double Seconds(int index) => (900_000 + (index + 3) / 4 * 3003.0) / 90_000;

    private static byte[] Pes(int pid, int counter, byte streamId, long pts, long? dts, long? pcr, byte fill)
    {
        var packet = Enumerable.Repeat(fill, 188).ToArray();
        packet[0] = 0x47;
        packet[1] = (byte)(0x40 | (pid >> 8));
        packet[2] = (byte)pid;
        packet[3] = (byte)(0x10 | (counter & 0x0F));
        var offset = 4;
        if (pcr is { } clock)
        {
            packet[3] |= 0x20;
            byte[] adaptation = [7, 0x10, (byte)(clock >> 25), (byte)(clock >> 17), (byte)(clock >> 9), (byte)(clock >> 1),
                (byte)(((clock & 1) << 7) | 0x7E), 0];
            adaptation.CopyTo(packet, offset);
            offset += adaptation.Length;
        }
        byte[] header = [0, 0, 1, streamId, 0, 0, 0x80, (byte)(dts is null ? 0x80 : 0xC0), (byte)(dts is null ? 5 : 10),
            .. Stamp(dts is null ? 2 : 3, pts), .. dts is { } decode ? Stamp(1, decode) : []];
        header.CopyTo(packet, offset);
        return packet;
    }

    private static byte[] Stamp(int prefix, long value) =>
    [
        (byte)((prefix << 4) | (int)(((value >> 30) & 7) << 1) | 1), (byte)(value >> 22),
        (byte)((((value >> 15) & 0x7F) << 1) | 1), (byte)(value >> 7), (byte)(((value & 0x7F) << 1) | 1)
    ];

    private static List<byte[]> Read(string path) => [.. File.ReadAllBytes(path).Chunk(188)];

    private static int Pid(byte[] packet) => ((packet[1] & 0x1F) << 8) | packet[2];

    private static int Sequence(byte[] packet) => (packet[186] << 8) | packet[187];

    private static int[] PatPrograms(byte[] packet)
    {
        var end = 5 + 3 + (((packet[6] & 0x0F) << 8) | packet[7]) - 4;
        return [.. Enumerable.Range(0, Math.Max(0, (end - 13) / 4)).Select(index => (packet[13 + index * 4] << 8) | packet[14 + index * 4])];
    }

    private static int[] PmtStreams(byte[] packet)
    {
        var end = 5 + 3 + (((packet[6] & 0x0F) << 8) | packet[7]) - 4;
        var streams = new List<int>();
        for (var offset = 5 + 12 + (((packet[15] & 0x0F) << 8) | packet[16]); offset + 5 <= end;
             offset += 5 + (((packet[offset + 3] & 0x0F) << 8) | packet[offset + 4]))
            streams.Add(((packet[offset + 1] & 0x1F) << 8) | packet[offset + 2]);
        return [.. streams];
    }

    private static async Task<string> RunAsync(string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var (previousOutput, previousError) = (Console.Out, Console.Error);
        Console.SetOut(output);
        Console.SetError(error);
        int code;
        try
        {
            code = await CommandLine.RunAsync([.. args, "--lang", "en-US", "--format", "json"], CancellationToken.None);
        }
        finally
        {
            Console.SetOut(previousOutput);
            Console.SetError(previousError);
        }
        Assert.True(code == ExitCodes.Success, $"exit {code}{Environment.NewLine}{output}{error}");
        return output.ToString();
    }

    /// <summary>一个音视频包及其前面插入的节目表包；<paramref name="Kept"/> 表示它在源中当时属于节目 1。</summary>
    private sealed record SourcePacket(int Pid, byte[] Data, byte[][] Tables, bool Kept)
    {
        public int Sequence { get; init; }
    }
}
