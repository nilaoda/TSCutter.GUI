using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Controls.ApplicationLifetimes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HanumanInstitute.MvvmDialogs;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Utils;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.ViewModels.Editing;

public enum BatchExportItemStatus
{
    Completed,
    Failed,
    NotRun
}

/// <summary>批量导出中的一项结果：成功时附导出记录与类型，失败时附错误说明。</summary>
public sealed class BatchExportResultEntry
{
    public required string OutputPath { get; init; }
    public BatchExportItemStatus Status { get; init; }
    public ExportRecord? Record { get; init; }
    public ExportKind? Kind { get; init; }
    public ExportModifiers Modifiers { get; init; }
    public int AudioDelayMs { get; init; }
    public TimeSpan Elapsed { get; init; }
    public string? ErrorText { get; init; }
}

public enum BatchExportCheckLevel
{
    None,
    Warning,
    Error
}

/// <summary>结果列表中的一行。</summary>
public sealed class BatchExportResultItem
{
    public required string OutputPath { get; init; }
    public string FileName => Path.GetFileName(OutputPath);
    public BatchExportItemStatus Status { get; init; }
    public bool IsCompleted => Status == BatchExportItemStatus.Completed;
    public bool IsFailed => Status == BatchExportItemStatus.Failed;
    public bool IsNotRun => Status == BatchExportItemStatus.NotRun;
    /// <summary>成功时为大小、耗时与导出类型；失败或未执行时为原因。</summary>
    public string DetailText { get; init; } = "";
    public string CheckText { get; init; } = "";
    public bool HasCheck => CheckText.Length > 0;
    public BatchExportCheckLevel CheckLevel { get; init; }
    public bool HasCheckWarning => CheckLevel == BatchExportCheckLevel.Warning;
    public bool HasCheckError => CheckLevel == BatchExportCheckLevel.Error;
    public bool HasCheckProblem => CheckLevel != BatchExportCheckLevel.None;
    public bool HasNormalCheck => HasCheck && !HasCheckProblem;
    public long? RecordId { get; init; }
    public long Size { get; init; }
    internal int SortGroup => Status switch
    {
        BatchExportItemStatus.Failed => 0,
        BatchExportItemStatus.Completed when CheckLevel == BatchExportCheckLevel.Error => 1,
        BatchExportItemStatus.Completed when CheckLevel == BatchExportCheckLevel.Warning => 2,
        BatchExportItemStatus.Completed => 3,
        _ => 4
    };
}

/// <summary>
/// 批量导出（导出队列、分别导出、按名称导出）结束后的汇总窗口：成功、失败、未执行的数量，总大小与用时，
/// 以及逐项的结果。失败和检测有问题的项排在前面；选中一项可打开导出记录中的对应记录。
/// </summary>
public partial class BatchExportResultWindowViewModel : ViewModelBase, IModalDialogViewModel
{
    private readonly IDialogService _dialogService;

    public BatchExportResultWindowViewModel(IDialogService dialogService) => _dialogService = dialogService;

    public bool? DialogResult { get; private set; }
    public event Action? RequestClose;

    public string Title { get; private set; } = "";
    public string HeadlineText { get; private set; } = "";
    public string CountsText { get; private set; } = "";
    public string TotalsText { get; private set; } = "";
    public bool HasTotals => TotalsText.Length > 0;
    public bool HasFailures { get; private set; }
    public bool HasCheckProblems { get; private set; }
    public bool ShowsSuccessIcon => !HasFailures && !HasCheckProblems && !Cancelled;
    public bool ShowsWarningIcon => !HasFailures && (HasCheckProblems || Cancelled);
    public bool Cancelled { get; private set; }
    public int CompletedCount { get; private set; }
    public int FailedCount { get; private set; }
    public int NotRunCount { get; private set; }
    public int CheckProblemCount { get; private set; }
    public IReadOnlyList<BatchExportResultItem> Items { get; private set; } = [];
    /// <summary>关闭后由调用方在导出记录中选中的记录。</summary>
    public long? RecordToShow { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ViewRecordCommand))]
    public partial BatchExportResultItem? SelectedItem { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = "";

    [ObservableProperty]
    public partial bool DontShowAgain { get; set; }

    internal void Initialize(IReadOnlyList<BatchExportResultEntry> entries, bool cancelled, TimeSpan elapsed)
    {
        var strings = LocalizationManager.Instance;
        Cancelled = cancelled;
        var items = entries.Select(entry => CreateItem(entry, strings)).ToList();
        CompletedCount = items.Count(item => item.IsCompleted);
        FailedCount = items.Count(item => item.IsFailed);
        NotRunCount = items.Count(item => item.IsNotRun);
        CheckProblemCount = items.Count(item => item.IsCompleted && item.HasCheckProblem);
        HasFailures = FailedCount > 0;
        HasCheckProblems = CheckProblemCount > 0;
        // 有问题的项排在前面，同组内保持导出顺序。
        Items = items.Select((item, index) => (item, index)).OrderBy(pair => pair.item.SortGroup)
            .ThenBy(pair => pair.index).Select(pair => pair.item).ToArray();
        SelectedItem = Items.FirstOrDefault(item => item.IsFailed || item.HasCheckProblem);

        Title = strings.String_BatchResult_Title;
        HeadlineText = cancelled ? strings.String_BatchResult_Cancelled
            : HasFailures ? string.Format(strings.String_BatchResult_Failed, FailedCount)
            : HasCheckProblems ? string.Format(strings.String_BatchResult_CheckProblems, CheckProblemCount)
            : string.Format(strings.String_BatchResult_Done, CompletedCount);
        var counts = new List<string> { string.Format(strings.String_BatchResult_CompletedCount, CompletedCount) };
        if (FailedCount > 0)
            counts.Add(string.Format(strings.String_BatchResult_FailedCount, FailedCount));
        if (NotRunCount > 0)
            counts.Add(string.Format(strings.String_BatchResult_NotRunCount, NotRunCount));
        if (CheckProblemCount > 0)
            counts.Add(string.Format(strings.String_BatchResult_CheckProblemCount, CheckProblemCount));
        CountsText = string.Join(" · ", counts);
        var size = items.Where(item => item.IsCompleted).Sum(item => item.Size);
        TotalsText = string.Format(strings.String_BatchResult_Totals, CommonUtil.FormatFileSize(size),
            ExportResultWindowViewModel.FormatElapsed(elapsed));
    }

    private static BatchExportResultItem CreateItem(BatchExportResultEntry entry, LocalizationManager strings)
    {
        if (entry.Status != BatchExportItemStatus.Completed)
            return new BatchExportResultItem
            {
                OutputPath = entry.OutputPath,
                Status = entry.Status,
                DetailText = entry.ErrorText ?? (entry.Status == BatchExportItemStatus.NotRun
                    ? strings.String_BatchResult_NotRun : strings.String_ExportResult_TitleFailure)
            };
        var record = entry.Record;
        var size = record?.FileSize ?? (File.Exists(entry.OutputPath) ? new FileInfo(entry.OutputPath).Length : 0);
        var parts = new List<string> { CommonUtil.FormatFileSize(size), ExportResultWindowViewModel.FormatElapsed(entry.Elapsed) };
        if ((record?.Kind ?? entry.Kind) is { } kind)
            parts.AddRange(ExportRecordView.FormatTags(kind, record?.Modifiers ?? entry.Modifiers,
                record?.AudioDelayMs ?? entry.AudioDelayMs, strings));
        var checkText = "";
        var level = BatchExportCheckLevel.None;
        if (record is not null && record.CheckApplicable && record.CheckEnabled)
        {
            checkText = $"{strings.String_Export_Check_Title}: {ExportRecordView.BuildCheckStatus(record, strings, out _, out _)}";
            level = record.CheckState == TsExportCheckState.Failed || record.CheckVerdict == TsCheckVerdict.Error
                ? BatchExportCheckLevel.Error
                : record.CheckVerdict == TsCheckVerdict.Warning ? BatchExportCheckLevel.Warning : BatchExportCheckLevel.None;
        }
        return new BatchExportResultItem
        {
            OutputPath = entry.OutputPath,
            Status = BatchExportItemStatus.Completed,
            DetailText = string.Join(" · ", parts),
            CheckText = checkText,
            CheckLevel = level,
            RecordId = record?.Id,
            Size = size
        };
    }

    private bool CanViewRecord() => SelectedItem?.RecordId is not null;

    [RelayCommand(CanExecute = nameof(CanViewRecord))]
    private void ViewRecord()
    {
        if (SelectedItem?.RecordId is not { } id)
            return;
        RecordToShow = id;
        Close();
    }

    public bool CanOpenFolder => Items.Any(item => item.IsCompleted);

    [RelayCommand]
    private void OpenFolder()
    {
        // 选中的项有文件时定位到它，否则定位到第一个导出成功的文件。
        var path = SelectedItem is { IsCompleted: true } selected && File.Exists(selected.OutputPath)
            ? selected.OutputPath
            : Items.FirstOrDefault(item => item.IsCompleted && File.Exists(item.OutputPath))?.OutputPath;
        if (path is null)
        {
            StatusText = LocalizationManager.Instance.String_Export_Records_FileChanged;
            return;
        }
        CommonUtil.OpenFileLocation(path);
    }

    [RelayCommand]
    private async Task CopySummaryAsync()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            desktop.MainWindow?.Clipboard is not { } clipboard)
            return;
        await clipboard.SetTextAsync(BuildSummaryText());
        StatusText = LocalizationManager.Instance.String_Export_Records_Copied;
    }

    /// <summary>标题、数量、总大小与用时，然后每项一行：结果、文件名与说明，检测结论另起一行。</summary>
    internal string BuildSummaryText()
    {
        var builder = new StringBuilder();
        builder.AppendLine(HeadlineText);
        builder.AppendLine(CountsText);
        builder.AppendLine(TotalsText);
        foreach (var item in Items)
        {
            var mark = item.IsCompleted ? "✓" : item.IsFailed ? "✗" : "–";
            builder.AppendLine($"{mark} {item.FileName} — {item.DetailText}");
            if (item.HasCheck)
                builder.AppendLine($"    {item.CheckText}");
        }
        return builder.ToString().TrimEnd();
    }

    [RelayCommand]
    private void Close()
    {
        DialogResult = true;
        RequestClose?.Invoke();
    }
}
