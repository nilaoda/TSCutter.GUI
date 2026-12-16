using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Classic.CommonControls.Dialogs;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Utils;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels.Editing;

namespace TSCutter.GUI.ViewModels;

// 导出结束后的结果窗口：单个导出（保存片段、合并导出、删除模式导出）显示单个结果，
// 批量导出（导出队列、分别导出、按名称导出）显示汇总。
public partial class MainWindowViewModel
{
    /// <summary>
    /// 显示导出结果：成功时（未在设置中关闭）显示文件、大小、耗时与检测结论，失败时总是显示错误说明；取消不显示。
    /// 调用方应先完成片段状态的更新，再调用本方法。
    /// </summary>
    private async Task ShowExportResultAsync(OutputWindowViewModel output, string outputPath, string contentText,
        params string[] extraTags)
    {
        if (output.Exception is null && output.DialogResult != true)
            return;
        var success = output.Exception is null && File.Exists(outputPath);
        if (success && !_configService.CurrentConfig.ShowExportResult)
            return;
        var outcome = output.Outcomes.LastOrDefault(item => PathsEqual(item.OutputPath, outputPath));
        var record = success && outcome?.RecordId is { } id ? App.ExportRecordRegistry?.Find(id) : null;
        if (output.Exception is { } exception)
            Console.WriteLine(exception);
        var viewModel = new ExportResultWindowViewModel(_dialogService);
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
            ErrorText = output.Exception is { } error ? FormatMergeError(error) : null
        });
        await _dialogService.ShowDialogAsync(this, viewModel);
        if (success && viewModel.DontShowAgain)
        {
            _configService.CurrentConfig.ShowExportResult = false;
            _configService.Save();
        }
    }

    /// <summary>
    /// 显示批量导出的汇总：有失败时总是显示，全部成功时按设置决定；一项都没执行（例如开始前取消）时不显示。
    /// 开始前的检查出错、没有任何任务执行时，仍以错误框说明。调用方应先完成片段或队列状态的更新。
    /// </summary>
    private async Task ShowBatchExportResultAsync(OutputWindowViewModel output)
    {
        var strings = LocalizationManager.Instance;
        var completed = output.CompletedTaskIndices.ToHashSet();
        var failed = output.FailedTaskIndices.ToHashSet();
        if (completed.Count == 0 && failed.Count == 0)
        {
            if (output.Exception is { } exception)
                await ShowMessageAsync(FormatMergeError(exception), strings.String_Error, MessageBoxIcon.Error);
            return;
        }
        if (failed.Count == 0 && !_configService.CurrentConfig.ShowExportResult)
            return;
        var tasks = output.BatchTasks;
        var entries = new List<BatchExportResultEntry>(tasks.Count);
        for (var index = 0; index < tasks.Count; index++)
        {
            var path = tasks[index].DestinationPath;
            if (completed.Contains(index))
            {
                var outcome = output.Outcomes.LastOrDefault(item => item.Success && PathsEqual(item.OutputPath, path));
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
                        : error is not null ? FormatMergeError(error) : null
                });
            }
            else
                entries.Add(new BatchExportResultEntry { OutputPath = path, Status = BatchExportItemStatus.NotRun });
        }
        var viewModel = new BatchExportResultWindowViewModel(_dialogService);
        viewModel.Initialize(entries, output.BatchCancelled, output.BatchElapsed);
        await _dialogService.ShowDialogAsync(this, viewModel);
        if (!viewModel.HasFailures && viewModel.DontShowAgain)
        {
            _configService.CurrentConfig.ShowExportResult = false;
            _configService.Save();
        }
        if (viewModel.RecordToShow is { } recordId)
            ShowExportRecordsInternal(recordId);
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

    private static string FormatExportDuration(double seconds) =>
        string.Format(LocalizationManager.Instance.String_ExportResult_Duration, CommonUtil.FormatSeconds(Math.Max(0, seconds)));

    /// <summary>片段覆盖的总时长：按时间合并重叠部分，未标记终点的片段算到文件结尾。</summary>
    private double ClipsDuration(IEnumerable<PickedClip> clips)
    {
        var total = 0.0;
        var covered = double.NegativeInfinity;
        foreach (var (start, end) in clips.Select(clip => (clip.StartTime, clip.EndPosition < 0 ? DurationMax : clip.EndTime))
                     .OrderBy(range => range.StartTime))
        {
            var from = Math.Max(start, covered);
            if (end > from)
                total += end - from;
            covered = Math.Max(covered, end);
        }
        return total;
    }
}
