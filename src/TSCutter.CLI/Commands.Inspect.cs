using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Editing;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Processing;
using TSCutter.FFmpeg.Editing.Export;
using System.Text.Json.Nodes;

namespace TSCutter.CLI;

/// <summary>输入查看报告显示的内容。</summary>
internal enum InputView
{
    /// <summary>TS 包结构与节目（filter、extract 另列每个节目的全部流 PID 时用 <see cref="ProgramStreams"/>）。</summary>
    Programs,
    ProgramStreams,
    /// <summary>媒体轨道，TS 来源也显示包结构。</summary>
    Tracks,
    /// <summary>剪辑素材：TS 来源列出节目，其他来源列出轨道。</summary>
    Material,
    /// <summary>文件大小与可用的字节范围；TS 另列包结构。</summary>
    Bytes
}

/// <summary>多个输入在命令中的角色。</summary>
internal enum InputRole
{
    Part,
    Reference,
    Donor
}

internal static partial class Commands
{
    private const int MaxListedEvents = 20;

    internal static async Task<int> ProbeAsync(CLIText text, string path, bool programs, JsonObject? json, CancellationToken token,
        string? ffmpegRoot = null)
    {
        await using var input = OpenSource(path);
        return await ProbeInputAsync(text, path, input, programs ? InputView.Programs : InputView.Tracks, ffmpegRoot,
            json, token).ConfigureAwait(false);
    }

    private static async Task<int> ProbeInputAsync(CLIText text, string path, Stream input, InputView view, string? ffmpegRoot,
        JsonObject? json, CancellationToken token)
    {
        var evidence = TsScramblingDetector.ProbeDetails(input, token);
        if (!evidence.IsTransportStream && view is InputView.Tracks or InputView.Material)
            return await ProbeTracksAsync(text, path, ffmpegRoot, json, optional: false, token).ConfigureAwait(false);
        var layout = evidence.IsTransportStream ? evidence.Summary.Layout : default;
        var scrambling = evidence.Summary;
        var support = layout.GetSupport();
        var found = support != TsPacketLayoutSupport.NoSync;
        var (supportValue, supportText) = support switch
        {
            TsPacketLayoutSupport.Supported => ("supported", text.String_Probe_Support_Supported),
            TsPacketLayoutSupport.NoSync => ("no-sync", text.String_Probe_Support_NoSync),
            _ => ("unsupported", text.String_Probe_Support_Unsupported)
        };
        if (json is not null)
        {
            json["packet_size"] = found ? layout.PacketSize : (int?)null;
            json["sync_offset"] = found ? layout.SyncOffset : (int?)null;
            json["packet_offset"] = found ? layout.PacketOffset : (long?)null;
            json["support"] = supportValue;
            json["scrambled_packets"] = scrambling.HasScrambledPackets;
            json["scrambled_program_streams"] = scrambling.HasScrambledPayload;
        }
        else
        {
            WriteTextField(text.String_Transport_PacketSize, found ? Invariant(layout.PacketSize) : "-");
            WriteTextField(text.String_Transport_SyncOffset, found ? Invariant(layout.SyncOffset) : "-");
            WriteTextField(text.String_Transport_PacketOffset, found ? Invariant(layout.PacketOffset) : "-");
            WriteTextField(text.String_Probe_Support, supportText,
                support == TsPacketLayoutSupport.Supported ? Tone.Success : Tone.Error);
            WriteTextField(text.String_Probe_ScrambledPackets,
                YesNo(text, scrambling.HasScrambledPackets), scrambling.HasScrambledPackets ? Tone.Warning : null);
            WriteTextField(text.String_Probe_ScrambledProgramStreams,
                YesNo(text, scrambling.HasScrambledPayload), scrambling.HasScrambledPayload ? Tone.Warning : null);
        }
        layout.EnsureSupported();
        if (view != InputView.Tracks)
        {
            input.Position = 0;
            var catalog = await TsProgramFilterWriter.ReadCatalogAsync(input, Path.GetFileName(path), token);
            WriteProgramList(text, catalog, json, streams: view == InputView.ProgramStreams);
            return ExitCodes.Success;
        }
        if (scrambling.HasScrambledPackets && !evidence.HasClearPes)
        {
            CLIConsole.Warning(text.String_Probe_ScrambledTracksUnavailable);
            return ExitCodes.Success;
        }
        return await ProbeTracksAsync(text, path, ffmpegRoot, json, optional: true, token, evidence).ConfigureAwait(false);
    }

    /// <summary>
    /// 列出 PAT 中的节目：按节目号排序，PID 用 0x 十六进制、按数值排序；节目名称取自 SDT，没有时为 -。
    /// 视频和音频按该节目当前 PMT 列出的流计，类型结合 descriptor 判断（如 DVB 私有流中的 AC-3）。
    /// </summary>
    private static void WriteProgramList(CLIText text, TsCheckResult catalog, JsonObject? json, bool streams = false)
    {
        if (json is not null)
        {
            json["programs"] = JsonRows(catalog.Programs.Values.OrderBy(item => item.ProgramNumber), program =>
            {
                catalog.Services.TryGetValue(program.ProgramNumber, out var service);
                var row = new JsonObject
                {
                    ["program"] = program.ProgramNumber,
                    ["name"] = JsonString(service?.ServiceName),
                    ["pmt_pid"] = program.PmtPid,
                    ["pcr_pid"] = program.PcrPid is >= 0 and < 0x1FFF ? program.PcrPid : (int?)null,
                    ["video_pids"] = JsonNumbers(program.GetVideoPids()),
                    ["audio_pids"] = JsonNumbers(program.GetAudioPids())
                };
                if (streams)
                    row["stream_pids"] = JsonNumbers(program.StreamDefinitions.Keys.Order());
                return row;
            });
            return;
        }

        WriteTextField(text.String_Probe_Programs, Invariant(catalog.Programs.Count));
        foreach (var program in catalog.Programs.Values.OrderBy(item => item.ProgramNumber))
        {
            CLIConsole.Heading(text.String_Probe_ProgramHeading(program.ProgramNumber));
            var name = catalog.Services.TryGetValue(program.ProgramNumber, out var service) &&
                       !string.IsNullOrWhiteSpace(service.ServiceName)
                ? service.ServiceName.ReplaceLineEndings(" ").Trim()
                : "-";
            WriteTextField("  " + text.String_Probe_ProgramName, name);
            WriteTextField("  " + text.String_Probe_PmtPid, Pid(program.PmtPid));
            WriteTextField("  " + text.String_Probe_PcrPid, program.PcrPid >= 0 ? Pid(program.PcrPid) : "-");
            WriteTextField("  " + text.String_Probe_VideoPids, PidList(program.GetVideoPids()));
            WriteTextField("  " + text.String_Probe_AudioPids, PidList(program.GetAudioPids()));
            if (streams)
                WriteTextField("  " + text.String_Inspect_StreamPids, PidList(program.StreamDefinitions.Keys.Order()));
        }

        static string PidList(IEnumerable<int> pids)
        {
            var list = string.Join(' ', pids.Select(Pid));
            return list.Length == 0 ? "-" : list;
        }
    }

    internal static async Task<int> CheckAsync(CLIText text, string path, JsonObject? json, CancellationToken token)
    {
        var status = new ProgressLine(text);
        await using var input = OpenSource(path, TsStreamAnalyzer.ReadBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var analyzer = new TsStreamAnalyzer();
        IProgress<TsCheckProgress>? progress = status.Enabled
            ? new ImmediateProgress<TsCheckProgress>(value => status.Report("check", text.String_Check_Progress, value.Percent))
            : null;
        TsCheckResult result;
        try
        {
            result = await analyzer.AnalyzeAsync(input, Path.GetFileName(path), progress, token);
        }
        finally
        {
            status.End();
        }

        if (json is not null)
        {
            json["verdict"] = result.Verdict.ToString().ToLowerInvariant();
            json["packet_size"] = result.PacketSize;
            json["sync_offset"] = result.SyncOffset;
            json["packets"] = result.PacketCount;
            json["errors"] = result.ErrorCount;
            json["warnings"] = result.WarningCount;
            json["events"] = JsonRows(result.Events.Where(item => item.Severity != TsCheckSeverity.Info).Take(MaxListedEvents),
                item => new JsonObject
                {
                    ["severity"] = item.Severity.ToString().ToLowerInvariant(),
                    ["type"] = item.Type.ToString().ToLowerInvariant(),
                    ["pid"] = item.Pid >= 0 ? item.Pid : (int?)null,
                    ["packet"] = item.StartPacket,
                    ["offset"] = item.FileOffset,
                    ["time"] = item.TimeSeconds is { } time ? JsonSeconds(time) : null,
                    ["source_time"] = item.SourceTimeSeconds is { } source ? JsonSeconds(source) : null,
                    ["time_estimated"] = item.IsEstimatedTime,
                    ["occurrences"] = item.Occurrences
                });
        }
        else
        {
            WriteTextField(text.String_Check_Verdict, VerdictText(text, result.Verdict), result.Verdict switch
            {
                TsCheckVerdict.Pass => Tone.Success,
                TsCheckVerdict.Warning => Tone.Warning,
                _ => Tone.Error
            });
            WriteTextField(text.String_Transport_PacketSize, Invariant(result.PacketSize));
            WriteTextField(text.String_Transport_SyncOffset, Invariant(result.SyncOffset));
            WriteTextField(text.String_Check_Packets, Invariant(result.PacketCount));
            WriteTextField(text.String_Check_Errors, Invariant(result.ErrorCount), result.ErrorCount > 0 ? Tone.Error : null);
            WriteTextField(text.String_Check_Warnings, Invariant(result.WarningCount), result.WarningCount > 0 ? Tone.Warning : null);
            foreach (var item in result.Events.Where(item => item.Severity != TsCheckSeverity.Info).Take(MaxListedEvents))
            {
                var repeat = item.Occurrences > 1 ? FormattableString.Invariant($" x{item.Occurrences}") : "";
                Console.WriteLine(text.String_Check_EventLine(CLIStyle.Paint(SeverityText(text, item.Severity),
                        item.Severity == TsCheckSeverity.Error ? Tone.Error : Tone.Warning), EventText(text, item.Type),
                        item.PidText, item.StartPacket, item.FileOffset, repeat, EventTime(item)));
            }
        }
        if (result.WasCancelled)
            return ExitCodes.Cancelled;
        return result.ErrorCount > 0 ? ExitCodes.CheckFoundErrors : ExitCodes.Success;
    }

    /// <summary>事件相对源文件开头的时刻；取自附近时钟而非事件自身时间戳时加星号，无法确定时为“-”。</summary>
    private static string EventTime(TsCheckEvent item) => item.TimeSeconds is { } seconds
        ? TsCheckEvent.FormatTime(seconds) + (item.IsEstimatedTime ? "*" : "")
        : "-";

    private static string VerdictText(CLIText text, TsCheckVerdict verdict) => verdict switch
    {
        TsCheckVerdict.Pass => text.String_Check_Verdict_Pass,
        TsCheckVerdict.Warning => text.String_Check_Verdict_Warning,
        TsCheckVerdict.Error => text.String_Check_Verdict_Error,
        _ => text.String_Check_Verdict_Incomplete
    };

    private static string SeverityText(CLIText text, TsCheckSeverity severity) =>
        severity == TsCheckSeverity.Error ? text.String_Check_Severity_Error : text.String_Check_Severity_Warning;

    /// <summary>检测事件名称；共用库新增而此处尚未翻译的类型显示为未知事件。</summary>
    private static string EventText(CLIText text, TsCheckEventType type) => type switch
    {
        TsCheckEventType.SyncLoss => text.String_Check_Event_SyncLoss,
        TsCheckEventType.TrailingBytes => text.String_Check_Event_TrailingBytes,
        TsCheckEventType.TransportError => text.String_Check_Event_TransportError,
        TsCheckEventType.ContinuityGap => text.String_Check_Event_ContinuityGap,
        TsCheckEventType.PesSizeMismatch => text.String_Check_Event_PesSizeMismatch,
        TsCheckEventType.DuplicatePacket => text.String_Check_Event_DuplicatePacket,
        TsCheckEventType.ConflictingDuplicate => text.String_Check_Event_ConflictingDuplicate,
        TsCheckEventType.PsiCrcError => text.String_Check_Event_PsiCrcError,
        TsCheckEventType.PsiMalformed => text.String_Check_Event_PsiMalformed,
        TsCheckEventType.PcrBackward => text.String_Check_Event_PcrBackward,
        TsCheckEventType.PcrJump => text.String_Check_Event_PcrJump,
        TsCheckEventType.PcrGap => text.String_Check_Event_PcrGap,
        TsCheckEventType.PtsBackward => text.String_Check_Event_PtsBackward,
        TsCheckEventType.PtsJump => text.String_Check_Event_PtsJump,
        TsCheckEventType.DtsBackward => text.String_Check_Event_DtsBackward,
        TsCheckEventType.DtsAfterPts => text.String_Check_Event_DtsAfterPts,
        TsCheckEventType.AvSyncDrift => text.String_Check_Event_AvSyncDrift,
        TsCheckEventType.StreamGap => text.String_Check_Event_StreamGap,
        TsCheckEventType.MissingProgramTable => text.String_Check_Event_MissingProgramTable,
        TsCheckEventType.MissingPcr => text.String_Check_Event_MissingPcr,
        TsCheckEventType.MissingTimestamp => text.String_Check_Event_MissingTimestamp,
        TsCheckEventType.InvalidPacketHeader => text.String_Check_Event_InvalidPacketHeader,
        TsCheckEventType.SegmentContinuityReset => text.String_Check_Event_SegmentContinuityReset,
        _ => text.String_Check_Event_Unknown
    };

    /// <summary>
    /// 处理命令只给输入时，显示有助于补全参数的轻量信息，不写任何文件。复用 probe 的有界读取：
    /// 只读文件开头的节目表，不扫描整个文件；TS 的节目信息不需要 FFmpeg，只有非 TS 素材的轨道需要。
    /// </summary>
    internal static async Task<int> DescribeInputAsync(CLIText text, string path, InputView view, string? ffmpegRoot,
        JsonObject? json, CancellationToken token)
    {
        path = Path.GetFullPath(path);
        await using var input = OpenSource(path);
        var size = input.Length;
        if (json is not null)
        {
            if (view == InputView.Bytes)
            {
                var byteLayout = TsPacketLayout.Detect(input, token);
                var hasSync = byteLayout.GetSupport() != TsPacketLayoutSupport.NoSync;
                json["first_byte"] = 0;
                json["end_byte"] = size;
                json["packet_size"] = hasSync ? byteLayout.PacketSize : (int?)null;
                json["packet_offset"] = hasSync ? byteLayout.PacketOffset : (long?)null;
            }
            else
            {
                var code = await ProbeInputAsync(text, path, input, view, ffmpegRoot, json, token).ConfigureAwait(false);
                if (code != ExitCodes.Success)
                    return code;
            }
            json["file"] = path;
            json["size_bytes"] = size;
            return ExitCodes.Success;
        }

        WriteTextField(text.String_Inspect_File, path);
        WriteTextField(text.String_Inspect_Size, Invariant(size));
        switch (view)
        {
            case InputView.Bytes:
                // 任何文件都能按字节复制：可用范围是 [0, 文件大小)；TS 另列包长与第一个包的位置，便于按包对齐。
                WriteTextField(text.String_Inspect_FirstByte, "0");
                WriteTextField(text.String_Inspect_EndByte, Invariant(size));
                var layout = TsPacketLayout.Detect(input, token);
                var found = layout.GetSupport() != TsPacketLayoutSupport.NoSync;
                WriteTextField(text.String_Transport_PacketSize, found ? Invariant(layout.PacketSize) : "-");
                WriteTextField(text.String_Transport_PacketOffset, found ? Invariant(layout.PacketOffset) : "-");
                return ExitCodes.Success;
            default:
                return await ProbeInputAsync(text, path, input, view, ffmpegRoot, json, token).ConfigureAwait(false);
        }
    }

    /// <summary>concat 与 repair 只给输入时，按给定顺序列出各输入的角色、路径、大小与包长。</summary>
    internal static async Task<int> DescribeFilesAsync(CLIText text, IReadOnlyList<(InputRole Role, string Path)> files,
        JsonObject? json, CancellationToken token)
    {
        var rows = json is null ? null : new JsonArray();
        if (json is null)
            WriteTextField(text.String_Inspect_Inputs, Invariant(files.Count));
        for (var index = 0; index < files.Count; index++)
        {
            var (role, path) = files[index];
            path = Path.GetFullPath(path);
            await OpenSource(path).DisposeAsync();
            var (key, label) = role switch
            {
                InputRole.Reference => ("reference", text.String_Inspect_RoleReference),
                InputRole.Donor => ("donor", text.String_Inspect_RoleDonor),
                _ => ("part", text.String_Inspect_RolePart)
            };
            if (rows is not null)
            {
                var packetLayout = TsPacketLayout.Detect(path, token);
                rows.Add((JsonNode)new JsonObject
                {
                    ["input"] = index,
                    ["role"] = key,
                    ["path"] = path,
                    ["size_bytes"] = new FileInfo(path).Length,
                    ["packet_size"] = packetLayout.GetSupport() != TsPacketLayoutSupport.NoSync
                        ? packetLayout.PacketSize : (int?)null
                });
                continue;
            }
            CLIConsole.Heading(text.String_Inspect_InputHeading(index));
            WriteTextField("  " + text.String_Inspect_Role, label);
            WriteTextField("  " + text.String_Remux_Path, path);
            WriteTextField("  " + text.String_Inspect_Size, Invariant(new FileInfo(path).Length));
            var layout = TsPacketLayout.Detect(path, token);
            WriteTextField("  " + text.String_Transport_PacketSize,
                layout.GetSupport() != TsPacketLayoutSupport.NoSync ? Invariant(layout.PacketSize) : "-");
        }
        if (json is not null)
            json["inputs"] = rows;
        return ExitCodes.Success;
    }

    /// <summary>
    /// 查看工程（project 命令、export 仅指定工程文件时与 MCP 的 read_project）：显示源文件、保留或删除模式、剪辑方式、
    /// 片段数、合并条目数、导出队列和时间线上的每个片段。片段的序号从 1 起，与 export 的 --clip 一致。
    /// 源文件不在时照常显示，并标明它是否可用（原位置或工程文件夹中的同名文件）。
    /// </summary>
    internal static async Task<int> DescribeProjectAsync(CLIText text, string projectPath, JsonObject? json, CancellationToken token)
    {
        projectPath = Path.GetFullPath(projectPath);
        await OpenSource(projectPath).DisposeAsync();
        CutterProject project;
        try
        {
            if (new FileInfo(projectPath).Length > CutterProjectFile.MaximumProjectBytes)
                throw new InvalidDataException("The project file is too large.");
            project = CutterProjectFile.Deserialize(await File.ReadAllTextAsync(projectPath, token).ConfigureAwait(false), out _);
            CutterProjectFile.Validate(project, checkSourceFiles: false);
        }
        catch (Exception exception) when (exception is InvalidDataException or System.Text.Json.JsonException)
        {
            CLIConsole.Error(text.String_Export_ProjectInvalid(exception.Message));
            return ExitCodes.InvalidInput;
        }

        var joinerEntries = project.Joiner?.Entries.Count ?? 0;
        var folder = Path.GetDirectoryName(projectPath)!;
        bool Available(ProjectSource source) => File.Exists(source.Path) ||
            File.Exists(Path.Combine(folder, Path.GetFileName(source.Path)));

        if (json is not null)
        {
            json["project"] = projectPath;
            json["source"] = project.Source?.Path;
            json["source_available"] = project.Source is { } source ? Available(source) : (bool?)null;
            json["mode"] = project.Source is null ? null : project.ClipMode == ClipListMode.Remove ? "remove" : "keep";
            json["precision"] = project.Source is null ? null : project.CutMode == ClipCutMode.FrameAccurate ? "frame-accurate" : "keyframe";
            json["clips"] = project.Source is null ? (int?)null : project.Clips.Count;
            json["selected_clips"] = project.Source is null ? (int?)null : project.Clips.Count(clip => clip.IsSelected);
            json["joiner_entries"] = joinerEntries;
            json["timeline_clips"] = project.Source is null ? null : JsonRows(project.Clips.Select((clip, index) => (clip, index)),
                entry => new JsonObject
                {
                    ["clip"] = entry.index + 1,
                    ["name"] = ProjectExportPlanner.ClipName(entry.clip),
                    ["notes"] = entry.clip.Notes ?? "",
                    ["start"] = JsonSeconds(entry.clip.StartTime),
                    ["end"] = entry.clip.EndPosition < 0 ? null : JsonSeconds(entry.clip.EndTime),
                    ["selected"] = entry.clip.IsSelected,
                    ["needs_review"] = entry.clip.NeedsBoundaryReview
                });
            json["queue"] = JsonRows(project.Queue.Select((item, index) => (item, index)), entry => new JsonObject
            {
                ["queue_item"] = entry.index + 1,
                ["output"] = entry.item.OutputFilePath.Length > 0 ? entry.item.OutputFilePath : entry.item.GeneratedFileName,
                ["source"] = entry.item.Source.Path,
                ["source_available"] = Available(entry.item.Source),
                ["frame_accurate"] = entry.item.FrameAccurate is not null
            });
            return ExitCodes.Success;
        }

        WriteTextField(text.String_Export_Project, projectPath);
        if (project.Source is { } timelineSource)
        {
            WriteTextField(text.String_Inspect_Source, timelineSource.Path);
            WriteTextField(text.String_Inspect_SourceAvailable, YesNo(text, Available(timelineSource)),
                Available(timelineSource) ? null : Tone.Error);
            var remove = project.ClipMode == ClipListMode.Remove;
            WriteTextField(text.String_Cut_Mode, remove ? text.String_Cut_ModeRemove : text.String_Cut_ModeKeep);
            var exact = project.CutMode == ClipCutMode.FrameAccurate;
            WriteTextField(text.String_Cut_Precision, exact ? text.String_Cut_PrecisionFrame : text.String_Cut_PrecisionKeyFrame);
            WriteTextField(text.String_Inspect_Clips, Invariant(project.Clips.Count));
            WriteTextField(text.String_Inspect_SelectedClips, Invariant(project.Clips.Count(clip => clip.IsSelected)));
        }
        WriteTextField(text.String_Inspect_JoinerEntries, Invariant(joinerEntries));
        WriteTextField(text.String_Inspect_Queue, Invariant(project.Queue.Count));
        if (project.Source is not null && project.Clips.Count > 0)
        {
            CLIConsole.Heading(text.String_Inspect_ClipsHeading);
            for (var index = 0; index < project.Clips.Count; index++)
            {
                var clip = project.Clips[index];
                var flags = new List<string>();
                if (clip.IsSelected)
                    flags.Add(text.String_Inspect_ClipSelected);
                if (clip.NeedsBoundaryReview)
                    flags.Add(text.String_Inspect_ClipNeedsReview);
                var name = ProjectExportPlanner.ClipName(clip);
                Console.WriteLine(text.String_Inspect_ClipLine(index + 1, name.Length > 0 ? name : text.String_Inspect_ClipUnnamed,
                    ClipTime(text, clip.StartTime), ClipTime(text, clip.EndPosition < 0 ? null : clip.EndTime),
                    flags.Count > 0 ? $" [{string.Join(", ", flags)}]" : ""));
                if (!string.IsNullOrWhiteSpace(clip.Notes))
                    Console.WriteLine(text.String_Inspect_ClipNotes(clip.Notes.Trim().ReplaceLineEndings(" ")));
            }
        }
        for (var index = 0; index < project.Queue.Count; index++)
        {
            var item = project.Queue[index];
            CLIConsole.Heading(text.String_Inspect_QueueHeading(index + 1));
            WriteTextField("  " + text.String_Merge_Output,
                item.OutputFilePath.Length > 0 ? item.OutputFilePath : item.GeneratedFileName);
            WriteTextField("  " + text.String_Inspect_Source, item.Source.Path);
            WriteTextField("  " + text.String_Inspect_SourceAvailable, YesNo(text, Available(item.Source)),
                Available(item.Source) ? null : Tone.Error);
            WriteTextField("  " + text.String_Inspect_FrameAccurate, YesNo(text, item.FrameAccurate is not null));
        }
        return ExitCodes.Success;
    }
}
