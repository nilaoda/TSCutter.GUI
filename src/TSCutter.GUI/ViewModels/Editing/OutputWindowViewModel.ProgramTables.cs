using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Editing;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.GUI.Models.TransportStream.Processing;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Utils.Files;

namespace TSCutter.GUI.ViewModels.Editing;

internal enum TsProgramTableExportChoice { Cancel, Original, Supplement, CurrentProgram }
internal sealed record TsProgramTableWarning(string OutputPath, TsProgramTableRecovery? Recovery);

public partial class OutputWindowViewModel
{
    internal Func<IReadOnlyList<string>, CancellationToken, Task<TsProgramTableExportChoice>>? ConfirmProgramTableWarningAsync { get; set; }
    private bool checkingProgramTables;
    private bool programTablesPrepared;
    private bool supplementOutput;
    private readonly HashSet<string> supplementOutputs = [];
    private TsProgramTableExportChoice programTableChoice;
    internal IReadOnlyList<TsProgramTableWarning> ProgramTableWarnings { get; private set; } = [];

    internal bool AddsProgramTablesTo(string path) => IsBatchMode ? supplementOutputs.Contains(path) : supplementOutput;

    private TsProgramTableRecovery? RecoveryForOutput(string path) => IsBatchMode
        ? ProgramTableWarnings.FirstOrDefault(item => MediaFileUtil.PathComparer.Equals(item.OutputPath, path))?.Recovery
        : ProgramTableWarnings.FirstOrDefault()?.Recovery;

    private int? RecoveredProgramFor(string path) => programTableChoice == TsProgramTableExportChoice.CurrentProgram
        ? RecoveryForOutput(path)?.CurrentProgramId : null;

    private void ValidateRecoveredProgram(string source, string output)
    {
        if (RecoveredProgramFor(output) is not null)
            RecoveryForOutput(output)!.ValidateSource(source);
    }

    internal void SetProgramTableChoice(IReadOnlyList<string> missing, TsProgramTableExportChoice choice)
    {
        if (choice == TsProgramTableExportChoice.Supplement && ProgramTableWarnings.Any(item => item.Recovery is not { CanSupplement: true }) ||
            choice == TsProgramTableExportChoice.CurrentProgram &&
            (ProgramTableWarnings.Count == 0 || ProgramTableWarnings.Any(item => item.Recovery is not { CanExportCurrentProgram: true })))
            throw new TsClipMergeException(TsClipMergeErrorCode.ProgramTablesUnavailable);
        programTableChoice = choice;
        supplementOutput = !IsBatchMode && choice == TsProgramTableExportChoice.Supplement;
        supplementOutputs.Clear();
        if (IsBatchMode && choice == TsProgramTableExportChoice.Supplement)
            supplementOutputs.UnionWith(missing);
        programTablesPrepared = choice != TsProgramTableExportChoice.Cancel;
    }

    internal Task<IReadOnlyList<string>> FindMissingProgramTablesAsync(
        IProgress<ExportPreparationProgress>? progress, CancellationToken token)
    {
        ProgramTableWarnings = [];
        frameAccuratePreparations.Clear();
        // 开始检查前固定任务快照，检查过程不读取界面集合，也不阻塞界面线程。
        var merge = _mergeRequest;
        var frameAccurateMerge = _frameAccurateRequest;
        if (IsRawByteRange || _mediaRequest is not null || merge?.ProgramId is not null)
            return Task.FromResult<IReadOnlyList<string>>([]);
        var batch = IsBatchMode;
        var tasks = batch ? _tasks.ToArray() :
            [new BatchTask(SourceFilePath!, OutputPath!, StartPosition, EndPosition, ProgramId, RemuxSettings,
                AudioDelayProgramId: AudioDelayProgramId, FrameAccurate: FrameAccurate, StartPts: StartPts, EndPts: EndPts)];
        if (merge is null && frameAccurateMerge is null && tasks.All(task =>
                task.FrameAccurate is null && (task.RemuxSettings is not null || task.ProgramId is not null)))
            return Task.FromResult<IReadOnlyList<string>>([]);
        return Task.Run<IReadOnlyList<string>>(async () =>
        {
            var warnings = new List<TsProgramTableWarning>();
            var recovered = new Dictionary<(string Path, long Start, int? Program), TsProgramTableRecovery>();
            async Task<TsProgramTableRecovery> RecoverAsync(string path, long start, int? program)
            {
                var key = (Path.GetFullPath(path), start, program);
                if (!recovered.TryGetValue(key, out var recovery))
                {
                    recovery = await TsExportProgramTableProbe.InspectNearCutAsync(path, start, program, token).ConfigureAwait(false);
                    recovered.Add(key, recovery);
                }
                return recovery;
            }
            // 合并成一个文件的内容：智能剪辑看准备结果，TS 合并看各段是否带节目表。
            // 确认缺表后先记下，恢复探测失败时批量导出仍保留提示。
            var missingTables = false;
            async Task CheckFrameAccurateMergeAsync(FrameAccurateExportRequest request)
            {
                var preparation = await PrepareFrameAccurateAsync(request, token).ConfigureAwait(false);
                if (preparation.MissingProgramTablePosition is not { } cut)
                    return;
                missingTables = true;
                warnings.Add(new(request.OutputPath, await RecoverAsync(
                    request.Segments[0].SourcePath, cut, preparation.ProgramId).ConfigureAwait(false)));
            }
            async Task CheckTsMergeAsync(TsClipMergeRequest request)
            {
                if (await TsExportProgramTableProbe.HasTablesAsync(request, token).ConfigureAwait(false))
                    return;
                using var input = MediaFileUtil.OpenRead(request.SourcePath);
                var start = request.Ranges.Count == 0 ? 0 : Math.Max(0, request.Ranges.Min(range => range.StartPosition));
                var layout = TsPacketLayout.Detect(input, token, start);
                var ranges = TsClipMerger.NormalizeRanges(request.Ranges, input.Length, layout);
                if (ranges.Count == 0)
                    throw new TsClipMergeException(TsClipMergeErrorCode.InvalidRange);
                missingTables = true;
                warnings.Add(new(request.OutputPath, await RecoverAsync(request.SourcePath,
                    ranges[0].StartPosition, request.AudioDelayProgramId).ConfigureAwait(false)));
            }
            if (frameAccurateMerge is not null)
            {
                progress?.Report(new(0, 1, Path.GetFileName(frameAccurateMerge.OutputPath)));
                await CheckFrameAccurateMergeAsync(frameAccurateMerge).ConfigureAwait(false);
                progress?.Report(new(1, 1, Path.GetFileName(frameAccurateMerge.OutputPath)));
            }
            else if (merge is not null)
            {
                progress?.Report(new(0, 1, Path.GetFileName(merge.SourcePath)));
                await CheckTsMergeAsync(merge).ConfigureAwait(false);
            }
            else
            {
                for (var index = 0; index < tasks.Length; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var task = tasks[index];
                    progress?.Report(new(index, tasks.Length, Path.GetFileName(task.DestinationPath)));
                    missingTables = false;
                    try
                    {
                        if (task.Merge is { } merged)
                        {
                            if (merged.FrameAccurate is { } frameAccurateRequest)
                                await CheckFrameAccurateMergeAsync(frameAccurateRequest).ConfigureAwait(false);
                            else if (merged.Ts is { ProgramId: null } tsRequest)
                                await CheckTsMergeAsync(tsRequest).ConfigureAwait(false);
                        }
                        else if (task.FrameAccurate is { } settings)
                        {
                            var preparation = await PrepareFrameAccurateAsync(new(task.DestinationPath,
                                [new(task.SourcePath, task.StartPts, task.EndPts, settings)]), token).ConfigureAwait(false);
                            if (preparation.MissingProgramTablePosition is { } cut)
                            {
                                missingTables = true;
                                warnings.Add(new(task.DestinationPath, await RecoverAsync(task.SourcePath,
                                    cut, preparation.ProgramId).ConfigureAwait(false)));
                            }
                        }
                        else if (task.RemuxSettings is null && task.ProgramId is null &&
                            !await TsExportProgramTableProbe.HasTablesAsync(task.SourcePath,
                                task.StartPosition, task.EndPosition, token).ConfigureAwait(false))
                        {
                            missingTables = true;
                            warnings.Add(new(task.DestinationPath, await RecoverAsync(task.SourcePath,
                                task.StartPosition, task.AudioDelayProgramId).ConfigureAwait(false)));
                        }
                    }
                    catch (Exception exception) when (batch &&
                        exception is IOException or UnauthorizedAccessException or ArgumentException or
                            NotSupportedException or TsClipMergeException or FFmpegException or FrameAccurateExportException)
                    {
                        // 已确认缺表的任务即使恢复探测失败也保留提示，避免未经确认直接导出。
                        if (missingTables)
                            warnings.Add(new(task.DestinationPath, null));
                        // 单项读取错误交给后续导出流程记录，其他任务仍然继续。
                        Console.Error.WriteLine($"Program table check skipped: {exception.Message}");
                    }
                    progress?.Report(new(index + 1, tasks.Length, Path.GetFileName(task.DestinationPath)));
                }
            }
            token.ThrowIfCancellationRequested();
            ProgramTableWarnings = warnings;
            return warnings.Select(item => item.OutputPath).ToArray();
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
            var choice = missing.Count == 0 ? TsProgramTableExportChoice.Original :
                ConfirmProgramTableWarningAsync is null ? TsProgramTableExportChoice.Cancel :
                    await ConfirmProgramTableWarningAsync(missing.Select(Path.GetFileName).ToArray()!, _cts.Token);
            _cts.Token.ThrowIfCancellationRequested();
            if (choice != TsProgramTableExportChoice.Cancel)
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
