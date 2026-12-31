using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.FileSystem;
using HanumanInstitute.MvvmDialogs.FrameworkDialogs;
using TSCutter.GUI.Services.Application.SystemProgress;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Files;

namespace TSCutter.GUI.ViewModels.Editing;

public sealed partial class JoinerWindowViewModel : ViewModelBase
{
    private static LocalizationManager Strings => LocalizationManager.Instance;
    private readonly IDialogService _dialogs;
    private readonly JoinerQueue _queue;
    private readonly Func<JoinerQueueItem, Task<JoinerQueueItem?>>? _editEntryAsync;
    private static readonly string[] TransportOutputs = ["TS"];
    public static IReadOnlyList<string> OrdinaryOutputs { get; } = ["MP4", "MKV"];
    private readonly CancellationTokenSource _lifetime = new();
    private int _revision;
    private string _defaultContainer = "TS";
    private CancellationTokenSource? _operation;
    private SystemProgressOperation? _systemProgress;
    private JoinerExportInspection? _inspection;

    internal JoinerWindowViewModel(IDialogService dialogs, JoinerQueue queue,
        Func<JoinerQueueItem, Task<JoinerQueueItem?>>? editEntryAsync = null)
    {
        _dialogs = dialogs;
        _queue = queue;
        _editEntryAsync = editEntryAsync;
        Entries = queue;
        SelectedEntry = queue.FirstOrDefault();
        RefreshQueue();
        Entries.CollectionChanged += OnEntriesChanged;
        _queue.SourceInfoChanged += RefreshOutputs;
        ((INotifyPropertyChanged)_queue).PropertyChanged += OnQueuePropertyChanged;
        App.LocalizationService.LanguageChanged += OnLanguageChanged;
    }

    public string WindowTitle => Strings.String_Joiner_Title;
    public ObservableCollection<JoinerQueueItem> Entries { get; }
    public IReadOnlyList<string> Containers { get; private set; } = TransportOutputs;
    public bool HasContainerConflict => Containers.Count == 0;
    public bool CanChooseContainer => Containers.Count > 1;
    public string CutModeText => IsEmpty ? "" : string.Format(Strings.String_Joiner_CutMode,
        _queue.Precision == JoinerPrecision.FrameAccurate ? Strings.String_CutMode_FrameAccurate : Strings.String_CutMode_KeyFrame);

    public string Container
    {
        get => Containers.Count switch
        {
            0 => "",
            1 => Containers[0],
            _ => _queue.PreferredContainer ?? _defaultContainer
        };
        set
        {
            // 切到 TS 或混合队列时，隐藏的下拉框会清空选择。
            if (!CanEdit || !Containers.Contains(value) || value == Container)
                return;
            _queue.PreferredContainer = value;
        }
    }

    public string QueueSummary => string.Format(Strings.String_Joiner_QueueSummary, Entries.Count,
        Entries.Sum(item => item.RangeCount), JoinerQueueItem.FormatDuration(_queue.EstimatedDuration));
    public bool IsEmpty => Entries.Count == 0;
    public bool CanEdit => !IsBusy && !IsClosed && !_queue.IsEditing;
    internal bool IsClosed { get; private set; }
    internal Task PendingImports { get; private set; } = Task.CompletedTask;
    internal string? PendingOutput { get; private set; }
    // 关闭确认框和导出对话框共用父窗口，不能同时弹出。
    internal SemaphoreSlim ModalGate { get; } = new(1, 1);
    internal Action<bool>? SetRangeEditing { get; set; }
    internal Func<string, Task<bool>>? ConfirmInspectionAsync { get; set; }
    internal Func<string, Task<bool>>? ConfirmOverwriteAsync { get; set; }
    internal Func<Task<bool>>? ConfirmClearAsync { get; set; }

    private bool CanUndo => CanEdit && _queue.CanUndo;
    private bool CanRedo => CanEdit && _queue.CanRedo;
    private bool CanClearQueue => CanEdit && !IsEmpty;

    private int SelectionIndex => SelectedEntry is null ? -1 : Entries.IndexOf(SelectedEntry);
    private bool CanEditSelection => CanEdit && SelectionIndex >= 0;
    private bool CanEditRanges => CanEditSelection && _editEntryAsync is not null;
    private bool CanMoveUp => CanEdit && SelectionIndex > 0;
    private bool CanMoveDown => CanEdit && SelectionIndex >= 0 && SelectionIndex < Entries.Count - 1;
    private bool CanExport => CanEdit && !IsEmpty && Containers.Contains(Container);

    [ObservableProperty] private JoinerQueueItem? _selectedEntry;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasProgress))] private bool _isExporting;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasProgress), nameof(DisplayPercent))] private double? _verificationPercent;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasProgress), nameof(DisplayPercent))] private double _percent;
    public bool HasProgress => VerificationPercent.HasValue || IsExporting && Percent > 0;
    public double DisplayPercent => VerificationPercent ?? Percent;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string _inspectionText = "";
    [ObservableProperty] private string _inspectionSummary = "";
    [ObservableProperty] private bool _showDetails;
    [ObservableProperty] private bool _hasError;

    partial void OnSelectedEntryChanged(JoinerQueueItem? value)
    {
        _queue.Selection = value;
        RefreshEntryCommands();
    }
    partial void OnPercentChanged(double value) => _systemProgress?.ReportPercent(value);
    partial void OnIsBusyChanged(bool value) => NotifyAvailability();

    private void OnQueuePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(JoinerQueue.IsEditing))
            NotifyAvailability();
        else if (e.PropertyName == nameof(JoinerQueue.PreferredContainer))
        {
            OnPropertyChanged(nameof(Container));
            InvalidateInspection();
            UndoCommand.NotifyCanExecuteChanged();
            RedoCommand.NotifyCanExecuteChanged();
        }
        else if (e.PropertyName == nameof(JoinerQueue.ResetRevision))
            SelectedEntry = _queue.Selection;
    }

    private void NotifyAvailability()
    {
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(CanPreviewSeam));
        RefreshEntryCommands();
        AddFilesCommand.NotifyCanExecuteChanged();
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
        ClearQueueCommand.NotifyCanExecuteChanged();
        InspectCommand.NotifyCanExecuteChanged();
        ExportCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }

    private void RefreshEntryCommands()
    {
        EditRangesCommand.NotifyCanExecuteChanged();
        ChooseTracksCommand.NotifyCanExecuteChanged();
        DuplicateSelectedCommand.NotifyCanExecuteChanged();
        RemoveEntryCommand.NotifyCanExecuteChanged();
        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
    }

    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && Entries.Count == 1)
            SelectedEntry = Entries[0];
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(CutModeText));
        InvalidateInspection();
        RefreshQueue();
    }

    private void RefreshQueue()
    {
        RefreshOutputs();
        NotifyAvailability();
    }

    private void RefreshOutputs()
    {
        OnPropertyChanged(nameof(QueueSummary));
        var suggested = Entries.FirstOrDefault()?.SuggestedContainer ?? "TS";
        var outputs = suggested == "TS" ? TransportOutputs : OrdinaryOutputs;
        if (Entries.Any(item => !outputs.Contains(item.SuggestedContainer)))
            outputs = [];
        if (Containers.SequenceEqual(outputs) && _defaultContainer == suggested)
            return;

        _defaultContainer = suggested;
        Containers = outputs;
        OnPropertyChanged(nameof(Containers));
        OnPropertyChanged(nameof(Container));
        OnPropertyChanged(nameof(CanChooseContainer));
        OnPropertyChanged(nameof(HasContainerConflict));
        InvalidateInspection();
        NotifyAvailability();
    }

    private void InvalidateInspection()
    {
        _revision++;
        _inspection = null;
        InspectionText = "";
        InspectionSummary = "";
        ShowDetails = false;
        if (!IsBusy)
        {
            StatusText = "";
            HasError = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task AddFilesAsync()
    {
        var resetRevision = _queue.ResetRevision;
        try
        {
            var files = await _dialogs.ShowOpenFilesAtImportFolderAsync(this, new OpenFileDialogSettings
            {
                Title = Strings.String_Joiner_AddFiles, AllowMultiple = true,
                Filters = [new(Strings.String_MediaMux_MediaFiles,
                    ["ts", "m2ts", "mts", "m2t", "mpegts", "tp", "trp", "mp4", "mkv", "mov", "avi", "webm", "m4v", "flv", "3gp"]),
                    new(Strings.String_AllFiles, "*")]
            });
            if (resetRevision == _queue.ResetRevision)
                await AddPathsAsync(files.Select(file => file.LocalPath).ToArray());
        }
        catch (Exception exception)
        {
            if (!IsClosed && resetRevision == _queue.ResetRevision)
                ShowFailure(exception);
        }
    }

    // 空队列要先异步探测首个文件的默认剪辑模式，按拖入顺序处理批次，避免后来的文件排到最前。
    internal Task AddPathsAsync(IEnumerable<string> paths) =>
        PendingImports = AddBatchAsync(paths, PendingImports, _queue.ResetRevision);

    private async Task AddBatchAsync(IEnumerable<string> paths, Task previous, int resetRevision)
    {
        await previous;
        var batch = new List<JoinerQueueItem>();
        var errors = new List<string>();
        foreach (var path in paths)
        {
            if (!CanEdit || resetRevision != _queue.ResetRevision)
                return;
            var entry = new JoinerEntry(path, [new KeptRange(new KeptBoundary(0, long.MinValue, -1), null)]);
            JoinerSourceInfo? info = null;
            try
            {
                MediaFileAccess.Current.DemandReadable(path);
                if (IsEmpty && batch.Count == 0)
                {
                    HasError = false;
                    StatusText = string.Format(Strings.String_MediaMux_Reading, Path.GetFileName(path));
                    info = await JoinerExportService.ProbeSourceAsync(entry, _lifetime.Token);
                }
            }
            catch (Exception exception)
            {
                if (IsClosed || resetRevision != _queue.ResetRevision)
                    return;
                errors.Add(JoinerText.FormatError(exception));
                continue;
            }
            if (!CanEdit || resetRevision != _queue.ResetRevision)
                return;
            batch.Add(new JoinerQueueItem(entry, info: info));
        }
        if (batch.Count > 0)
        {
            _queue.EditAsOne(() =>
            {
                foreach (var item in batch)
                    _queue.Add(item, item.Info?.DefaultPrecision ?? _queue.Precision);
            });
        }
        if (errors.Count > 0)
        {
            HasError = true;
            StatusText = string.Join(Environment.NewLine, errors);
        }
    }

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo()
    {
        if (CanUndo)
            _queue.Undo();
    }

    [RelayCommand(CanExecute = nameof(CanRedo))]
    private void Redo()
    {
        if (CanRedo)
            _queue.Redo();
    }

    [RelayCommand(CanExecute = nameof(CanClearQueue))]
    private async Task ClearQueueAsync()
    {
        if (!CanClearQueue || ConfirmClearAsync is null)
            return;
        var revision = _queue.Revision;
        if (await ConfirmClearAsync() && CanClearQueue && revision == _queue.Revision)
            Entries.Clear();
    }

    [RelayCommand(CanExecute = nameof(CanEditSelection))]
    private void DuplicateSelected()
    {
        if (!CanEditSelection || SelectedEntry is not { } item)
            return;
        var copy = new JoinerQueueItem(item.Entry, item.PreviewSelection, item.Info);
        Entries.Insert(SelectionIndex + 1, copy);
        SelectedEntry = copy;
    }

    [RelayCommand(CanExecute = nameof(CanMoveUp))]
    private void MoveUp() => MoveEntry(SelectionIndex, SelectionIndex - 1);

    [RelayCommand(CanExecute = nameof(CanMoveDown))]
    private void MoveDown() => MoveEntry(SelectionIndex, SelectionIndex + 1);

    internal void MoveEntry(int index, int target)
    {
        if (!CanEdit || index < 0 || index >= Entries.Count || target < 0 || target >= Entries.Count || index == target)
            return;

        var selected = Entries[index];
        Entries.Move(index, target);
        SelectedEntry = selected;
        RefreshEntryCommands();
    }

    [RelayCommand(CanExecute = nameof(CanEditSelection))]
    private void RemoveEntry()
    {
        var index = SelectionIndex;
        if (!CanEdit || index < 0)
            return;
        Entries.RemoveAt(index);
        SelectedEntry = Entries.Count == 0 ? null : Entries[Math.Min(index, Entries.Count - 1)];
    }

    [RelayCommand(CanExecute = nameof(CanEditRanges))]
    private async Task EditRangesAsync()
    {
        if (!CanEditSelection || SelectedEntry is not { } selected || _editEntryAsync is null)
            return;

        _queue.IsEditing = true;
        try
        {
            SetRangeEditing?.Invoke(true);
            var replacement = await _editEntryAsync(selected);
            if (!IsClosed && replacement is not null)
            {
                SelectedEntry = replacement;
                HasError = false;
                StatusText = "";
            }
        }
        catch (Exception exception)
        {
            ShowFailure(exception);
        }
        finally
        {
            _queue.IsEditing = false;
            if (!IsClosed)
                SetRangeEditing?.Invoke(false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanExport))]
    private Task InspectAsync() => RunInspectionAsync(export: false);

    [RelayCommand(CanExecute = nameof(CanExport))]
    private Task ExportAsync() => RunInspectionAsync(export: true);

    private async Task RunInspectionAsync(bool export)
    {
        if (!CanExport)
            return;

        // 预检、选择输出路径和导出共用一份队列快照。主窗口后续追加的条目不参与本次导出。
        var entries = Entries.Select(item => item.Entry).ToArray();
        var container = Container.ToLowerInvariant();
        var precision = _queue.Precision;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        IsBusy = true;
        Percent = 0;
        if (!export)
            InvalidateInspection();
        var revision = _revision;
        HasError = false;
        StatusText = "";
        SystemProgressOperation? systemProgress = null;
        try
        {
            var inspection = _inspection;
            if (inspection is not null && !await Task.Run(() =>
                JoinerExportService.CanReuseInspection(inspection, entries, precision, container), operation.Token))
            {
                if (revision == _revision)
                {
                    InvalidateInspection();
                    revision = _revision;
                }
                inspection = null;
            }
            if (inspection is null)
            {
                StatusText = Strings.String_Joiner_Inspecting;
                using var checkingProgress = SystemProgressService.Begin(this);
                checkingProgress.SetIndeterminate();
                var checking = true;
                var stages = new Progress<JoinerInspectionProgress>(stage =>
                {
                    if (!checking || IsClosed || !ReferenceEquals(operation, _operation))
                        return;
                    VerificationPercent = stage.Percent;
                    if (stage.Percent is { } percent)
                        checkingProgress.ReportPercent(percent);
                    StatusText = stage.Stage == JoinerInspectionStage.VerifyingVideo
                        ? Strings.String_Joiner_VerifyingVideo : Strings.String_Joiner_PreparingTransport;
                });
                inspection = await JoinerExportService.InspectAsync(entries, precision, container, operation.Token, progress: stages);
                checking = false;
                VerificationPercent = null;
            }
            operation.Token.ThrowIfCancellationRequested();
            var (cuts, changedCuts) = JoinerText.FormatCuts(entries, inspection.Cuts);
            if (revision == _revision)
            {
                _inspection = inspection;
                InspectionSummary = JoinerText.FormatSummary(inspection, changedCuts.Length);
                var notices = inspection.Notices.Select(JoinerText.FormatNotice);
                InspectionText = string.Join(Environment.NewLine, notices.Concat(cuts));
                if (!export)
                    ShowDetails = true;
            }
            if (!export)
            {
                StatusText = revision == _revision ? "" : Strings.String_Joiner_CheckAgain;
                return;
            }
            StatusText = "";
            var output = await ConfirmAndChooseOutputAsync(entries[0].SourcePath, container, inspection,
                changedCuts, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            if (output is null)
            {
                StatusText = Strings.String_Joiner_Cancelled;
                return;
            }

            var fileAccess = MediaFileAccess.Current;
            var mayOverwrite = fileAccess.TryConsumeOverwrite(output) || !fileAccess.IsRestricted;
            if (RemuxContainers.OfFile(output) != container)
            {
                HasError = true;
                StatusText = Strings.String_MediaMux_ExtensionMismatch;
                return;
            }
            // 输出路径也不能与创建快照后追加的源文件冲突。确认覆盖和写入期间，主窗口还会检查新加入的条目。
            if (entries.Any(entry => MediaFileUtil.ConflictsWithSource(output, entry.SourcePath)) ||
                revision != _revision && Entries.Any(item => MediaFileUtil.ConflictsWithSource(output, item.SourcePath)))
            {
                HasError = true;
                StatusText = Strings.String_MergeClips_OutputMatchesSource;
                return;
            }
            PendingOutput = output;
            // 覆盖确认只对当前目标文件有效，不适用于之后出现在同一路径的其他文件。
            using var target = JoinerExportService.CaptureApprovedTarget(output, mayOverwrite);
            if (target is not null)
            {
                await ModalGate.WaitAsync(operation.Token);
                try
                {
                    operation.Token.ThrowIfCancellationRequested();
                    if (ConfirmOverwriteAsync is null || !await ConfirmOverwriteAsync(output))
                    {
                        StatusText = Strings.String_Joiner_Cancelled;
                        return;
                    }
                }
                finally { ModalGate.Release(); }
            }
            operation.Token.ThrowIfCancellationRequested();
            IsExporting = true;
            StatusText = Strings.String_Joiner_Exporting;
            _systemProgress = systemProgress = SystemProgressService.Begin(this);
            systemProgress.SetIndeterminate();
            var progress = new Progress<double>(value =>
            {
                if (IsClosed || !ReferenceEquals(operation, _operation))
                    return;
                Percent = Math.Max(Percent, Math.Clamp(value, 0, 100));
            });
            // 若需转码或调整切点，用户已在选择输出路径前确认。导出时沿用这份预检结果。
            await JoinerExportService.ExportAsync(output, entries, precision, inspection.RequiresTranscode, progress,
                operation.Token, approvedInspection: inspection, approvedTarget: target);
            Percent = 100;
            StatusText = string.Format(Strings.String_Joiner_Completed, Path.GetFileName(output));
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            StatusText = IsExporting ? Strings.String_Joiner_Cancelled : Strings.String_Clips_Cancelled;
        }
        catch (Exception exception)
        {
            systemProgress?.Fail(exception);
            if (_inspection is not null && revision == _revision && (exception is IOException or UnauthorizedAccessException ||
                JoinerExportFailure.From(exception)?.Code is JoinerExportError.SourceChanged or JoinerExportError.PlanChanged or
                    JoinerExportError.VideoVerificationUnavailable or JoinerExportError.VideoVerificationMismatch))
                InvalidateInspection();
            if (!export && revision != _revision)
                StatusText = Strings.String_Joiner_CheckAgain;
            else
                ShowFailure(exception);
        }
        finally
        {
            PendingOutput = null;
            _operation = null;
            _systemProgress = null;
            systemProgress?.Dispose();
            VerificationPercent = null;
            IsExporting = false;
            IsBusy = false;
        }
    }

    private async Task<string?> ConfirmAndChooseOutputAsync(string source, string container, JoinerExportInspection inspection,
        string[] changedCuts, CancellationToken token)
    {
        await ModalGate.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            if (!await ConfirmInspectionIfNeededAsync(inspection, changedCuts))
                return null;
            token.ThrowIfCancellationRequested();

            var extension = RemuxContainers.FileExtension(container, source);
            var file = await _dialogs.ShowSaveFileAtExportFolderAsync(this, new SaveFileDialogSettings
            {
                Title = Strings.String_Joiner_ChooseOutput,
                SuggestedFileName = Path.GetFileNameWithoutExtension(source) + "_joined." + extension,
                DefaultExtension = extension,
                Filters = [new(extension.ToUpperInvariant(), [extension])]
            }, Path.GetDirectoryName(source));
            return file?.Path?.LocalPath;
        }
        finally { ModalGate.Release(); }
    }

    // 导出时从预检确认到选择输出路径一直持有 ModalGate，避免关闭确认框插入。
    internal Task<bool> ConfirmInspectionIfNeededAsync(JoinerExportInspection inspection, string[] changedCuts)
    {
        if (!inspection.RequiresTranscode && changedCuts.Length == 0)
            return Task.FromResult(true);

        var heading = Strings.String_Joiner_ConfirmAdjusted;
        IEnumerable<string> changes = changedCuts;
        if (inspection.RequiresTranscode)
        {
            heading = changedCuts.Length == 0
                ? Strings.String_Joiner_ConfirmTranscode : Strings.String_Joiner_ConfirmTranscodeAndAdjusted;
            changes = inspection.Notices
                .Where(notice => notice is JoinerVideoBoundaryNotice or JoinerTransportBoundaryNotice
                    or JoinerVideoPatchNotice or JoinerAudioPatchNotice)
                .Select(JoinerText.FormatNotice);
            if (inspection.Notices.Any(notice => notice is JoinerAudioPatchNotice or JoinerVideoPatchNotice))
                changes = changes.Append(Strings.String_Joiner_CopyRemaining);
            changes = changes.Concat(changedCuts);
        }
        var details = string.Join(Environment.NewLine, changes);
        var message = details.Length > 0 ? heading + Environment.NewLine + Environment.NewLine + details : heading;
        return ConfirmInspectionAsync?.Invoke(message) ?? Task.FromResult(false);
    }

    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void Cancel() => _operation?.Cancel();

    private void ShowFailure(Exception exception)
    {
        HasError = true;
        StatusText = JoinerText.FormatError(exception);
        // 检查或导出期间只能在队列末尾追加条目，出错条目的序号不变。
        if (JoinerExportFailure.From(exception)?.UnmatchedEntry is { } index && index < Entries.Count)
            UnmatchedEntry = SelectedEntry = Entries[index];
    }

    private void OnLanguageChanged()
    {
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(CutModeText));
        OnPropertyChanged(nameof(QueueSummary));
        foreach (var entry in Entries)
            entry.RefreshLanguage();
    }

    internal void OnClosed()
    {
        if (IsClosed)
            return;
        IsClosed = true;
        _inspection = null;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _operation?.Cancel();
        Entries.CollectionChanged -= OnEntriesChanged;
        _queue.SourceInfoChanged -= RefreshOutputs;
        ((INotifyPropertyChanged)_queue).PropertyChanged -= OnQueuePropertyChanged;
        App.LocalizationService.LanguageChanged -= OnLanguageChanged;
        SetRangeEditing = null;
        ConfirmInspectionAsync = null;
        ConfirmOverwriteAsync = null;
        ConfirmClearAsync = null;
    }
}
