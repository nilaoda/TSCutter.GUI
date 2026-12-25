using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.Editing;
using TSCutter.Core.IO;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.FFmpeg.Media;
using System.Text.Json.Nodes;

namespace TSCutter.CLI;

internal static partial class Commands
{
    /// <summary>
    /// 读取桌面端工程（.tscut）并导出，不修改工程文件。<paramref name="outputPath"/> 不为 null 时把时间线上的片段
    /// 合并为一个文件，与桌面端打开同一工程后执行的导出相同；<paramref name="selection"/> 可以改为按序号或名称选择片段，
    /// 也可以每个片段或每个名称各写一个文件到 <paramref name="outputDirectory"/>。
    /// <paramref name="queue"/> 时按保存的顺序执行导出队列。
    /// 源文件不在原位置时，改用工程文件夹中的同名文件，仍须通过保存的指纹校验。
    /// <paramref name="processing"/> 是写出 TS 或 M2TS 时的附加处理；队列中只用于它适用的输出。
    /// </summary>
    internal static async Task<int> ExportAsync(CLIText text, string projectPath, string? outputPath, bool queue,
        string? outputDirectory, TsOutputProcessing processing, string? ffmpegRoot, JsonObject? json,
        CancellationToken token, bool overwrite = false, MissingTablesMode missingTables = MissingTablesMode.Auto,
        ExportClipSelection? selection = null)
    {
        projectPath = Path.GetFullPath(projectPath);
        CutterProject project;
        try
        {
            await OpenSource(projectPath).DisposeAsync();
            project = CutterProjectFile.LoadNearSources(projectPath, out var relocated);
            foreach (var (original, moved) in relocated)
                CLIConsole.Notice(text.String_Export_SourceRelocated(original, moved));
        }
        catch (FileNotFoundException missing) when (missing.FileName is { } file && !MediaFileUtil.PathsEqual(file, projectPath))
        {
            CLIConsole.Error(text.String_Export_SourceMissing(file));
            return ExitCodes.FileError;
        }
        catch (ProjectSourceChangedException changed)
        {
            CLIConsole.Error(text.String_Export_SourceMismatch(changed.SourcePath));
            return ExitCodes.InvalidInput;
        }
        catch (Exception exception) when (exception is InvalidDataException or System.Text.Json.JsonException)
        {
            CLIConsole.Error(text.String_Export_ProjectInvalid(exception.Message));
            return ExitCodes.InvalidInput;
        }

        try
        {
            if (queue)
                return await ExportQueueAsync(text, projectPath, project, outputDirectory, processing, ffmpegRoot, json,
                    token, overwrite, missingTables);
            if (selection?.Mode is TimelineExportMode.Separate or TimelineExportMode.ByName)
                return await ExportTimelineFilesAsync(text, projectPath, project, outputDirectory!, selection, processing,
                    ffmpegRoot, json, token, overwrite, missingTables);
            return await ExportTimelineAsync(text, projectPath, project,
                [new TimelineOutput(Path.GetFullPath(outputPath!), ProjectExportPlanner.SelectTimelineClips(project, selection))],
                batch: false, processing, ffmpegRoot, json, token, overwrite, missingTables);
        }
        catch (Exception exception) when (DescribeClipFailure(text, exception,
                                              outputPath is null ? "" : ClipCutPlanning.ContainerOf(outputPath)) is { } failure)
        {
            if (failure.Message.Length > 0)
                CLIConsole.Error(failure.Message);
            return failure.ExitCode;
        }
    }

    /// <summary>
    /// 把时间线上的片段写入一个或多个文件，规划见 <see cref="ProjectExportPlanner.PlanTimelineAsync"/>。
    /// <paramref name="batch"/> 时按批量导出处理：写出前检查全部目标，某个文件失败时保留已写出的文件，最后列出每个文件的结果。
    /// </summary>
    private static async Task<int> ExportTimelineAsync(CLIText text, string projectPath, CutterProject project,
        IReadOnlyList<TimelineOutput> outputs, bool batch, TsOutputProcessing processing, string? ffmpegRoot,
        JsonObject? json, CancellationToken token, bool overwrite, MissingTablesMode missingTables, FFmpegLoader? ffmpeg = null)
    {
        var review = outputs.Sum(output => output.Clips.Count(clip => clip.NeedsBoundaryReview));
        if (review > 0)
            CLIConsole.Warning(text.String_Export_BoundaryReview(review));

        ffmpeg ??= new FFmpegLoader(text, ffmpegRoot);
        var options = ExportOptions(text, processing, missingTables, ffmpeg, batch, token);
        var plans = await ProjectExportPlanner.PlanTimelineAsync(project, outputs, options, token);
        var tasks = plans.Select(plan => plan.Task).ToArray();
        var protectedPaths = ProjectExportPlanner.ProtectedPaths(projectPath, project);
        if (!batch)
        {
            var modifiers = ExportModifiers.None;
            IReadOnlyList<string> flacFiles = [];
            await RunClipTasksAsync(text, tasks, protectedPaths, ffmpegRoot, ffmpeg.Loaded, json, token, (done, published) =>
            {
                modifiers = done;
                flacFiles = published;
            }, overwrite);
            var applied = AppliedOptions(project, plans[0].Applied!,
                options.AppliedAudioDelay(project.AudioDelayMs, project.AudioDelayEnabled));
            if (applied.Languages is not null)
                applied = applied with { SubtitleTracks = await ReadSubtitleTracksAsync(project, applied.LanguagesByPid, token) };
            WarnRebuildNotApplied(text, applied, modifiers);
            if (json is not null)
                json["project"] = projectPath;
            else
                WriteTextField(text.String_Export_Project, projectPath);
            WriteCutSummary(text, plans[0], outputs[0].Path, json, flacFiles, applied);
            return ExitCodes.Success;
        }

        await RunClipTasksAsync(text, tasks, protectedPaths, ffmpegRoot, ffmpeg.Loaded, json, token, overwrite: overwrite);
        if (json is not null)
            json["project"] = projectPath;
        else
            WriteTextField(text.String_Export_Project, projectPath);
        if (json is null)
            WriteTextField(text.String_Export_Items, Invariant(tasks.Length));
        WriteTaskSummary(text, tasks, tasks.Length, -1, json);
        if (json?["items"] is JsonArray items)
            for (var index = 0; index < items.Count; index++)
                items[index]!["clips"] = JsonNumbers(outputs[index].Clips.Select(clip => project.Clips.IndexOf(clip) + 1));
        return ExitCodes.Success;
    }

    /// <summary>
    /// 工程导出实际采用的轨道与音频设置，供摘要列出。延迟作用于预览视频所在的节目；MP4、MKV 等来源没有节目，轨道语言按流序号列出。
    /// </summary>
    private static CutOutputOptions AppliedOptions(CutterProject project, ClipExportPlan plan, int audioDelayMs)
    {
        var tracks = plan.AudioRebuild?.Tracks ?? [];
        return new CutOutputOptions(plan.ExcludedPids.Count > 0 ? plan.ExcludedPids : null, audioDelayMs,
            project.RemuxSettings is null ? project.PreviewSelection?.ProgramId : null)
        {
            Rebuild = plan.AudioRebuild,
            DolbyEPids = tracks.Count > 0 ? tracks.Select(track => track.Pid).ToArray() : null,
            Languages = plan.AudioLanguages ?? plan.StreamLanguages,
            LanguagesByPid = plan.AudioLanguages is not null
        };
    }

    /// <summary>工程来源中的字幕轨，用于在摘要中把字幕语言与音轨语言分开列出：TS 来源是 PID，其他来源是流序号。</summary>
    private static async Task<IReadOnlyCollection<int>> ReadSubtitleTracksAsync(CutterProject project, bool byPid, CancellationToken token)
    {
        var source = project.Source!.Path;
        if (byPid)
            return (await ClipCutPlanning.ReadTsCatalogAsync(source, token)).Programs.Values.SelectMany(program => program.StreamDefinitions)
                .Where(entry => entry.Value.IsSubtitle).Select(entry => entry.Key).ToHashSet();
        using var input = project.RemuxSettings?.Disc is { } disc
            ? InterruptibleInputFormatContext.Open(disc, () => token.IsCancellationRequested)
            : MediaInputFile.Open(source, () => token.IsCancellationRequested);
        input.LoadStreamInfo();
        return input.Streams.Where(stream => stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_SUBTITLE)
            .Select(stream => stream.Index).ToHashSet();
    }

    /// <summary>
    /// 按保存的顺序执行导出队列，规划见 <see cref="ProjectExportPlanner.PlanQueueAsync"/>。
    /// 写出前预检整个队列：帧精确支持、目标冲突与重名，有问题时一项都不写。
    /// </summary>
    private static async Task<int> ExportQueueAsync(CLIText text, string projectPath, CutterProject project,
        string? outputDirectory, TsOutputProcessing processing, string? ffmpegRoot, JsonObject? json,
        CancellationToken token, bool overwrite, MissingTablesMode missingTables)
    {
        var ffmpeg = new FFmpegLoader(text, ffmpegRoot);
        // 指定的处理方式用于全部缺少节目表的项目，任何一项不能这样处理时一项都不写；自动处理时每项各选可用的方式。
        var tasks = await ProjectExportPlanner.PlanQueueAsync(project, outputDirectory,
            ExportOptions(text, processing, missingTables, ffmpeg, batch: true, token), token);

        await RunClipTasksAsync(text, tasks, ProjectExportPlanner.ProtectedPaths(projectPath, project), ffmpegRoot,
            ffmpeg.Loaded, json, token, overwrite: overwrite);
        if (json is not null)
            json["project"] = projectPath;
        else
            WriteTextField(text.String_Export_Project, projectPath);
        if (json is null)
            WriteTextField(text.String_Export_Items, Invariant(tasks.Count));
        WriteTaskSummary(text, tasks, tasks.Count, -1, json);
        return ExitCodes.Success;
    }

    /// <summary>
    /// 工程导出的规划选项：按 --missing-tables 处理缺少的节目表（指定 auto、keep 以外的处理时要求写出 TS），
    /// 帧精确的时间戳归一化在标准错误上说明。
    /// </summary>
    private static ProjectExportOptions ExportOptions(CLIText text, TsOutputProcessing processing, MissingTablesMode missingTables,
        FFmpegLoader ffmpeg, bool batch, CancellationToken token) => new()
    {
        Processing = processing,
        RequireTsOutput = missingTables is not (MissingTablesMode.Auto or MissingTablesMode.Keep),
        EnsureFFmpeg = ffmpeg.Ensure,
        TimestampsNormalized = _ => CLIConsole.Warning(text.String_Cut_TimestampsNormalized),
        UnsupportedTracksExcluded = TracksExcluded(text),
        Prepare = (task, currentProgram) => ApplyMissingTablesAsync(text, task, missingTables, currentProgram, token, batch)
    };
}
