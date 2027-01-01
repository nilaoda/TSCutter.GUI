using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.FrameworkDialogs;
using TSCutter.FFmpeg.Transcoding;
using TSCutter.GUI.Models.Media;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Services.Application.SystemProgress;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Utils;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Files;
using TSCutter.GUI.ViewModels.Editing;

namespace TSCutter.GUI.ViewModels.Media;

/// <summary>
/// 转码台：任务列表、选中任务的设置，以及逐个转码。关闭窗口后任务仍然保留，再次打开可以继续。
/// </summary>
public sealed partial class TranscoderWindowViewModel : ViewModelBase
{
    public const int MaximumTasks = 500;

    private static LocalizationManager Strings => LocalizationManager.Instance;
    private readonly IDialogService dialogs;
    // 读取来源要打开文件分析，一次加入很多文件时不同时进行。
    private readonly SemaphoreSlim reading = new(2);
    private readonly TranscodePauseGate pauseGate = new();
    private readonly Stopwatch taskTime = new();
    private IReadOnlyCollection<HardwareEncoderSupport>? supports;
    private bool isDetecting;
    private CancellationTokenSource? cancellation;
    private SystemProgressOperation? systemProgress;
    private Func<string>? message;
    private int finished;
    private bool isSelecting;
    // 正在试转时为还没有轮到的任务，正式转码时为空。
    private Queue<TranscodeTaskItem>? trials;

    internal TranscoderWindowViewModel(IDialogService dialogs, TranscodePreferences preferences, Action<TranscodePreferences> savePreferences)
    {
        this.dialogs = dialogs;
        Settings = new TranscodeSettingsViewModel(preferences.Normalize(), savePreferences);
        Tasks.CollectionChanged += (_, _) => RefreshState();
        SelectedTasks.CollectionChanged += (_, _) => RefreshSelection();
        App.LocalizationService.LanguageChanged += OnLanguageChanged;
    }

    internal Func<string, CancellationToken, Task<MediaMuxSource>> ProbeAsync { get; init; } = new MediaMuxService().ProbeAsync;
    internal Func<MediaMuxRequest, IProgress<MediaMuxProgress>?, CancellationToken, Task<MediaMuxResult>> ExportAsync { get; init; } =
        new MediaMuxService().ExportAsync;
    internal Func<CancellationToken, Task<IReadOnlyList<HardwareEncoderSupport>>> DetectAsync { get; init; } =
        token => HardwareEncoderDetector.Shared.DetectAsync(token);
    internal Func<string, DiskSpaceInfo?>? ProbeSpace { get; init; }
    internal Action<string> OpenFile { get; init; } = CommonUtil.OpenFile;
    internal Action<string> CheckOutputFolder { get; init; } = EnsureOutputFolder;

    /// <summary>加入主窗口正在编辑的片段。</summary>
    public IRelayCommand? AddClipCommand { get; init; }

    public string WindowTitle => Strings.String_Transcoder_Title;
    public ObservableCollection<TranscodeTaskItem> Tasks { get; } = [];
    public ObservableCollection<TranscodeTaskItem> SelectedTasks { get; } = [];
    public TranscodeSettingsViewModel Settings { get; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsIdle), nameof(PauseText))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(TryCommand), nameof(StopCommand), nameof(TogglePauseCommand))]
    private bool _isRunning;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PauseText))] private bool _isPaused;
    [ObservableProperty] private string _statusText = "";

    public bool IsIdle => !IsRunning;
    public bool IsEmpty => Tasks.Count == 0;
    public string PauseText => IsPaused ? Strings.String_Transcoder_Resume : Strings.String_Transcoder_Pause;
    public string OutputFolderText => Settings.Preferences.OutputFolder ?? (MediaFileAccess.Current.DefaultOutputDirectory is null
        ? Strings.String_Transcoder_Output_SourceFolder : Strings.String_Transcoder_Output_WorkspaceFolder);
    public bool HasOutputFolder => Settings.Preferences.OutputFolder is not null;
    /// <summary>转码时主窗口状态栏显示的进度。</summary>
    public string ProgressSummary => Tasks.FirstOrDefault(task => task.IsRunning) is { } current
        ? string.Format(trials is null ? Strings.String_Transcoder_Progress : Strings.String_Transcoder_TrialProgress,
            finished + 1, finished + RemainingCount + 1, current.Percent) : "";

    /// <summary>等待转码的任务数，包括正在读取的。</summary>
    internal int PendingCount => Tasks.Count(task => task.State is TranscodeTaskState.Waiting or TranscodeTaskState.Reading);
    private int RemainingCount => trials?.Count ?? PendingCount;
    private bool CanStart => IsIdle && PendingCount > 0;
    private bool CanTry => IsIdle && SelectedTasks.Any(IsReady);
    private bool CanRemove => SelectedTasks.Any(task => !task.IsRunning);
    private bool CanMoveUp => SelectedTasks.Count == 1 && Tasks.IndexOf(SelectedTasks[0]) > 0;
    private bool CanMoveDown => SelectedTasks.Count == 1 && Tasks.IndexOf(SelectedTasks[0]) is >= 0 and var index && index < Tasks.Count - 1;
    private bool CanClearCompleted => Tasks.Any(task => task.IsCompleted);

    /// <summary>在后台检测本机的显卡编码，窗口打开时调用；已有结果时不再检测。</summary>
    internal async Task DetectEncodersAsync()
    {
        if (supports is not null || isDetecting)
            return;
        isDetecting = true;
        try
        {
            supports = await DetectAsync(CancellationToken.None);
            foreach (var task in Tasks)
                task.SetSupports(supports);
            Settings.SetSupports(supports);
        }
        finally { isDetecting = false; }
    }

    [RelayCommand]
    private async Task AddFilesAsync()
    {
        var files = await dialogs.ShowOpenFilesAtImportFolderAsync(this, new OpenFileDialogSettings
        {
            Title = Strings.String_MediaMux_AddFiles, AllowMultiple = true, Filters = VideoFileFilters.Open
        });
        await AddPathsAsync(files.Select(file => file.LocalPath));
    }

    /// <summary>每个文件加入一个任务，使用上次的设置，并选中这一批；返回时来源都已读取。</summary>
    public async Task AddPathsAsync(IEnumerable<string> paths)
    {
        var added = AddTasks(paths.Select(Path.GetFullPath).Take(MaximumTasks + 1)
            .Select(path => new TranscodeTaskItem(path, Settings.Preferences.LastSettings, supports)).ToArray());
        if (added.Length == 0)
            return;
        DialogFolderMemory.Shared.RememberImport(added[0].SourcePath);
        await Task.WhenAll(added.Select(task => ReadAsync(task)));
    }

    /// <summary>主窗口的片段各加入一个任务，在后台读取来源；返回加入的数量，超过上限的不加入。</summary>
    public int AddClips(string sourcePath, IReadOnlyList<TranscodeClip> clips)
    {
        var added = AddTasks(clips.Select(clip => new TranscodeTaskItem(Path.GetFullPath(sourcePath), Settings.Preferences.LastSettings, supports, clip)).ToArray());
        if (added.Length > 0)
            _ = ReadAsync(added);
        return added.Length;
    }

    // 超过上限的不加入；返回实际加入的任务。
    private TranscodeTaskItem[] AddTasks(TranscodeTaskItem[] tasks)
    {
        var added = tasks.Take(MaximumTasks - Tasks.Count).ToArray();
        SetMessage(added.Length < tasks.Length ? static () => string.Format(Strings.String_Transcoder_TooManyTasks, MaximumTasks) : null);
        if (added.Length == 0)
            return added;
        foreach (var task in added)
        {
            task.PropertyChanged += OnTaskChanged;
            Tasks.Add(task);
        }
        SelectOnly(added);
        return added;
    }

    /// <param name="tasks">来自同一个文件的任务，只读取一次。</param>
    private async Task ReadAsync(params TranscodeTaskItem[] tasks)
    {
        foreach (var task in tasks)
            task.Read();
        await reading.WaitAsync();
        try
        {
            var source = await ProbeAsync(tasks[0].SourcePath, CancellationToken.None);
            foreach (var task in tasks)
            {
                if (TranscodePlan.MainVideo(source, task.Clip) is null)
                    throw new TranscodeProblemException(TranscodeProblem.None, Strings.String_Transcoder_Problem_NoVideo);
                task.SetSource(source);
            }
        }
        catch (Exception exception)
        {
            foreach (var task in tasks)
                task.Fail(exception);
        }
        finally { reading.Release(); }
    }

    private void SelectOnly(IEnumerable<TranscodeTaskItem> tasks)
    {
        // 逐个加入时不刷新设置，全部选好后刷新一次。
        isSelecting = true;
        try
        {
            SelectedTasks.Clear();
            foreach (var task in tasks)
                SelectedTasks.Add(task);
        }
        finally { isSelecting = false; }
        RefreshSelection();
    }

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private void Remove() => RemoveTasks(SelectedTasks.Where(task => !task.IsRunning).ToArray());

    [RelayCommand(CanExecute = nameof(CanClearCompleted))]
    private void ClearCompleted() => RemoveTasks(Tasks.Where(task => task.IsCompleted).ToArray());

    private void RemoveTasks(TranscodeTaskItem[] removed)
    {
        if (removed.Length == 0)
            return;
        var next = Tasks.IndexOf(removed[0]);
        foreach (var task in removed)
        {
            task.PropertyChanged -= OnTaskChanged;
            task.DiscardTrial();
            SelectedTasks.Remove(task);
            Tasks.Remove(task);
        }
        if (SelectedTasks.Count == 0 && Tasks.Count > 0)
            SelectedTasks.Add(Tasks[Math.Min(next, Tasks.Count - 1)]);
    }

    [RelayCommand(CanExecute = nameof(CanMoveUp))]
    private void MoveUp() => Move(-1);

    [RelayCommand(CanExecute = nameof(CanMoveDown))]
    private void MoveDown() => Move(1);

    private void Move(int offset)
    {
        var task = SelectedTasks[0];
        var index = Tasks.IndexOf(task);
        Tasks.Move(index, index + offset);
        // 列表移动条目时可能取消它的选中。
        if (SelectedTasks.Count != 1 || SelectedTasks[0] != task)
            SelectOnly([task]);
        else
            RefreshSelection();
    }

    [RelayCommand]
    private Task BrowseOutputAsync() => PickOutputFolderAsync();

    private async Task<bool> PickOutputFolderAsync()
    {
        var folder = await dialogs.ShowOpenFolderAtExportFolderAsync(this,
            new OpenFolderDialogSettings { Title = Strings.String_Transcoder_Output_Choose }, Settings.Preferences.OutputFolder);
        if (folder?.LocalPath is not { Length: > 0 } path)
            return false;
        SetOutputFolder(path);
        return true;
    }

    [RelayCommand]
    private void ResetOutput() => SetOutputFolder(null);

    private void SetOutputFolder(string? folder)
    {
        Settings.SetOutputFolder(folder);
        OnPropertyChanged(nameof(OutputFolderText));
        OnPropertyChanged(nameof(HasOutputFolder));
    }

    /// <summary>失败的任务重新读取来源后再转；已完成的任务回到等待，改好设置再开始。</summary>
    [RelayCommand]
    private async Task RetryAsync(TranscodeTaskItem? task)
    {
        if (task is null || !Tasks.Contains(task))
            return;
        if (task.IsCompleted)
        {
            task.Wait();
            return;
        }
        if (!task.IsFailed)
            return;
        var isTrial = task.IsTrialFailure;
        await ReadAsync(task);
        if (task.State == TranscodeTaskState.Waiting)
            await RunAgainAsync(isTrial, task);
    }

    /// <summary>重新开始回到等待的任务。正在转码时会自然轮到；正在试转时排到这一轮的最后。</summary>
    private async Task RunAgainAsync(bool isTrial, params TranscodeTaskItem[] tasks)
    {
        if (StartCommand.CanExecute(null))
            await (isTrial ? TryAsync(tasks) : StartAsync());
        else if (isTrial && trials is { } running)
            foreach (var task in tasks)
                running.Enqueue(task);
    }

    [RelayCommand]
    private async Task RetryWithSoftwareAsync(TranscodeTaskItem? task)
    {
        if (task is not { CanRetryWithSoftware: true } || !Tasks.Contains(task))
            return;
        var isTrial = task.IsTrialFailure;
        task.Settings = task.Settings.WithEncoder(task.Settings.VideoCodec, TranscodeVideoEncoder.Software);
        Settings.Refresh();
        await RunAgainAsync(isTrial, task);
    }

    /// <summary>选择另一个输出文件夹后重试；同样因为输出文件夹失败的其他任务一起重试。</summary>
    [RelayCommand]
    private async Task ChangeOutputFolderAsync(TranscodeTaskItem? task)
    {
        if (task is not { CanChangeOutputFolder: true } || !Tasks.Contains(task) || !await PickOutputFolderAsync())
            return;
        // 选择期间任务可能已经重试或移除。
        var isTrial = task.IsTrialFailure;
        var failed = Tasks.Where(item => item.CanChangeOutputFolder && item.IsTrialFailure == isTrial).ToArray();
        foreach (var item in failed)
            item.Wait();
        if (failed.Length > 0)
            await RunAgainAsync(isTrial, failed);
    }

    [RelayCommand]
    private static void Reveal(TranscodeTaskItem? task)
    {
        if (task?.OutputPath is { } path && File.Exists(path))
            CommonUtil.OpenFileLocation(path);
    }

    /// <summary>按顺序逐个转码，直到没有等待中的任务；期间新加入的任务也会处理。</summary>
    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        if (CanStart && await ConfirmSpaceAsync() && CanStart)
            await RunAsync();
    }

    /// <summary>把选中的任务各转码中间的 10 秒，用来看画质，并估算完整输出的大小和用时。</summary>
    [RelayCommand(CanExecute = nameof(CanTry))]
    private Task TryAsync() => CanTry ? TryAsync(Tasks.Where(SelectedTasks.Contains)) : Task.CompletedTask;

    private async Task TryAsync(IEnumerable<TranscodeTaskItem> tasks)
    {
        trials = new Queue<TranscodeTaskItem>(tasks.Where(IsReady));
        try
        {
            await RunAsync();
        }
        finally { trials = null; }
    }

    private static bool IsReady(TranscodeTaskItem task) =>
        task is { State: TranscodeTaskState.Waiting, Problem: TranscodeProblem.None, HasSelectedVideo: true };

    [RelayCommand]
    private void OpenTrial(TranscodeTaskItem? task)
    {
        if (task is not { CanOpenTrial: true, Trial: { } trial })
            return;
        try
        {
            OpenFile(trial.Path);
        }
        catch (Exception exception)
        {
            SetMessage(() => exception.Message);
        }
    }

    /// <summary>能估算大小的任务合计超过目标磁盘的剩余空间时，由用户决定是否继续。</summary>
    private async Task<bool> ConfirmSpaceAsync()
    {
        var tasks = Tasks.Where(IsReady).Where(task => task.SpaceDemand is not null && Directory.Exists(OutputDirectory(task)))
            .Select(task => new ExportSizeTask(CreateOutputPath(task, OutputDirectory(task)), task.SourcePath, [], ExportSizeAccuracy.Approximate) { Demand = task.SpaceDemand })
            .ToArray();
        return tasks.Length == 0 || await ExportSpaceWarningViewModel.ConfirmAsync(dialogs, this, tasks, null, () => CanStart, ProbeSpace);
    }

    private string OutputDirectory(TranscodeTaskItem task) =>
        Settings.Preferences.OutputFolder ?? MediaFileAccess.Current.DefaultOutputDirectory ?? Path.GetDirectoryName(task.SourcePath)!;

    // 避开已有的文件和来源。试转与正式输出放在同一个文件夹，系统临时文件夹所在的磁盘可能没有多少空间。
    private static string CreateOutputPath(TranscodeTaskItem task, string directory, bool isTrial = false) => ClipOutputNaming.UniquePath(directory,
        $"{task.OutputName}{(isTrial ? "_trial" : "")}.{task.Settings.Container}", new HashSet<string>(MediaFileUtil.PathComparer) { task.SourcePath });

    private TranscodeTaskItem? NextTask()
    {
        if (trials is null)
            return Tasks.FirstOrDefault(task => task.State is TranscodeTaskState.Waiting or TranscodeTaskState.Reading);
        // 等候期间可能已经移除，或改成了不能转码的设置。
        while (trials.TryDequeue(out var task))
            if (Tasks.Contains(task) && IsReady(task))
                return task;
        return null;
    }

    private async Task RunAsync()
    {
        using var operation = new CancellationTokenSource();
        using var progress = SystemProgressService.Begin(this);
        (cancellation, systemProgress, finished) = (operation, progress, 0);
        var failed = 0;
        SetMessage(null);
        IsRunning = true;
        try
        {
            while (!operation.IsCancellationRequested && NextTask() is { } task)
            {
                if (task.State == TranscodeTaskState.Reading)
                {
                    await WaitForSourceAsync(task, operation.Token);
                    continue;
                }
                await TranscodeAsync(task, operation.Token);
                if (operation.IsCancellationRequested)
                    break;
                finished++;
                if (task.IsFailed)
                {
                    failed++;
                    progress.MarkError();
                }
            }
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
        }
        finally
        {
            var (completed, failures, stopped, isTrial) = (finished - failed, failed, operation.IsCancellationRequested, trials is not null);
            if (failed > 0 && !stopped)
                progress.Fail();
            pauseGate.Resume();
            (cancellation, systemProgress) = (null, null);
            IsPaused = false;
            IsRunning = false;
            SetMessage(stopped ? () => isTrial ? Strings.String_Transcoder_TrialStopped : Strings.String_Transcoder_Stopped
                : failures == 0 ? () => string.Format(isTrial ? Strings.String_Transcoder_TrialFinished : Strings.String_Transcoder_Finished, completed)
                : () => string.Format(Strings.String_Transcoder_FinishedWithFailures, completed, failures));
        }
    }

    private static async Task WaitForSourceAsync(TranscodeTaskItem task, CancellationToken token)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (task.State != TranscodeTaskState.Reading)
                ready.TrySetResult();
        }
        task.PropertyChanged += OnChanged;
        try
        {
            OnChanged(null, new PropertyChangedEventArgs(null));
            await ready.Task.WaitAsync(token);
        }
        finally { task.PropertyChanged -= OnChanged; }
    }

    private async Task TranscodeAsync(TranscodeTaskItem task, CancellationToken token)
    {
        if (!task.HasSelectedVideo)
        {
            task.Fail(new TranscodeProblemException(TranscodeProblem.None, Strings.String_Transcoder_Problem_NoVideo));
            return;
        }
        if (task.Problem is not TranscodeProblem.None and var problem)
        {
            task.Fail(new TranscodeProblemException(problem, TranscodeText.Problem(problem, task.Settings)));
            return;
        }
        var source = task.Source!;
        var isTrial = trials is not null;
        TimeSpan? setup = null;
        var duration = isTrial && task.Duration > 0 ? Math.Min(TranscodeTrial.Seconds, task.Duration) : task.Duration;
        if (isTrial)
            task.DiscardTrial();
        task.Start();
        taskTime.Restart();
        if (IsPaused)
            SetTaskPaused(task, true);
        try
        {
            // 检查期间可以停止，也可能换了输出文件夹；这个任务仍写到检查过的文件夹。
            var directory = OutputDirectory(task);
            await Task.Run(() => CheckOutputFolder(directory), CancellationToken.None).WaitAsync(token);
            var output = CreateOutputPath(task, directory, isTrial);
            var request = TranscodePlan.CreateRequest(source, task.Tracks.Where(track => track.IsSelected).Select(track => track.Stream.Index),
                task.Settings, output, task.Clip);
            if (isTrial)
                request = CreateTrialRequest(request);
            var progress = new Progress<MediaMuxProgress>(value =>
            {
                // 进度在界面线程排队，任务结束后才到达的不再处理。
                if (!task.IsRunning || token.IsCancellationRequested)
                    return;
                setup ??= taskTime.Elapsed;
                ReportProgress(task, value, duration);
            });
            var result = await ExportAsync(request, new PausableProgress(progress, pauseGate, token), token);
            var size = new FileInfo(output).Length;
            if (isTrial)
                task.CompleteTrial(output, size, taskTime.Elapsed, setup ?? TimeSpan.Zero, result.EncodedSeconds, result.HardwareEncoderFailure);
            else
                task.Complete(output, size, taskTime.Elapsed, result.HardwareEncoderFailure);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            task.Wait();
        }
        catch (Exception exception)
        {
            task.Fail(exception, isTrial);
        }
        finally { taskTime.Stop(); }
    }

    // 试转一次只取一条视频轨。
    // 文件夹可能在很慢的网络位置，在后台检查。磁盘已满时保留原来的错误，另有说明。
    internal static void EnsureOutputFolder(string directory)
    {
        if (!Directory.Exists(directory))
            throw new TranscodeOutputFolderException(directory);
        try
        {
            MediaFileUtil.EnsureDirectoryIsWritable(directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && !DiskSpaceUtil.IsDiskFull(exception))
        {
            throw new TranscodeOutputFolderException(directory, exception);
        }
    }

    private static MediaMuxRequest CreateTrialRequest(MediaMuxRequest request)
    {
        var video = request.Tracks.First(track => track.Stream.Video is not null);
        return request with
        {
            Tracks = request.Tracks.Where(track => track.Stream.Video is null || track == video).ToArray(), SampleSeconds = TranscodeTrial.Seconds
        };
    }

    private void ReportProgress(TranscodeTaskItem task, MediaMuxProgress value, double duration)
    {
        task.ReportProgress(value.Percent, value.IsFirstPass, taskTime.Elapsed, duration);
        systemProgress?.ReportPercent((finished * 100 + task.Percent) / (finished + RemainingCount + 1));
        OnPropertyChanged(nameof(ProgressSummary));
    }

    /// <summary>停止当前任务并删除没写完的文件，它和其余任务回到等待。</summary>
    [RelayCommand(CanExecute = nameof(IsRunning))]
    private void Stop() => cancellation?.Cancel();

    [RelayCommand(CanExecute = nameof(IsRunning))]
    private void TogglePause()
    {
        IsPaused = !IsPaused;
        if (IsPaused)
            pauseGate.Pause();
        else
            pauseGate.Resume();
        systemProgress?.SetPaused(IsPaused);
        if (Tasks.FirstOrDefault(task => task.IsRunning) is { } current)
            SetTaskPaused(current, IsPaused);
    }

    private void SetTaskPaused(TranscodeTaskItem task, bool paused)
    {
        if (paused)
            taskTime.Stop();
        else
            taskTime.Start();
        task.SetPaused(paused);
    }

    private void OnTaskChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(TranscodeTaskItem.State))
            return;
        RefreshState();
        if (sender is TranscodeTaskItem task && SelectedTasks.Contains(task))
            RefreshSelection();
    }

    private void SetMessage(Func<string>? value)
    {
        message = value;
        RefreshState();
    }

    private void RefreshState()
    {
        StatusText = message?.Invoke() ?? (IsEmpty ? "" : string.Format(Strings.String_Transcoder_Summary, Tasks.Count,
            Tasks.Count(task => task.IsCompleted)));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ProgressSummary));
        StartCommand.NotifyCanExecuteChanged();
        TryCommand.NotifyCanExecuteChanged();
        ClearCompletedCommand.NotifyCanExecuteChanged();
    }

    private void RefreshSelection()
    {
        if (isSelecting)
            return;
        Settings.SetTasks(Tasks.Where(SelectedTasks.ToHashSet().Contains).ToArray());
        RemoveCommand.NotifyCanExecuteChanged();
        TryCommand.NotifyCanExecuteChanged();
        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
    }

    private void OnLanguageChanged()
    {
        foreach (var task in Tasks)
            task.RefreshTexts();
        Settings.Refresh();
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(PauseText));
        OnPropertyChanged(nameof(OutputFolderText));
        RefreshState();
    }
}
