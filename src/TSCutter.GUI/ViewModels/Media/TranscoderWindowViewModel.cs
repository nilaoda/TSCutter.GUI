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
using TSCutter.GUI.Utils;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Files;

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

    public string WindowTitle => Strings.String_Transcoder_Title;
    public ObservableCollection<TranscodeTaskItem> Tasks { get; } = [];
    public ObservableCollection<TranscodeTaskItem> SelectedTasks { get; } = [];
    public TranscodeSettingsViewModel Settings { get; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsIdle), nameof(PauseText))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand), nameof(TogglePauseCommand))]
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
        ? string.Format(Strings.String_Transcoder_Progress, finished + 1, finished + PendingCount + 1, current.Percent) : "";

    private int PendingCount => Tasks.Count(task => task.State is TranscodeTaskState.Waiting or TranscodeTaskState.Reading);
    private bool CanStart => IsIdle && PendingCount > 0;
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
        var files = paths.Select(Path.GetFullPath).Take(MaximumTasks + 1).ToArray();
        var added = files.Take(MaximumTasks - Tasks.Count)
            .Select(path => new TranscodeTaskItem(path, Settings.Preferences.LastSettings, supports)).ToArray();
        SetMessage(added.Length < files.Length ? static () => string.Format(Strings.String_Transcoder_TooManyTasks, MaximumTasks) : null);
        if (added.Length == 0)
            return;
        DialogFolderMemory.Shared.RememberImport(added[0].SourcePath);
        foreach (var task in added)
        {
            task.PropertyChanged += OnTaskChanged;
            Tasks.Add(task);
        }
        SelectOnly(added);
        await Task.WhenAll(added.Select(ReadAsync));
    }

    private async Task ReadAsync(TranscodeTaskItem task)
    {
        task.Read();
        await reading.WaitAsync();
        try
        {
            var source = await ProbeAsync(task.SourcePath, CancellationToken.None);
            if (TranscodePlan.MainVideo(source) is null)
                throw new TranscodeProblemException(TranscodeProblem.None, Strings.String_Transcoder_Problem_NoVideo);
            task.SetSource(source);
        }
        catch (Exception exception)
        {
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
    private async Task BrowseOutputAsync()
    {
        var folder = await dialogs.ShowOpenFolderAtExportFolderAsync(this,
            new OpenFolderDialogSettings { Title = Strings.String_Transcoder_Output_Choose }, Settings.Preferences.OutputFolder);
        if (folder?.LocalPath is { Length: > 0 } path)
            SetOutputFolder(path);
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
        await ReadAsync(task);
        if (task.State == TranscodeTaskState.Waiting && StartCommand.CanExecute(null))
            await StartAsync();
    }

    [RelayCommand]
    private async Task RetryWithSoftwareAsync(TranscodeTaskItem? task)
    {
        if (task is not { CanRetryWithSoftware: true } || !Tasks.Contains(task))
            return;
        task.Settings = task.Settings.WithEncoder(task.Settings.VideoCodec, TranscodeVideoEncoder.Software);
        Settings.Refresh();
        if (StartCommand.CanExecute(null))
            await StartAsync();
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
        if (!CanStart)
            return;
        using var operation = new CancellationTokenSource();
        using var progress = SystemProgressService.Begin(this);
        (cancellation, systemProgress, finished) = (operation, progress, 0);
        var failed = 0;
        SetMessage(null);
        IsRunning = true;
        try
        {
            while (!operation.IsCancellationRequested &&
                   Tasks.FirstOrDefault(task => task.State is TranscodeTaskState.Waiting or TranscodeTaskState.Reading) is { } task)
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
            var (completed, failures, stopped) = (finished - failed, failed, operation.IsCancellationRequested);
            if (failed > 0 && !stopped)
                progress.Fail();
            pauseGate.Resume();
            (cancellation, systemProgress) = (null, null);
            IsPaused = false;
            IsRunning = false;
            SetMessage(stopped ? static () => Strings.String_Transcoder_Stopped
                : failures == 0 ? () => string.Format(Strings.String_Transcoder_Finished, completed)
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
        task.Start();
        taskTime.Restart();
        if (IsPaused)
            SetTaskPaused(task, true);
        try
        {
            var directory = Settings.Preferences.OutputFolder ?? MediaFileAccess.Current.DefaultOutputDirectory ?? Path.GetDirectoryName(source.Path)!;
            if (!Directory.Exists(directory))
                throw new DirectoryNotFoundException(string.Format(Strings.String_Transcoder_Error_OutputFolder, directory));
            var output = ClipOutputNaming.UniquePath(directory, Path.GetFileNameWithoutExtension(source.Path) + "." + task.Settings.Container,
                new HashSet<string>(MediaFileUtil.PathComparer) { source.Path });
            var request = TranscodePlan.CreateRequest(source, task.Tracks.Where(track => track.IsSelected).Select(track => track.Stream.Index),
                task.Settings, output);
            var progress = new Progress<MediaMuxProgress>(value =>
            {
                // 进度在界面线程排队，任务结束后才到达的不再处理。
                if (task.IsRunning && !token.IsCancellationRequested)
                    ReportProgress(task, value);
            });
            var result = await ExportAsync(request, new PausableProgress(progress, pauseGate, token), token);
            task.Complete(output, new FileInfo(output).Length, taskTime.Elapsed, result.HardwareEncoderFailure);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            task.Wait();
        }
        catch (Exception exception)
        {
            task.Fail(exception);
        }
        finally { taskTime.Stop(); }
    }

    private void ReportProgress(TranscodeTaskItem task, MediaMuxProgress value)
    {
        task.ReportProgress(value.Percent, value.IsFirstPass, taskTime.Elapsed);
        systemProgress?.ReportPercent((finished * 100 + task.Percent) / (finished + PendingCount + 1));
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
        ClearCompletedCommand.NotifyCanExecuteChanged();
    }

    private void RefreshSelection()
    {
        if (isSelecting)
            return;
        Settings.SetTasks(Tasks.Where(SelectedTasks.ToHashSet().Contains).ToArray());
        RemoveCommand.NotifyCanExecuteChanged();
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
