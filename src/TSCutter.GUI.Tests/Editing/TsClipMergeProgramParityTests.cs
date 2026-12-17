using System.Buffers.Binary;
using System.Globalization;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Models.TransportStream.Processing;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Services.TransportStream.Analysis;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>按节目合并与音频延迟：桌面端服务与命令行 merge --program / --audio-delay-ms 使用同一份共用实现。</summary>
[Collection("Media file access")]
public sealed class TsClipMergeProgramParityTests : IDisposable
{
    // 双节目样例：节目 1 为视频 0x100、音频 0x101；节目 2 为视频 0x102、音频 0x103。
    private const int Program = 2;
    private const int VideoPid = 0x0102;
    private const int AudioPid = 0x0103;
    private const int PmtPid = 0x1001;
    private const int DelayMs = 120;
    private const uint CopyBits = 0xC000_0000;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"merge-program-{Guid.NewGuid():N}");

    public TsClipMergeProgramParityTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [NativeMediaTheory("frameaccurate")]
    [InlineData(188)]
    [InlineData(192)]
    public async Task ProgramMergeWithAudioDelayMatchesTheDesktopService(int stride)
    {
        var source = await SourceAsync(stride);
        var data = await File.ReadAllBytesAsync(source);
        var layout = TsPacketLayout.FromPacketOffset(stride, 0);
        var keyframes = Keyframes(data, layout);
        // 两段之间原时间线上相隔 2 个 GOP。
        TsClipMergeRange[] ranges =
        [
            Range(keyframes, 1, 3), Range(keyframes, 5, 7)
        ];

        var plain = await MergeBothAsync(source, ranges, 0, "plain");
        var delayed = await MergeBothAsync(source, ranges, DelayMs, "delayed");

        var output = await File.ReadAllBytesAsync(plain);
        var check = await new TsStreamAnalyzer().AnalyzeAsync(plain);
        Assert.Equal(0, check.TotalErrorCount);
        Assert.DoesNotContain(check.Events, item => item.Type is TsCheckEventType.ContinuityGap or
            TsCheckEventType.PcrBackward or TsCheckEventType.PtsBackward or TsCheckEventType.PtsJump);
        // 输出只含所选节目：PAT 只列节目 2，PMT 只列它的音视频，媒体包不含节目 1 的 PID。
        Assert.Equal([Program], check.Programs.Keys.Order());
        Assert.Equal([VideoPid, AudioPid], check.Programs[Program].StreamDefinitions.Keys.Order());
        Assert.Equal(PmtPid, check.Programs[Program].PmtPid);
        var pids = Packets(output, layout).Select(packet => TsPacketParser.Parse(packet).Pid).ToHashSet();
        Assert.Contains(VideoPid, pids);
        Assert.Contains(AudioPid, pids);
        Assert.DoesNotContain(0x0100, pids);
        Assert.DoesNotContain(0x0101, pids);
        Assert.DoesNotContain(0x1000, pids);
        AssertVideoContinuity(output, layout);
        if (layout.IsM2ts)
            AssertArrivalHeaders(output, layout);

        // 音频延迟只改写所选节目音轨的 PES 时间戳；其余字节（视频时间戳、PCR、CC、节目表）与零延迟输出相同。
        var shifted = await File.ReadAllBytesAsync(delayed);
        Assert.Equal(output.Length, shifted.Length);
        var audioHeaders = 0;
        for (var offset = 0; offset < output.Length; offset += stride)
        {
            var before = layout.GetPacketBody(output.AsSpan(), offset);
            var after = layout.GetPacketBody(shifted.AsSpan(), offset);
            var info = TsPacketParser.Parse(before);
            if (info.Pid == AudioPid && info.PayloadStart)
            {
                var (pts, dts) = Timestamps(before, info);
                var (shiftedPts, shiftedDts) = Timestamps(after, info);
                Assert.Equal(DelayMs * 90L, Wrap(shiftedPts!.Value - pts!.Value));
                if (dts is not null)
                    Assert.Equal(DelayMs * 90L, Wrap(shiftedDts!.Value - dts.Value));
                audioHeaders++;
            }
            else
                Assert.True(before.SequenceEqual(after), $"packet at {offset} changed");
            Assert.True(output.AsSpan(offset, layout.PrefixSize).SequenceEqual(shifted.AsSpan(offset, layout.PrefixSize)));
        }
        Assert.True(audioHeaders > 10);
    }

    [NativeMediaFact("frameaccurate")]
    public async Task ProgramArgumentsAreCheckedBeforeAnyOutputIsCreated()
    {
        var source = await SourceAsync(TsPacket.Size);
        var data = await File.ReadAllBytesAsync(source);
        var keyframes = Keyframes(data, TsPacketLayout.FromPacketOffset(TsPacket.Size, 0));
        string[] ranges = ["--segment", RangeArgument(Range(keyframes, 1, 3)), "--segment", RangeArgument(Range(keyframes, 5, 7))];
        var output = Path.Combine(_directory, "out.ts");

        // 节目不存在、视频 PID 不属于所选节目、多节目时未指定延迟节目、延迟超出范围：都不创建输出。
        Assert.Equal(3, await RunCLIAsync(["merge", source, "-o", output, "--program", "9", .. ranges]));
        Assert.Equal(1, await RunCLIAsync(["merge", source, "-o", output, "--program", "2", "--video-pid", "0x100", .. ranges]));
        Assert.Equal(1, await RunCLIAsync(["merge", source, "-o", output, "--audio-delay-ms", "120", .. ranges]));
        Assert.Equal(1, await RunCLIAsync(["merge", source, "-o", output, "--program", "2", "--audio-delay-ms", "5001", .. ranges]));
        Assert.False(File.Exists(output));

        await File.WriteAllTextAsync(output, "keep");
        Assert.Equal(2, await RunCLIAsync(["merge", source, "-o", output, "--program", "2", .. ranges]));
        Assert.Equal("keep", await File.ReadAllTextAsync(output));
        File.Delete(output);

        // 同一节目中的音频 PID 不能作为视频 PID；超出 int 范围边界的延迟值按参数错误处理。
        Assert.Equal(1, await RunCLIAsync(["merge", source, "-o", output, "--program", "2", "--video-pid", "0x103", .. ranges]));
        Assert.Equal(1, await RunCLIAsync(["merge", source, "-o", output, "--program", "2", "--audio-delay-ms", "-2147483648", .. ranges]));
        Assert.Equal(1, await RunCLIAsync(["merge", source, "-o", output, "--program", "2", "--audio-delay-ms", "-5001", .. ranges]));
        Assert.False(File.Exists(output));
        foreach (var bound in new[] { "-5000", "5000" })
        {
            Assert.Equal(0, await RunCLIAsync(["merge", source, "-o", output, "--program", "2", "--audio-delay-ms", bound, .. ranges]));
            File.Delete(output);
        }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task PreviewSelectionFromClipPointsIsCheckedAgainstTheInput()
    {
        var source = await SourceAsync(TsPacket.Size);
        var data = await File.ReadAllBytesAsync(source);
        var keyframes = Keyframes(data, TsPacketLayout.FromPacketOffset(TsPacket.Size, 0));
        TsClipMergeRange[] ranges = [Range(keyframes, 1, 3), Range(keyframes, 5, 7)];
        var output = Path.Combine(_directory, "out.ts");

        // 剪辑点的预览视频不在输入中时拒绝写出，显式视频 PID 可以指定目标。
        var missing = await SavePointsAsync(source, ranges, "missing", 0x333, 9);
        Assert.Equal(3, await RunCLIAsync(["cut", source, "-o", output, "--points", missing, "--audio-delay-ms", "120"]));
        Assert.False(File.Exists(output));
        Assert.Equal(0, await RunCLIAsync(["cut", source, "-o", output, "--points", missing, "--program", "2",
            "--video-pid", "0x102", "--audio-delay-ms", "120"]));
        File.Delete(output);

        // 桌面端也不会把延迟改到别的节目：目标节目在切点附近和文件开头都没有音轨时直接报错。
        var desktop = Path.Combine(_directory, "desktop.ts");
        var error = await Assert.ThrowsAsync<TsClipMergeException>(() => new TsClipMergeService().MergeAsync(new TsClipMergeRequest
        {
            SourcePath = source, OutputPath = desktop, VideoPid = VideoPid, Ranges = ranges,
            AudioOffset90k = DelayMs * 90L, AudioDelayProgramId = 9
        }));
        Assert.Equal(TsClipMergeErrorCode.AudioDelayTracksUnavailable, error.Code);
        Assert.False(File.Exists(desktop));

        // 预览音轨不能用作剪辑视频；显式指定视频后的结果与按字节段选择节目 2 相同。
        var audioPreview = await SavePointsAsync(source, ranges, "audio-preview", AudioPid, Program);
        Assert.Equal(3, await RunCLIAsync(["cut", source, "-o", output, "--points", audioPreview, "--program", "2"]));
        Assert.False(File.Exists(output));
        Assert.Equal(0, await RunCLIAsync(["cut", source, "-o", output, "--points", audioPreview, "--program", "2",
            "--video-pid", "0x102"]));
        var expected = Path.Combine(_directory, "expected.ts");
        Assert.Equal(0, await RunCLIAsync(["merge", source, "-o", expected, "--program", "2",
            .. ranges.SelectMany(range => new[] { "--segment", RangeArgument(range) })]));
        Assert.Equal(await File.ReadAllBytesAsync(expected), await File.ReadAllBytesAsync(output));
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData(188)]
    [InlineData(192)]
    public async Task DelayFallsBackToTheSourceCatalogWhenTheTargetPmtIsMissingNearTheCut(int stride)
    {
        // 切点之后去掉节目 2 的 PMT（换成空包，偏移不变），文件开头仍有完整的节目表；两个节目的音视频包都保留。
        var original = await File.ReadAllBytesAsync(await SourceAsync(TsPacket.Size));
        var keyframes = Keyframes(original, TsPacketLayout.FromPacketOffset(TsPacket.Size, 0));
        TsClipMergeRange[] tsRanges = [Range(keyframes, 1, 3), Range(keyframes, 5, 7)];
        var removed = 0;
        for (var offset = (int)tsRanges[0].StartPosition; offset < original.Length; offset += TsPacket.Size)
        {
            if (TsPacketParser.Parse(original.AsSpan(offset, TsPacket.Size)).Pid != PmtPid)
                continue;
            original.AsSpan(offset, TsPacket.Size).Fill(0xFF);
            original[offset] = 0x47;
            original[offset + 1] = 0x1F;
            original[offset + 3] = 0x10;
            removed++;
        }
        Assert.True(removed > 0);
        var source = await WrapAsync(original, stride, "missing-pmt");
        var ranges = tsRanges.Select(range => range with
        {
            StartPosition = range.StartPosition / TsPacket.Size * stride,
            EndPosition = range.EndPosition / TsPacket.Size * stride
        }).ToArray();
        var points = await SavePointsAsync(source, ranges, "missing-pmt", VideoPid, Program);
        var layout = TsPacketLayout.FromPacketOffset(stride, 0);
        var extension = Path.GetExtension(source);

        // 全节目输出：命令行与桌面端服务在相同设置下逐字节一致。桌面端服务不补充节目表，
        // 命令行默认会补，这里指定保持原样。
        var outputs = new Dictionary<int, byte[]>();
        foreach (var delayMs in new[] { 0, DelayMs })
        {
            var cli = Path.Combine(_directory, $"cli-{delayMs}{extension}");
            string[] args = ["cut", source, "-o", cli, "--points", points, "--missing-tables", "keep"];
            Assert.Equal(0, await RunCLIAsync(delayMs == 0 ? args : [.. args, "--audio-delay-ms", "120"]));
            var desktop = Path.Combine(_directory, $"desktop-{delayMs}{extension}");
            await new TsClipMergeService().MergeAsync(new TsClipMergeRequest
            {
                SourcePath = source, OutputPath = desktop, VideoPid = VideoPid, Ranges = ranges,
                AudioOffset90k = delayMs * 90L, AudioDelayProgramId = delayMs == 0 ? null : Program
            });
            outputs[delayMs] = await File.ReadAllBytesAsync(cli);
            Assert.Equal(await File.ReadAllBytesAsync(desktop), outputs[delayMs]);
        }
        AssertOnlyTargetAudioShifted(outputs[0], outputs[DelayMs], layout);

        // 桌面端按解复用器给出全部节目的音轨用于接缝时，延迟仍只作用于节目 2。
        var withTracks = new Dictionary<int, byte[]>();
        foreach (var delayMs in new[] { 0, DelayMs })
        {
            var desktop = Path.Combine(_directory, $"desktop-tracks-{delayMs}{extension}");
            await new TsClipMergeService().MergeAsync(new TsClipMergeRequest
            {
                SourcePath = source, OutputPath = desktop, VideoPid = VideoPid, AudioPids = [0x0101, AudioPid],
                Ranges = ranges, AudioOffset90k = delayMs * 90L, AudioDelayProgramId = Program
            });
            withTracks[delayMs] = await File.ReadAllBytesAsync(desktop);
        }
        AssertOnlyTargetAudioShifted(withTracks[0], withTracks[DelayMs], layout);
    }

    /// <summary>只有节目 2 音轨 PES 的 PTS/DTS 推后 120 ms；另一节目的音轨、视频、PCR 和附加头逐字节不变。</summary>
    private static void AssertOnlyTargetAudioShifted(byte[] baseline, byte[] delayed, TsPacketLayout layout)
    {
        Assert.Equal(baseline.Length, delayed.Length);
        var shifted = 0;
        var otherAudio = 0;
        for (var offset = 0; offset < baseline.Length; offset += layout.PacketSize)
        {
            var before = layout.GetPacketBody(baseline.AsSpan(), offset);
            var after = layout.GetPacketBody(delayed.AsSpan(), offset);
            var info = TsPacketParser.Parse(before);
            Assert.True(baseline.AsSpan(offset, layout.PrefixSize).SequenceEqual(delayed.AsSpan(offset, layout.PrefixSize)));
            if (info.Pid == AudioPid && info.PayloadStart)
            {
                var (pts, dts) = Timestamps(before, info);
                var (shiftedPts, shiftedDts) = Timestamps(after, info);
                Assert.Equal(DelayMs * 90L, Wrap(shiftedPts!.Value - pts!.Value));
                if (dts is not null)
                    Assert.Equal(DelayMs * 90L, Wrap(shiftedDts!.Value - dts.Value));
                shifted++;
                continue;
            }
            if (info.Pid == 0x0101 && info.PayloadStart)
                otherAudio++;
            Assert.True(before.SequenceEqual(after), $"packet at {offset} (PID 0x{info.Pid:X4}) changed");
        }
        Assert.True(shifted > 10);
        Assert.True(otherAudio > 10);
    }

    private async Task<string> SavePointsAsync(string source, IReadOnlyList<TsClipMergeRange> ranges, string name,
        int previewPid, int previewProgram)
    {
        var path = Path.Combine(_directory, name + "." + ClipPointService.Extension);
        await ClipPointService.SaveAsync(path, new ClipPointFile
        {
            Source = CutterProjectService.Snapshot(source),
            PreviewSelection = new PreviewStreamSelection(0, previewPid, previewProgram),
            Duration = 8, FirstFramePts = 0, TimeBaseNumerator = 1, TimeBaseDenominator = 90_000,
            CutMode = ClipCutMode.KeyFrame, ClipMode = ClipListMode.Keep,
            Clips = ranges.Select(range => new ProjectClip
            {
                StartTime = range.StartTimeSeconds, EndTime = range.EndTimeSeconds,
                StartPosition = range.StartPosition, EndPosition = range.EndPosition, IsSelected = true
            }).ToList()
        });
        return path;
    }

    /// <summary>按节目合并：桌面端服务与命令行输出逐字节一致，返回命令行输出路径。</summary>
    private async Task<string> MergeBothAsync(string source, TsClipMergeRange[] ranges, int delayMs, string name)
    {
        var extension = Path.GetExtension(source);
        var desktop = Path.Combine(_directory, name + "-desktop" + extension);
        var cli = Path.Combine(_directory, name + "-cli" + extension);
        var result = await new TsClipMergeService().MergeAsync(new TsClipMergeRequest
        {
            SourcePath = source, OutputPath = desktop, ProgramId = Program, VideoPid = VideoPid, Ranges = ranges,
            AudioOffset90k = delayMs * 90L, AudioDelayProgramId = delayMs == 0 ? null : Program
        });
        string[] args = ["merge", source, "-o", cli, "--program", Program.ToString(CultureInfo.InvariantCulture),
            .. ranges.SelectMany(range => new[] { "--segment", RangeArgument(range) })];
        if (delayMs != 0)
            args = [.. args, "--audio-delay-ms", delayMs.ToString(CultureInfo.InvariantCulture)];
        Assert.Equal(0, await RunCLIAsync(args));
        var bytes = await File.ReadAllBytesAsync(cli);
        Assert.Equal(await File.ReadAllBytesAsync(desktop), bytes);
        Assert.Equal(bytes.Length, result.OutputBytes);
        return cli;
    }

    /// <summary>188 字节为生成的双节目样例；192 字节在每包前加递增的到达时间戳和复制许可位。</summary>
    private async Task<string> SourceAsync(int stride)
    {
        var ts = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "two-programs.ts");
        return stride == TsPacket.Size ? ts : await WrapAsync(await File.ReadAllBytesAsync(ts), stride, "two-programs");
    }

    /// <summary>把 188 字节包写成 <paramref name="name"/>：192 字节时每包前加递增的到达时间戳和复制许可位。</summary>
    private async Task<string> WrapAsync(byte[] data, int stride, string name)
    {
        var path = Path.Combine(_directory, name + (stride == TsPacket.Size ? ".ts" : ".m2ts"));
        if (stride == TsPacket.Size)
        {
            await File.WriteAllBytesAsync(path, data);
            return path;
        }
        var m2ts = new byte[data.Length / TsPacket.Size * stride];
        for (var index = 0; index < data.Length / TsPacket.Size; index++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(m2ts.AsSpan(index * stride), CopyBits | (uint)(1000 + index * 300));
            data.AsSpan(index * TsPacket.Size, TsPacket.Size).CopyTo(m2ts.AsSpan(index * stride + 4));
        }
        await File.WriteAllBytesAsync(path, m2ts);
        return path;
    }

    private static void AssertVideoContinuity(byte[] output, TsPacketLayout layout)
    {
        var continuity = -1;
        foreach (var packet in Packets(output, layout))
        {
            var info = TsPacketParser.Parse(packet);
            if (info.Pid != VideoPid || !info.HasPayload)
                continue;
            if (continuity >= 0)
                Assert.Equal((continuity + 1) & 15, info.ContinuityCounter);
            continuity = info.ContinuityCounter;
        }
    }

    /// <summary>补写的节目表借用当前源包的到达头；全部附加头保留复制许可位，到达时间戳不倒退。</summary>
    private static void AssertArrivalHeaders(byte[] output, TsPacketLayout layout)
    {
        uint? previous = null;
        for (var offset = 0; offset < output.Length; offset += layout.PacketSize)
        {
            var header = BinaryPrimitives.ReadUInt32BigEndian(output.AsSpan(offset));
            Assert.Equal(CopyBits, header & CopyBits);
            var arrival = header & ~CopyBits;
            if (previous is { } last)
                Assert.True(arrival >= last, $"arrival time went back at {offset}");
            previous = arrival;
        }
    }

    private static IEnumerable<byte[]> Packets(byte[] data, TsPacketLayout layout)
    {
        for (var offset = 0; offset + layout.PacketSize <= data.Length; offset += layout.PacketSize)
            yield return layout.GetPacketBody(data.AsSpan(), offset).ToArray();
    }

    /// <summary>所选节目视频的随机访问点（适配字段 RAI 标记、带 PTS 的 PES 首包）。</summary>
    private static List<(long Position, long Pts)> Keyframes(byte[] data, TsPacketLayout layout)
    {
        var result = new List<(long, long)>();
        for (var offset = layout.PacketOffset; offset + layout.PacketSize <= data.Length; offset += layout.PacketSize)
        {
            var packet = layout.GetPacketBody(data.AsSpan(), (int)offset);
            var info = TsPacketParser.Parse(packet);
            if (info.Pid == VideoPid && info.PayloadStart && (packet[3] & 0x20) != 0 && packet[4] > 0 &&
                (packet[5] & 0x40) != 0 && Timestamps(packet, info).Pts is { } pts)
                result.Add((offset, pts));
        }
        Assert.True(result.Count >= 8);
        return result;
    }

    private static TsClipMergeRange Range(List<(long Position, long Pts)> keyframes, int start, int end) =>
        new(keyframes[start].Position, keyframes[end].Position,
            (keyframes[start].Pts - keyframes[0].Pts) / 90_000.0, (keyframes[end].Pts - keyframes[0].Pts) / 90_000.0);

    private static (long? Pts, long? Dts) Timestamps(ReadOnlySpan<byte> packet, TsPacketInfo info)
    {
        var payload = packet[info.PayloadOffset..];
        if (payload.Length < 14 || payload[0] != 0 || payload[1] != 0 || payload[2] != 1)
            return (null, null);
        var flags = payload[7] >> 6;
        long? pts = (flags & 2) != 0 ? Read(payload[9..]) : null;
        long? dts = flags == 3 ? Read(payload[14..]) : null;
        return (pts, dts);

        static long Read(ReadOnlySpan<byte> value) =>
            ((long)(value[0] & 0x0E) << 29) | ((long)value[1] << 22) | ((long)(value[2] & 0xFE) << 14) |
            ((long)value[3] << 7) | ((long)value[4] >> 1);
    }

    private static long Wrap(long value) => ((value % (1L << 33)) + (1L << 33)) % (1L << 33);

    private static string RangeArgument(TsClipMergeRange range) => string.Create(CultureInfo.InvariantCulture,
        $"{range.StartPosition}:{range.EndPosition}:{range.StartTimeSeconds:R}:{range.EndTimeSeconds:R}");

    private static Task<int> RunCLIAsync(string[] args) =>
        TSCutter.CLI.CommandLine.RunAsync([.. args, "--format", "json", "--lang", "en-US"], CancellationToken.None);
}
