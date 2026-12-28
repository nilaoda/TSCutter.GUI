using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using ModelContextProtocol.Protocol;
using TSCutter.Core.IO;
using TSCutter.Core.Media;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Processing;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Media;

namespace TSCutter.Mcp;

/// <summary>media_info：剪辑一个录像的第一步，说明时长、画面格式、能否逐帧剪辑、音轨，以及 TS 录像的频道与节目单。</summary>
internal static partial class McpTools
{
    /// <summary>估算平均关键帧间隔时最多查看的关键帧数与时长（秒）。</summary>
    private const int KeyFrameSampleCount = 30;
    private const double KeyFrameSampleSeconds = 120;

    /// <summary>media_info：时长、画面格式、剪辑精度与音轨。</summary>
    private static McpToolDefinition MediaInfoTool => McpTool("media_info", "TSCutter media information",
        "TSCutter: first step of cutting a recording. Duration, video format, cut precision (frame or keyframe, with the reason), the average keyframe interval and the audio tracks of a video file, and whether TSCutter can decode the video and each audio track; for TS recordings also the channel name and the EPG programmes found in the file.",
        [SourcePath],
        readOnly: true, McpMediaInfo);

    private static CallToolResult McpMediaInfo(McpArguments args, CancellationToken token)
    {
        var path = args.ExistingFile(SourcePath);
        using var index = OpenMcpIndex(path, token);
        var source = ClipSourceOf(path, index, token);
        var support = FrameAccurateSupportOf(path, index, source, token);
        using var input = MediaInputFile.Open(path, () => token.IsCancellationRequested);
        input.LoadStreamInfo();
        var stream = input.Streams[index.VideoIndex];
        var parameters = stream.Codecpar;
        var rate = stream.AvgFrameRate;
        var videoDecodable = parameters is not null && Codec.HasSoftwareDecoder(parameters.CodecId);

        var keyFrames = new List<long>();
        var key = index.KeyFrameAtOrBefore(index.OriginPts);
        keyFrames.Add(key.Pts);
        while (keyFrames.Count < KeyFrameSampleCount && index.Seconds(key.Pts) < KeyFrameSampleSeconds &&
               index.KeyFrameAfter(key.Pts) is { } next)
        {
            token.ThrowIfCancellationRequested();
            keyFrames.Add(next.Pts);
            key = next;
        }

        var result = new JsonObject
        {
            ["path"] = path,
            ["duration_seconds"] = Math.Round(index.Duration, 3),
            ["duration"] = McpClock(index.Duration),
            ["container"] = source.Container ?? index.FormatName,
            ["video"] = new JsonObject
            {
                ["codec"] = parameters?.CodecName,
                ["width"] = parameters?.Width,
                ["height"] = parameters?.Height,
                ["frame_rate"] = rate.num > 0 && rate.den > 0 ? Math.Round(rate.num / (double)rate.den, 3) : null,
                ["pid"] = index.IsTransportStream ? index.VideoPid : null,
                ["program"] = index.ProgramId,
                ["decodable"] = videoDecodable
            },
            ["pts_time_base"] = string.Create(CultureInfo.InvariantCulture, $"{index.TimeBase.num}/{index.TimeBase.den}"),
            ["first_frame_pts"] = index.OriginPts,
            ["cut_precision"] = support == FrameAccurateSupport.Supported ? "frame" : "keyframe",
            ["average_keyframe_interval_seconds"] = keyFrames.Count > 1
                ? Math.Round((index.Seconds(keyFrames[^1]) - index.Seconds(keyFrames[0])) / (keyFrames.Count - 1), 3)
                : null
        };
        var audio = McpAudioTracks(input, index);
        if (audio.Count > 0)
            result["audio"] = new JsonArray(audio.Select((track, i) => (JsonNode)new JsonObject
            {
                ["track"] = i + 1,
                ["pid"] = index.IsTransportStream ? track.Id : null,
                ["codec"] = track.Codec,
                ["channels"] = track.Channels > 0 ? track.Channels : null,
                ["language"] = track.Language,
                ["decodable"] = track.Decodable
            }).ToArray());
        if (!videoDecodable)
            result["video_note"] = "TSCutter has no decoder for this video, so contact_sheet, frames_around, black_frames and " +
                                   "the clip writers cannot be used on this file, as the TSCutter desktop app cannot open it.";
        if (source.TsExtension is not null)
            AddMcpBroadcastInfo(result, path, index, token);
        if (source.Container is null)
            result["cut_precision_note"] = "This file cannot be cut by TSCutter (only TS, M2TS, MP4, MOV, M4V, MKV, WebM, AVI and FLV are supported, " +
                                           "and some old AVI and FLV codecs cannot be written to any output format).";
        else if (FlvTimestampUtil.FindRestart(path, token.ThrowIfCancellationRequested) is { } restart)
            result["cut_precision_note"] = $"The timestamps in this FLV start over after {restart:F3} s (usually a live stream that reconnected), " +
                                           "so times are unreliable and every export will fail. Repair its timestamps first.";
        else if (support != FrameAccurateSupport.Supported)
            result["cut_precision_note"] =
                $"Only keyframe cuts are possible ({SupportText(support)}). " +
                "Every boundary will be at a keyframe; do not try to locate exact frames.";
        // 路径中的中文等字符原样写出，大模型照抄回传时不必还原转义。
        return McpText(result.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }));
    }

    /// <summary>
    /// TS 录像的频道名（SDT）与 EPG 节目单，帮助大模型认出节目本身的画面、给片段命名。只读文件开头的节目表，
    /// EPG 按 <see cref="TsEpgReader"/> 的方式探测，不扫描整个文件；读不到时不列出。EPG 由电视台按排期发送，可能与实际播出相差数分钟乃至几十分钟。
    /// </summary>
    private static void AddMcpBroadcastInfo(JsonObject result, string path, MediaClipIndex index, CancellationToken token)
    {
        try
        {
            using var stream = MediaFileUtil.OpenRead(path, 1, FileOptions.SequentialScan);
            var catalog = TsProgramFilterWriter.ReadCatalogAsync(stream, Path.GetFileName(path), token).GetAwaiter().GetResult();
            var program = index.ProgramId ?? catalog.Programs.Keys.Order().Cast<int?>().FirstOrDefault();
            if (program is { } number && catalog.Services.TryGetValue(number, out var service) && service.ServiceName.Length > 0)
                result["channel"] = service.ServiceName;
            var guide = TsEpgReader.ReadAsync(path, index.VideoPid, index.ProgramId, index.OriginPts, index.Duration, 0, token)
                .GetAwaiter().GetResult();
            if (guide.HasPrograms)
                result["epg"] = new JsonArray(guide.Programs.Select(item => (JsonNode)new JsonObject
                {
                    ["title"] = item.Title,
                    ["description"] = item.Event.Description.Length > 0 ? item.Event.Description : null,
                    ["epg_start_seconds"] = Math.Round(item.StartSeconds, 1),
                    ["epg_end_seconds"] = Math.Round(item.EndSeconds, 1),
                    ["on_air_when_recording_started"] = item.StartsAtRecordingStart,
                    ["on_air_when_recording_ended"] = item.EndsAtRecordingEnd
                }).ToArray());
        }
        catch (Exception exception) when (!token.IsCancellationRequested && exception is IOException or InvalidDataException
                                              or UnauthorizedAccessException)
        {
        }
        if (result["epg"] is not null)
            result["epg_note"] = "epg_start_seconds and epg_end_seconds are when the broadcaster's guide switched to and away from the " +
                                 "programme on the recording's timeline, not where its pictures start and end: they follow the schedule and " +
                                 "can be minutes or even tens of minutes off. on_air_when_recording_started/ended only say the guide already " +
                                 "listed the programme when the recording began, or still did when it ended. Use the guide to know roughly " +
                                 "what is on air; find the boundaries in the frames.";
    }
}
