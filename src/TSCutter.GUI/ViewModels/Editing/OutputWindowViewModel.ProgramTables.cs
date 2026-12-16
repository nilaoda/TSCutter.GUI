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
    internal IReadOnlyList<TsProgramTableWarning> ProgramTableWarnings { get; private set; } = [];

    internal bool AddsProgramTablesTo(string path) =>
        programTableChoice == ProgramTablesChoice.Supplement && WarningFor(path) is not null;

    /// <summary>
    /// 输出对应的缺表提示。批量导出按输出路径对应；单个与合并导出只有一个输出，目标可在检查之后选择，取唯一的提示。
    /// </summary>
    private TsProgramTableWarning? WarningFor(string path) => IsBatchMode
        ? ProgramTableWarnings.FirstOrDefault(item => MediaFileUtil.PathComparer.Equals(item.OutputPath, path))
        : ProgramTableWarnings.FirstOrDefault();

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
    /// 检查本次导出各输出的剪辑起点附近是否缺少节目表，返回缺表的输出路径。检查前固定导出项快照，
    /// 检查过程不读取界面集合，也不阻塞界面线程；批量导出中单项读取出错时留给导出时报告，其他项继续检查。
    /// </summary>
    internal Task<IReadOnlyList<string>> FindMissingProgramTablesAsync(
        IProgress<ExportPreparationProgress>? progress, CancellationToken token)
    {
        ProgramTableWarnings = [];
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
            ProgramTableWarnings = missing.Select(item => new TsProgramTableWarning(jobs[item.Index].OutputPath, item.Recovery))
                .ToArray();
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
