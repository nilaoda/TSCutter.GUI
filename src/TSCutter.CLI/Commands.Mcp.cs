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
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using TSCutter.Core.Editing;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Processing;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.FFmpeg.Media;

namespace TSCutter.CLI;

/// <summary>MCP 工具调用的参数错误或无法完成的请求，说明文字原样返回给大模型。</summary>
internal sealed class McpToolException(string message) : Exception(message);

/// <summary>
/// tscutter mcp：通过标准输入输出提供 MCP 服务，让大模型查看画面、写出剪辑点文件或工程并导出。工具不保存状态，每次调用按路径打开文件，
/// 用完即关闭；定位画面与 cut、snapshot 相同，按需读取。工具说明与返回内容用英文，供大模型阅读。
/// </summary>
internal static partial class Commands
{
    private const string McpServerName = "tscutter";
    private const int MaximumSheetTiles = 60;
    private const int MaximumSheetColumns = 10;
    private const int MinimumTileWidth = 96;
    private const int MaximumTileWidth = 960;

    /// <summary>
    /// 网格图的像素预算：长边不超过 1568 像素，按 28×28 像素块计不超过 1568 块（约 123 万像素）。这是 Claude 标准档不缩小图片的上限，
    /// 也低于一次请求中图片超过 20 张时对单张尺寸更严的限制；超出的部分会被模型端缩小，只多占传输与上下文，格子反而更难看清。
    /// </summary>
    private const int MaximumSheetEdge = 1568;
    private const int MaximumSheetPatches = 1568;
    private const int SheetPatchSize = 28;
    private const int MaximumAroundFrames = 24;
    private const int SheetQuality = 75;

    /// <summary>估算平均关键帧间隔时最多查看的关键帧数与时长（秒）。</summary>
    private const int KeyFrameSampleCount = 30;
    private const double KeyFrameSampleSeconds = 120;

    private const string McpInstructions = """
        TSCutter helps cut the main content (TV episodes, variety shows) out of broadcast recordings.
        Suggested workflow:
        1. Call media_info to get the duration, the cut precision and, for broadcast recordings, the channel and EPG programmes when the file has them.
        2. Call contact_sheet over the whole recording (about one frame every 30-60 seconds; interval sets the spacing directly) to tell main content from ads, openings, endings and previews. One image holds at most 60 frames, which covers 30-60 minutes at that spacing, so split a longer recording into several calls. Call black_frames over the recording (up to 30 minutes per call) to list the black frames, next to which programmes and breaks usually meet.
        3. Narrow each boundary with contact_sheet over shorter ranges, starting from the black frames near it. Finish every boundary with frames_around: pick the exact frame (or keyframe) there and pass its pts back in the clip, rather than a rounded time.
        4. Call write_clip_points (or write_project for a TSCutter project) with the clips to keep. The result includes a boundary check image with the frames on both sides of every boundary: look at each row, and if a boundary is wrong, fix it and write again with overwrite true. Then tell the user to review them in TSCutter (File > Import cut points, or open the project) before exporting; the result is a suggestion, not a final cut.
        5. Call export only when the user asks for it. read_project lists the clips of an existing project with their numbers and names, which export can choose from.
        Rules:
        - Use only this server's tools for the whole job, from viewing frames to writing clips. Its times and pts are on this server's video timeline (0 is the first frame); times or frame numbers from other video tools, such as ffmpeg-based ones, usually count from somewhere else and must not be mixed in.
        - Each image is limited to about 1.2 megapixels, so tiles get smaller as frames are added: with 16:9 video, 24 frames give tiles about 290 px wide, where large on-screen text such as air-time captions is just legible, and 60 frames about 180 px, where only shapes and colours can be told apart. For more frames, split the time range into several calls.
        - To read small text such as corner captions, on-screen air times or logos, look at one or a few frames with a large tile_width, e.g. frames_around with before 0, after 0 and tile_width 960.
        - Programmes and breaks usually meet at black frames or fades. black_frames lists every black frame in a range, and tiles that are (almost) entirely black are marked "black" in the text, so look around them first. Some boundaries have no black frame. A scene that is almost entirely black, such as a night shot lit by a single small lamp, counts as black too, so check both ends of a long black stretch; a dark scene that still shows more of the picture does not count and is not listed.
        - frames_around shows at most 24 frames on each side (about one second at 25 fps). For a longer transition, use contact_sheet over a range of a few seconds.
        - Times are seconds on the video timeline (0 is the first frame), or HH:MM:SS.mmm. Tools list every frame with its seconds and its pts (presentation timestamp, an integer in the video stream's time base). To select exactly a listed frame, pass its pts back (frames_around pts, or start_pts/end_pts of a clip) instead of a time.
        - A clip keeps both its start frame and its end frame, like the in and out marks in TSCutter. With frame precision, a start time selects the first frame at or after it and an end time the last frame at or before it; a time copied from a tile label selects that tile's frame.
        - For a recording with several episodes or programmes, give every clip of one episode the same name in write_project (e.g. "Episode 3"); export with mode by_name then writes one file per episode.
        - With keyframe precision, cuts can only happen at keyframes: start and end move back to the keyframe at or before the given time or pts, and both keyframes are kept. Use frames_around with keyframes_only and choose a keyframe; do not try to locate exact frames.
        """;

    private static readonly Tool[] McpToolList =
    [
        McpTool("media_info", "TSCutter media information",
            "TSCutter: first step of cutting a recording. Duration, video format, cut precision (frame or keyframe, with the reason), the average keyframe interval and the audio tracks of a video file, and whether TSCutter can decode the video and each audio track; for TS recordings also the channel name and the EPG programmes found in the file.",
            """{"type":"object","properties":{"path":{"type":"string","description":"Absolute path of the video file."}},"required":["path"]}""",
            readOnly: true),
        McpTool("contact_sheet", "TSCutter contact sheet",
            "TSCutter: evenly samples frames between start and end and returns them as one grid image (JPEG), with the time of each tile listed in text and black frames marked.",
            """
            {"type":"object","properties":{
              "path":{"type":"string","description":"Absolute path of the video file."},
              "start":{"type":["number","string"],"description":"Start time in seconds or HH:MM:SS.mmm. Default 0."},
              "end":{"type":["number","string"],"description":"End time in seconds or HH:MM:SS.mmm. Default: end of the video."},
              "count":{"type":"integer","minimum":1,"maximum":60,"description":"Number of frames. Default 24. Give either count or interval."},
              "interval":{"type":["number","string"],"description":"Seconds between samples, in seconds or HH:MM:SS.mmm, instead of count: frames are taken at start, start + interval and so on up to end, at most 60 of them."},
              "columns":{"type":"integer","minimum":1,"maximum":10,"description":"Tiles per row. Default: chosen to make the tiles as large as possible."},
              "tile_width":{"type":"integer","minimum":96,"maximum":960,"description":"Largest tile width in pixels. Default 320; use up to 960 with a few frames to read small text. Tiles are made smaller when needed so that the image stays within 1568x1568 pixels and about 1.2 megapixels."},
              "keyframes_only":{"type":"boolean","description":"Show the keyframe at or before each sample time instead of the frame at the time. Default false."}},
             "required":["path"]}
            """,
            readOnly: true),
        McpTool("frames_around", "TSCutter frames around a time",
            "TSCutter: consecutive frames (or keyframes) before and after a time as one grid image (JPEG), for choosing an exact cut point.",
            """
            {"type":"object","properties":{
              "path":{"type":"string","description":"Absolute path of the video file."},
              "time":{"type":["number","string"],"description":"Center time in seconds or HH:MM:SS.mmm. Give either time or pts."},
              "pts":{"type":"integer","description":"pts of a frame listed by another call, to center exactly on that frame. Give either time or pts."},
              "before":{"type":"integer","minimum":0,"maximum":24,"description":"Frames before the center. Default 4."},
              "after":{"type":"integer","minimum":0,"maximum":24,"description":"Frames after the center. Default 5."},
              "tile_width":{"type":"integer","minimum":96,"maximum":960,"description":"Largest tile width in pixels. Default 320; use up to 960 with a few frames to read small text. Tiles are made smaller when needed so that the image stays within 1568x1568 pixels and about 1.2 megapixels."},
              "keyframes_only":{"type":"boolean","description":"Step through keyframes instead of frames. Default: true when the file only allows keyframe cuts."}},
             "required":["path"]}
            """,
            readOnly: true),
        McpTool("black_frames", "TSCutter black frames",
            "TSCutter: decodes every frame over a time range of up to 30 minutes and lists the stretches of (almost) entirely black frames, with the last frame before and the first frame after each, as candidates for boundaries between programmes and breaks. A scene that is almost entirely black, such as a night shot lit by a single small lamp, counts as black too, so a boundary can be at either end of a stretch; dark scenes that still show more of the picture are not listed. contact_sheet marks black tiles by the same rule on the scaled tile, so frames close to the limit can be marked differently there. No image; scanning takes roughly a few seconds per minute of HD video.",
            """
            {"type":"object","properties":{
              "path":{"type":"string","description":"Absolute path of the video file."},
              "start":{"type":["number","string"],"description":"Start time in seconds or HH:MM:SS.mmm. Default 0."},
              "end":{"type":["number","string"],"description":"End time in seconds or HH:MM:SS.mmm, at most 1800 seconds after start. Default: 1800 seconds after start, or the end of the video."},
              "min_frames":{"type":"integer","minimum":1,"maximum":250,"description":"List only stretches of at least this many frames. Default 1. Raise it when films or old series flash black for a frame or two very often; black frames between programmes and breaks can be only a few frames long."}},
             "required":["path"]}
            """,
            readOnly: true),
        McpTool("audio_waveform", "TSCutter audio waveform",
            "TSCutter: the level of one audio track over a time range of up to 10 minutes as a waveform image (JPEG), with the quiet stretches and gaps without audio listed in text. The frames decide where to cut; the waveform is only supporting evidence and never settles a cut point on its own.",
            """
            {"type":"object","properties":{
              "path":{"type":"string","description":"Absolute path of the video file."},
              "start":{"type":["number","string"],"description":"Start time in seconds or HH:MM:SS.mmm. Default 0."},
              "end":{"type":["number","string"],"description":"End time in seconds or HH:MM:SS.mmm, at most 600 seconds after start. Default: 60 seconds after start, or the end of the video."},
              "track":{"type":"integer","minimum":1,"maximum":99,"description":"Audio track number in the order media_info lists them. Default 1."},
              "quiet_db":{"type":"integer","minimum":-90,"maximum":-20,"description":"Level in dBFS below which a stretch counts as quiet. Default -50."}},
             "required":["path"]}
            """,
            readOnly: true),
        McpTool("write_clip_points", "Write TSCutter clip points",
            "TSCutter: writes the clips to keep as a TSCutter clip point file (.tscutpoints) that the desktop app imports with File > Import cut points. Every clip is marked for review. Returns the actual boundaries and a boundary check image: one row per boundary with two frames on each side, kept frames in green and cut frames in red.",
            ClipsSchema("Absolute path of the .tscutpoints file to write."),
            readOnly: false),
        McpTool("write_project", "Write TSCutter project",
            "TSCutter: writes the clips to keep as a TSCutter project (.tscut) that the desktop app opens with File > Open Project, with default export settings. Every clip is marked for review. Returns the actual boundaries and a boundary check image: one row per boundary with two frames on each side, kept frames in green and cut frames in red.",
            ClipsSchema("Absolute path of the .tscut file to write."),
            readOnly: false),
        McpTool("read_project", "Read TSCutter project",
            "TSCutter: lists a TSCutter project (.tscut) without changing it, the same as tscutter project: its source, keep or remove mode, cut precision and export queue, and every timeline clip with its number, name, start and end, notes, whether it is selected and whether its boundaries still need checking. export takes these numbers and names.",
            """{"type":"object","properties":{"file":{"type":"string","description":"Absolute path of the project (.tscut)."}},"required":["file"]}""",
            readOnly: true),
        McpTool("export", "Export with TSCutter",
            "TSCutter: exports clips of a clip point file or project, the same as tscutter cut --points and tscutter export. By default the selected clips are joined in timeline order into one video file; for a project, clips and names choose other clips, and mode writes one file per clip or per clip name. Clips written by this server are marked for review: export only when the user asks, normally after checking them in TSCutter. Returns the written files and the kept ranges.",
            """
            {"type":"object","properties":{
              "file":{"type":"string","description":"Absolute path of a clip point file (.tscutpoints) or project (.tscut)."},
              "output":{"type":"string","description":"Absolute path of the video file to write; the extension sets the format: .ts or .m2ts (only the same as a TS or M2TS source), .mkv or .mp4. With mode separate or by_name, the absolute path of an existing folder instead, and the format follows the project."},
              "clips":{"type":"string","description":"Project only: clips to export by the numbers read_project lists, e.g. \"3\", \"1,3\" or \"2-5\". Together with names, clips matching either are exported. Default: the selected clips with mode merge, every clip with separate and by_name."},
              "names":{"type":"array","items":{"type":"string"},"description":"Project only: export the clips with these names; a name selects every clip that has it."},
              "mode":{"type":"string","enum":["merge","separate","by_name"],"description":"Project only. merge (default): one file. separate: one file per clip. by_name: one file per clip name, joining the clips with the same name (e.g. the parts of one episode) and named after it; each clip without a name gets its own file. separate and by_name only apply to projects that keep their clips."},
              "overwrite":{"type":"boolean","description":"Replace existing files. Default false."}},
             "required":["file","output"]}
            """,
            readOnly: false)
    ];

    /// <summary>write_clip_points 与 write_project 共用的参数，只有输出文件的说明不同。</summary>
    private static string ClipsSchema(string outputDescription) => $$$"""
        {"type":"object","properties":{
          "path":{"type":"string","description":"Absolute path of the source video file."},
          "output":{"type":"string","description":"{{{outputDescription}}}"},
          "clips":{"type":"array","minItems":1,"items":{"type":"object","properties":{
            "start":{"type":["number","string"],"description":"First frame to keep, in seconds or HH:MM:SS.mmm: the first frame at or after this time. Give either start or start_pts."},
            "start_pts":{"type":"integer","description":"pts of the first frame to keep, as listed by contact_sheet or frames_around. With keyframe precision the clip starts at the keyframe at or before it."},
            "end":{"type":["number","string"],"description":"Last frame to keep, in seconds or HH:MM:SS.mmm: the last frame at or before this time. With keyframe precision the clip ends at the keyframe at or before it. Give either end or end_pts; omit both to keep until the end of the file."},
            "end_pts":{"type":"integer","description":"pts of the last frame to keep, as listed by contact_sheet or frames_around. With keyframe precision the clip ends at the keyframe at or before it."},
            "name":{"type":"string","description":"Clip name, e.g. the episode title. In a project, export with mode by_name joins the clips with the same name into one file."},
            "notes":{"type":"string","description":"Why the boundaries were chosen."}},
            "additionalProperties":false}},
          "precision":{"type":"string","enum":["frame","keyframe"],"description":"Cut precision. Default: frame when supported, otherwise keyframe."},
          "overwrite":{"type":"boolean","description":"Replace an existing file. Default false."}},
         "required":["path","output","clips"]}
        """;

    /// <summary>
    /// 以标准输入输出运行 MCP 服务，直到客户端关闭输入或收到取消。服务本身不加载 FFmpeg，每次工具调用在子进程中执行；
    /// 给出 --tool-result 时本进程就是这样的子进程。
    /// </summary>
    internal static async Task<int> McpAsync(CLIText text, string? language, string? ffmpegRoot, string? toolResult,
        CancellationToken token)
    {
        if (toolResult is not null)
            return await McpToolProcessAsync(text, ffmpegRoot, toolResult, token).ConfigureAwait(false);
        // 标准输出只传送协议消息：其他代码写到 Console.Out 的内容改到标准错误。
        Console.SetOut(Console.Error);
        var worker = McpWorker.Current(language, ffmpegRoot);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        var transport = new StdioServerTransport(McpServerName);
        // 客户端关闭输入（包括客户端进程退出）时传输断开，消息通道随之结束。服务要等正在执行的工具调用结束才停止，
        // 而它们的结果已无人接收：此时就取消，子进程删除导出的半成品后退出，服务随即结束，不等长时间的导出做完。
        _ = transport.MessageReader.Completion.ContinueWith(_ => StopMcpCalls(stopping), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        await using var server = McpServer.Create(transport, McpOptions(worker, stopping.Token));
        try
        {
            await server.RunAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            StopMcpCalls(stopping);
        }
        return ExitCodes.Success;
    }

    private static void StopMcpCalls(CancellationTokenSource stopping)
    {
        try
        {
            stopping.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 服务已经结束。
        }
    }

    /// <param name="stopping">服务停止时取消，正在执行的工具调用随之取消。</param>
    internal static McpServerOptions McpOptions(McpWorker worker, CancellationToken stopping = default) => new()
    {
        ServerInfo = new Implementation
        {
            Name = McpServerName,
            Version = typeof(Commands).Assembly.GetName().Version?.ToString(3) ?? "0.0.0"
        },
        ServerInstructions = McpInstructions,
        Handlers = new McpServerHandlers
        {
            ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = [.. McpToolList] }),
            CallToolHandler = (request, token) => new ValueTask<CallToolResult>(CallMcpToolUntilStoppedAsync(worker, request, token, stopping))
        }
    };

    private static async Task<CallToolResult> CallMcpToolUntilStoppedAsync(McpWorker worker,
        RequestContext<CallToolRequestParams> request, CancellationToken token, CancellationToken stopping)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, stopping);
        var cancel = linked.Token;
        return await CallMcpToolInWorkerAsync(worker, request.Params?.Name ?? "", request.Params?.Arguments, cancel,
            // 客户端在请求中给出进度标记时才发送进度通知。
            request.Params?.ProgressToken is { } progressToken
                ? value => request.Server.NotifyProgressAsync(progressToken, value, cancellationToken: cancel)
                : null).ConfigureAwait(false);
    }

    /// <summary>
    /// 执行一个工具：参数错误和无法完成的请求作为工具错误返回，说明文字交给大模型；取消照常传播。
    /// 进度按 --progress 报告：网格图报告解码画面的阶段，导出沿用 cut 与 export 的各个阶段。
    /// </summary>
    internal static async Task<CallToolResult> CallMcpToolAsync(string name, IDictionary<string, JsonElement>? arguments,
        CancellationToken token)
    {
        var args = new McpArguments(arguments);
        try
        {
            // 读取与解码是同步的，放到线程池执行，不阻塞协议消息的收发。
            return await Task.Run(() => name switch
            {
                "media_info" => McpMediaInfo(args, token),
                "contact_sheet" => McpContactSheet(args, token),
                "frames_around" => McpFramesAround(args, token),
                "black_frames" => McpBlackFrames(args, token),
                "audio_waveform" => McpAudioWaveform(args, token),
                "write_clip_points" => McpWriteClipsAsync(args, project: false, token).GetAwaiter().GetResult(),
                "write_project" => McpWriteClipsAsync(args, project: true, token).GetAwaiter().GetResult(),
                "read_project" => McpReadProjectAsync(args, token).GetAwaiter().GetResult(),
                "export" => McpExportAsync(args, token).GetAwaiter().GetResult(),
                _ => throw new McpToolException($"Unknown tool: {name}")
            }, token).ConfigureAwait(false);
        }
        catch (DecoderUnavailableException exception) when (!token.IsCancellationRequested)
        {
            // 与桌面端没有可用的视频解码器时打不开视频相同：看不了画面，也就写不出片段。
            return McpError($"TSCutter has no decoder for {CodecNames.Get(exception.CodecId)}, so the frames of this file cannot be " +
                            "shown and clips cannot be written for it; media_info marks the tracks that cannot be decoded.");
        }
        catch (Exception exception) when (!token.IsCancellationRequested && exception is McpToolException or IOException
                                              or InvalidDataException or UnauthorizedAccessException or FFmpegException
                                              or InvalidOperationException or ArgumentException)
        {
            return McpError(exception.Message);
        }
    }

    private static CallToolResult McpMediaInfo(McpArguments args, CancellationToken token)
    {
        var path = args.ExistingFile("path");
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
            result["cut_precision_note"] = "This file cannot be cut by TSCutter (only TS, M2TS, MP4 and MKV are supported).";
        else if (support != FrameAccurateSupport.Supported)
            result["cut_precision_note"] =
                $"Only keyframe cuts are possible ({SupportText(CLIText.For(CLILanguage.English), support)}). " +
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

    private static CallToolResult McpContactSheet(McpArguments args, CancellationToken token)
    {
        var path = args.ExistingFile("path");
        var requestedCount = args.OptionalInteger("count", 1, MaximumSheetTiles);
        var interval = args.Time("interval");
        if (requestedCount is not null && interval is not null)
            throw new McpToolException("Give either count or interval, not both.");
        if (interval is <= 0)
            throw new McpToolException("interval must be greater than 0.");
        var columns = args.OptionalInteger("columns", 1, MaximumSheetColumns);
        var tileWidth = args.Integer("tile_width", 320, MinimumTileWidth, MaximumTileWidth);
        var keyFramesOnly = args.Boolean("keyframes_only", false);
        using var index = OpenMcpIndex(path, token);
        var start = args.Time("start") ?? 0;
        var end = args.Time("end") ?? index.Duration;
        if (start < 0 || end > index.Duration + ClipRangePlanner.BoundaryTolerance || end < start)
            throw new McpToolException(
                $"The range {McpClock(start)}-{McpClock(end)} is outside the video (0 to {McpClock(index.Duration)}).");
        var count = requestedCount ?? 24;
        if (interval is { } step)
        {
            // 留出极小的余量，使 0–60 秒每 1 秒取样这类整除的区间包含终点。
            var samples = (long)Math.Floor((end - start) / step + 1e-9) + 1;
            if (samples > MaximumSheetTiles)
                throw new McpToolException(string.Create(CultureInfo.InvariantCulture,
                    $"An interval of {McpSeconds(step)} s gives {samples} frames from {McpClock(start)} to {McpClock(end)}; " +
                    $"at most {MaximumSheetTiles} fit in one image. Use a longer interval or split the range into several calls."));
            count = (int)samples;
        }
        var frames = Enumerable.Range(0, count)
            .Select(i => interval is { } spacing ? start + spacing * i
                : count == 1 ? start : start + (end - start) * i / (count - 1))
            .Select(seconds =>
            {
                var pts = index.ToPts(seconds);
                return keyFramesOnly ? index.KeyFrameAtOrBefore(pts)
                    : index.FrameAtOrAfter(pts) ?? index.FrameAtOrBefore(pts) ?? index.KeyFrameAtOrBefore(pts);
            })
            .DistinctBy(frame => frame.Pts).OrderBy(frame => frame.Pts).ToArray();
        return McpSheet(index, frames, columns, tileWidth, null, token);
    }

    private static CallToolResult McpFramesAround(McpArguments args, CancellationToken token)
    {
        var path = args.ExistingFile("path");
        var before = args.Integer("before", 4, 0, MaximumAroundFrames);
        var after = args.Integer("after", 5, 0, MaximumAroundFrames);
        var tileWidth = args.Integer("tile_width", 320, MinimumTileWidth, MaximumTileWidth);
        using var index = OpenMcpIndex(path, token);
        var givenPts = args.Pts("pts");
        var givenTime = args.Time("time");
        if (givenPts is not null && givenTime is not null)
            throw new McpToolException("Give either time or pts, not both.");
        var time = givenPts is { } exact ? index.Seconds(exact)
            : givenTime ?? throw new McpToolException("time or pts is required.");
        if (time < 0 || time > index.Duration + ClipRangePlanner.BoundaryTolerance)
            throw new McpToolException($"{(givenPts is { } outside ? $"pts {outside}" : McpClock(time))} is outside the video " +
                                       $"(0 to {McpClock(index.Duration)}).");
        var keyFramesOnly = args.OptionalBoolean("keyframes_only") ??
                            FrameAccurateSupportOf(path, index, ClipSourceOf(path, index, token), token) != FrameAccurateSupport.Supported;

        var pts = givenPts ?? index.ToPts(time);
        var center = keyFramesOnly ? index.KeyFrameAtOrBefore(pts)
            : index.FrameAtOrAfter(pts) ?? index.FrameAtOrBefore(pts) ?? index.KeyFrameAtOrBefore(pts);
        var frames = new List<ClipFrame> { center };
        for (var i = 0; i < before; i++)
        {
            var previous = keyFramesOnly ? index.KeyFrameAtOrBefore(frames[0].Pts - 1) : index.FrameAtOrBefore(frames[0].Pts - 1);
            if (previous is not { } frame || frame.Pts >= frames[0].Pts)
                break;
            frames.Insert(0, frame);
        }
        for (var i = 0; i < after; i++)
        {
            var next = keyFramesOnly ? index.KeyFrameAfter(frames[^1].Pts) : index.FrameAtOrAfter(frames[^1].Pts + 1);
            if (next is not { } frame)
                break;
            frames.Add(frame);
        }
        var note = keyFramesOnly ? "Showing keyframes only; cuts can be made at these frames." : "Showing consecutive frames.";
        return McpSheet(index, frames, null, tileWidth, (center.Pts, note), token);
    }

    private static async Task<CallToolResult> McpWriteClipsAsync(McpArguments args, bool project, CancellationToken token)
    {
        var path = args.ExistingFile("path");
        var output = args.AbsolutePath("output");
        var overwrite = args.Boolean("overwrite", false);
        var requests = args.Clips("clips");
        var precision = args.String("precision");
        if (precision is not (null or "frame" or "keyframe"))
            throw new McpToolException("precision must be \"frame\" or \"keyframe\".");
        // 精度判断、生成剪辑点与核对图共用一份索引，长录像只读取一次关键帧信息。
        using var index = OpenMcpIndex(path, token);
        var frameAccurate = precision switch
        {
            "frame" => true,
            "keyframe" => false,
            _ => FrameAccurateSupportOf(path, index, ClipSourceOf(path, index, token), token) == FrameAccurateSupport.Supported
        };

        var (file, results) = await BuildClipPointsAsync(path, requests, frameAccurate, index, token).ConfigureAwait(false);
        if (project)
            await WriteProjectAsync(file, output, overwrite, token).ConfigureAwait(false);
        else
            await WriteClipPointsAsync(file, output, overwrite, token).ConfigureAwait(false);
        var report = new StringBuilder();
        report.Append(CultureInfo.InvariantCulture,
            $"Wrote {results.Count} clip(s) to {output} with {(frameAccurate ? "frame" : "keyframe")} precision. ");
        report.AppendLine("Every clip is marked for review: ask the user to check the boundaries in TSCutter " +
                          $"({(project ? "File > Open Project" : "File > Import cut points")}) before exporting.");
        report.AppendLine("Actual boundaries (the start and end frames are both kept):");
        for (var i = 0; i < results.Count; i++)
        {
            var name = file.Clips[i].Name.Length > 0 ? $" {file.Clips[i].Name}:" : "";
            report.AppendLine(CultureInfo.InvariantCulture,
                $"{i + 1}.{name} {McpTime(results[i].Start, results[i].StartPts)} - " +
                $"{(results[i].End is { } end && results[i].EndPts is { } endPts ? McpTime(end, endPts) : "end of file")}");
            if (KeptSeconds(index, results[i]) is { } length)
                report.AppendLine(CultureInfo.InvariantCulture,
                    $"   Length: {McpClock(length)} ({McpSeconds(Math.Round(length, 6))} s)");
            if (file.Clips[i].Notes.Length > 0)
                report.AppendLine(CultureInfo.InvariantCulture, $"   Notes: {file.Clips[i].Notes}");
        }

        // 附上每个边界两侧的画面，供大模型在结束前核对。文件已经写出：核对图做不出来时照常返回写出结果并说明原因，
        // 以免大模型以为没有写出、不加覆盖重试而失败。
        IReadOnlyList<ContentBlock> images = [];
        try
        {
            var byteCut = ByteCut(file);
            var (made, review) = McpBoundaryReview(index, BoundaryRows(index, results, byteCut),
                file.Clips.Select(clip => clip.Name).ToArray(), byteCut is not null, token);
            images = made;
            report.Append(review);
        }
        catch (Exception exception) when (!token.IsCancellationRequested && exception is McpToolException or IOException
                                              or InvalidDataException or UnauthorizedAccessException or FFmpegException
                                              or InvalidOperationException or ArgumentException)
        {
            report.AppendLine(CultureInfo.InvariantCulture,
                $"The file was written, but the boundary check image could not be made: {exception.Message} " +
                $"Check the boundaries with frames_around instead.");
        }
        return new CallToolResult { Content = [new TextContentBlock { Text = report.ToString() }, .. images] };
    }

    /// <summary>
    /// 执行一个命令，把它写到控制台的文字收集起来返回。工具只在子进程中执行，改动控制台不影响协议消息。
    /// </summary>
    private static async Task<(int Code, string Output)> McpCaptureAsync(Func<Task<int>> run)
    {
        var messages = new StringWriter(CultureInfo.InvariantCulture);
        var (standardOutput, standardError) = (Console.Out, Console.Error);
        Console.SetOut(messages);
        Console.SetError(messages);
        try
        {
            return (await run().ConfigureAwait(false), messages.ToString().Trim());
        }
        finally
        {
            Console.SetOut(standardOutput);
            Console.SetError(standardError);
        }
    }

    /// <summary>read_project：与 tscutter project 相同的工程内容，以英文文字返回。</summary>
    private static async Task<CallToolResult> McpReadProjectAsync(McpArguments args, CancellationToken token)
    {
        var file = args.ExistingFile("file");
        if (!string.Equals(Path.GetExtension(file), ProjectExtension, StringComparison.OrdinalIgnoreCase))
            throw new McpToolException($"file must be a project ({ProjectExtension}).");
        var (code, output) = await McpCaptureAsync(() =>
            DescribeProjectAsync(CLIText.For(CLILanguage.English), file, null, token)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return code == ExitCodes.Success
            ? McpText(output)
            : McpError(output.Length > 0 ? output : $"The project could not be read (exit code {code}).");
    }

    /// <summary>
    /// 按剪辑点文件或工程导出，与 cut --points 和 export 相同，导出设置都取默认值；工程可以按序号或名称选择片段，
    /// 也可以每个片段或每个名称各写一个文件到 output 指定的文件夹。这两条命令把说明与告警写到控制台，导出期间改为收集，随结果返回。
    /// 进度照常按 --progress 报告，不经控制台。
    /// </summary>
    private static async Task<CallToolResult> McpExportAsync(McpArguments args, CancellationToken token)
    {
        var file = args.ExistingFile("file");
        var output = args.AbsolutePath("output");
        var overwrite = args.Boolean("overwrite", false);
        var clips = args.String("clips") is { } clipText ? [clipText] : Array.Empty<string>();
        var names = args.Strings("names");
        if (names.Any(string.IsNullOrWhiteSpace))
            throw new McpToolException("names must not contain an empty name.");
        var mode = args.String("mode") switch
        {
            null or "merge" => TimelineExportMode.Merge,
            "separate" => TimelineExportMode.Separate,
            "by_name" => TimelineExportMode.ByName,
            var other => throw new McpToolException($"mode must be merge, separate or by_name, not {other}.")
        };
        if (clips.Length > 0 && !ProjectExportPlanner.TryParseClipNumbers(clips[0], out _))
            throw new McpToolException($"clips must be numbers from 1 separated by commas, or ranges such as 2-5, not {clips[0]}.");
        var project = string.Equals(Path.GetExtension(file), ProjectExtension, StringComparison.OrdinalIgnoreCase);
        string? source = null;
        if (!project && (clips.Length > 0 || names.Count > 0 || mode != TimelineExportMode.Merge))
            throw new McpToolException("clips, names and mode only apply to a project (.tscut).");
        var files = mode != TimelineExportMode.Merge;
        if (files && !Directory.Exists(output))
            throw new McpToolException($"With mode {args.String("mode")}, output must be an existing folder: {output}");
        if (!project)
        {
            if (!string.Equals(Path.GetExtension(file), ClipPointExtension, StringComparison.OrdinalIgnoreCase))
                throw new McpToolException($"file must be a clip point file ({ClipPointExtension}) or a project ({ProjectExtension}).");
            try
            {
                source = CutterProjectFile.LoadClipPoints(file).Source.Path;
            }
            catch (Exception exception) when (exception is InvalidDataException or JsonException)
            {
                throw new McpToolException($"The clip point file is invalid: {exception.Message}");
            }
            if (!File.Exists(source))
                throw new McpToolException($"The source video of the clip point file was not found: {source}");
        }

        var text = CLIText.For(CLILanguage.English);
        var json = new JsonObject();
        var selection = new ExportClipSelection(clips, names, mode);
        var (code, notes) = await McpCaptureAsync(() => project
            ? ExportAsync(text, file, files ? null : output, queue: false, files ? output : null, TsOutputProcessing.None,
                null, json, token, overwrite, selection: selection)
            : CutAsync(text, source!, output, [], remove: false, file, frameAccurate: false, null, null, [], 0,
                DolbyERequest.None, null, TsOutputProcessing.None, null, json, token, overwrite)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (code != ExitCodes.Success)
            return McpError(notes.Length > 0 ? notes : $"The export failed (exit code {code}).");
        var report = new StringBuilder();
        if (files)
            report.AppendLine(CultureInfo.InvariantCulture, $"Exported {(json["items"] as JsonArray)?.Count ?? 0} file(s) to {output}.");
        else
            report.AppendLine(CultureInfo.InvariantCulture, $"Exported to {output}.");
        if (notes.Length > 0)
            report.AppendLine(notes);
        report.Append(json.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }));
        return McpText(report.ToString());
    }

    /// <summary>
    /// 片段保留的时长（秒）：从起点帧的显示时间到终点帧显示结束（终点帧的时间加上一帧的时长），到文件结尾的片段算到最后一帧。
    /// 一帧的时长取起点帧、终点帧各自与下一帧（没有时与上一帧）间隔中较短的一个：录像末尾不完整的一帧常与上一帧隔得较远，
    /// 不能用它的间隔。找不到相邻帧时返回 null。
    /// </summary>
    internal static double? KeptSeconds(MediaClipIndex index, ClipPointResult result)
    {
        var last = result.EndPts is { } endPts ? index.FrameAtOrBefore(endPts) : index.FrameAtOrBefore(index.ToPts(index.Duration));
        if (last is not { } end || end.Pts < result.StartPts)
            return null;
        var steps = new[] { Step(result.StartPts), Step(end.Pts) }.Where(step => step > 0).ToArray();
        if (steps.Length == 0)
            return null;
        var step = steps.Min();
        return (end.Pts - result.StartPts + step) * index.TimeBase.num / (double)index.TimeBase.den;

        long Step(long pts) => index.FrameAtOrAfter(pts + 1) is { } next ? next.Pts - pts
            : index.FrameAtOrBefore(pts - 1) is { } previous ? pts - previous.Pts : 0;
    }

    private static MediaClipIndex OpenMcpIndex(string path, CancellationToken token)
    {
        try
        {
            return MediaClipIndex.Open(path, token: token);
        }
        catch (InvalidDataException exception) when (!token.IsCancellationRequested)
        {
            throw new McpToolException($"The video track cannot be read: {exception.Message}");
        }
    }

    /// <summary>网格的列数与每格尺寸（像素）。</summary>
    internal readonly record struct SheetLayout(int Columns, int TileWidth, int TileHeight);

    /// <summary>
    /// 在网格图的像素预算内为 <paramref name="count"/> 个画面选择列数与格子尺寸。画面按方形像素为
    /// <paramref name="frameWidth"/>×<paramref name="frameHeight"/>，格宽不超过 <paramref name="preferredWidth"/>，也不放大画面；
    /// 未指定列数时选格子最大的列数，格子一样大时取列数多的，按时间顺序横向阅读。最大的格子仍窄于 96 像素（画面本身更窄时以画面宽为准）时返回 null。
    /// </summary>
    internal static SheetLayout? PlanSheet(int count, int? columns, int preferredWidth, int frameWidth, int frameHeight)
    {
        var aspect = frameHeight / (double)frameWidth;
        var widest = Math.Min(preferredWidth, frameWidth);
        SheetLayout? best = null;
        var candidates = columns is { } chosen ? [Math.Min(chosen, count)] : Enumerable.Range(1, Math.Min(count, MaximumSheetColumns));
        foreach (var candidate in candidates)
        {
            for (var width = widest; width >= (best?.TileWidth ?? 1); width--)
            {
                var height = Math.Max(1, (int)Math.Round(width * aspect));
                var (sheetWidth, sheetHeight) = ContactSheet.Size(count, candidate, width, height);
                if (sheetWidth > MaximumSheetEdge || sheetHeight > MaximumSheetEdge ||
                    Patches(sheetWidth) * Patches(sheetHeight) > MaximumSheetPatches)
                    continue;
                best = new SheetLayout(candidate, width, height);
                break;
            }
        }
        return best is { } layout && layout.TileWidth >= Math.Min(MinimumTileWidth, widest) ? layout : null;

        static int Patches(int pixels) => (pixels + SheetPatchSize - 1) / SheetPatchSize;
    }

    /// <summary>
    /// 把画面拼成网格图返回：按第一个画面的比例确定列数与格子尺寸（见 <see cref="PlanSheet"/>），各画面按比例放进格子，
    /// 左上角标出序号与时间，避免大模型数错行列。文字按从左到右、从上到下的顺序列出每一格的时间与 PTS，
    /// <paramref name="center"/> 标出所请求时刻对应的画面，几乎全黑的画面标为黑场。解码不了的画面画成打叉的格子并在文字中注明，全部解码不了时报错。
    /// </summary>
    private static CallToolResult McpSheet(MediaClipIndex index, IReadOnlyList<ClipFrame> frames, int? columns, int tileWidth,
        (long Pts, string Note)? center, CancellationToken token)
    {
        // 解码不了的画面（例如录像末尾不完整的一帧）记为 null，画成打叉的格子，其余画面照常返回。
        var tiles = new List<Frame?>(frames.Count);
        bool[] black;
        var status = new ProgressLine(CLIText.For(CLILanguage.English));
        SheetLayout? planned = null;
        byte[] jpeg;
        try
        {
            using var reader = new FrameSnapshotReader(index, token);
            foreach (var frame in frames)
            {
                token.ThrowIfCancellationRequested();
                // 格子尺寸按第一个解码成功的画面确定。
                tiles.Add(TryCapture(() => planned is { } known
                    ? reader.CaptureFitted(frame, known.TileWidth, known.TileHeight)
                    : reader.CaptureScaled(frame, (width, height) =>
                    {
                        var plan = PlanSheet(frames.Count, columns, tileWidth, width, height) ?? throw new McpToolException(
                            $"{frames.Count} frames do not fit legibly in one image" +
                            (columns is null ? "" : $" with {columns} per row") +
                            "; request fewer frames or split the time range into several calls.");
                        planned = plan;
                        return FrameSnapshotReader.FitSize(width, height, plan.TileWidth, plan.TileHeight);
                    })));
                status.Report("frames", "Decoding frames", tiles.Count * 100.0 / frames.Count);
            }
            if (planned is null)
                throw new McpToolException(frames.Count == 1
                    ? IsLastFrame(index, frames[0])
                        ? $"The last frame of the recording, at {McpTime(index.Seconds(frames[0].Pts), frames[0].Pts)}, is incomplete and cannot be decoded. Recordings often end this way; use an earlier frame."
                        : $"The frame at {McpTime(index.Seconds(frames[0].Pts), frames[0].Pts)} could not be decoded; the recording may be damaged there."
                    : $"None of the {frames.Count} frames from {McpClock(index.Seconds(frames[0].Pts))} to " +
                      $"{McpClock(index.Seconds(frames[^1].Pts))} could be decoded; the recording may be damaged there.");
            var layout = planned.Value;
            black = tiles.Select(tile => tile is not null && ContactSheet.IsBlack(tile)).ToArray();
            jpeg = ContactSheet.Compose(tiles, layout.Columns, layout.TileWidth, layout.TileHeight, SheetQuality,
                labels: frames.Select((frame, i) => $"{i + 1} {McpClock(index.Seconds(frame.Pts))}").ToArray());
        }
        finally
        {
            status.End();
            foreach (var tile in tiles)
                tile?.Dispose();
        }

        var sheet = planned.Value;
        var failed = frames.Where((_, i) => tiles[i] is null).ToArray();
        var text = new StringBuilder();
        if (center is { Note: var note })
            text.AppendLine(note);
        if (failed.Length > 0)
            text.AppendLine(UndecodableNote(failed.Length, failed.Length == 1 && IsLastFrame(index, failed[0])));
        text.AppendLine(CultureInfo.InvariantCulture,
            $"{frames.Count} tile(s) of {sheet.TileWidth}x{sheet.TileHeight} px, {sheet.Columns} per row, numbered left to right, top to bottom; each tile shows its number and time in its top-left corner:");
        for (var i = 0; i < frames.Count; i++)
        {
            var seconds = index.Seconds(frames[i].Pts);
            var marks = (frames[i].KeyFrame ? ", keyframe" : "") + (center?.Pts == frames[i].Pts ? ", requested time" : "") +
                        (black[i] ? ", black" : "") +
                        (tiles[i] is not null ? "" : IsLastFrame(index, frames[i])
                            ? ", could not be decoded: incomplete last frame of the recording" : ", could not be decoded");
            text.AppendLine(CultureInfo.InvariantCulture,
                $"{i + 1}. {McpClock(seconds)} ({McpSeconds(seconds)} s, pts {frames[i].Pts}{marks})");
        }
        return new CallToolResult
        {
            Content = [ImageContentBlock.FromBytes(jpeg, "image/jpeg"), new TextContentBlock { Text = text.ToString() }]
        };
    }

    /// <summary>
    /// 网格图中有画面解码不了时的说明。录像常以不完整的一帧结束，只有文件最后一帧解码不了时（<paramref name="onlyLastFrame"/>）
    /// 说明这一点，以免大模型以为录像损坏；其他位置解码不了时说明那里可能损坏。
    /// </summary>
    internal static string UndecodableNote(int failed, bool onlyLastFrame) => onlyLastFrame
        ? "The last frame of the recording could not be decoded and is drawn as a crossed-out tile. Recordings often end with an " +
          "incomplete frame; this does not mean the recording is damaged. End a clip on an earlier frame."
        : string.Create(CultureInfo.InvariantCulture,
            $"{failed} frame(s) could not be decoded and are drawn as crossed-out tiles; the recording may be damaged there. Do not place a boundary on them.");

    private static bool IsLastFrame(MediaClipIndex index, ClipFrame frame) => index.FrameAtOrAfter(frame.Pts + 1) is null;

    /// <summary>截取一个画面；画面解码不了（数据损坏或录像在此截断）时返回 null。</summary>
    internal static Frame? TryCapture(Func<Frame> capture)
    {
        try
        {
            return capture();
        }
        catch (Exception exception) when (exception is InvalidDataException or FFmpegException)
        {
            return null;
        }
    }

    /// <summary>
    /// 画面的秒数精确到微秒：TsTime 按毫秒截断，非整毫秒的画面（例如 29.97 帧/秒）把截断后的时间传回时，
    /// 按关键帧取整会落到前一个关键帧；微秒足以换算回同一个时间戳。
    /// </summary>
    private static string McpSeconds(double seconds) => seconds.ToString("0.######", CultureInfo.InvariantCulture);

    private static string McpTime(double seconds, long pts) =>
        string.Create(CultureInfo.InvariantCulture, $"{McpClock(seconds)} ({McpSeconds(seconds)} s, pts {pts})");

    /// <summary>时:分:秒.毫秒，舍去不足一毫秒的部分；舍去前留出极小的余量，避免 2.002 秒这类时间因二进制小数略小而写成 2.001。</summary>
    private static string McpClock(double seconds)
    {
        var time = TimeSpan.FromMilliseconds(Math.Floor(Math.Max(0, seconds) * 1000 + 1e-6));
        return string.Create(CultureInfo.InvariantCulture,
            $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}.{time.Milliseconds:000}");
    }

    private static CallToolResult McpText(string text) => new() { Content = [new TextContentBlock { Text = text }] };

    private static Tool McpTool(string name, string title, string description, string schema, bool readOnly) => new()
    {
        Name = name,
        Title = title,
        Description = description,
        InputSchema = JsonDocument.Parse(schema).RootElement.Clone(),
        Annotations = new ToolAnnotations
        {
            Title = title, ReadOnlyHint = readOnly, DestructiveHint = !readOnly, IdempotentHint = readOnly,
            OpenWorldHint = false
        }
    };

    /// <summary>工具参数的读取与检查：类型或取值不对时抛出 <see cref="McpToolException"/>，说明哪个参数有误。</summary>
    private readonly struct McpArguments(IDictionary<string, JsonElement>? values)
    {
        private JsonElement? Get(string name) =>
            values is not null && values.TryGetValue(name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;

        public string? String(string name) => Get(name) switch
        {
            null => null,
            { ValueKind: JsonValueKind.String } value => value.GetString(),
            _ => throw new McpToolException($"{name} must be a string.")
        };

        /// <summary>必须是绝对路径：相对路径会按服务进程的当前目录解析，结果落在用户找不到的位置。</summary>
        public string AbsolutePath(string name)
        {
            var path = String(name) ?? throw new McpToolException($"{name} is required.");
            return Path.IsPathFullyQualified(path)
                ? Path.GetFullPath(path)
                : throw new McpToolException($"{name} must be an absolute path.");
        }

        public string ExistingFile(string name)
        {
            var path = AbsolutePath(name);
            return File.Exists(path) ? path : throw new McpToolException($"File not found: {path}");
        }

        public int Integer(string name, int fallback, int minimum, int maximum) =>
            OptionalInteger(name, minimum, maximum) ?? fallback;

        public int? OptionalInteger(string name, int minimum, int maximum) => Get(name) switch
        {
            null => null,
            { ValueKind: JsonValueKind.Number } value when value.TryGetInt32(out var number) && number >= minimum &&
                                                           number <= maximum => number,
            _ => throw new McpToolException($"{name} must be an integer from {minimum} to {maximum}.")
        };

        public bool Boolean(string name, bool fallback) => OptionalBoolean(name) ?? fallback;

        public bool? OptionalBoolean(string name) => Get(name) switch
        {
            null => null,
            { ValueKind: JsonValueKind.True } => true,
            { ValueKind: JsonValueKind.False } => false,
            _ => throw new McpToolException($"{name} must be true or false.")
        };

        public IReadOnlyList<string> Strings(string name) => Get(name) switch
        {
            null => [],
            { ValueKind: JsonValueKind.Array } array when array.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String) =>
                array.EnumerateArray().Select(item => item.GetString()!).ToArray(),
            _ => throw new McpToolException($"{name} must be an array of strings.")
        };

        public double? Time(string name) => Get(name) is { } value ? ParseTime(name, value) : null;

        public long? Pts(string name) => Get(name) is { } value ? ParsePts(name, value) : null;

        public IReadOnlyList<ClipPointRequest> Clips(string name)
        {
            if (Get(name) is not { ValueKind: JsonValueKind.Array } array || array.GetArrayLength() == 0)
                throw new McpToolException($"{name} must be a non-empty array.");
            if (array.GetArrayLength() > CutterProjectFile.MaximumItems)
                throw new McpToolException($"{name} can have at most {CutterProjectFile.MaximumItems} clips.");
            return array.EnumerateArray().Select((clip, i) =>
            {
                if (clip.ValueKind != JsonValueKind.Object)
                    throw new McpToolException($"{name}[{i}] must be an object.");
                var owner = $"{name}[{i}]";
                // 拼错的字段名（如 note）不能静默忽略，否则备注或边界会悄悄丢失。
                foreach (var property in clip.EnumerateObject())
                    if (!ClipFields.Contains(property.Name))
                        throw new McpToolException($"{owner} has an unknown field \"{property.Name}\"; the fields of a clip are {string.Join(", ", ClipFields)}.");
                var start = Optional(clip, "start", owner, ParseTime);
                var startPts = Optional(clip, "start_pts", owner, ParsePts);
                var end = Optional(clip, "end", owner, ParseTime);
                var endPts = Optional(clip, "end_pts", owner, ParsePts);
                if (start is not null && startPts is not null)
                    throw new McpToolException($"{owner}: give either start or start_pts, not both.");
                if (end is not null && endPts is not null)
                    throw new McpToolException($"{owner}: give either end or end_pts, not both.");
                if (start is null && startPts is null)
                    throw new McpToolException($"{owner}.start or {owner}.start_pts is required.");
                return new ClipPointRequest(start ?? 0, end, Text(clip, "name", owner), Text(clip, "notes", owner), startPts, endPts);
            }).ToArray();
        }

        private static readonly string[] ClipFields = ["start", "start_pts", "end", "end_pts", "name", "notes"];

        private static T? Optional<T>(JsonElement clip, string property, string owner, Func<string, JsonElement, T> parse)
            where T : struct =>
            clip.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null
                ? parse($"{owner}.{property}", value)
                : null;

        private static string Text(JsonElement clip, string property, string owner) =>
            !clip.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null ? ""
            : value.ValueKind == JsonValueKind.String ? value.GetString()!
            : throw new McpToolException($"{owner}.{property} must be a string.");

        private static double ParseTime(string name, JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDouble(out var seconds) && double.IsFinite(seconds) && seconds >= 0 => seconds,
            JsonValueKind.String when CLICommands.TryParseSnapshotTime(value.GetString()!, out var seconds) => seconds,
            _ => throw new McpToolException($"{name} must be seconds (a non-negative number) or HH:MM:SS.mmm.")
        };

        private static long ParsePts(string name, JsonElement value) =>
            value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var pts)
                ? pts
                : throw new McpToolException($"{name} must be an integer pts as listed by contact_sheet or frames_around.");
    }
}
