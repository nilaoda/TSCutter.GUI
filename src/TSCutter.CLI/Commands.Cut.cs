using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Editing;
using TSCutter.Core.Media;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.FFmpeg.Editing.AudioRebuild;
using TSCutter.FFmpeg.Media;
using TSCutter.FFmpeg.Media.DolbyE;
using TSCutter.FFmpeg.Muxing;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TSCutter.CLI;

/// <summary>手输的一个区间 [Start, End)，单位为相对所选视频播放起点的秒数；End 为 null 表示到素材结尾。</summary>
internal readonly record struct ManualRange(double Start, double? End);

/// <summary>剪辑计划：执行的任务、请求的区间与实际采用的保留段。</summary>
internal sealed record CutPlan(ClipTask Task, bool Remove, bool FrameAccurate, IReadOnlyList<ClipSpan> Requested,
    IReadOnlyList<ClipSpan> Kept, IReadOnlyList<ClipSpan> Removed);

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

    /// <summary>合并为 5.1 的三条立体声音轨；不合并时为 null。</summary>
    public MergeMapping? Merge { get; init; }

    /// <summary>合并的映射与分析推出的映射一致；为假表示按 --merge-unverified 合并。</summary>
    public bool MergeVerified { get; init; }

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
    /// 检查规则与桌面端的输出设置相同。<paramref name="processing"/> 是写出 TS 或 M2TS 时的附加处理，与桌面端设置中的同名选项相同。
    /// </summary>
    internal static async Task<int> CutAsync(CLIText text, string inputPath, string outputPath, IReadOnlyList<ManualRange> ranges,
        bool remove, string? pointsPath, bool frameAccurate, int? programId, int? videoPid, IReadOnlyList<int> excludedPids,
        int audioDelayMs, DolbyERequest dolbyE, MergeRequest? merge, TsOutputProcessing processing, string? ffmpegRoot,
        JsonObject? json, CancellationToken token, bool overwrite = false,
        MissingTablesMode missingTables = MissingTablesMode.Keep)
    {
        var rebuildRequested = dolbyE.TranscodedPids.Count > 0 || merge is not null;
        inputPath = Path.GetFullPath(inputPath);
        outputPath = Path.GetFullPath(outputPath);
        if (RejectOutput(text, outputPath, [inputPath], overwrite) is { } rejected)
            return rejected;
        await OpenSource(inputPath).DisposeAsync();

        var container = ContainerOf(outputPath);
        if (container is not ("ts" or "m2ts" or "mkv" or "mp4"))
        {
            CLIConsole.Error(text.String_Cut_UnsupportedContainer(Path.GetExtension(outputPath)));
            return ExitCodes.InvalidArguments;
        }
        if (OutputProcessingError(text, processing, container) is { } processingError)
        {
            CLIConsole.Error(processingError);
            return ExitCodes.InvalidArguments;
        }
        if (missingTables != MissingTablesMode.Keep && container is not ("ts" or "m2ts"))
        {
            CLIConsole.Error(text.String_Cut_MissingTablesNeedsTs);
            return ExitCodes.InvalidArguments;
        }
        var layout = TsPacketLayout.Detect(inputPath, token);
        var sourceTs = layout.GetSupport() == TsPacketLayoutSupport.Supported ? layout.Extension : null;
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

                var snapshot = CutterProjectFile.Snapshot(inputPath, points.Source.AnchorOffsets);
                if (snapshot.Length != points.Source.Length || !string.Equals(snapshot.PrefixFingerprint,
                        points.Source.PrefixFingerprint, StringComparison.OrdinalIgnoreCase))
                    throw new ClipPlanException(text.String_Merge_PointsOtherSource, ExitCodes.InvalidInput);
                remove = points.ClipMode == ClipListMode.Remove;
                frameAccurate = points.CutMode == ClipCutMode.FrameAccurate;
            }

            // TS 输出须与 TS 来源的包长一致。
            if (container is "ts" or "m2ts" && container != sourceTs)
                throw new ClipPlanException(sourceTs is null ? text.String_Cut_KeyFrameRemuxContainer
                    : text.String_Cut_FrameAccurateTsContainer, ExitCodes.InvalidArguments);
            var remuxAfter = sourceTs is not null && container is "mkv" or "mp4";
            var cutOutput = remuxAfter ? TemporaryCutPath(outputPath, sourceTs!) : outputPath;
            var cutContainer = remuxAfter ? sourceTs! : container;

            // TS 来源选择轨道或改写音频时先读取节目清单，要排除的 PID 在读取帧索引之前检查。
            Core.TransportStream.Analysis.TsCheckResult? catalog = null;
            if (sourceTs is not null && (excludedPids.Count > 0 || audioDelayMs != 0 || rebuildRequested))
            {
                catalog = await ReadTsCatalogAsync(inputPath, token);
                CheckExcludedPids(text, catalog, excludedPids, programId);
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
                    index = OpenIndex(text, inputPath, points?.PreviewSelection, videoPid, programId, token);
                // 来源的大小与内容已在上面核对；这里不一致说明同一文件的时间轴起点或时间基与保存时不同。
                if (index is not null && points is not null && (index.OriginPts != points.FirstFramePts ||
                                           index.TimeBase.num != points.TimeBaseNumerator ||
                                           index.TimeBase.den != points.TimeBaseDenominator))
                    throw new ClipPlanException(text.String_Cut_PointsOtherTimeline, ExitCodes.InvalidInput);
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
                CheckPcmContainer(text, rebuild, container, cutContainer);
            if (processing != TsOutputProcessing.None)
                options = options with { Processing = processing };

            var label = Path.GetFileName(outputPath);
            CutPlan plan;
            if (points is not null)
                plan = await PlanPointsAsync(text, label, inputPath, cutOutput, cutContainer, sourceTs, points, index, programId,
                    videoPid, options, catalog, token);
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
                plan = plan with { Task = RemuxedTask(text, plan.Task, outputPath, container) };
            index?.Dispose();
            index = null;

            var modifiers = ExportModifiers.None;
            IReadOnlyList<string> flacFiles = [];
            await RunClipTasksAsync(text, [plan.Task], [], ffmpegRoot, ffmpegLoaded, json, token, (done, published) =>
            {
                modifiers = done;
                flacFiles = published;
            }, overwrite);
            // 导出范围内没有承载这些音轨的节目表时，重建不会生效：输出照常完成，在标准错误中说明。
            if (options.DolbyEPids is not null && !modifiers.HasFlag(ExportModifiers.DolbyETranscoded))
                CLIConsole.Warning(text.String_Cut_DolbyENotApplied);
            if (options.Merge is not null && !modifiers.HasFlag(ExportModifiers.ChannelsMerged))
                CLIConsole.Warning(text.String_Cut_MergeNotApplied);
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

    /// <summary>
    /// 打开所选视频流以按时间定位剪辑点。与桌面端相同，不读取整个文件：只读开头的关键包确定时间轴原点，
    /// 之后每个剪辑点只读取其附近的包。
    /// </summary>
    private static MediaClipIndex OpenIndex(CLIText text, string inputPath, PreviewStreamSelection? selection, int? videoPid,
        int? programId, CancellationToken token)
    {
        try
        {
            return MediaClipIndex.Open(inputPath, selection, videoPid, programId, token);
        }
        catch (InvalidDataException exception) when (!token.IsCancellationRequested)
        {
            throw new ClipPlanException(text.String_Cut_VideoUnavailable(exception.Message), ExitCodes.InvalidInput);
        }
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
            Merge = mapping,
            MergeVerified = verified
        };
    }

    /// <summary>重建的 PCM 在中间 TS 中为 S302M，转封装时必须能原样复制该编码。</summary>
    private static void CheckPcmContainer(CLIText text, AudioRebuildPlan rebuild, string container, string sourceTs)
    {
        var mergePcm = rebuild.Merges.Any(merge => merge.Outputs.Any(output => output.Enabled && output.Codec == AudioOutputCodec.Pcm));
        var dolbyPcm = rebuild.Tracks.Any(track => track.Outputs.Any(output => output.Enabled && output.Codec == AudioOutputCodec.Pcm));
        if ((!mergePcm && !dolbyPcm) || MediaMuxService.SupportsCodec(container, AudioOutputChain.PcmCarrier))
            return;
        var options = mergePcm && dolbyPcm ? "--merge-output, --dolby-e-output" :
            mergePcm ? "--merge-output" : "--dolby-e-output";
        throw new ClipPlanException(text.String_Cut_PcmContainer(options, container, sourceTs), ExitCodes.InvalidArguments);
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

    /// <summary>要转码或合并的音轨不能同时被 --exclude-pid 排除；指定 --program 时须属于该节目。</summary>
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

    private static async Task<CutPlan> PlanRangesAsync(CLIText text, string label, string inputPath, string outputPath,
        string container, string? sourceTs, IReadOnlyList<ManualRange> ranges, bool remove, bool frameAccurate,
        MediaClipIndex index, int? programId, CutOutputOptions options, Core.TransportStream.Analysis.TsCheckResult? catalog,
        CancellationToken token)
    {
        foreach (var range in ranges)
            if (range.Start >= index.Duration + ClipRangePlanner.BoundaryTolerance)
                throw new ClipPlanException(text.String_Cut_RangeBeyondEnd(TsTime(range.Start), TsTime(index.Duration)),
                    ExitCodes.InvalidInput);
        var requested = ranges.Select(range => new ClipSpan(range.Start, range.End)).ToArray();
        var removedUnion = remove ? MergeRemoved(ranges) : [];
        var kept = new List<ClipSpan>();
        var removedApplied = new List<ClipSpan>();

        if (frameAccurate)
        {
            var settings = FrameAccurateSettings(inputPath, index, container, sourceTs, programId, options);
            var segments = new List<FrameAccurateExportSegment>();
            var intervals = remove ? KeptIntervals(removedUnion) : ranges;
            foreach (var interval in intervals)
            {
                var start = interval.Start <= 0 ? index.FrameAtOrAfter(index.OriginPts)
                    : index.FrameAtOrAfter(index.ToPts(interval.Start));
                // 片段终点是第一个不输出的画面。保留模式与桌面端的出点相同，终点时刻显示的画面保留，片段止于其后一帧；
                // 删除模式取反得到的保留段止于删除起点，该画面属于删除范围。
                ClipFrame? end = null;
                var empty = false;
                if (interval.End is { } endTime)
                {
                    if (remove)
                        end = index.FrameAtOrAfter(index.ToPts(endTime));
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
                segments.Add(new FrameAccurateExportSegment(inputPath, first.Pts, end?.Pts, settings.Snapshot(),
                    EndExclusive: end is not null));
            }
            segments = ClipSegmentMerger.Merge(segments);
            kept.AddRange(FrameAccurateSpans(index, segments));
            if (remove)
                removedApplied.AddRange(removedUnion.Select(range => new ClipSpan(range.Start, range.End)));
            if (segments.Count == 0)
                throw new ClipPlanException(text.String_Cut_NothingLeft, ExitCodes.InvalidInput);
            var request = await PrepareFrameAccurateAsync(text, new FrameAccurateExportRequest(outputPath, segments), token);
            return new CutPlan(FrameAccurateTask(label, request, options.Rebuild, options.ExcludedPids, options.Processing), remove, true, requested, kept,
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
            var remuxSettings = sourceTs is null ? RemuxSettings(inputPath, index, container, programId, options) : null;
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
                return new CutPlan(RemuxTask(label, new RemuxExportRequest(outputPath, segments)), false, false, requested,
                    RemuxSpans(segments), removedApplied);
            }
            var finalRanges = FinalTsRanges(inputPath, mergeRanges);
            var task = await TsKeyFrameTaskAsync(text, label, inputPath, outputPath, index.VideoPid, programId, finalRanges,
                options, token, catalog);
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
            var settings = RemuxSettings(inputPath, index, container, programId, options);
            return new CutPlan(RemuxTask(label, new RemuxExportRequest(outputPath, keptRanges.Select(range =>
                    ClipExportSegments.Remux(inputPath, range, settings, endExclusive: true)).ToArray())),
                true, false, requested, kept, MergeSpans(removedApplied));
        }
        var keptTs = FinalTsRanges(inputPath, keptRanges.Select(range => ClipExportSegments.Transport(range, index.Duration)).ToArray());
        var tsTask = await TsKeyFrameTaskAsync(text, label, inputPath, outputPath, index.VideoPid, programId, keptTs, options,
            token, catalog, forceMerge: true);
        return new CutPlan(tsTask, true, false, requested, TsSpans(keptTs), MergeSpans(removedApplied));
    }

    /// <summary>
    /// 按剪辑点文件导出：保留模式按起点的字节位置（时间来源按时间）排序，重叠的片段合并；删除模式把范围取反为保留段。
    /// 端点语义沿用桌面端：保留片段的终点画面保留，删除范围的终点画面是恢复播放的画面。
    /// </summary>
    private static async Task<CutPlan> PlanPointsAsync(CLIText text, string label, string inputPath, string outputPath,
        string container, string? sourceTs, ClipPointFile points, MediaClipIndex? index, int? programId, int? videoPid,
        CutOutputOptions options, Core.TransportStream.Analysis.TsCheckResult? catalog, CancellationToken token)
    {
        var remove = points.ClipMode == ClipListMode.Remove;
        var frameAccurate = points.CutMode == ClipCutMode.FrameAccurate;
        var clips = points.Clips;
        var requested = clips.Select(clip => new ClipSpan(clip.StartTime, clip.EndPosition < 0 ? null : clip.EndTime)).ToArray();
        var origin = index?.OriginPts ?? points.FirstFramePts;
        var duration = index?.Duration ?? points.Duration;
        var removedApplied = remove ? MergeSpans(requested) : [];
        var keptRanges = remove
            ? ClipRangePlanner.Complement(clips.Select(RemovedRange.FromClip), new KeptBoundary(0, origin, 0), duration)
            : null;
        if (keptRanges is { Count: 0 })
            throw new ClipPlanException(text.String_Cut_NothingLeft, ExitCodes.InvalidInput);

        if (frameAccurate)
        {
            var settings = FrameAccurateSettings(inputPath, index!, container, sourceTs, programId, options);
            var segments = keptRanges is not null
                ? keptRanges.Select(range => ClipExportSegments.FrameAccurate(inputPath, AlignFieldBoundaries(range, index!),
                    settings, endExclusive: true)).ToList()
                : FrameAccurateClipSegments(inputPath, clips, origin, settings, index);
            var kept = FrameAccurateSpans(index!, segments);
            var request = await PrepareFrameAccurateAsync(text, new FrameAccurateExportRequest(outputPath, segments), token);
            return new CutPlan(FrameAccurateTask(label, request, options.Rebuild, options.ExcludedPids, options.Processing), remove, true, requested, kept,
                removedApplied);
        }

        if (sourceTs is null || points.TimeBasedSource)
        {
            if (sourceTs is not null)
                throw new ClipPlanException(text.String_Merge_PointsTimeBased, ExitCodes.InvalidInput);
            var settings = RemuxSettings(inputPath, index!, container, programId, options);
            IReadOnlyList<RemuxExportSegment> segments = keptRanges is not null
                ? keptRanges.Select(range => ClipExportSegments.Remux(inputPath, range, settings, endExclusive: true)).ToArray()
                : MergedRemuxSegments(inputPath, clips, settings);
            return new CutPlan(RemuxTask(label, new RemuxExportRequest(outputPath, segments)), remove, false, requested,
                RemuxSpans(segments), removedApplied);
        }

        // TS 关键帧剪辑：直接使用保存的字节位置。删除范围须记录终点画面所在包的位置（旧版本保存的文件没有）。
        if (keptRanges is not null && keptRanges.Any(range => range.Start.Position < 0))
            throw new ClipPlanException(text.String_Cut_PointsRemarkEnd, ExitCodes.InvalidInput);
        catalog ??= await ReadTsCatalogAsync(inputPath, token);
        var pid = videoPid ?? points.PreviewSelection?.StreamId ?? -1;
        if (!catalog.Programs.Values.Any(program => program.GetVideoPids().Contains(pid) &&
                                                    (programId is null || program.ProgramNumber == programId)))
            throw new ClipPlanException(text.String_Cut_PointsTrackMissing($"0x{pid:X4}"), ExitCodes.InvalidInput);
        var ranges = FinalTsRanges(inputPath, keptRanges is not null
            ? keptRanges.Select(range => ClipExportSegments.Transport(range, duration)).ToArray()
            : clips.Select(clip => ClipExportSegments.Transport(ClipExportSegments.FromClip(clip), duration)).ToArray());
        var task = await TsKeyFrameTaskAsync(text, label, inputPath, outputPath, pid, programId, ranges, options, token, catalog,
            forceMerge: keptRanges is not null);
        return new CutPlan(task, remove, false, requested, TsSpans(ranges), removedApplied);
    }

    /// <summary>
    /// TS 关键帧剪辑任务：单个保留片段与桌面端逐项导出相同（原样复制或按节目筛选），多个片段或删除后剩余的片段合并为一个连续输出。
    /// 选择轨道和音频延迟在写出时应用，与桌面端导出相同。
    /// </summary>
    private static async Task<ClipTask> TsKeyFrameTaskAsync(CLIText text, string label, string inputPath, string outputPath,
        int videoPid, int? programId, IReadOnlyList<TsClipMergeRange> ranges, CutOutputOptions options, CancellationToken token,
        Core.TransportStream.Analysis.TsCheckResult? catalog = null, bool forceMerge = false)
    {
        if (ranges.Count == 1 && !forceMerge)
            return TsSingleTask(label, inputPath, outputPath, ranges[0].StartPosition, ranges[0].EndPosition, programId,
                options.AudioDelayMs, options.AudioDelayProgramId, options.Rebuild, options.ExcludedPids, options.Processing);
        catalog ??= await ReadTsCatalogAsync(inputPath, token);
        if (programId is { } program && !catalog.Programs.ContainsKey(program))
            throw new ClipPlanException(text.String_Merge_ProgramNotFound(program), ExitCodes.InvalidInput);
        var request = new TsClipMergeRequest
        {
            SourcePath = inputPath, OutputPath = outputPath, ProgramId = programId, VideoPid = videoPid,
            AudioPids = AudioPids(catalog, programId), Ranges = ranges,
            AudioOffset90k = AudioDelay.To90k(options.AudioDelayMs), AudioDelayProgramId = options.AudioDelayProgramId
        };
        return TsMergeTask(label, request, options.Rebuild, options.ExcludedPids, options.Processing);
    }

    private static RemuxExportSettings RemuxSettings(string inputPath, MediaClipIndex index, string container, int? programId,
        CutOutputOptions options)
    {
        using var input = TSCutter.FFmpeg.Media.MediaInputFile.Open(inputPath, () => false);
        input.LoadStreamInfo();
        var settings = ClipExportSettings.CreateRemux(input, index.VideoIndex, index.OriginPts, index.TimeBase, container);
        if (programId is { } id && input.Programs.FirstOrDefault(program => program.Id == id) is { } selected)
            settings.StreamIndices = settings.StreamIndices.Where(selected.ContainsStream).ToList();
        settings.AudioDelayMs = options.AudioDelayMs;
        return settings;
    }

    private static FrameAccurateExportSettings FrameAccurateSettings(string inputPath, MediaClipIndex index, string container,
        string? sourceTs, int? programId, CutOutputOptions options) =>
        FrameAccurateSettings(inputPath, index, container, sourceTs, programId, options.ExcludedPids, options.AudioDelayMs);

    private static FrameAccurateExportSettings FrameAccurateSettings(string inputPath, MediaClipIndex index, string container,
        string? sourceTs, int? programId, IReadOnlyCollection<int>? excludedPids = null, int audioDelayMs = 0)
    {
        using var input = TSCutter.FFmpeg.Media.MediaInputFile.Open(inputPath, () => false);
        input.LoadStreamInfo();
        // MP4/MKV 来源沿用封装导出的轨道；TS 来源取视频所属节目的轨道，输出容器由目标扩展名决定。
        var remux = sourceTs is null ? RemuxSettings(inputPath, index, container, programId, CutOutputOptions.None) : null;
        var settings = ClipExportSettings.CreateFrameAccurate(input, index.VideoIndex, remux, container, null, excludedPids);
        settings.Container = container;
        settings.AudioDelayMs = audioDelayMs;
        return settings;
    }

    /// <summary>保存的片段（保留模式）按桌面端合并导出的规则整理为重封装片段：端点画面保留，排序后合并重叠或相接的片段。</summary>
    private static IReadOnlyList<RemuxExportSegment> MergedRemuxSegments(string inputPath, IEnumerable<ProjectClip> clips,
        RemuxExportSettings settings) =>
        ClipSegmentMerger.Merge(clips.Select(clip =>
            ClipExportSegments.Remux(inputPath, ClipExportSegments.FromClip(clip), settings, endExclusive: false)));

    /// <summary>
    /// 保存的片段（保留模式）按桌面端帧精确合并导出的规则整理：起点早于时间轴原点时按原点处理（此时不再按起点签名定位），
    /// 端点画面保留，排序后合并重叠或相接的片段。
    /// </summary>
    private static List<FrameAccurateExportSegment> FrameAccurateClipSegments(string inputPath, IEnumerable<ProjectClip> clips,
        long origin, FrameAccurateExportSettings settings, MediaClipIndex? index = null) =>
        ClipSegmentMerger.Merge(clips.Select(clip =>
            ClipExportSegments.FrameAccurate(inputPath, AlignFieldBoundaries(ClipExportSegments.FromClip(clip), index),
                settings, endExclusive: false, origin)));

    private static KeptRange AlignFieldBoundaries(KeptRange range, MediaClipIndex? index)
    {
        if (index is null)
            return range;

        KeptBoundary Align(KeptBoundary boundary)
        {
            var pts = index.ResolveFramePts(boundary.Pts);
            return pts == boundary.Pts ? boundary : boundary with { Pts = pts, Signature = null };
        }

        return new KeptRange(Align(range.Start), range.End is { } end ? Align(end) : null);
    }

    /// <summary>
    /// TS 关键帧片段的最终计划：与写出时相同，按 TS 包对齐、按起点字节位置排序并合并重叠或相接的区间
    /// （<see cref="TsClipMerger.NormalizeRanges"/>）。包含开放到结尾片段的段仍记为到结尾。
    /// </summary>
    private static IReadOnlyList<TsClipMergeRange> FinalTsRanges(string inputPath, IReadOnlyList<TsClipMergeRange> ranges)
    {
        var layout = TsPacketLayout.Detect(inputPath);
        var length = new FileInfo(inputPath).Length;
        var openStarts = ranges.Where(range => range.EndPosition <= 0)
            .Select(range => range.StartPosition == 0 ? layout.PacketOffset : range.StartPosition).ToArray();
        return TsClipMerger.NormalizeRanges(ranges, length, layout).Select(segment => new TsClipMergeRange(
            segment.StartPosition,
            openStarts.Any(start => start >= segment.StartPosition && start <= segment.EndPosition) ? -1 : segment.EndPosition,
            segment.StartTimeSeconds, segment.EndTimeSeconds)).ToArray();
    }

    private static ClipSpan[] TsSpans(IEnumerable<TsClipMergeRange> ranges) =>
        ranges.Select(range => new ClipSpan(range.StartTimeSeconds, range.EndPosition < 0 ? null : range.EndTimeSeconds)).ToArray();

    private static ClipSpan[] RemuxSpans(IEnumerable<RemuxExportSegment> segments) =>
        segments.Select(segment => new ClipSpan(segment.StartSeconds, segment.EndSeconds)).ToArray();

    /// <summary>成品中的保留段：终点是保留的最后一帧，与关键帧剪辑和桌面端的出点相同；片段终点排除时取它的前一帧。</summary>
    private static ClipSpan[] FrameAccurateSpans(MediaClipIndex index, IEnumerable<FrameAccurateExportSegment> segments) =>
        segments.Select(segment =>
        {
            long? last = segment.EndPts is not { } end ? null
                : segment.EndExclusive ? index.FrameAtOrBefore(end - 1)?.Pts ?? end : end;
            return new ClipSpan(index.Seconds(segment.StartPts), last is { } pts ? index.Seconds(pts) : null, segment.StartPts, last);
        }).ToArray();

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

    private static List<ClipSpan> MergeSpans(IEnumerable<ClipSpan> spans) =>
        MergeRemoved(spans.Select(span => new ManualRange(span.Start, span.End)))
            .Select(range => new ClipSpan(range.Start, range.End)).ToList();

    private static string TsTime(double seconds) => Core.TransportStream.Analysis.TsCheckEvent.FormatTime(seconds);

    /// <summary>
    /// 显示时间截断到毫秒后不晚于 <paramref name="seconds"/> 的最后一个 PTS，用于“不晚于该时刻”的取帧。桌面端和网格图把时间
    /// 截断到毫秒显示，帧的实际时间常比显示的稍晚；照显示的时间给出终点或关键帧时，选中的就是显示该时间的那一帧。
    /// </summary>
    internal static long ShownByPts(MediaClipIndex index, double seconds) => index.ToPts(seconds + 0.001) - 1;

    /// <summary>
    /// 剪辑摘要：模式、精度、请求的区间、实际删除的区间与输出中的保留段（时间轴秒数）；
    /// 指定了轨道选择或音频延迟时另列不输出的 PID、延迟与改写音频的节目，并列出写出时采用的 TS 输出处理。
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
            json["merge_stereo"] = options?.Merge is { } mapping ? JsonMergeMapping(mapping) : null;
            json["merge_verified"] = options?.Merge is null ? (bool?)null : options.MergeVerified;
            var mergeSettings = options?.Rebuild?.Merges ?? [];
            json["merge_output"] = JsonRows(mergeSettings.SelectMany(settings => settings.Outputs.Where(output => output.Enabled)),
                JsonAudioOutput);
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
        if (options?.Merge is { } merged)
        {
            WriteTextField(text.String_Cut_MergeStereo, merged.Text);
            WriteTextField(text.String_Cut_MergeVerified, YesNo(text, options.MergeVerified));
            foreach (var settings in options.Rebuild?.Merges ?? [])
            {
                foreach (var output in settings.Outputs.Where(output => output.Enabled))
                    WriteTextField(text.String_Cut_MergeOutput, AudioOutputSpec.Format(output));
                WriteTextField(text.String_Cut_MergeKeep, YesNo(text, settings.KeepOriginal));
            }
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
