using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Protocol;
using TSCutter.Core.Editing;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Editing.AudioRebuild;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.FFmpeg.Muxing;

namespace TSCutter.Mcp;

/// <summary>read_project 与 export：查看工程中的片段，按剪辑点文件或工程导出。说明与告警用英文，随结果返回给大模型。</summary>
internal static partial class McpTools
{
    private static readonly McpTextParameter ProjectFile = new("file", "Absolute path of the project (.tscut).") { Required = true };

    /// <summary>read_project：列出工程中的片段与导出队列。</summary>
    private static McpToolDefinition ReadProjectTool => McpTool("read_project", "Read TSCutter project",
        "TSCutter: lists a TSCutter project (.tscut) without changing it: its source, keep or remove mode, cut precision, saved audio delay and export queue, and every timeline clip with its number, name, start and end (time and pts), notes, whether it is selected for export and whether its boundaries still need checking. export takes these numbers and names.",
        [ProjectFile],
        readOnly: true, McpReadProjectAsync);

    private static readonly McpTextParameter ExportFile = new("file", "Absolute path of a clip point file (.tscutpoints) or project (.tscut).") { Required = true };
    private static readonly McpTextParameter ExportOutput = new("output",
        "Absolute path of the video file to write; the extension sets the format: .mkv or .mp4; for a TS or M2TS source also .ts or .m2ts, the same as the source (or .tp for a .tp source); for other sources also .ts (tracks TS cannot hold are left out), .mov, .m4v or .webm. With mode separate or by_name, the absolute path of an existing folder instead, and the format follows the project.") { Required = true };
    private static readonly McpTextParameter ExportClips = new("clips",
        "Project only: clips to export by the numbers read_project lists, e.g. \"3\", \"1,3\" or \"2-5\". Together with names, clips matching either are exported. \"all\" exports every clip, also the ones not selected in the project. Default: the clips selected for export in the project, whatever the mode.");
    private static readonly McpTextListParameter ExportNames = new("names",
        "Project only: export the clips with these names; a name selects every clip that has it.");
    private static readonly McpChoiceParameter<TimelineExportMode> ExportMode = new("mode",
        [("merge", TimelineExportMode.Merge), ("separate", TimelineExportMode.Separate), ("by_name", TimelineExportMode.ByName)],
        "Project only. merge (default): one file. separate: one file per clip. by_name: one file per clip name, joining the clips with the same name (e.g. the parts of one episode) and named after it; each clip without a name gets its own file. separate and by_name only apply to projects that keep their clips.");
    private static readonly McpChoiceParameter<MissingTables> ExportMissingTables = new("missing_tables",
        [("auto", MissingTables.Auto), ("keep", MissingTables.Keep), ("supplement", MissingTables.Supplement), ("current-program", MissingTables.CurrentProgram), ("stop", MissingTables.Stop)],
        "What to do when TS or M2TS output has no complete program tables (PAT/PMT) near the start of a clip. A single keyframe clip with complete tables near its start, or right before its keyframe, is always copied byte for byte. auto (default): add the tables found near the cut to the start of the output, or else export only the video's program with rebuilt tables, or else write the source packets unchanged; the result says which was done. keep: write the source packets unchanged and say so in the result when tables are missing. Exports that rewrite data anyway (frame precision, merges, audio delay) also get tables at the start when the first ones come late, except with keep. supplement: add the tables found near the cut to the start of the output. current-program: export only the video's program with rebuilt tables, dropping the other programs. stop: write nothing. If supplement or current-program is not possible for a file, nothing is written. Values other than auto and keep need TS or M2TS output.");
    private static readonly McpIntegerParameter ExportDelay = new("audio_delay_ms", -AudioDelay.MaxMilliseconds, AudioDelay.MaxMilliseconds,
        "Audio delay in milliseconds: a positive value plays the sound later, a negative one earlier; the picture is unchanged. It applies to all audio tracks of the video's program. Default: the value saved in the project.");
    private static readonly McpBooleanParameter ExportDelayEnabled = new("audio_delay_enabled",
        "Whether to apply an audio delay in this export. false exports without it, even when the project has one enabled; true applies audio_delay_ms, or the value saved in the project. Default: true when audio_delay_ms is given, otherwise as saved in the project; a clip point file has no saved delay.");
    private static readonly McpBooleanParameter ExportOverwrite = new("overwrite", "Replace existing files. Default false.");

    /// <summary>export：按剪辑点文件或工程导出。</summary>
    private static McpToolDefinition ExportTool => McpTool("export", "Export with TSCutter",
        "TSCutter: exports clips of a clip point file or project with the same rules as exporting in the TSCutter desktop app. By default the clips selected for export are joined in timeline order into one video file; for a project, clips and names choose other clips (clips \"all\" takes every clip), and mode writes one file per clip or per clip name: for a recording with several episodes, name every part of an episode the same and use by_name to get one file per episode in one call. Clips written by this server are marked for review: export only when the user asks, normally after checking them in TSCutter. Returns the written files and the kept ranges.",
        [ExportFile, ExportOutput, ExportClips, ExportNames, ExportMode, ExportMissingTables, ExportDelay, ExportDelayEnabled, ExportOverwrite],
        readOnly: false, McpExportAsync);

    /// <summary>read_project：工程的源文件、模式、剪辑方式、时间线上的片段与导出队列，以英文文字返回。片段序号与 export 的 clips 一致。</summary>
    private static async Task<CallToolResult> McpReadProjectAsync(McpArguments args, CancellationToken token)
    {
        var file = args.ExistingFile(ProjectFile);
        if (!string.Equals(Path.GetExtension(file), ProjectExtension, StringComparison.OrdinalIgnoreCase))
            throw new McpToolException($"file must be a project ({ProjectExtension}).");
        var scope = args.Scope;
        ProjectSummary summary;
        try
        {
            summary = await ProjectSummary.LoadAsync(file, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException)
        {
            throw new McpToolException($"The project file is invalid: {exception.Message}");
        }

        var text = new StringBuilder();
        void Field(string label, string value) => text.AppendLine(CultureInfo.InvariantCulture, $"{label}: {value}");
        Field("Project", summary.ProjectPath);
        if (summary.SourcePath is not null)
        {
            Field("Source", summary.SourcePath);
            if (summary.Disc is { } disc)
                Field("Disc title", ProjectSummary.DescribeDisc(disc));
            Field("Source available", Available(summary.SourcePath, summary.SourceAvailable, summary.Disc));
            Field("Mode", summary.Remove ? "remove ranges" : "keep ranges");
            Field("Precision", summary.FrameAccurate ? "frame-accurate" : "keyframe");
            if (summary.AudioDelayMs != 0)
            {
                Field("Audio delay (ms)", summary.AudioDelayMs.ToString(CultureInfo.InvariantCulture));
                Field("Audio delay enabled", YesNo(summary.AudioDelayEnabled));
            }
            Field("Clips", summary.Clips.Count.ToString(CultureInfo.InvariantCulture));
            Field("Selected clips", summary.SelectedClips.ToString(CultureInfo.InvariantCulture));
        }
        Field("Joiner entries", summary.JoinerEntries.ToString(CultureInfo.InvariantCulture));
        Field("Queue items", summary.Queue.Count.ToString(CultureInfo.InvariantCulture));
        if (summary.Clips.Count > 0)
        {
            text.AppendLine("Timeline clips");
            foreach (var clip in summary.Clips)
            {
                var flags = new List<string>();
                if (clip.Selected)
                    flags.Add("selected");
                if (clip.NeedsReview)
                    flags.Add("needs review");
                var flagText = flags.Count > 0 ? $" [{string.Join(", ", flags)}]" : "";
                text.AppendLine(CultureInfo.InvariantCulture,
                    $"  {clip.Number}. {(clip.Name.Length > 0 ? clip.Name : "(no name)")}  {ClipTime(clip.Start, clip.StartPts)} – {ClipTime(clip.End, clip.EndPts)}{flagText}");
                if (!string.IsNullOrWhiteSpace(clip.Notes))
                    text.AppendLine(CultureInfo.InvariantCulture, $"      Notes: {clip.Notes.Trim().ReplaceLineEndings(" ")}");
            }
        }
        foreach (var item in summary.Queue)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"Queue item {item.Number}");
            Field("  Output", item.Output);
            Field("  Source", item.SourcePath);
            if (item.Disc is { } itemDisc)
                Field("  Disc title", ProjectSummary.DescribeDisc(itemDisc));
            Field("  Source available", Available(item.SourcePath, item.SourceAvailable, item.Disc));
            Field("  Segments", string.Join("; ", item.Ranges.Select(range => $"{TsCheckEvent.FormatTime(range.Start)} – {(range.End is { } end ? TsCheckEvent.FormatTime(end) : "end of file")}")));
            Field("  Frame-accurate", YesNo(item.FrameAccurate));
        }
        return McpText(text.ToString().TrimEnd());

        static string YesNo(bool value) => value ? "Yes" : "No";

        // 有范围时，来源在原位置或工程文件夹中、且在范围内才算可用，与导出时的规则相同；
        // 原位置在范围外时只说明在范围外，不查看那里有没有文件。
        // 光盘由外部读取库打开，不受范围约束，有范围时不能使用。
        string Available(string source, bool available, ProjectDisc? disc)
        {
            if (scope is null)
                return YesNo(available);
            if (disc is not null)
                return "No (this server cannot read discs)";
            var near = Path.Combine(Path.GetDirectoryName(file)!, CutterProjectFile.GetSourceFileName(source));
            if (scope.AllowsInput(source) && File.Exists(source) || scope.AllowsInput(near) && File.Exists(near))
                return "Yes";
            return scope.AllowsInput(source) ? "No" : "No (it is outside the folders this server can use)";
        }
        static string ClipTime(double? seconds, long? pts) => seconds is { } value && pts is { } known
            ? string.Create(CultureInfo.InvariantCulture, $"{TsCheckEvent.FormatTime(value)} (pts {known})")
            : "end of file";
    }

    /// <summary>
    /// 按剪辑点文件或工程导出，导出设置取工程保存的值，音频延迟可以用 audio_delay_ms 和 audio_delay_enabled 另外指定：
    /// 剪辑点文件写成一个文件；工程可以按序号或名称选择片段，也可以每个片段或每个名称各写一个文件到 output 指定的文件夹。
    /// 规划与执行和桌面端导出相同；
    /// 剪辑起点附近缺少节目表时按 missing_tables 处理，与桌面端导出前的选择相同，默认按提示的默认按钮处理并在结果中说明。进度按文件报告。
    /// </summary>
    private static async Task<CallToolResult> McpExportAsync(McpArguments args, CancellationToken token)
    {
        var file = args.ExistingFile(ExportFile);
        var output = args.AbsolutePath(ExportOutput);
        var overwrite = args.Get(ExportOverwrite) ?? false;
        var clips = args.Get(ExportClips) is { } clipText ? [clipText] : Array.Empty<string>();
        var names = args.Get(ExportNames);
        if (names.Any(string.IsNullOrWhiteSpace))
            throw new McpToolException("names must not contain an empty name.");
        var mode = args.Get(ExportMode) ?? TimelineExportMode.Merge;
        if (clips.Length > 0 && !ProjectExportPlanner.IsValidClipChoice(clips[0]))
            throw new McpToolException($"clips must be numbers from 1 separated by commas, or ranges such as 2-5, or \"all\", not {clips[0]}.");
        var project = string.Equals(Path.GetExtension(file), ProjectExtension, StringComparison.OrdinalIgnoreCase);
        if (!project && (clips.Length > 0 || names.Count > 0 || mode != TimelineExportMode.Merge))
            throw new McpToolException("clips, names and mode only apply to a project (.tscut).");
        var tables = args.Get(ExportMissingTables) ?? MissingTables.Auto;
        var delay = args.Get(ExportDelay);
        var delayEnabled = args.Get(ExportDelayEnabled);
        var files = mode != TimelineExportMode.Merge;
        if (files)
            RequireFolderInScope(args.Scope, output, ExportOutput.Name);
        else
            RequireInScope(args.Scope, output, ExportOutput.Name);
        if (files && !Directory.Exists(output))
            throw new McpToolException($"With mode {ExportMode.Choices.First(item => item.Value == mode).Text}, output must be an existing folder: {output}");
        if (files)
            RequireFolderInScope(args.Scope, output, ExportOutput.Name, exists: true);
        ClipPointFile? points = null;
        if (!project)
        {
            if (!string.Equals(Path.GetExtension(file), ClipPointExtension, StringComparison.OrdinalIgnoreCase))
                throw new McpToolException($"file must be a clip point file ({ClipPointExtension}) or a project ({ProjectExtension}).");
            try
            {
                points = CutterProjectFile.LoadClipPoints(file);
            }
            catch (Exception exception) when (exception is InvalidDataException or JsonException)
            {
                throw new McpToolException($"The clip point file is invalid: {exception.Message}");
            }
            RequireInScope(args.Scope, points.Source.Path, "The source video of the clip point file");
            if (!File.Exists(points.Source.Path))
                throw new McpToolException($"The source video of the clip point file was not found: {points.Source.Path}");
        }

        var notes = new List<string>();
        var options = new ProjectExportOptions
        {
            AudioDelayMs = delay, AudioDelayEnabled = delayEnabled,
            TimestampsNormalized = path =>
                notes.Add($"{Path.GetFileName(path)}: the source timestamps jump, so this export normalizes them."),
            UnsupportedTracksExcluded = (container, tracks) =>
                notes.Add($"{container.ToUpperInvariant()} cannot hold these source tracks, so the outputs leave them out: {string.Join(", ", tracks)}."),
            // 指定了 auto、keep 以外的处理时只能写出 TS 或 M2TS，与命令行的 --missing-tables 相同。
            RequireTsOutput = tables is not (MissingTables.Auto or MissingTables.Keep),
            Prepare = (task, currentProgram) => ApplyMissingTablesAsync(task, currentProgram, tables, files, notes, token)
        };
        // 要求应用延迟却没有数值时报错，不能写出没有延迟的文件而让调用方以为已经调整。
        if (points is not null && delayEnabled == true && delay is null)
            throw new McpToolException("audio_delay_ms is required with audio_delay_enabled true: a clip point file has no saved audio delay.");
        var appliedDelay = options.AppliedAudioDelay();
        IReadOnlyList<ClipExportTask> tasks;
        IReadOnlyList<CutPlan> plans;
        IReadOnlyList<int[]> groups = [];
        IReadOnlyList<string> protectedPaths = [file];
        try
        {
            if (points is not null)
                plans = [await ClipPointExportPlanner.PlanFileAsync(points, output, options, token).ConfigureAwait(false)];
            else
            {
                var loaded = LoadProject(file, notes, args.Scope);
                if (delayEnabled == true && delay is null && loaded.AudioDelayMs == 0)
                    throw new McpToolException("audio_delay_ms is required with audio_delay_enabled true: the project has no saved audio delay.");
                appliedDelay = options.AppliedAudioDelay(loaded.AudioDelayMs, loaded.AudioDelayEnabled);
                if (loaded.AudioDelayEnabled && AudioDelay.Clamp(loaded.AudioDelayMs) is var savedDelay and not 0 && savedDelay != appliedDelay)
                    notes.Add($"The audio delay saved in the project ({savedDelay} ms) was not used: this export has " +
                              (appliedDelay == 0 ? "no audio delay." : $"a delay of {appliedDelay} ms."));
                var selection = new ExportClipSelection(clips, names, mode);
                var outputs = files
                    ? ProjectExportPlanner.TimelineFileOutputs(loaded, output, selection, null, token)
                    : [new TimelineOutput(output, ProjectExportPlanner.SelectTimelineClips(loaded, selection))];
                var review = outputs.Sum(timeline => timeline.Clips.Count(clip => clip.NeedsBoundaryReview));
                if (review > 0)
                    notes.Add($"{review} exported clips have boundaries that were placed by time and not yet checked in the desktop app; " +
                              "they are exported as saved.");
                // 未指定片段时只导出勾选的片段，说明漏下了几个，免得调用方以为导出了全部。
                if (clips.Length == 0 && names.Count == 0 && loaded.Clips.Count(clip => !clip.IsSelected) is var left and > 0)
                    notes.Add((left == 1 ? "1 clip is" : $"{left} clips are") + " not selected for export in the project and left out; pass clips \"all\" to export every clip.");
                groups = outputs.Select(timeline => timeline.Clips.Select(clip => loaded.Clips.IndexOf(clip) + 1).ToArray()).ToArray();
                protectedPaths = ProjectExportPlanner.ProtectedPaths(file, loaded);
                plans = await ProjectExportPlanner.PlanTimelineAsync(loaded, outputs, options, token).ConfigureAwait(false);
            }
            tasks = plans.Select(plan => plan.Task).ToArray();
        }
        catch (Exception exception) when (!token.IsCancellationRequested &&
                                           DescribeExportFailure(exception, files ? "" : ClipCutPlanning.ContainerOf(output)) is { } failure)
        {
            return McpError(failure);
        }

        var flac = new List<string>[tasks.Count];
        using var status = McpProgress.Open();
        ClipExportBatchResult result;
        try
        {
            result = await ClipExportRunner.RunAsync(tasks, new ClipExportRunOptions
            {
                Overwrite = overwrite,
                ProtectedPaths = protectedPaths,
                Progress = index => new ImmediateProgress<double>(percent => status.Report("export",
                    $"[{index + 1}/{tasks.Count}] {Path.GetFileName(tasks[index].OutputPath)}", percent)),
                ItemEnded = _ => status.End(),
                Completed = (index, _, published) => flac[index] = [.. published],
                Retained = path => notes.Add($"An unfinished output could not be removed and was left at {path}.")
            }, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (!token.IsCancellationRequested &&
                                           DescribeExportFailure(exception, files ? "" : ClipCutPlanning.ContainerOf(output)) is { } failure)
        {
            return McpError(failure);
        }
        if (result.Cancelled)
            throw new OperationCanceledException(token);
        var failed = result.Items.ToList().FindIndex(item => item.Status == ClipExportItemStatus.Failed);
        if (failed >= 0 && result.Items[failed].Error is { } error)
        {
            var report = new StringBuilder(DescribeExportFailure(error, ClipCutPlanning.ContainerOf(tasks[failed].OutputPath))
                                           ?? $"The export failed: {error.Message}");
            if (tasks.Count > 1)
                for (var index = 0; index < tasks.Count; index++)
                    report.Append(CultureInfo.InvariantCulture, $"\n{index + 1}. {result.Items[index].Status switch
                    {
                        ClipExportItemStatus.Succeeded => "done",
                        ClipExportItemStatus.Failed => "failed",
                        _ => "skipped"
                    }}: {tasks[index].OutputPath}");
            foreach (var note in notes)
                report.Append('\n').Append(note);
            return McpError(report.ToString());
        }

        var json = new JsonObject();
        var text = new StringBuilder();
        if (files)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"Exported {tasks.Count} file(s) to {output}.");
            json["items"] = new JsonArray([.. tasks.Select((task, index) => (JsonNode)new JsonObject
            {
                ["index"] = index + 1,
                ["output"] = task.OutputPath,
                ["output_bytes"] = new FileInfo(task.OutputPath).Length,
                ["clips"] = new JsonArray([.. groups[index].Select(number => (JsonNode)number)]),
                ["kept"] = Spans(plans[index].Kept)
            })]);
        }
        else
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"Exported to {output}.");
            var plan = plans[0];
            json["output"] = output;
            json["output_bytes"] = new FileInfo(output).Length;
            json["mode"] = plan.Remove ? "remove" : "keep";
            json["precision"] = plan.FrameAccurate ? "frame-accurate" : "keyframe";
            if (groups.Count > 0)
                json["clips"] = new JsonArray([.. groups[0].Select(number => (JsonNode)number)]);
            json["kept"] = Spans(plan.Kept);
        }
        if (appliedDelay != 0)
            json["audio_delay_ms"] = appliedDelay;
        var published = flac.Where(list => list is not null).SelectMany(list => list).ToArray();
        if (published.Length > 0)
            json["output_flac"] = new JsonArray([.. published.Select(path => (JsonNode)path)]);
        foreach (var note in notes)
            text.AppendLine(note);
        text.Append(json.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }));
        return McpText(text.ToString());

        static JsonArray Spans(IReadOnlyList<ClipSpan> spans) => new([.. spans.Select(span => (JsonNode)new JsonObject
        {
            ["start"] = double.IsFinite(span.Start) ? span.Start : null,
            ["end"] = span.End is { } end && double.IsFinite(end) ? end : null,
            ["start_pts"] = span.StartPts,
            ["end_pts"] = span.EndPts
        })]);
    }

    /// <summary>读取工程；来源不在原位置而在工程文件夹中时改用那里的同名文件（仍须通过指纹核对），并在结果中说明。</summary>
    /// <summary>
    /// 读取工程并核对其中的全部来源（时间线、导出队列与拼接条目），与桌面端打开工程相同：原位置没有时改用工程文件夹中的同名文件。
    /// 有范围时，核对之前先确定每个来源用哪个位置：原位置在范围内且存在就用原位置，否则用范围内工程文件夹中的同名文件；
    /// 两者都不在范围内时不读取来源，直接报告，范围外的文件既不打开也不查看是否存在。
    /// </summary>
    private static CutterProject LoadProject(string file, List<string> notes, MediaWorkspace? scope)
    {
        try
        {
            IReadOnlyDictionary<string, string> relocated;
            CutterProject project;
            if (scope is null)
                project = CutterProjectFile.LoadNearSources(file, out relocated);
            else
            {
                var locations = ScopedSourceLocations(file, scope);
                project = CutterProjectFile.Load(file, locations);
                relocated = locations;
            }
            foreach (var (original, moved) in relocated)
                notes.Add($"Source {original} was found in the project folder: {moved}");
            return project;
        }
        catch (FileNotFoundException missing) when (missing.FileName is { } path && !MediaFileUtil.PathsEqual(path, file))
        {
            throw new McpToolException($"A project source file is missing: {path}. Put it next to the project file or at its saved location.");
        }
        catch (ProjectSourceChangedException changed)
        {
            throw new McpToolException($"The source does not match the one saved in the project: {changed.SourcePath}");
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException)
        {
            throw new McpToolException($"The project file is invalid: {exception.Message}");
        }
    }

    /// <summary>有范围时工程中各来源的位置：原路径 → 范围内工程文件夹中的同名文件；原位置可用的来源不列出。</summary>
    private static Dictionary<string, string> ScopedSourceLocations(string file, MediaWorkspace scope)
    {
        if (new FileInfo(file).Length > CutterProjectFile.MaximumProjectBytes)
            throw new InvalidDataException("The project file is too large.");
        var saved = CutterProjectFile.Deserialize(File.ReadAllText(file), out _);
        CutterProjectFile.Validate(saved, checkSourceFiles: false);
        if (CutterProjectFile.HasDiscSources(saved))
            throw new McpToolException("This server cannot read discs, so projects with a DVD or Blu-ray source cannot be exported here.");
        var folder = Path.GetDirectoryName(file)!;
        var locations = new Dictionary<string, string>(MediaFileUtil.PathComparer);
        foreach (var path in CutterProjectFile.EnumerateSources(saved).Select(source => source.Path).Distinct())
        {
            if (scope.AllowsInput(path) && File.Exists(path))
                continue;
            var near = Path.Combine(folder, CutterProjectFile.GetSourceFileName(path));
            if (scope.AllowsInput(near) && File.Exists(near) && !MediaFileUtil.PathsEqual(near, path))
                locations[path] = near;
            else if (!scope.AllowsInput(path))
                throw OutsideScope(scope, "A source of the project", path);
        }
        return locations;
    }

    /// <summary>
    /// missing_tables 的取值。Auto 与桌面端提示的默认按钮相同：能补充时补充，否则能仅导出当前节目时这样导出，
    /// 都不行时原样导出；其余与桌面端导出前缺少节目表时的选择相同。
    /// </summary>
    private enum MissingTables { Auto, Keep, Supplement, CurrentProgram, Stop }

    /// <summary>
    /// 与桌面端导出前的检查相同：写出 TS 或 M2TS、且不是按节目导出时，检查剪辑起点附近有没有完整的节目表（PAT/PMT）。
    /// 缺少时按 <paramref name="mode"/> 处理：原样导出并在结果中说明可用的处理、补充节目表、仅导出当前节目，或停止导出；
    /// 选择的处理对这个文件不可用时停止，一个文件都不写；自动处理时选这个文件可用的方式。节目表完整时不做任何改动。
    /// 节目表来得较晚、但还不算缺少时，会改写数据的导出自行在开头补上，不说明；指定原样导出时也不补。
    /// 多个文件时单项读取出错不中止导出：跳过检查并说明，该项的错误留给导出时报告。
    /// </summary>
    private static async Task<ClipExportTask> ApplyMissingTablesAsync(ClipExportTask task, int? currentProgram, MissingTables mode,
        bool batch, List<string> notes, CancellationToken token)
    {
        if (task.Job is not { ChecksProgramTables: true } job)
            return task;
        var name = Path.GetFileName(job.OutputPath);
        var found = await new ClipExportPreflight().FindMissingProgramTablesAsync([job.WithCurrentProgram(currentProgram)], batch,
            null, (_, exception) => notes.Add($"{name}: the program table check was skipped ({exception.Message}); any problem " +
                                              "with this file is reported when it is exported."), token).ConfigureAwait(false);
        if (found.Count == 0)
            return mode == MissingTables.Keep ? KeepTables() : task;
        var recovery = found[0].Recovery;
        var missing = $"{name}: no complete program tables (PAT/PMT) were found near the start of the clip";
        if (mode == MissingTables.Auto)
            mode = recovery is { CanSupplement: true } ? MissingTables.Supplement
                : recovery is { CanExportCurrentProgram: true } ? MissingTables.CurrentProgram
                : MissingTables.Keep;
        switch (mode)
        {
            case MissingTables.Keep:
                notes.Add($"{missing}; the output keeps the source packets unchanged. {TablesHint(recovery)}");
                return KeepTables();
            case MissingTables.Stop:
                throw new McpToolException($"{missing}, and missing_tables is stop; nothing was written. {TablesHint(recovery)}");
            case MissingTables.Supplement when recovery is not { CanSupplement: true }:
                throw new McpToolException($"{missing}, and complete tables for every program were not found near the cut " +
                                           $"either, so they cannot be supplemented; nothing was written. {TablesHint(recovery)}");
            case MissingTables.CurrentProgram when recovery is not { CanExportCurrentProgram: true }:
                throw new McpToolException($"{missing}, and the complete mapping of the video's program was not found near the " +
                                           $"cut either; nothing was written. {TablesHint(recovery)}");
        }
        notes.Add(mode == MissingTables.Supplement
            ? $"{missing}; the PAT/PMT found near the cut are added to the start of the output."
            : $"{missing}{(recovery!.CanSupplement ? "" : ", and complete tables for every program were not found near the cut either")}; " +
              $"only program {recovery.CurrentProgramId!.Value} is exported, with rebuilt tables, and the other programs are dropped.");
        return task.WithJob(job.WithProgramTables(
            mode == MissingTables.Supplement ? ProgramTablesChoice.Supplement : ProgramTablesChoice.CurrentProgram, recovery));

        ClipExportTask KeepTables() => task.WithJob(job.WithProgramTables(ProgramTablesChoice.Keep, null));
    }

    /// <summary>缺少节目表时可用的处理：能补充时只提补充，否则提仅导出当前节目；都不行时说明找不回节目表。</summary>
    private static string TablesHint(TsProgramTableRecovery? recovery) =>
        recovery is null ? UnrecoverableTables
        : recovery.CanSupplement
            ? "missing_tables supplement adds the PAT/PMT found near the cut to the start of the output; nothing is re-encoded."
            : recovery.CanExportCurrentProgram
                ? $"The source's program directory lists {recovery.ProgramCount} programs, but complete information was found " +
                  $"for only {recovery.CompletePrograms.Count}; missing_tables current-program exports only program " +
                  $"{recovery.CurrentProgramId!.Value} with rebuilt tables, dropping the others; nothing is re-encoded."
                : UnrecoverableTables;

    private const string UnrecoverableTables =
        "Complete tables could not be recovered near the cut; players or media information tools may not recognize every track.";

    /// <summary>帧精确剪辑不可用的原因。</summary>
    private static string SupportText(FrameAccurateSupport support) => support switch
    {
        FrameAccurateSupport.Codec => "the video codec is not supported",
        FrameAccurateSupport.Interlaced => "this type of interlaced video is not supported",
        FrameAccurateSupport.PixelFormat => "the pixel format is not supported",
        FrameAccurateSupport.Encoder => "no matching encoder is available",
        FrameAccurateSupport.Container => "the output container cannot hold these tracks",
        FrameAccurateSupport.GradualRefresh => "the video uses gradual refresh without full keyframes",
        _ => support.ToString()
    };

    /// <summary>
    /// 规划或写出时的错误说明；不属于导出的异常返回 null，交给通用处理。<paramref name="container"/> 是出错文件的输出格式，
    /// 不确定时为空。
    /// </summary>
    private static string? DescribeExportFailure(Exception exception, string container) => exception switch
    {
        McpToolException tool => tool.Message,
        ClipExportPlanException plan => DescribePlanFailure(plan),
        OutputRetainedException retained =>
            $"The output was left at {retained.Path} because its identity changed or safe removal is unavailable.",
        MediaOutputConflictException conflict => conflict.SameAsSource ? "The output must be a different file from the input."
            : Directory.Exists(conflict.Path) ? $"The output path is a folder: {conflict.Path}"
            : $"The output already exists (pass overwrite true to replace it): {conflict.Path}",
        OutputDirectoryNotFoundException missing => $"The output folder does not exist: {missing.OutputDirectory}",
        AudioRebuildFailedException failed => $"The audio rebuild saved in the export settings failed: {failed.InnerException!.Message}",
        FrameAccurateExportException frame => frame.Code switch
        {
            FrameAccurateExportError.Unsupported => $"Frame-accurate cutting is not available for this video: {SupportText(frame.Support)}",
            FrameAccurateExportError.SourceChanged => "The source changed while it was being exported.",
            FrameAccurateExportError.AudioRebuildWithDtsCorrection => "This source requires video DTS correction. Frame-accurate " +
                                                                      "export cannot rebuild audio tracks while correcting DTS.",
            FrameAccurateExportError.AudioRebuildRequiresNativeTs =>
                "Frame-accurate audio rebuilding is unavailable with the selected TS writer.",
            FrameAccurateExportError.SameFile => "The output must be a different file from the input.",
            FrameAccurateExportError.FrameNotFound or FrameAccurateExportError.NoRandomAccessPoint =>
                $"A cut frame cannot be located in the video: {frame.Detail}",
            _ => $"The export failed: {frame.Message}"
        },
        RemuxExportException remux => remux.Code switch
        {
            RemuxExportError.SourceChanged => "The source changed while it was being exported.",
            RemuxExportError.SameFile => "The output must be a different file from the input.",
            RemuxExportError.UnsafeGop => "A clip cannot start at its keyframe: pictures after it may depend on pictures before it, " +
                                          "so copying from there could corrupt the video. Choose another start, or use frame precision " +
                                          "if media_info reports it is available." + (remux.UsableStarts.Count == 0 ? ""
                                              : " Nearby keyframes that can be used as the start: " +
                                                string.Join(" / ", remux.UsableStarts.Select(TsCheckEvent.FormatTime))),
            _ => $"The export failed: {$"{remux.Code}: {remux.Message}".TrimEnd(' ', ':')}"
        },
        TsClipMergeException merge => merge.Code switch
        {
            TsClipMergeErrorCode.SourceChanged => "The source changed or lost packet sync while it was being exported.",
            TsClipMergeErrorCode.OutputMatchesSource => "The output must be a different file from the input.",
            TsClipMergeErrorCode.NoSync => "No valid TS packet layout was found.",
            TsClipMergeErrorCode.AudioDelayTracksUnavailable => merge.Arguments is [int target]
                ? $"Cannot tell which audio tracks belong to program {target}: neither the program tables near the cut point nor " +
                  "those at the start of the file list its audio. No output was written."
                : "Cannot tell which audio tracks to delay: audio near the cut point belongs to several programs, or no audio was " +
                  "found. No output was written.",
            _ => "The clip ranges are not usable in this file."
        },
        ProjectSourceChangedException changed => $"The source does not match the one saved in the project: {changed.SourcePath}",
        MediaMuxException mux => mux.Code switch
        {
            MediaMuxError.SameFile => "The output must be a different file from the input.",
            MediaMuxError.SourceChanged => "The source changed while it was being exported.",
            MediaMuxError.UnsupportedTrack => $"The {(container.Length > 0 ? container : "output")} container cannot hold these " +
                                              $"tracks without re-encoding: {mux.Message}. " +
                                              "Choose another container or leave these tracks out.",
            MediaMuxError.MissingTimestamp => $"Packets without timestamps cannot be remuxed without re-encoding: {mux.Message}",
            MediaMuxError.NonMonotonicTimestamp => $"Timestamps go backwards; this cannot be remuxed without re-encoding: {mux.Message}",
            MediaMuxError.NoPackets => "The input has no video, audio or subtitle tracks to export.",
            _ => $"The input cannot be read as media: {mux.Message}"
        },
        MediaMuxFailureException failure => $"FFmpeg failed while {failure.Operation switch
        {
            MediaMuxOperation.OpenInput => "opening the input",
            MediaMuxOperation.PrepareTracks => "preparing the tracks",
            MediaMuxOperation.CreateOutput => "creating the output",
            MediaMuxOperation.WriteHeader => "writing the container header",
            MediaMuxOperation.WritePackets => "writing packets",
            MediaMuxOperation.ConvertSubtitle => "converting subtitles",
            _ => "finishing the output"
        }} (track: {(failure.Track.Length == 0 ? "-" : failure.Track)}): " +
                                             (failure.Diagnostic.Length == 0 ? failure.Message
                                                 : failure.Diagnostic.ReplaceLineEndings(" ").Trim()),
        SourceTimestampException timestamps => $"The timestamps in this FLV start over after {timestamps.Seconds:F3} s (usually a live " +
                                              "stream that reconnected), so it cannot be cut. Repair its timestamps first.",
        SourceConfigurationException change => $"The video or audio settings of this FLV change at {change.Seconds:F3} s (for example, the live " +
                                               "stream switched resolution), so a clip cannot span that point. End the clip before it.",
        FFmpegException ffmpeg => $"The export failed: {ffmpeg.Message}",
        IOException or UnauthorizedAccessException or InvalidDataException => exception.Message,
        _ => null
    };

    private static string DescribePlanFailure(ClipExportPlanException plan)
    {
        var arguments = plan.Arguments;
        return plan.Code switch
        {
            ClipExportPlanError.NoTimeline => "The project has no timeline clips; it only has queued exports, which export does not run.",
            ClipExportPlanError.NoClips => "The project timeline has no clips.",
            ClipExportPlanError.NoSelection => "No clip is selected for export on the project timeline; choose clips with clips (\"all\" for every clip) or names.",
            ClipExportPlanError.InvalidClipNumbers =>
                $"clips must be numbers from 1 separated by commas, or ranges such as 2-5, or \"all\", not {arguments[0]}.",
            ClipExportPlanError.ClipNotFound => $"There is no clip {arguments[0]}; the project has {arguments[1]} clips.",
            ClipExportPlanError.ClipNameNotFound => ((string)arguments[1]).Length > 0
                ? $"No clip is named \"{arguments[0]}\". Clip names in the project: {arguments[1]}"
                : $"No clip is named \"{arguments[0]}\"; no clip in the project has a name.",
            ClipExportPlanError.FilesNeedKeepMode =>
                "mode separate and by_name only apply to projects that keep their clips, not ones that remove them.",
            ClipExportPlanError.ContainerMismatch => $"The output extension \"{arguments[0]}\" does not match this project; use {arguments[1]}.",
            ClipExportPlanError.NothingLeft => "Nothing is left after removing these ranges; no file was written.",
            ClipExportPlanError.RemarkEnd => "A removal end does not record the packet where playback resumes (saved by an older " +
                                             "version). Mark the end again in the TSCutter desktop app and save.",
            ClipExportPlanError.PcmContainer => $"The export settings rebuild audio as PCM (S302M), which {arguments[2]} cannot hold " +
                                                $"without re-encoding. Export to .{arguments[3]} instead, or change the audio output in " +
                                                "the TSCutter desktop app.",
            ClipExportPlanError.NoVideo => "The file has no video track.",
            ClipExportPlanError.VideoUnavailable => $"The video track cannot be used: {arguments[0]}",
            ClipExportPlanError.FrameAccurateUnsupported =>
                $"Frame-accurate cutting is not available for this video: {SupportText((FrameAccurateSupport)arguments[0])}",
            ClipExportPlanError.UnsupportedTracks => $"The {arguments[0]} container cannot hold these tracks without re-encoding: " +
                                                     $"{arguments[1]}. Choose another container or leave these tracks out.",
            ClipExportPlanError.DuplicateOutput => $"Two files would be written to the same path: {arguments[0]}",
            ClipExportPlanError.TsOutputRequired => "missing_tables other than auto and keep only applies to TS or M2TS output.",
            ClipExportPlanError.UnsupportedContainer =>
                $"The output extension \"{arguments[0]}\" is not supported. Use .ts, .m2ts, .mkv or .mp4; " +
                "sources other than TS can also use .mov, .m4v or .webm.",
            ClipExportPlanError.TsOutputNeedsTsSource => ((string)arguments[0]).Length == 0
                ? "This source cannot be cut to M2TS. Use .ts, .mp4, .mov, .m4v, .mkv or .webm."
                : "TS output needs a TS source with the same packet format (.ts for 188-byte, .m2ts for 192-byte packets).",
            ClipExportPlanError.PointsOtherSource => "These clip points were exported from a different file (its size or content " +
                                                    "differs). Open this file in the desktop app to relocate them.",
            ClipExportPlanError.PointsOtherTimeline => "These clip points were saved for this file, but its timeline now starts at a " +
                                                      "different frame (they come from an earlier version or another video track). " +
                                                      "Open this file in the desktop app to relocate them.",
            ClipExportPlanError.PointsTimeBased =>
                "These clip points were made for a time-based source and have no usable byte offsets.",
            ClipExportPlanError.PointsTrackMissing => $"The saved video track {arguments[0]} is not in the input.",
            ClipExportPlanError.ProgramNotFound => $"Program {arguments[0]} was not found in the input or lists no streams.",
            _ => plan.Message
        };
    }
}
