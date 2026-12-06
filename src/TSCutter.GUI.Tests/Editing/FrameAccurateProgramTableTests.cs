using Avalonia.Headless;
using TSCutter.GUI.FFmpeg;
using Splat;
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

    [NativeMediaTheory("frameaccurate")]
    [InlineData("single", (int)TsProgramTableExportChoice.Cancel)]
    [InlineData("single", (int)TsProgramTableExportChoice.Original)]
    [InlineData("single", (int)TsProgramTableExportChoice.CurrentProgram)]
    [InlineData("save-path", (int)TsProgramTableExportChoice.Supplement)]
    [InlineData("batch", (int)TsProgramTableExportChoice.Supplement)]
    [InlineData("merge", (int)TsProgramTableExportChoice.Supplement)]
    public async Task SmartCutsUseTheProgramTableChoice(string mode, int choiceValue)
    {
        var choice = (TsProgramTableExportChoice)choiceValue;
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
            Assert.Equal(choice != TsProgramTableExportChoice.Cancel, vm.DialogResult);
            Assert.Equal(choice != TsProgramTableExportChoice.Cancel, File.Exists(files.Output));
            if (File.Exists(files.Output))
            {
                Assert.Equal(choice != TsProgramTableExportChoice.Original,
                    await TsExportProgramTableProbe.HasTablesAsync(files.Output, 0, -1, default));
                var expected = choice switch
                {
                    TsProgramTableExportChoice.CurrentProgram => ExportModifiers.ProgramOnly,
                    TsProgramTableExportChoice.Supplement => ExportModifiers.TablesSupplemented,
                    _ => ExportModifiers.None
                };
                if (mode == "batch")
                    expected |= ExportModifiers.TracksSelected;
                ExportRecordRegistryTests.AssertRegistered(registry, Assert.Single(vm.Outcomes), expected);
            }
        });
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
                    ConfirmProgramTableWarningAsync = (_, _) => Task.FromResult(TsProgramTableExportChoice.Original)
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

    private static async Task RunAsync(Func<ExportRecordRegistry, Task> action)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            locale.SwitchLanguage("zh-CN");
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            var registry = new ExportRecordRegistry();
            Locator.CurrentMutable.RegisterConstant(registry);
            await action(registry);
            return true;
        }, CancellationToken.None);
    }

    private static TableProbeData.Files SparseSource(int stride, bool repeatTables = false, string? fixtureName = null)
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
        // 片段前 4 MiB 内无表，后续仍有源表，用于检查补表后的连续计数。
        var middle = source.Length / stride / 2 * stride;
        using var sparse = new MemoryStream();
        sparse.Write(source.AsSpan(0, middle));
        for (var count = 0; count < 5 * 1024 * 1024 / stride; count++)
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
