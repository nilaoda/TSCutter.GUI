using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Editing;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.GUI.Models.TransportStream.Processing;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Utils.Files;

namespace TSCutter.GUI.ViewModels.Editing;

internal sealed record TsProgramTableWarning(string OutputPath, TsProgramTableRecovery? Recovery);

public partial class OutputWindowViewModel
{
    internal Func<IReadOnlyList<string>, CancellationToken, Task<ProgramTablesChoice>>? ConfirmProgramTableWarningAsync { get; set; }
    private bool checkingProgramTables;
    private bool programTablesPrepared;
    private ProgramTablesChoice programTableChoice;
    // 缺表检查与时间戳检查共用，同一帧精确剪辑只准备一次。
    private ClipExportPreflight? _preflight;
    /// <summary>缺少节目表、需要用户决定的输出。</summary>
    internal IReadOnlyList<TsProgramTableWarning> ProgramTableWarnings { get; private set; } = [];
    // 按设置自动补充节目表的输出，不询问。
    private IReadOnlyList<TsProgramTableWarning> automaticTables = [];
    // 检查时读取一次设置，同一次导出中保持不变。
    private bool supplementsTables = true;

    private static bool ResolveSupplementTables() => App.ConfigService?.CurrentConfig.TsSupplementTables ?? true;

    internal bool AddsProgramTablesTo(string path) => FindTables(automaticTables, path) is not null ||
        programTableChoice == ProgramTablesChoice.Supplement && FindTables(ProgramTableWarnings, path) is not null;

    /// <summary>
    /// 输出对应的检查结果。批量导出按输出路径对应；单个与合并导出只有一个输出，目标可在检查之后选择，取唯一的一项。
    /// </summary>
    private TsProgramTableWarning? FindTables(IReadOnlyList<TsProgramTableWarning> items, string path) => IsBatchMode
        ? items.FirstOrDefault(item => MediaFileUtil.PathComparer.Equals(item.OutputPath, path))
        : items.FirstOrDefault();

    /// <summary>应用自动补充或用户的选择；检查时没有发现缺表的输出不变。</summary>
    private ClipExportJob ApplyProgramTables(ClipExportJob job)
    {
        if (FindTables(automaticTables, job.OutputPath) is { } automatic)
            return job.WithProgramTables(ProgramTablesChoice.Supplement, automatic.Recovery);
        return programTableChoice != ProgramTablesChoice.Cancel && FindTables(ProgramTableWarnings, job.OutputPath) is { } warning
            ? job.WithProgramTables(programTableChoice, warning.Recovery)
            : job;
    }

    internal void SetProgramTableChoice(IReadOnlyList<string> missing, ProgramTablesChoice choice)
    {
        if (choice == ProgramTablesChoice.Supplement && ProgramTableWarnings.Any(item => item.Recovery is not { CanSupplement: true }) ||
            choice == ProgramTablesChoice.CurrentProgram &&
            (ProgramTableWarnings.Count == 0 || ProgramTableWarnings.Any(item => item.Recovery is not { CanExportCurrentProgram: true })))
            throw new TsClipMergeException(TsClipMergeErrorCode.ProgramTablesUnavailable);
        programTableChoice = choice;
        programTablesPrepared = choice != ProgramTablesChoice.Cancel;
    }

    /// <summary>
    /// 检查本次导出各输出的剪辑起点附近是否缺少节目表，返回需要用户决定的输出路径；设置为自动补充时，
    /// 能补充的输出不在其中。检查前固定导出项快照，
    /// 检查过程不读取界面集合，也不阻塞界面线程；批量导出中单项读取出错时留给导出时报告，其他项继续检查。
    /// </summary>
    internal Task<IReadOnlyList<string>> FindMissingProgramTablesAsync(
        IProgress<ExportPreparationProgress>? progress, CancellationToken token)
    {
        ProgramTableWarnings = [];
        automaticTables = [];
        supplementsTables = ResolveSupplementTables();
        var preflight = _preflight = new ClipExportPreflight();
        var jobs = PreparationJobs();
        if (jobs.All(job => !job.ChecksProgramTables))
            return Task.FromResult<IReadOnlyList<string>>([]);
        var batch = IsBatchMode;
        return Task.Run<IReadOnlyList<string>>(async () =>
        {
            var missing = await preflight.FindMissingProgramTablesAsync(jobs, batch,
                progress is null ? null : value => progress.Report(new(value.Done, value.Total, value.Name)),
                (_, exception) => Console.Error.WriteLine($"Program table check skipped: {exception.Message}"),
                token).ConfigureAwait(false);
            var found = missing.ToLookup(item => supplementsTables && item.Recovery is { CanSupplement: true },
                item => new TsProgramTableWarning(jobs[item.Index].OutputPath, item.Recovery));
            automaticTables = found[true].ToArray();
            ProgramTableWarnings = found[false].ToArray();
            return ProgramTableWarnings.Select(item => item.OutputPath).ToArray();
        }, token);
    }

    private async Task<bool> CheckProgramTablesAsync()
    {
        if (programTablesPrepared)
            return true;
        checkingProgramTables = true;
        try
        {
            var missing = await FindMissingProgramTablesAsync(null, _cts.Token);
            _cts.Token.ThrowIfCancellationRequested();
            var choice = missing.Count == 0 ? ProgramTablesChoice.Keep :
                ConfirmProgramTableWarningAsync is null ? ProgramTablesChoice.Cancel :
                    await ConfirmProgramTableWarningAsync(missing.Select(Path.GetFileName).ToArray()!, _cts.Token);
            _cts.Token.ThrowIfCancellationRequested();
            if (choice != ProgramTablesChoice.Cancel)
            {
                SetProgramTableChoice(missing, choice);
                return true;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { Exception = exception; }
        finally { checkingProgramTables = false; }
        DialogResult = false;
        RequestClose?.Invoke();
        return false;
    }
}
