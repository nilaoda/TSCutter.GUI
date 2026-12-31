using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.Editing;
using TSCutter.Core.Media;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Processing;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Editing.Export;
using static TSCutter.FFmpeg.Editing.Export.ClipCutPlanning;
using TSCutter.FFmpeg.Editing.AudioRebuild;
using TSCutter.FFmpeg.Media;
using TSCutter.FFmpeg.Media.DolbyE;
using TSCutter.FFmpeg.Muxing;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TSCutter.CLI;

/// <summary>手输的一个区间 [Start, End)，单位为相对所选视频播放起点的秒数；End 为 null 表示到素材结尾。</summary>
internal readonly record struct ManualRange(double Start, double? End);

/// <summary>
/// 剪辑输出的轨道与音频设置，与桌面端导出设置相同：不输出的 TS 轨道（PID，不含所剪视频）与音频延迟。
/// <see cref="AudioDelayProgramId"/> 是 TS 关键帧剪辑中改写音频的节目；为 null 时改写全部音轨（输入只有一个节目）。
/// </summary>
internal sealed record CutOutputOptions(IReadOnlyList<int>? ExcludedPids, int AudioDelayMs, int? AudioDelayProgramId)
{
    public static readonly CutOutputOptions None = new(null, 0, null);

    /// <summary>写出时的音轨重建（杜比 E 转码、多轨合并）；不需要时为 null。</summary>
    public AudioRebuildPlan? Rebuild { get; init; }

    /// <summary>转码的杜比 E 轨（PID）；没有时为 null。</summary>
    public IReadOnlyList<int>? DolbyEPids { get; init; }

    /// <summary>合并的映射与分析推出的映射一致；为假表示按 --merge-unverified 合并。不合并，或映射取自工程而没有分析时为 null。</summary>
    public bool? MergeVerified { get; init; }

    /// <summary>交给导出规划的轨道与音频设置。</summary>
    public ClipOutputSettings Settings => new(ExcludedPids, AudioDelayMs, AudioDelayProgramId, Rebuild, Processing)
    {
        AudioLanguages = Languages
    };

    /// <summary>指定了语言的音轨与字幕轨，键是 PID（TS 来源）或流序号（其他来源）；没有时为 null。</summary>
    public IReadOnlyDictionary<int, string>? Languages { get; init; }

    /// <summary><see cref="Languages"/> 中的字幕轨，摘要中与音轨分开列出。</summary>
    public IReadOnlyCollection<int> SubtitleTracks { get; init; } = [];

    /// <summary><see cref="Languages"/> 的键是 PID，摘要中按 PID 的写法列出。</summary>
    public bool LanguagesByPid { get; init; }

    /// <summary>写出 TS 时的附加处理（起始时间归零、去除空包或纯填充包）。</summary>
    public TsOutputProcessing Processing { get; init; }
}

internal static partial class Commands
{
    /// <summary>
    /// 按时间保留或删除片段，或按桌面端保存的剪辑点文件导出，输出一个文件。
    /// 关键帧剪辑与桌面端相同：起点取不晚于该时刻的关键帧；保留模式的终点画面本身保留，TS 输出止于该画面压缩包结束处；
    /// 删除模式的范围是 [起点, 终点)，输出从终点关键帧所在的包恢复。帧精确剪辑按显示时间选择画面：
    /// 保留模式与桌面端的入点、出点相同，保留 [起点, 终点] 内的画面；删除模式去掉 [起点, 终点) 内的画面，终点画面保留。
    /// 边界处重新编码、中间直接复制。
    /// <paramref name="excludedPids"/> 中的 TS 轨道不输出，<paramref name="audioDelayMs"/> 推后或提前音频，与桌面端导出设置相同。
    /// <paramref name="dolbyE"/> 中的杜比 E 轨转码，<paramref name="merge"/> 把三条立体声音轨合并为 5.1；
    /// 两者都先经过与 tscutter audio 相同的探测，确认后才写出。输出的编码、声道布局、码率、语言与是否保留原轨可以指定，
    /// 检查规则与桌面端的输出设置相同。<paramref name="audioLanguages"/> 与 <paramref name="subtitleLanguages"/> 为音轨和字幕轨写入指定的语言，
    /// 键是 TS 来源的 PID 或其他来源的流序号，其余轨道保持来源的语言。<paramref name="processing"/> 是写出 TS 或 M2TS 时的附加处理，与桌面端设置中的同名选项相同。
    /// </summary>
    internal static async Task<int> CutAsync(CLIText text, string inputPath, string outputPath, IReadOnlyList<ManualRange> ranges,
        bool remove, string? pointsPath, bool frameAccurate, int? programId, int? videoPid, IReadOnlyList<int> excludedPids,
        int audioDelayMs, DolbyERequest dolbyE, MergeRequest? merge, TsOutputProcessing processing, string? ffmpegRoot,
        JsonObject? json, CancellationToken token, bool overwrite = false,
        MissingTablesMode missingTables = MissingTablesMode.Auto, IReadOnlyDictionary<int, string>? audioLanguages = null,
        IReadOnlyDictionary<int, string>? subtitleLanguages = null)
    {
        IReadOnlyCollection<int> audioTracks = [.. audioLanguages?.Keys ?? []], subtitleTracks = [.. subtitleLanguages?.Keys ?? []];
        var languagesGiven = audioTracks.Count + subtitleTracks.Count > 0;
        var rebuildRequested = dolbyE.TranscodedPids.Count > 0 || merge is not null;
        inputPath = Path.GetFullPath(inputPath);
        outputPath = Path.GetFullPath(outputPath);
        if (RejectOutput(text, outputPath, [inputPath], overwrite) is { } rejected)
            return rejected;
        await OpenSource(inputPath).DisposeAsync();

        var container = ContainerOf(outputPath);
        if (container is not ("ts" or "m2ts") && !RemuxContainers.IsValid(container))
        {
            CLIConsole.Error(text.String_Cut_UnsupportedContainer(Path.GetExtension(outputPath)));
            return ExitCodes.InvalidArguments;
        }
        if (OutputProcessingError(text, processing, container) is { } processingError)
        {
            CLIConsole.Error(processingError);
            return ExitCodes.InvalidArguments;
        }
        if (missingTables is not (MissingTablesMode.Auto or MissingTablesMode.Keep) && container is not ("ts" or "m2ts"))
        {
            CLIConsole.Error(text.String_Cut_MissingTablesNeedsTs);
            return ExitCodes.InvalidArguments;
        }
        var layout = TsPacketLayout.Detect(inputPath, token);
        var sourceTs = layout.GetSupport() == TsPacketLayoutSupport.Supported ? layout.Extension : null;
        if (sourceTs is not null && RemuxContainers.NeedsMatchingSource(container))
        {
            CLIConsole.Error(text.String_Cut_UnsupportedContainer(Path.GetExtension(outputPath)));
            return ExitCodes.InvalidArguments;
        }
        // 按 PID 选择轨道只适用于 TS 来源；MP4/MKV 来源的轨道由 remux --track 按流索引选择。
        // 杜比 E 转码与多轨合并在写出 TS 时进行，同样只适用于 TS 来源。
        if ((excludedPids.Count > 0 || rebuildRequested) && sourceTs is null)
        {
            CLIConsole.Error(excludedPids.Count > 0 ? text.String_Cut_ExcludeNeedsTs : text.String_Cut_AudioRebuildNeedsTs);
            return ExitCodes.InvalidArguments;
        }
        var ffmpegLoaded = false;
        MediaClipIndex? index = null;
        try
        {
            ClipPointFile? points = null;
            if (pointsPath is not null)
            {
                try
                {
                    points = CutterProjectFile.LoadClipPoints(Path.GetFullPath(pointsPath));
                }
                catch (Exception exception) when (exception is InvalidDataException or JsonException)
                {
                    CLIConsole.Error(text.String_Cut_PointsInvalid);
                    return ExitCodes.InvalidInput;
                }

                ClipPointExportPlanner.CheckSource(points, inputPath);
                remove = points.ClipMode == ClipListMode.Remove;
                frameAccurate = points.CutMode == ClipCutMode.FrameAccurate;
            }

            // TS 来源输出 TS 时包长须一致；其他来源可以输出 TS，不能输出 M2TS。
            if (container is "ts" or "m2ts" && container != (sourceTs ?? "ts"))
                throw new ClipPlanException(sourceTs is null ? text.String_Cut_KeyFrameRemuxContainer
                    : text.String_Cut_FrameAccurateTsContainer, ExitCodes.InvalidArguments);
            var remuxAfter = sourceTs is not null && container is "mkv" or "mp4";
            var cutOutput = remuxAfter ? ClipExportTask.TemporaryCutPath(outputPath, sourceTs!) : outputPath;
            var cutContainer = remuxAfter ? sourceTs! : container;

            // TS 来源选择轨道或改写音频时先读取节目清单，要排除的 PID 在读取帧索引之前检查。
            Core.TransportStream.Analysis.TsCheckResult? catalog = null;
            if (sourceTs is not null && (excludedPids.Count > 0 || languagesGiven || audioDelayMs != 0 || rebuildRequested))
            {
                catalog = await ReadTsCatalogAsync(inputPath, token);
                CheckExcludedPids(text, catalog, excludedPids, programId);
                CheckLanguagePids(text, catalog, audioTracks, subtitleTracks, excludedPids, programId);
            }

            // 已保存字节位置的 TS 关键帧剪辑直接按位置导出，不需要 FFmpeg；其他情况（包括探测、转码与合并音轨）都需要读取实际媒体。
            var bytePoints = points is { TimeBasedSource: false } && !frameAccurate && sourceTs is not null;
            RebuildPreparation? prepared = null;
            if (!bytePoints || remuxAfter || rebuildRequested)
            {
                if (LoadFFmpeg(text, ffmpegRoot) is { } unavailable)
                    return unavailable;
                ffmpegLoaded = true;
                // 转码与合并的音轨在读取帧索引之前探测并确认；auto 的节目要等确定所剪视频之后再选。
                if (rebuildRequested)
                    prepared = PrepareRebuild(text, inputPath, layout.PacketOffset, catalog!, excludedPids, dolbyE, merge,
                        programId, token);
                if (!bytePoints)
                    index = OpenIndex(inputPath, points?.PreviewSelection, videoPid, programId, token);
                // 来源的大小与内容已在上面核对；这里不一致说明同一文件的时间轴起点或时间基与保存时不同。
                if (index is not null && points is not null)
                    ClipPointExportPlanner.CheckTimeline(points, index);
            }

            // 确定所剪视频之后，检查它没有被排除并确定改写音频的节目；需要时探测并确认要转码或合并的音轨。
            var cutVideoPid = index?.VideoPid ?? videoPid ?? points?.PreviewSelection?.StreamId;
            var options = excludedPids.Count > 0 || audioDelayMs != 0 || rebuildRequested
                ? ResolveOutputOptions(text, catalog, excludedPids, audioDelayMs, programId, cutVideoPid, index?.ProgramId,
                    savedVideoTrack: index is null)
                : CutOutputOptions.None;
            if (prepared is not null)
                options = FinishRebuild(text, inputPath, layout.PacketOffset, catalog!, options, prepared, merge, programId,
                    cutVideoPid, index?.ProgramId, token);
            if (remuxAfter && options.Rebuild is { } rebuild)
                CheckPcmContainer(rebuild, container, cutContainer);
            if (processing != TsOutputProcessing.None)
                options = options with { Processing = processing };
            if (languagesGiven)
            {
                if (sourceTs is null)
                    CheckLanguageStreams(text, inputPath, audioTracks, subtitleTracks);
                // 被新音轨取代的来源不再输出。
                foreach (var pid in audioTracks)
                    if (options.Rebuild?.ReplacedPids.Contains(pid) == true)
                        throw new ClipPlanException(text.String_Cut_AudioLanguageReplaced(Pid(pid)), ExitCodes.InvalidArguments);
                options = options with
                {
                    Languages = (audioLanguages ?? new Dictionary<int, string>())
                        .Concat(subtitleLanguages ?? new Dictionary<int, string>()).ToDictionary(),
                    SubtitleTracks = subtitleTracks, LanguagesByPid = sourceTs is not null
                };
            }

            var label = Path.GetFileName(outputPath);
            CutPlan plan;
            if (points is not null)
                plan = await ClipPointExportPlanner.PlanAsync(label, inputPath, cutOutput, cutContainer, sourceTs, points, index,
                    programId, videoPid, options.Settings, catalog, () => CLIConsole.Warning(text.String_Cut_TimestampsNormalized),
                    token, TracksExcluded(text));
            else
                plan = await PlanRangesAsync(text, label, inputPath, cutOutput, cutContainer, sourceTs, ranges, remove,
                    frameAccurate, index!, programId, options, catalog, token);
            // 写出 TS 时与桌面端相同，导出前检查剪辑起点附近的节目表。
            if (!remuxAfter)
                plan = plan with
                {
                    Task = await ApplyMissingTablesAsync(text, plan.Task, missingTables,
                        index?.ProgramId ?? points?.PreviewSelection?.ProgramId, token)
                };
            if (remuxAfter)
                plan = plan with { Task = plan.Task.ThenRemux(outputPath, container) };
            index?.Dispose();
            index = null;

            var modifiers = ExportModifiers.None;
            IReadOnlyList<string> flacFiles = [];
            await RunClipTasksAsync(text, [plan.Task], [], ffmpegRoot, ffmpegLoaded, json, token, (done, published) =>
            {
                modifiers = done;
                flacFiles = published;
            }, overwrite);
            WarnRebuildNotApplied(text, options, modifiers);
            // 目标格式或剪辑精度不支持的轨道不输出：说明指定的语言没有写入，摘要也不列出。
            if (sourceTs is null && options.Languages is { } requested)
            {
                options = options with { Languages = plan.Task.Plan!.StreamLanguages };
                foreach (var track in requested.Keys.Where(track => options.Languages?.ContainsKey(track) != true))
                    CLIConsole.Warning(text.String_Cut_TrackLanguageUnused(
                        subtitleTracks.Contains(track) ? "--subtitle-language" : "--audio-language", Invariant(track)));
            }
            WriteCutSummary(text, plan, outputPath, json, flacFiles, options);
            return ExitCodes.Success;
        }
        catch (Exception exception) when (DescribeClipFailure(text, exception, container) is { } failure)
        {
            if (failure.Message.Length > 0)
                CLIConsole.Error(failure.Message);
            return failure.ExitCode;
        }
        finally
        {
            index?.Dispose();
        }
    }

    /// <summary>导出范围内没有承载这些音轨的节目表时，重建不会生效：输出照常完成，在标准错误中说明。</summary>
    private static void WarnRebuildNotApplied(CLIText text, CutOutputOptions options, ExportModifiers modifiers)
    {
        if (options.Rebuild is { HasDolbyE: true } && !modifiers.HasFlag(ExportModifiers.DolbyETranscoded))
            CLIConsole.Warning(text.String_Cut_DolbyENotApplied);
        if (options.Rebuild is { HasMerges: true } && !modifiers.HasFlag(ExportModifiers.ChannelsMerged))
            CLIConsole.Warning(text.String_Cut_MergeNotApplied);
    }

    /// <summary>
    /// 读取帧索引之前检查要排除的 PID：指定的节目须存在，每个 PID 须是开头节目表中列出的轨道，指定节目时须属于该节目。
    /// </summary>
    private static void CheckExcludedPids(CLIText text, Core.TransportStream.Analysis.TsCheckResult catalog,
        IReadOnlyList<int> excludedPids, int? programId)
    {
        if (programId is { } selected && !catalog.Programs.ContainsKey(selected))
            throw new ClipPlanException(text.String_Merge_ProgramNotFound(selected), ExitCodes.InvalidInput);
        foreach (var pid in excludedPids.Distinct().Order())
        {
            var owners = catalog.Programs.Values.Where(program => program.StreamDefinitions.ContainsKey(pid)).ToArray();
            if (owners.Length == 0)
                throw new ClipPlanException(text.String_Cut_ExcludePidNotFound(Pid(pid)), ExitCodes.InvalidInput);
            if (programId is { } scope && owners.All(owner => owner.ProgramNumber != scope))
                throw new ClipPlanException(text.String_Cut_ExcludePidNotInProgram(Pid(pid), scope), ExitCodes.InvalidArguments);
        }
    }

    /// <summary>读取帧索引之前检查 TS 来源中要指定语言的轨道：须是开头节目表中列出的音轨或字幕轨，没有被排除，
    /// 指定节目时须属于该节目；分成多种语言的字幕轨不能指定。</summary>
    private static void CheckLanguagePids(CLIText text, Core.TransportStream.Analysis.TsCheckResult catalog,
        IReadOnlyCollection<int> audioTracks, IReadOnlyCollection<int> subtitleTracks, IReadOnlyList<int> excludedPids, int? programId)
    {
        foreach (var pid in audioTracks)
        {
            if (!catalog.Programs.Values.Any(program => program.GetAudioPids().Contains(pid)))
                throw new ClipPlanException(text.String_Cut_AudioLanguageNotFound(Pid(pid)), ExitCodes.InvalidInput);
            CheckRebuildPid(text, catalog, excludedPids, programId, "--audio-language", pid);
        }
        foreach (var pid in subtitleTracks)
        {
            var definitions = catalog.Programs.Values.Select(program => program.StreamDefinitions.GetValueOrDefault(pid))
                .Where(definition => definition?.IsSubtitle == true).ToArray();
            if (definitions.Length == 0)
                throw new ClipPlanException(text.String_Cut_SubtitleLanguageNotFound(Pid(pid)), ExitCodes.InvalidInput);
            if (definitions.Any(definition => TsTrackLanguageDescriptor.HasSeveralLanguages(definition!.Descriptors)))
                throw new ClipPlanException(text.String_Cut_SubtitleLanguageSeveral(Pid(pid)), ExitCodes.InvalidInput);
            CheckRebuildPid(text, catalog, excludedPids, programId, "--subtitle-language", pid);
        }
    }

    /// <summary>其他来源按流序号指定语言，序号须对应音轨或字幕轨。</summary>
    private static void CheckLanguageStreams(CLIText text, string inputPath, IReadOnlyCollection<int> audioTracks,
        IReadOnlyCollection<int> subtitleTracks)
    {
        using var input = MediaInputFile.Open(inputPath, () => false);
        input.LoadStreamInfo();
        var tracks = RemuxExportService.DescribeTracks(input);
        foreach (var index in audioTracks)
            if (index >= tracks.Count || tracks[index].Type != AVMediaType.AVMEDIA_TYPE_AUDIO)
                throw new ClipPlanException(text.String_Cut_AudioLanguageNotFound(Invariant(index)), ExitCodes.InvalidInput);
        foreach (var index in subtitleTracks)
        {
            if (index >= tracks.Count || tracks[index].Type != AVMediaType.AVMEDIA_TYPE_SUBTITLE)
                throw new ClipPlanException(text.String_Cut_SubtitleLanguageNotFound(Invariant(index)), ExitCodes.InvalidInput);
            if (!tracks[index].CanSetLanguage)
                throw new ClipPlanException(text.String_Cut_SubtitleLanguageSeveral(Invariant(index)), ExitCodes.InvalidInput);
        }
    }

    /// <summary>
    /// 确定所剪视频之后的输出设置：所剪视频不能排除。TS 来源改写音频时，节目取 --program，否则取所剪视频在节目表中所属的节目，
    /// 节目表中找不到时取读取帧索引时视频所属的节目；输入有多个节目而仍无法确定时须用 --program 指定。
    /// 按保存的字节位置剪辑（<paramref name="savedVideoTrack"/>，没有帧索引）时，视频须在节目表中（指定节目时须属于该节目），
    /// 与按剪辑点导出时的检查相同。<paramref name="catalog"/> 为 null 表示来源不是 TS，此时只有音频延迟。
    /// </summary>
    private static CutOutputOptions ResolveOutputOptions(CLIText text, Core.TransportStream.Analysis.TsCheckResult? catalog,
        IReadOnlyList<int> excludedPids, int audioDelayMs, int? programId, int? videoPid, int? indexProgramId,
        bool savedVideoTrack)
    {
        if (catalog is null)
            return new CutOutputOptions(null, audioDelayMs, null);
        var excluded = excludedPids.Distinct().Order().ToArray();
        if (videoPid is { } video && excluded.Contains(video))
            throw new ClipPlanException(text.String_Cut_ExcludeVideoPid(Pid(video)), ExitCodes.InvalidArguments);
        var owner = catalog.Programs.Values.FirstOrDefault(program => videoPid is { } pid &&
            program.GetVideoPids().Contains(pid) && (programId is null || program.ProgramNumber == programId));
        if (savedVideoTrack && owner is null)
            throw new ClipPlanException(text.String_Cut_PointsTrackMissing($"0x{videoPid ?? -1:X4}"), ExitCodes.InvalidInput);
        int? delayProgram = null;
        if (audioDelayMs != 0)
        {
            delayProgram = programId ?? owner?.ProgramNumber ??
                (indexProgramId is { } indexed && catalog.Programs.ContainsKey(indexed) ? indexed : null);
            if (delayProgram is null && catalog.Programs.Count > 1)
                throw new ClipPlanException(text.String_Merge_AudioDelayNeedsProgram(catalog.Programs.Count),
                    ExitCodes.InvalidArguments);
        }
        return new CutOutputOptions(excluded.Length > 0 ? excluded : null, audioDelayMs, delayProgram);
    }

    /// <summary>读取帧索引之前已确认的重建：杜比 E 设置、合并候选，以及给定映射的节目、映射与是否经分析确认。</summary>
    private sealed record RebuildPreparation(IReadOnlyList<DolbyETrackSettings> DolbyE, IReadOnlyList<int>? DolbyEPids,
        IReadOnlyList<ChannelMergeProgramInfo> Candidates, ChannelMergeProgramInfo? Program, MergeMapping? Mapping, bool Verified);

    /// <summary>
    /// 在读取帧索引之前探测并确认要重建的音轨，与 tscutter audio 使用同一套探测：
    /// 杜比 E 轨须在 302M 中读到杜比 E 帧头；没有 --dolby-e-output 时按桌面端的默认输出转码（每个声道组一路 AC3），
    /// 给出时只写出列出的输出，声道组须存在，布局与码率须适用于该声道组；没有 --dolby-e-keep 时转码结果替换原轨。
    /// 合并输出按 5.1 来源检查，在打开输入之前完成。
    /// 给定的合并映射须是同一节目中可以合并的三条立体声音轨，并与分析推出的映射一致，
    /// 否则只有加 --merge-unverified 才合并（并在标准错误中说明分析结论）。auto 要等确定所剪视频后再选节目，
    /// 这里只确认输入中有合并候选。这些音轨不能同时被 --exclude-pid 排除；指定 --program 时须属于该节目。
    /// </summary>
    private static RebuildPreparation PrepareRebuild(CLIText text, string inputPath, long tsSyncOffset,
        Core.TransportStream.Analysis.TsCheckResult catalog, IReadOnlyList<int> excludedPids, DolbyERequest dolbyERequest,
        MergeRequest? merge, int? programId, CancellationToken token)
    {
        foreach (var spec in merge?.Outputs ?? [])
            if (spec.Resolve(MergedChannels, null, out _) is { } problem)
                throw new ClipPlanException(AudioOutputProblemText(text, "--merge-output", spec, problem, MergedChannels),
                    ExitCodes.InvalidArguments);
        using var input = OpenMedia(inputPath, tsSyncOffset, token);
        var dolbyE = new List<DolbyETrackSettings>();
        var requestedDolbyE = dolbyERequest.TranscodedPids.ToArray();
        if (requestedDolbyE.Length > 0)
        {
            var found = DolbyEProbe.Probe(input, inputPath, tsSyncOffset, token);
            foreach (var pid in requestedDolbyE)
            {
                if (!found.TryGetValue(pid, out var info))
                    throw new ClipPlanException(text.String_Cut_NotDolbyE(Pid(pid),
                        found.Count == 0 ? "-" : string.Join(' ', found.Keys.Order().Select(Pid))), ExitCodes.InvalidInput);
                CheckRebuildPid(text, catalog, excludedPids, programId, "--dolby-e", pid);
                dolbyE.Add(DolbyESettings(text, info, dolbyERequest));
            }
        }

        if (merge?.Mapping is not { } requested)
        {
            var candidates = merge is null ? [] : ChannelMergeProbe.Probe(input);
            if (merge is not null && candidates.Count == 0)
                throw new ClipPlanException(text.String_Cut_MergeNoCandidates, ExitCodes.InvalidInput);
            return new RebuildPreparation(dolbyE, requestedDolbyE.Length > 0 ? requestedDolbyE : null, candidates, null, null,
                false);
        }

        var program = MergeProgram(text, input, requested, programId);
        foreach (var pid in requested.Pids)
            CheckRebuildPid(text, catalog, excludedPids, programId, "--merge-stereo", pid);
        var analysis = AnalyzeMergeWithProgress(text, inputPath, tsSyncOffset, program, requested.Pids, token);
        var verified = analysis.Status == MergeStatus.Suggested && analysis.Suggestions[0].Matches(requested);
        if (!verified && !merge.Unverified)
            throw new ClipPlanException(text.String_Cut_MergeNotVerified(requested.Text,
                MergeStatusText(text, analysis.Status), SuggestionList(analysis)), ExitCodes.InvalidInput);
        if (!verified)
            CLIConsole.Warning(text.String_Cut_MergeUnverifiedWarning(requested.Text,
                MergeStatusText(text, analysis.Status), SuggestionList(analysis)));
        return new RebuildPreparation(dolbyE, requestedDolbyE.Length > 0 ? requestedDolbyE : null, [], program,
            requested, verified);
    }

    /// <summary>
    /// 确定所剪视频之后完成重建计划。auto 取 --program 指定的节目，否则所剪视频所属的节目（只有一个节目有候选时取它），
    /// 只在分析为该节目推出唯一的映射时采用。
    /// </summary>
    private static CutOutputOptions FinishRebuild(CLIText text, string inputPath, long tsSyncOffset,
        Core.TransportStream.Analysis.TsCheckResult catalog, CutOutputOptions options, RebuildPreparation prepared,
        MergeRequest? merge, int? programId, int? videoPid, int? indexProgramId, CancellationToken token)
    {
        var program = prepared.Program;
        var mapping = prepared.Mapping;
        var verified = prepared.Verified;
        if (merge is { Mapping: null })
        {
            var target = programId ?? catalog.Programs.Values
                .FirstOrDefault(item => videoPid is { } pid && item.GetVideoPids().Contains(pid))?.ProgramNumber
                ?? indexProgramId ?? (prepared.Candidates.Count == 1 ? prepared.Candidates[0].ProgramId : null);
            program = prepared.Candidates.FirstOrDefault(item => item.ProgramId == target)
                      ?? throw new ClipPlanException(text.String_Cut_MergeNoCandidates, ExitCodes.InvalidInput);
            var analysis = AnalyzeMergeWithProgress(text, inputPath, tsSyncOffset, program, null, token);
            if (analysis.Status != MergeStatus.Suggested)
                throw new ClipPlanException(text.String_Cut_MergeAutoFailed(program.ProgramId,
                    MergeStatusText(text, analysis.Status), SuggestionList(analysis)), ExitCodes.InvalidInput);
            mapping = analysis.Suggestions[0];
            verified = true;
            foreach (var pid in mapping.Pids)
                CheckRebuildPid(text, catalog, options.ExcludedPids ?? [], programId, "--merge-stereo", pid);
        }

        ChannelMergeSettings? mergeSettings = null;
        if (program is not null && mapping is not null)
        {
            var front = program.Tracks.First(track => track.Pid == mapping.Slots[0].Pid);
            mergeSettings = new ChannelMergeSettings
            {
                ProgramId = program.ProgramId, Merge = true,
                Sources = mapping.Slots.Select(slot => new ChannelMergeSource { Pid = slot.Pid, Swap = slot.Swap }).ToList(),
                KeepOriginal = merge?.Keep == true,
                Outputs = merge is { Outputs.Count: > 0 }
                    ? merge.Outputs.Select(spec =>
                    {
                        spec.Resolve(MergedChannels, front.Language, out var output);
                        return output;
                    }).ToList()
                    : [AudioRebuildDefaults.ChannelMerge(front.Language)]
            };
        }
        return options with
        {
            Rebuild = AudioRebuildPlan.Create(prepared.DolbyE, mergeSettings is null ? null : [mergeSettings]),
            DolbyEPids = prepared.DolbyEPids,
            MergeVerified = mergeSettings is null ? null : verified
        };
    }

    /// <summary>合并结果是一条 5.1 音轨，合并输出按 6 个声道的来源检查。</summary>
    private const int MergedChannels = 6;

    /// <summary>
    /// 一条杜比 E 轨的转码设置。没有 --dolby-e-output 时每个声道组一路默认输出；给出时按顺序写出列出的输出，
    /// 没写声道组的一项为每个声道组各生成一路。语言省略时取杜比 E 轨的语言。
    /// </summary>
    private static DolbyETrackSettings DolbyESettings(CLIText text, DolbyETrackInfo info, DolbyERequest request)
    {
        var settings = AudioRebuildDefaults.DolbyE(info, transcode: true);
        settings.KeepOriginal = request.Keep.Contains(info.Pid);
        var requested = request.Outputs.Where(output => output.Pid == info.Pid).ToArray();
        if (requested.Length == 0)
            return settings;
        settings.Outputs = [];
        foreach (var item in requested)
        {
            var groups = info.Programs.Where(program => item.Group is null || program.Number == item.Group).ToArray();
            if (groups.Length == 0)
                throw new ClipPlanException(text.String_Cut_DolbyEGroupMissing(item.Text, Pid(info.Pid),
                    string.Join(' ', info.Programs.Select(program => Invariant(program.Number)))), ExitCodes.InvalidArguments);
            foreach (var group in groups)
            {
                if (item.Spec.Resolve(group.ChannelCount, info.Language, out var output) is { } problem)
                    throw new ClipPlanException(AudioOutputProblemText(text, "--dolby-e-output", item.Spec, problem,
                        group.ChannelCount, item.Text), ExitCodes.InvalidArguments);
                settings.Outputs.Add(output.CopyTo(new DolbyEOutput { Program = group.Number }));
            }
        }
        return settings;
    }

    /// <summary>一路输出不适用于来源时的诊断：列出该编码与来源声道数下可选的布局或码率。</summary>
    private static string AudioOutputProblemText(CLIText text, string option, AudioOutputSpec spec, AudioOutputProblem problem,
        int sourceChannels, string? given = null)
    {
        spec.Resolve(sourceChannels, null, out var output);
        var value = given ?? AudioOutputSpec.Format(output);
        var codec = AudioOutputSpec.CodecName(spec.Codec);
        return problem switch
        {
            AudioOutputProblem.LayoutUnavailable => text.String_Cut_AudioLayoutUnavailable(option, value,
                AudioOutputSpec.LayoutName(output.Layout), codec, Invariant(sourceChannels),
                string.Join(' ', AudioOutputCodecInfo.Layouts(spec.Codec, sourceChannels).Select(AudioOutputSpec.LayoutName))),
            AudioOutputProblem.LosslessBitrate => text.String_Cut_AudioBitrateLossless(option, value, codec),
            _ => text.String_Cut_AudioBitrateUnavailable(option, value, codec,
                Invariant(AudioOutputCodecInfo.OutputChannels(spec.Codec, output.Layout, sourceChannels)),
                string.Join(' ', AudioOutputCodecInfo.Bitrates(spec.Codec,
                    AudioOutputCodecInfo.OutputChannels(spec.Codec, output.Layout, sourceChannels)).Select(value => Invariant(value))))
        };
    }

    /// <summary>要转码、合并或指定语言的音轨不能同时被 --exclude-pid 排除；指定 --program 时须属于该节目。</summary>
    private static void CheckRebuildPid(CLIText text, Core.TransportStream.Analysis.TsCheckResult catalog,
        IReadOnlyList<int> excludedPids, int? programId, string option, int pid)
    {
        if (excludedPids.Contains(pid))
            throw new ClipPlanException(text.String_Cut_RebuildExcluded(option, Pid(pid)), ExitCodes.InvalidArguments);
        if (programId is { } scope && catalog.Programs.TryGetValue(scope, out var program) &&
            !program.StreamDefinitions.ContainsKey(pid))
            throw new ClipPlanException(text.String_Cut_AudioPidNotInProgram(option, Pid(pid), scope),
                ExitCodes.InvalidArguments);
    }

    private static MergeProgramAnalysis AnalyzeMergeWithProgress(CLIText text, string inputPath, long tsSyncOffset,
        ChannelMergeProgramInfo program, IReadOnlyList<int>? requested, CancellationToken token)
    {
        var status = new ProgressLine(text);
        try
        {
            return AnalyzeMerge(inputPath, tsSyncOffset, program, requested,
                status.Enabled ? new ImmediateProgress<double>(value => status.Report("audio_analysis", text.String_Audio_Progress, value * 100)) : null,
                token);
        }
        finally
        {
            status.End();
        }
    }

    private static void CheckRangeStarts(CLIText text, IReadOnlyList<ManualRange> ranges, MediaClipIndex index)
    {
        foreach (var range in ranges)
            if (range.Start >= index.Duration + ClipRangePlanner.BoundaryTolerance)
                throw new ClipPlanException(text.String_Cut_RangeBeyondEnd(TsTime(range.Start), TsTime(index.Duration)),
                    ExitCodes.InvalidInput);
    }

    /// <summary>
    /// 手输区间对应的保留段，起止精确到画面，重叠或相接的合为一段；<paramref name="remove"/> 时区间是要删除的范围。
    /// 各段的终点都是第一个不输出的画面。
    /// </summary>
    private static List<KeptRange> PreciseRanges(CLIText text, MediaClipIndex index, IReadOnlyList<ManualRange> ranges, bool remove)
    {
        var kept = new List<KeptRange>();
        foreach (var interval in remove ? KeptIntervals(MergeRemoved(ranges)) : ranges)
        {
            var start = interval.Start <= 0 ? index.FrameAtOrAfter(index.OriginPts)
                : index.FrameAtOrAfter(FirstPtsFrom(index, interval.Start));
            // 保留模式与桌面端的出点相同，终点时刻显示的画面保留，片段止于其后一帧；
            // 删除模式取反得到的保留段止于删除起点，该画面属于删除范围。
            ClipFrame? end = null;
            var empty = false;
            if (interval.End is { } endTime)
            {
                if (remove)
                    end = index.FrameAtOrAfter(FirstPtsFrom(index, endTime));
                else if (index.FrameAtOrBefore(ShownByPts(index, endTime)) is { } lastKept && start is { } opening && lastKept.Pts >= opening.Pts)
                    end = index.FrameAtOrAfter(lastKept.Pts + 1);
                else
                    empty = true;
            }
            if (start is not { } first || empty || end is { } last && last.Pts <= first.Pts)
            {
                if (remove)
                    continue;
                throw new ClipPlanException(text.String_Cut_EmptyRange(TsTime(interval.Start), ClipTime(text, interval.End)),
                    ExitCodes.InvalidInput);
            }
            kept.Add(new KeptRange(Boundary(first), end is { } stop ? Boundary(stop) : null));
        }
        return kept.Count > 0 ? ClipSegmentMerger.Merge(kept)
            : throw new ClipPlanException(text.String_Cut_NothingLeft, ExitCodes.InvalidInput);

        KeptBoundary Boundary(ClipFrame frame) => new(index.Seconds(frame.Pts), frame.Pts, frame.Position);
    }

    private static async Task<CutPlan> PlanRangesAsync(CLIText text, string label, string inputPath, string outputPath,
        string container, string? sourceTs, IReadOnlyList<ManualRange> ranges, bool remove, bool frameAccurate,
        MediaClipIndex index, int? programId, CutOutputOptions options, Core.TransportStream.Analysis.TsCheckResult? catalog,
        CancellationToken token)
    {
        CheckRangeStarts(text, ranges, index);
        var requested = ranges.Select(range => new ClipSpan(range.Start, range.End)).ToArray();
        var removedUnion = remove ? MergeRemoved(ranges) : [];
        var kept = new List<ClipSpan>();
        var removedApplied = new List<ClipSpan>();

        if (frameAccurate)
        {
            var settings = FrameAccurateSettings(inputPath, index, container, sourceTs, programId, options.ExcludedPids,
                options.AudioDelayMs, TracksExcluded(text));
            if (sourceTs is null)
                settings.AudioLanguages = AudioTrackLanguages.Snapshot(options.Languages);
            var segments = PreciseRanges(text, index, ranges, remove).Select(range => new FrameAccurateExportSegment(inputPath,
                range.Start.Pts, range.End?.Pts, settings.Snapshot(), EndExclusive: range.End is not null)).ToList();
            kept.AddRange(FrameAccurateSpans(index, segments));
            if (remove)
                removedApplied.AddRange(removedUnion.Select(range => new ClipSpan(range.Start, range.End)));
            var request = await PrepareFrameAccurateAsync(text, new FrameAccurateExportRequest(outputPath, segments), token);
            return new CutPlan(ClipExportTask.FrameAccurate(label, request, options.Rebuild, options.ExcludedPids, options.Processing,
                audioLanguages: sourceTs is null ? null : options.Languages), remove, true, requested, kept,
                removedApplied);
        }

        // 关键帧剪辑：起点取不晚于该时刻的关键帧；终点同样对齐到关键帧，起止落在同一关键帧时终点延到下一个关键帧（没有则到结尾）。
        (ClipFrame Start, ClipFrame? End) Align(ManualRange range)
        {
            var start = index.KeyFrameAtOrBefore(ShownByPts(index, range.Start));
            if (range.End is not { } endTime)
                return (start, null);
            var end = index.KeyFrameAtOrBefore(ShownByPts(index, endTime));
            return end.Pts > start.Pts ? (start, end) : (start, index.KeyFrameAfter(start.Pts));
        }

        if (!remove)
        {
            var mergeRanges = new List<TsClipMergeRange>();
            var remuxSegments = new List<RemuxExportSegment>();
            var remuxSettings = sourceTs is null
                ? RemuxSettings(inputPath, index, container, programId, options.AudioDelayMs, TracksExcluded(text)) : null;
            if (remuxSettings is not null)
                remuxSettings.AudioLanguages = AudioTrackLanguages.Snapshot(options.Languages);
            foreach (var range in ranges)
            {
                var (start, end) = Align(range);
                var startTime = index.Seconds(start.Pts);
                double? endTime = end is { } stop ? index.Seconds(stop.Pts) : null;
                if (remuxSettings is not null)
                    remuxSegments.Add(new RemuxExportSegment(inputPath, startTime, endTime, remuxSettings.Snapshot()));
                else
                {
                    var endPosition = end is { } frame
                        ? await TsClipBoundaryResolver.ResolveEndAsync(inputPath, frame.Position, index.Pts90k(frame.Pts),
                            frame.Signature, token, index.FieldContinuation)
                        : -1;
                    mergeRanges.Add(new TsClipMergeRange(start.Position, endPosition, startTime, endTime ?? index.Duration));
                }
            }
            if (remuxSettings is not null)
            {
                var segments = ClipSegmentMerger.Merge(remuxSegments);
                return new CutPlan(ClipExportTask.Remux(label, new RemuxExportRequest(outputPath, segments), options.Processing),
                    false, false, requested, RemuxSpans(segments), removedApplied);
            }
            var finalRanges = FinalTsRanges(inputPath, mergeRanges);
            var task = await ClipPointExportPlanner.TsKeyFrameTaskAsync(label, inputPath, outputPath, index.VideoPid, programId,
                finalRanges, options.Settings, token, catalog);
            return new CutPlan(task, false, false, requested, TsSpans(finalRanges), removedApplied);
        }

        var removed = removedUnion.Select(range =>
        {
            var (start, end) = Align(range);
            removedApplied.Add(new ClipSpan(index.Seconds(start.Pts), end is { } stop ? index.Seconds(stop.Pts) : null));
            return end is { } frame
                ? new RemovedRange(index.Seconds(start.Pts), start.Pts, start.Position, null,
                    index.Seconds(frame.Pts), frame.Pts, frame.Position, null, false)
                : new RemovedRange(index.Seconds(start.Pts), start.Pts, start.Position, null, index.Duration, 0, -1, null, true);
        }).ToList();
        var keptRanges = ClipRangePlanner.Complement(removed, new KeptBoundary(0, index.OriginPts, 0), index.Duration);
        if (keptRanges.Count == 0)
            throw new ClipPlanException(text.String_Cut_NothingLeft, ExitCodes.InvalidInput);
        kept.AddRange(keptRanges.Select(range => new ClipSpan(range.Start.Time, range.End?.Time)));
        if (sourceTs is null)
        {
            var settings = RemuxSettings(inputPath, index, container, programId, options.AudioDelayMs, TracksExcluded(text));
            settings.AudioLanguages = AudioTrackLanguages.Snapshot(options.Languages);
            return new CutPlan(ClipExportTask.Remux(label, new RemuxExportRequest(outputPath, keptRanges.Select(range =>
                    ClipExportSegments.Remux(inputPath, range, settings, endExclusive: true)).ToArray()), options.Processing),
                true, false, requested, kept, MergeSpans(removedApplied));
        }
        var keptTs = FinalTsRanges(inputPath, keptRanges.Select(range => ClipExportSegments.Transport(range, index.Duration)).ToArray());
        var tsTask = await ClipPointExportPlanner.TsKeyFrameTaskAsync(label, inputPath, outputPath, index.VideoPid, programId,
            keptTs, options.Settings, token, catalog, forceMerge: true);
        return new CutPlan(tsTask, true, false, requested, TsSpans(keptTs), MergeSpans(removedApplied));
    }

    /// <summary>MP4、MKV 等来源剪辑为 TS 时，说明 TS 无法保留、因此没有输出的轨道。</summary>
    private static Action<string, IReadOnlyList<string>> TracksExcluded(CLIText text) => (container, tracks) =>
        CLIConsole.Warning(text.String_Export_UnsupportedTracks(container.ToUpperInvariant(), string.Join(", ", tracks)));

    /// <summary>删除范围按时间排序并合并重叠或相接的部分；开放到结尾的范围吸收其后的全部范围。</summary>
    private static List<ManualRange> MergeRemoved(IEnumerable<ManualRange> ranges)
    {
        var result = new List<ManualRange>();
        foreach (var range in ranges.OrderBy(range => range.Start))
        {
            if (result.Count > 0 && (result[^1].End is null || range.Start <= result[^1].End))
            {
                var previous = result[^1];
                result[^1] = previous with
                {
                    End = previous.End is null || range.End is null ? null : Math.Max(previous.End.Value, range.End.Value)
                };
            }
            else result.Add(range);
        }
        return result;
    }

    /// <summary>删除范围（已合并）之外的保留区间，按时间排列：开头、各范围之间与最后一个范围之后。</summary>
    private static List<ManualRange> KeptIntervals(IReadOnlyList<ManualRange> removed)
    {
        var result = new List<ManualRange>();
        double? cursor = 0;
        foreach (var range in removed)
        {
            if (cursor is { } start && range.Start > start)
                result.Add(new ManualRange(start, range.Start));
            cursor = range.End;
        }
        if (cursor is { } last)
            result.Add(new ManualRange(last, null));
        return result;
    }

    private static string TsTime(double seconds) => Core.TransportStream.Analysis.TsCheckEvent.FormatTime(seconds);

    /// <summary>
    /// 剪辑摘要：模式、精度、请求的区间、实际删除的区间与输出中的保留段（时间轴秒数）；
    /// 指定了轨道选择、轨道语言或音频延迟时另列不输出的 PID、各轨道的语言、延迟与改写音频的节目，并列出写出时采用的 TS 输出处理。
    /// </summary>
    private static void WriteCutSummary(CLIText text, CutPlan plan, string outputPath, JsonObject? json,
        IReadOnlyList<string> flacFiles, CutOutputOptions? options = null)
    {
        var processing = plan.Task.Plan?.OutputProcessing ?? TsOutputProcessing.None;
        if (json is not null)
        {
            json["mode"] = plan.Remove ? "remove" : "keep";
            json["precision"] = plan.FrameAccurate ? "frame-accurate" : "keyframe";
            json["excluded_pids"] = JsonNumbers(options?.ExcludedPids ?? []);
            json["audio_languages"] = LanguageRows(subtitles: false);
            json["subtitle_languages"] = LanguageRows(subtitles: true);
            json["dolby_e_pids"] = JsonNumbers(options?.DolbyEPids ?? []);
            var dolbyTracks = options?.Rebuild?.Tracks ?? [];
            json["dolby_e_output"] = JsonRows(dolbyTracks.SelectMany(track => track.Outputs
                .Where(output => output.Enabled).Select(output => (track.Pid, Output: output))), entry =>
            {
                var row = JsonAudioOutput(entry.Output);
                row["pid"] = entry.Pid;
                row["program"] = entry.Output.Program;
                return row;
            });
            json["dolby_e_keep"] = JsonNumbers(dolbyTracks.Where(track => track.KeepOriginal).Select(track => track.Pid));
            var mergeSettings = options?.Rebuild?.Merges ?? [];
            json["merge_stereo"] = mergeSettings.Count == 0 ? null : JsonRows(mergeSettings.SelectMany(settings => settings.Sources
                .Select(source => (settings.ProgramId, Source: source))), entry => new JsonObject
            {
                ["program"] = entry.ProgramId,
                ["pid"] = entry.Source.Pid,
                ["swap"] = entry.Source.Swap
            });
            json["merge_verified"] = options?.MergeVerified;
            json["merge_output"] = JsonRows(mergeSettings.SelectMany(settings => settings.Outputs
                .Where(output => output.Enabled).Select(output => (settings.ProgramId, Output: output))), entry =>
            {
                var row = JsonAudioOutput(entry.Output);
                row["program"] = entry.ProgramId;
                return row;
            });
            json["merge_keep"] = JsonRows(mergeSettings, settings => settings.KeepOriginal);
            json["audio_delay_seconds"] = options is { AudioDelayMs: not 0 } delay ? delay.AudioDelayMs / 1000.0 : (double?)null;
            json["audio_delay_program"] = options is { AudioDelayMs: not 0 } delayedOptions ? delayedOptions.AudioDelayProgramId : null;
            json["output_processing"] = JsonProcessing(processing);
            json["requested"] = JsonRows(plan.Requested, JsonSpan);
            json["removed"] = JsonRows(plan.Removed, JsonSpan);
            json["kept"] = JsonRows(plan.Kept, JsonSpan);
            json["segments"] = plan.Kept.Count;
            json["output_bytes"] = new FileInfo(outputPath).Length;
            json["output"] = outputPath;
            json["output_flac"] = JsonRows(flacFiles, path => path);
            return;
        }

        WriteTextField(text.String_Cut_Mode, plan.Remove ? text.String_Cut_ModeRemove : text.String_Cut_ModeKeep);
        WriteTextField(text.String_Cut_Precision, plan.FrameAccurate ? text.String_Cut_PrecisionFrame : text.String_Cut_PrecisionKeyFrame);
        if (options?.ExcludedPids is { } excluded)
            WriteTextField(text.String_Cut_ExcludedPids, string.Join(' ', excluded.Select(Pid)));
        foreach (var (track, language) in options?.Languages ?? new Dictionary<int, string>())
            WriteTextField(options!.SubtitleTracks.Contains(track) ? text.String_Cut_SubtitleLanguage : text.String_Cut_AudioLanguage,
                $"{(options!.LanguagesByPid ? Pid(track) : Invariant(track))}={language}");
        if (options?.DolbyEPids is { } dolbyE)
            WriteTextField(text.String_Cut_DolbyEPids, string.Join(' ', dolbyE.Select(Pid)));
        foreach (var track in options?.Rebuild?.Tracks ?? [])
        {
            foreach (var output in track.Outputs.Where(output => output.Enabled))
                WriteTextField(text.String_Cut_DolbyEOutput,
                    $"{Pid(track.Pid)}:{Invariant(output.Program)}={AudioOutputSpec.Format(output)}");
            if (track.KeepOriginal)
                WriteTextField(text.String_Cut_DolbyEKeep, Pid(track.Pid));
        }
        foreach (var settings in options?.Rebuild?.Merges ?? [])
        {
            WriteTextField(text.String_Cut_MergeStereo,
                new MergeMapping(settings.Sources.Select(source => (source.Pid, source.Swap)).ToArray()).Text);
            if (options!.MergeVerified is { } verified)
                WriteTextField(text.String_Cut_MergeVerified, YesNo(text, verified));
            foreach (var output in settings.Outputs.Where(output => output.Enabled))
                WriteTextField(text.String_Cut_MergeOutput, AudioOutputSpec.Format(output));
            WriteTextField(text.String_Cut_MergeKeep, YesNo(text, settings.KeepOriginal));
        }
        if (options is { AudioDelayMs: not 0 } delayed)
        {
            WriteTextField(text.String_Merge_AudioDelayLabel, Invariant(delayed.AudioDelayMs));
            if (delayed.AudioDelayProgramId is { } program)
                WriteTextField(text.String_Merge_AudioDelayProgramLabel, Invariant(program));
        }
        foreach (var label in ProcessingLabels(text, processing))
            WriteTextField(text.String_Cut_OutputProcessing, label);
        WriteSpans(text, plan.Requested, plan.Remove ? text.String_Cut_RequestedRemove : text.String_Cut_RequestedKeep);
        if (plan.Remove)
            WriteSpans(text, plan.Removed, text.String_Cut_Removed);
        WriteSpans(text, plan.Kept, text.String_Cut_Kept);
        WriteTextField(text.String_Merge_Segments, Invariant(plan.Kept.Count));
        WriteTextField(text.String_Merge_OutputBytes, Invariant(new FileInfo(outputPath).Length));
        WriteTextField(text.String_Merge_Output, outputPath);
        foreach (var path in flacFiles)
            WriteTextField(text.String_Cut_OutputFlac, path);

        JsonArray LanguageRows(bool subtitles) => JsonRows((options?.Languages ?? new Dictionary<int, string>())
            .Where(entry => options!.SubtitleTracks.Contains(entry.Key) == subtitles), entry => new JsonObject
        {
            ["track"] = entry.Key,
            ["language"] = entry.Value
        });
    }

    private static JsonObject JsonSpan(ClipSpan span) => new()
    {
        ["start"] = JsonSeconds(span.Start),
        ["end"] = span.End is { } end ? JsonSeconds(end) : null,
        ["start_pts"] = span.StartPts,
        ["end_pts"] = span.EndPts
    };

    private static void WriteSpans(CLIText text, IReadOnlyList<ClipSpan> spans, string label)
    {
        WriteTextField(label, Invariant(spans.Count));
        foreach (var span in spans)
            Console.WriteLine(text.String_Cut_SpanLine(ClipTime(text, span.Start), ClipTime(text, span.End)));
    }
}
