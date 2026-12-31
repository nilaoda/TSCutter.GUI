using System.Reflection;
using System.Security.Cryptography;
using FFmpeg.AutoGen.Abstractions;
using HanumanInstitute.MvvmDialogs;
using Splat;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Services.Discs;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Tests.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.ViewModels;
using Xunit;

namespace TSCutter.GUI.Tests.Discs;

/// <summary>
/// 光盘来源的完整流程：打开标题、标记片段、保存工程、重新打开后导出；重新打开后与命令行按工程导出的数据包都和保存前相同。
/// </summary>
[Collection("Avalonia UI")]
public sealed class DiscProjectWorkflowTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [DiscMediaFact]
    public async Task GeneratedDiscsSurviveSavingAndReopening()
    {
        foreach (var name in new[] { "dvd.iso", "dvd", "bluray.iso", "bluray" })
        foreach (var (smart, remove) in new[] { (false, false), (true, false), (false, true), (true, true) })
            await VerifyAsync(Path.Combine(NativeTestEnvironment.FixtureDirectory("iso"), name), null, smart, remove);
    }

    /// <summary>镜像或光盘文件夹；TSCUTTER_DISC_PROJECT_TITLE 可以指定标题号，不设置时使用推荐标题。</summary>
    [NativeMediaTheory(sampleVariable: "TSCUTTER_DISC_PROJECT_SAMPLE")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task RealDiscSurvivesSavingAndReopening(bool smart, bool remove) =>
        VerifyAsync(Environment.GetEnvironmentVariable("TSCUTTER_DISC_PROJECT_SAMPLE")!,
            int.TryParse(Environment.GetEnvironmentVariable("TSCUTTER_DISC_PROJECT_TITLE"), out var title) ? title : null,
            smart, remove);

    private static async Task VerifyAsync(string path, int? title, bool smart, bool remove)
    {
        var scan = await DiscScanService.ScanAsync(path, CancellationToken.None);
        var index = title is null ? scan.RecommendedIndex
            : Enumerable.Range(0, scan.Inputs.Length).Single(item => scan.Inputs[item].TitleNumber == title);
        var directory = Directory.CreateTempSubdirectory("tscutter-disc-project-");
        try
        {
            await VerifyModeAsync(scan, index, smart, remove, directory.FullName);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static Task VerifyModeAsync(DiscScanResult scan, int index, bool smart, bool remove, string directory) =>
        DiscIntegrationTests.RunUiAsync(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(new LocalizationService());
            var input = scan.Inputs[index];
            var duration = scan.Titles[index].Duration.TotalSeconds;
            var projectPath = Path.Combine(directory, "disc.tscut");
            var first = CreateViewModel();
            var second = CreateViewModel();
            try
            {
                typeof(MainWindowViewModel).GetField("_discInput", Private)!.SetValue(first, input);
                typeof(MainWindowViewModel).GetField("_discTitleInfo", Private)!.SetValue(first, scan.Titles[index]);
                first.VideoPath = input.SourcePath;
                Assert.True(await (Task<bool>)typeof(MainWindowViewModel).GetMethod("LoadVideoAsync", Private)!.Invoke(first, [null])!);
                first.ExportSettings.CutMode.IsFrameAccurateMode = smart;

                // 删除模式只留下开头、中间和结尾的几秒，避免写出整部影片；保留模式的第一段只标记终点，从标题开头开始。
                var length = Math.Min(6, duration / 10);
                (double? Start, double End)[] marks = remove
                    ? [(length, duration * 0.4), (duration * 0.4 + length, duration - length)]
                    : [(null, length), (duration * 0.6, duration * 0.6 + length)];
                foreach (var (start, end) in marks)
                {
                    if (start is { } marked)
                    {
                        await SeekAsync(first, marked);
                        await first.AddClipCommand.ExecuteAsync(null);
                        await first.MarkClipStartShortcutCommand.ExecuteAsync(null);
                    }
                    await SeekAsync(first, end);
                    await first.MarkClipEndShortcutCommand.ExecuteAsync(null);
                    await RemoveModeWorkflowTests.Settle();
                }
                Assert.Equal(2, first.Clips.Count);
                var queuedPath = Path.Combine(directory, "queued." + first.ExportSettings.Format.Extension);
                var queued = first.ClipTasks.CreateSeparateTask(first.Clips[1], queuedPath);
                first.ExportQueue.Items.Add(new ExportQueueItem
                {
                    SourceFilePath = input.SourcePath, OutputFilePath = queuedPath, StartPosition = queued.StartPosition,
                    EndPosition = queued.EndPosition, StartTimeSeconds = first.Clips[1].StartTime, EndTimeSeconds = first.Clips[1].EndTime,
                    RemuxSettings = queued.RemuxSettings, FrameAccurate = queued.FrameAccurate, StartPts = queued.StartPts,
                    EndPts = queued.EndPts, StartSignature = queued.StartSignature, EndSignature = queued.EndSignature
                });
                // 合并项包含全部片段，或删除范围之外的各段，成品与下面直接导出的相同。
                var mergedPath = Path.Combine(directory, "queued-merged." + first.ExportSettings.Format.Extension);
                var clips = first.Clips.OrderBy(clip => clip.StartTime).ToArray();
                IReadOnlyList<KeptRange> ranges = remove ? first.ClipTasks.CreateKeptRanges(clips)
                    : clips.Select(first.ClipTasks.CreateQueueRange).ToArray();
                first.ExportQueue.Items.Add(new ExportQueueItem
                {
                    SourceFilePath = input.SourcePath, OutputFilePath = mergedPath, StartPosition = Math.Max(0, ranges[0].Start.Position),
                    EndPosition = ranges[^1].End?.Position ?? -1, StartTimeSeconds = ranges[0].Start.Time,
                    EndTimeSeconds = ranges[^1].End?.Time ?? -1, RemuxSettings = queued.RemuxSettings?.Snapshot(),
                    FrameAccurate = queued.FrameAccurate?.Snapshot(), Merge = first.ClipTasks.CreateQueueMerge(ranges, remove)
                });
                first.IsRemoveMode = remove;
                await RemoveModeWorkflowTests.Settle();

                first.Project.SetPath(projectPath);
                Assert.True(first.Project.SaveCommand.CanExecute(null));
                await first.Project.SaveCommand.ExecuteAsync(null);
                Assert.True(File.Exists(projectPath));
                Assert.False(first.Project.HasUnsavedChanges);
                var expected = await ExportAsync(first, remove, Path.Combine(directory, "before." + first.ExportSettings.Format.Extension));

                Assert.True(await second.Project.OpenCoreAsync(projectPath, null));
                Assert.False(second.Project.HasUnsavedChanges);
                Assert.Equal(input.TitleNumber, second.Preview.Video!.Disc!.TitleNumber);
                Assert.Equal(first.VideoInfoText, second.VideoInfoText);
                Assert.Equal((smart, remove), (second.ExportSettings.CutMode.IsFrameAccurateMode, second.IsRemoveMode));
                Assert.Equal(first.Clips.Select(clip => (clip.StartTime, clip.EndTime, clip.StartPts, clip.EndPts, clip.StartSignature)),
                    second.Clips.Select(clip => (clip.StartTime, clip.EndTime, clip.StartPts, clip.EndPts, clip.StartSignature)));
                Assert.Equal([null, ranges.Count], second.ExportQueue.Items.Select(item => item.Merge?.Ranges.Count));
                Assert.All(second.ExportQueue.Items, item =>
                    Assert.Same(second.Preview.Video.Disc, item.FrameAccurate?.Disc ?? item.RemuxSettings!.Disc));
                Assert.Equal(expected, await ExportAsync(second, remove, Path.Combine(directory, "after." + second.ExportSettings.Format.Extension)));

                // 命令行与 MCP 使用的规划：时间线与导出队列。
                var project = CutterProjectFile.Load(projectPath);
                var timeline = Path.Combine(directory, "planned." + first.ExportSettings.Format.Extension);
                var plans = await ProjectExportPlanner.PlanTimelineAsync(project,
                    [new TimelineOutput(timeline, ProjectExportPlanner.SelectTimelineClips(project, null))], new ProjectExportOptions(),
                    CancellationToken.None);
                var tasks = plans.Select(plan => plan.Task)
                    .Concat(await ProjectExportPlanner.PlanQueueAsync(project, null, new ProjectExportOptions(), CancellationToken.None));
                var result = await ClipExportRunner.RunAsync(tasks.ToArray(), new ClipExportRunOptions(), CancellationToken.None);
                Assert.True(result.Succeeded == 3, result.PrimaryError?.ToString());
                Assert.Equal(expected, Packets(timeline));
                Assert.Equal(expected, Packets(mergedPath));
                Assert.NotEmpty(Packets(queuedPath));
            }
            finally
            {
                first.Close();
                second.Close();
            }
            return true;
        });

    private static MainWindowViewModel CreateViewModel() =>
        new(new HanumanInstitute.MvvmDialogs.Avalonia.DialogService(DispatchProxy.Create<IDialogManager, ClosedDialogs>(),
            viewModelFactory: type => Activator.CreateInstance(type)),
            new RemoveModeWorkflowTests.MemoryConfiguration());

    /// <summary>扫描光盘时会显示等待窗口；这里的窗口立即关闭，不影响扫描。</summary>
    public class ClosedDialogs : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.ReturnType == typeof(Task) ? Task.CompletedTask : null;
    }

    private static async Task SeekAsync(MainWindowViewModel vm, double seconds)
    {
        await vm.Preview.SeekToTimeAndDrawFrameAsync(TimeSpan.FromSeconds(seconds));
        await RemoveModeWorkflowTests.Settle();
    }

    private static async Task<List<string>> ExportAsync(MainWindowViewModel vm, bool remove, string path)
    {
        var clips = vm.Clips.OrderBy(clip => clip.StartTime).ToArray();
        var snapshot = remove
            ? vm.ClipTasks.CreateRemoveSnapshot(clips, vm.ClipTasks.CreateKeptRanges(clips), vm.ExportSettings.CutMode.UsesFrameAccurate)
            : vm.ClipTasks.CreateMergeSnapshot(clips, vm.Preview.Video!);
        var merge = snapshot.CreateMerge(path);
        if (merge.FrameAccurate is { } frameAccurate)
            await new FrameAccurateExportService().ExportAsync(frameAccurate);
        else
            await new RemuxExportService().ExportAsync(merge.Remux!);
        return Packets(path);
    }

    internal static unsafe List<string> Packets(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        var result = new List<string>();
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* raw = packet;
            var hash = Convert.ToHexString(SHA256.HashData(new ReadOnlySpan<byte>(raw->data, raw->size)));
            result.Add($"{raw->stream_index} {raw->pts} {raw->dts} {raw->flags} {hash}");
        }
        return result;
    }
}
