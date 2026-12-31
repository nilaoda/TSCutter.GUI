using System.Reflection;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Controls;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Transcoding;
using TSCutter.GUI.Models.Media;
using TSCutter.GUI.Services.Discs;
using TSCutter.GUI.Tests.Discs;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.Transcoding;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels;
using TSCutter.GUI.ViewModels.Media;
using Xunit;
using static TSCutter.GUI.Tests.Editing.ExportQueueMergeTests;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>从主窗口把片段加入转码台：起止精确到画面，与剪辑方式无关，加入后主窗口的改动不影响任务。</summary>
[Collection("Avalonia UI")]
public sealed class ClipTranscodeTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static readonly TranscodeTaskSettings Fast = new()
    {
        VideoCodec = TranscodeVideoCodec.H264, Encoder = TranscodeVideoEncoder.Software, Quality = TranscodeQuality.Higher
    };

    private static string CopyFixture(string root, string name)
    {
        var source = Path.Combine(root, "source" + Path.GetExtension(name));
        File.Copy(Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name), source);
        return source;
    }

    private static async Task<TranscodeTaskItem[]> WaitForTasksAsync(MainWindowViewModel main, int count)
    {
        var tasks = main.Transcoder!.Tasks.ToArray();
        Assert.Equal(count, tasks.Length);
        for (var i = 0; i < 200 && tasks.Any(task => task.State == TranscodeTaskState.Reading); i++)
            await Task.Delay(20);
        Assert.All(tasks, task => Assert.True(task.State == TranscodeTaskState.Waiting, task.ErrorDetails));
        return tasks;
    }

    private static async Task<int[]> TranscodeAsync(MainWindowViewModel main, TranscodeTaskItem task)
    {
        task.Settings = Fast with { Container = "mkv" };
        await main.Transcoder!.StartCommand.ExecuteAsync(null);
        Assert.True(task.IsCompleted, task.ErrorDetails);
        return [.. FrameAccurateExportTests.DecodeNumbers(task.OutputPath!)];
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts", false)]
    [InlineData("h264.mp4", true)]
    [InlineData("h264.mkv", false)]
    public Task ClipsStartAndEndOnTheMarkedPictures(string name, bool smart) => RunAsync(async (root, owner, dialogs, configuration) =>
    {
        var source = CopyFixture(root, name);
        var numbers = FrameAccurateExportTests.Decode(source, out _).Select(picture => picture.Number).ToArray();
        var main = CreateViewModel(dialogs, configuration, root);
        try
        {
            await LoadAsync(main, source);
            Assert.False(main.ClipTranscode.AddMergedCommand.CanExecute(null));
            main.ExportSettings.CutMode.IsFrameAccurateMode = smart;
            // 第二、三段重叠，最后一段到文件结尾；第一段不勾选。关键帧模式只能标记关键帧。
            var shift = smart ? 7 : 0;
            await MarkAsync(main, source, [(shift, 60 + shift), (90 + shift, 180 + shift), (150 + shift, 210 + shift), (240 + shift, -1)]);
            main.SelectClip(main.Clips[0]);
            main.SelectClip(main.Clips[0], KeyModifiers.Control);
            Assert.Equal([false, true, true, true], main.Clips.Select(clip => clip.IsSelected));

            await main.ClipTranscode.AddCurrentCommand.ExecuteAsync(null);
            Assert.True(main.HasTranscoderStatus);
            Assert.Equal("Added to Transcoder (1 waiting)", main.TranscoderStatusText);
            await main.ClipTranscode.AddMergedCommand.ExecuteAsync(null);
            Assert.Contains("3", main.ClipTranscode.AddMergedText);
            await main.ClipTranscode.AddSeparatelyCommand.ExecuteAsync(null);
            Assert.Equal(0, dialogs.SaveDialogCount);
            Assert.Equal("Open Transcoder (5)...", main.OpenTranscoderText);

            // 加入后删除片段、换成删除模式，已有的任务不变。
            main.IsRemoveMode = true;
            main.Clips.Clear();
            var tasks = await WaitForTasksAsync(main, 5);
            Assert.Equal("source_merged", tasks[1].Name);
            Assert.Equal(5, tasks.Select(task => task.Name).Distinct().Count());
            Assert.Equal([1, 2, 1, 1, 1], tasks.Select(task => task.Clip!.Ranges.Count));
            Assert.Contains("2 ranges", tasks[1].SourceText);
            Assert.EndsWith("end", tasks[4].SourceText.Split(" · ")[0]);
            foreach (var task in tasks.Skip(1))
                Assert.Equal(tasks[0].Tracks.Select(track => (track.Stream.Index, track.IsSelected)), task.Tracks.Select(track => (track.Stream.Index, track.IsSelected)));

            foreach (var task in tasks)
                task.Settings = Fast with { Container = "mkv" };
            await main.Transcoder!.StartCommand.ExecuteAsync(null);
            int[] Frames(int start, int end) => numbers[(start + shift)..(end + shift + 1)];
            var tail = numbers[(240 + shift)..];
            var expected = new[] { Frames(0, 60), [.. Frames(90, 210), .. tail], Frames(90, 180), Frames(150, 210), tail };
            foreach (var (task, frames) in tasks.Zip(expected))
            {
                Assert.True(task.IsCompleted, task.ErrorDetails);
                Assert.Equal(task.Name + ".mkv", Path.GetFileName(task.OutputPath));
                Assert.Equal(frames, FrameAccurateExportTests.DecodeNumbers(task.OutputPath!));
                Assert.DoesNotContain("→", task.StatusText);
            }
            Assert.False(main.HasTranscoderStatus && main.TranscoderStatusText.StartsWith("Transcoder ("));
            Assert.Equal("Open Transcoder...", main.OpenTranscoderText);
        }
        finally { await RemoteExportWorkflowTests.CloseAsync(main); }
    });

    /// <summary>删除模式只能加入删除后的视频，标记的终点画面保留；全部删除时提示，不加入。</summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts", false)]
    [InlineData("h264.mkv", true)]
    public Task RemainingVideoIsAddedAsOneTask(string name, bool smart) => RunAsync(async (root, owner, dialogs, configuration) =>
    {
        var source = CopyFixture(root, name);
        var numbers = FrameAccurateExportTests.Decode(source, out _).Select(picture => picture.Number).ToArray();
        var main = CreateViewModel(dialogs, configuration, root);
        try
        {
            await LoadAsync(main, source);
            main.ExportSettings.CutMode.IsFrameAccurateMode = smart;
            int[] marks = smart ? [0, 45, 101, 170] : [0, 60, 120, 180];
            await MarkAsync(main, source, [(marks[0], marks[1]), (marks[2], marks[3])]);
            main.IsRemoveMode = true;
            await RemoveModeWorkflowTests.Settle();
            Assert.False(main.ClipTranscode.AddCurrentCommand.CanExecute(null));
            Assert.False(main.ClipTranscode.AddSeparatelyCommand.CanExecute(null));
            Assert.Contains("2", main.ClipTranscode.AddMergedText);
            await main.ClipTranscode.AddMergedCommand.ExecuteAsync(null);
            var task = Assert.Single(await WaitForTasksAsync(main, 1));
            Assert.Equal("source_cut", task.Name);
            int[] expected = [.. numbers[marks[1]..marks[2]], .. numbers[marks[3]..]];
            Assert.Equal(expected, await TranscodeAsync(main, task));

            main.Clips.Clear();
            await MarkAsync(main, source, [(0, -1)]);
            var adding = main.ClipTranscode.AddMergedCommand.ExecuteAsync(null);
            await RemoveModeWorkflowTests.Settle();
            owner.OwnedWindows.Single(window => window.IsVisible).Close();
            await adding;
            Assert.Single(main.Transcoder!.Tasks);
        }
        finally { await RemoteExportWorkflowTests.CloseAsync(main); }
    });

    /// <summary>音频延迟、排除的轨道和指定的语言随片段加入，之后在主窗口的改动不影响任务。</summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts", null)]
    [InlineData("h264.ts", "mp4")]
    [InlineData("h264.mp4", null)]
    public Task TrackChoicesAndAudioDelayAreKept(string name, string? container) => RunAsync(async (root, owner, dialogs, configuration) =>
    {
        var source = CopyFixture(root, name);
        var main = CreateViewModel(dialogs, configuration, root);
        try
        {
            await LoadAsync(main, source);
            var stream = (await new MediaMuxService().ProbeAsync(source)).Streams.First(item => item.Type == AVMediaType.AVMEDIA_TYPE_AUDIO);
            main.ExportSettings.CutMode.IsFrameAccurateMode = true;
            await MarkAsync(main, source, [(20, 80)]);
            main.ExportSettings.AudioDelay.Restore(120, enabled: true);
            if (stream.Pid is { } pid)
                main.ExportSettings.Format.RestoreTracks(null, container, new Dictionary<int, string> { [pid] = "jpn" });
            await main.ClipTranscode.AddCurrentCommand.ExecuteAsync(null);
            main.ExportSettings.AudioDelay.Restore(0, enabled: false);
            if (stream.Pid is { } excluded)
            {
                main.ExportSettings.Format.RestoreTracks([excluded], container);
                await main.ClipTranscode.AddCurrentCommand.ExecuteAsync(null);
            }
            var tasks = await WaitForTasksAsync(main, stream.Pid is null ? 1 : 2);
            MediaMuxRequest Request(TranscodeTaskItem task) => TranscodePlan.CreateRequest(task.Source!,
                task.Tracks.Where(track => track.IsSelected).Select(track => track.Stream.Index), Fast with { Container = "mkv" }, "out.mkv", task.Clip);
            var audio = Request(tasks[0]).Tracks.Single(track => track.Stream.Index == stream.Index);
            Assert.Equal(120, audio.OffsetMilliseconds);
            Assert.Equal(0, Request(tasks[0]).Tracks.First(track => track.Stream.Video is not null).OffsetMilliseconds);
            if (stream.Pid is null)
                return;
            Assert.Equal("jpn", audio.Language);
            Assert.Contains("Japanese", tasks[0].Tracks.Single(track => track.Stream.Index == stream.Index).Title);
            Assert.DoesNotContain(Request(tasks[1]).Tracks, track => track.Stream.Index == stream.Index);
            // 排除的轨道可以在转码台中重新选上。
            Assert.False(tasks[1].Tracks.Single(track => track.Stream.Index == stream.Index).IsSelected);
        }
        finally { await RemoteExportWorkflowTests.CloseAsync(main); }
    });

    [DiscMediaFact]
    public async Task DiscTitlesAreNotAdded()
    {
        var scan = await DiscScanService.ScanAsync(Path.Combine(NativeTestEnvironment.FixtureDirectory("iso"), "bluray.iso"), CancellationToken.None);
        await RunAsync((root, owner, dialogs, configuration) => VerifyDiscAsync(scan.Inputs[scan.RecommendedIndex], CreateViewModel(dialogs, configuration, root), owner));
    }

    private static async Task VerifyDiscAsync(DiscInput input, MainWindowViewModel main, Window owner)
    {
        try
        {
            typeof(MainWindowViewModel).GetField("_discInput", Private)!.SetValue(main, input);
            await LoadAsync(main, input.SourcePath);
            await main.AddClipCommand.ExecuteAsync(null);
            await RemoveModeWorkflowTests.Settle();
            Assert.True(main.ClipTranscode.AddCurrentCommand.CanExecute(null));
            var adding = main.ClipTranscode.AddCurrentCommand.ExecuteAsync(null);
            await RemoveModeWorkflowTests.Settle();
            var window = owner.OwnedWindows.Single(window => window.IsVisible);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == LocalizationManager.Instance.String_ClipTranscode_Disc);
            window.Close();
            await adding;
            Assert.Null(main.Transcoder);
        }
        finally { await RemoteExportWorkflowTests.CloseAsync(main); }
    }
}
