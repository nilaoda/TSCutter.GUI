using System.Buffers.Binary;
using Xunit;

namespace TSCutter.CLI.Tests;

[CollectionDefinition(nameof(ConsoleCollection), DisableParallelization = true)]
public sealed class ConsoleCollection;

/// <summary>
/// 在进程内运行 repair 命令：用生成的单视频轨 TS 构造受损参考源和辅助源，按键值输出核对分析与写出结果，
/// 并用 check 命令复检输出。命令行会替换标准输出，因此本组测试不与其他测试并行。
/// </summary>
[Collection(nameof(ConsoleCollection))]
public sealed class RepairCommandTests : IDisposable
{
    private const int PacketSize = 188;
    private const int PmtPid = 0x0100;
    private const int VideoPid = 0x0101;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"tscutter-repair-{Guid.NewGuid():N}");

    public RepairCommandTests() => Directory.CreateDirectory(_directory);

    private string Reference => Path.Combine(_directory, "reference.ts");
    private string Donor => Path.Combine(_directory, "donor.ts");
    private string Output => Path.Combine(_directory, "output.ts");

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

    [Fact]
    public async Task ExtendCanWriteACleanReferenceAndAnalysisDoesNotCreateOutput()
    {
        WriteStream(Reference, 100, frame => frame is >= 20 and < 80);
        WriteStream(Donor, 100, _ => true);
        var analysis = await RunAsync(ExitCodes.Success, "repair", Reference, "--donor", Donor,
            "--extend", "--analyze-only");
        var coverage = analysis.Report.GetProperty("coverage");
        Assert.True(coverage.GetProperty("added_head_seconds").GetDouble() > 0);
        Assert.True(coverage.GetProperty("added_tail_seconds").GetDouble() > 0);
        AssertOnlyFiles("reference.ts", "donor.ts");
        var repair = await RunAsync(ExitCodes.Success, "repair", Reference, "--donor", Donor, "--extend", "-o", Output);
        Assert.Equal(0, repair.Report.Number("errors_before"));
        Assert.Equal(0, repair.Report.Number("errors_after"));
        Assert.Equal(Enumerable.Range(0, 100), SplitPackets(ReadPackets(Output, VideoPid)).Select(FrameNumber));
        Assert.Equal(0, (await RunAsync(ExitCodes.Success, "check", Output)).Report.Number("errors"));
    }

    [Fact]
    public async Task RepairFillsMissingPacketsAndCheckConfirmsTheOutput()
    {
        WriteStream(Reference, 120, frame => frame is not (60 or 61));
        WriteStream(Donor, 120, _ => true);

        var before = await RunAsync(ExitCodes.CheckFoundErrors, "check", Reference);
        Assert.Equal(1, before.Report.Number("errors"));
        var gap = Assert.Single(before.Report.Rows("events"), item => item.Text("severity") == "error");
        Assert.InRange(gap.GetProperty("time").GetDouble(), 2.2, 2.6);
        Assert.True(gap.GetProperty("source_time").GetDouble() >= gap.GetProperty("time").GetDouble());

        var repair = await RunAsync(ExitCodes.Success, "repair", Reference, "--donor", Donor, "-o", Output);
        Assert.Equal(1, repair.Report.Number("issues"));
        Assert.Equal(1, repair.Report.Number("repairable_issues"));
        Assert.Equal(1, repair.Report.Number("errors_before"));
        Assert.Equal(0, repair.Report.Number("errors_after"));
        Assert.Equal(1, repair.Report.Number("repaired_gaps"));
        Assert.Equal(2, repair.Report.Number("repaired_packets"));
        Assert.Equal(Output, repair.Report.Text("output"));
        Assert.Equal(new FileInfo(Output).Length, repair.Report.Number("output_bytes"));

        var after = await RunAsync(ExitCodes.Success, "check", Output);
        Assert.Equal(0, after.Report.Number("errors"));
        Assert.Equal(ReadPackets(Donor, VideoPid), ReadPackets(Output, VideoPid));
        AssertOnlyFiles("reference.ts", "donor.ts", "output.ts");
    }

    [Fact]
    public async Task AnalyzeOnlyReportsCandidatesWithoutCreatingFiles()
    {
        WriteStream(Reference, 120, frame => frame is not (60 or 61));
        WriteStream(Donor, 120, _ => true);

        var result = await RunAsync(ExitCodes.Success, "repair", Reference, "--donor", Donor, "--analyze-only");
        Assert.Equal(Reference, result.Report.Text("reference"));
        Assert.Equal(["reference", "donor"], result.Report.Rows("sources").Select(source => source.Text("role")));
        Assert.Equal([1L, 0L], result.Report.Rows("sources").Select(source => source.Number("continuity_errors")));
        Assert.Contains(result.Report.Rows("tracks"), track => track.Number("pid") == 0x101 &&
            track.Number("issues") == 1 && track.Number("repairable") == 1);
        Assert.Empty(result.Report.Rows("long_gaps"));
        Assert.False(result.Report.Flag("long_gaps_matched"));
        Assert.Equal(1, result.Report.Number("planned_gaps"));
        Assert.False(result.Report.Has("output"));
        AssertOnlyFiles("reference.ts", "donor.ts");
    }

    [Fact]
    public async Task LongGapsAreMatchedAndFilledOnlyWhenRequested()
    {
        // 缺失 40 帧（1.6 秒）构成大段缺口。
        WriteStream(Reference, 120, frame => frame is < 40 or >= 80);
        WriteStream(Donor, 120, _ => true);

        var pending = await RunAsync(ExitCodes.Success, "repair", Reference, "--donor", Donor, "--analyze-only");
        Assert.Single(pending.Report.Rows("long_gaps"));
        Assert.False(pending.Report.Flag("long_gaps_matched"));
        Assert.Contains(pending.Report.Rows("long_gaps"), gap => gap.Text("result") == "pending");
        Assert.Equal(0, pending.Report.Number("planned_long_gaps"));
        Assert.Contains("--match-large-gaps", pending.Error);

        var matched = await RunAsync(ExitCodes.Success, "repair", Reference, "--donor", Donor, "--analyze-only", "--match-large-gaps");
        Assert.True(matched.Report.Flag("long_gaps_matched"));
        Assert.Contains(matched.Report.Rows("long_gaps"), gap => gap.Number("tracks") == 1 && gap.Text("result") == "full");
        Assert.Equal(1, matched.Report.Number("planned_long_gaps"));
        AssertOnlyFiles("reference.ts", "donor.ts");

        var repair = await RunAsync(ExitCodes.Success, "repair", Reference, "--donor", Donor, "-o", Output, "--match-large-gaps");
        Assert.Equal(1, repair.Report.Number("repaired_long_gaps"));
        Assert.Equal(0, repair.Report.Number("errors_after"));
        Assert.Equal(0, (await RunAsync(ExitCodes.Success, "check", Output)).Report.Number("errors"));
        Assert.Equal(ReadPackets(Donor, VideoPid), ReadPackets(Output, VideoPid));
    }

    [Fact]
    public async Task MissingFramesJustBeforeALongGapAreRestoredInBothModes()
    {
        // 第 30、31 帧缺失后不到 2 秒又缺第 80–119 帧：匹配大段缺口时两处合并为同一次故障。
        WriteStream(Reference, 160, frame => frame is not (30 or 31) and not (>= 80 and < 120));
        WriteStream(Donor, 160, _ => true);
        var donorPackets = SplitPackets(ReadPackets(Donor, VideoPid));

        foreach (var (name, options) in new[] { ("normal.ts", Array.Empty<string>()), ("matched.ts", ["--match-large-gaps"]) })
        {
            var output = Path.Combine(_directory, name);
            var repair = await RunAsync(ExitCodes.Success, ["repair", Reference, "--donor", Donor, "-o", output, .. options]);
            Assert.Equal(0, repair.Report.Number("errors_after"));
            var packets = SplitPackets(ReadPackets(output, VideoPid));
            Assert.Equal(Enumerable.Range(0, 160), packets.Select(FrameNumber));
            Assert.Equal(donorPackets.Select(packet => packet[4..]), packets.Select(packet => packet[4..]));
        }
    }

    [Fact]
    public async Task LongGapsMatchedReportsWhetherMatchingRan()
    {
        // 没有大段缺口时即使指定开关也不运行匹配。
        WriteStream(Reference, 120, frame => frame is not (60 or 61));
        WriteStream(Donor, 120, _ => true);
        var none = await RunAsync(ExitCodes.Success, "repair", Reference, "--donor", Donor, "--analyze-only", "--match-large-gaps");
        Assert.Empty(none.Report.Rows("long_gaps"));
        Assert.False(none.Report.Flag("long_gaps_matched"));

        // 运行了匹配但辅助源同样缺这一段：已匹配，结果为 none。
        File.Delete(Reference);
        File.Delete(Donor);
        WriteStream(Reference, 120, frame => frame is < 40 or >= 80);
        File.Copy(Reference, Donor);
        var unmatched = await RunAsync(ExitCodes.Success, "repair", Reference, "--donor", Donor, "--analyze-only", "--match-large-gaps");
        Assert.Single(unmatched.Report.Rows("long_gaps"));
        Assert.True(unmatched.Report.Flag("long_gaps_matched"));
        Assert.Contains(unmatched.Report.Rows("long_gaps"), gap => gap.Text("result") == "none");
        Assert.Equal(0, unmatched.Report.Number("planned_long_gaps"));
    }

    [Fact]
    public async Task AnExistingFileAtTheTemporaryPathIsNotTakenOver()
    {
        var temporary = Path.Combine(_directory, ".tscutter-repair-taken.tmp");
        File.WriteAllText(temporary, "kept");
        var written = false;

        await Assert.ThrowsAsync<IOException>(() => Commands.WriteThroughTemporaryAsync(
            CLIText.For(CLILanguage.English), temporary, Output, async openOutput =>
            {
                await using var stream = openOutput();
                written = true;
                return 0;
            }));
        Assert.False(written);
        Assert.Equal("kept", File.ReadAllText(temporary));
        Assert.False(File.Exists(Output));
    }

    [Fact]
    public async Task ATargetCreatedBeforePublishingIsKeptAndTheTemporaryFileRemoved()
    {
        var temporary = Path.Combine(_directory, ".tscutter-repair-race.tmp");
        var conflict = await Assert.ThrowsAsync<TSCutter.Core.IO.MediaOutputConflictException>(() =>
            Commands.WriteThroughTemporaryAsync(CLIText.For(CLILanguage.English), temporary, Output, async openOutput =>
            {
                await using (var stream = openOutput())
                    await stream.WriteAsync("repaired"u8.ToArray());
                // 另一个进程在发布前抢先创建了目标。
                File.WriteAllText(Output, "other");
                return 0;
            }));
        Assert.False(conflict.SameAsSource);
        Assert.Equal("other", File.ReadAllText(Output));
        AssertOnlyFiles("output.ts");
    }

    [Fact]
    public async Task APublishedOutputIsNoLongerCleanedUp()
    {
        var temporary = Path.Combine(_directory, ".tscutter-repair-done.tmp");
        var result = await Commands.WriteThroughTemporaryAsync(CLIText.For(CLILanguage.English), temporary, Output,
            async openOutput =>
            {
                await using (var stream = openOutput())
                    await stream.WriteAsync("repaired"u8.ToArray());
                return 7;
            });
        Assert.Equal(7, result);
        Assert.Equal("repaired", File.ReadAllText(Output));
        AssertOnlyFiles("output.ts");
    }

    [Fact]
    public async Task ProblemsWithoutDonorCoverageRemainAfterPartialRepair()
    {
        WriteStream(Reference, 160, frame => frame is not (30 or 31 or 120 or 121));
        // 辅助源同样缺少第二处的两帧，只能补齐第一处。
        WriteStream(Donor, 160, frame => frame is not (120 or 121));

        var repair = await RunAsync(ExitCodes.Success, "repair", Reference, "--donor", Donor, "-o", Output);
        Assert.Equal(2, repair.Report.Number("issues"));
        Assert.Equal(1, repair.Report.Number("repairable_issues"));
        Assert.Equal(2, repair.Report.Number("errors_before"));
        Assert.Equal(1, repair.Report.Number("errors_after"));
        Assert.Equal(1, repair.Report.Number("repaired_gaps"));
        Assert.Equal(1, (await RunAsync(ExitCodes.CheckFoundErrors, "check", Output)).Report.Number("errors"));
    }

    [Fact]
    public async Task NothingRepairableIsReportedWithoutWritingAFile()
    {
        WriteStream(Reference, 120, frame => frame is not (60 or 61));
        File.Copy(Reference, Donor);

        var analysis = await RunAsync(ExitCodes.Success, "repair", Reference, "--donor", Donor, "--analyze-only");
        Assert.Equal(1, analysis.Report.Number("issues"));
        Assert.Equal(0, analysis.Report.Number("repairable_issues"));

        var repair = await RunAsync(ExitCodes.InvalidInput, "repair", Reference, "--donor", Donor, "-o", Output);
        Assert.Equal(0, repair.Report.Number("planned_gaps"));
        Assert.Contains("no file was written", repair.Error);
        AssertOnlyFiles("reference.ts", "donor.ts");
    }

    [Fact]
    public async Task InputsAndExistingTargetsAreNeverOverwritten()
    {
        WriteStream(Reference, 120, frame => frame is not (60 or 61));
        WriteStream(Donor, 120, _ => true);
        var reference = File.ReadAllBytes(Reference);
        var donor = File.ReadAllBytes(Donor);
        File.WriteAllText(Output, "existing");

        foreach (var target in new[] { Donor, Reference, Path.Combine(_directory, "DONOR.TS") })
        {
            if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS() && target.EndsWith("DONOR.TS"))
                continue;
            var conflict = await RunAsync(ExitCodes.FileError, "repair", Reference, "--donor", Donor, "-o", target);
            Assert.Contains("different file from the input", conflict.Error);
            Assert.Empty(conflict.Output);
        }
        var existing = await RunAsync(ExitCodes.FileError, "repair", Reference, "--donor", Donor, "-o", Output);
        Assert.Contains("already exists", existing.Error);

        Assert.Equal(reference, File.ReadAllBytes(Reference));
        Assert.Equal(donor, File.ReadAllBytes(Donor));
        Assert.Equal("existing", File.ReadAllText(Output));
        AssertOnlyFiles("reference.ts", "donor.ts", "output.ts");
    }

    [Fact]
    public async Task OverwriteReplacesAnExistingTargetButNeverAnInput()
    {
        WriteStream(Reference, 120, frame => frame is not (60 or 61));
        WriteStream(Donor, 120, _ => true);
        var reference = File.ReadAllBytes(Reference);
        File.WriteAllText(Output, "existing");

        Assert.Contains("add --overwrite",
            (await RunAsync(ExitCodes.FileError, "repair", Reference, "--donor", Donor, "-o", Output)).Error);
        Assert.Contains("different file from the input",
            (await RunAsync(ExitCodes.FileError, "repair", Reference, "--donor", Donor, "-o", Donor, "--overwrite")).Error);
        Assert.Contains("--overwrite only applies to -o/--output.",
            (await RunAsync(ExitCodes.InvalidArguments, "repair", Reference, "--donor", Donor, "--analyze-only", "--overwrite")).Error);
        Assert.Equal("existing", File.ReadAllText(Output));

        var repair = await RunAsync(ExitCodes.Success, "repair", Reference, "--donor", Donor, "-o", Output, "--overwrite");
        Assert.Equal(1, repair.Report.Number("repaired_gaps"));
        Assert.Equal(0x47, File.ReadAllBytes(Output)[0]);
        Assert.Equal(reference, File.ReadAllBytes(Reference));
        AssertOnlyFiles("reference.ts", "donor.ts", "output.ts");
    }

    [Theory]
    [InlineData("Use either --analyze-only or -o/--output, not both.", "--analyze-only", "-o", "output.ts")]
    [InlineData("--match-large-gaps needs --analyze-only or -o/--output.", "--match-large-gaps")]
    [InlineData("--extend needs --analyze-only or -o/--output.", "--extend")]
    public async Task ModeMustBeAnalyzeOnlyOrOutput(string message, params string[] options)
    {
        WriteStream(Reference, 120, _ => true);
        WriteStream(Donor, 120, _ => true);
        var result = await RunAsync(ExitCodes.InvalidArguments, ["repair", Reference, "--donor", Donor, .. options]);
        Assert.Contains(message, result.Error);
        AssertOnlyFiles("reference.ts", "donor.ts");
    }

    [Fact]
    public async Task OnlyTheRecordingsListsTheReferenceAndTheDonorsInOrder()
    {
        WriteStream(Reference, 120, _ => true);
        WriteStream(Donor, 100, _ => true);
        var result = await RunAsync(ExitCodes.Success, "repair", Reference, "--donor", Donor);
        var inputs = result.Report.Rows("inputs").ToArray();
        Assert.Equal(2, inputs.Length);
        Assert.Equal(["reference", "donor"], inputs.Select(input => input.Text("role")));
        Assert.Contains(inputs, input => input.Text("path") == Reference);
        Assert.Contains(inputs, input => input.Text("path") == Donor);
        AssertOnlyFiles("reference.ts", "donor.ts");
    }

    [Fact]
    public async Task SourcesMustBeDistinctAndAtLeastOneDonorIsRequired()
    {
        WriteStream(Reference, 120, _ => true);
        var duplicate = await RunAsync(ExitCodes.InvalidArguments, "repair", Reference, "--donor",
            Path.Combine(_directory, ".", "reference.ts"), "--analyze-only");
        Assert.Contains("The same file is given more than once", duplicate.Error);
        var missing = await RunAsync(ExitCodes.InvalidArguments, "repair", Reference, "--analyze-only");
        Assert.Contains("--donor", missing.Error);
        // 辅助源只能用 --donor 给出：多出的裸路径不是参数。
        var bare = await RunAsync(ExitCodes.InvalidArguments, "repair", Reference, Reference + ".donor", "--analyze-only");
        Assert.Contains(Reference + ".donor", bare.Error);
    }

    [Fact]
    public async Task CancellingDuringWriteRemovesOnlyTheTemporaryFile()
    {
        // 输入足够长，使写出持续到观察到临时文件之后。
        WriteStream(Reference, 100_000, frame => frame != 50_000);
        WriteStream(Donor, 100_000, _ => true);
        using var cancellation = new CancellationTokenSource();
        using var watcher = new FileSystemWatcher(_directory, ".tscutter-repair-*.tmp");
        watcher.Created += (_, _) => cancellation.Cancel();
        watcher.EnableRaisingEvents = true;

        var result = await RunAsync(ExitCodes.Cancelled, cancellation.Token, "repair", Reference, "--donor", Donor, "-o", Output);
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Contains("Cancelled.", result.Error);
        AssertOnlyFiles("reference.ts", "donor.ts");
    }

    private void AssertOnlyFiles(params string[] names) =>
        Assert.Equal(names.Order(StringComparer.Ordinal),
            Directory.EnumerateFileSystemEntries(_directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));

    private Task<CLIRun> RunAsync(int expected, params string[] args) =>
        RunAsync(expected, CancellationToken.None, args);

    private static async Task<CLIRun> RunAsync(int expected, CancellationToken token, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var (previousOutput, previousError) = (Console.Out, Console.Error);
        Console.SetOut(output);
        Console.SetError(error);
        int code;
        try
        {
            code = await CommandLine.RunAsync([.. args, "--lang", "en-US", "--format", "json"], token);
        }
        finally
        {
            Console.SetOut(previousOutput);
            Console.SetError(previousError);
        }
        var run = new CLIRun(output.ToString(), error.ToString());
        Assert.True(code == expected, $"exit {code}{Environment.NewLine}{run.Output}{run.Error}");
        return run;
    }

    /// <summary>
    /// 单节目单视频轨 TS：开头一份 PAT/PMT，之后每帧一个携带 PTS 的视频 PES 包，帧间隔 40 毫秒。
    /// 未保留的帧直接跳过，后续包保留原连续计数，在参考源中形成真实的连续性缺口。
    /// </summary>
    internal static void WriteStream(string path, int frameCount, Func<int, bool> keep)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
        stream.Write(CreateSectionPacket(0x0000, BuildPatSection()));
        stream.Write(CreateSectionPacket(PmtPid, BuildPmtSection()));
        var packet = new byte[PacketSize];
        for (var frame = 0; frame < frameCount; frame++)
        {
            if (!keep(frame))
                continue;
            WriteVideoPacket(packet, frame);
            stream.Write(packet);
        }
    }

    private static void WriteVideoPacket(byte[] packet, int frame)
    {
        WriteHeader(packet, VideoPid, frame & 0x0F, payloadStart: true);
        var payload = packet.AsSpan(4);
        payload[..9].Clear();
        payload[2] = 1;
        payload[3] = 0xE0;
        payload[6] = 0x80;
        payload[7] = 0x80;
        payload[8] = 5;
        WritePts(payload.Slice(9, 5), frame * 3_600L);
        for (var index = 14; index < payload.Length; index++)
            payload[index] = (byte)(frame * 17 + index);
        BinaryPrimitives.WriteInt32BigEndian(payload.Slice(14, sizeof(int)), frame);
    }

    private static byte[] CreateSectionPacket(int pid, byte[] section)
    {
        var packet = new byte[PacketSize];
        Array.Fill(packet, (byte)0xFF);
        WriteHeader(packet, pid, 0, payloadStart: true);
        packet[4] = 0;
        section.CopyTo(packet.AsSpan(5));
        return packet;
    }

    private static void WriteHeader(byte[] packet, int pid, int continuityCounter, bool payloadStart)
    {
        packet[0] = 0x47;
        packet[1] = (byte)((payloadStart ? 0x40 : 0) | ((pid >> 8) & 0x1F));
        packet[2] = (byte)pid;
        packet[3] = (byte)(0x10 | (continuityCounter & 0x0F));
    }

    private static byte[] BuildPatSection() => AppendCrc([
        0x00, 0xB0, 0x0D, 0x00, 0x01, 0xC1, 0x00, 0x00,
        0x00, 0x01, 0xE0 | (PmtPid >> 8), PmtPid & 0xFF
    ]);

    private static byte[] BuildPmtSection() => AppendCrc([
        0x02, 0xB0, 0x12, 0x00, 0x01, 0xC1, 0x00, 0x00,
        0xE0 | (VideoPid >> 8), VideoPid & 0xFF, 0xF0, 0x00,
        0x1B, 0xE0 | (VideoPid >> 8), VideoPid & 0xFF, 0xF0, 0x00
    ]);

    private static byte[] AppendCrc(byte[] section)
    {
        var crc = uint.MaxValue;
        foreach (var value in section)
        {
            crc ^= (uint)value << 24;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
        }
        return [.. section, (byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc];
    }

    private static void WritePts(Span<byte> value, long pts)
    {
        value[0] = (byte)(0x21 | (((pts >> 30) & 0x07) << 1));
        value[1] = (byte)(pts >> 22);
        value[2] = (byte)(0x01 | (((pts >> 15) & 0x7F) << 1));
        value[3] = (byte)(pts >> 7);
        value[4] = (byte)(0x01 | ((pts & 0x7F) << 1));
    }

    private static List<byte[]> SplitPackets(byte[] data) =>
        Enumerable.Range(0, data.Length / PacketSize).Select(index => data[(index * PacketSize)..((index + 1) * PacketSize)]).ToList();

    /// <summary>WriteVideoPacket 在 PES 头后写入的帧号。</summary>
    private static int FrameNumber(byte[] packet) => BinaryPrimitives.ReadInt32BigEndian(packet.AsSpan(4 + 14, sizeof(int)));

    /// <summary>按包序取出某个 PID 的全部包。</summary>
    private static byte[] ReadPackets(string path, int pid)
    {
        var data = File.ReadAllBytes(path);
        var result = new List<byte>();
        for (var offset = 0; offset + PacketSize <= data.Length; offset += PacketSize)
        {
            if (((data[offset + 1] & 0x1F) << 8 | data[offset + 2]) == pid)
                result.AddRange(data.AsSpan(offset, PacketSize));
        }
        return [.. result];
    }

    /// <summary>一次命令运行的标准输出与标准错误；键值输出中顶层字段可按键取值。</summary>
    private sealed class CLIRun(string output, string error)
    {
        public string Output { get; } = output;
        public string Error { get; } = error;
        public System.Text.Json.JsonElement Report => Output.Report();
    }
}
