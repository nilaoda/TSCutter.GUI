using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FFmpeg.AutoGen.Abstractions;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Splat;
using TSCutter.FFmpeg.Transcoding;
using TSCutter.GUI.Models.Media;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Tests.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.Transcoding;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Files;
using TSCutter.GUI.ViewModels.Editing;
using TSCutter.GUI.ViewModels.Media;
using TSCutter.GUI.Views.Media;
using TSCutter.GUI.Web;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

[Collection("Avalonia UI")]
public sealed class TranscoderWorkflowTests
{
    private static readonly MediaMuxVideoFormat Hd = new(1920, 1080, false, 8, false, null, false);
    private static readonly HardwareEncoderSupport[] Supports =
    [
        new(TranscodeVideoEncoder.Nvidia, TranscodeVideoCodec.Hevc, false), new(TranscodeVideoEncoder.Nvidia, TranscodeVideoCodec.Hevc, true),
        new(TranscodeVideoEncoder.Nvidia, TranscodeVideoCodec.H264, false), new(TranscodeVideoEncoder.Amd, TranscodeVideoCodec.Hevc, false)
    ];

    /// <summary>用代替的读取与导出运行转码台，记录每次导出的请求。</summary>
    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo directory = new(MediaFileUtil.CanonicalDirectory(
            Directory.CreateTempSubdirectory("tscutter-transcoder-").FullName));
        private readonly SpaceDialogManager dialogs = (SpaceDialogManager)(object)DispatchProxy.Create<IDialogManager, SpaceDialogManager>();

        public Fixture(TranscodePreferences? preferences = null)
        {
            Preferences = preferences ?? new();
            ViewModel = new TranscoderWindowViewModel(new DialogService((IDialogManager)(object)dialogs, viewModelFactory: type => Activator.CreateInstance(type)!), Preferences,
                value => Preferences = value)
            {
                ProbeSpace = _ => new DiskSpaceInfo("Q", "Q:", FreeSpace),
                OpenFile = Opened.Add,
                CheckOutputFolder = folder => CheckOutputFolder(folder),
                ProbeAsync = (path, _) => Task.FromResult(Probe(path)),
                ExportAsync = async (request, progress, token) =>
                {
                    Requests.Add(request);
                    return await Export(request, progress, token);
                },
                DetectAsync = _ => Task.FromResult(Detected)
            };
        }

        public TranscoderWindowViewModel ViewModel { get; }
        public Action<string> CheckOutputFolder { get; set; } = TranscoderWindowViewModel.EnsureOutputFolder;
        public TranscodePreferences Preferences { get; private set; }
        public List<MediaMuxRequest> Requests { get; } = [];
        public List<string> Opened { get; } = [];
        public long FreeSpace { get; set; } = long.MaxValue;
        public List<ExportSpaceWarningViewModel> Warnings => dialogs.Shown;
        public string? PickedFolder { set => dialogs.PickedFolder = value; }
        public void ContinueWithoutSpace() => dialogs.OnShown = warning => warning.Confirm();
        public string Folder => directory.FullName;
        public IReadOnlyList<HardwareEncoderSupport> Detected { get; init; } = Supports;
        public Func<string, MediaMuxSource> Probe { get; set; } = path => TranscodePlanTests.Source(path,
            TranscodePlanTests.Stream(0, AVMediaType.AVMEDIA_TYPE_VIDEO, AVCodecID.AV_CODEC_ID_H264, "mp4", "mkv", "ts") with { Video = Hd },
            TranscodePlanTests.Stream(1, AVMediaType.AVMEDIA_TYPE_AUDIO, AVCodecID.AV_CODEC_ID_AAC, "mp4", "mkv", "ts"));
        public Func<MediaMuxRequest, IProgress<MediaMuxProgress>?, CancellationToken, Task<MediaMuxResult>> Export { get; set; } = WriteAsync;

        public static async Task<MediaMuxResult> WriteAsync(MediaMuxRequest request, IProgress<MediaMuxProgress>? progress, CancellationToken token)
        {
            await File.WriteAllTextAsync(request.OutputPath, "output", token);
            return new MediaMuxResult(false);
        }

        public string CreateFile(string name)
        {
            var path = Path.Combine(Folder, name);
            File.WriteAllText(path, "source");
            return path;
        }

        public async Task<TranscodeTaskItem[]> AddAsync(params string[] names)
        {
            await ViewModel.AddPathsAsync(names.Select(CreateFile));
            return ViewModel.Tasks.TakeLast(names.Length).ToArray();
        }

        public void Dispose()
        {
            TranscodeTrial.DeleteAll();
            directory.Delete(true);
        }
    }

    private static TranscodeClip Clip(string name, params (double Start, double? End)[] ranges) => new(name, ranges.Select(range =>
        new KeptRange(new(range.Start, (long)(range.Start * 90000), 100, null), range.End is { } end ? new(end, (long)(end * 90000), 200, null) : null)).ToArray(),
        false, ranges.Sum(range => (range.End ?? 60) - range.Start), 0, [0, 1]);

    /// <summary>试转写出 1000 字节、相当于 10 秒，按来源的 60 秒估算；不改变任务的状态和正式输出。</summary>
    [Fact]
    public Task TrialsEstimateTheWholeOutput() => RunAsync(async locale =>
    {
        using var fixture = new Fixture(new() { LastSettings = new() { Container = "mp4" } });
        fixture.Export = async (request, progress, token) =>
        {
            progress?.Report(new(0, 0, 0));
            await File.WriteAllBytesAsync(request.OutputPath, new byte[1000], token);
            return new MediaMuxResult(false) { EncodedSeconds = 10, HardwareEncoderFailure = request.OutputPath.Contains("b_trial") ? "driver" : null };
        };
        var tasks = await fixture.AddAsync("a.ts", "b.ts", "c.ts");
        fixture.ViewModel.SelectedTasks.Remove(tasks[2]);
        await fixture.ViewModel.TryCommand.ExecuteAsync(null);

        Assert.Equal(2, fixture.Requests.Count);
        Assert.All(fixture.Requests, request =>
        {
            Assert.Equal(TranscodeTrial.Seconds, request.SampleSeconds);
            Assert.Equal(fixture.Folder, Path.GetDirectoryName(request.OutputPath));
        });
        Assert.Equal("a_trial.mp4", Path.GetFileName(fixture.Requests[0].OutputPath));
        Assert.All(tasks, task => Assert.Equal(TranscodeTaskState.Waiting, task.State));
        Assert.Equal([6000L, 6000L, null], tasks.Select(task => task.Trial?.EstimatedBytes));
        Assert.Contains("about 5.86KB", tasks[0].StatusText);
        Assert.Contains("driver", tasks[1].ErrorDetails);
        Assert.Equal("", tasks[0].ErrorDetails);
        Assert.Equal("Waiting", tasks[2].StatusText);
        Assert.Contains("2", fixture.ViewModel.StatusText);
        locale.SwitchLanguage("zh-CN");
        Assert.Contains("预计 5.86KB", tasks[0].StatusText);
        locale.SwitchLanguage("en-US");

        Assert.True(tasks[0].CanOpenTrial);
        Assert.False(tasks[2].CanOpenTrial);
        fixture.ViewModel.OpenTrialCommand.Execute(tasks[0]);
        fixture.ViewModel.OpenTrialCommand.Execute(tasks[2]);
        Assert.Equal([tasks[0].Trial!.Path], fixture.Opened);

        // 改设置、改轨道或移除任务后，结果不再适用，文件随即删除；再次试转使用新的设置。
        var files = tasks.Take(2).Select(task => task.Trial!.Path).ToArray();
        Assert.All(files, file => Assert.True(File.Exists(file)));
        tasks[0].Tracks[1].IsIncluded = false;
        Assert.Null(tasks[0].Trial);
        Assert.Equal("Waiting", tasks[0].StatusText);
        Assert.False(File.Exists(files[0]));
        tasks[1].Settings = tasks[1].Settings with { ConstantQuality = 30 };
        Assert.Null(tasks[1].Trial);
        Assert.False(File.Exists(files[1]));
        fixture.ViewModel.SelectedTasks.Remove(tasks[1]);
        await fixture.ViewModel.TryCommand.ExecuteAsync(null);
        var last = tasks[0].Trial!.Path;
        Assert.True(File.Exists(last));
        fixture.ViewModel.RemoveCommand.Execute(null);
        Assert.False(File.Exists(last));

        // 正式转码完成后不再保留试转。
        fixture.ViewModel.SelectedTasks.Clear();
        fixture.ViewModel.SelectedTasks.Add(tasks[1]);
        await fixture.ViewModel.TryCommand.ExecuteAsync(null);
        var trial = tasks[1].Trial!.Path;
        await fixture.ViewModel.StartCommand.ExecuteAsync(null);
        Assert.True(tasks[1].IsCompleted, tasks[1].ErrorDetails);
        Assert.Null(fixture.Requests[^1].SampleSeconds);
        Assert.False(File.Exists(trial));
    });

    /// <summary>试转与正式输出放在同一个文件夹，不占用系统临时文件夹的空间；不覆盖、也不删除用户已有的文件。</summary>
    [Fact]
    public Task TrialsAreSavedInTheOutputFolder() => RunAsync(async _ =>
    {
        using var fixture = new Fixture(new() { LastSettings = new() { Container = "mp4" } });
        var existing = fixture.CreateFile("a_trial.mp4");
        var task = (await fixture.AddAsync("a.ts"))[0];
        await fixture.ViewModel.TryCommand.ExecuteAsync(null);
        var first = task.Trial!.Path;
        Assert.Equal(fixture.Folder, Path.GetDirectoryName(first));
        Assert.NotEqual(existing, first);

        var output = Directory.CreateDirectory(Path.Combine(fixture.Folder, "output")).FullName;
        fixture.ViewModel.Settings.SetOutputFolder(output);
        await fixture.ViewModel.TryCommand.ExecuteAsync(null);
        var second = task.Trial!.Path;
        Assert.Equal(Path.Combine(output, "a_trial.mp4"), second);
        Assert.False(File.Exists(first));

        // 退出时播放器还占用着的文件先留下，之后仍会删除。
        if (OperatingSystem.IsWindows())
        {
            using (new FileStream(second, FileMode.Open, FileAccess.Read, FileShare.Read))
                TranscodeTrial.DeleteAll();
            Assert.True(File.Exists(second));
        }
        TranscodeTrial.DeleteAll();
        Assert.False(File.Exists(second));
        Assert.Equal("source", File.ReadAllText(existing));

        // 用户把试转改名留下，原来的名称又有了别的文件；两个都不删除。
        await fixture.ViewModel.TryCommand.ExecuteAsync(null);
        File.Move(task.Trial!.Path, Path.Combine(output, "kept.mp4"));
        File.WriteAllText(second, "another file");
        task.Settings = task.Settings with { ConstantQuality = 30 };
        Assert.Null(task.Trial);
        Assert.Equal(["a_trial.mp4", "kept.mp4"], Directory.GetFiles(output).Select(Path.GetFileName).Order());

        Directory.Delete(output, recursive: true);
        await fixture.ViewModel.TryCommand.ExecuteAsync(null);
        Assert.True(task.IsFailed);
        Assert.Contains(output, task.ErrorDetails);
        Assert.Equal(3, fixture.Requests.Count);
    });

    /// <summary>输出文件夹不能写或不存在时说明原因并引导换一个；选好后，同样原因失败的任务一起重试。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task UnusableOutputFoldersCanBeReplaced(bool isTrial) => RunAsync(async locale =>
    {
        using var fixture = new Fixture();
        fixture.Export = async (request, progress, token) => (await Fixture.WriteAsync(request, progress, token)) with { EncodedSeconds = 10 };
        var run = isTrial ? fixture.ViewModel.TryCommand : fixture.ViewModel.StartCommand;
        var locked = Directory.CreateDirectory(Path.Combine(fixture.Folder, "locked"));
        var usable = Directory.CreateDirectory(Path.Combine(fixture.Folder, "usable")).FullName;
        fixture.ViewModel.Settings.SetOutputFolder(locked.FullName);
        var tasks = await fixture.AddAsync("a.ts", "b.ts");
        var restore = DenyWriting(locked);
        try
        {
            if (CanWrite(locked))
                return; // 管理员账号不受权限限制。
            await run.ExecuteAsync(null);
            Assert.All(tasks, task =>
            {
                Assert.True(task.CanChangeOutputFolder, task.ErrorDetails);
                Assert.Equal($"Cannot write to the output folder. Choose another folder or check its permissions: {locked.FullName}", task.StatusText);
                Assert.DoesNotContain("\n", task.StatusText);
            });
            locale.SwitchLanguage("zh-CN");
            Assert.StartsWith("不能写入输出文件夹", tasks[0].StatusText);
            locale.SwitchLanguage("en-US");

            // 取消选择，或选的仍不能写，都不改变结果。
            await fixture.ViewModel.ChangeOutputFolderCommand.ExecuteAsync(tasks[0]);
            fixture.PickedFolder = locked.FullName;
            await fixture.ViewModel.ChangeOutputFolderCommand.ExecuteAsync(tasks[0]);
            Assert.All(tasks, task => Assert.True(task.CanChangeOutputFolder));
            Assert.Empty(fixture.Requests);
            Assert.Empty(locked.GetFileSystemInfos());
        }
        finally { restore(); }

        fixture.PickedFolder = usable;
        await fixture.ViewModel.ChangeOutputFolderCommand.ExecuteAsync(tasks[0]);
        Assert.Equal(usable, fixture.ViewModel.OutputFolderText);
        Assert.Equal(2, fixture.Requests.Count);
        Assert.All(fixture.Requests, request => Assert.Equal(usable, Path.GetDirectoryName(request.OutputPath)));
        Assert.All(tasks, task => Assert.Equal(isTrial ? TranscodeTaskState.Waiting : TranscodeTaskState.Completed, task.State));
        Assert.All(tasks, task => Assert.Equal(isTrial, task.Trial is not null));
        Assert.All(tasks, task => Assert.False(task.CanChangeOutputFolder));
        Assert.Equal(2, Directory.GetFileSystemEntries(usable).Length);

        fixture.ViewModel.Settings.SetOutputFolder(Path.Combine(fixture.Folder, "missing"));
        var missing = (await fixture.AddAsync("c.ts"))[0];
        await run.ExecuteAsync(null);
        Assert.True(missing.CanChangeOutputFolder);
        Assert.StartsWith("The output folder does not exist. Choose another folder", missing.StatusText);
        // 其他原因的失败不提供换文件夹。
        fixture.ViewModel.Settings.SetOutputFolder(usable);
        fixture.Export = (_, _, _) => Task.FromException<MediaMuxResult>(new IOException("other"));
        await fixture.ViewModel.RetryCommand.ExecuteAsync(missing);
        Assert.True(missing.IsFailed);
        Assert.False(missing.CanChangeOutputFolder);
    });

    /// <summary>网络位置很慢时，检查输出文件夹期间可以停止；期间换了文件夹，正在检查的任务仍写到原来的。</summary>
    [Fact]
    public Task SlowOutputFoldersDoNotBlockStopping() => RunAsync(async _ =>
    {
        using var fixture = new Fixture();
        using var gate = new ManualResetEventSlim();
        var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.CheckOutputFolder = _ =>
        {
            checking.TrySetResult();
            gate.Wait();
        };
        var task = (await fixture.AddAsync("a.ts"))[0];
        var run = fixture.ViewModel.StartCommand.ExecuteAsync(null);
        await checking.Task;
        fixture.ViewModel.StopCommand.Execute(null);
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(TranscodeTaskState.Waiting, task.State);
        Assert.Empty(fixture.Requests);

        checking = new(TaskCreationOptions.RunContinuationsAsynchronously);
        run = fixture.ViewModel.StartCommand.ExecuteAsync(null);
        await checking.Task;
        fixture.ViewModel.Settings.SetOutputFolder(Directory.CreateDirectory(Path.Combine(fixture.Folder, "other")).FullName);
        gate.Set();
        await run;
        Assert.True(task.IsCompleted, task.ErrorDetails);
        Assert.Equal(fixture.Folder, Path.GetDirectoryName(fixture.Requests[0].OutputPath));
    });

    /// <summary>其他任务还在试转时重试失败的任务，排到这一轮的最后。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task FailedTrialsRejoinTheRunningQueue(bool changesFolder) => RunAsync(async _ =>
    {
        using var fixture = new Fixture();
        var (started, gate) = (new TaskCompletionSource(), new TaskCompletionSource());
        fixture.Export = async (request, progress, token) =>
        {
            started.TrySetResult();
            await gate.Task;
            return (await Fixture.WriteAsync(request, progress, token)) with { EncodedSeconds = 10 };
        };
        var checks = 0;
        fixture.CheckOutputFolder = folder =>
        {
            if (Interlocked.Increment(ref checks) == 1)
                throw new TranscodeOutputFolderException(folder);
        };
        var tasks = await fixture.AddAsync("a.ts", "b.ts");
        var run = fixture.ViewModel.TryCommand.ExecuteAsync(null);
        await started.Task;
        Assert.True(tasks[0].CanChangeOutputFolder);
        fixture.PickedFolder = Directory.CreateDirectory(Path.Combine(fixture.Folder, "other")).FullName;
        await (changesFolder ? fixture.ViewModel.ChangeOutputFolderCommand : fixture.ViewModel.RetryCommand).ExecuteAsync(tasks[0]);
        gate.SetResult();
        await run;
        Assert.Equal(new[] { "b_trial.mkv", "a_trial.mkv" }, fixture.Requests.Select(request => Path.GetFileName(request.OutputPath)));
        Assert.All(tasks, task => Assert.NotNull(task.Trial));
    });

    private static bool CanWrite(DirectoryInfo directory)
    {
        try
        {
            MediaFileUtil.EnsureDirectoryIsWritable(directory.FullName);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>去掉文件夹的写入权限，返回恢复的方法。</summary>
    private static Action DenyWriting(DirectoryInfo directory)
    {
        if (!OperatingSystem.IsWindows())
        {
            var mode = directory.UnixFileMode;
            directory.UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserExecute;
            return () =>
            {
                if (!OperatingSystem.IsWindows())
                    directory.UnixFileMode = mode;
            };
        }
        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!,
            FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories, AccessControlType.Deny);
        var access = directory.GetAccessControl();
        access.AddAccessRule(rule);
        directory.SetAccessControl(access);
        return () =>
        {
            if (!OperatingSystem.IsWindows())
                return;
            access.RemoveAccessRule(rule);
            directory.SetAccessControl(access);
        };
    }

    /// <summary>试转失败后重试仍是试转；停止后回到等待，没有轮到的任务不受影响。</summary>
    [Fact]
    public Task FailedOrStoppedTrialsDoNotStartTheWholeTranscode() => RunAsync(async _ =>
    {
        using var fixture = new Fixture(new() { LastSettings = new() { Encoder = TranscodeVideoEncoder.Nvidia } });
        await fixture.ViewModel.DetectEncodersAsync();
        fixture.Export = (_, _, _) => Task.FromException<MediaMuxResult>(new TranscodeException(TranscodeError.HardwareEncoderFailed, "x"));
        var tasks = await fixture.AddAsync("a.ts", "b.ts");
        fixture.ViewModel.SelectedTasks.Remove(tasks[1]);
        await fixture.ViewModel.TryCommand.ExecuteAsync(null);
        Assert.True(tasks[0].IsFailed);
        await fixture.ViewModel.RetryCommand.ExecuteAsync(tasks[0]);
        Assert.True(tasks[0].IsFailed);
        fixture.Export = async (request, progress, token) => (await Fixture.WriteAsync(request, progress, token)) with { EncodedSeconds = 10 };
        Assert.True(tasks[0].CanRetryWithSoftware);
        await fixture.ViewModel.RetryWithSoftwareCommand.ExecuteAsync(tasks[0]);
        Assert.NotNull(tasks[0].Trial);
        Assert.Equal(3, fixture.Requests.Count);
        Assert.All(fixture.Requests, request => Assert.NotNull(request.SampleSeconds));
        Assert.Equal(TranscodeTaskState.Waiting, tasks[1].State);

        var started = new TaskCompletionSource();
        fixture.Export = async (_, _, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        };
        fixture.ViewModel.SelectedTasks.Add(tasks[1]);
        var run = fixture.ViewModel.TryCommand.ExecuteAsync(null);
        await started.Task;
        Assert.False(fixture.ViewModel.TryCommand.CanExecute(null));
        Assert.StartsWith("Trial 1/2", fixture.ViewModel.ProgressSummary);
        fixture.ViewModel.StopCommand.Execute(null);
        await run;
        Assert.Equal("Trial stopped.", fixture.ViewModel.StatusText);
        Assert.All(tasks, task => Assert.Equal(TranscodeTaskState.Waiting, task.State));
        Assert.Equal(4, fixture.Requests.Count);
    });

    /// <summary>不能转码的设置不能试转；不知道时长时只有结果，没有估算；多条视频时只试转一条。</summary>
    [Fact]
    public Task TrialsWithoutEnoughInformationHaveNoEstimate() => RunAsync(async _ =>
    {
        using var fixture = new Fixture();
        fixture.Export = async (request, progress, token) => (await Fixture.WriteAsync(request, progress, token)) with { EncodedSeconds = 10 };
        var stream = TranscodePlanTests.Stream(0, AVMediaType.AVMEDIA_TYPE_VIDEO, AVCodecID.AV_CODEC_ID_H264, "mp4", "mkv", "ts") with { Video = Hd };
        fixture.Probe = path => TranscodePlanTests.Source(path, stream) with { Duration = 0 };
        var unknown = (await fixture.AddAsync("a.ts"))[0];
        await fixture.ViewModel.TryCommand.ExecuteAsync(null);
        Assert.NotNull(unknown.Trial);
        Assert.Null(unknown.Trial.EstimatedBytes);
        Assert.EndsWith("trial completed", unknown.StatusText);

        fixture.Probe = path => TranscodePlanTests.Source(path, stream, stream with { Index = 1 });
        var several = (await fixture.AddAsync("b.ts"))[0];
        foreach (var track in several.Tracks)
            track.IsIncluded = true;
        await fixture.ViewModel.TryCommand.ExecuteAsync(null);
        Assert.Single(fixture.Requests[^1].Tracks);
        Assert.Null(several.Trial!.EstimatedBytes);

        fixture.Probe = path => TranscodePlanTests.Source(path, stream with { Video = Hd with { BitDepth = 10, IsHdr = true } });
        var hdr = (await fixture.AddAsync("c.ts"))[0];
        Assert.True(fixture.ViewModel.TryCommand.CanExecute(null));
        hdr.Settings = hdr.Settings with { VideoCodec = TranscodeVideoCodec.H264 };
        fixture.ViewModel.SelectedTasks.Clear();
        fixture.ViewModel.SelectedTasks.Add(hdr);
        Assert.False(fixture.ViewModel.TryCommand.CanExecute(null));
    });

    /// <summary>平均码率或试转得到的大小超过剩余空间时先询问；按画质编码又没有试转时不提示。</summary>
    [Fact]
    public Task KnownSizesAreComparedWithTheFreeSpace() => RunAsync(async _ =>
    {
        using var fixture = new Fixture(new() { LastSettings = new() { ConstantQuality = null, BitrateKbps = 8000 } }) { FreeSpace = 60_000_000 };
        var tasks = await fixture.AddAsync("a.ts");
        await fixture.ViewModel.StartCommand.ExecuteAsync(null);
        Assert.Empty(fixture.Requests);
        Assert.Single(fixture.Warnings);
        Assert.Equal(TranscodeTaskState.Waiting, tasks[0].State);
        fixture.ContinueWithoutSpace();
        await fixture.ViewModel.StartCommand.ExecuteAsync(null);
        Assert.True(tasks[0].IsCompleted, tasks[0].ErrorDetails);
        Assert.Equal(2, fixture.Warnings.Count);

        fixture.FreeSpace = 0;
        var quality = (await fixture.AddAsync("b.ts"))[0];
        quality.Settings = quality.Settings with { BitrateKbps = null };
        await fixture.ViewModel.TryCommand.ExecuteAsync(null);
        Assert.Equal(2, fixture.Warnings.Count);
        fixture.Export = async (request, progress, token) => (await Fixture.WriteAsync(request, progress, token)) with { EncodedSeconds = 10 };
        await fixture.ViewModel.TryCommand.ExecuteAsync(null);
        Assert.NotNull(quality.Trial!.EstimatedBytes);
        await fixture.ViewModel.StartCommand.ExecuteAsync(null);
        Assert.Equal(3, fixture.Warnings.Count);
    });

    /// <summary>片段任务以片段名命名，转码时带上各段的起止；同一个文件只读取一次，超过上限的不加入。</summary>
    [Fact]
    public Task ClipsKeepTheirNamesAndRanges() => RunAsync(async _ =>
    {
        using var fixture = new Fixture(new() { LastSettings = new() { Container = "mp4", ConstantQuality = null, BitrateKbps = 8000 } });
        var source = fixture.CreateFile("a.ts");
        var reads = 0;
        var probe = fixture.Probe;
        fixture.Probe = path =>
        {
            reads++;
            return probe(path);
        };
        Assert.Equal(3, fixture.ViewModel.AddClips(source, [Clip("opening", (10, 15.5)), Clip("a_merged", (0, 10), (20, 50)), Clip("tail", (40, null))]));
        Assert.Equal(1, reads);
        var tasks = fixture.ViewModel.Tasks.ToArray();
        Assert.Equal(["opening", "a_merged", "tail"], tasks.Select(task => task.Name));
        Assert.Equal([5.5, 40, 20], tasks.Select(task => task.Duration));
        Assert.StartsWith("00:00:10", tasks[0].SourceText);
        Assert.DoesNotContain("1000", tasks[0].SourceText);
        await fixture.ViewModel.StartCommand.ExecuteAsync(null);
        Assert.Equal(["opening.mp4", "a_merged.mp4", "tail.mp4"], fixture.Requests.Select(request => Path.GetFileName(request.OutputPath)));
        Assert.Equal([new MediaMuxRange(0, 900000, false, 100), new(1800000, 4500000, false, 100)], fixture.Requests[1].Ranges);
        Assert.Null(fixture.Requests[2].Ranges.Single().EndPts);

        await fixture.ViewModel.AddPathsAsync(Enumerable.Range(0, TranscoderWindowViewModel.MaximumTasks - 4)
            .Select(index => Path.Combine(fixture.Folder, $"{index}.ts")));
        Assert.Equal(1, fixture.ViewModel.AddClips(source, [Clip("last", (0, 1)), Clip("over", (0, 1))]));
        Assert.Equal(0, fixture.ViewModel.AddClips(source, [Clip("more", (0, 1))]));
        Assert.Equal("last", fixture.ViewModel.Tasks[^1].Name);
        Assert.Contains(TranscoderWindowViewModel.MaximumTasks.ToString(), fixture.ViewModel.StatusText);
    });

    /// <summary>网页端只能写账号的导出文件夹，也不能打开服务器上的文件；试转只给出估算，不留下文件。</summary>
    [Fact]
    public Task RemoteTrialsOnlyGiveTheEstimate() => RunAsync(async _ =>
    {
        using var fixture = new Fixture();
        fixture.Export = async (request, progress, token) =>
        {
            MediaFileAccess.Current.DemandOutput(request.OutputPath);
            return (await Fixture.WriteAsync(request, progress, token)) with { EncodedSeconds = 10 };
        };
        var tasks = await fixture.AddAsync("a.ts");
        var current = typeof(WebUiSession).GetProperty(nameof(WebUiSession.Current))!;
        var previous = WebUiSession.Current;
        var access = MediaFileAccess.Current;
        try
        {
            var workspace = new MediaWorkspace(fixture.Folder, fixture.Folder);
            current.SetValue(null, new WebUiSession(workspace, 0, null, false));
            MediaFileAccess.ConfigureForProcess(new MediaFileAccess(workspace, error => error.ToString()));
            var files = Directory.GetFiles(fixture.Folder);
            await fixture.ViewModel.TryCommand.ExecuteAsync(null);
            Assert.True(tasks[0].Trial is not null, tasks[0].ErrorDetails);
            Assert.NotNull(tasks[0].Trial!.EstimatedBytes);
            Assert.False(tasks[0].CanOpenTrial);
            Assert.Equal(files, Directory.GetFiles(fixture.Folder));
        }
        finally
        {
            current.SetValue(null, previous);
            MediaFileAccess.ConfigureForProcess(access);
        }
    });

    private static async Task RunAsync(Func<LocalizationService, Task> test)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            locale.SwitchLanguage("en-US");
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            await test(locale);
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public Task FilesRunInOrderAndNeverReplaceExistingOnes() => RunAsync(async _ =>
    {
        using var fixture = new Fixture(new() { LastSettings = new() { Container = "mp4" } });
        fixture.CreateFile("a.mp4");
        var tasks = await fixture.AddAsync("a.ts", "b.mp4", "c.ts");
        Assert.All(tasks, task => Assert.Equal(TranscodeTaskState.Waiting, task.State));
        Assert.Equal(tasks, fixture.ViewModel.SelectedTasks);

        await fixture.ViewModel.StartCommand.ExecuteAsync(null);

        Assert.All(tasks, task => Assert.Equal(TranscodeTaskState.Completed, task.State));
        Assert.Equal(new[] { "a_2.mp4", "b_2.mp4", "c.mp4" }, fixture.Requests.Select(request => Path.GetFileName(request.OutputPath)));
        Assert.Equal("source", File.ReadAllText(Path.Combine(fixture.Folder, "a.mp4")));
        Assert.Equal("source", File.ReadAllText(Path.Combine(fixture.Folder, "b.mp4")));
        Assert.False(fixture.ViewModel.IsRunning);
        Assert.False(fixture.ViewModel.StartCommand.CanExecute(null));

        // 再转一次先回到等待，不会立即开始。
        await fixture.ViewModel.RetryCommand.ExecuteAsync(tasks[2]);
        Assert.Equal(TranscodeTaskState.Waiting, tasks[2].State);
        Assert.Equal(3, fixture.Requests.Count);
    });

    [Fact]
    public Task StoppingReturnsTheCurrentTaskToTheQueueAndKeepsFinishedOnes() => RunAsync(async _ =>
    {
        using var fixture = new Fixture();
        var started = new TaskCompletionSource();
        fixture.Export = async (request, progress, token) =>
        {
            if (fixture.Requests.Count == 1)
                return await Fixture.WriteAsync(request, progress, token);
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        };
        var tasks = await fixture.AddAsync("a.ts", "b.ts", "c.ts");
        var run = fixture.ViewModel.StartCommand.ExecuteAsync(null);
        await started.Task;
        Assert.Equal(TranscodeTaskState.Running, tasks[1].State);
        Assert.False(tasks[1].CanEdit);

        // 运行中可以移除、调整等待中的任务，当前任务不会被移除。
        fixture.ViewModel.SelectedTasks.Clear();
        fixture.ViewModel.SelectedTasks.Add(tasks[1]);
        Assert.False(fixture.ViewModel.RemoveCommand.CanExecute(null));
        fixture.ViewModel.SelectedTasks.Add(tasks[2]);
        fixture.ViewModel.RemoveCommand.Execute(null);
        Assert.Equal(tasks[..2], fixture.ViewModel.Tasks);

        fixture.ViewModel.StopCommand.Execute(null);
        await run;
        Assert.Equal(TranscodeTaskState.Completed, tasks[0].State);
        Assert.Equal(TranscodeTaskState.Waiting, tasks[1].State);
        Assert.Equal(0, tasks[1].Percent);
        Assert.True(fixture.ViewModel.StartCommand.CanExecute(null));
    });

    [Fact]
    public Task FailuresDoNotStopTheQueueAndCanBeRetriedInSoftware() => RunAsync(async _ =>
    {
        using var fixture = new Fixture();
        await fixture.ViewModel.DetectEncodersAsync();
        var tasks = await fixture.AddAsync("a.ts", "b.ts", "c.ts");
        tasks[0].Settings = tasks[0].Settings with { Encoder = TranscodeVideoEncoder.Nvidia };
        // 检测到的显卡不支持 AV1，开始前就能知道。
        tasks[1].Settings = tasks[1].Settings with { Encoder = TranscodeVideoEncoder.Nvidia, VideoCodec = TranscodeVideoCodec.Av1 };
        Assert.True(tasks[1].HasProblem);
        fixture.Export = (request, progress, token) => ((VideoTranscodeSettings)request.Tracks[0].Transcode!).Encoder == TranscodeVideoEncoder.Nvidia
            ? throw new TranscodeException(TranscodeError.HardwareEncoderFailed, "details") : Fixture.WriteAsync(request, progress, token);
        await fixture.ViewModel.StartCommand.ExecuteAsync(null);

        Assert.Equal(new[] { TranscodeTaskState.Failed, TranscodeTaskState.Failed, TranscodeTaskState.Completed }, tasks.Select(task => task.State));
        Assert.Equal(2, fixture.Requests.Count);
        Assert.True(tasks[0].CanRetryWithSoftware && tasks[1].CanRetryWithSoftware);
        Assert.Equal(LocalizationManager.Instance.String_Transcoder_Error_HardwareEncoder, tasks[0].StatusText);
        Assert.Contains("details", tasks[0].ErrorDetails);

        await fixture.ViewModel.RetryWithSoftwareCommand.ExecuteAsync(tasks[0]);
        Assert.Equal(TranscodeTaskState.Completed, tasks[0].State);
        Assert.Equal(TranscodeVideoEncoder.Software, tasks[0].Settings.Encoder);
        Assert.Empty(tasks[0].ErrorDetails);

        // 改过设置的失败任务回到等待。
        tasks[1].Settings = tasks[1].Settings with { Encoder = TranscodeVideoEncoder.Automatic };
        Assert.Equal(TranscodeTaskState.Waiting, tasks[1].State);
        Assert.False(tasks[1].HasProblem);
    });

    [Fact]
    public Task UnreadableFilesAndFilesWithoutVideoFailWithAReason() => RunAsync(async _ =>
    {
        using var fixture = new Fixture();
        var valid = fixture.Probe;
        fixture.Probe = path => Path.GetFileName(path) == "a.ts" ? throw new InvalidDataException("bad file")
            : TranscodePlanTests.Source(path, TranscodePlanTests.Stream(0, AVMediaType.AVMEDIA_TYPE_AUDIO, AVCodecID.AV_CODEC_ID_AAC, "mp4"));
        var tasks = await fixture.AddAsync("a.ts", "b.m4a");
        Assert.All(tasks, task => Assert.Equal(TranscodeTaskState.Failed, task.State));
        Assert.Equal("bad file", tasks[0].StatusText);
        Assert.Equal(LocalizationManager.Instance.String_Transcoder_Problem_NoVideo, tasks[1].StatusText);
        Assert.False(fixture.ViewModel.StartCommand.CanExecute(null));

        fixture.Probe = valid;
        await fixture.ViewModel.RetryCommand.ExecuteAsync(tasks[0]);
        Assert.Equal(TranscodeTaskState.Completed, tasks[0].State);
    });

    [Fact]
    public Task PausingHoldsTheWorkerAndStoppingEndsThePause() => RunAsync(async _ =>
    {
        using var fixture = new Fixture();
        var reports = 0;
        var paused = new TaskCompletionSource();
        fixture.Export = (request, progress, token) => Task.Run(async () =>
        {
            for (var percent = 1; percent < 100; percent++)
            {
                if (percent == 10)
                {
                    await paused.Task.WaitAsync(token);
                    Volatile.Write(ref reports, percent);
                }
                progress!.Report(new MediaMuxProgress(percent, 0, 0));
                Volatile.Write(ref reports, percent + 1);
            }
            return await Fixture.WriteAsync(request, progress, token);
        }, token);
        var task = (await fixture.AddAsync("a.ts"))[0];
        var run = fixture.ViewModel.StartCommand.ExecuteAsync(null);
        fixture.ViewModel.TogglePauseCommand.Execute(null);
        paused.SetResult();
        Assert.True(fixture.ViewModel.IsPaused);
        await Task.Delay(200);
        Assert.InRange(Volatile.Read(ref reports), 0, 10);
        Assert.Equal(TranscodeTaskState.Running, task.State);
        Assert.StartsWith(LocalizationManager.Instance.String_Transcoder_Status_Paused, task.StatusText);

        fixture.ViewModel.StopCommand.Execute(null);
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(TranscodeTaskState.Waiting, task.State);
        Assert.False(fixture.ViewModel.IsPaused);

        // 停止后再开始不会停留在暂停状态。
        await fixture.ViewModel.StartCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(TranscodeTaskState.Completed, task.State);
    });

    [Fact]
    public Task EditingSeveralTasksOnlyChangesTheOptionThatWasPicked() => RunAsync(async _ =>
    {
        using var fixture = new Fixture();
        await fixture.ViewModel.DetectEncodersAsync();
        var tasks = await fixture.AddAsync("a.ts", "b.ts");
        var settings = fixture.ViewModel.Settings;
        tasks[0].Settings = tasks[0].Settings with { Container = "ts", MaximumHeight = 720 };
        settings.Refresh();
        Assert.Null(settings.Container.Selected);
        Assert.Null(settings.MaximumHeight.Selected);
        Assert.Equal(TranscodeVideoCodec.Hevc, settings.VideoCodec.Selected?.Value);
        Assert.Null(settings.Preset.Selected);

        settings.Quality.Selected = settings.Quality.Choices.Single(choice => choice.Value == TranscodeQuality.Highest);
        Assert.All(tasks, task => Assert.Equal(TranscodeQuality.Highest, task.Settings.Quality));
        Assert.Equal("ts", tasks[0].Settings.Container);
        Assert.Equal("mkv", tasks[1].Settings.Container);
        Assert.Equal(720, tasks[0].Settings.MaximumHeight);
        Assert.Null(tasks[1].Settings.MaximumHeight);

        // AV1 不能写入 TS，只影响原来选了 TS 的任务。
        settings.VideoCodec.Selected = settings.VideoCodec.Choices.Single(choice => choice.Value == TranscodeVideoCodec.Av1);
        Assert.All(tasks, task => Assert.Equal("mkv", task.Settings.Container));
        Assert.DoesNotContain(settings.Container.Choices, choice => choice.Value == "ts");

        // 新任务沿用上次的设置。
        var added = (await fixture.AddAsync("c.ts"))[0];
        Assert.Equal(tasks[1].Settings, added.Settings);
        Assert.Equal(added.Settings, fixture.Preferences.LastSettings);
    });

    [Fact]
    public Task EncodersAreNamedByGpuAndExperimentalOnesAreMarked() => RunAsync(async _ =>
    {
        using var fixture = new Fixture();
        await fixture.AddAsync("a.ts");
        var settings = fixture.ViewModel.Settings;
        Assert.Equal(new[] { TranscodeVideoEncoder.Automatic, TranscodeVideoEncoder.Software }, settings.Encoder.Choices.Select(choice => choice.Value));
        Assert.Equal(LocalizationManager.Instance.String_Transcoder_Encoder_Detecting, settings.EncoderHint);

        await fixture.ViewModel.DetectEncodersAsync();
        Assert.Equal(new[] { "Automatic (NVIDIA GPU)", "NVIDIA GPU", "AMD GPU · experimental", "Software" },
            settings.Encoder.Choices.Select(choice => choice.Text));
        Assert.Empty(settings.EncoderHint);
        settings.Encoder.Selected = settings.Encoder.Choices.Single(choice => choice.Value == TranscodeVideoEncoder.Amd);
        Assert.Equal(LocalizationManager.Instance.String_Transcoder_Encoder_ExperimentalHint, settings.EncoderHint);

        // 换成这块显卡不支持的编码时改回自动。
        settings.VideoCodec.Selected = settings.VideoCodec.Choices.Single(choice => choice.Value == TranscodeVideoCodec.H264);
        Assert.Equal(TranscodeVideoEncoder.Automatic, fixture.ViewModel.Tasks[0].Settings.Encoder);
        Assert.Equal(new[] { "Automatic (NVIDIA GPU)", "NVIDIA GPU", "Software" }, settings.Encoder.Choices.Select(choice => choice.Text));
    });

    [Fact]
    public Task TheQualityValueHintFollowsTheEncoder() => RunAsync(async _ =>
    {
        using var fixture = new Fixture { Detected = [new(TranscodeVideoEncoder.Apple, TranscodeVideoCodec.Hevc, false)] };
        await fixture.ViewModel.DetectEncodersAsync();
        await fixture.AddAsync("a.ts");
        await fixture.AddAsync("b.ts");
        var (strings, settings, tasks) = (LocalizationManager.Instance, fixture.ViewModel.Settings, fixture.ViewModel.Tasks);
        void Select(params TranscodeTaskItem[] items)
        {
            fixture.ViewModel.SelectedTasks.Clear();
            foreach (var item in items)
                fixture.ViewModel.SelectedTasks.Add(item);
        }

        Select(tasks[0]);
        Assert.Equal(new[] { "Automatic (Apple silicon)", "Apple silicon", "Software" }, settings.Encoder.Choices.Select(choice => choice.Text));
        settings.RateControl.Selected = settings.RateControl.Choices.Single(choice => choice.Value == TranscodeRateControl.ConstantQuality);
        Assert.Equal("Automatic (Software)", settings.Encoder.Choices[0].Text);
        Assert.Equal(strings.String_Transcoder_Quality_ValueHint, settings.ConstantQualityHint);
        settings.Encoder.Selected = settings.Encoder.Choices.Single(choice => choice.Value == TranscodeVideoEncoder.Apple);
        Assert.Equal((strings.String_Transcoder_Quality_HigherValueHint, 71m, 100m),
            (settings.ConstantQualityHint, settings.ConstantQuality!.Value, settings.ConstantQualityMaximum));

        Select(tasks[1]);
        settings.RateControl.Selected = settings.RateControl.Choices.Single(choice => choice.Value == TranscodeRateControl.ConstantQuality);
        settings.Encoder.Selected = settings.Encoder.Choices.Single(choice => choice.Value == TranscodeVideoEncoder.Software);
        Select(tasks[0], tasks[1]);
        Assert.Equal((strings.String_Transcoder_Quality_MixedValueHint, 51m), (settings.ConstantQualityHint, settings.ConstantQualityMaximum));
    });

    [Theory]
    [InlineData(8, true, TranscodeVideoCodec.Hevc, TranscodeVideoEncoder.Automatic, "")]
    [InlineData(8, true, TranscodeVideoCodec.Hevc, TranscodeVideoEncoder.Nvidia, "")]
    [InlineData(8, true, TranscodeVideoCodec.Av1, TranscodeVideoEncoder.Automatic, "Drops")]
    [InlineData(8, false, TranscodeVideoCodec.H264, TranscodeVideoEncoder.Automatic, "Drops")]
    [InlineData(7, true, TranscodeVideoCodec.Hevc, TranscodeVideoEncoder.Software, "CannotKeep")]
    [InlineData(null, true, TranscodeVideoCodec.Av1, TranscodeVideoEncoder.Software, "DynamicHdr")]
    [InlineData(null, true, TranscodeVideoCodec.Hevc, TranscodeVideoEncoder.Nvidia, "")]
    public Task LostHdrInformationIsMentioned(int? profile, bool hdr, TranscodeVideoCodec codec, TranscodeVideoEncoder encoder, string expected) => RunAsync(async _ =>
    {
        using var fixture = new Fixture(new() { LastSettings = new() { VideoCodec = codec, Encoder = encoder } });
        fixture.Probe = path => TranscodePlanTests.Source(path,
            TranscodePlanTests.Stream(0, AVMediaType.AVMEDIA_TYPE_VIDEO, AVCodecID.AV_CODEC_ID_HEVC, "mp4", "mkv", "ts") with { Video = new(3840, 2160, false, 10, hdr, profile, false) });
        await fixture.ViewModel.DetectEncodersAsync();
        Assert.False((await fixture.AddAsync("a.mp4"))[0].HasProblem);
        var strings = LocalizationManager.Instance;
        Assert.Equal(expected switch
        {
            "Drops" => strings.String_Transcoder_Encoder_DropsDolbyVision,
            "CannotKeep" => strings.String_Transcoder_Encoder_CannotKeepDolbyVision,
            "DynamicHdr" => strings.String_Transcoder_Encoder_DropsDynamicHdr,
            _ => ""
        }, fixture.ViewModel.Settings.EncoderHint);
    });

    [Fact]
    public Task TheTwoPassesShareTheProgressBar() => RunAsync(async _ =>
    {
        using var fixture = new Fixture();
        var seen = new List<(double Percent, string Status)>();
        fixture.Export = (request, progress, token) => Task.Run(async () =>
        {
            foreach (var (percent, first) in ((double, bool)[])[(0, true), (80, true), (0, false), (50, false)])
                progress!.Report(new(percent, 0, 0, first));
            return await Fixture.WriteAsync(request, progress, token);
        }, token);
        var task = (await fixture.AddAsync("a.ts"))[0];
        task.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(TranscodeTaskItem.StatusText) && task.IsRunning)
                seen.Add((task.Percent, task.StatusText));
        };
        await fixture.ViewModel.StartCommand.ExecuteAsync(null);
        Assert.Contains(seen, item => item.Percent == 40 && item.Status.StartsWith(string.Format(LocalizationManager.Instance.String_Transcoder_Status_Pass, 1)));
        Assert.Contains(seen, item => item.Percent == 75 && item.Status.StartsWith(string.Format(LocalizationManager.Instance.String_Transcoder_Status_Pass, 2)));
    });

    [Fact]
    public Task EncodingOptionsFollowTheRateControlAndEncoder() => RunAsync(async _ =>
    {
        using var fixture = new Fixture();
        await fixture.ViewModel.DetectEncodersAsync();
        var task = (await fixture.AddAsync("a.ts"))[0];
        var settings = fixture.ViewModel.Settings;
        void Pick<T>(TranscodeOption<T> option, T value) =>
            option.Selected = option.Choices.Single(choice => EqualityComparer<T>.Default.Equals(choice.Value, value));

        Pick(settings.Encoder, TranscodeVideoEncoder.Software);
        Assert.False(settings.CanUseTwoPass);
        Pick(settings.RateControl, TranscodeRateControl.Bitrate);
        Assert.True(settings.CanUseTwoPass);
        Assert.NotEmpty(settings.BitrateHint);
        Pick(settings.TwoPass, true);
        Pick(settings.LimitsBitrate, true);
        Assert.True(settings.UsesMaximumBitrate);
        Assert.Equal(16000, settings.MaximumBitrateKbps);
        settings.MaximumBitrateKbps = 12000;
        Pick(settings.BitDepth, TranscodeBitDepth.Ten);
        Pick(settings.Tune, TranscodeTune.Grain);
        Pick(settings.FrameRate, 25d);
        Pick(settings.KeyFrameSeconds, 2);
        Assert.Equal((true, 12000, TranscodeBitDepth.Ten, TranscodeTune.Grain, 25d, 2), (task.Settings.TwoPass, task.Settings.MaximumBitrateKbps,
            task.Settings.BitDepth, task.Settings.Tune, task.Settings.FrameRate, task.Settings.KeyFrameSeconds));
        Assert.Contains("medium", settings.Speed.Selected!.Text);

        // 平均码率超过上限时，上限随之提高；改回按画质编码后不再编码两遍。
        settings.BitrateKbps = 15000;
        Assert.Equal(15000, settings.MaximumBitrateKbps);
        Pick(settings.RateControl, TranscodeRateControl.Quality);
        Assert.False(task.Settings.TwoPass);
        // AV1 的软件编码没有内容优化，也不能限制码率。
        Pick(settings.VideoCodec, TranscodeVideoCodec.Av1);
        Assert.False(settings.CanTune || settings.CanLimitBitrate || settings.UsesMaximumBitrate);
        Assert.Equal((null, TranscodeTune.None), (task.Settings.MaximumBitrateKbps, task.Settings.Tune));

        Assert.False(settings.ConvertsAudio);
        Pick(settings.AudioCodec, AudioOutputCodec.Aac);
        Pick(settings.AudioBitrate, 256);
        Assert.True(settings.UsesAudioBitrate);
        Pick(settings.AudioCodec, AudioOutputCodec.Flac);
        Assert.True(settings.ConvertsAudio);
        Assert.False(settings.UsesAudioBitrate);
        Assert.Null(task.Settings.AudioBitrateKbps);
    });

    [Fact]
    public Task TypedBitratesAreNotChangedWhileTyping() => RunAsync(async _ =>
    {
        using var fixture = new Fixture();
        await fixture.ViewModel.DetectEncodersAsync();
        var task = (await fixture.AddAsync("a.ts"))[0];
        var settings = fixture.ViewModel.Settings;
        settings.Encoder.Selected = settings.Encoder.Choices.Single(choice => choice.Value == TranscodeVideoEncoder.Nvidia);
        settings.LimitsBitrate.Selected = settings.LimitsBitrate.Choices.Single(choice => choice.Value);
        var window = new TranscoderWindow { DataContext = fixture.ViewModel };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        // NVIDIA 按画质编码时，最大码率不低于 2000。
        Type("MaximumBitrateBox", "3500");
        Assert.Equal(3500, task.Settings.MaximumBitrateKbps);
        Type("MaximumBitrateBox", "500");
        Assert.Equal(2000, task.Settings.MaximumBitrateKbps);
        Assert.Equal(2000, settings.MaximumBitrateKbps);

        settings.RateControl.Selected = settings.RateControl.Choices.Single(choice => choice.Value == TranscodeRateControl.Bitrate);
        Type("BitrateBox", "12500");
        Assert.Equal((12500, 12500), (task.Settings.BitrateKbps, task.Settings.MaximumBitrateKbps));
        Type("MaximumBitrateBox", "15000");
        Type("BitrateBox", "9000");
        Assert.Equal((9000, 15000), (task.Settings.BitrateKbps, task.Settings.MaximumBitrateKbps));
        Type("BitrateBox", "50");
        Assert.Equal(100, task.Settings.BitrateKbps);
        window.Close();

        void Type(string name, string text)
        {
            Dispatcher.UIThread.RunJobs();
            var box = window.FindControl<NumericUpDown>(name)!;
            var input = box.GetVisualDescendants().OfType<TextBox>().First();
            input.Focus();
            input.SelectAll();
            foreach (var character in text)
            {
                window.KeyTextInput(character.ToString());
                Dispatcher.UIThread.RunJobs();
            }
            Assert.Equal(text, input.Text);
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Dispatcher.UIThread.RunJobs();
        }
    });

    [Fact]
    public Task PresetsAreSavedAppliedAndDeleted() => RunAsync(async _ =>
    {
        using var fixture = new Fixture();
        var task = (await fixture.AddAsync("a.ts"))[0];
        var settings = fixture.ViewModel.Settings;
        settings.Preset.Selected = settings.Preset.Choices[0];
        Assert.Equal(TranscodeVideoCodec.H264, task.Settings.VideoCodec);
        Assert.Equal("mp4", task.Settings.Container);
        Assert.False(settings.CanDeletePreset);

        settings.RateControl.Selected = settings.RateControl.Choices.Single(choice => choice.Value == TranscodeRateControl.Bitrate);
        settings.BitrateKbps = 5000;
        Assert.Equal(5000, task.Settings.BitrateKbps);
        Assert.Null(settings.Preset.Selected);
        settings.SavePresetCommand.Execute(null);
        settings.NewPresetName = settings.Preset.Choices[0].Text;
        Assert.False(settings.ConfirmPresetCommand.CanExecute(null));
        settings.NewPresetName = " Mine ";
        settings.ConfirmPresetCommand.Execute(null);
        Assert.Equal("Mine", settings.Preset.Selected?.Text);
        Assert.Equal("Mine", Assert.Single(fixture.Preferences.Presets).Name);

        settings.Preset.Selected = settings.Preset.Choices[1];
        Assert.Null(task.Settings.BitrateKbps);
        settings.Preset.Selected = settings.Preset.Choices.Single(choice => choice.Text == "Mine");
        Assert.Equal(5000, task.Settings.BitrateKbps);
        Assert.True(settings.CanDeletePreset);
        settings.DeletePresetCommand.Execute(null);
        Assert.Empty(fixture.Preferences.Presets);
        Assert.Equal(5000, task.Settings.BitrateKbps);

        // 与内置预设的设置相同，仍然可以选中并删除。
        settings.Preset.Selected = settings.Preset.Choices[1];
        settings.SavePresetCommand.Execute(null);
        settings.NewPresetName = "Same";
        settings.ConfirmPresetCommand.Execute(null);
        Assert.Equal("Same", settings.Preset.Selected?.Text);
        Assert.True(settings.CanDeletePreset);
        settings.DeletePresetCommand.Execute(null);
        Assert.Equal(settings.Preset.Choices[1], settings.Preset.Selected);
    });

    [Fact]
    public void RemainingTimeRestartsWhenEncodingStartsOver()
    {
        var estimate = default(TranscodeProgressEstimate).Update(1, TimeSpan.FromSeconds(1), 100);
        Assert.Null(estimate.Remaining);
        estimate = estimate.Update(50, TimeSpan.FromSeconds(10), 100);
        Assert.Equal(TimeSpan.FromSeconds(10), estimate.Remaining);
        Assert.Equal(5, estimate.Speed, 3);
        estimate = estimate.Update(0, TimeSpan.FromSeconds(12), 100);
        Assert.Null(estimate.Remaining);
        estimate = estimate.Update(25, TimeSpan.FromSeconds(22), 100);
        Assert.Equal(TimeSpan.FromSeconds(30), estimate.Remaining);
        Assert.Equal(2.5, estimate.Speed, 3);
    }

    [Fact]
    public Task TheWindowEditsTasksWithoutLosingValues() => RunAsync(async locale =>
    {
        Avalonia.Application.Current!.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://TSCutterGUI/"))
        {
            Source = new Uri("avares://TSCutterGUI/Themes/StatusColors.axaml")
        });
        using var fixture = new Fixture(new() { LastSettings = new() { ConstantQuality = 20, MaximumHeight = 1080 } });
        var tasks = await fixture.AddAsync("a.ts", "b.ts");
        tasks[1].Settings = tasks[1].Settings with { Container = "mp4", BitrateKbps = 4000, ConstantQuality = null };
        var expected = tasks.Select(task => task.Settings).ToArray();
        var window = new TranscoderWindow { DataContext = fixture.ViewModel };
        try
        {
            window.Show();
            var list = window.FindControl<ListBox>("TaskList")!;
            // 反复切换选中的任务、语言和窗口宽度，设置都不能因为控件更新而改变。
            foreach (var selection in new[] { new[] { 0 }, new[] { 1 }, new[] { 0, 1 }, new[] { 1 }, new[] { 0 } })
            {
                list.SelectedItems!.Clear();
                foreach (var index in selection)
                    list.SelectedItems.Add(tasks[index]);
                locale.SwitchLanguage(locale.CurrentLanguageCode == "en-US" ? "zh-CN" : "en-US");
                window.Width = window.Width > 800 ? 500 : 1000;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.Equal(selection.Length, fixture.ViewModel.SelectedTasks.Count);
                Assert.Equal(expected, tasks.Select(task => task.Settings));
            }
            fixture.ViewModel.MoveDownCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(tasks[0], fixture.ViewModel.Tasks[1]);
            Assert.Equal(tasks[0], Assert.Single(fixture.ViewModel.SelectedTasks));

            Assert.True(list.ContainerFromIndex(1)!.Focus());
            window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(tasks[1], Assert.Single(fixture.ViewModel.Tasks));
            Assert.Equal(tasks[1], Assert.Single(fixture.ViewModel.SelectedTasks));
            Assert.Equal(expected[1], tasks[1].Settings);
            // 焦点移到剩下的一行，可以接着按键移除。
            window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(fixture.ViewModel.Tasks);
            Assert.False(fixture.ViewModel.Settings.HasTasks);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task DroppedFilesBecomeTasks() => RunAsync(async _ =>
    {
        using var fixture = new Fixture();
        var window = new TranscoderWindow { DataContext = fixture.ViewModel };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            using var data = new DataTransfer();
            foreach (var name in new[] { "a.ts", "b.ts" })
                data.Add(DataTransferItem.CreateFile(await window.StorageProvider.TryGetFileFromPathAsync(fixture.CreateFile(name))));
            window.DragDrop(new Point(300, 300), RawDragEventType.DragEnter, data, DragDropEffects.Copy);
            window.DragDrop(new Point(300, 300), RawDragEventType.Drop, data, DragDropEffects.Copy);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new[] { "a.ts", "b.ts" }, fixture.ViewModel.Tasks.Select(task => task.Name));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task TheListHasALimitAndAddingManyFilesStaysFast() => RunAsync(async _ =>
    {
        using var fixture = new Fixture();
        await fixture.ViewModel.DetectEncodersAsync();
        var time = System.Diagnostics.Stopwatch.StartNew();
        await fixture.ViewModel.AddPathsAsync(Enumerable.Range(0, TranscoderWindowViewModel.MaximumTasks + 5)
            .Select(index => Path.Combine(fixture.Folder, $"{index}.ts")));
        Assert.Equal(TranscoderWindowViewModel.MaximumTasks, fixture.ViewModel.Tasks.Count);
        Assert.Equal(TranscoderWindowViewModel.MaximumTasks, fixture.ViewModel.SelectedTasks.Count);
        Assert.Contains(TranscoderWindowViewModel.MaximumTasks.ToString(), fixture.ViewModel.StatusText);
        Assert.True(time.Elapsed < TimeSpan.FromSeconds(10), time.Elapsed.ToString());
    });

    [RemuxExportFact]
    public Task ARealFileIsTranscodedWithTheChosenSettings() => RunAsync(async _ =>
    {
        using var fixture = new Fixture();
        var viewModel = new TranscoderWindowViewModel(null!, new()
        {
            LastSettings = new() { Container = "mp4", VideoCodec = TranscodeVideoCodec.H264, Encoder = TranscodeVideoEncoder.Software, AudioCodec = AudioOutputCodec.Aac },
            OutputFolder = fixture.Folder
        }, _ => { }) { DetectAsync = _ => Task.FromResult<IReadOnlyList<HardwareEncoderSupport>>([]) };
        await viewModel.AddPathsAsync([Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "multi.mp4")]);
        var task = Assert.Single(viewModel.Tasks);
        Assert.Equal(TranscodeTaskState.Waiting, task.State);
        await viewModel.StartCommand.ExecuteAsync(null);
        Assert.True(task.IsCompleted, task.ErrorDetails);
        var output = await new MediaMuxService().ProbeAsync(task.OutputPath!);
        Assert.Equal(AVCodecID.AV_CODEC_ID_H264, TranscodePlan.MainVideo(output)!.CodecId);
        Assert.Contains(output.Streams, stream => stream.CodecId == AVCodecID.AV_CODEC_ID_AAC);
        Assert.Equal(task.Source!.Duration, output.Duration, 0.2);
        Assert.Equal(new[] { task.OutputPath }, Directory.GetFiles(fixture.Folder));
    });
}
