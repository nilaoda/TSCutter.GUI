using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using TSCutter.Core.IO;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Editing;

namespace TSCutter.Mcp;

/// <summary>MCP 工具调用的参数错误或无法完成的请求，说明文字原样返回给大模型。</summary>
internal sealed class McpToolException(string message) : Exception(message);

/// <summary>
/// 剪辑录像的 MCP 工具：让大模型查看画面、写出剪辑点文件或工程并导出。工具不保存状态，每次调用按路径打开文件，
/// 用完即关闭；定位画面按需读取。工具说明与返回内容用英文，供大模型阅读。传输方式由宿主决定（命令行用标准输入输出）。
/// </summary>
internal static partial class McpTools
{
    internal const string ServerName = "tscutter";

    private const string McpInstructions = """
        TSCutter helps cut the main content (TV episodes, variety shows) out of broadcast recordings.
        Suggested workflow:
        1. Call media_info to get the duration, the cut precision and, for broadcast recordings, the channel and EPG programmes when the file has them.
        2. Call contact_sheet over the whole recording (about one frame every 30-60 seconds; interval sets the spacing directly) to tell main content from ads, openings, endings and previews. One image holds at most 60 frames, which covers about 30-59 minutes at that spacing because both the start and the end are sampled (0 to 3540 at an interval of 60 is 60 frames, 0 to 3600 is 61), so split a longer recording into several calls. Call black_frames over the recording (up to 30 minutes per call) to list the black frames, next to which programmes and breaks usually meet.
        3. Narrow each boundary with contact_sheet over shorter ranges, starting from the black frames near it. Finish every boundary with frames_around: pick the exact frame (or keyframe) there and pass its pts back in the clip, rather than a rounded time.
        4. Call write_clip_points (or write_project for a TSCutter project) with the clips to keep. The result includes a boundary check image with the frames on both sides of every boundary: look at each row, and if a boundary is wrong, fix it and write again with overwrite true. Then tell the user to review them in TSCutter (File > Import cut points, or open the project) before exporting; the result is a suggestion, not a final cut.
        5. Call export only when the user asks for it. read_project lists the clips of an existing project with their numbers and names, which export can choose from.
        Rules:
        - Use only this server's tools for the whole job, from viewing frames to writing clips. Its times and pts are on this server's video timeline (0 is the first frame); times or frame numbers from other video tools, such as ffmpeg-based ones, usually count from somewhere else and must not be mixed in.
        - Each image is limited to about 1.2 megapixels, so tiles get smaller as frames are added: with 16:9 video, 24 frames give tiles about 290 px wide, where large on-screen text such as air-time captions is just legible, and 60 frames about 180 px, where only shapes and colours can be told apart. For more frames, split the time range into several calls.
        - To read small text such as corner captions, on-screen air times or logos, look at one or a few frames with a large tile_width, e.g. frames_around with before 0, after 0 and tile_width 960.
        - Programmes and breaks usually meet at black frames or fades. black_frames lists every black frame in a range, and tiles that are (almost) entirely black are marked "black" in the text and drawn brightened, so look around them first. Some boundaries have no black frame. A scene that is almost entirely black, such as a night shot, counts as black too: black_frames then lists a "faint picture" and the brightened tiles show it. Such a scene usually belongs to the programme, so check both ends of a long black stretch and keep the scene when a programme opens or ends with it; a dark scene that still shows more of the picture does not count and is not listed.
        - frames_around shows at most 24 frames on each side (about one second at 25 fps). For a longer transition, use contact_sheet over a range of a few seconds.
        - Times are seconds on the video timeline (0 is the first frame), or HH:MM:SS.mmm. Tools list every frame with its seconds and its pts (presentation timestamp, an integer in the video stream's time base). To select exactly a listed frame, pass its pts back (frames_around pts, or start_pts/end_pts of a clip) instead of a time.
        - A clip keeps both its start frame and its end frame, like the in and out marks in TSCutter. With frame precision, a start time selects the first frame at or after it and an end time the last frame at or before it; a time copied from a tile label selects that tile's frame.
        - For a recording with several episodes or programmes, give every clip of one episode the same name in write_project (e.g. "Episode 3"); export with mode by_name then writes one file per episode.
        - When the user says the sound is out of sync, pass audio_delay_ms to export, or to write_project to keep it in the project; audio_delay_enabled turns the delay on or off without changing its value. A positive value plays the sound later, so use it when the sound comes too early. These tools cannot measure sync: use the amount the user gives, or export a short clip for the user to judge.
        - With keyframe precision, cuts can only happen at keyframes: start and end move back to the keyframe at or before the given time or pts, and both keyframes are kept. Use frames_around with keyframes_only and choose a keyframe; do not try to locate exact frames.
        """;

    /// <summary>
    /// 全部工具，按列给客户端的顺序。用到时才生成：工具引用的参数是分部类中其他文件的静态字段，初始化的先后没有保证。
    /// </summary>
    private static readonly Lazy<McpToolDefinition[]> McpToolDefinitions = new(() =>
    [
        MediaInfoTool,
        ContactSheetTool,
        FramesAroundTool,
        BlackFramesTool,
        AudioWaveformTool,
        WriteClipPointsTool,
        WriteProjectTool,
        ReadProjectTool,
        ExportTool,
        ListFilesTool
    ]);

    /// <summary>各工具共用：要查看的视频文件。</summary>
    private static readonly McpTextParameter SourcePath = new("path", "Absolute path of the video file.") { Required = true };

    /// <summary>各工具共用：查看范围的起点。</summary>
    private static readonly McpTimeParameter RangeStart = new("start", "Start time in seconds or HH:MM:SS.mmm. Default 0.");

    /// <summary>MCP 服务的选项：列出工具，每次工具调用在 <paramref name="worker"/> 启动的子进程中执行。</summary>
    /// <param name="version">报告给客户端的服务版本。</param>
    /// <param name="stopping">服务停止时取消，正在执行的工具调用随之取消。</param>
    /// <param name="scope">只允许读写这两个目录及其下的文件；为 null 时不限制（本机命令行）。</param>
    internal static McpServerOptions ServerOptions(McpWorker worker, string version, CancellationToken stopping = default,
        MediaWorkspace? scope = null) => new()
    {
        ServerInfo = new Implementation
        {
            Name = ServerName,
            Version = version
        },
        ServerInstructions = scope is null ? McpInstructions
            : McpInstructions + $"\n- This server only reads and writes files inside {ScopeFolders(scope)} " +
              "and the folders under them. Call list_files to find recordings and projects there, and pass the paths it lists.",
        Handlers = new McpServerHandlers
        {
            ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = [.. McpToolDefinitions.Value.Select(item => item.Tool)] }),
            CallToolHandler = (request, token) =>
                new ValueTask<CallToolResult>(CallMcpToolUntilStoppedAsync(worker, request, token, stopping, scope))
        }
    };

    private static async Task<CallToolResult> CallMcpToolUntilStoppedAsync(McpWorker worker,
        RequestContext<CallToolRequestParams> request, CancellationToken token, CancellationToken stopping, MediaWorkspace? scope)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, stopping);
        var cancel = linked.Token;
        // 客户端在请求中给出进度标记时才发送进度通知。
        var progress = McpProgressSender.For(request);
        return await CallToolInWorkerAsync(worker, request.Params?.Name ?? "", request.Params?.Arguments, cancel,
            progress is null ? null : value => progress.ReportAsync(value, cancel), scope).ConfigureAwait(false);
    }

    /// <summary>
    /// 调用还在排队时发送进度通知，说明前面有几个调用在等；客户端没有给出进度标记时不发送。
    /// 与执行时的进度共用同一个只增不减的进度值。
    /// </summary>
    internal static Task ReportQueuedAsync(RequestContext<CallToolRequestParams> request, int ahead, CancellationToken token) =>
        McpProgressSender.For(request)?.QueuedAsync(ahead, token) ?? Task.CompletedTask;

    /// <summary>
    /// 执行一个工具：参数错误和无法完成的请求作为工具错误返回，说明文字交给大模型；取消照常传播。
    /// 在子进程中执行时进度写到服务指定的文件（见 <see cref="McpProgress"/>）：网格图报告解码画面的阶段，导出报告每个文件的进度。
    /// 给出 <paramref name="scope"/> 时，读写的文件（包括剪辑点文件和工程引用的来源）都必须在它的两个目录内。
    /// </summary>
    internal static async Task<CallToolResult> CallToolAsync(string name, IDictionary<string, JsonElement>? arguments,
        CancellationToken token, MediaWorkspace? scope = null)
    {
        var args = new McpArguments(arguments, scope);
        try
        {
            var tool = Array.Find(McpToolDefinitions.Value, item => item.Tool.Name == name)
                       ?? throw new McpToolException($"Unknown tool: {name}");
            // 读取与解码是同步的，放到线程池执行，不阻塞协议消息的收发。
            return await Task.Run(() => tool.Run(args, token), token).ConfigureAwait(false);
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

    /// <summary>一个工具：给客户端的名称、说明与参数格式，以及执行它的方法。</summary>
    private sealed record McpToolDefinition(Tool Tool, Func<McpArguments, CancellationToken, Task<CallToolResult>> Run);

    /// <summary>定义一个工具，参数的 JSON Schema 由 <paramref name="parameters"/> 生成。</summary>
    private static McpToolDefinition McpTool(string name, string title, string description, McpParameter[] parameters, bool readOnly,
        Func<McpArguments, CancellationToken, Task<CallToolResult>> run) => new(new Tool
    {
        Name = name,
        Title = title,
        Description = description,
        InputSchema = JsonDocument.Parse(McpParameter.ObjectSchema(parameters).ToJsonString()).RootElement.Clone(),
        Annotations = new ToolAnnotations
        {
            Title = title, ReadOnlyHint = readOnly, DestructiveHint = !readOnly, IdempotentHint = readOnly,
            OpenWorldHint = false
        }
    }, run);

    private static McpToolDefinition McpTool(string name, string title, string description, McpParameter[] parameters, bool readOnly,
        Func<McpArguments, CancellationToken, CallToolResult> run) =>
        McpTool(name, title, description, parameters, readOnly, (args, token) => Task.FromResult(run(args, token)));
}
