using Avalonia.Headless;
using Splat;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Tests.UI;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.TransportStream.Processing;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Services.TransportStream.Analysis;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Utils.TransportStream.Packets;
using TSCutter.GUI.ViewModels.Editing;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

[Collection("Avalonia UI")]
public sealed class FrameAccurateProgramTableTests
{
    [NativeMediaTheory("frameaccurate")]
    [InlineData(188)]
    [InlineData(192)]
    public async Task ConfirmedTablesAreWrittenBeforeMediaWithoutChangingMediaPackets(int stride)
    {
        using var files = SparseSource(stride, repeatTables: true);
        var output = Path.ChangeExtension(files.Output, stride == 192 ? "m2ts" : "ts");
        var original = Path.Combine(files.DirectoryPath, "original" + Path.GetExtension(output));
        var frames = FrameAccurateExportTests.DecodeFrames(files.Source);
        var settings = FrameAccurateExportTests.Settings(files.Source);
        settings.Container = stride == 192 ? "m2ts" : "ts";
        var request = new FrameAccurateExportRequest(output, [new(files.Source, frames[17], frames[^23], settings)]);
        var service = new FrameAccurateExportService();
        var preparation = await service.PrepareAsync(request, default);
        Assert.False(preparation.NeedsTimestampNormalization);
        Assert.True(preparation.MissingProgramTables);
        var recovery = await TsExportProgramTableProbe.InspectNearCutAsync(files.Source,
            preparation.MissingProgramTablePosition!.Value, preparation.ProgramId, default);
        Assert.True(recovery.CanSupplement);
        await service.ExportAsync(request with { OutputPath = original });
        var session = new ExportTsCheckSession(output);
        var modifiers = await service.ExportAsync(request, checkSession: session, preparedTables: recovery);
        session.Complete();
        Assert.True(modifiers.HasFlag(ExportModifiers.TablesSupplemented));
        using var stream = File.OpenRead(output);
        var layout = new TsPacketLayout(stride, stride == 192 ? 4 : 0);
        Assert.True(TsExportProgramTableProbe.HasTables(stream, [(0, 2L * stride)], layout, default));
        var tables = await TsExportProgramTableProbe.ReadTablesNearCutAsync(output, 0, default);
        Assert.Equal(recovery.Tables.Select(table => table.Data), tables.Select(table => table.Data));
        var bytes = File.ReadAllBytes(output);
        var unmodified = File.ReadAllBytes(original);
        Assert.Equal(unmodified.Length + 2 * stride, bytes.Length);
        var last = new Dictionary<int, int>();
        for (var offset = 0; offset < bytes.Length; offset += stride)
        {
            var packet = layout.GetPacketBody(bytes.AsSpan(), offset);
            var pid = (packet[1] & 31) << 8 | packet[2];
            if (recovery.Tables.Any(table => table.Pid == pid))
            {
                if (last.TryGetValue(pid, out var previous))
                    Assert.Equal((previous + 1) & 15, packet[3] & 15);
                last[pid] = packet[3] & 15;
                if (offset >= 2 * stride)
                    packet[3] = (byte)((packet[3] & 0xf0) | (unmodified[offset - 2 * stride + layout.PrefixSize + 3] & 15));
            }
        }
        Assert.Equal(unmodified, bytes.AsSpan(2 * stride).ToArray());
        Assert.Equal(bytes.Length / stride, session.Result!.PacketCount);
        var analysis = await new TsStreamAnalyzer().AnalyzeAsync(output);
        Assert.Equal(0, analysis.TotalErrorCount + analysis.TotalWarningCount);
    }

    /// <summary>
    /// 切点与它之前的关键帧之间，或这个关键帧前面紧挨着有节目表：写出时会读到并写在开头，不算缺少。切点可以就是关键帧。
    /// </summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData(188, 77, false)]
    [InlineData(192, 77, false)]
    [InlineData(188, 77, true)]
    [InlineData(192, 77, true)]
    [InlineData(188, 60, true)]
    [InlineData(192, 60, true)]
    public async Task TablesReadBeforeTheCutAreNotMissing(int stride, int cut, bool rightBeforeKeyframe)
    {
        using var sparse = SparseSource(stride);
        var source = File.ReadAllBytes(sparse.Source);
        var layout = new TsPacketLayout(stride, stride == 192 ? 4 : 0);
        var videoPid = stride == 192 ? 0x1011 : 0x100;
        var tables = new MemoryStream();
        var insert = 0;
        for (int offset = 0, pictures = -1, keyframes = 0; offset < source.Length && insert == 0; offset += stride)
        {
            var packet = layout.GetPacketBody(source.AsSpan(), offset);
            var pid = (packet[1] & 31) << 8 | packet[2];
            if (pid == 0 || pid == (stride == 192 ? 0x100 : 0x1000))
                tables.Write(source.AsSpan(offset, stride));
            if (pid != videoPid || (packet[1] & 0x40) == 0)
                continue;
            // 第三个关键帧（第 60 帧）本身，或它之后的第 8 个画面。
            if ((packet[3] & 0x20) != 0 && packet[4] > 0 && (packet[5] & 0x40) != 0 && ++keyframes == 3)
                pictures = 0;
            else if (pictures >= 0)
                pictures++;
            if (pictures == (rightBeforeKeyframe ? 0 : 8))
                insert = offset;
        }
        Assert.Equal(2 * stride, tables.Length);
        using var files = new TableProbeData.Files([.. source[..insert], .. tables.ToArray(), .. source[insert..]]);
        var output = Path.ChangeExtension(files.Output, stride == 192 ? "m2ts" : "ts");
        var frames = FrameAccurateExportTests.DecodeFrames(files.Source);
        var settings = FrameAccurateExportTests.Settings(files.Source);
        settings.Container = stride == 192 ? "m2ts" : "ts";
        var request = new FrameAccurateExportRequest(output, [new(files.Source, frames[cut], frames[^23], settings)]);
        var service = new FrameAccurateExportService();
        Assert.False((await service.PrepareAsync(request, default)).MissingProgramTables);
        await service.ExportAsync(request);
        Assert.True(HasTablesAtStart(output, stride));
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData("single", (int)ProgramTablesChoice.Cancel)]
    [InlineData("single", (int)ProgramTablesChoice.Keep)]
    [InlineData("single", (int)ProgramTablesChoice.CurrentProgram)]
    [InlineData("save-path", (int)ProgramTablesChoice.Supplement)]
    [InlineData("batch", (int)ProgramTablesChoice.Supplement)]
    [InlineData("merge", (int)ProgramTablesChoice.Supplement)]
    public async Task SmartCutsUseTheProgramTableChoice(string mode, int choiceValue)
    {
        var choice = (ProgramTablesChoice)choiceValue;
        using var files = SparseSource(188);
        var frames = FrameAccurateExportTests.DecodeFrames(files.Source);
        var settings = FrameAccurateExportTests.Settings(files.Source);
        await RunAsync(async registry =>
        {
            var vm = new OutputWindowViewModel
            {
                SourceFilePath = files.Source, OutputPath = files.Output, EndPosition = -1,
                StartPts = frames[17], EndPts = frames[150], FrameAccurate = settings
            };
            if (mode == "batch")
            {
                settings.StreamIndices = [settings.VideoIndex];
                vm.SetBatchTasks([new(files.Source, files.Output, 0, -1, FrameAccurate: settings,
                    StartPts: frames[17], EndPts: frames[150], ExcludedPids: [0x0101])]);
            }
            if (mode == "merge")
                vm.SetFrameAccurateTask(new(files.Output,
                    [new(files.Source, frames[17], frames[90], settings),
                     new(files.Source, frames[140], frames[230], settings, EndExclusive: true)]), "");
            var prompts = 0;
            vm.ConfirmProgramTableWarningAsync = (_, _) =>
            {
                prompts++;
                Assert.False(File.Exists(files.Output));
                return Task.FromResult(choice);
            };
            if (mode == "save-path")
            {
                vm.OutputPath = "";
                var missing = await vm.FindMissingProgramTablesAsync(null, default);
                Assert.Single(missing);
                vm.SetProgramTableChoice(missing, choice);
                vm.OutputPath = files.Output;
            }
            await vm.OutputCommand.ExecuteAsync(null);
            Assert.Equal(mode == "save-path" ? 0 : 1, prompts);
            Assert.Null(vm.Exception);
            Assert.Equal(choice != ProgramTablesChoice.Cancel, vm.DialogResult);
            Assert.Equal(choice != ProgramTablesChoice.Cancel, File.Exists(files.Output));
            if (File.Exists(files.Output))
            {
                Assert.Equal(choice != ProgramTablesChoice.Keep,
                    await TsExportProgramTableProbe.HasTablesAsync(files.Output, 0, -1, default));
                var expected = choice switch
                {
                    ProgramTablesChoice.CurrentProgram => ExportModifiers.ProgramOnly,
                    ProgramTablesChoice.Supplement => ExportModifiers.TablesSupplemented,
                    _ => ExportModifiers.None
                };
                if (mode == "batch")
                    expected |= ExportModifiers.TracksSelected;
                ExportRecordRegistryTests.AssertRegistered(registry, Assert.Single(vm.Outcomes), expected);
            }
        });
    }

    /// <summary>
    /// 节目表在起点之后较远才出现：会改写数据的导出不询问，直接在开头补上；其余包不变。明确要求原样导出时不补。
    /// </summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData(188, "frame")]
    [InlineData(192, "frame")]
    [InlineData(188, "merge")]
    [InlineData(192, "merge")]
    [InlineData(188, "delay")]
    [InlineData(188, "tracks")]
    public async Task LateTablesAreAddedToOutputsThatAreRewritten(int stride, string kind)
    {
        using var files = SparseSource(stride, repeatTables: true, gapBytes: 2 * 1024 * 1024);
        var job = LateTableJob(files, stride, kind);
        Assert.Empty(await new ClipExportPreflight().FindMissingProgramTablesAsync([job], false, null, null, default));
        var modifiers = await job.ExecuteAsync(new ClipExportProgress(), default);
        Assert.True(modifiers.HasFlag(ExportModifiers.TablesSupplemented));
        Assert.True(HasTablesAtStart(job.OutputPath, stride));
        var kept = job.WithOutputPath(Path.Combine(files.DirectoryPath, "kept" + Path.GetExtension(job.OutputPath)))
            .WithProgramTables(ProgramTablesChoice.Keep, null);
        modifiers = await kept.ExecuteAsync(new ClipExportProgress(), default);
        Assert.False(modifiers.HasFlag(ExportModifiers.TablesSupplemented));
        Assert.False(HasTablesAtStart(kept.OutputPath, stride));
        Assert.Equal(PacketsWithoutTables(kept.OutputPath, stride), PacketsWithoutTables(job.OutputPath, stride));
        var analysis = await new TsStreamAnalyzer().AnalyzeAsync(job.OutputPath);
        Assert.Equal(0, analysis.TotalErrorCount + analysis.TotalWarningCount);
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData(188, "frame")]
    [InlineData(192, "frame")]
    [InlineData(188, "merge")]
    [InlineData(188, "delay")]
    [InlineData(188, "tracks")]
    public async Task TablesNearTheStartLeaveTheOutputUnchanged(int stride, string kind)
    {
        using var files = SparseSource(stride, repeatTables: true, gapBytes: 256 * 1024);
        var job = LateTableJob(files, stride, kind);
        var modifiers = await job.ExecuteAsync(new ClipExportProgress(), default);
        Assert.False(modifiers.HasFlag(ExportModifiers.TablesSupplemented));
        var kept = job.WithOutputPath(Path.Combine(files.DirectoryPath, "kept" + Path.GetExtension(job.OutputPath)))
            .WithProgramTables(ProgramTablesChoice.Keep, null);
        await kept.ExecuteAsync(new ClipExportProgress(), default);
        Assert.Equal(File.ReadAllBytes(kept.OutputPath), File.ReadAllBytes(job.OutputPath));
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData(188)]
    [InlineData(192)]
    public async Task PlainKeyframeCopyStaysByteIdenticalWhenTablesComeLate(int stride)
    {
        using var files = SparseSource(stride, repeatTables: true, gapBytes: 2 * 1024 * 1024);
        var job = LateTableJob(files, stride, "copy");
        Assert.Equal(ClipExportRoute.Copy, job.Plan.Route);
        Assert.Equal(ExportModifiers.None, await job.ExecuteAsync(new ClipExportProgress(), default));
        Assert.Equal(File.ReadAllBytes(files.Source)[(100 * stride)..], File.ReadAllBytes(job.OutputPath));
    }

    /// <summary>删轨道的单段导出同样从切点前面紧挨着的节目表开始，不另外补充。</summary>
    [NativeMediaFact("frameaccurate")]
    public async Task RewrittenSingleExportStartsAtTheTablesRightBeforeTheCut()
    {
        using var sparse = SparseSource(188, repeatTables: true, gapBytes: 2 * 1024 * 1024);
        var source = File.ReadAllBytes(sparse.Source);
        var tables = Enumerable.Range(0, source.Length / 188).Select(index => source.AsSpan(index * 188, 188).ToArray())
            .Where(packet => ((packet[1] & 31) << 8 | packet[2]) is 0 or 0x1000).Take(2).SelectMany(packet => packet).ToArray();
        using var files = new TableProbeData.Files([.. source[..(98 * 188)], .. tables, .. source[(98 * 188)..]]);
        var job = LateTableJob(files, 188, "tracks");
        Assert.Equal(ExportModifiers.TracksSelected, await job.ExecuteAsync(new ClipExportProgress(), default));
        Assert.True(HasTablesAtStart(job.OutputPath, 188));
        var analysis = await new TsStreamAnalyzer().AnalyzeAsync(job.OutputPath);
        Assert.Equal(0, analysis.TotalErrorCount + analysis.TotalWarningCount);
    }

    /// <summary>桌面端：来得较晚的节目表不询问；设置为自动补充时直接补上并记录，关闭时原样写出。</summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("frame", true)]
    [InlineData("frame", false)]
    [InlineData("merge", true)]
    [InlineData("merge", false)]
    public async Task DesktopSettingControlsLateTables(string kind, bool automatic)
    {
        using var files = SparseSource(188, repeatTables: true, gapBytes: 2 * 1024 * 1024);
        var job = LateTableJob(files, 188, kind);
        await RunAsync(async registry =>
        {
            var vm = new OutputWindowViewModel
            {
                ConfirmProgramTableWarningAsync = (_, _) => throw new InvalidOperationException("Unexpected warning")
            };
            if (job.Plan.FrameAccurate is { } frameAccurate)
                vm.SetFrameAccurateTask(frameAccurate, "");
            else
                vm.SetMergeTask(job.Plan.Transport!);
            await vm.OutputCommand.ExecuteAsync(null);
            Assert.Null(vm.Exception);
            Assert.Equal(automatic, HasTablesAtStart(files.Output, 188));
            ExportRecordRegistryTests.AssertRegistered(registry, Assert.Single(vm.Outcomes),
                automatic ? ExportModifiers.TablesSupplemented : ExportModifiers.None);
        }, automatic);
    }

    /// <summary>桌面端：单段删去轨道时在写出时才补上节目表，改用合并写出，进度仍随写出更新。</summary>
    [Fact]
    public async Task DesktopProgressFollowsTablesAddedWhileWriting()
    {
        byte[] tables = [.. TableProbeData.Section(0, TableProbeData.Pat()), .. TableProbeData.Section(0x1000, TableProbeData.Pmt())];
        byte[] padding = [.. Enumerable.Range(0, 2 * 1024 * 1024 / 188).SelectMany(_ => TableProbeData.Padding())];
        using var files = new TableProbeData.Files([.. tables, .. padding, .. tables]);
        await RunAsync(async registry =>
        {
            var vm = new OutputWindowViewModel
            {
                SourceFilePath = files.Source, OutputPath = files.Output, StartPosition = 4 * 188,
                EndPosition = new FileInfo(files.Source).Length, ExcludedPids = [0x101],
                ConfirmProgramTableWarningAsync = (_, _) => throw new InvalidOperationException("Unexpected warning")
            };
            var speeds = new List<double>();
            vm.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(vm.Speed))
                    speeds.Add(vm.Speed);
            };
            await vm.OutputCommand.ExecuteAsync(null);
            Assert.Null(vm.Exception);
            Assert.True(Assert.Single(vm.Outcomes).Modifiers.HasFlag(ExportModifiers.TablesSupplemented));
            Assert.Contains(speeds, speed => speed > 0);
        }, automatic: true);
    }

    private static ClipExportJob LateTableJob(TableProbeData.Files files, int stride, string kind)
    {
        var output = Path.ChangeExtension(files.Output, stride == 192 ? "m2ts" : "ts");
        if (kind == "frame")
        {
            var frames = FrameAccurateExportTests.DecodeFrames(files.Source);
            var settings = FrameAccurateExportTests.Settings(files.Source);
            settings.Container = stride == 192 ? "m2ts" : "ts";
            return ClipExportJob.Create(new FrameAccurateExportRequest(output,
                [new(files.Source, frames[17], frames[^23], settings)]), new ClipExportOptions([]));
        }
        var length = new FileInfo(files.Source).Length;
        var request = new TsClipMergeRequest
        {
            SourcePath = files.Source, OutputPath = output, AudioOffset90k = kind == "delay" ? 9000 : 0,
            VideoPid = stride == 192 ? 0x1011 : 0x100, AudioPids = [stride == 192 ? 0x1100 : 0x101],
            Ranges = kind == "merge"
                ? [new(100 * stride, 1000 * stride, 0, 1), new(1200 * stride, length, 1, 2)]
                : [new(100 * stride, length, 0, 1)]
        };
        return ClipExportJob.Create(request, new ClipExportOptions(kind == "tracks" ? [0x101] : [])
        {
            CombineSegments = kind == "merge"
        });
    }

    private static bool HasTablesAtStart(string path, int stride)
    {
        using var stream = File.OpenRead(path);
        return TsExportProgramTableProbe.HasTables(stream, [(0, 4L * stride)],
            new TsPacketLayout(stride, stride == 192 ? 4 : 0), default);
    }

    private static byte[] PacketsWithoutTables(string path, int stride)
    {
        var data = File.ReadAllBytes(path);
        var layout = new TsPacketLayout(stride, stride == 192 ? 4 : 0);
        using var kept = new MemoryStream();
        for (var offset = 0; offset < data.Length; offset += stride)
        {
            var packet = layout.GetPacketBody(data.AsSpan(), offset);
            var pid = (packet[1] & 31) << 8 | packet[2];
            if (pid != 0 && pid != (stride == 192 ? 0x100 : 0x1000))
                kept.Write(data.AsSpan(offset, stride));
        }
        return kept.ToArray();
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts", "ts")]
    [InlineData("h264.m2ts", "ts")]
    [InlineData("h264.mp4", "mp4")]
    [InlineData("two-programs.ts", "ts")]
    public async Task CompleteTablesAndMuxedOutputsDoNotRequireSupplementing(string name, string container)
    {
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name);
        var frames = FrameAccurateExportTests.DecodeFrames(source);
        var settings = FrameAccurateExportTests.Settings(source);
        settings.Container = container;
        var preparation = await new FrameAccurateExportService().PrepareAsync(new("output." + container,
            [new(source, frames[17], frames[^23], settings)]), default);
        Assert.False(preparation.NeedsTimestampNormalization);
        Assert.False(preparation.MissingProgramTables);
        Assert.Null(preparation.MissingProgramTablePosition);
    }

    [NativeMediaFact("frameaccurate")]
    public async Task FramesWithoutTheirOwnPositionUseTheContainingPesForTableChecks()
    {
        using var files = SparseSource(188, fixtureName: "mpeg2.ts");
        var bytes = File.ReadAllBytes(files.Source);
        var count = 0;
        for (var offset = 0; offset < bytes.Length; offset += 188)
        {
            var packet = bytes.AsSpan(offset, 188);
            if (((packet[1] & 31) << 8 | packet[2]) != 0x100 || (packet[1] & 0x40) == 0)
                continue;
            if (++count % 2 != 0)
                continue;
            // 把相邻两帧放进同一 PES：后一个 PES 头改为适配字段填充，视频数据保持不变。
            var adaptation = (packet[3] & 0x20) != 0;
            var payload = adaptation ? 5 + packet[4] : 4;
            var header = 9 + packet[payload + 8];
            packet[1] &= 0xbf;
            packet[3] |= 0x20;
            packet.Slice(payload, header).Fill(0xff);
            packet[4] = (byte)(payload + header - 5);
            if (!adaptation)
                packet[5] = 0;
        }
        File.WriteAllBytes(files.Source, bytes);
        using var input = FormatContext.OpenInputUrl(files.Source);
        input.LoadStreamInfo();
        var cut = input.ReadPackets().Where(packet => packet.StreamIndex == input.GetVideoStream().Index &&
            packet.Position < 0 && packet.Pts > 0).Select(packet => packet.Pts).Skip(5).First();
        var request = new FrameAccurateExportRequest(files.Output,
            [new(files.Source, cut, null, FrameAccurateExportTests.Settings(files.Source))]);
        var preparation = await new FrameAccurateExportService().PrepareAsync(request, default);
        Assert.True(preparation.MissingProgramTables);
        Assert.True(preparation.MissingProgramTablePosition >= 0);
        Assert.False(File.Exists(files.Output));
    }

    [NativeMediaFact("frameaccurate")]
    public async Task ChangedSourceDoesNotReplaceAnExistingOutput()
    {
        using var files = SparseSource(188);
        var frames = FrameAccurateExportTests.DecodeFrames(files.Source);
        var request = new FrameAccurateExportRequest(files.Output,
            [new(files.Source, frames[17], frames[150], FrameAccurateExportTests.Settings(files.Source))]);
        var service = new FrameAccurateExportService();
        var preparation = await service.PrepareAsync(request, default);
        var recovery = await TsExportProgramTableProbe.InspectNearCutAsync(files.Source,
            preparation.MissingProgramTablePosition!.Value, preparation.ProgramId, default);
        File.SetLastWriteTimeUtc(files.Source, File.GetLastWriteTimeUtc(files.Source).AddSeconds(-10));
        byte[] previous = [1, 2, 3];
        File.WriteAllBytes(files.Output, previous);
        var error = await Assert.ThrowsAsync<TsClipMergeException>(() =>
            service.ExportAsync(request, preparedTables: recovery));
        Assert.Equal(TsClipMergeErrorCode.SourceChanged, error.Code);
        Assert.Equal(previous, File.ReadAllBytes(files.Output));
    }

    [NativeMediaFact("frameaccurate")]
    public async Task FrameAccurateM2tsKeepsTheMuxerOffExcludedSourcePids()
    {
        const int excluded = 0x1011;
        var fixture = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.ts");
        var frames = FrameAccurateExportTests.DecodeFrames(fixture);
        var ts = File.ReadAllBytes(fixture);
        var m2ts = new byte[ts.Length / 188 * 192];
        Span<byte> pts = stackalloc byte[5];
        // 只推后视频解码时间戳，使帧精确导出通过 M2TS 复用器修正 DTS。
        for (int source = 0, target = 4; source < ts.Length; source += 188, target += 192)
        {
            var packet = ts.AsSpan(source, 188);
            if (((packet[1] & 31) << 8 | packet[2]) == 0x100 &&
                TsTimestampFieldCodec.TryLocatePesTimestamps(packet, out var ptsOffset, out var dtsOffset) && dtsOffset >= 0)
            {
                packet.Slice(ptsOffset, 5).CopyTo(pts);
                TsTimestampFieldCodec.RewritePesTimestamps(packet, 45_000, ptsOffset, dtsOffset);
                pts.CopyTo(packet[ptsOffset..]);
            }
            packet.CopyTo(m2ts.AsSpan(target, 188));
        }

        var directory = Directory.CreateTempSubdirectory("tscutter-m2ts-selection-");
        try
        {
            var source = Path.Combine(directory.FullName, "source.m2ts");
            var output = Path.Combine(directory.FullName, "output.m2ts");
            File.WriteAllBytes(source, m2ts);
            var settings = FrameAccurateExportTests.Settings(source);
            await RunAsync(async registry =>
            {
                var vm = new OutputWindowViewModel
                {
                    SourceFilePath = source, OutputPath = output, EndPosition = -1,
                    FrameAccurate = settings, StartPts = frames[30], EndPts = frames[90], ExcludedPids = [excluded],
                    ConfirmTimestampNormalizationAsync = (_, _) => Task.FromResult(true),
                    ConfirmProgramTableWarningAsync = (_, _) => Task.FromResult(ProgramTablesChoice.Keep)
                };
                await vm.OutputCommand.ExecuteAsync(null);
                Assert.Null(vm.Exception);
                Assert.True(vm.DialogResult);
                ExportRecordRegistryTests.AssertRegistered(registry, Assert.Single(vm.Outcomes),
                    ExportModifiers.TimestampsCorrected | ExportModifiers.TracksSelected);
            });
            using var analyzer = new TsStreamAnalyzer();
            var program = Assert.Single((await analyzer.AnalyzeAsync(output)).Programs.Values);
            Assert.Equal(0x100, program.PmtPid);
            Assert.NotEqual(excluded, Assert.Single(program.GetVideoPids()));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <param name="automatic">设置中的“自动补充节目表”。关闭时缺少节目表会先询问。</param>
    private static async Task RunAsync(Func<ExportRecordRegistry, Task> action, bool automatic = false)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            locale.SwitchLanguage("zh-CN");
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            var configuration = new RemoveModeWorkflowTests.MemoryConfiguration();
            configuration.CurrentConfig.TsSupplementTables = automatic;
            Locator.CurrentMutable.RegisterConstant<IConfigurationService>(configuration);
            var registry = new ExportRecordRegistry();
            Locator.CurrentMutable.RegisterConstant(registry);
            await action(registry);
            return true;
        }, CancellationToken.None);
    }

    private static TableProbeData.Files SparseSource(int stride, bool repeatTables = false, string? fixtureName = null,
        int gapBytes = 5 * 1024 * 1024)
    {
        var source = File.ReadAllBytes(Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"),
            fixtureName ?? (stride == 192 ? "h264.m2ts" : "h264.ts")));
        var layout = new TsPacketLayout(stride, stride == 192 ? 4 : 0);
        var first = new Dictionary<int, byte[]>();
        for (var offset = 0; offset < source.Length; offset += stride)
        {
            var packet = layout.GetPacketBody(source.AsSpan(), offset);
            var pid = (packet[1] & 31) << 8 | packet[2];
            if (pid != 0 && pid != (stride == 192 ? 0x100 : 0x1000) || first.TryAdd(pid, source.AsSpan(offset, stride).ToArray()))
                continue;
            TableProbeData.Padding().CopyTo(packet);
        }
        Assert.Equal(2, first.Count);
        if (!repeatTables)
            return new(source);
        // 间隔之前无表，后续仍有源表，用于检查补表后的连续计数。
        var middle = source.Length / stride / 2 * stride;
        using var sparse = new MemoryStream();
        sparse.Write(source.AsSpan(0, middle));
        for (var count = 0; count < gapBytes / stride; count++)
        {
            sparse.Write(source.AsSpan(middle, layout.PrefixSize));
            sparse.Write(TableProbeData.Padding());
        }
        foreach (var packet in first.Values)
            sparse.Write(packet);
        sparse.Write(source.AsSpan(middle));
        return new(sparse.ToArray());
    }
}
