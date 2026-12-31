using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Classic.CommonControls.Dialogs;
using CommunityToolkit.Mvvm.Input;
using HanumanInstitute.MvvmDialogs;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.ViewModels.Editing.Export;

/// <summary>
/// 导出结束后的处理：把结果记录到片段上，并显示结果窗口。单个导出（保存片段、合并导出、删除模式导出）显示单个结果，
/// 批量导出（导出队列、分别导出、按名称导出）显示汇总。
/// </summary>
public sealed partial class ExportResultsViewModel
{
    private readonly IEditorContext context;
    private readonly IDialogService dialogs;
    private readonly IConfigurationService configService;
    private readonly ExportPreparationViewModel preparation;
    private readonly INotifyPropertyChanged owner;

    /// <param name="owner">发起导出的窗口，结果窗口以它为所属窗口；为 null 时是主窗口。</param>
    internal ExportResultsViewModel(IEditorContext context, IDialogService dialogs, IConfigurationService configService,
        ExportPreparationViewModel preparation, INotifyPropertyChanged? owner = null)
    {
        this.context = context;
        this.dialogs = dialogs;
        this.configService = configService;
        this.preparation = preparation;
        this.owner = owner ?? context;
    }

    /// <summary>
    /// 显示导出结果：成功时（未在设置中关闭）显示文件、大小、耗时与检测结论，失败时总是显示错误说明；取消不显示。
    /// 调用方应先完成片段状态的更新，再调用本方法。
    /// </summary>
    internal async Task ShowAsync(OutputWindowViewModel output, string outputPath, string contentText, params string[] extraTags)
    {
        if (output.Exception is null && output.DialogResult != true)
            return;
        var success = output.Exception is null && File.Exists(outputPath);
        if (success && !configService.CurrentConfig.ShowExportResult)
            return;
        var outcome = output.Outcomes.LastOrDefault(item => MediaFileUtil.PathsEqual(item.OutputPath, outputPath));
        var record = success && outcome?.RecordId is { } id ? App.ExportRecordRegistry?.Find(id) : null;
        if (output.Exception is { } exception)
            Console.WriteLine(exception);
        var viewModel = new ExportResultWindowViewModel(dialogs);
        viewModel.Initialize(new ExportResultInfo
        {
            OutputPath = outputPath,
            Success = success,
            Record = record,
            Kind = outcome?.Kind,
            Modifiers = outcome?.Modifiers ?? ExportModifiers.None,
            AudioDelayMs = outcome?.AudioDelayMs ?? 0,
            Elapsed = outcome?.Elapsed ?? record?.Elapsed ?? TimeSpan.Zero,
            ExtraTags = extraTags,
            ContentText = contentText,
            ReencodeText = success ? FormatReencodeSummary(output.LastFrameAccurateProgress) : null,
            ErrorText = output.Exception is { } error ? ExportErrorText.Format(error) : null
        });
        await dialogs.ShowDialogAsync(owner, viewModel);
        if (success && viewModel.DontShowAgain)
            StopShowingResults();
    }

    /// <summary>
    /// 显示批量导出的汇总：有失败时总是显示，全部成功时按设置决定；一项都没执行（例如开始前取消）时不显示。
    /// 开始前的检查出错、没有任何任务执行时，仍以错误框说明。调用方应先完成片段或队列状态的更新。
    /// </summary>
    internal async Task ShowBatchAsync(OutputWindowViewModel output)
    {
        var strings = LocalizationManager.Instance;
        var completed = output.CompletedTaskIndices.ToHashSet();
        var failed = output.FailedTaskIndices.ToHashSet();
        if (completed.Count == 0 && failed.Count == 0)
        {
            if (output.Exception is { } exception)
                await WindowMessages.ShowAsync(owner, ExportErrorText.Format(exception), strings.String_Error, MessageBoxIcon.Error);
            return;
        }
        if (failed.Count == 0 && !configService.CurrentConfig.ShowExportResult)
            return;
        var tasks = output.BatchTasks;
        var entries = new List<BatchExportResultEntry>(tasks.Count);
        for (var index = 0; index < tasks.Count; index++)
        {
            var path = tasks[index].DestinationPath;
            if (completed.Contains(index))
            {
                var outcome = output.Outcomes.LastOrDefault(item => item.Success && MediaFileUtil.PathsEqual(item.OutputPath, path));
                entries.Add(new BatchExportResultEntry
                {
                    OutputPath = path,
                    Status = BatchExportItemStatus.Completed,
                    Record = outcome?.RecordId is { } id ? App.ExportRecordRegistry?.Find(id) : null,
                    Kind = outcome?.Kind,
                    Modifiers = outcome?.Modifiers ?? ExportModifiers.None,
                    AudioDelayMs = outcome?.AudioDelayMs ?? 0,
                    Elapsed = outcome?.Elapsed ?? TimeSpan.Zero
                });
            }
            else if (failed.Contains(index))
            {
                var error = output.TaskErrors.GetValueOrDefault(index);
                if (error is not null)
                    Console.WriteLine(error);
                entries.Add(new BatchExportResultEntry
                {
                    OutputPath = path,
                    Status = BatchExportItemStatus.Failed,
                    ErrorText = output.SkippedTaskIndices.Contains(index) ? strings.String_BatchResult_Skipped
                        : error is not null ? ExportErrorText.Format(error) : null
                });
            }
            else
                entries.Add(new BatchExportResultEntry { OutputPath = path, Status = BatchExportItemStatus.NotRun });
        }
        var viewModel = new BatchExportResultWindowViewModel(dialogs);
        viewModel.Initialize(entries, output.BatchCancelled, output.BatchElapsed);
        await dialogs.ShowDialogAsync(owner, viewModel);
        if (!viewModel.HasFailures && viewModel.DontShowAgain)
            StopShowingResults();
        if (viewModel.RecordToShow is { } recordId)
            ShowRecords(recordId);
    }

    private void StopShowingResults()
    {
        configService.CurrentConfig.ShowExportResult = false;
        configService.Save();
    }

    /// <summary>智能剪辑的重新编码汇总：累计重新编码的帧数，以及按计划时长计算的无需重新编码比例。</summary>
    private static string? FormatReencodeSummary(FrameAccurateExportProgress? progress)
    {
        if (progress is null)
            return null;
        var encode = progress.Plan.Where(part => part.Kind == FrameAccuratePartKind.Encode).Sum(part => part.Duration);
        var copy = progress.Plan.Where(part => part.Kind == FrameAccuratePartKind.Copy).Sum(part => part.Duration);
        return string.Format(LocalizationManager.Instance.String_ExportResult_ReencodeSummary,
            progress.EncodedFrames, OutputWindowViewModel.CopiedPercent(encode, copy));
    }

    /// <summary>记录片段单独导出的结果文件。</summary>
    internal static void Record(PickedClip clip, string outputPath, IReadOnlyList<ExportTaskOutcome> outcomes)
    {
        clip.ExportStatus = ClipExportStatus.Done;
        clip.MergedOutput = null;
        clip.OutputFileInfo = new FileInfo(outputPath);
        clip.ExportCheck = BuildCheck(outputPath, outcomes);
    }

    /// <summary>
    /// 所有片段指向同一输出文件，用于显示总大小和恢复项目状态；<paramref name="removed"/> 表示片段是被删除的范围。
    /// </summary>
    internal static void RecordShared(PickedClip[] clips, string outputPath, IReadOnlyList<ExportTaskOutcome> outcomes,
        bool removed = false)
    {
        var group = new MergedClipOutput(Guid.NewGuid().ToString("N"), clips.Length, removed);
        var check = BuildCheck(outputPath, outcomes);
        foreach (var clip in clips)
        {
            clip.MergedOutput = group;
            clip.OutputFileInfo = new FileInfo(outputPath);
            clip.ExportStatus = ClipExportStatus.Done;
            clip.ExportCheck = check;
        }
    }

    /// <summary>把导出结果表中的检测结论整理成片段上的轻量入口数据；找不到记录时返回 null。</summary>
    private static ClipExportCheck? BuildCheck(string outputPath, IReadOnlyList<ExportTaskOutcome> outcomes)
    {
        if (App.ExportRecordRegistry is not { } registry)
            return null;
        foreach (var outcome in outcomes)
        {
            if (!outcome.Success || outcome.RecordId is null ||
                !MediaFileUtil.PathsEqual(outcome.OutputPath, outputPath))
                continue;
            var record = registry.Find(outcome.RecordId.Value);
            if (record is null)
                return null;
            return new ClipExportCheck
            {
                RecordId = record.Id,
                CheckEnabled = record.CheckEnabled,
                CheckApplicable = record.CheckApplicable,
                CheckState = record.CheckState,
                Verdict = record.CheckVerdict,
                ErrorCount = record.ErrorCount,
                WarningCount = record.WarningCount,
            };
        }
        return null;
    }

    /// <summary>导出被取消或失败后，清除片段上已不存在的输出文件记录。</summary>
    internal async Task ForgetMissingAsync(IEnumerable<string> outputPaths)
    {
        var paths = outputPaths.ToArray();
        var snapshots = context.Clips.Where(clip => clip.OutputFileInfo is not null)
            .Select(clip => (Clip: clip, File: clip.OutputFileInfo!)).ToArray();
        if (snapshots.Length == 0) return;
        var missing = await preparation.RunAsync((progress, token) => Task.Run(() =>
        {
            var cache = new Dictionary<string, string>(MediaFileUtil.PathComparer);
            string Canonical(string path)
            {
                if (!cache.TryGetValue(path, out var result)) cache[path] = result = MediaFileUtil.CanonicalPath(path);
                return result;
            }
            var missingPaths = new HashSet<string>(MediaFileUtil.PathComparer);
            for (var i = 0; i < paths.Length; i++)
            {
                if (!File.Exists(paths[i])) missingPaths.Add(Canonical(paths[i]));
                if (i % 128 == 0 || i + 1 == paths.Length)
                    progress.Report(new(i + 1, paths.Length, Path.GetFileName(paths[i])));
            }
            return missingPaths.Count == 0 ? [] : snapshots.Where(item => missingPaths.Contains(Canonical(item.File.FullName))).ToArray();
        }, token), caption: LocalizationManager.Instance.String_TsExport_UpdatingResults, canCancel: false);
        // 等待磁盘检查时用户可能已修改片段，只清除仍指向原记录的引用。
        foreach (var item in missing)
            if (ReferenceEquals(item.Clip.OutputFileInfo, item.File)) item.Clip.InvalidateExport();
    }

    /// <summary>打开片段对应的导出记录。</summary>
    [RelayCommand]
    private void OpenClipRecord(object? parameter)
    {
        if (parameter is PickedClip { ExportCheck: { } check })
            ShowRecords(check.RecordId);
    }

    [RelayCommand]
    private void ShowAllRecords() => ShowRecords(null);

    private void ShowRecords(long? selectRecordId)
    {
        var viewModel = dialogs.CreateViewModel<ExportRecordsWindowViewModel>();
        if (selectRecordId is { } id)
            viewModel.SelectRecord(id);
        dialogs.Show(context, viewModel);
    }
}
