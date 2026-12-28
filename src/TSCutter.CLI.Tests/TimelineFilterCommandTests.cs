using System.Text.Json;
using TSCutter.Core.IO;
using Xunit;
using static TSCutter.CLI.Tests.FilterTestPackets;

namespace TSCutter.CLI.Tests;

/// <summary>
/// timeline 与 filter 的输出保护：取消时只清理本次创建的临时文件；节目筛选按路径写出时，临时路径已被占用、写到一半失败、
/// 服务放弃半成品或发布前目标被抢先创建，都只删除本次拥有的文件，其他程序的文件保持原样。
/// 素材为生成的单节目 TS（PAT/PMT 与一条视频 PID），不需要 FFmpeg。任务运行期间替换进程级读写规则，因此不与其他控制台测试并行。
/// </summary>
[Collection(nameof(ConsoleCollection))]
public sealed class TimelineFilterCommandTests : IDisposable
{
    private static readonly CLIText Text = CLIText.For(CLILanguage.English);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"tscutter-filter-{Guid.NewGuid():N}");

    public TimelineFilterCommandTests() => Directory.CreateDirectory(_directory);

    private string Source => Path.Combine(_directory, "source.ts");
    private string Target => Path.Combine(_directory, "out.ts");
    private string Temporary => Path.Combine(_directory, "partial.tmp");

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
    [InlineData("--program", "1")]
    [InlineData("--keep-pid", "0x0101")]
    public async Task CancellingAFilterRemovesOnlyItsTemporaryFile(string option, string value)
    {
        // 输入足够长，使写出持续到观察到临时文件之后。
        RepairCommandTests.WriteStream(Source, 500_000, _ => true);
        using var cancellation = new CancellationTokenSource();
        using var watcher = new FileSystemWatcher(_directory, ".tscutter-filter-*.tmp");
        watcher.Created += (_, _) => cancellation.Cancel();
        watcher.EnableRaisingEvents = true;

        var result = await RunAsync(ExitCodes.Cancelled, cancellation.Token, "filter", Source, "-o", Target, option, value);
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Contains("Cancelled.", result.Error);
        if (option == "--program" && !OperatingSystem.IsWindows())
        {
            var retained = Assert.Single(Directory.GetFiles(_directory, ".tscutter-filter-*.tmp"));
            Assert.Contains(retained, result.Error);
            AssertOnlyFiles("source.ts", Path.GetFileName(retained));
        }
        else
            AssertOnlyFiles("source.ts");
    }

    /// <summary>
    /// 节目表和音视频使用 0x10、0x11、0x14 等在 DVB 中留给服务信息的 PID：按节目自己的声明处理，不当作 NIT、SDT、TDT 丢弃或替换。
    /// </summary>
    [Fact]
    public async Task ProgramsMayUseServiceInformationPids()
    {
        const int table = 0x10, video = 0x11, audio = 0x14;
        var pat = Pat((1, table));
        var pmt = Pmt(1, 0, video, (0x02, video), (0x81, audio));
        var packets = new List<byte[]>();
        for (var index = 0; index < 2_000; index++)
        {
            if (index % 100 == 0)
            {
                packets.Add(Section(0, pat, index / 100));
                packets.Add(Section(table, pmt, index / 100));
            }
            var packet = Enumerable.Repeat((byte)index, 188).ToArray();
            packet[0] = 0x47;
            packet[1] = 0;
            packet[2] = (byte)(index % 4 == 3 ? audio : video);
            packet[3] = (byte)(0x10 | ((index % 4 == 3 ? index / 4 : index - index / 4) & 0x0F));
            packets.Add(packet);
        }
        File.WriteAllBytes(Source, packets.SelectMany(packet => packet).ToArray());

        static List<byte[]> Media(IEnumerable<byte[]> source, params int[] pids) => source.Where(packet => pids.Contains(packet[2])).ToList();
        List<byte[]> Written() => File.ReadAllBytes(Target).Chunk(188).ToList();
        await RunAsync(ExitCodes.Success, CancellationToken.None, "filter", Source, "-o", Target, "--program", "1");
        Assert.Equal(Media(packets, video, audio), Media(Written(), video, audio));
        await RunAsync(ExitCodes.Success, CancellationToken.None, "filter", Source, "-o", Target, "--overwrite", "--keep-pid", "0x11");
        Assert.Equal(Media(packets, video), Media(Written(), video, audio));

        // 节目编辑：改语言时 PID 不变；写入节目名称需要 SDT 的 PID，先把占用它的轨道换走。
        await RunAsync(ExitCodes.Success, CancellationToken.None, "edit", Source, "-o", Target, "--overwrite", "--language", "0x14=eng");
        Assert.Equal(Media(packets, video, audio), Media(Written(), video, audio));
        var refused = await RunAsync(ExitCodes.InvalidInput, CancellationToken.None,
            "edit", Source, "-o", Target, "--overwrite", "--service-name", "1=News");
        Assert.Contains("0x0011", refused.Error);
        await RunAsync(ExitCodes.Success, CancellationToken.None,
            "edit", Source, "-o", Target, "--overwrite", "--service-name", "1=News", "--map-pid", "0x11=0x101");
        var renamed = Written();
        Assert.Equal(Media(packets, video).Count, renamed.Count(packet => (packet[1] & 0x1F) == 1 && packet[2] == 1));
        Assert.All(renamed.Where(packet => (packet[1] & 0x1F) == 0 && packet[2] == 0x11), packet => Assert.Equal(0x42, packet[5]));
    }

    [Theory]
    [InlineData("--program", "1")]
    [InlineData("--keep-pid", "0x0101")]
    public async Task FilteringAWholeRecordingPublishesTheResult(string option, string value)
    {
        RepairCommandTests.WriteStream(Source, 200, _ => true);
        var result = await RunAsync(ExitCodes.Success, CancellationToken.None, "filter", Source, "-o", Target, option, value);
        Assert.Equal(Target, result.Output.Report().Text("output"));
        var output = File.ReadAllBytes(Target);
        Assert.Equal(0, output.Length % 188);
        // 视频 PID 的全部包都原样写出（各帧号依次出现）。
        Assert.Equal(200, Enumerable.Range(0, output.Length / 188)
            .Count(index => ((output[index * 188 + 1] & 0x1F) << 8 | output[index * 188 + 2]) == 0x0101));
        AssertOnlyFiles("source.ts", "out.ts");
    }

    /// <summary>
    /// 约 71 MB 的录制，PID 0x0555 只出现在文件末尾：快速清单最多扫描 64 MiB，后段的 PID 要继续查找才能确认。
    /// 输出须包含这些包的原始负载；真正不存在的 PID 仍以退出码 3 报告，不留下输出。
    /// </summary>
    [Fact]
    public async Task APidThatOnlyOccursNearTheEndIsFoundAndCopied()
    {
        RepairCommandTests.WriteStream(Source, 380_000, _ => true);
        var late = Enumerable.Range(0, 5).Select(LatePacket).ToArray();
        using (var stream = new FileStream(Source, FileMode.Append, FileAccess.Write))
        {
            foreach (var packet in late)
                stream.Write(packet);
        }
        Assert.True(new FileInfo(Source).Length > 65L * 1024 * 1024);

        var result = await RunAsync(ExitCodes.Success, CancellationToken.None, "filter", Source, "-o", Target, "--keep-pid", "0x0555");
        Assert.Equal([0x0555], result.Output.Report().Rows("requested_pids").Select(item => item.GetInt32()));
        Assert.Equal([0x0000, 0x0555], result.Output.Report().Rows("output_pids").Select(item => item.GetInt32()));
        var output = File.ReadAllBytes(Target);
        var copied = Enumerable.Range(0, output.Length / 188).Select(index => output[(index * 188)..((index + 1) * 188)])
            .Where(packet => ((packet[1] & 0x1F) << 8 | packet[2]) == 0x0555).ToArray();
        Assert.Equal(late, copied);

        var absent = await RunAsync(ExitCodes.InvalidInput, CancellationToken.None, "filter", Source,
            "-o", Path.Combine(_directory, "none.ts"), "--keep-pid", "0x0556");
        Assert.Contains("do not occur in the input: 0x0556", absent.Error);
        AssertOnlyFiles("source.ts", "out.ts");

        static byte[] LatePacket(int index)
        {
            var packet = new byte[188];
            packet[0] = 0x47;
            packet[1] = 0x45;
            packet[2] = 0x55;
            packet[3] = (byte)(0x10 | index);
            for (var offset = 4; offset < packet.Length; offset++)
                packet[offset] = (byte)(index * 31 + offset);
            return packet;
        }
    }

    /// <summary>
    /// 后段的 PMT 更新（版本 1）为节目 1 加入音轨 0x0555、0x0556，时钟仍在视频 PID 0x0101 上：只请求这两条音轨时，
    /// 输出保留节目 1 的 PMT（只列这两条音轨、PCR 指向 0x0101）和 0x0101 上的 PCR（不带视频负载），音轨包与源逐字节一致。
    /// </summary>
    [Fact]
    public async Task TracksDeclaredByALatePmtKeepTheirProgramAndClock()
    {
        RepairCommandTests.WriteStream(Source, 380_000, _ => true);
        var pmt = Section(0x0100, Pmt(1, 1, 0x0101, (0x0F, 0x0555), (0x0F, 0x0556), (0x1B, 0x0101)), 2);
        var audio = new List<byte[]>();
        var clock = new List<byte[]>();
        var early = MediaPacket(0x0555, 99);
        using (var stream = File.OpenWrite(Source))
        {
            stream.Position = 188 * 5_000;
            stream.Write(early);
        }
        audio.Add(early);
        using (var stream = new FileStream(Source, FileMode.Append, FileAccess.Write))
        {
            var bad = (byte[])pmt.Clone();
            bad[25] ^= 1;
            stream.Write(bad);
            var padding = MediaPacket(0x1FFF, 0);
            for (var index = 0; index < 10_000; index++)
                stream.Write(padding);
            stream.Write(ClockPacket(0, 9_000_000));
            for (var index = 0; index < 40; index++)
            {
                if (index % 10 == 0)
                    stream.Write(pmt);
                var pcr = 10_000_000L + index * 3_600;
                clock.Add(ClockPacket(index, pcr));
                stream.Write(clock[^1]);
                foreach (var pid in new[] { 0x0555, 0x0556 })
                {
                    audio.Add(MediaPacket(pid, index));
                    stream.Write(audio[^1]);
                }
            }
        }

        var result = await RunAsync(ExitCodes.Success, CancellationToken.None, "filter", Source, "-o", Target,
            "--keep-pid", "0x0555", "--keep-pid", "0x0556");
        Assert.Equal([0x0000, 0x0100, 0x0101, 0x0555, 0x0556], result.Output.Report().Rows("output_pids").Select(item => item.GetInt32()));
        Assert.Equal([0x0101], result.Output.Report().Rows("pcr_only_pids").Select(item => item.GetInt32()));
        Assert.Equal([1], result.Output.Report().Rows("programs").Select(item => item.GetInt32()));
        var output = Packets(File.ReadAllBytes(Target));
        Assert.Equal(audio, output.Where(packet => Pid(packet) is 0x0555 or 0x0556).ToArray());
        var pcrOnly = output.Where(packet => Pid(packet) == 0x0101).ToArray();
        // 原视频包没有 PCR，只有后段的时钟包会以仅含 PCR 的包写出。
        Assert.Equal(clock.Select(ReadPcr), pcrOnly.Select(ReadPcr));
        Assert.All(pcrOnly, packet => Assert.Equal(0, packet[3] & 0x10));
        var section = output.First(packet => Pid(packet) == 0x0100);
        Assert.Equal(0x0101, ((section[13] & 0x1F) << 8) | section[14]);
        var streams = new List<int>();
        var end = 5 + 3 + (((section[6] & 0x0F) << 8) | section[7]) - 4;
        for (var offset = 5 + 12 + (((section[15] & 0x0F) << 8) | section[16]); offset < end;
             offset += 5 + (((section[offset + 3] & 0x0F) << 8) | section[offset + 4]))
            streams.Add(((section[offset + 1] & 0x1F) << 8) | section[offset + 2]);
        Assert.Equal([0x0555, 0x0556], streams);
        AssertOnlyFiles("source.ts", "out.ts");
    }

    /// <summary>check 列出全部条目和每次时钟跳变的时长，结论写在列表之后。其他事件没有时长。</summary>
    [Fact]
    public async Task CheckListsEveryEntryWithTheSizeOfClockSteps()
    {
        RepairCommandTests.WriteStream(Source, 20, _ => true);
        using (var stream = new FileStream(Source, FileMode.Append, FileAccess.Write))
        {
            var padding = MediaPacket(0x1FFF, 0);
            for (var index = 0; index < 26; index++)
            {
                for (var count = 0; count < 300; count++)
                    stream.Write(padding);
                // 前 25 次间隔 20 秒，最后一次倒退 300 秒；末尾跳过一个连续计数。
                stream.Write(ClockPacket(index == 25 ? 26 : index, 90_000_000 + (index == 25 ? 24 * 1_800_000L - 27_000_000 : index * 1_800_000L)));
            }
        }

        var report = (await RunAsync(ExitCodes.CheckFoundErrors, CancellationToken.None, "check", Source)).Output.Report();
        var rows = report.Rows("events").ToArray();
        Assert.True(rows.Length > 25);
        var jumps = rows.Where(row => row.GetProperty("type").GetString() == "pcrjump").ToArray();
        Assert.True(jumps.Length >= 24);
        Assert.All(jumps.Skip(1), row => Assert.Equal(20, row.GetProperty("seconds").GetDouble(), 3));
        Assert.Equal(0, report.Number("omitted_events"));

        var text = (await RunAsync(ExitCodes.CheckFoundErrors, CancellationToken.None, "check", Source, "--format", "text")).Output;
        Assert.Contains("PCR jump (20.000 s) time=", text);
        Assert.Equal(rows.Length, text.Split('\n').Count(line => line.Contains(" PID=")));
        Assert.True(text.IndexOf("Verdict", StringComparison.Ordinal) > text.LastIndexOf(" PID=", StringComparison.Ordinal));
        Assert.DoesNotContain("more not listed", text);

        RepairCommandTests.WriteStream(Target, 20, _ => true);
        using (var stream = new FileStream(Target, FileMode.Append, FileAccess.Write))
        {
            stream.Write(ClockPacket(0, 90_000_000));
            stream.Write(ClockPacket(5, 63_000_000));
        }
        report = (await RunAsync(ExitCodes.CheckFoundErrors, CancellationToken.None, "check", Target)).Output.Report();
        Assert.Equal(0, report.Number("omitted_events"));
        Assert.Equal(300, report.Rows("events").Single(row => row.GetProperty("type").GetString() == "pcrbackward")
            .GetProperty("seconds").GetDouble(), 3);
        Assert.Contains(report.Rows("events"), row => row.GetProperty("type").GetString() == "continuitygap" &&
                                                      row.GetProperty("seconds").ValueKind == JsonValueKind.Null);
    }

    /// <summary>损坏极多的文件只保存前 20,000 条，check 说明其余还有多少条。</summary>
    [Fact]
    public async Task CheckReportsEntriesBeyondTheStorageLimit()
    {
        const int packets = 20_100;
        using (var stream = new FileStream(Source, FileMode.Create, FileAccess.Write))
            for (var index = 0; index < packets; index++)
            {
                // 每个 PID 相隔 300 个包才再出现一次，超过合并范围，各占一条。
                var packet = MediaPacket(0x100 + index % 300, index / 300);
                packet[1] |= 0x80;
                stream.Write(packet);
            }

        var report = (await RunAsync(ExitCodes.CheckFoundErrors, CancellationToken.None, "check", Source)).Output.Report();
        Assert.Equal(20_000, report.Rows("events").Count());
        var omitted = report.Number("omitted_events");
        Assert.True(omitted >= packets - 20_000);
        var text = (await RunAsync(ExitCodes.CheckFoundErrors, CancellationToken.None, "check", Source, "--format", "text")).Output;
        Assert.Contains($"{omitted} more not listed", text);
    }

    /// <summary>丢包处时钟向前跳 20 秒且没有回来：不算可修复的问题，在 JSON 和文本报告中单独列出位置与时长。</summary>
    [Fact]
    public async Task ForwardJumpThatNeverReturnsIsListedSeparately()
    {
        RepairCommandTests.WriteStream(Source, 20, _ => true);
        using (var stream = new FileStream(Source, FileMode.Append, FileAccess.Write))
            for (var index = 0; index < 200; index++)
                stream.Write(ClockPacket(index + (index >= 100 ? 5 : 0), 9_000_000 + index * 9_000L + (index >= 100 ? 1_800_000 : 0)));

        var report = (await RunAsync(ExitCodes.Success, CancellationToken.None, "timeline", Source, "--analyze-only")).Output.Report();
        Assert.Equal(0, report.Number("issues"));
        var gap = Assert.Single(report.Rows("kept_gaps"));
        Assert.Equal(0x0101, gap.GetProperty("pcr_pid").GetInt32());
        Assert.Equal(20, gap.GetProperty("gap").GetDouble(), 3);
        Assert.Equal(30, gap.GetProperty("time").GetDouble(), 3);

        var text = (await RunAsync(ExitCodes.Success, CancellationToken.None, "timeline", Source, "--analyze-only", "--format", "text")).Output;
        Assert.Contains("Forward jumps not corrected: 1", text);
        Assert.Contains("Forward jump: PCR PID 0x0101, 00:00:30.000, +20.000 s", text);
    }

    private static byte[][] Packets(byte[] data) =>
        Enumerable.Range(0, data.Length / 188).Select(index => data[(index * 188)..((index + 1) * 188)]).ToArray();

    private static int Pid(byte[] packet) => ((packet[1] & 0x1F) << 8) | packet[2];

    private static long ReadPcr(byte[] packet) =>
        ((long)packet[6] << 25) | ((long)packet[7] << 17) | ((long)packet[8] << 9) | ((long)packet[9] << 1) | ((long)packet[10] >> 7);

    private static byte[] MediaPacket(int pid, int index)
    {
        var packet = new byte[188];
        packet[0] = 0x47;
        packet[1] = (byte)(pid >> 8);
        packet[2] = (byte)pid;
        packet[3] = (byte)(0x10 | (index & 0x0F));
        for (var offset = 4; offset < packet.Length; offset++)
            packet[offset] = (byte)(pid + index * 7 + offset);
        return packet;
    }

    /// <summary>视频 PID 0x0101 上带 PCR 的包（adaptation field 后为负载）。</summary>
    private static byte[] ClockPacket(int index, long pcr)
    {
        var packet = MediaPacket(0x0101, index);
        packet[3] = (byte)(0x30 | (index & 0x0F));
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

    [Theory]
    [InlineData(0x0300)]
    [InlineData(0x1FFF)]
    public async Task PcrRoutingAndUndeliveredTracks(int pcrPid)
    {
        var clock = ClockPacket(0, 10_000_000);
        clock[1] = 3;
        clock[2] = 0;
        var audio = MediaPacket(0x101, 7);
        byte[][] input = [Section(0, Pat((1, 0x1000)), 0),
            Section(0x1000, Pmt(1, 0, pcrPid, (0x0F, 0x101), (0x0F, 0x555)), 0),
            audio, MediaPacket(0x1FFF, 1), clock, audio];
        await File.WriteAllBytesAsync(Source, input.SelectMany(packet => packet).ToArray());
        await RunAsync(ExitCodes.InvalidInput, default, "filter", Source, "-o", Target, "--keep-pid", "0x101", "--keep-pid", "0x555");
        Assert.False(File.Exists(Target));
        var args = pcrPid == 0x0300 ? new[] { "--keep-pid", "0x300" } : ["--program", "1"];
        var report = await RunAsync(ExitCodes.Success, default, ["filter", Source, "-o", Target, ..args]);
        var packets = Packets(File.ReadAllBytes(Target));
        Assert.DoesNotContain(packets, packet => Pid(packet) == 0x1FFF);
        var pmt = packets.First(packet => Pid(packet) == 0x1000);
        Assert.Equal(pcrPid, ((pmt[13] & 31) << 8) | pmt[14]);
        if (pcrPid == 0x0300)
        {
            Assert.Equal([1], report.Output.Report().Rows("programs").Select(item => item.GetInt32()));
            Assert.Equal(clock, Assert.Single(packets, packet => Pid(packet) == 0x300));
            Assert.DoesNotContain(packets, packet => Pid(packet) == 0x101);
            Assert.Equal(13, pmt[7]); // PMT 只声明 PCR，基本流列表为空。
        }
        else
        {
            File.Delete(Target);
            var pidReport = await RunAsync(ExitCodes.Success, default, "filter", Source, "-o", Target, "--keep-pid", "0x101");
            Assert.Empty(pidReport.Output.Report().Rows("pcr_only_pids"));
            Assert.Equal([0, 0x101, 0x1000], Packets(File.ReadAllBytes(Target)).Select(Pid).Distinct().Order());
        }
    }

    [Fact]
    public async Task LateProgramAndServiceInformationAreWritten()
    {
        RepairCommandTests.WriteStream(Source, 140_000, _ => true);
        var media = MediaPacket(0x201, 1);
        var eit = MediaPacket(0x12, 2);
        using (var stream = new FileStream(Source, FileMode.Append))
        {
            stream.Write(Section(0, Pat((1, 0x100), (2, 0x1001)), 1));
            stream.Write(Section(0x1001, Pmt(2, 0, 0x201, (0x0F, 0x201)), 0));
            stream.Write(media);
            stream.Write(eit);
        }
        var program = await RunAsync(ExitCodes.Success, default, "filter", Source, "-o", Target, "--program", "2");
        Assert.Equal(0x1001, program.Output.Report().Number("pmt_pid"));
        var output = Packets(File.ReadAllBytes(Target));
        Assert.Equal([0, 0x201, 0x1001], output.Select(Pid).Distinct().Order());
        Assert.Equal(media, Assert.Single(output, packet => Pid(packet) == 0x201));
        File.Delete(Target);
        var report = await RunAsync(ExitCodes.Success, default, "filter", Source, "-o", Target, "--keep-pid", "0x101");
        Assert.Equal([0x0012], report.Output.Report().Rows("service_info_pids").Select(item => item.GetInt32()));
        Assert.Equal(eit, Assert.Single(Packets(File.ReadAllBytes(Target)), packet => Pid(packet) == 0x12));
        File.Delete(Target);
        await RunAsync(ExitCodes.Success, default, "filter", Source, "-o", Target, "--keep-pid", "0x101", "--no-service-info");
        Assert.DoesNotContain(Packets(File.ReadAllBytes(Target)), packet => Pid(packet) == 0x12);
    }

    [Theory]
    [InlineData("Use exactly one", "--keep-pid", "0x0101", "--program", "1")]
    [InlineData("Use exactly one")]
    [InlineData("--no-service-info only applies", "--program", "1", "--no-service-info")]
    [InlineData("Invalid --keep-pid", "--keep-pid", "0x2000")]
    public async Task InvalidFilterSelection(string message, params string[] options)
    {
        var result = await RunAsync(1, default, ["filter", Source, "-o", Target, .. options]);
        Assert.Contains(message, result.Error);
        Assert.False(File.Exists(Target));
    }

    [Fact]
    public async Task FilterRejectsTheUnknownPidOption()
    {
        var result = await RunAsync(ExitCodes.InvalidArguments, default, "filter", Source, "-o", Target, "--pid", "0x0101");
        Assert.Contains("Unrecognized command or argument: --pid", result.Error);
        Assert.Contains("Run tscutter filter --help", result.Error);
        Assert.False(File.Exists(Target));
    }

    [Fact]
    public async Task ProgramFilterKeepsM2tsArrivalHeaders()
    {
        var media = MediaPacket(0x101, 1);
        byte[][] packets = [Section(0, Pat((1, 0x100)), 0), Section(0x100, Pmt(1, 0, 0x101, (0x1B, 0x101)), 0),
            media, media, media, media, media, media];
        await File.WriteAllBytesAsync(Source, packets.SelectMany((packet, i) => new byte[] { 0, 0, 0, (byte)i }.Concat(packet)).ToArray());
        var report = await RunAsync(ExitCodes.Success, default, "filter", Source, "-o", Target, "--program", "1");
        Assert.Equal(192, report.Output.Report().Number("packet_size"));
        var data = File.ReadAllBytes(Target);
        Assert.Equal(0, data.Length % 192);
        Assert.Equal(Enumerable.Range(2, 6), data.Chunk(192).Where(packet => packet.AsSpan(4).SequenceEqual(media)).Select(packet => (int)packet[3]));
        File.Delete(Target);
        await RunAsync(ExitCodes.InvalidInput, default, "filter", Source, "-o", Target, "--keep-pid", "0x101");
        Assert.False(File.Exists(Target));
    }

    [Fact]
    public async Task AnOccupiedTemporaryPathIsLeftUntouched()
    {
        File.WriteAllText(Temporary, "theirs");
        await Assert.ThrowsAsync<MediaOutputConflictException>(() =>
            Commands.WritePathThroughTemporaryAsync(Text, Temporary, Target, path => WriteAsync(path, fail: false)));
        Assert.Equal("theirs", File.ReadAllText(Temporary));
        AssertOnlyFiles("partial.tmp");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailureAfterCreatingRemovesTheTemporaryFileOnce(bool serviceDiscards)
    {
        var failure = await Assert.ThrowsAsync<IOException>(() =>
            Commands.WritePathThroughTemporaryAsync(Text, Temporary, Target, path => WriteAsync(path, fail: true, serviceDiscards)));
        Assert.Equal("simulated write failure", failure.Message);
        AssertOnlyFiles(OperatingSystem.IsWindows() ? [] : ["partial.tmp"]);
        // 本次调用已结束清理：之后在同一路径创建的文件保留。
        File.WriteAllText(Temporary, "later");
        Assert.Equal("later", File.ReadAllText(Temporary));
    }

    [Fact]
    public async Task ATargetCreatedBeforePublishingIsKeptAndTheTemporaryFileRemoved()
    {
        await Assert.ThrowsAsync<MediaOutputConflictException>(() =>
            Commands.WritePathThroughTemporaryAsync(Text, Temporary, Target, async path =>
            {
                await WriteAsync(path, fail: false);
                File.WriteAllText(Target, "theirs");
                return 0;
            }));
        Assert.Equal("theirs", File.ReadAllText(Target));
        AssertOnlyFiles(OperatingSystem.IsWindows() ? ["out.ts"] : ["out.ts", "partial.tmp"]);
    }

    [Fact]
    public async Task ASuccessfulWriteIsPublishedAndNotCleanedUp()
    {
        Assert.Equal(1, await Commands.WritePathThroughTemporaryAsync(Text, Temporary, Target, path => WriteAsync(path, fail: false)));
        Assert.Equal(new byte[188], File.ReadAllBytes(Target));
        AssertOnlyFiles("out.ts");
    }

    [Theory]
    [InlineData("timeline", "--analyze-only")]
    [InlineData("filter", "--keep-pid", "0x0101")]
    public async Task TargetsThatExistOrEqualTheInputAreRefusedBeforeReading(string command, params string[] options)
    {
        RepairCommandTests.WriteStream(Source, 20, _ => true);
        File.WriteAllText(Target, "kept");
        string[] target = ["-o", Target];
        string[] same = ["-o", Source];
        string[] mode = command == "timeline" ? [] : options;
        Assert.Contains("already exists", (await RunAsync(ExitCodes.FileError, CancellationToken.None,
            [command, Source, .. target, .. mode])).Error);
        Assert.Contains("different file", (await RunAsync(ExitCodes.FileError, CancellationToken.None,
            [command, Source, .. same, .. mode])).Error);
        Assert.Equal("kept", File.ReadAllText(Target));
        AssertOnlyFiles("source.ts", "out.ts");
    }

    [Theory]
    [InlineData("--program", "1")]
    [InlineData("--keep-pid", "0x0101")]
    public async Task OverwriteReplacesAnExistingFilterTarget(string option, string value)
    {
        RepairCommandTests.WriteStream(Source, 20, _ => true);
        var input = File.ReadAllBytes(Source);
        File.WriteAllText(Target, "kept");

        Assert.Contains("add --overwrite", (await RunAsync(ExitCodes.FileError, default,
            "filter", Source, "-o", Target, option, value)).Error);
        Assert.Contains("different file", (await RunAsync(ExitCodes.FileError, default,
            "filter", Source, "-o", Source, option, value, "--overwrite")).Error);
        Assert.Equal("kept", File.ReadAllText(Target));

        await RunAsync(ExitCodes.Success, default, "filter", Source, "-o", Target, option, value, "--overwrite");
        Assert.Contains(0x101, Packets(File.ReadAllBytes(Target)).Select(Pid));
        Assert.Equal(input, File.ReadAllBytes(Source));
        AssertOnlyFiles("source.ts", "out.ts");
    }

    [Fact]
    public async Task OverwriteNeedsAnOutputAndRefusesAFolder()
    {
        RepairCommandTests.WriteStream(Source, 20, _ => true);
        var folder = Path.Combine(_directory, "folder");
        Directory.CreateDirectory(folder);
        Assert.Contains("--overwrite only applies to -o/--output.", (await RunAsync(ExitCodes.InvalidArguments, default,
            "timeline", Source, "--analyze-only", "--overwrite")).Error);
        Assert.Contains("--overwrite needs -o/--output.", (await RunAsync(ExitCodes.InvalidArguments, default,
            "filter", Source, "--overwrite")).Error);
        Assert.Contains("is a folder", (await RunAsync(ExitCodes.FileError, default,
            "filter", Source, "-o", folder, "--keep-pid", "0x0101", "--overwrite")).Error);
        Assert.Contains("is a folder", (await RunAsync(ExitCodes.FileError, default,
            "timeline", Source, "-o", folder, "--overwrite")).Error);
        AssertOnlyFiles("source.ts", "folder");
    }

    /// <summary>
    /// 按服务的写法写出：经宿主规则以新建方式创建 <paramref name="path"/>，写入一个包；<paramref name="fail"/> 时写到一半出错，
    /// <paramref name="serviceDiscards"/> 时先像服务一样放弃半成品（交给宿主）再抛出。
    /// </summary>
    private static async Task<int> WriteAsync(string path, bool fail, bool serviceDiscards = false)
    {
        await using (var stream = TsOutputFiles.Create(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
                         FileOptions.None))
            await stream.WriteAsync(new byte[188]);
        if (!fail)
            return 1;
        if (serviceDiscards)
            MediaFileAccessHost.Current.DiscardOutput(path);
        throw new IOException("simulated write failure");
    }

    private void AssertOnlyFiles(params string[] names) =>
        Assert.Equal(names.Order(StringComparer.Ordinal),
            Directory.EnumerateFileSystemEntries(_directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));

    private static async Task<(string Output, string Error)> RunAsync(int expected, CancellationToken token, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var (previousOutput, previousError) = (Console.Out, Console.Error);
        Console.SetOut(output);
        Console.SetError(error);
        int code;
        try
        {
            code = await CommandLine.RunAsync([.. args, "--lang", "en-US", .. args.Contains("--format") ? Array.Empty<string>() : ["--format", "json"]], token);
        }
        finally
        {
            Console.SetOut(previousOutput);
            Console.SetError(previousError);
        }
        Assert.True(code == expected, $"exit {code}{Environment.NewLine}{output}{error}");
        return (output.ToString(), error.ToString());
    }
}
