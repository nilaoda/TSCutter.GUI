using System.Buffers.Binary;
using System.Globalization;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Models.TransportStream.Processing;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Services.TransportStream.Analysis;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.ViewModels.Editing;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>桌面端合并服务与命令行 merge 调用同一份共用实现：相同输入、区间和选项下输出逐字节一致。</summary>
public sealed class TsClipMergeCLIParityTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"merge-parity-{Guid.NewGuid():N}");

    public TsClipMergeCLIParityTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void DesktopAndCLIPlanTheSameFrameAccurateSegment()
    {
        var settings = new FrameAccurateExportSettings { Container = "m2ts", VideoIndex = 0, StreamIndices = [0, 1], AudioDelayMs = 120 };
        int[] excluded = [0x1011];
        var task = new BatchTask("input.m2ts", "output.m2ts", 192, 768, FrameAccurate: settings,
            StartPts: 90_000, EndPts: 180_000, StartSignature: "start", EndSignature: "end", ExcludedPids: excluded);
        var desktop = OutputWindowViewModel.PlanSingleExport(task, new ClipExportOptions(excluded), normalizeTimestamps: true);
        var cli = TSCutter.CLI.Commands.FrameAccurateTask("output",
            new FrameAccurateExportRequest(task.DestinationPath,
                [new(task.SourcePath, task.StartPts, task.EndPts, settings, StartSignature: task.StartSignature,
                    EndSignature: task.EndSignature)], NormalizeTimestamps: true), null, excluded).Plan!;

        Assert.Equal(desktop with { FrameAccurate = null }, cli with { FrameAccurate = null });
        var desktopRequest = desktop.FrameAccurate!;
        var cliRequest = cli.FrameAccurate!;
        Assert.Equal(desktopRequest.OutputPath, cliRequest.OutputPath);
        Assert.Equal(desktopRequest.NormalizeTimestamps, cliRequest.NormalizeTimestamps);
        Assert.Equal(desktopRequest.Segments.ToArray(), cliRequest.Segments.ToArray());
        Assert.Equal(desktopRequest.ExcludedSourcePids, cliRequest.ExcludedSourcePids);
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts")]
    [InlineData("h264.m2ts")]
    public async Task DesktopServiceAndCLIProduceTheSameContinuousMerge(string name)
    {
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name);
        var sample = await Sample.ReadAsync(source);
        // 两段之间原时间线上有 3 个 GOP 的间隔，合并后要被消除。
        var ranges = sample.Ranges((1, 3), (6, 8));
        Assert.True(sample.Keyframes[6].Pts - sample.Keyframes[3].Pts >= 2 * 90_000);

        var desktop = Path.Combine(_directory, "desktop" + Path.GetExtension(name));
        var cli = Path.Combine(_directory, "cli" + Path.GetExtension(name));
        var result = await new TsClipMergeService().MergeAsync(new TsClipMergeRequest
        {
            SourcePath = source, OutputPath = desktop, VideoPid = sample.VideoPid, Ranges = ranges
        });
        Assert.Equal(0, await RunCLIAsync(["merge", source, "-o", cli,
            .. ranges.SelectMany(range => new[] { "--segment", RangeArgument(range) })]));

        var bytes = await File.ReadAllBytesAsync(cli);
        Assert.Equal(await File.ReadAllBytesAsync(desktop), bytes);
        Assert.Equal(result.OutputBytes, bytes.Length);
        await AssertContinuousAsync(cli, sample, ranges);
    }

    [NativeMediaFact("frameaccurate")]
    public async Task ClipPointFileFromTheSameSourceMergesLikeTheDesktopApp()
    {
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.ts");
        var sample = await Sample.ReadAsync(source);
        var ranges = sample.Ranges((2, 4), (7, 9));
        var points = Path.Combine(_directory, "clips." + ClipPointService.Extension);
        await ClipPointService.SaveAsync(points, CreatePoints(source, sample, ranges, ClipCutMode.KeyFrame));
        Assert.Equal(ranges.Length, (await ClipPointService.LoadAsync(points)).Clips.Count);

        var desktop = Path.Combine(_directory, "desktop.ts");
        var cli = Path.Combine(_directory, "cli.ts");
        await new TsClipMergeService().MergeAsync(new TsClipMergeRequest
        {
            SourcePath = source, OutputPath = desktop, VideoPid = sample.VideoPid, Ranges = ranges
        });
        Assert.Equal(0, await RunCLIAsync(["cut", source, "-o", cli, "--points", points]));
        Assert.Equal(await File.ReadAllBytesAsync(desktop), await File.ReadAllBytesAsync(cli));

        // 帧精确剪辑点和其他素材的剪辑点都不能直接复用，也不留下输出。
        var frameAccurate = Path.Combine(_directory, "accurate." + ClipPointService.Extension);
        await ClipPointService.SaveAsync(frameAccurate, CreatePoints(source, sample, ranges, ClipCutMode.FrameAccurate));
        var rejected = Path.Combine(_directory, "rejected.ts");
        Assert.Equal(1, await RunCLIAsync(["cut", source, "-o", rejected, "--points", frameAccurate]));
        var other = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "mpeg2.ts");
        Assert.Equal(3, await RunCLIAsync(["cut", other, "-o", rejected, "--points", points]));
        Assert.False(File.Exists(rejected));
    }

    [NativeMediaFact("frameaccurate")]
    public async Task InvalidRangesAndExistingTargetsLeaveNoNewOutput()
    {
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.m2ts");
        var sample = await Sample.ReadAsync(source);
        var ranges = sample.Ranges((1, 3), (6, 8));
        var output = Path.Combine(_directory, "out.m2ts");

        // M2TS 起点偏离 192 字节包边界。
        var unaligned = ranges[1] with { StartPosition = ranges[1].StartPosition + 4 };
        Assert.Equal(3, await RunCLIAsync(["merge", source, "-o", output,
            "--segment", RangeArgument(ranges[0]), "--segment", RangeArgument(unaligned)]));
        Assert.False(File.Exists(output));

        await File.WriteAllTextAsync(output, "keep");
        Assert.Equal(2, await RunCLIAsync(["merge", source, "-o", output,
            "--segment", RangeArgument(ranges[0]), "--segment", RangeArgument(ranges[1])]));
        Assert.Equal("keep", await File.ReadAllTextAsync(output));
    }

    private static async Task AssertContinuousAsync(string path, Sample sample, IReadOnlyList<TsClipMergeRange> ranges)
    {
        var check = await new TsStreamAnalyzer().AnalyzeAsync(path);
        Assert.Equal(0, check.TotalErrorCount);
        Assert.DoesNotContain(check.Events, item => item.Type is TsCheckEventType.ContinuityGap or
            TsCheckEventType.PcrBackward or TsCheckEventType.PcrJump or TsCheckEventType.PtsBackward or
            TsCheckEventType.PtsJump or TsCheckEventType.DtsBackward);

        var data = await File.ReadAllBytesAsync(path);
        var layout = sample.Layout;
        var stride = layout.PacketSize;
        Assert.Equal(0, data.Length % stride);
        // 本样例接缝处没有补写包，输出与两段源数据逐包对应。
        Assert.Equal(ranges.Sum(range => range.EndPosition - range.StartPosition), data.Length);
        const uint arrivalMask = (1u << 30) - 1;
        var continuity = -1;
        long? seamPts = null;
        var seam = ranges[0].EndPosition - ranges[0].StartPosition;
        uint arrivalOffset = 0;
        for (var offset = 0; offset < data.Length; offset += stride)
        {
            var packet = layout.GetPacketBody(data.AsSpan(), offset);
            Assert.Equal(TsPacket.SyncByte, packet[0]);
            if (layout.IsM2ts)
            {
                // 4 字节附加头：复制许可位原样保留；每段内到达时间戳与源相差同一常数，后一段首包紧接上一包加 1。
                var sourceOffset = offset < seam ? ranges[0].StartPosition + offset : ranges[1].StartPosition + offset - seam;
                var original = BinaryPrimitives.ReadUInt32BigEndian(sample.Data.AsSpan((int)sourceOffset));
                var header = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset));
                Assert.Equal(original & ~arrivalMask, header & ~arrivalMask);
                if (offset == seam)
                {
                    var previous = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset - stride)) & arrivalMask;
                    Assert.Equal((previous + 1) & arrivalMask, header & arrivalMask);
                    arrivalOffset = (header - original) & arrivalMask;
                }
                Assert.Equal((original + arrivalOffset) & arrivalMask, header & arrivalMask);
            }
            var info = TsPacketParser.Parse(packet);
            if (info.Pid != sample.VideoPid || !info.HasPayload)
                continue;
            if (continuity >= 0)
                Assert.Equal((continuity + 1) & 15, info.ContinuityCounter);
            continuity = info.ContinuityCounter;
            if (offset == seam)
                seamPts = Sample.ReadPts(packet, info);
        }
        // 第二段首个关键帧接在第一段末帧之后，而不是留在原来 3 个 GOP 之后的位置。
        var endPts = sample.Keyframes.Single(item => item.Position == ranges[0].EndPosition).Pts;
        Assert.NotNull(seamPts);
        Assert.InRange(seamPts!.Value - endPts, 0, 90_000 / 2);
    }

    private static ClipPointFile CreatePoints(string source, Sample sample, IReadOnlyList<TsClipMergeRange> ranges,
        ClipCutMode mode) => new()
    {
        Source = CutterProjectService.Snapshot(source),
        PreviewSelection = new PreviewStreamSelection(0, sample.VideoPid, null),
        Duration = 60, FirstFramePts = sample.Keyframes[0].Pts, TimeBaseNumerator = 1, TimeBaseDenominator = 90_000,
        CutMode = mode, ClipMode = ClipListMode.Keep,
        Clips = ranges.Select(range => new ProjectClip
        {
            StartTime = range.StartTimeSeconds, EndTime = range.EndTimeSeconds,
            StartPosition = range.StartPosition, EndPosition = range.EndPosition, IsSelected = true
        }).ToList()
    };

    private static string RangeArgument(TsClipMergeRange range) => string.Create(CultureInfo.InvariantCulture,
        $"{range.StartPosition}:{range.EndPosition}:{range.StartTimeSeconds:R}:{range.EndTimeSeconds:R}");

    private static Task<int> RunCLIAsync(string[] args) =>
        TSCutter.CLI.CommandLine.RunAsync([.. args, "--format", "json", "--lang", "en-US"], CancellationToken.None);

    /// <summary>样例的包布局、视频 PID 和关键帧（IDR 所在 PES 的首包位置与 PTS）。</summary>
    private sealed record Sample(byte[] Data, TsPacketLayout Layout, int VideoPid, IReadOnlyList<(long Position, long Pts)> Keyframes)
    {
        public static async Task<Sample> ReadAsync(string path)
        {
            var data = await File.ReadAllBytesAsync(path);
            using var stream = new MemoryStream(data, writable: false);
            var layout = TsPacketLayout.Detect(stream);
            var videoPid = await TsClipMerger.FindVideoPidAsync(stream, 0, null);
            Assert.True(videoPid > 0);
            var keyframes = new List<(long, long)>();
            for (var offset = layout.PacketOffset; offset + layout.PacketSize <= data.Length; offset += layout.PacketSize)
            {
                var packet = layout.GetPacketBody(data.AsSpan(), (int)offset);
                var info = TsPacketParser.Parse(packet);
                if (info.Pid != videoPid || !info.PayloadStart || !info.HasPayload)
                    continue;
                var payload = packet[info.PayloadOffset..];
                if (payload.Length < 14 || payload[0] != 0 || payload[1] != 0 || payload[2] != 1)
                    continue;
                var elementary = payload[(9 + payload[8])..];
                for (var index = 0; index + 3 < elementary.Length; index++)
                {
                    if (elementary[index] == 0 && elementary[index + 1] == 0 && elementary[index + 2] == 1)
                    {
                        if ((elementary[index + 3] & 0x1F) == 5)
                        {
                            keyframes.Add((offset, ReadPts(packet, info)));
                            break;
                        }
                    }
                }
            }
            Assert.True(keyframes.Count >= 10);
            return new Sample(data, layout, videoPid, keyframes);
        }

        /// <summary>按关键帧序号取区间 [起点关键帧, 终点关键帧)，时间相对首个关键帧。</summary>
        public TsClipMergeRange[] Ranges(params (int Start, int End)[] indexes) => indexes.Select(pair =>
            new TsClipMergeRange(Keyframes[pair.Start].Position, Keyframes[pair.End].Position,
                (Keyframes[pair.Start].Pts - Keyframes[0].Pts) / 90_000.0,
                (Keyframes[pair.End].Pts - Keyframes[0].Pts) / 90_000.0)).ToArray();

        public static long ReadPts(ReadOnlySpan<byte> packet, TsPacketInfo info)
        {
            var value = packet[(info.PayloadOffset + 9)..];
            return ((long)(value[0] & 0x0E) << 29) | ((long)value[1] << 22) | ((long)(value[2] & 0xFE) << 14) |
                   ((long)value[3] << 7) | ((long)value[4] >> 1);
        }
    }
}
