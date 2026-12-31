using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Classic.CommonControls.Dialogs;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.FrameworkDialogs;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels.Editing.Export;

namespace TSCutter.GUI.ViewModels.Editing;

/// <summary>
/// 导出队列窗口：调整条目的顺序和保存位置，导出全部或选中的条目。导出期间主窗口仍可编辑、加入新条目或换成另一份工程，
/// 都不影响已经开始的导出。
/// </summary>
public sealed partial class ExportQueueWindowViewModel : ViewModelBase
{
    private readonly IDialogService dialogs;
    private readonly ExportResultsViewModel results;
    private Task exporting = Task.CompletedTask;
    private bool isStopping;

    internal ExportQueueWindowViewModel(IEditorContext context, IDialogService dialogs, IConfigurationService configService,
        CutModeViewModel cutMode, ExportQueueViewModel queue)
    {
        this.dialogs = dialogs;
        Queue = queue;
        Preparation = new ExportPreparationViewModel(context, dialogs, cutMode, this);
        results = new ExportResultsViewModel(context, dialogs, configService, Preparation, this);
        SelectedItems.CollectionChanged += (_, _) => RefreshCommands();
        queue.Changed += RefreshCommands;
        App.LocalizationService.LanguageChanged += OnLanguageChanged;
    }

    public ExportQueueViewModel Queue { get; }
    public ExportPreparationViewModel Preparation { get; }
    public ObservableCollection<ExportQueueItem> SelectedItems { get; } = [];
    public bool IsClosed { get; private set; }

    /// <summary>正在检查或导出，此时不能调整条目；导出完成、显示结果时已经结束。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    public partial bool IsExporting { get; private set; }

    public bool CanEdit => !IsExporting;

    public string ExportSelectedText => string.Format(LocalizationManager.Instance.String_ExportQueue_ExportSelected, SelectedItems.Count);

    /// <summary>需要关闭这个窗口上的进度与提示。</summary>
    internal event Action? CloseDialogsRequested;

    partial void OnIsExportingChanged(bool value) => RefreshCommands();

    private bool HasItems => CanEdit && Queue.HasItems;
    private bool HasSelection => CanEdit && SelectedItems.Count > 0;
    private int SelectedIndex => CanEdit && SelectedItems.Count == 1 ? Queue.Items.IndexOf(SelectedItems[0]) : -1;
    private bool CanMoveUp => SelectedIndex > 0;
    private bool CanMoveDown => SelectedIndex is >= 0 and var index && index < Queue.Count - 1;

    private void RefreshCommands()
    {
        OnPropertyChanged(nameof(ExportSelectedText));
        ChangeOutputCommand.NotifyCanExecuteChanged();
        RemoveCommand.NotifyCanExecuteChanged();
        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
        ClearCommand.NotifyCanExecuteChanged();
        ExportCommand.NotifyCanExecuteChanged();
        ExportSelectedCommand.NotifyCanExecuteChanged();
    }

    /// <summary>选中一项时重新选择文件名和位置；选中几项时选择文件夹，文件名不变。</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task ChangeOutputAsync()
    {
        var items = SelectedItems.ToArray();
        // 选择期间主窗口可能换成另一份工程，不改已经不在队列中的条目。
        bool IsCurrent() => !IsClosed && Queue.Items.ToHashSet().IsSupersetOf(items);
        if (items.Length == 1)
        {
            await Queue.ChangeOutputAsync(this, items[0], IsCurrent);
            return;
        }
        var folder = await dialogs.ShowOpenFolderAtExportFolderAsync(this,
            new OpenFolderDialogSettings { Title = LocalizationManager.Instance.String_Transcoder_Output_Choose }, null);
        if (folder?.LocalPath is { Length: > 0 } path && IsCurrent())
            Queue.MoveOutputs(items, path);
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Remove()
    {
        var items = Queue.Items.Where(SelectedItems.ToHashSet().Contains).ToArray();
        if (items.Length == 0)
            return;
        var next = Queue.Items.IndexOf(items[0]);
        SelectedItems.Clear();
        Queue.Remove(items);
        // 接着选中相邻的一项，可以连续移除。
        if (Queue.HasItems)
            SelectedItems.Add(Queue.Items[Math.Min(next, Queue.Count - 1)]);
    }

    [RelayCommand(CanExecute = nameof(CanMoveUp))]
    private void MoveUp() => Move(-1);

    [RelayCommand(CanExecute = nameof(CanMoveDown))]
    private void MoveDown() => Move(1);

    private void Move(int offset)
    {
        var item = SelectedItems[0];
        var index = Queue.Items.IndexOf(item);
        Queue.Items.Move(index, index + offset);
        // 列表移动条目时可能取消它的选中。
        if (SelectedItems.Count != 1 || SelectedItems[0] != item)
        {
            SelectedItems.Clear();
            SelectedItems.Add(item);
        }
    }

    [RelayCommand(CanExecute = nameof(HasItems))]
    private async Task ClearAsync()
    {
        var items = Queue.Items.ToArray();
        if (await WindowMessages.ConfirmAsync(this, LocalizationManager.Instance.String_ExportQueue_ConfirmClear,
                LocalizationManager.Instance.String_ExportQueue, MessageBoxIcon.Warning) && !IsClosed)
            // 确认期间从主窗口加入的条目保留。
            Queue.Remove(items);
    }

    [RelayCommand(CanExecute = nameof(HasItems))]
    private Task ExportAsync() => StartExport(Queue.Items.ToArray());

    /// <summary>只导出选中的条目，仍按队列中的顺序。</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private Task ExportSelectedAsync() => StartExport(Queue.Items.Where(SelectedItems.ToHashSet().Contains).ToArray());

    private async Task StartExport(ExportQueueItem[] submitted)
    {
        if (submitted.Length == 0 || IsExporting)
            return;
        var output = dialogs.CreateViewModel<OutputWindowViewModel>();
        output.ProgressOwner = this;
        var task = RunExportAsync(submitted, output);
        exporting = task;
        // 退出程序时停止的导出不再显示结果。
        if (await task && !isStopping)
            await results.ShowBatchAsync(output);
    }

    /// <summary>检查后导出并更新条目；没有开始导出时返回 false。</summary>
    private async Task<bool> RunExportAsync(ExportQueueItem[] submitted, OutputWindowViewModel output)
    {
        // 新加入的条目不影响这次导出；条目被移走或窗口已关闭时，检查完也不再开始。
        bool IsCurrent() => !IsClosed && !isStopping && Queue.Items.ToHashSet().IsSupersetOf(submitted);
        // 列表中标出正在写的一项，写完后先显示完成或失败，全部结束后再移除完成的条目。
        var current = -1;
        void ShowCurrentTask()
        {
            if (current >= 0)
                submitted[current].Status = output.FailedTaskIndices.Contains(current) ? ClipExportStatus.Failed : ClipExportStatus.Done;
            current = output.CurrentTaskIndex < submitted.Length ? output.CurrentTaskIndex : -1;
            if (current < 0)
                return;
            submitted[current].ErrorText = "";
            submitted[current].Status = ClipExportStatus.Exporting;
        }
        void OnOutputChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(OutputWindowViewModel.CurrentTaskIndex))
                ShowCurrentTask();
        }

        IsExporting = true;
        try
        {
            output.SetBatchTasks(submitted.Select(ExportQueueViewModel.CreateTask).ToList());
            if (!await Preparation.PrepareSourcesAsync(output, IsCurrent) || !await Preparation.ConfirmSpaceAsync(output, IsCurrent))
                return false;
            ShowCurrentTask();
            output.PropertyChanged += OnOutputChanged;
            await dialogs.ShowDialogAsync(this, output);
            // 进度窗口关闭时导出任务可能还在收尾，等它结束再允许下一次导出。
            await (output.OutputCommand.ExecutionTask ?? Task.CompletedTask);
            output.PropertyChanged -= OnOutputChanged;
            await Queue.ApplyResultsAsync(submitted, output);
            return true;
        }
        finally { IsExporting = false; }
    }

    /// <summary>退出程序前停止正在进行的检查或导出，等当前任务清理完；已完成的条目从队列中移除，其余保留。</summary>
    internal async Task StopAsync()
    {
        isStopping = true;
        try
        {
            Preparation.Cancel();
            CloseDialogsRequested?.Invoke();
            await exporting;
        }
        finally { isStopping = false; }
    }

    private void OnLanguageChanged() => OnPropertyChanged(nameof(ExportSelectedText));

    internal void OnClosed()
    {
        IsClosed = true;
        Preparation.Cancel();
        Queue.Changed -= RefreshCommands;
        App.LocalizationService.LanguageChanged -= OnLanguageChanged;
    }
}
