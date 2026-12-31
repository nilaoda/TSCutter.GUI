using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.Editing;
using TSCutter.Core.Media;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.FFmpeg.Media;
using TSCutter.FFmpeg.Muxing;
using TSCutter.FFmpeg.Transcoding;
using static TSCutter.FFmpeg.Editing.Export.ClipCutPlanning;

namespace TSCutter.CLI;

/// <summary>transcode 的设置，已通过参数检查；封装格式由输出的扩展名决定，不取 <paramref name="Settings"/> 中的值。</summary>
internal sealed record TranscodeOptions(TranscodeTaskSettings Settings)
{
    /// <summary>只转码这些区间，<see cref="Remove"/> 时为要删除的区间；没有区间也没有剪辑点文件时转码整个文件。</summary>
    public IReadOnlyList<ManualRange> Ranges { get; init; } = [];
    public bool Remove { get; init; }
    public string? PointsPath { get; init; }
    /// <summary>输出的轨道（FFmpeg 流索引）；为 null 时按桌面端的默认值选择。</summary>
    public IReadOnlyList<int>? Tracks { get; init; }
    public IReadOnlyDictionary<int, string> Languages { get; init; } = new Dictionary<int, string>();
    public int AudioDelayMs { get; init; }
}

internal static partial class Commands
{
    /// <summary>
    /// 转码一个文件，或其中的几段（首尾相接为一个文件）。编码、轨道选择与换编码的规则都与桌面端转码台相同，起止精确到画面。
    /// 音轨默认复制，输出格式放不下的转为 AAC；文字字幕按输出格式转换，放不下的轨道不输出，这些都在标准错误中说明。
    /// 结果先写到输出目录中的临时文件，完成后发布为输出；失败或取消时不留下文件。
    /// </summary>
    internal static async Task<int> TranscodeAsync(CLIText text, string inputPath, string outputPath, TranscodeOptions options,
        string? ffmpegRoot, JsonObject? json, CancellationToken token, bool overwrite = false)
    {
        inputPath = Path.GetFullPath(inputPath);
        outputPath = Path.GetFullPath(outputPath);
        var container = ContainerOf(outputPath);
        if (!TranscodeTaskSettings.Containers.Contains(container))
        {
            CLIConsole.Error(text.String_Remux_UnsupportedContainer(Path.GetExtension(outputPath),
                string.Join(", ", TranscodeTaskSettings.Containers)));
            return ExitCodes.InvalidArguments;
        }
        if (container == "ts" && options.Settings.VideoCodec == TranscodeVideoCodec.Av1)
        {
            CLIConsole.Error(text.String_Transcode_Av1InTs);
            return ExitCodes.InvalidArguments;
        }
        var settings = options.Settings with { Container = container };
        if (RejectOutput(text, outputPath, [inputPath], overwrite) is { } rejected)
            return rejected;
        await OpenSource(inputPath).DisposeAsync();
        if (LoadFFmpeg(text, ffmpegRoot) is { } unavailable)
            return unavailable;

        var status = new ProgressLine(text);
        try
        {
            var service = new MediaMuxService(OutputAccess(overwrite));
            var source = await service.ProbeAsync(inputPath, token);
            var (clip, spans, video) = LocateContent(text, source, options, token);
            if (await FindProblemAsync(video.Video!, settings, token) is not TranscodeProblem.None and var problem)
                throw new ClipPlanException(ProblemText(text, problem, settings), ExitCodes.InvalidInput);

            var selected = SelectTracks(text, source, video, options, clip is not null);
            var request = TranscodePlan.CreateRequest(source, selected, settings, outputPath, clip);
            request = request with
            {
                Tracks = request.Tracks.Select(track => track with
                {
                    Language = options.Languages.GetValueOrDefault(track.Stream.Index, track.Language),
                    OffsetMilliseconds = track.Stream.Type == AVMediaType.AVMEDIA_TYPE_AUDIO ? options.AudioDelayMs : 0
                }).ToArray()
            };
            ReportVideoChanges(text, video.Video!, settings);
            ReportTrackChanges(text, source, selected, settings);

            IProgress<MediaMuxProgress>? progress = status.Enabled ? new ImmediateProgress<MediaMuxProgress>(value => status.Report(
                value.IsFirstPass ? "analyze" : "transcode",
                value.IsFirstPass ? text.String_Transcode_FirstPass : text.String_Transcode_Progress, value.Percent)) : null;
            var result = await service.ExportAsync(request, progress, token);
            status.End();
            if (result.HardwareEncoderFailure is { } reason)
                CLIConsole.Warning(text.String_Transcode_SoftwareFallback(reason));
            WriteTranscodeSummary(text, request, settings, result, spans, json);
            return ExitCodes.Success;
        }
        catch (Exception exception) when (DescribeTranscodeFailure(text, exception, inputPath, container) is { } failure)
        {
            status.End();
            CLIConsole.Error(failure.Message);
            return failure.ExitCode;
        }
        catch
        {
            status.End();
            throw;
        }
    }

    /// <summary>
    /// 要转码的视频轨和片段。视频轨依次按剪辑点文件、--track 中的第一条视频、来源的第一条视频确定；时间以它的首个画面为 0。
    /// 转码整个文件时片段为 null。指定的轨道不存在，或其中没有要转码的视频时抛出。
    /// </summary>
    private static (TranscodeClip? Clip, ClipSpan[] Spans, MediaMuxStream Video) LocateContent(CLIText text, MediaMuxSource source,
        TranscodeOptions options, CancellationToken token)
    {
        foreach (var track in options.Tracks ?? [])
            if (source.Streams.All(stream => stream.Index != track))
                throw new ClipPlanException(text.String_Transcode_UnavailableTrack(track), ExitCodes.InvalidArguments);
        var chosen = options.Tracks?.Select(index => source.Streams.FirstOrDefault(stream => stream.Index == index))
            .FirstOrDefault(stream => stream?.Video is not null);
        var video = chosen ?? TranscodePlan.MainVideo(source) ?? throw new ClipExportPlanException(ClipExportPlanError.NoVideo);
        if (options.Tracks is not null && chosen is null)
            throw new ClipPlanException(text.String_Transcode_TracksNeedVideo(video.Index), ExitCodes.InvalidArguments);

        ClipPointFile? points = null;
        if (options.PointsPath is { } path)
        {
            try
            {
                points = CutterProjectFile.LoadClipPoints(Path.GetFullPath(path));
            }
            catch (Exception exception) when (exception is InvalidDataException or JsonException)
            {
                throw new ClipPlanException(text.String_Cut_PointsInvalid, ExitCodes.InvalidInput);
            }
            ClipPointExportPlanner.CheckSource(points, source.Path);
        }
        else if (options.Ranges.Count == 0)
            return (null, [], video);

        using var index = OpenIndex(source.Path, points is not null ? points.PreviewSelection : Selection(source.Path, video), null, null, token);
        List<KeptRange> ranges;
        // 手输区间的终点已换算为第一个不输出的画面；剪辑点文件保留模式的终点画面本身输出。
        var endExclusive = true;
        if (points is not null)
        {
            ClipPointExportPlanner.CheckTimeline(points, index);
            ranges = ClipCutPlanning.PreciseRanges(points, index);
            if (ranges.Count == 0)
                throw new ClipExportPlanException(ClipExportPlanError.NothingLeft);
            endExclusive = points.ClipMode == ClipListMode.Remove;
            video = source.Streams.FirstOrDefault(stream => stream.Video is not null &&
                        (stream.Pid is { } pid ? pid == index.VideoPid : stream.Index == index.VideoIndex))
                    ?? throw new ClipExportPlanException(ClipExportPlanError.NoVideo);
            if (options.Tracks?.Contains(video.Index) == false)
                throw new ClipPlanException(text.String_Transcode_TracksNeedVideo(video.Index), ExitCodes.InvalidArguments);
        }
        else
        {
            CheckRangeStarts(text, options.Ranges, index);
            ranges = PreciseRanges(text, index, options.Ranges, options.Remove);
        }
        var spans = ranges.Select(range =>
        {
            long? last = range.End is not { } end ? null : endExclusive ? index.FrameAtOrBefore(end.Pts - 1)?.Pts ?? end.Pts : end.Pts;
            return new ClipSpan(index.Seconds(range.Start.Pts), last is { } pts ? index.Seconds(pts) : null, range.Start.Pts, last);
        }).ToArray();
        return (new TranscodeClip(Path.GetFileNameWithoutExtension(source.Path), ranges, endExclusive,
            spans.Sum(span => (span.End ?? index.Duration) - span.Start), video.Index, []), spans, video);
    }

    private static PreviewStreamSelection Selection(string path, MediaMuxStream video)
    {
        if (video.Pid is { } pid)
            return new(video.Index, pid, null);
        using var input = MediaInputFile.Open(path, () => false);
        input.LoadStreamInfo();
        return new(video.Index, input.Streams[video.Index].Id, null);
    }

    /// <summary>
    /// 输出的轨道，没有指定时与转码台默认勾选的相同。输出格式放不下的在导出时处理，见 <see cref="ReportTrackChanges"/>。
    /// </summary>
    private static int[] SelectTracks(CLIText text, MediaMuxSource source, MediaMuxStream video, TranscodeOptions options, bool usesRanges)
    {
        var selected = options.Tracks?.ToArray() ?? source.Streams
            .Where(stream => TranscodePlan.IsIncludedByDefault(source, stream, video)).Select(stream => stream.Index).ToArray();
        if (selected.GroupBy(index => index).FirstOrDefault(group => group.Count() > 1) is { } repeated)
            throw new ClipPlanException(text.String_Remux_DuplicateTrack(repeated.Key), ExitCodes.InvalidArguments);
        if (usesRanges && source.Streams.Count(stream => stream.Video is not null && selected.Contains(stream.Index)) > 1)
            throw new ClipPlanException(text.String_Transcode_OneVideoWithRanges, ExitCodes.InvalidArguments);
        foreach (var index in options.Languages.Keys.Where(index => !selected.Contains(index)))
            throw new ClipPlanException(text.String_Transcode_LanguageUnselected(index), ExitCodes.InvalidArguments);
        return selected;
    }

    private static void ReportVideoChanges(CLIText text, MediaMuxVideoFormat video, TranscodeTaskSettings settings)
    {
        if (HardwareEncoderSupport.IsExperimentalEncoder(settings.Encoder, settings.VideoCodec))
            CLIConsole.Warning(text.String_Transcode_Experimental(CLICommands.NameOf(settings.Encoder), CLICommands.NameOf(settings.VideoCodec)));
        var loss = TranscodePlan.FindHdrLoss(video, settings) switch
        {
            TranscodeHdrLoss.DolbyVision => text.String_Transcode_DropsDolbyVision,
            TranscodeHdrLoss.UnsupportedDolbyVision => text.String_Transcode_CannotKeepDolbyVision,
            TranscodeHdrLoss.DynamicMetadata => text.String_Transcode_DropsDynamicHdr,
            _ => null
        };
        if (loss is not null)
            CLIConsole.Warning(loss);
    }

    /// <summary>说明输出格式放不下而换编码或不输出的轨道。</summary>
    private static void ReportTrackChanges(CLIText text, MediaMuxSource source, IReadOnlyCollection<int> selected, TranscodeTaskSettings settings)
    {
        var container = settings.Container.ToUpperInvariant();
        var tracks = source.Streams.Where(stream => selected.Contains(stream.Index))
            .Select(stream => (Label: $"#{stream.Index} {stream.Codec}", Plan: TranscodePlan.Plan(stream, settings))).ToArray();
        // 默认就是复制音轨，因此换编码要说明；指定的编码放不下时同样改为 AAC。
        Report(tracks.Where(track => track.Plan.IsFallback), text.String_Transcode_AudioFallback);
        Report(tracks.Where(track => track.Plan.Action == TranscodeTrackAction.ConvertSubtitle), text.String_Transcode_SubtitlesConverted);
        Report(tracks.Where(track => track.Plan.Action == TranscodeTrackAction.Exclude), text.String_Export_UnsupportedTracks);

        void Report(IEnumerable<(string Label, TranscodeTrackPlan Plan)> changed, Func<string, string, string> message)
        {
            var labels = string.Join(", ", changed.Select(track => track.Label));
            if (labels.Length > 0)
                CLIConsole.Warning(message(container, labels));
        }
    }

    /// <summary>自动选择时由导出依次尝试编码器；明确指定了硬件编码器时只试编这一种，检测全部编码器要好几秒。</summary>
    private static async Task<TranscodeProblem> FindProblemAsync(MediaMuxVideoFormat video, TranscodeTaskSettings settings, CancellationToken token)
    {
        var problem = TranscodePlan.FindProblem(video, settings, supports: null);
        if (problem != TranscodeProblem.None || settings.Encoder is TranscodeVideoEncoder.Automatic or TranscodeVideoEncoder.Software)
            return problem;
        var support = new HardwareEncoderSupport(settings.Encoder, settings.VideoCodec, TranscodePlan.IsTenBit(video, settings));
        try
        {
            return await Task.Run(() => HardwareEncoderProbe.CanEncode(support), token).WaitAsync(HardwareEncoderDetector.DefaultTimeout, token)
                ? TranscodeProblem.None : TranscodeProblem.EncoderUnavailable;
        }
        catch (TimeoutException)
        {
            // 显卡驱动一直不返回，这种编码不能用。
            return TranscodeProblem.EncoderUnavailable;
        }
    }

    private static string ProblemText(CLIText text, TranscodeProblem problem, TranscodeTaskSettings settings) => problem switch
    {
        TranscodeProblem.HdrWithH264 => text.String_Transcode_HdrWithH264,
        TranscodeProblem.DolbyVisionNeedsHevc => text.String_Transcode_DolbyVisionNeedsHevc,
        TranscodeProblem.EncoderUnavailable => text.String_Transcode_EncoderUnavailable(CLICommands.NameOf(settings.Encoder),
            CLICommands.NameOf(settings.VideoCodec)),
        _ => text.String_Transcode_InterlacedNeedsSoftware
    };

    private static (string Message, int ExitCode)? DescribeTranscodeFailure(CLIText text, Exception exception, string inputPath,
        string container) => exception switch
    {
        TranscodeException transcode => (WithDetail(transcode.Code switch
        {
            TranscodeError.DecoderUnavailable => text.String_Transcode_DecoderUnavailable,
            TranscodeError.EncoderUnavailable => text.String_Transcode_EncoderRejected,
            TranscodeError.NoPicture => text.String_Transcode_NoPicture,
            TranscodeError.RangeNotFound => text.String_Transcode_RangeNotFound,
            TranscodeError.HdrRequiresTenBit => text.String_Transcode_HdrWithH264,
            TranscodeError.DolbyVisionBaseLayerIncompatible => text.String_Transcode_DolbyVisionNeedsHevc,
            TranscodeError.HardwareEncoderFailed => text.String_Transcode_HardwareEncoderFailed,
            _ => text.String_Transcode_EncodeFailed
        }, transcode.Message), ExitCodes.InvalidInput),
        MediaReadTimeoutException => (text.String_Transcode_InvalidMedia(inputPath, text.String_Remux_ProbeTimeout), ExitCodes.InvalidInput),
        FFmpegException ffmpeg => (text.String_Transcode_InvalidMedia(inputPath, ffmpeg.Message), ExitCodes.InvalidInput),
        _ => DescribeClipFailure(text, exception, container)
    };

    private static string WithDetail(string message, string detail) =>
        detail.Length == 0 ? message : $"{message} ({detail.ReplaceLineEndings(" ").Trim()})";

    private static void WriteTranscodeSummary(CLIText text, MediaMuxRequest request, TranscodeTaskSettings settings, MediaMuxResult result,
        ClipSpan[] spans, JsonObject? json)
    {
        var encoder = result.VideoEncoder ?? settings.Encoder;
        var size = new FileInfo(request.OutputPath).Length;
        if (json is not null)
        {
            json["container"] = request.Container;
            json["video_codec"] = CLICommands.NameOf(settings.VideoCodec);
            json["encoder"] = CLICommands.NameOf(encoder);
            json["gpu_failure"] = result.HardwareEncoderFailure;
            json["kept"] = JsonRows(spans, JsonSpan);
            json["tracks"] = JsonRows(request.Tracks, track =>
            {
                var audio = track.Transcode as AudioTranscodeSettings;
                return new JsonObject
                {
                    ["track"] = track.Stream.Index,
                    ["type"] = StreamType(text, track.Stream.Type).Key,
                    ["source_codec"] = track.Stream.Codec,
                    ["codec"] = track.Transcode is VideoTranscodeSettings ? CLICommands.NameOf(settings.VideoCodec).ToUpperInvariant()
                        : audio is not null ? audio.Codec.ToString().ToUpperInvariant()
                        : track.Stream.SubtitleConversions.TryGetValue(request.Container, out var subtitle) ? CodecNames.Get(subtitle)
                        : track.Stream.Codec,
                    ["reencoded"] = track.Transcode is not null,
                    ["bitrate_kbps"] = audio?.BitrateKbps,
                    ["language"] = JsonString(track.Language)
                };
            });
            json["encoded_seconds"] = JsonSeconds(result.EncodedSeconds);
            json["output_bytes"] = size;
            json["output"] = request.OutputPath;
            return;
        }

        WriteTextField(text.String_Remux_Container, request.Container);
        WriteTextField(text.String_Transcode_VideoCodec, CLICommands.NameOf(settings.VideoCodec));
        WriteTextField(text.String_Transcode_Encoder, CLICommands.NameOf(encoder));
        if (spans.Length > 0)
            WriteSpans(text, spans, text.String_Cut_Kept);
        WriteTextField(text.String_Remux_Tracks, Invariant(request.Tracks.Count));
        WriteTextField(text.String_Merge_OutputBytes, Invariant(size));
        WriteTextField(text.String_Merge_Output, request.OutputPath);
    }
}
