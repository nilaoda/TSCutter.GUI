using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Processing;
using TSCutter.FFmpeg.Media;
using System.Text.Json.Nodes;

namespace TSCutter.CLI;

internal static partial class Commands
{
    internal static async Task<int> EditAsync(CLIText text, string path, string? outputPath, EditOperation[] operations,
        bool preservePacketCount, bool dropEpg, JsonObject? json, CancellationToken token, bool overwrite,
        bool detectCodecs, bool fixCodecs, string? ffmpegRoot)
    {
        path = Path.GetFullPath(path);
        if (outputPath is not null)
        {
            outputPath = Path.GetFullPath(outputPath);
            if (RejectOutput(text, outputPath, [path], overwrite) is { } rejected)
                return rejected;
        }

        await using var input = OpenSource(path);
        var layout = TsScramblingDetector.ProbeLayout(input, token);
        layout.EnsureSupported(standardOnly: true);
        input.Position = layout.PacketOffset;
        var catalog = await TsProgramFilterWriter.ReadCatalogAsync(input, Path.GetFileName(path), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        // 节目清单的位置以当前流起点为基准，写出计划使用源文件的绝对位置。
        catalog.SyncOffset += layout.PacketOffset;
        catalog.PacketLayout.EnsureSupported(standardOnly: true);
        if (outputPath is null && !detectCodecs)
        {
            WriteEditStructure(text, catalog, json);
            return ExitCodes.Success;
        }

        var edits = operations.ToDictionary(item => (item.Field, item.Source));
        bool DroppedProgram(int id) => edits.ContainsKey((EditField.DropProgram, id));
        bool DroppedPid(int pid) => edits.ContainsKey((EditField.DropPid, pid));
        var allPids = catalog.Programs.Values.SelectMany(program => program.StreamDefinitions.Keys).ToHashSet();
        var retained = catalog.Programs.Values.Where(program => !DroppedProgram(program.ProgramNumber)).ToArray();
        var retainedPids = retained.SelectMany(program => program.StreamDefinitions.Keys).ToHashSet();
        foreach (var operation in operations)
        {
            var target = operation.Source;
            if (!(operation.SelectsProgram ? catalog.Programs.ContainsKey(target) : allPids.Contains(target)))
            {
                CLIConsole.Error(text.String_Edit_Unknown(operation.Option, operation.SourceLabel));
                return ExitCodes.InvalidInput;
            }
            var deleted = operation.SelectsProgram
                ? operation.Field != EditField.DropProgram && DroppedProgram(target)
                : !retainedPids.Contains(target) || operation.Field != EditField.DropPid && DroppedPid(target);
            if (deleted)
            {
                CLIConsole.Error(text.String_Edit_Deleted(operation.Option, operation.SourceLabel));
                return ExitCodes.InvalidInput;
            }
        }

        var codecChanges = operations.Where(item => item.Field == EditField.Codec)
            .ToDictionary(item => item.Source, item => CLICommands.EditCodecs[item.Value]);
        var streams = retained.OrderBy(program => program.ProgramNumber)
            .SelectMany(program => program.StreamDefinitions.Where(pair => !DroppedPid(pair.Key))
                .Select(pair => (Program: program.ProgramNumber, Pid: pair.Key, Definition: pair.Value))).ToArray();
        // 没有原始字幕描述符时，手动指定的字幕类型也需要从压缩数据取得页号。
        var probePids = streams.Where(stream => detectCodecs || fixCodecs ||
            codecChanges.TryGetValue(stream.Pid, out var codec) &&
            codec is (TsRemuxStreamCodec.DvbSubtitle or TsRemuxStreamCodec.DvbTeletext) &&
            !TsRemuxEngine.HasSubtitlePages(stream.Definition, codec))
            .Select(stream => stream.Pid).Distinct().ToArray();
        IReadOnlyDictionary<int, TsCodecDetectionResult> detections = new Dictionary<int, TsCodecDetectionResult>();
        if (probePids.Length > 0)
        {
            if (LoadFFmpeg(text, ffmpegRoot) is { } unavailable)
                return unavailable;
            detections = await TsStreamCodecDetector.DetectAsync(input, catalog.PacketLayout, probePids,
                cancellationToken: token).ConfigureAwait(false);
        }
        if (fixCodecs)
        {
            // 同一输入 PID 只选一次。只有所有保留节目都能安全写出时才自动修改。
            foreach (var group in streams.GroupBy(stream => stream.Pid))
            {
                var result = detections[group.Key];
                if (result.Codec is { } codec && !group.Any(stream => result.NeedsSubtitlePage(stream.Definition)) &&
                    group.Any(stream => !TsStreamCodecDetector.MatchesDeclaration(stream.Definition, codec)))
                    codecChanges.TryAdd(group.Key, codec);
            }
        }

        if (outputPath is null)
        {
            if (json is not null)
                WriteEditStructure(text, catalog, json);
            WriteCodecReport();
            return ExitCodes.Success;
        }

        void WriteCodecReport()
        {
            if (detectCodecs || fixCodecs || codecChanges.Count != 0)
                WriteEditCodecs(text, streams, detections, codecChanges, json);
        }

        TsRemuxSubtitlePage? SubtitlePage(int pid) =>
            detections.TryGetValue(pid, out var result) && codecChanges.TryGetValue(pid, out var codec) &&
            result.Codec == codec ? result.SubtitlePage : null;

        var configuration = new TsRemuxConfiguration
        {
            Services = retained.Select(Configure).ToArray(),
            OutputMode = preservePacketCount ? TsRemuxOutputMode.PreservePacketCount : TsRemuxOutputMode.Compact,
            KeepEpg = !dropEpg
        };
        var status = new ProgressLine(text);
        try
        {
            var plan = new TsRemuxEngine().BuildPlan(catalog, configuration);
            var temporary = Path.Combine(Path.GetDirectoryName(outputPath)!, $".tscutter-edit-{Guid.NewGuid():N}.tmp");
            IProgress<TsRemuxProgress>? progress = status.Enabled
                ? new ImmediateProgress<TsRemuxProgress>(value => status.Report("edit", text.String_Edit_Progress, value.Percent)) : null;
            var result = await WritePathThroughTemporaryAsync(text, temporary, outputPath, async target =>
            {
                var written = await TsRemuxEngine.WriteAsync(path, target, plan, MediaFileAccessHost.Current, progress, token,
                    TsHevcTransferEditor.Create(plan)).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return written;
            }, overwrite).ConfigureAwait(false);
            status.End();
            WriteCodecReport();
            if (json is not null)
            {
                json["output_mode"] = preservePacketCount ? "preserve-packet-count" : "compact";
                json["packets_written"] = result.PacketsWritten;
                json["program_map"] = JsonIdMap(plan.ServiceIdMap);
                json["pid_map"] = JsonIdMap(plan.SourcePidMap);
                json["transfer"] = JsonRows(operations.Where(item => item.Field == EditField.Transfer).OrderBy(item => item.Source),
                    operation => new JsonObject { ["pid"] = operation.Source, ["transfer"] = operation.Value });
                json["output"] = outputPath;
                return ExitCodes.Success;
            }

            WriteTextField(text.String_Edit_OutputMode,
                preservePacketCount ? text.String_Edit_ModePreserve : text.String_Edit_ModeCompact);
            WriteTextField(text.String_Edit_PacketsWritten, Invariant(result.PacketsWritten));
            foreach (var (source, target) in plan.ServiceIdMap.Where(pair => pair.Key != pair.Value).OrderBy(pair => pair.Key))
                WriteTextField(text.String_Edit_ProgramMap, $"{Invariant(source)}={Invariant(target)}");
            foreach (var (source, target) in plan.SourcePidMap.Where(pair => pair.Key != pair.Value).OrderBy(pair => pair.Key))
                WriteTextField(text.String_Edit_PidMap, $"{Pid(source)}={Pid(target)}");
            foreach (var operation in operations.Where(item => item.Field == EditField.Transfer).OrderBy(item => item.Source))
                WriteTextField(text.String_Edit_TransferChange, $"{Pid(operation.Source)}={operation.Value}");
            WriteTextField(text.String_Merge_Output, outputPath);
            return ExitCodes.Success;
        }
        catch (TsRemuxException error)
        {
            status.End();
            CLIConsole.Error(EditError(text, error));
            return ExitCodes.InvalidInput;
        }
        catch (MediaOutputConflictException conflict)
        {
            status.End();
            CLIConsole.Error(ConflictMessage(text, conflict.Path, conflict.SameAsSource));
            return ExitCodes.FileError;
        }
        finally
        {
            status.End();
        }

        TsRemuxServiceConfiguration Configure(TsCheckProgramSummary program)
        {
            var id = program.ProgramNumber;
            catalog.Services.TryGetValue(id, out var service);
            TsRemuxEngine.TryFindServiceDescriptor(service?.Descriptors ?? [], out _, out var originalProvider, out var originalName);
            var name = Value(EditField.ServiceName, id);
            var provider = Value(EditField.ProviderName, id);
            var tracks = program.StreamDefinitions.Keys.Select((pid, order) => new TsRemuxTrackConfiguration
            {
                SourcePid = pid,
                OutputPid = Number(EditField.Pid, pid, pid),
                Keep = !DroppedPid(pid),
                OutputLanguageCode = Value(EditField.Language, pid),
                OutputCodec = codecChanges.TryGetValue(pid, out var codec) ? codec : null,
                SubtitlePage = SubtitlePage(pid),
                OutputTransferCharacteristic = Value(EditField.Transfer, pid) is { } transfer
                    ? CLICommands.TransferNames[transfer] : null,
                Order = order
            }).ToList();
            if (program.PcrPid is >= 0 and < 0x1FFF && !program.StreamDefinitions.ContainsKey(program.PcrPid))
            {
                tracks.Add(new TsRemuxTrackConfiguration
                {
                    SourcePid = program.PcrPid, OutputPid = Number(EditField.Pid, program.PcrPid, program.PcrPid), Keep = false
                });
            }
            return new TsRemuxServiceConfiguration
            {
                SourceServiceId = id,
                OutputServiceId = Number(EditField.Program, id, id),
                OutputPmtPid = Number(EditField.PmtPid, id, program.PmtPid),
                WriteServiceName = name is not null || originalName.Length > 0,
                ServiceName = name ?? originalName,
                WriteProviderName = provider is not null || originalProvider.Length > 0,
                ProviderName = provider ?? originalProvider,
                Tracks = tracks
            };
        }

        string? Value(EditField field, int id) =>
            edits.TryGetValue((field, id), out var edit) ? edit.Value : null;

        int Number(EditField field, int id, int fallback) =>
            edits.TryGetValue((field, id), out var edit) ? edit.Number : fallback;
    }

    private static void WriteEditStructure(CLIText text, TsCheckResult catalog, JsonObject? json)
    {
        if (json is not null)
        {
            json["programs"] = JsonRows(catalog.Programs.Values.OrderBy(item => item.ProgramNumber), program =>
            {
                catalog.Services.TryGetValue(program.ProgramNumber, out var service);
                return new JsonObject
                {
                    ["program"] = program.ProgramNumber,
                    ["name"] = JsonString(service?.ServiceName),
                    ["provider"] = JsonString(service?.ProviderName),
                    ["pmt_pid"] = program.PmtPid,
                    ["pcr_pid"] = program.PcrPid is >= 0 and < 0x1FFF ? program.PcrPid : (int?)null,
                    ["streams"] = JsonRows(program.StreamDefinitions, pair => new JsonObject
                    {
                        ["pid"] = pair.Key,
                        ["type"] = DescribeEditStream(text, pair.Value).Key,
                        ["stream_type"] = pair.Value.StreamType,
                        ["language"] = JsonString(TsStreamAnalyzer.ReadStreamLanguage(pair.Value))
                    })
                };
            });
            return;
        }

        WriteTextField(text.String_Probe_Programs, Invariant(catalog.Programs.Count));
        foreach (var program in catalog.Programs.Values.OrderBy(item => item.ProgramNumber))
        {
            CLIConsole.Heading(text.String_Probe_ProgramHeading(program.ProgramNumber));
            catalog.Services.TryGetValue(program.ProgramNumber, out var service);
            WriteTextField("  " + text.String_Probe_ProgramName, Display(service?.ServiceName));
            WriteTextField("  " + text.String_Edit_Provider, Display(service?.ProviderName));
            WriteTextField("  " + text.String_Probe_PmtPid, Pid(program.PmtPid));
            WriteTextField("  " + text.String_Probe_PcrPid, program.PcrPid is >= 0 and < 0x1FFF ? Pid(program.PcrPid) : "-");
            foreach (var (pid, definition) in program.StreamDefinitions)
            {
                WriteTextField("  " + text.String_Probe_Pid, Pid(pid));
                var (_, label) = DescribeEditStream(text, definition);
                WriteTextField("    " + text.String_Probe_StreamType, label);
                WriteTextField("    " + text.String_Edit_StreamType,
                    FormattableString.Invariant($"0x{definition.StreamType:X2}"));
                WriteTextField("    " + text.String_Probe_Language,
                    Display(TsStreamAnalyzer.ReadStreamLanguage(definition)));
            }
        }

        static string Display(string? value) => string.IsNullOrEmpty(value) ? "-" : value.ReplaceLineEndings(" ");
    }

    private static JsonArray JsonIdMap(IReadOnlyDictionary<int, int> map) =>
        JsonRows(map.Where(pair => pair.Key != pair.Value).OrderBy(pair => pair.Key),
            pair => new JsonObject { ["source"] = pair.Key, ["target"] = pair.Value });

    private static (string Key, string Label) DescribeEditStream(CLIText text, TsStreamDefinition definition) =>
        definition.IsVideo ? ("video", text.String_Probe_TypeVideo)
                    : definition.IsAudio ? ("audio", text.String_Probe_TypeAudio)
                    : definition.StreamType is TsStreamTypes.HdmvPgsSubtitle or TsStreamTypes.HdmvTextSubtitle ||
                      definition.SupplementaryStreamType is TsSupplementaryStreamType.DvbSubtitle
                          or TsSupplementaryStreamType.DvbTeletext or TsSupplementaryStreamType.AribCaption
                        ? ("subtitle", text.String_Probe_TypeSubtitle) : ("data", text.String_Probe_TypeData);

    private static string EditError(CLIText text, TsRemuxException error) => error.Code switch
    {
        TsRemuxErrorCode.NoServiceSelected => text.String_Edit_NoProgram,
        TsRemuxErrorCode.NoTrackSelected => text.String_Edit_NoTrack(error.Arguments[0]),
        TsRemuxErrorCode.InvalidServiceId => text.String_Edit_InvalidProgram(error.Arguments[0]),
        TsRemuxErrorCode.InvalidPid => text.String_Edit_InvalidPid(error.Arguments[0]),
        TsRemuxErrorCode.DuplicateServiceId => text.String_Edit_ProgramConflict(error.Arguments[0]),
        TsRemuxErrorCode.DuplicatePid => text.String_Edit_PidConflict(error.Arguments[0]),
        TsRemuxErrorCode.SharedPmtPid => text.String_Edit_SharedPmt(error.Arguments[0]),
        TsRemuxErrorCode.MissingSubtitlePage => text.String_Edit_MissingPage(error.Arguments[0]),
        TsRemuxErrorCode.InvalidStreamDescriptors => text.String_Edit_InvalidDescriptors(error.Arguments[0]),
        TsRemuxErrorCode.InvalidLanguage => text.String_Edit_InvalidValue("--language", error.Arguments[0]),
        TsRemuxErrorCode.EncryptedServiceUnsupported => text.String_Edit_Scrambled(error.Arguments[0]),
        TsRemuxErrorCode.PatTooLarge => text.String_Edit_PatTooLarge,
        TsRemuxErrorCode.PmtTooLarge => text.String_Edit_PmtTooLarge(error.Arguments[0]),
        TsRemuxErrorCode.SdtTooLarge => text.String_Edit_SdtTooLarge,
        TsRemuxErrorCode.MetadataRequiresServiceInformationSlots => text.String_Edit_NoSdtSlots,
        TsRemuxErrorCode.PreserveEpgRequiresUnchangedServices => text.String_Edit_EpgConflict,
        TsRemuxErrorCode.InsufficientPsiPacketSlots => text.String_Edit_NoPsiSlots(error.Arguments[0]),
        TsRemuxErrorCode.SyncLost => text.String_Edit_SyncLost(error.Arguments[0]),
        TsRemuxErrorCode.InvalidTransferCharacteristic => text.String_Edit_NotHevc(error.Arguments[0]),
        TsRemuxErrorCode.TransferCharacteristicRewriteFailed => text.String_Edit_TransferRewriteFailed(error.Arguments[0]),
        TsRemuxErrorCode.ProgramTableChanged when error.TableChange is { IsFirstTable: true } change =>
            text.String_Edit_TableDiffers(change.ProgramNumber, Invariant(change.Offset), TableChange(text, change)),
        TsRemuxErrorCode.ProgramTableChanged when error.TableChange is { } change =>
            text.String_Edit_TableChanged(change.ProgramNumber, Invariant(change.Offset), TableChange(text, change)),
        _ => text.String_Edit_PlanFailed
    };

    private static string TableChange(CLIText text, TsRemuxTableChange change) => change.Kind switch
    {
        TsRemuxTableChangeKind.ProgramRemoved => text.String_Edit_TableChange_ProgramRemoved,
        TsRemuxTableChangeKind.PmtPidChanged => text.String_Edit_TableChange_PmtPidChanged(Pid(change.Pid), Pid(change.NewPid)),
        TsRemuxTableChangeKind.ProgramAdded => text.String_Edit_TableChange_ProgramAdded(Pid(change.Pid)),
        TsRemuxTableChangeKind.PcrPidChanged => text.String_Edit_TableChange_PcrPidChanged(Pid(change.Pid), Pid(change.NewPid)),
        TsRemuxTableChangeKind.StreamRemoved => text.String_Edit_TableChange_StreamRemoved(Pid(change.Pid)),
        TsRemuxTableChangeKind.StreamPidChanged => text.String_Edit_TableChange_StreamPidChanged(Pid(change.Pid), Pid(change.NewPid)),
        TsRemuxTableChangeKind.StreamAdded =>
            text.String_Edit_TableChange_StreamAdded(Pid(change.Pid), PmtStreamType(change.NewStreamType)),
        TsRemuxTableChangeKind.StreamTypeChanged => text.String_Edit_TableChange_StreamTypeChanged(
            Pid(change.Pid), PmtStreamType(change.StreamType), PmtStreamType(change.NewStreamType)),
        TsRemuxTableChangeKind.ProgramDescriptorsChanged => text.String_Edit_TableChange_ProgramDescriptorsChanged,
        _ => text.String_Edit_TableChange_StreamDescriptorsChanged(Pid(change.Pid))
    };

    private static string PmtStreamType(int value) => FormattableString.Invariant($"0x{value:X2}");
}
