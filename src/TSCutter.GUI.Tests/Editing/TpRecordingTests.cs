using TSCutter.Core.TransportStream.Psi;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.TransportStream.Analysis;
using TSCutter.GUI.ViewModels;
using TSCutter.GUI.ViewModels.Editing;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>
/// 韩国地面波等录像：扩展名为 TP，节目表和音视频使用 0x10、0x11、0x14 等在 DVB 中留给服务信息的 PID。
/// 素材由普通 TS 换 PID 得到。
/// </summary>
[Collection("Avalonia UI")]
public sealed class TpRecordingTests : IDisposable
{
    private const int Table = 0x10, Video = 0x11, Audio = 0x14;
    private readonly string _directory = Directory.CreateTempSubdirectory("tscutter-tp-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [NativeMediaTheory("frameaccurate")]
    [InlineData("tp")]
    [InlineData("ts")]
    public async Task SmartCutKeepsEveryFrameAndTheSourcePids(string extension)
    {
        var source = CreateSource();
        var frames = FrameAccurateExportTests.DecodeFrames(source);
        var settings = FrameAccurateExportTests.Settings(source);
        settings.Container = "ts";
        var output = Path.Combine(_directory, "out." + extension);
        await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(output,
        [
            new FrameAccurateExportSegment(source, frames[40], frames[110], settings),
            new FrameAccurateExportSegment(source, frames[130], frames[160], settings.Snapshot())
        ]));

        Assert.Equal(Enumerable.Range(40, 71).Concat(Enumerable.Range(130, 31)), FrameAccurateExportTests.DecodeNumbers(output));
        var pids = Packets(File.ReadAllBytes(output)).Select(Pid).ToHashSet();
        Assert.Equal([0, Table, Video, Audio], pids.Where(pid => pid != 0x1FFF).Order());
    }

    /// <summary>检查结果按节目的用途标识这些 PID；没有被节目使用时仍标为业务表。</summary>
    [Fact]
    public Task CheckResultsNameThePidsByTheirProgram() => TsContainerExportTests.RunAsync(new RemoveModeWorkflowTests.MemoryConfiguration(), _ =>
    {
        var strings = LocalizationManager.Instance;
        var text = new TsCheckTextFormatter();
        Assert.Contains(strings.String_TsCheck_Pid_Pmt, text.FormatPidDescription(Table, 1, null, null, null, null, false, true));
        Assert.StartsWith(string.Format(strings.String_TsCheck_Pid_Program, 1),
            text.FormatPidDescription(Video, 1, 0x02, null, null, null, true, false));
        Assert.Equal(strings.String_TsCheck_Pid_SdtBat, text.FormatPidDescription(Video, null, null, null, null, null, false, false));
        return Task.CompletedTask;
    });

    /// <summary>
    /// 主窗口默认沿用 TP 扩展名，可改为 TS；选择随工程保存，两种扩展名的内容相同，都不算换封装。两种剪辑模式都能实际导出。
    /// </summary>
    [NativeMediaFact("frameaccurate")]
    public async Task TheExtensionFollowsTheSourceAndCanBecomeTs()
    {
        var source = CreateSource();
        var frames = FrameAccurateExportTests.DecodeFrames(source);
        await TsContainerExportTests.RunAsync(new RemoveModeWorkflowTests.MemoryConfiguration(), async configuration =>
        {
            var main = new MainWindowViewModel(null!, configuration) { VideoPath = source };
            var format = main.ExportSettings.Format;
            try
            {
                Assert.True(await (Task<bool>)typeof(MainWindowViewModel).GetMethod("LoadVideoAsync",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(main, [null])!);
                var clip = new PickedClip
                {
                    InFileInfo = new FileInfo(source), StartPosition = 0, EndPosition = new FileInfo(source).Length / 188 / 2 * 188,
                    StartTime = 0, EndTime = 1, StartPts = frames[0], EndPts = frames[30], IsSelected = true
                };
                main.Clips.Add(clip);
                Assert.Equal("tp", format.Extension);
                Assert.False(format.HasCustomTs);
                Assert.Null(main.Project.Capture(includeNavigation: false).TsExportContainer);

                format.RestoreTracks(null, "ts");
                Assert.Equal("ts", format.Extension);
                Assert.True(format.HasCustomTs);
                Assert.Null(format.TsContainer);
                Assert.Null(main.ClipTasks.CreateSeparateTask(clip, "out.ts").RemuxContainer);
                Assert.StartsWith("TS · ", format.TrackSummary);
                var project = main.Project.Capture(includeNavigation: false);
                Assert.Equal((8, "ts"), (project.Version, project.TsExportContainer));
                CutterProjectService.PopulateSources(project);
                Assert.Equal("ts", CutterProjectService.Deserialize(CutterProjectService.Serialize(project)).TsExportContainer);

                foreach (var smart in new[] { false, true })
                {
                    main.ExportSettings.CutMode.IsFrameAccurateMode = smart;
                    Assert.Equal(smart, main.ExportSettings.CutMode.UsesFrameAccurate);
                    List<BatchTask> tasks = [];
                    foreach (var container in new[] { null, "ts" })
                    {
                        format.RestoreTracks(null, container);
                        tasks.Add(main.ClipTasks.CreateSeparateTask(clip, Path.Combine(_directory, $"{smart}.{format.Extension}")));
                    }
                    var output = new OutputWindowViewModel();
                    output.SetBatchTasks(tasks);
                    await output.OutputCommand.ExecuteAsync(null);
                    Assert.Null(output.Exception);
                    Assert.Equal(2, output.CompletedTaskIndices.Count);
                    Assert.Equal([".tp", ".ts"], tasks.Select(task => Path.GetExtension(task.DestinationPath)));
                    foreach (var task in tasks)
                    {
                        if (smart)
                            Assert.Equal(Enumerable.Range(0, 31), FrameAccurateExportTests.DecodeNumbers(task.DestinationPath));
                        else
                            Assert.Equal(File.ReadAllBytes(source).AsSpan(0, (int)clip.EndPosition).ToArray(), File.ReadAllBytes(task.DestinationPath));
                    }
                }

                format.RestoreTracks(null, "mkv");
                Assert.Equal(("mkv", "mkv"), (format.Extension, format.TsContainer));
            }
            finally
            {
                main.Close();
                await main.Strip.KeyFrames.IdleTask;
                await main.Preview.DisposalTask;
            }
        });
    }

    /// <summary>把普通 TS 的节目表与音视频换到服务信息的 PID，去掉原来的 SDT。</summary>
    private string CreateSource()
    {
        var packets = Packets(File.ReadAllBytes(Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "mpeg2.ts")))
            .Where(packet => Pid(packet) != 0x11).ToArray();
        var pat = packets.First(packet => Pid(packet) == 0).AsSpan(5);
        var table = (pat[10] & 0x1F) << 8 | pat[11];
        var pmt = packets.First(packet => Pid(packet) == table).AsSpan(5);
        var map = new Dictionary<int, int> { [table] = Table };
        for (var offset = 12 + ((pmt[10] & 0x0F) << 8 | pmt[11]); offset < 3 + pmt[2] - 4;
             offset += 5 + ((pmt[offset + 3] & 0x0F) << 8 | pmt[offset + 4]))
            map[(pmt[offset + 1] & 0x1F) << 8 | pmt[offset + 2]] = pmt[offset] is 0x01 or 0x02 ? Video : Audio;

        void Replace(byte[] packet, int offset)
        {
            var pid = (packet[offset] & 0x1F) << 8 | packet[offset + 1];
            packet[offset] = (byte)(packet[offset] & 0xE0 | map[pid] >> 8);
            packet[offset + 1] = (byte)map[pid];
        }

        foreach (var packet in packets)
        {
            var pid = Pid(packet);
            if (pid == 0 || pid == table)
            {
                var length = 3 + packet[7];
                if (pid == 0)
                    Replace(packet, 5 + 10);
                else
                {
                    Replace(packet, 5 + 8);
                    for (var offset = 5 + 12 + packet[5 + 11]; offset < 5 + length - 4; offset += 5 + packet[offset + 4])
                        Replace(packet, offset + 1);
                }
                TsPsiCrc.Write(packet.AsSpan(5, length));
            }
            if (map.ContainsKey(pid))
                Replace(packet, 1);
        }
        var path = Path.Combine(_directory, "source.tp");
        File.WriteAllBytes(path, packets.SelectMany(packet => packet).ToArray());
        return path;
    }

    private static IEnumerable<byte[]> Packets(byte[] data) => data.Chunk(188).Where(packet => packet.Length == 188);

    private static int Pid(byte[] packet) => (packet[1] & 0x1F) << 8 | packet[2];
}
