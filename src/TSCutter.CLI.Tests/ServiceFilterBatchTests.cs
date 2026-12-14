using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Processing;
using TSCutter.Core.TransportStream.Psi;
using Xunit;
using static TSCutter.CLI.Tests.FilterTestPackets;

namespace TSCutter.CLI.Tests;

/// <summary>
/// 桌面端节目筛选窗口的批量路径：一次读取写出多个节目，每个输出只含自己的流与节目表，并随源中换表调整；
/// 节目 2 的 PMT 中途新增音轨后，新音轨只写入节目 2 的输出，且只在新 PMT 生效之后。
/// </summary>
public sealed class ServiceFilterBatchTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"tscutter-batch-{Guid.NewGuid():N}");

    public ServiceFilterBatchTests() => Directory.CreateDirectory(_directory);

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EachProgramFollowsItsOwnTables(bool sharedPmtPid)
    {
        var source = Path.Combine(_directory, "source.ts");
        var packets = new List<byte[]>();
        var secondTable = sharedPmtPid ? 0x1000 : 0x1001;
        var pat = Pat((1, 0x1000), (2, secondTable));
        var program1 = Pmt(1, 0, 0x0100, (0x1B, 0x0100), (0x0F, 0x0101));
        var program2Before = Pmt(2, 0, 0x0200, (0x1B, 0x0200));
        var program2After = Pmt(2, 1, 0x0200, (0x1B, 0x0200), (0x0F, 0x0201));
        for (var index = 0; index < 4_000; index++)
        {
            if (index % 500 == 0)
            {
                packets.Add(Section(0x0000, pat, index / 500));
                packets.Add(Section(0x1000, program1, sharedPmtPid ? index / 250 : index / 500));
                packets.Add(Section(secondTable, index < 2_000 ? program2Before : program2After,
                    sharedPmtPid ? index / 250 + 1 : index / 500));
            }
            packets.Add(Media((index % 5) switch { 0 => 0x0100, 1 => 0x0101, 2 => 0x0200, _ => 0x0201 }, index));
        }
        await File.WriteAllBytesAsync(source, packets.SelectMany(packet => packet).ToArray());

        TsCheckResult catalog;
        using (var analyzer = new TsStreamAnalyzer())
            catalog = await analyzer.AnalyzeAsync(source, null, CancellationToken.None, TsProgramFilterWriter.CatalogOptions);
        Assert.Equal([0x0100, 0x0101], catalog.Programs[1].StreamDefinitions.Keys.Order());
        Assert.Equal([0x0200, 0x0201], catalog.Programs[2].StreamDefinitions.Keys.Order());
        var first = Path.Combine(_directory, "one.ts");
        var second = Path.Combine(_directory, "two.ts");
        var result = await new TsServiceFilterService().FilterAsync(source, catalog,
            [new TsServiceFilterOutput { ServiceId = 1, OutputPath = first }, new TsServiceFilterOutput { ServiceId = 2, OutputPath = second }]);

        Assert.Equal([0x0000, 0x0100, 0x0101, 0x1000], result.Outputs[0].WrittenPids);
        Assert.Equal([0x0000, 0x0200, 0x0201, secondTable], result.Outputs[1].WrittenPids);
        Assert.Equal([0x0200, 0x0201], result.Outputs[1].StreamPids);
        var one = Read(first);
        Assert.DoesNotContain(one, packet => Pid(packet) is 0x0200 or 0x0201 or 0x1001);
        Assert.Equal(packets.Where(packet => Pid(packet) is 0x0100 or 0x0101), one.Where(packet => Pid(packet) is 0x0100 or 0x0101));
        // 节目 2：新音轨 0x0201 只在新版 PMT 生效之后写出，此前源中的 0x0201 包没有节目表声明，不写入。
        var two = Read(second);
        Assert.All(one.Where(packet => Pid(packet) == 0x1000), packet => Assert.Equal(1, (packet[8] << 8) | packet[9]));
        Assert.All(two.Where(packet => Pid(packet) == secondTable), packet => Assert.Equal(2, (packet[8] << 8) | packet[9]));
        var switchAt = packets.FindIndex(packet => packet.AsSpan().SequenceEqual(Section(secondTable, program2After, sharedPmtPid ? 9 : 4)));
        Assert.Equal(packets.Skip(switchAt).Where(packet => Pid(packet) == 0x0201), two.Where(packet => Pid(packet) == 0x0201));
        Assert.Equal(packets.Where(packet => Pid(packet) == 0x0200), two.Where(packet => Pid(packet) == 0x0200));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedPmtPidUsesTheSectionProgramNumber(bool inventoryOnly)
    {
        byte[][] packets = [Section(0, Pat((1, 0x1000), (2, 0x1000), (3, 0x1001)), 0),
            Section(0x1000, Pmt(1, 0, 0x100, (0x1B, 0x100)), 0),
            Section(0x1000, Pmt(2, 0, 0x200, (0x0F, 0x200)), 1),
            Section(0x1001, Pmt(3, 0, 0x300, (0x0F, 0x300)), 0),
            Section(0x1000, Pmt(3, 1, 0x555, (0x0F, 0x555)), 2),
            Section(0x1000, Pmt(4, 0, 0x666, (0x0F, 0x666)), 3)];
        using var input = new MemoryStream(packets.SelectMany(packet => packet).ToArray());
        using var analyzer = new TsStreamAnalyzer();
        var catalog = await analyzer.AnalyzeAsync(input, "shared.ts", null, default,
            new TsStreamAnalyzeOptions { InventoryOnly = inventoryOnly });

        Assert.Equal([1, 2, 3], catalog.Programs.Keys.Order());
        foreach (var program in catalog.Programs.Values)
        {
            Assert.Equal(program.ProgramNumber * 0x100, program.PcrPid);
            Assert.Equal([program.PcrPid], program.StreamDefinitions.Keys);
        }
        Assert.Null(catalog.Pids[0x1000].ProgramNumber);
        Assert.Equal(3, catalog.Pids[0x1001].ProgramNumber);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedPmtSurvivesAnotherProgramsWithdrawalOrMove(bool move)
    {
        var pat = Section(0, Pat((1, 0x1000), (2, 0x1000)), 0);
        var first = Section(0x1000, Pmt(1, 0, 0x100, (0x1B, 0x100)), 0);
        var second = Section(0x1000, Pmt(2, 0, 0x200, (0x0F, 0x200)), 1);
        byte[][] initial = [pat, first, second, Media(0x100, 0), Media(0x200, 0)];
        using var input = new MemoryStream(initial.SelectMany(packet => packet).ToArray());
        using var analyzer = new TsStreamAnalyzer();
        var catalog = await analyzer.AnalyzeAsync(input, "shared.ts", null, default, TsProgramFilterWriter.CatalogOptions);
        var tables = new TsProgramTableTracker(catalog, seedStreams: false);
        foreach (var packet in initial)
            tables.Observe(packet);
        var retained = tables.Programs[2];
        Assert.False(tables.Observe(first));
        Assert.False(tables.Observe(second));
        Assert.Same(retained, tables.Programs[2]);
        var changed = Section(0, move ? Pat((1, 0x1001), (2, 0x1000)) : Pat((2, 0x1000)), 1);
        Assert.True(tables.Observe(changed));
        Assert.True(tables.IsTablePid(0x1000));
        Assert.False(tables.Observe(first));
        Assert.False(tables.Observe(second));
        Assert.Same(retained, tables.Programs[2]);
        if (move)
        {
            Assert.Empty(tables.Programs[1].StreamDefinitions);
            Assert.True(tables.Observe(Section(0x1001, Pmt(1, 0, 0x100, (0x1B, 0x100)), 0)));
        }
        else
        {
            Assert.True(tables.Observe(pat));
            Assert.True(tables.Observe(first));
        }
        Assert.Equal([0x100], tables.Programs[1].StreamDefinitions.Keys);

        // 清单在节目撤销或换 PID 后继续接收共享 PID 上剩余节目的新版 PMT。
        byte[][] later = [changed, Section(0x1000, Pmt(2, 1, 0x201, (0x0F, 0x201)), 2)];
        using var updated = new MemoryStream(initial.Concat(later).SelectMany(packet => packet).ToArray());
        var updatedCatalog = await analyzer.AnalyzeAsync(updated, "updated.ts", null, default, TsProgramFilterWriter.CatalogOptions);
        Assert.Equal([0x201], updatedCatalog.Programs[2].StreamDefinitions.Keys);
        if (move)
            Assert.Empty(updatedCatalog.Programs[1].StreamDefinitions);
        else
            Assert.False(updatedCatalog.Programs.ContainsKey(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TablesTakeEffectOnlyWhenCurrentAndComplete(bool byPid)
    {
        const int audio = 0x101, next = 0x555, table = 0x1000;
        var pat = Section(0, Pat((1, table)), 0);
        var old = Section(table, Pmt(1, 0, 0x1FFF, (0x0F, audio)), 0);
        var update = Pmt(1, 1, 0x1FFF, (0x0F, next));
        var preview = (byte[])update.Clone();
        preview[5] &= 0xFE;
        TsPsiCrc.Write(preview);
        var damaged = (byte[])update.Clone();
        damaged[^1] ^= 1;
        // 用 adaptation stuffing 将短 PMT 分在相邻两包，源中只广播一次该更新。
        var start = Media(table, 3);
        start[1] |= 0x40;
        start[3] |= 0x20;
        start[4] = 172;
        start[5] = 0;
        start[177] = 0;
        update.AsSpan(0, 10).CopyTo(start.AsSpan(178));
        var end = Enumerable.Repeat((byte)0xFF, 188).ToArray();
        Media(table, 4).AsSpan(0, 4).CopyTo(end);
        update.AsSpan(10).CopyTo(end.AsSpan(4));
        var retained = Media(audio, 5);
        var switched = Media(next, 6);
        var foreign = Media(next, 7);
        var resumed = Media(next, 8);
        var withdraw = Section(0, Pat((2, 0x1001)), 1);
        var source = Path.Combine(_directory, "source.ts");
        byte[][] packets = [pat, old, Media(audio, 1), Section(table, damaged, 1),
            Section(table, preview, 2), retained, start, end, switched, withdraw,
            Section(0x1001, Pmt(2, 0, 0x1FFF, (0x0F, next)), 0), foreign, pat, Section(table, update, 5), resumed];
        await File.WriteAllBytesAsync(source, packets.SelectMany(packet => packet).ToArray());
        using var analyzer = new TsStreamAnalyzer();
        var catalog = await analyzer.AnalyzeAsync(source, null, default, TsProgramFilterWriter.CatalogOptions);
        var target = Path.Combine(_directory, "out.ts");
        if (byPid)
        {
            var filter = new TsStreamFilterService();
            await filter.FilterAsync(source, target, () => File.Create(target), catalog,
                filter.BuildPlan(catalog, new HashSet<int> { audio, next }), null);
        }
        else
            await new TsServiceFilterService().FilterAsync(source, catalog, [new() { ServiceId = 1, OutputPath = target }]);

        var result = Read(target);
        foreach (var (media, expected) in new[] { (retained, audio), (switched, next), (resumed, next) })
        {
            var index = result.FindIndex(packet => packet.AsSpan().SequenceEqual(media));
            Assert.True(index >= 0);
            var pmt = result.Take(index).Last(packet => Pid(packet) == table);
            Assert.Equal(expected, ((pmt[18] & 31) << 8) | pmt[19]);
        }
        var beforeWithdrawal = result.FindIndex(packet => packet.AsSpan().SequenceEqual(switched));
        var afterReturn = result.FindIndex(packet => packet.AsSpan().SequenceEqual(resumed));
        Assert.Contains(result.GetRange(beforeWithdrawal, afterReturn - beforeWithdrawal),
            packet => Pid(packet) == 0 && packet[7] == 9); // 空 PAT 的 section_length 为 9。
        Assert.Equal(byPid, result.Any(packet => packet.AsSpan().SequenceEqual(foreign)));
    }

    [Fact]
    public async Task InventoryIgnoresAnnouncedProgramAndTrack()
    {
        var nextPat = Pat((1, 0x1000), (2, 0x1001));
        var nextPmt = Pmt(1, 1, 0x101, (0x0F, 0x555));
        foreach (var preview in new[] { nextPat, nextPmt })
        {
            preview[5] &= 0xFE;
            TsPsiCrc.Write(preview);
        }
        var input = new[] { Section(0, Pat((1, 0x1000)), 0), Section(0x1000, Pmt(1, 0, 0x101, (0x0F, 0x101)), 0),
            Section(0, nextPat, 1), Section(0x1000, nextPmt, 1), Media(0x101, 0), Media(0x101, 1) };
        var source = Path.Combine(_directory, "preview.ts");
        await File.WriteAllBytesAsync(source, input.SelectMany(packet => packet).ToArray());
        using var analyzer = new TsStreamAnalyzer();
        var catalog = await analyzer.AnalyzeAsync(source, null, default, TsProgramFilterWriter.CatalogOptions);
        Assert.Equal([1], catalog.Programs.Keys);
        Assert.Equal([0x101], catalog.Programs[1].StreamDefinitions.Keys);
    }

    /// <summary>
    /// 剪辑与合并的后续片段：上一段结尾节目只列视频，或已被 PAT 撤销；两段之间（不写出的部分）源中恢复了完整的 PAT 与 PMT。
    /// 后续片段按切点处已生效的表起写：开头、它的第一张表之前的音视频包都写出，且每个包写出前输出已有列出它的 PAT 与 PMT。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALaterSegmentStartsFromTheTablesInEffectAtItsCut(bool revoked)
    {
        const int video = 0x100, audio = 0x101, table = 0x1000;
        byte[][] first = [Section(0, Pat((1, table)), 0), Section(table, Pmt(1, 0, video, (0x1B, video), (0x0F, audio)), 0),
            Media(video, 0), Media(audio, 1),
            revoked ? Section(0, Pat(), 1) : Section(table, Pmt(1, 1, video, (0x1B, video)), 1), Media(video, 2)];
        byte[][] skipped = [Section(0, Pat((1, table)), 2), Section(table, Pmt(1, 2, video, (0x1B, video), (0x0F, audio)), 2),
            Media(video, 7), Media(audio, 8)];
        byte[][] second = [Media(video, 3), Media(audio, 4), Section(0, Pat((1, table)), 3),
            Section(table, Pmt(1, 2, video, (0x1B, video), (0x0F, audio)), 3), Media(video, 5), Media(audio, 6)];
        var source = Path.Combine(_directory, "segments.ts");
        await File.WriteAllBytesAsync(source, first.Concat(skipped).Concat(second).SelectMany(packet => packet).ToArray());
        TsCheckResult catalog;
        using (var analyzer = new TsStreamAnalyzer())
            catalog = await analyzer.AnalyzeAsync(source, null, default, TsProgramFilterWriter.CatalogOptions);

        using var output = new MemoryStream();
        await using (var input = File.OpenRead(source))
        using (var writer = TsProgramFilterWriter.Create(catalog, 1, output))
        {
            writer.WriteInitialTables();
            foreach (var (segment, start) in new[] { (first, 0L), (second, 188L * (first.Length + skipped.Length)) })
            {
                writer.BeginSegment();
                await writer.LocateTablesAsync(input, start, default);
                foreach (var packet in segment)
                    writer.WriteFilteredPacket(packet, 0);
            }
            await writer.CompleteAsync(default);
        }

        var result = output.ToArray().Chunk(188).ToList();
        // 第一段结尾节目被撤销后，其视频不再写出；只是改为只列视频时照常写出。
        Assert.Equal(!revoked, result.Any(packet => packet.AsSpan().SequenceEqual(first[^1])));
        foreach (var media in second.Where(packet => Pid(packet) is video or audio))
        {
            var index = result.FindIndex(packet => packet.AsSpan().SequenceEqual(media));
            Assert.True(index >= 0);
            var before = result.Take(index).ToList();
            Assert.Contains((1, table), PatPrograms(before.Last(packet => Pid(packet) == 0)));
            Assert.Contains(Pid(media), PmtStreams(before.Last(packet => Pid(packet) == table)));
        }
    }

    /// <summary>
    /// 切点前回读到文件开头只见到 PAT，没有确认该节目流的有效 PMT；文件级清单则从后段的 PMT 得知音轨 0x0101。
    /// 切点归属未确认时不按清单路由：有效 PMT 之前的音视频包一个也不写出，之后的包在列出它的输出 PAT 与 PMT 之后写出。
    /// </summary>
    [Fact]
    public async Task AnUnconfirmedCutWaitsForTheNextValidPmt()
    {
        const int video = 0x100, audio = 0x101, table = 0x1000;
        byte[][] before = [Section(0, Pat((1, table)), 0), Media(video, 0), Media(audio, 1)];
        byte[][] early = [Media(video, 10), Media(audio, 11), Media(audio, 12), Section(0, Pat((1, table)), 1), Media(audio, 13)];
        byte[][] late = [Section(table, Pmt(1, 0, video, (0x1B, video), (0x0F, audio)), 0), Media(audio, 20), Media(video, 21),
            Media(audio, 22)];
        var source = Path.Combine(_directory, "unconfirmed.ts");
        await File.WriteAllBytesAsync(source, before.Concat(early).Concat(late).SelectMany(packet => packet).ToArray());
        TsCheckResult catalog;
        using (var analyzer = new TsStreamAnalyzer())
            catalog = await analyzer.AnalyzeAsync(source, null, default, TsProgramFilterWriter.CatalogOptions);
        Assert.Contains(audio, catalog.Programs[1].StreamDefinitions.Keys);

        using var output = new MemoryStream();
        await using (var input = File.OpenRead(source))
        using (var writer = TsProgramFilterWriter.Create(catalog, 1, output))
        {
            writer.WriteInitialTables();
            writer.BeginSegment();
            await writer.LocateTablesAsync(input, 188L * before.Length, default);
            foreach (var packet in early.Concat(late))
                writer.WriteFilteredPacket(packet, 0);
            await writer.CompleteAsync(default);
        }

        var result = output.ToArray().Chunk(188).ToList();
        foreach (var media in early.Where(packet => Pid(packet) is video or audio))
            Assert.DoesNotContain(result, packet => packet.AsSpan().SequenceEqual(media));
        foreach (var media in late.Where(packet => Pid(packet) is video or audio))
        {
            var index = result.FindIndex(packet => packet.AsSpan().SequenceEqual(media));
            Assert.True(index >= 0);
            var written = result.Take(index).ToList();
            Assert.Contains((1, table), PatPrograms(written.Last(packet => Pid(packet) == 0)));
            Assert.Contains(Pid(media), PmtStreams(written.Last(packet => Pid(packet) == table)));
        }
    }

    /// <summary>切点前的回读把调用方的取消令牌交给底层读操作；读取期间取消时抛出取消异常，不再继续读。</summary>
    [Fact]
    public async Task CancellingTheCutReadbackStopsAtTheRead()
    {
        const int video = 0x100, table = 0x1000;
        byte[][] packets = [Section(0, Pat((1, table)), 0), Section(table, Pmt(1, 0, video, (0x1B, video)), 0),
            .. Enumerable.Range(0, 64).Select(index => Media(video, index))];
        var source = Path.Combine(_directory, "cancel.ts");
        await File.WriteAllBytesAsync(source, packets.SelectMany(packet => packet).ToArray());
        TsCheckResult catalog;
        using (var analyzer = new TsStreamAnalyzer())
            catalog = await analyzer.AnalyzeAsync(source, null, default, TsProgramFilterWriter.CatalogOptions);

        using var cancellation = new CancellationTokenSource();
        await using var input = new CancelOnReadStream(File.OpenRead(source), cancellation);
        using var output = new MemoryStream();
        using var writer = TsProgramFilterWriter.Create(catalog, 1, output);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => writer.LocateTablesAsync(input, 188L * packets.Length, cancellation.Token).AsTask());
        Assert.Equal(1, input.Reads);
        Assert.Equal(cancellation.Token, input.ReceivedToken);
    }

    /// <summary>第一次读取时取消调用方的令牌，并把读取交给内层流（它见到已取消的令牌时抛出）。</summary>
    private sealed class CancelOnReadStream(Stream inner, CancellationTokenSource cancellation) : Stream
    {
        public int Reads { get; private set; }
        public CancellationToken ReceivedToken { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reads++;
            ReceivedToken = cancellationToken;
            cancellation.Cancel();
            return inner.ReadAsync(buffer, cancellationToken);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private static IEnumerable<(int Program, int PmtPid)> PatPrograms(byte[] packet)
    {
        var end = 5 + 3 + (((packet[6] & 0x0F) << 8) | packet[7]) - 4;
        for (var offset = 13; offset + 4 <= end; offset += 4)
            yield return ((packet[offset] << 8) | packet[offset + 1], ((packet[offset + 2] & 0x1F) << 8) | packet[offset + 3]);
    }

    private static IEnumerable<int> PmtStreams(byte[] packet)
    {
        var end = 5 + 3 + (((packet[6] & 0x0F) << 8) | packet[7]) - 4;
        for (var offset = 5 + 12 + (((packet[15] & 0x0F) << 8) | packet[16]); offset + 5 <= end;
             offset += 5 + (((packet[offset + 3] & 0x0F) << 8) | packet[offset + 4]))
            yield return ((packet[offset + 1] & 0x1F) << 8) | packet[offset + 2];
    }

    private static List<byte[]> Read(string path)
    {
        var data = File.ReadAllBytes(path);
        return Enumerable.Range(0, data.Length / 188).Select(index => data[(index * 188)..((index + 1) * 188)]).ToList();
    }

    private static int Pid(byte[] packet) => ((packet[1] & 0x1F) << 8) | packet[2];

    private static byte[] Media(int pid, int index)
    {
        var packet = new byte[188];
        packet[0] = 0x47;
        packet[1] = (byte)(pid >> 8);
        packet[2] = (byte)pid;
        packet[3] = (byte)(0x10 | (index & 0x0F));
        for (var offset = 4; offset < packet.Length; offset++)
            packet[offset] = (byte)(index + offset);
        return packet;
    }
}
