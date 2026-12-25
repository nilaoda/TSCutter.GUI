using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Processing;
using TSCutter.FFmpeg.Editing.Export;
using System.Text.Json.Nodes;

namespace TSCutter.CLI;

internal static partial class Commands
{
    /// <summary>
    /// 不按区间，从整份录制导出一个节目或指定的 PID。节目模式（<paramref name="programId"/>）使用桌面端节目筛选的引擎：
    /// PAT、PMT、SDT 按该节目重写，EIT 只保留该节目的节目单，TS 与 M2TS 保持原有包格式。PID 模式使用桌面端 PID 过滤的
    /// 规划与引擎，默认（与桌面端一致）保留服务信息 PID，<paramref name="noServiceInfo"/> 时不自动加入；只支持 188 字节 TS。
    /// 结果先写到目标目录中的临时文件，完成后发布为目标（<paramref name="overwrite"/> 为 true 时替换已有文件）；
    /// 失败、取消或不覆盖时目标被抢先创建，只删除本次创建的临时文件。
    /// </summary>
    internal static async Task<int> FilterAsync(CLIText text, string inputPath, string outputPath, int? programId,
        IReadOnlyList<int> pids, bool noServiceInfo, JsonObject? json, CancellationToken token, bool overwrite = false)
    {
        inputPath = Path.GetFullPath(inputPath);
        outputPath = Path.GetFullPath(outputPath);
        if (RejectOutput(text, outputPath, [inputPath], overwrite) is { } rejected)
            return rejected;
        // 输入不存在或不可读时在分析前给出文件错误：只打开后立即关闭，不读取内容。
        await OpenSource(inputPath).DisposeAsync();

        // 与 probe --programs 相同的节目清单，节目号与 PID 可直接用 probe 的输出核对。
        TsCheckResult catalog;
        using (var analyzer = new TsStreamAnalyzer())
            catalog = await analyzer.AnalyzeAsync(inputPath, null, token, TsProgramFilterWriter.CatalogOptions);
        token.ThrowIfCancellationRequested();
        if (catalog.SyncOffset < 0)
        {
            CLIConsole.Error(text.String_Transport_Layout_NoSync);
            return ExitCodes.InvalidInput;
        }

        var status = new ProgressLine(text);
        var progress = status.Enabled
            ? new ImmediateProgress<TsFilterProgress>(value => status.Report("write", text.String_Repair_Progress_Write, value.Percent))
            : null;
        var temporary = Path.Combine(Path.GetDirectoryName(outputPath)!, $".tscutter-filter-{Guid.NewGuid():N}.tmp");
        try
        {
            if (programId is { } program)
            {
                catalog.PacketLayout.EnsureSupported();
                // 节目可能在快速清单结束后才由 PAT 与 PMT 加入：继续查找到它可以导出为止，扫到文件结尾仍没有才报告缺失。
                if (!TsProgramFilterWriter.IsExportable(catalog, program))
                {
                    try
                    {
                        catalog = await RescanAsync(text, inputPath, found => TsProgramFilterWriter.IsExportable(found, program),
                            status, token);
                    }
                    finally
                    {
                        status.End();
                    }
                    token.ThrowIfCancellationRequested();
                }
                if (!TsProgramFilterWriter.IsExportable(catalog, program))
                {
                    CLIConsole.Error(text.String_Merge_ProgramNotFound(program));
                    return ExitCodes.InvalidInput;
                }
                var result = await WritePathThroughTemporaryAsync(text, temporary, outputPath, async path =>
                {
                    try
                    {
                        return await new TsServiceFilterService().FilterAsync(inputPath, catalog,
                            [new TsServiceFilterOutput { ServiceId = program, OutputPath = path }], progress, token);
                    }
                    finally
                    {
                        status.End();
                    }
                }, overwrite);
                WriteProgramFilterSummary(text, catalog, result.Outputs[0], result.PacketsWritten, outputPath, json);
                return ExitCodes.Success;
            }

            // PID 过滤引擎只处理 188 字节 TS：在创建任何文件之前拒绝 M2TS 等其他包格式。
            catalog.PacketLayout.EnsureSupported(standardOnly: true);
            var requested = pids.Distinct().Order().ToArray();
            // 输入中有这个 PID 的包，不等于知道它属于哪个节目；反过来，节目表声明了某个 PID 也不等于输入中有它的包。
            // 快速清单可能在两者之一出现前就已结束，此时继续查找，直到都满足或读到文件结尾。
            var unresolved = requested.Where(pid => !IsPresent(catalog, pid) || !HasKnownOwner(catalog, pid)).ToArray();
            if (unresolved.Length > 0)
            {
                try
                {
                    catalog = await RescanAsync(text, inputPath, found => AreResolved(found, unresolved), status, token);
                }
                finally
                {
                    status.End();
                }
                // 分析器取消时返回不完整的清单而不抛出：按取消处理，不把未扫描到的 PID 报告为不存在。
                token.ThrowIfCancellationRequested();
            }
            var missing = requested.Where(pid => !IsPresent(catalog, pid)).ToArray();
            if (missing.Length > 0)
            {
                CLIConsole.Error(text.String_Filter_PidNotFound(string.Join(' ', missing.Select(Pid))));
                return ExitCodes.InvalidInput;
            }
            var service = new TsStreamFilterService();
            var plan = service.BuildPlan(catalog, requested.ToHashSet(), includeServiceInformation: !noServiceInfo);
            var filtered = await WriteThroughTemporaryAsync(text, temporary, outputPath, async openOutput =>
            {
                try
                {
                    return await service.FilterAsync(inputPath, outputPath, openOutput, catalog, plan, progress, token);
                }
                finally
                {
                    status.End();
                }
            }, overwrite);
            WritePidFilterSummary(text, catalog, requested, plan, filtered, !noServiceInfo, outputPath, json);
            return ExitCodes.Success;
        }
        catch (MediaOutputConflictException conflict)
        {
            CLIConsole.Error(ConflictMessage(text, conflict.Path, conflict.SameAsSource));
            return ExitCodes.FileError;
        }
        catch (TsFilterException exception) when (exception.Code == TsFilterErrorCode.SameFile)
        {
            CLIConsole.Error(text.String_Common_SameFile);
            return ExitCodes.FileError;
        }
    }

    /// <summary>
    /// PID 的归属已由节目表确定：PAT 本身、服务信息 PID（不属于节目），某节目的 PMT 或 PCR PID，或某节目 PMT 列出的流。
    /// </summary>
    private static bool HasKnownOwner(TsCheckResult catalog, int pid)
    {
        if (pid == 0 || TsStreamFilterService.IsServiceInformationPid(pid))
            return true;
        foreach (var program in catalog.Programs.Values)
            if (program.PmtPid == pid || TsProgramTableTracker.HasPcr(program.PcrPid) && program.PcrPid == pid ||
                program.Streams.ContainsKey(pid))
                return true;
        return false;
    }

    /// <summary>输入中实际出现过这个 PID 的包；节目表只声明、没有包的 PID 不算。</summary>
    private static bool IsPresent(TsCheckResult catalog, int pid) =>
        catalog.Pids.TryGetValue(pid, out var summary) && summary.PacketCount > 0;

    /// <summary>全部目标都已有实际的包，且都已由节目表确认归属。</summary>
    private static bool AreResolved(TsCheckResult catalog, int[] targets)
    {
        foreach (var pid in targets)
            if (!IsPresent(catalog, pid) || !HasKnownOwner(catalog, pid))
                return false;
        return true;
    }

    /// <summary>
    /// 快速清单只扫描文件开头（最多 64 MiB，清单稳定后可提前结束），文件后段才出现的 PID 与节目、以及之后才由 PMT 更新声明的轨道都不在其中。
    /// 此时用同一分析器从头重新建立清单，不按稳定提前结束；每读完一批数据用分析器已接受的清单（节目表须通过 CRC 校验）检查一次
    /// <paramref name="done"/>，满足即结束，否则一直读到文件结尾。过滤使用这份清单。
    /// 文件由分析器按路径打开，正常结束、提前结束、出错或取消时都会关闭。
    /// </summary>
    private static async Task<TsCheckResult> RescanAsync(CLIText text, string inputPath, Func<TsCheckResult, bool> done,
        ProgressLine status, CancellationToken token)
    {
        using var analyzer = new TsStreamAnalyzer();
        return await analyzer.AnalyzeAsync(inputPath,
            status.Enabled
                ? new ImmediateProgress<TsCheckProgress>(value => status.Report("search", text.String_Filter_Progress_Search, value.Percent))
                : null,
            token, new TsStreamAnalyzeOptions
            {
                InventoryOnly = true,
                IncludeServiceMetadata = true,
                MinimumBytes = long.MaxValue,
                Features = TsStreamAnalyzeFeatures.None,
                StopWhen = done
            });
    }

    /// <summary>
    /// 按路径写出的服务（节目筛选）经同目录临时文件写出：服务以 CreateNew 新建临时文件后本次调用才拥有它。
    /// 写出期间服务放弃该文件时交给这里清理（只删除一次），完成后发布为目标（<paramref name="overwrite"/> 为 true 时替换已有文件）；
    /// 发布失败时删除仍归本次所有的临时文件。
    /// 临时路径上原已存在的文件不属于本次调用，保持不变。
    /// </summary>
    internal static async Task<T> WritePathThroughTemporaryAsync<T>(CLIText text, string temporary, string outputPath,
        Func<string, Task<T>> write, bool overwrite = false)
    {
        using var access = new ExportOutputOwnership(OutputAccess(false),
            path => CLIConsole.Notice(text.String_Common_OutputRetained(path)));
        var previous = MediaFileAccessHost.Current;
        MediaFileAccessHost.Current = access;
        access.TakeOverCleanup(temporary);
        T result;
        try
        {
            result = await write(temporary);
        }
        catch
        {
            access.CleanUp(temporary);
            throw;
        }
        finally
        {
            MediaFileAccessHost.Current = previous;
        }
        if (!access.Owns(temporary))
            throw new InvalidOperationException("The output was not written.");
        try
        {
            OutputAccess(overwrite).PublishOutput(temporary, outputPath, overwrite);
        }
        catch
        {
            access.CleanUp(temporary);
            throw;
        }
        access.Release(temporary);
        return result;
    }

    /// <summary>
    /// 节目模式摘要（按实际写出的结果）：节目号与名称，结束时生效的 PMT 与 PCR PID（0x1FFF 表示没有 PCR，记为 -），
    /// 导出期间按节目表写出过的基本流，实际写出的 PID，以及输出的包格式与包数。
    /// </summary>
    private static void WriteProgramFilterSummary(CLIText text, TsCheckResult catalog, TsServiceFilterOutputSummary written,
        long packets, string outputPath, JsonObject? json)
    {
        var programId = written.ServiceId;
        if (json is not null)
        {
            json["mode"] = "program";
            json["program"] = programId;
            json["name"] = catalog.Services.TryGetValue(programId, out var info) ? JsonString(info.ServiceName) : null;
            json["pmt_pid"] = written.PmtPid >= 0 ? written.PmtPid : (int?)null;
            json["pcr_pid"] = TsProgramTableTracker.HasPcr(written.PcrPid) ? written.PcrPid : (int?)null;
            json["stream_pids"] = JsonNumbers(written.StreamPids.Where(written.WrittenPids.Contains).Order());
            json["output_pids"] = JsonNumbers(written.WrittenPids.Order());
            json["packet_size"] = catalog.PacketSize;
            json["packets_written"] = packets;
            json["output_bytes"] = new FileInfo(outputPath).Length;
            json["output"] = outputPath;
            return;
        }

        WriteTextField(text.String_Filter_Selection, text.String_Filter_Selection_Program);
        WriteTextField(text.String_Filter_Program, Invariant(programId));
        var name = catalog.Services.TryGetValue(programId, out var service) && !string.IsNullOrWhiteSpace(service.ServiceName)
            ? service.ServiceName.ReplaceLineEndings(" ").Trim()
            : "-";
        WriteTextField(text.String_Probe_ProgramName, name);
        WriteTextField(text.String_Probe_PmtPid, written.PmtPid >= 0 ? Pid(written.PmtPid) : "-");
        WriteTextField(text.String_Probe_PcrPid, TsProgramTableTracker.HasPcr(written.PcrPid) ? Pid(written.PcrPid) : "-");
        WriteTextField(text.String_Filter_StreamPids, PidList(written.StreamPids.Where(written.WrittenPids.Contains)));
        WriteTextField(text.String_Filter_OutputPids, PidList(written.WrittenPids));
        WriteTextField(text.String_Transport_PacketSize, Invariant(catalog.PacketSize));
        WriteTextField(text.String_Filter_PacketsWritten, Invariant(packets));
        WriteTextField(text.String_Merge_OutputBytes, Invariant(new FileInfo(outputPath).Length));
        WriteTextField(text.String_Merge_Output, outputPath);
    }

    /// <summary>
    /// PID 模式摘要（按实际写出的结果）：请求的 PID、实际写出的 PID、只写出了 PCR 的 PID（PCR 所在 PID 未被选中）、
    /// 自动加入并实际写出的服务信息 PID、写出期间输出 PAT 列出过的节目，以及输出包数。
    /// </summary>
    private static void WritePidFilterSummary(CLIText text, TsCheckResult catalog, IReadOnlyList<int> requested, TsFilterPlan plan,
        TsFilterResult result, bool serviceInformation, string outputPath, JsonObject? json)
    {
        if (json is not null)
        {
            json["mode"] = "pids";
            json["requested_pids"] = JsonNumbers(requested.Order());
            json["output_pids"] = JsonNumbers(result.WrittenPids.Order());
            json["pcr_only_pids"] = JsonNumbers(result.PcrOnlyPids.Order());
            json["service_info"] = serviceInformation;
            json["service_info_pids"] = JsonNumbers(result.WrittenPids.Where(pid => serviceInformation &&
                TsStreamFilterService.IsServiceInformationPid(pid, catalog.Programs.Values) && !plan.ExplicitPids.Contains(pid)).Order());
            json["programs"] = JsonNumbers(result.Programs);
            json["packets_written"] = result.PacketsWritten;
            json["output_bytes"] = new FileInfo(outputPath).Length;
            json["output"] = outputPath;
            return;
        }

        WriteTextField(text.String_Filter_Selection, text.String_Filter_Selection_Pids);
        WriteTextField(text.String_Filter_RequestedPids, PidList(requested));
        WriteTextField(text.String_Filter_OutputPids, PidList(result.WrittenPids));
        WriteTextField(text.String_Filter_PcrOnlyPids, PidList(result.PcrOnlyPids));
        WriteTextField(text.String_Filter_ServiceInfo, YesNo(text, serviceInformation));
        WriteTextField(text.String_Filter_ServiceInfoPids,
            PidList(result.WrittenPids.Where(pid => serviceInformation && TsStreamFilterService.IsServiceInformationPid(pid, catalog.Programs.Values) &&
                !plan.ExplicitPids.Contains(pid))));
        WriteTextField(text.String_Filter_Programs, result.Programs.Count == 0
            ? "-"
            : string.Join(' ', result.Programs.Select(number => Invariant(number))));
        WriteTextField(text.String_Filter_PacketsWritten, Invariant(result.PacketsWritten));
        WriteTextField(text.String_Merge_OutputBytes, Invariant(new FileInfo(outputPath).Length));
        WriteTextField(text.String_Merge_Output, outputPath);
    }

    private static string PidList(IEnumerable<int> pids)
    {
        var list = string.Join(' ', pids.Order().Select(Pid));
        return list.Length == 0 ? "-" : list;
    }
}
