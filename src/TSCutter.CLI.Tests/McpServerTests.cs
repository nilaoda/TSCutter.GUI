using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FFmpeg.AutoGen.Abstractions;
using ModelContextProtocol.Protocol;
using TSCutter.Core.Editing;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Psi;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Media;
using TSCutter.Mcp;
using Xunit;

namespace TSCutter.CLI.Tests;

/// <summary>
/// tscutter mcp：经子进程执行工具的协议往返、各工具的返回内容与参数检查，以及写出的剪辑点或工程经 export 工具导出时与 cut --range 剪同一范围的结果一致。
/// 素材是 tools/prepare-test-media.py --group frameaccurate 生成的文件。
/// </summary>
[Collection(nameof(ConsoleCollection))]
public sealed class McpServerTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"tscutter-mcp-{Guid.NewGuid():N}");

    public McpServerTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // 清理失败不覆盖测试断言。
        }
    }

    /// <summary>
    /// 启动 tscutter mcp 进程走完整的协议往返：工具在子进程中执行，服务的标准输出只有协议消息；
    /// 子进程失败时（这里是找不到 FFmpeg 运行库）作为工具错误返回，并附上它的输出。
    /// </summary>
    [FFmpegMediaFact]
    public async Task ServesToolsOverTheProtocolFromWorkerProcesses()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var server = await McpProcess.StartAsync(cancellation.Token);
        var initialized = await server.RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1" }
        });
        Assert.Equal("tscutter", (string?)initialized["serverInfo"]!["name"]);
        Assert.Contains("write_clip_points", (string?)initialized["instructions"]);
        Assert.Contains("Use only this server's tools", (string?)initialized["instructions"]);
        Assert.Contains("split a longer recording into several calls", (string?)initialized["instructions"]);
        await server.SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" });

        var tools = (await server.RequestAsync("tools/list", new JsonObject()))["tools"]!.AsArray();
        Assert.Equal(["media_info", "contact_sheet", "frames_around", "black_frames", "audio_waveform", "write_clip_points",
                "write_project", "read_project", "export", "list_files"],
            tools.Select(tool => (string?)tool!["name"]));
        Assert.All(tools, tool => Assert.Equal(tools.IndexOf(tool) < 5 || (string?)tool!["name"] is "read_project" or "list_files",
            (bool?)tool!["annotations"]!["readOnlyHint"]));
        // 名字较通用（media_info、export），与其他视频类 MCP 服务并存时靠描述开头认出是 TSCutter 的工具。
        Assert.All(tools, tool => Assert.StartsWith("TSCutter: ", (string?)tool!["description"]));

        var sheet = await server.CallAsync("contact_sheet",
            new JsonObject { ["path"] = FFmpegMediaFactAttribute.Sample, ["count"] = 4, ["tile_width"] = 96 });
        var content = sheet["content"]!.AsArray();
        Assert.Equal("image/jpeg", (string?)content[0]!["mimeType"]);
        var jpeg = Convert.FromBase64String((string)content[0]!["data"]!);
        Assert.Equal([0xff, 0xd8], jpeg[..2]);
        Assert.Contains("4. 00:00:11.978 (11.978633 s, pts ", (string?)content[1]!["text"]);

        var output = Path.Combine(_directory, "clips.tscutpoints");
        var written = await server.CallAsync("write_clip_points", new JsonObject
        {
            ["path"] = FFmpegMediaFactAttribute.Sample, ["output"] = output,
            ["clips"] = new JsonArray(new JsonObject
            {
                ["start"] = 1.5, ["end"] = 4.2, ["name"] = "Episode", ["notes"] = "Title card to the last frame before the break"
            })
        });
        Assert.Null(written["isError"]);
        Assert.Equal("Episode", Assert.Single(CutterProjectFile.LoadClipPoints(output).Clips).Name);
        // 返回中回显每段的名称与备注，不必打开文件就能确认写入的内容。
        var report = (string)written["content"]![0]!["text"]!;
        Assert.Contains("1. Episode: 00:00:01.501", report);
        Assert.Matches(@"\n   Length: 00:00:02\.\d{3} \(2\.\d+ s\)\n", report.ReplaceLineEndings("\n"));
        Assert.Contains("\n   Notes: Title card to the last frame before the break", report.ReplaceLineEndings("\n"));
        // 附上边界核对图：起点、终点各一行，片段外的画面标为 cut，片段内的标为 kept。
        Assert.Contains("Boundary check: 2 row(s), one per boundary", report);
        Assert.Matches(@"Row 1: clip 1 \(Episode\) start: [^;]+ cut; [^;]+ cut; 00:00:01\.501 pts \d+ kept; [^;]+ kept", report);
        Assert.Matches(@"Row 2: clip 1 \(Episode\) end: [^;]+ kept; [^;]+ kept; [^;]+ cut; [^;]+ cut", report);
        Assert.Equal("image/jpeg", (string?)written["content"]![1]!["mimeType"]);

        var failed = await server.CallAsync("media_info", new JsonObject { ["path"] = "relative.ts" });
        Assert.True((bool?)failed["isError"]);
        Assert.Equal("path must be an absolute path.", (string?)failed["content"]![0]!["text"]);

        await server.CloseAsync();
        Assert.Empty(server.Unexpected);

        await using var missing = await McpProcess.StartAsync(cancellation.Token, "--ffmpeg-root", _directory);
        await missing.RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1" }
        });
        var unavailable = await missing.CallAsync("media_info", new JsonObject { ["path"] = FFmpegMediaFactAttribute.Sample });
        Assert.True((bool?)unavailable["isError"]);
        var message = (string)unavailable["content"]![0]!["text"]!;
        Assert.StartsWith($"The tool process exited with code {ExitCodes.FFmpegRuntimeError}. Its last output:", message);
        Assert.Contains(_directory, message);
        await missing.CloseAsync();
        Assert.Empty(missing.Unexpected);
    }

    /// <summary>
    /// 子进程正常退出却没有写出结果时说明没有结果并附上它的输出；调用取消时结束子进程、清理临时文件，并照常传播取消。
    /// </summary>
    [FFmpegMediaFact]
    public async Task WorkerWithoutResultOrCancelledReportsAndCleansUp()
    {
        var arguments = new Dictionary<string, JsonElement>
        {
            ["path"] = JsonSerializer.SerializeToElement(FFmpegMediaFactAttribute.Sample)
        };
        var silent = await McpTools.CallToolInWorkerAsync(new McpWorker(McpProcess.Executable, ["--version"]), "media_info",
            arguments, CancellationToken.None);
        Assert.True(silent.IsError);
        Assert.StartsWith("The tool process returned no result. Its last output:\ntscutter ", Text(silent));

        var pending = Directory.GetFiles(Path.GetTempPath(), "tscutter-mcp-*.json").Length;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => McpTools.CallToolInWorkerAsync(
            new McpWorker(McpProcess.Executable, ["mcp", "--lang", "en-US"]), "contact_sheet", arguments, cancelled.Token));
        Assert.Equal(pending, Directory.GetFiles(Path.GetTempPath(), "tscutter-mcp-*.json").Length);

        // 收到请求后标准输入读到结尾，子进程按取消处理：停止工作、不写结果，以取消的退出码结束。
        var resultPath = Path.Combine(_directory, "result.json");
        var start = new ProcessStartInfo(McpProcess.Executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { "mcp", "--lang", "en-US", "--tool-result", resultPath })
            start.ArgumentList.Add(argument);
        using var worker = Process.Start(start)!;
        var drained = Task.WhenAll(worker.StandardOutput.ReadToEndAsync(), worker.StandardError.ReadToEndAsync());
        var request = new JsonObject
        {
            ["name"] = "contact_sheet",
            ["arguments"] = new JsonObject { ["path"] = FFmpegMediaFactAttribute.Sample, ["count"] = 60, ["tile_width"] = 96 }
        };
        await worker.StandardInput.WriteLineAsync(request.ToJsonString());
        worker.StandardInput.Close();
        await worker.WaitForExitAsync();
        await drained;
        Assert.Equal(ExitCodes.Cancelled, worker.ExitCode);
        Assert.False(File.Exists(resultPath));
    }

    /// <summary>
    /// 子进程报告的进度逐条转给调用方，进度值只增不减：网格图按已解码的画面数（带总数），导出按进度条的阶段与百分比；
    /// 进度行不计入子进程的输出。
    /// </summary>
    [FFmpegMediaFact]
    public async Task WorkerProgressReachesTheCaller()
    {
        LoadFFmpeg();
        var worker = new McpWorker(McpProcess.Executable, ["mcp", "--lang", "en-US"]);
        List<ModelContextProtocol.ProgressNotificationValue> sheet = [];
        var result = await McpTools.CallToolInWorkerAsync(worker, "contact_sheet", Arguments(new
        {
            path = FFmpegMediaFactAttribute.Sample, count = 4, tile_width = 96
        }), CancellationToken.None, value =>
        {
            sheet.Add(value);
            return Task.CompletedTask;
        });
        Assert.True(result.IsError != true, Text(result));
        Assert.NotEmpty(sheet);
        Assert.Equal((100f, "Decoding frames: 100%"), (sheet[^1].Progress, sheet[^1].Message));
        Assert.Equal(sheet.Select(value => value.Progress).Order(), sheet.Select(value => value.Progress));

        var points = Path.Combine(_directory, "progress.tscutpoints");
        Assert.True((await CallAsync("write_clip_points", new
        {
            path = FFmpegMediaFactAttribute.Sample, output = points, clips = new[] { new { start = 1.5, end = 4.2 } }
        })).IsError != true);
        List<ModelContextProtocol.ProgressNotificationValue> export = [];
        var exported = await McpTools.CallToolInWorkerAsync(worker, "export", Arguments(new
        {
            file = points, output = Path.Combine(_directory, "progress.ts")
        }), CancellationToken.None, value =>
        {
            export.Add(value);
            return Task.CompletedTask;
        });
        Assert.True(exported.IsError != true, Text(exported));
        Assert.NotEmpty(export);
        Assert.All(export, value => Assert.StartsWith("[1/1] progress.ts: ", value.Message));
        Assert.Equal(export.Select(value => value.Progress).Order(), export.Select(value => value.Progress));
        Assert.DoesNotContain("\"progress\"", Text(exported));
    }

    private static Dictionary<string, JsonElement> Arguments(object arguments) =>
        JsonSerializer.SerializeToElement(arguments).EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value.Clone());

    /// <summary>作为子进程启动的 tscutter mcp：按行收发 JSON-RPC 消息，并记下标准输出中不是协议消息的行。</summary>
    private sealed class McpProcess : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly CancellationToken _token;
        private readonly Task<string> _error;
        private int _id;

        private McpProcess(Process process, CancellationToken token)
        {
            _process = process;
            _token = token;
            _error = process.StandardError.ReadToEndAsync(token);
        }

        public List<string> Unexpected { get; } = [];

        public static string Executable =>
            Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "tscutter.exe" : "tscutter");

        public static Task<McpProcess> StartAsync(CancellationToken token, params string[] arguments)
        {
            var start = new ProcessStartInfo(Executable)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardInputEncoding = new UTF8Encoding(false)
            };
            foreach (var argument in (string[])["mcp", "--lang", "en-US", .. arguments])
                start.ArgumentList.Add(argument);
            return Task.FromResult(new McpProcess(Process.Start(start)!, token));
        }

        public async Task SendAsync(JsonObject message)
        {
            await _process.StandardInput.WriteLineAsync(message.ToJsonString().AsMemory(), _token);
            await _process.StandardInput.FlushAsync(_token);
        }

        public async Task<JsonNode> RequestAsync(string method, JsonObject parameters)
        {
            var id = ++_id;
            await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters });
            while (await _process.StandardOutput.ReadLineAsync(_token) is { } line)
            {
                JsonNode? message;
                try
                {
                    message = JsonNode.Parse(line);
                }
                catch (JsonException)
                {
                    Unexpected.Add(line);
                    continue;
                }
                if ((int?)message?["id"] == id)
                    return message!["result"] ?? throw new InvalidOperationException(line);
            }
            throw new EndOfStreamException(await _error);
        }

        public Task<JsonNode> CallAsync(string tool, JsonObject arguments) =>
            RequestAsync("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments });

        /// <summary>关闭标准输入后服务退出，标准输出剩下的内容都不应出现。</summary>
        public async Task CloseAsync()
        {
            _process.StandardInput.Close();
            while (await _process.StandardOutput.ReadLineAsync(_token) is { } line)
                if (line.Length > 0)
                    Unexpected.Add(line);
            await _process.WaitForExitAsync(_token);
            Assert.Equal(ExitCodes.Success, _process.ExitCode);
        }

        public async ValueTask DisposeAsync()
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync(CancellationToken.None);
            _process.Dispose();
        }
    }

    [FFmpegMediaFact]
    public async Task MediaInfoListsTheEpgProgrammeOfARecording()
    {
        LoadFFmpeg();
        // 在素材中每隔 100 个包插入一张 EIT 现在节目表（节目号 1），其余内容不变。
        var source = File.ReadAllBytes(FFmpegMediaFactAttribute.Sample);
        var section = PresentSection(1, 7, "Sample Show");
        var copy = Path.Combine(_directory, "epg.ts");
        using (var output = File.Create(copy))
        {
            for (var offset = 0; offset < source.Length; offset += 188)
            {
                if (offset / 188 % 100 == 0)
                    output.Write(EitPacket(section));
                output.Write(source, offset, Math.Min(188, source.Length - offset));
            }
        }

        var info = JsonNode.Parse(Text(await CallAsync("media_info", new { path = copy })))!;
        var programme = Assert.Single(info["epg"]!.AsArray())!;
        Assert.Equal("Sample Show", (string?)programme["title"]);
        Assert.Equal(0, (double)programme["epg_start_seconds"]!);
        Assert.True((bool)programme["on_air_when_recording_started"]!);
        Assert.True((bool)programme["on_air_when_recording_ended"]!);
        Assert.Contains("tens of minutes", (string?)info["epg_note"]);
        Assert.Equal("Service01", (string?)info["channel"]);
    }

    [Fact]
    public void TileLabelsDarkenOnlyTheirCornerAndAreSkippedWhenTheyDoNotFit()
    {
        const int width = 300, height = 60, stride = width * 4;
        var pixels = Enumerable.Repeat((byte)0x80, stride * height).ToArray();
        Assert.True(ContactSheet.DrawLabel(pixels, stride, 0, 0, width, height, "12 00:18:14.000"));
        // 宽于 240 像素的画面字形放大一倍：15 个字符的标签宽 (15×6−1+4)×2 = 186、高 (7+4)×2 = 22 像素。
        Assert.Contains((byte)0xff, pixels[..(stride * 22)]);
        Assert.All(Enumerable.Range(0, height).SelectMany(row => Enumerable.Range(0, width).Select(column => (row, column)))
                .Where(point => point.row >= 22 || point.column >= 186),
            point => Assert.Equal(0x80, pixels[point.row * stride + point.column * 4]));

        var narrow = Enumerable.Repeat((byte)0x80, 60 * 4 * 20).ToArray();
        Assert.False(ContactSheet.DrawLabel(narrow, 60 * 4, 0, 0, 60, 20, "12 00:18:14.000"));
        Assert.All(narrow, value => Assert.Equal(0x80, value));
    }

    [Fact]
    public void BordersAreDrawnInsideTheirCell()
    {
        const int width = 160, height = 90, stride = 200 * 4, left = 20, top = 5;
        var pixels = Enumerable.Repeat((byte)0x80, stride * 100).ToArray();
        ContactSheet.DrawBorder(pixels, stride, left, top, width, height, kept: true);
        byte[] At(int row, int column) => pixels[((top + row) * stride + (left + column) * 4)..((top + row) * stride + (left + column) * 4 + 3)];
        // 边框粗 max(3, 90/30) = 3 像素，在格子内侧；BGRA 的绿色为 (0, 200, 0)。
        Assert.Equal([0x00, 0xc8, 0x00], At(0, 0));
        Assert.Equal([0x00, 0xc8, 0x00], At(height - 3, width / 2));
        Assert.Equal([0x80, 0x80, 0x80], At(3, 3));
        Assert.Equal([0x80, 0x80, 0x80], At(height / 2, width / 2));
        Assert.Equal(0x80, pixels[top * stride + (left - 1) * 4]);
        ContactSheet.DrawBorder(pixels, stride, left, top, width, height, kept: false);
        Assert.Equal([0x00, 0x00, 0xdc], At(height / 2, width - 1));
    }

    [FFmpegMediaFact]
    public void KeptSecondsCountBothEndFramesAndRunToTheLastFrame()
    {
        LoadFFmpeg();
        using var index = MediaClipIndex.Open(FFmpegMediaFactAttribute.Sample);
        var frames = new List<ClipFrame> { index.FrameAtOrAfter(index.OriginPts)!.Value };
        while (frames.Count < 10)
            frames.Add(index.FrameAtOrAfter(frames[^1].Pts + 1)!.Value);
        var step = frames[1].Pts - frames[0].Pts;
        // 第 1 帧到第 10 帧：起止两帧都保留，时长是 10 帧，到第 10 帧显示结束。
        var length = McpTools.KeptSeconds(index, new ClipPointResult(0, 0, frames[0].Pts, frames[^1].Pts))!.Value;
        Assert.Equal(10 * step * index.TimeBase.num / (double)index.TimeBase.den, length, 9);
        // 到文件结尾的片段算到最后一帧，时长与整段视频相差不到两帧。
        var whole = McpTools.KeptSeconds(index, new ClipPointResult(0, null, frames[0].Pts, null))!.Value;
        Assert.InRange(whole, index.Duration - 2 * step * index.TimeBase.num / (double)index.TimeBase.den,
            index.Duration + 2 * step * index.TimeBase.num / (double)index.TimeBase.den);
    }

    [FFmpegMediaFact]
    public void ByteCutBoundaryRowsFollowWhereFramesAreStored()
    {
        LoadFFmpeg();
        using var index = MediaClipIndex.Open(FFmpegMediaFactAttribute.Sample);
        var frames = new List<ClipFrame> { index.FrameAtOrAfter(index.OriginPts)!.Value };
        while (frames.Count < 40)
            frames.Add(index.FrameAtOrAfter(frames[^1].Pts + 1)!.Value);
        var start = frames[10];
        var end = frames[30];
        // 字节范围止于终点帧自己的包：按字节剪辑时终点帧不在范围内，即使按显示顺序它是保留的最后一帧。
        var rows = McpTools.BoundaryRows(index, [new ClipPointResult(0, 0, start.Pts, end.Pts)],
            [new McpTools.ByteRange(start.Position, end.Position)]);
        Assert.Equal(2, rows.Count);
        foreach (var row in rows)
            Assert.All(row.Frames.Select((frame, i) => (frame!.Value, row.Borders[i])), cell =>
                Assert.Equal(cell.Value.Position >= start.Position && cell.Value.Position < end.Position ? TileBorder.Kept : TileBorder.Removed,
                    cell.Item2));
        Assert.Equal(TileBorder.Removed, rows[1].Borders[1]);
        // 没有字节范围时按显示顺序：终点帧保留。
        Assert.Equal(TileBorder.Kept,
            McpTools.BoundaryRows(index, [new ClipPointResult(0, 0, start.Pts, end.Pts)])[1].Borders[1]);
    }

    [FFmpegMediaFact]
    public void BoundaryRowsLeaveCellsEmptyBeyondTheEndsOfTheVideo()
    {
        LoadFFmpeg();
        using var index = MediaClipIndex.Open(FFmpegMediaFactAttribute.Sample);
        var first = index.FrameAtOrAfter(index.OriginPts)!.Value;
        var rows = McpTools.BoundaryRows(index, [new ClipPointResult(0, null, first.Pts, null)]);
        // 从第一帧开始、到文件结尾的片段只有起点一行，起点之前没有画面的两格留空。
        var row = Assert.Single(rows);
        Assert.True(row.Start);
        Assert.Equal([null, null], row.Frames[..2]);
        Assert.Equal(first.Pts, row.Frames[2]!.Value.Pts);
        Assert.True(row.Frames[3]!.Value.Pts > first.Pts);
        Assert.Equal([TileBorder.Removed, TileBorder.Removed, TileBorder.Kept, TileBorder.Kept], row.Borders);
    }

    [Fact]
    public void MissingTilesAreCrossedOutWithinTheirCell()
    {
        const int width = 160, height = 90, stride = 200 * 4, left = 20, top = 5;
        var pixels = Enumerable.Repeat((byte)0x80, stride * 100).ToArray();
        ContactSheet.DrawMissing(pixels, stride, left, top, width, height);
        byte At(int row, int column) => pixels[(top + row) * stride + (left + column) * 4];
        // 叉的中心与四角是浅灰，两条对角线之间是深灰底，都不同于黑场；格子以外不变。
        Assert.Equal(0xa0, At(height / 2, width / 2));
        Assert.Equal(0xa0, At(0, 0));
        Assert.Equal(0xa0, At(height - 1, width - 1));
        Assert.Equal(0xa0, At(0, width - 1));
        Assert.Equal(0x30, At(height / 2, 10));
        Assert.Equal(0x30, At(5, width / 2));
        Assert.All(Enumerable.Range(0, 100).SelectMany(row => Enumerable.Range(0, 200).Select(column => (row, column)))
                .Where(point => point.row < top || point.row >= top + height || point.column < left || point.column >= left + width),
            point => Assert.Equal(0x80, pixels[point.row * stride + point.column * 4]));
    }

    /// <summary>
    /// 黑场判断：全黑、很暗的画面以及黑底上的小台标都算黑场；看得出内容的较暗画面、亮的像素超过约 2% 都不算。
    /// </summary>
    [FFmpegMediaFact]
    public void BlackFramesAllowASmallLogoButNotVisibleContent()
    {
        LoadFFmpeg();
        Assert.True(IsBlack(0, 0));
        Assert.True(IsBlack(30, 0));
        Assert.True(IsBlack(0, 1));
        Assert.False(IsBlack(0, 4));
        Assert.False(IsBlack(80, 0));

        // 100×50 的 BGRA 画面：底色为灰度 level，前 percent% 的像素为白色。
        static unsafe bool IsBlack(byte level, int percent)
        {
            using var frame = Frame.CreateVideo(100, 50, AVPixelFormat.AV_PIX_FMT_BGRA);
            var stride = frame.Linesize[0];
            var pixels = new Span<byte>(frame.Data[0], stride * 50);
            var white = 100 * 50 * percent / 100;
            for (var i = 0; i < 100 * 50; i++)
                pixels.Slice(i / 100 * stride + i % 100 * 4, 4).Fill(i < white ? (byte)0xff : level);
            return ContactSheet.IsBlack(frame);
        }
    }

    /// <summary>
    /// 几乎全黑的画面中：全黑、噪声和台标不算有画面，成片的微亮像素算；提亮后微亮处看得出来，纯黑仍是纯黑。
    /// </summary>
    [FFmpegMediaFact]
    public unsafe void DarkScenesAreToldFromBlackFramesAndBrightened()
    {
        LoadFFmpeg();
        Assert.False(HasFaintPicture(0, 0, 0));
        Assert.False(HasFaintPicture(6, 0, 0));
        Assert.False(HasFaintPicture(0, 0xff, 2));
        Assert.True(HasFaintPicture(0, 20, 5));
        Assert.True(HasFaintPicture(20, 0, 0));

        using var frame = Create(0, 20, 5);
        ContactSheet.Brighten(frame);
        var stride = frame.Linesize[0];
        var brightened = new Span<byte>(frame.Data[0], stride * 50);
        Assert.InRange(brightened[0], 75, 85);
        Assert.Equal(0, brightened[49 * stride + 99 * 4]);

        static bool HasFaintPicture(byte level, byte content, int percent)
        {
            using var frame = Create(level, content, percent);
            Assert.True(ContactSheet.IsBlack(frame));
            return ContactSheet.HasFaintPicture(frame);
        }

        // 100×50 的 BGRA 画面：底色为灰度 level，前 percent% 的像素为灰度 content。
        static Frame Create(byte level, byte content, int percent)
        {
            var created = Frame.CreateVideo(100, 50, AVPixelFormat.AV_PIX_FMT_BGRA);
            var line = created.Linesize[0];
            var pixels = new Span<byte>(created.Data[0], line * 50);
            for (var i = 0; i < 100 * 50; i++)
                pixels.Slice(i / 100 * line + i % 100 * 4, 4).Fill(i < 100 * 50 * percent / 100 ? content : level);
            return created;
        }
    }

    /// <summary>
    /// 网格图按间隔取样：从起点每隔固定秒数取一张，直到终点；几乎全黑的画面标为黑场。素材 2–3 秒全黑（右上角有小台标），
    /// 前后各有淡出、淡入，淡变中看得出内容的画面和正常画面都不标。
    /// </summary>
    [FFmpegMediaFact]
    public async Task ContactSheetsSampleByIntervalAndMarkBlackFrames()
    {
        LoadFFmpeg();
        var text = Text(await CallAsync("contact_sheet",
            new { path = Fixture("black-break.ts"), start = 1, end = 4, interval = 0.2, tile_width = 96 })).ReplaceLineEndings("\n");
        Assert.StartsWith("16 tile(s) of ", text);
        var tiles = Regex.Matches(text, @"^(\d+)\. \d\d:\d\d:\d\d\.\d{3} \(([\d.]+) s, pts -?\d+(.*)\)$", RegexOptions.Multiline)
            .Select(match => (Seconds: double.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
                Black: match.Groups[3].Value.Contains(", black")))
            .ToArray();
        Assert.Equal(16, tiles.Length);
        Assert.Equal(1, tiles[0].Seconds, 3);
        Assert.Equal(4, tiles[^1].Seconds, 3);
        Assert.All(tiles.Where(tile => tile.Seconds is > 2.1 and < 2.9), tile => Assert.True(tile.Black, $"{tile.Seconds}"));
        Assert.All(tiles.Where(tile => tile.Seconds is < 1.5 or > 3.5), tile => Assert.False(tile.Black, $"{tile.Seconds}"));
        // 真正的黑场不标成隐约有画面；有黑场时说明这些格子提亮过，没有时不说明。
        Assert.Matches(@"\(2\.6 s, pts \d+(, keyframe)?, black\)", text);
        Assert.Contains("drawn brightened", text);
        Assert.DoesNotContain("drawn brightened", Text(await CallAsync("contact_sheet",
            new { path = Fixture("black-break.ts"), start = 4, end = 5, count = 4 })));
    }

    [FFmpegMediaFact]
    public async Task BlackFramesListEveryBlackStretchWithTheFramesAroundIt()
    {
        LoadFFmpeg();
        var text = Text(await CallAsync("black_frames", new { path = Fixture("black-break.ts") })).ReplaceLineEndings("\n");
        Assert.Matches(@"^Scanned 1\d\d frames from 00:00:00\.000 to 00:00:06\.\d{3}: 1 stretch\(es\) of black frames", text);
        var stretch = Regex.Match(text,
            @"^1\. \S+ \(([\d.]+) s, pts (\d+)\) - \S+ \(([\d.]+) s, pts \d+\), (\d+) frame\(s\), (?:plain black|faint picture in \d of \d+ frames); " +
            @"last frame before \S+ \(([\d.]+) s, pts \d+\); first frame after \S+ \(([\d.]+) s, pts \d+\)$",
            RegexOptions.Multiline);
        Assert.True(stretch.Success, text);
        double Seconds(int group) => double.Parse(stretch.Groups[group].Value, CultureInfo.InvariantCulture);
        // 淡出在 2 秒处结束、淡入从 3 秒起，黑场两端各可能带上一两帧几乎全黑的淡入淡出画面。
        Assert.InRange(Seconds(1), 1.85, 2.05);
        Assert.InRange(Seconds(3), 2.95, 3.15);
        Assert.Equal((int)Math.Round((Seconds(3) - Seconds(1)) * 25) + 1, int.Parse(stretch.Groups[4].Value, CultureInfo.InvariantCulture));
        Assert.Equal(Seconds(1) - 0.04, Seconds(5), 3);
        Assert.Equal(Seconds(3) + 0.04, Seconds(6), 3);

        // 范围从黑场中间开始时，第一段黑场前面没有扫描过的画面。
        var inside = Text(await CallAsync("black_frames", new { path = Fixture("black-break.ts"), start = 2.5, end = 4 }));
        Assert.Contains("starts at the beginning of the range; first frame after", inside);
        var none = Text(await CallAsync("black_frames", new { path = Fixture("black-break.ts"), start = 4 }));
        Assert.Contains(": 0 stretch(es) of black frames", none);
        Assert.DoesNotContain("frames_around", none);

        // 只列不短于 min_frames 的黑场，并说明略去了几段。
        var longer = Text(await CallAsync("black_frames", new { path = Fixture("black-break.ts"), min_frames = 10 }));
        Assert.Contains(": 1 stretch(es) of at least 10 black frames (0 shorter one(s) left out).", longer);
        Assert.Contains("either end", longer);
        Assert.Contains("a dark scene that still shows more of the picture is not listed", longer);
        var tooLong = Text(await CallAsync("black_frames", new { path = Fixture("black-break.ts"), min_frames = 250 }));
        Assert.Contains(": 0 stretch(es) of at least 250 black frames (1 shorter one(s) left out).", tooLong);
    }

    [Fact]
    public void BlackStretchesJoinConsecutiveBlackFrames()
    {
        Assert.Equal(
            [new McpTools.BlackStretch(1, 1, 1, null, 2), new McpTools.BlackStretch(3, 4, 2, 2, 5), new McpTools.BlackStretch(6, 6, 1, 5, null)],
            McpTools.BlackStretches([new(1, true), new(2, false), new(3, true), new(4, true), new(5, false), new(6, true)]));
        Assert.Empty(McpTools.BlackStretches([new(1, false), new(2, false)]));
        Assert.Equal([new McpTools.BlackStretch(1, 3, 3, null, 4, FaintFrames: 2)],
            McpTools.BlackStretches([new(1, true, true), new(2, true), new(3, true, true), new(4, false)]));
    }

    [Fact]
    public void FramesThatCannotBeDecodedAreSkippedButOtherErrorsAreNot()
    {
        Assert.Null(McpTools.TryCapture(() => throw new InvalidDataException("The frame at PTS 1 could not be decoded.")));
        Assert.Null(McpTools.TryCapture(() => throw new FFmpegException("Invalid data found when processing input", -1094995529)));
        Assert.Throws<McpToolException>(() => McpTools.TryCapture(() => throw new McpToolException("too many frames")));
        Assert.Throws<OperationCanceledException>(() => McpTools.TryCapture(() => throw new OperationCanceledException()));
    }

    [Fact]
    public void OnlyAnUndecodableLastFrameIsDescribedAsTheUsualIncompleteEnding()
    {
        var ending = McpTools.UndecodableNote(1, onlyLastFrame: true);
        Assert.Contains("last frame of the recording", ending);
        Assert.DoesNotContain("may be damaged", ending);
        var damaged = McpTools.UndecodableNote(2, onlyLastFrame: false);
        Assert.StartsWith("2 frame(s) could not be decoded", damaged);
        Assert.Contains("may be damaged", damaged);
    }

    /// <summary>负载为 pointer_field 加一张 EIT 现在/下一个节目表、其余填 0xFF 的 TS 包（PID 0x0012）。</summary>
    private static byte[] EitPacket(byte[] section)
    {
        var packet = new byte[188];
        Array.Fill(packet, (byte)0xFF);
        (packet[0], packet[1], packet[2], packet[3]) = (0x47, 0x40, 0x12, 0x10);
        packet[4] = 0;
        section.CopyTo(packet, 5);
        return packet;
    }

    /// <summary>只含现在节目的 EIT 现在/下一个节目表（2021-09-21 06:45 UTC 起，45 分钟）。</summary>
    private static byte[] PresentSection(int serviceId, int eventId, string title)
    {
        var name = Encoding.ASCII.GetBytes(title);
        byte[] descriptor = [0x4D, (byte)(5 + name.Length), (byte)'e', (byte)'n', (byte)'g', (byte)name.Length, .. name, 0];
        byte[] header = [0x4E, 0, 0, (byte)(serviceId >> 8), (byte)serviceId, 0xC1, 0, 1, 0, 1, 0, 1, 1, 0x4E];
        // MJD 59478 = 2021-09-21。
        byte[] eventData = [(byte)(eventId >> 8), (byte)eventId, 0xE8, 0x56, 0x06, 0x45, 0x00, 0x00, 0x45, 0x00,
            (byte)(0x80 | (descriptor.Length >> 8)), (byte)descriptor.Length];
        byte[] section = [.. header, .. eventData, .. descriptor, 0, 0, 0, 0];
        var length = section.Length - 3;
        section[1] = (byte)(0xF0 | (length >> 8));
        section[2] = (byte)length;
        TsPsiSectionBuilder.WriteCrc(section);
        return section;
    }

    /// <summary>
    /// 运行库没有解码器的视频与音轨：媒体信息标出不能解码，看画面的工具和写出片段说明没有解码器，与桌面端打不开这类视频相同；
    /// 波形工具说明该音轨不能解码。节目表把视频标为 JPEG XS、音频标为 AV3A，运行库都没有对应的解码器。
    /// </summary>
    [FFmpegMediaFact]
    public async Task ReportsTracksWithoutDecoder()
    {
        LoadFFmpeg();
        var data = File.ReadAllBytes(FFmpegMediaFactAttribute.Sample);
        var video = new TsPsiSectionBuilder.PmtStream(0x100, new TsStreamDefinition { StreamType = 0x32 });
        var audio = new TsPsiSectionBuilder.PmtStream(FFmpegMediaFactAttribute.AudioPid,
            new TsStreamDefinition { StreamType = 0x06, Descriptors = [0x05, 0x04, (byte)'a', (byte)'v', (byte)'3', (byte)'a'] });
        var section = TsPsiSectionBuilder.BuildPmt(1, 1, 0x100, [], [video, audio]);
        var path = Path.Combine(_directory, "undecodable.ts");
        using (var output = File.Create(path))
        {
            for (var offset = 0; offset < data.Length; offset += 188)
            {
                var packet = data.AsSpan(offset, 188);
                if ((((packet[1] & 0x1F) << 8) | packet[2]) != 0x1000)
                {
                    output.Write(packet);
                    continue;
                }
                var rewritten = new byte[188];
                Array.Fill(rewritten, (byte)0xFF);
                packet[..3].CopyTo(rewritten);
                rewritten[3] = (byte)(0x10 | (packet[3] & 0x0F));
                rewritten[4] = 0;
                section.CopyTo(rewritten, 5);
                output.Write(rewritten);
            }
        }

        var info = JsonNode.Parse(Text(await CallAsync("media_info", new { path })))!;
        Assert.False((bool?)info["video"]!["decodable"]);
        Assert.Contains("TSCutter has no decoder for this video", (string?)info["video_note"]);
        var track = Assert.Single(info["audio"]!.AsArray())!;
        Assert.Equal("AV3A", (string?)track["codec"]);
        Assert.False((bool?)track["decodable"]);

        foreach (var (tool, arguments) in new (string, object)[]
                 {
                     ("contact_sheet", new { path, count = 4 }),
                     ("frames_around", new { path, time = 2 }),
                     ("black_frames", new { path }),
                     ("write_project", new { path, output = Path.Combine(_directory, "undecodable.tscut"), clips = new[] { new { start = 1, end = 3 } } })
                 })
        {
            var result = await CallAsync(tool, arguments);
            Assert.True(result.IsError);
            Assert.StartsWith("TSCutter has no decoder for ", Text(result));
        }
        Assert.False(File.Exists(Path.Combine(_directory, "undecodable.tscut")));

        var waveform = await CallAsync("audio_waveform", new { path });
        Assert.True(waveform.IsError);
        Assert.Equal("TSCutter has no decoder for audio track 1 (AV3A); media_info marks the tracks that can be decoded.", Text(waveform));
    }

    [FFmpegMediaFact]
    public async Task ReportsPrecisionAndListsFrames()
    {
        LoadFFmpeg();
        var info = JsonNode.Parse(Text(await CallAsync("media_info", new { path = FFmpegMediaFactAttribute.Sample })))!;
        Assert.Equal("frame", (string?)info["cut_precision"]);
        Assert.Equal("1/90000", (string?)info["pts_time_base"]);
        var origin = (long)info["first_frame_pts"]!;
        Assert.Equal(1.001, (double?)info["average_keyframe_interval_seconds"]);
        Assert.Null(info["cut_precision_note"]);
        Assert.Equal("Service01", (string?)info["channel"]);
        Assert.Null(info["epg"]);
        var audio = Assert.Single(info["audio"]!.AsArray())!;
        Assert.Equal(1, (int?)audio["track"]);
        Assert.Equal(FFmpegMediaFactAttribute.AudioPid, (int?)audio["pid"]);
        Assert.Equal("AAC", (string?)audio["codec"]);
        Assert.True((bool?)info["video"]!["decodable"]);
        Assert.True((bool?)audio["decodable"]);
        Assert.Null(info["video_note"]);

        // 非 ASCII 路径原样出现在文本中，回传后仍指向同一文件。
        var copy = Path.Combine(_directory, "剪辑 素材.ts");
        File.Copy(FFmpegMediaFactAttribute.Sample, copy);
        var text = Text(await CallAsync("media_info", new { path = copy }));
        Assert.Contains("剪辑 素材.ts", text);
        Assert.Equal(copy, (string?)JsonNode.Parse(text)!["path"]);

        // 29.97 帧/秒：列出的秒数精确到微秒，并列出每一帧的 PTS（90 kHz，相对原点的刻度与秒数一致）。
        var around = Text(await CallAsync("frames_around",
            new { path = FFmpegMediaFactAttribute.Sample, time = 2, before = 2, after = 2, tile_width = 96 }));
        Assert.Contains("Showing consecutive frames.", around);
        Assert.Contains("each tile shows its number and time in its top-left corner", around);
        Assert.Contains($"1. 00:00:01.935 (1.935267 s, pts {origin + 174174})", around);
        Assert.Contains($"3. 00:00:02.002 (2.002 s, pts {origin + 180180}, keyframe, requested time)", around);
        Assert.Contains($"5. 00:00:02.068 (2.068733 s, pts {origin + 186186})", around);
    }

    /// <summary>传回工具列出的 PTS 时精确选中那一帧：frames_around 以它为中心，剪辑点的起止落在这些画面上。</summary>
    [FFmpegMediaFact]
    public async Task ListedPtsSelectExactlyThoseFrames()
    {
        LoadFFmpeg();
        var sample = FFmpegMediaFactAttribute.Sample;
        var pts = Pts(Text(await CallAsync("frames_around", new { path = sample, time = 5, before = 2, after = 2, tile_width = 96 })));
        Assert.Equal(5, pts.Length);

        var centered = Text(await CallAsync("frames_around", new { path = sample, pts = pts[1], before = 0, after = 0, tile_width = 96 }));
        Assert.Contains($"pts {pts[1]}, requested time", centered);

        var output = Path.Combine(_directory, "pts.tscutpoints");
        var written = Text(await CallAsync("write_clip_points", new
        {
            path = sample, output, clips = new[] { new { start_pts = pts[1], end_pts = pts[3] } }
        }));
        Assert.Contains($"pts {pts[1]}) - ", written);
        Assert.Contains($"pts {pts[3]})", written);
        var clip = Assert.Single(CutterProjectFile.LoadClipPoints(output).Clips);
        // 起点与终点的画面都保留，与桌面端的入点、出点相同。
        Assert.Equal((pts[1], pts[3]), (clip.StartPts, clip.EndPts));

        // 起止可以是同一帧；按时间给出的终点取不晚于该时刻的最后一帧，起点取不早于该时刻的第一帧。
        var origin = (long)JsonNode.Parse(Text(await CallAsync("media_info", new { path = sample })))!["first_frame_pts"]!;
        double Between(long earlier, long later) => ((earlier + later) / 2.0 - origin) / 90_000;
        var single = Path.Combine(_directory, "single.tscutpoints");
        var times = Path.Combine(_directory, "times.tscutpoints");
        Assert.True((await CallAsync("write_clip_points", new
        {
            path = sample, output = single, clips = new[] { new { start_pts = pts[2], end_pts = pts[2] } }
        })).IsError != true);
        Assert.True((await CallAsync("write_clip_points", new
        {
            path = sample, output = times, clips = new[] { new { start = Between(pts[0], pts[1]), end = Between(pts[3], pts[4]) } }
        })).IsError != true);
        var one = Assert.Single(CutterProjectFile.LoadClipPoints(single).Clips);
        Assert.Equal((pts[2], pts[2]), (one.StartPts, one.EndPts));
        var byTime = Assert.Single(CutterProjectFile.LoadClipPoints(times).Clips);
        Assert.Equal((pts[1], pts[3]), (byTime.StartPts, byTime.EndPts));

        // 网格图标签把时间截断到毫秒：照标签填写的终点仍选中那一帧。
        var labelled = Path.Combine(_directory, "label.tscutpoints");
        var label = Math.Floor((pts[3] - origin) / 90.0) / 1000;
        Assert.True((await CallAsync("write_clip_points", new
        {
            path = sample, output = labelled, clips = new[] { new { start_pts = pts[1], end = (object)label } }
        })).IsError != true);
        Assert.Equal(pts[3], Assert.Single(CutterProjectFile.LoadClipPoints(labelled).Clips).EndPts);

        // 关键帧剪辑同样按 PTS 选取：起点退到不晚于它的关键帧。
        var keyframes = Path.Combine(_directory, "pts-key.tscutpoints");
        Assert.True((await CallAsync("write_clip_points", new
        {
            path = sample, output = keyframes, precision = "keyframe", clips = new[] { new { start_pts = pts[1] } }
        })).IsError != true);
        var keyClip = Assert.Single(CutterProjectFile.LoadClipPoints(keyframes).Clips);
        Assert.True(keyClip.StartPts <= pts[1]);
    }

    private static long[] Pts(string text) =>
        Regex.Matches(text, @"pts (-?\d+)").Select(match => long.Parse(match.Groups[1].Value)).ToArray();

    /// <summary>
    /// 网格图不超过像素预算（长边 1568、28 像素块不超过 1568 块）：画面多时自动缩小格子，格宽不超过请求值也不放大画面，
    /// 未指定列数时选格子最大的列数；实在太小时报错，提示减少画面或分段。
    /// </summary>
    [Theory]
    [InlineData(24, null, 320, 1920, 1080)]
    [InlineData(60, null, 480, 3840, 2160)]
    [InlineData(60, 10, 480, 1920, 1080)]
    [InlineData(25, null, 480, 720, 576)]
    [InlineData(12, null, 320, 1080, 1920)]
    [InlineData(4, null, 480, 320, 180)]
    [InlineData(1, null, 480, 3840, 2160)]
    [InlineData(1, null, 960, 1920, 1080)]
    [InlineData(4, null, 960, 3840, 2160)]
    public void SheetLayoutsStayWithinTheImageBudget(int count, int? columns, int preferred, int width, int height)
    {
        var layout = Assert.NotNull(McpTools.PlanSheet(count, columns, preferred, width, height));
        var (sheetWidth, sheetHeight) = ContactSheet.Size(count, layout.Columns, layout.TileWidth, layout.TileHeight);
        Assert.True(sheetWidth <= 1568 && sheetHeight <= 1568, $"{sheetWidth}x{sheetHeight}");
        Assert.True((sheetWidth + 27) / 28 * ((sheetHeight + 27) / 28) <= 1568, $"{sheetWidth}x{sheetHeight}");
        Assert.True(layout.TileWidth <= Math.Min(preferred, width));
        Assert.Equal(columns ?? layout.Columns, layout.Columns);
        // 未指定列数时，任何列数都放不下更宽一个像素的格子。
        if (columns is null && layout.TileWidth < Math.Min(preferred, width))
            for (var candidate = 1; candidate <= Math.Min(count, 10); candidate++)
            {
                var wider = layout.TileWidth + 1;
                var (w, h) = ContactSheet.Size(count, candidate, wider, (int)Math.Round(wider * height / (double)width));
                Assert.False(w <= 1568 && h <= 1568 && (w + 27) / 28 * ((h + 27) / 28) <= 1568, $"{candidate} columns fit {wider}");
            }
        Assert.Null(McpTools.PlanSheet(60, 1, 480, 1920, 1080));
        // 格子一样大时取列数多的：10 个 320×180 的格子排成每行 4 个，而不是每行 2 个。
        Assert.Equal(new McpTools.SheetLayout(4, 320, 180), McpTools.PlanSheet(10, null, 320, 1920, 1080));
        // 单张画面可以放大到 960 像素宽，看清角标、台标等小字。
        Assert.Equal(new McpTools.SheetLayout(1, 960, 540), McpTools.PlanSheet(1, null, 960, 1920, 1080));
    }

    [FFmpegMediaFact]
    public async Task LargeContactSheetsShrinkTheirTiles()
    {
        LoadFFmpeg();
        var result = await CallAsync("contact_sheet",
            new { path = FFmpegMediaFactAttribute.Sample, count = 60, tile_width = 480, columns = 10 });
        var (width, height) = JpegSize(
            result.Content.OfType<ImageContentBlock>().Single().DecodedData.ToArray());
        Assert.True(width <= 1568 && height <= 1568 && (width + 27) / 28 * ((height + 27) / 28) <= 1568, $"{width}x{height}");
        Assert.Matches(@"^60 tile\(s\) of \d+x\d+ px, 10 per row,", Text(result));

        var refused = await CallAsync("contact_sheet", new { path = FFmpegMediaFactAttribute.Sample, count = 60, columns = 1 });
        Assert.True(refused.IsError);
        Assert.Contains("request fewer frames or split the time range", Text(refused));
    }

    /// <summary>JPEG 帧头（SOF0/SOF2）中的宽高。</summary>
    private static (int Width, int Height) JpegSize(byte[] jpeg)
    {
        for (var offset = 2; offset + 9 < jpeg.Length;)
        {
            var marker = jpeg[offset + 1];
            var length = jpeg[offset + 2] << 8 | jpeg[offset + 3];
            if (marker is 0xC0 or 0xC2)
                return (jpeg[offset + 7] << 8 | jpeg[offset + 8], jpeg[offset + 5] << 8 | jpeg[offset + 6]);
            offset += 2 + length;
        }
        throw new InvalidDataException("No JPEG frame header.");
    }

    /// <summary>不能逐帧剪辑的素材：说明只能在关键帧剪，边界附近默认只列关键帧，写出时默认按关键帧剪辑。</summary>
    [FFmpegMediaFact]
    public async Task KeyFrameOnlyFilesSayCutsSnapToKeyFrames()
    {
        LoadFFmpeg();
        var source = Fixture("h264-444.mp4");
        var info = JsonNode.Parse(Text(await CallAsync("media_info", new { path = source })))!;
        Assert.Equal("keyframe", (string?)info["cut_precision"]);
        Assert.Contains("do not try to locate exact frames", (string?)info["cut_precision_note"]);

        var around = Text(await CallAsync("frames_around", new { path = source, time = 1, before = 1, after = 1, tile_width = 96 }));
        Assert.Contains("Showing keyframes only", around);
        Assert.Equal(3, around.Split('\n').Count(line => line.Contains(", keyframe")));

        var output = Path.Combine(_directory, "keyframes.tscutpoints");
        var written = Text(await CallAsync("write_clip_points",
            new { path = source, output, clips = new[] { new { start = 0.5, end = 1.5 } } }));
        Assert.Contains("with keyframe precision", written);
        var file = CutterProjectFile.LoadClipPoints(output);
        Assert.Equal(ClipCutMode.KeyFrame, file.CutMode);
        Assert.True(file.TimeBasedSource);
        Assert.True(Assert.Single(file.Clips).NeedsBoundaryReview);

        var refused = await CallAsync("write_clip_points",
            new { path = source, output = Path.Combine(_directory, "frame.tscutpoints"), precision = "frame",
                clips = new[] { new { start = 1.5 } } });
        Assert.True(refused.IsError);
        Assert.Contains("use keyframe precision", Text(refused));
    }

    /// <summary>
    /// 写出的剪辑点与工程经 export 工具导出，都与 cut --range 剪同一范围的输出逐字节相同；
    /// 导出结果列出输出文件与保留的范围，片段待核对的告警随结果返回。
    /// </summary>
    [FFmpegMediaFact]
    public async Task ClipPointsAndProjectsExportLikeTheSameCutRange()
    {
        LoadFFmpeg();
        foreach (var frameAccurate in new[] { false, true })
        {
            var fromRange = Path.Combine(_directory, $"range-{frameAccurate}.ts");
            Assert.Equal(ExitCodes.Success, await RunAsync(["cut", FFmpegMediaFactAttribute.Sample, "--range", "1.5:4.2", "-o", fromRange,
                .. frameAccurate ? new[] { "--frame-accurate" } : []]));
            var range = File.ReadAllBytes(fromRange);
            foreach (var (tool, extension) in new[] { ("write_clip_points", ".tscutpoints"), ("write_project", ".tscut") })
            {
                var file = Path.Combine(_directory, $"clips-{frameAccurate}{extension}");
                var written = await CallAsync(tool, new
                {
                    path = FFmpegMediaFactAttribute.Sample, output = file, precision = frameAccurate ? "frame" : "keyframe",
                    clips = new[] { new { start = 1.5, end = 4.2, name = "Episode" } }
                });
                Assert.True(written.IsError != true, Text(written));
                var output = Path.Combine(_directory, $"export-{frameAccurate}{extension}.ts");
                var exported = await CallAsync("export", new { file, output });
                var report = Text(exported);
                Assert.True(exported.IsError != true, report);
                Assert.StartsWith($"Exported to {output}.", report);
                var json = JsonNode.Parse(report[report.IndexOf('{')..])!;
                Assert.Equal(output, (string?)json["output"]);
                Assert.Equal(new FileInfo(output).Length, (long?)json["output_bytes"]);
                if (extension == ".tscut")
                    Assert.Contains("exported clips have boundaries that were placed by time and not yet checked", report);

                Assert.True(range.AsSpan().SequenceEqual(File.ReadAllBytes(output)), $"{extension}, frame-accurate: {frameAccurate}");
            }
        }
    }

    /// <summary>
    /// audio_delay_ms：导出时指定或存入工程，都与 cut --audio-delay-ms 剪同一范围的输出逐字节相同；导出时指定的值优先于工程中保存的。
    /// audio_delay_enabled 与桌面端的勾选框相同，关闭时数值仍留在工程中；只给数值时视为启用。
    /// </summary>
    [FFmpegMediaFact]
    public async Task AudioDelayIsAppliedOnExportOrSavedInTheProject()
    {
        LoadFFmpeg();
        var sample = FFmpegMediaFactAttribute.Sample;
        var clips = new[] { new { start = 1.5, end = 4.2 } };
        foreach (var (precision, extension) in new[] { ("keyframe", ".ts"), ("frame", ".ts"), ("keyframe", ".mp4") })
        {
            var name = precision + extension[1..];
            async Task<byte[]> CutAsync(int delay)
            {
                var path = Path.Combine(_directory, $"cut-{name}{delay}{extension}");
                Assert.Equal(ExitCodes.Success, await RunAsync(["cut", sample, "--range", "1.5:4.2", "-o", path,
                    .. precision == "frame" ? new[] { "--frame-accurate" } : [],
                    .. delay != 0 ? new[] { "--audio-delay-ms", delay.ToString(CultureInfo.InvariantCulture) } : []]));
                return File.ReadAllBytes(path);
            }
            var (plain, later, earlier) = (await CutAsync(0), await CutAsync(120), await CutAsync(-80));
            Assert.False(plain.AsSpan().SequenceEqual(later));

            var points = Path.Combine(_directory, name + ".tscutpoints");
            var project = Path.Combine(_directory, name + ".tscut");
            Assert.True((await CallAsync("write_clip_points", new { path = sample, output = points, precision, clips })).IsError != true);
            var written = await CallAsync("write_project", new { path = sample, output = project, precision, clips, audio_delay_ms = 120 });
            Assert.Contains("Audio delay saved in the project: 120 ms (enabled).", Text(written));
            Assert.Matches(@"Audio delay \(ms\): 120\s+Audio delay enabled: Yes", Text(await CallAsync("read_project", new { file = project })));
            var disabled = Path.Combine(_directory, name + "-off.tscut");
            written = await CallAsync("write_project", new
            {
                path = sample, output = disabled, precision, clips, audio_delay_ms = 120, audio_delay_enabled = false
            });
            Assert.Contains("Audio delay saved in the project: 120 ms (not enabled).", Text(written));
            Assert.Matches(@"Audio delay \(ms\): 120\s+Audio delay enabled: No", Text(await CallAsync("read_project", new { file = disabled })));

            // CLI 按工程导出时，报告列出实际应用的延迟；没有启用时为空。
            foreach (var (file, seconds) in new[] { (project, (double?)0.12), (disabled, null) })
            {
                var output = Path.Combine(_directory, "cli-" + name + extension);
                var report = await ReportAsync("export", file, "-o", output, "--overwrite");
                Assert.Equal(seconds, (double?)report["audio_delay_seconds"]);
                Assert.Equal(seconds is null, report["audio_delay_program"] is null);
                Assert.True((seconds is null ? plain : later).AsSpan().SequenceEqual(File.ReadAllBytes(output)));
            }

            await AssertExportAsync(points, null, null, plain, null);
            await AssertExportAsync(points, 120, null, later, 120);
            await AssertExportAsync(points, 120, false, plain, null);
            await AssertExportAsync(project, null, null, later, 120);
            await AssertExportAsync(project, null, true, later, 120);
            await AssertExportAsync(project, -80, null, earlier, -80, replaced: true);
            await AssertExportAsync(project, null, false, plain, null, replaced: true);
            await AssertExportAsync(disabled, null, null, plain, null);
            await AssertExportAsync(disabled, null, true, later, 120);
            await AssertExportAsync(disabled, -80, true, earlier, -80);
            Assert.Contains("a clip point file has no saved audio delay", Text(await CallAsync("export",
                new { file = points, output = Path.Combine(_directory, "none" + extension), audio_delay_enabled = true })));

            async Task AssertExportAsync(string file, int? delay, bool? enabled, byte[] expected, int? reported, bool replaced = false)
            {
                var output = Path.Combine(_directory, "export-" + name + extension);
                var exported = await CallAsync("export", new { file, output, overwrite = true, audio_delay_ms = delay, audio_delay_enabled = enabled });
                var report = Text(exported);
                Assert.True(exported.IsError != true, report);
                Assert.Equal(reported, (int?)JsonNode.Parse(report[report.IndexOf('{')..])!["audio_delay_ms"]);
                Assert.Equal(replaced,
                    report.Contains("The audio delay saved in the project (120 ms) was not used"));
                Assert.True(expected.AsSpan().SequenceEqual(File.ReadAllBytes(output)), $"{Path.GetFileName(file)}, delay {delay}, enabled {enabled}");
            }
        }
    }

    /// <summary>一段录像里的两集：各片段按集命名，未勾选的片段留在工程中但不导出，按名称一次写出每集一个文件。</summary>
    [FFmpegMediaFact]
    public async Task EpisodesAreExportedByNameWithoutTheUnselectedClips()
    {
        LoadFFmpeg();
        var project = Path.Combine(_directory, "evening.tscut");
        var written = await CallAsync("write_project", new
        {
            path = FFmpegMediaFactAttribute.Sample, output = project, precision = "keyframe",
            clips = new object[]
            {
                new { start = 0, end = 2, name = "Episode 1" }, new { start = 3, end = 5, name = "Episode 1" },
                new { start = 5.5, end = 6.5, name = "Trailer", selected = false }, new { start = 7, end = 9, name = "Episode 2" }
            }
        });
        Assert.True(written.IsError != true, Text(written));
        Assert.Contains("Selected clips: 3", Text(await CallAsync("read_project", new { file = project })));

        var folder = Directory.CreateDirectory(Path.Combine(_directory, "episodes")).FullName;
        var exported = await CallAsync("export", new { file = project, output = folder, mode = "by_name" });
        Assert.StartsWith($"Exported 2 file(s) to {folder}.", Text(exported));
        Assert.Contains("1 clip is not selected for export", Text(exported));
        Assert.Equal(["Episode 1.ts", "Episode 2.ts"], Directory.EnumerateFiles(folder).Select(Path.GetFileName).Order());
        exported = await CallAsync("export", new { file = project, output = folder, mode = "by_name", clips = "all", overwrite = true });
        Assert.StartsWith($"Exported 3 file(s) to {folder}.", Text(exported));
    }

    /// <summary>
    /// 音频波形：返回波形图，按视频时间轴列出最响处与安静片段；素材的正弦波约为 -18 dBFS，全程没有安静片段。
    /// 音频晚于画面开始时，开头列为没有音频数据的片段。
    /// </summary>
    [FFmpegMediaFact]
    public async Task DrawsTheAudioLevelAndListsGaps()
    {
        LoadFFmpeg();
        var steady = await CallAsync("audio_waveform", new { path = FFmpegMediaFactAttribute.Sample, start = 1, end = 5 });
        Assert.True(steady.IsError != true, Text(steady));
        Assert.Equal([0xff, 0xd8], steady.Content.OfType<ImageContentBlock>().Single().DecodedData.ToArray()[..2]);
        var text = Text(steady);
        Assert.Contains("Audio track 1 of 1: PID 0x0101, AAC", text);
        Assert.Contains("00:00:01.000 - 00:00:05.000 (4 s) in 1536 columns", text);
        Assert.Contains("Quiet stretches (below -50 dBFS for at least 0.2 s): none", text);
        Assert.DoesNotContain("No audio data", text);
        var loudest = Regex.Match(text, @"Loudest: (-?[\d.]+) dBFS at ");
        Assert.True(loudest.Success, text);
        Assert.InRange(double.Parse(loudest.Groups[1].Value, CultureInfo.InvariantCulture), -20, -16);

        var late = Text(await CallAsync("audio_waveform", new { path = Fixture("late-audio-h264.ts"), end = 2 }));
        var gap = Regex.Match(late, @"No audio data \(for at least 0.2 s\): 1\r?\n1\. 00:00:00\.000 - 00:00:(\d\d\.\d{3})");
        Assert.True(gap.Success, late);
        Assert.InRange(double.Parse(gap.Groups[1].Value, CultureInfo.InvariantCulture), 0.5, 0.8);
    }

    /// <summary>安静片段按格连续判断，短于下限的不列；多格合成一列时取最大值，全部没有数据时仍为没有数据。</summary>
    [Fact]
    public void WaveformListsRunsAndMergesColumns()
    {
        var none = float.NaN;
        float[] peaks = [0.5f, 0.001f, 0.001f, 0.001f, 0.5f, none, none, 0.001f];
        static bool Quiet(float peak) => !float.IsNaN(peak) && peak < 0.01f;
        Assert.Equal(new[] { (1, 4) }, McpTools.WaveformRuns(peaks, Quiet, 3));
        Assert.Equal(new[] { (1, 4), (7, 8) }, McpTools.WaveformRuns(peaks, Quiet, 1));
        Assert.Equal(new[] { (5, 7) }, McpTools.WaveformRuns(peaks, float.IsNaN, 2));
        Assert.Equal([0.5f, 0.001f, 0.5f, 0.001f], McpTools.WaveformColumnPeaks(peaks, 2));
        Assert.Equal([none, 0.2f], McpTools.WaveformColumnPeaks([none, none, 0.2f, none], 2));
    }

    [FFmpegMediaFact]
    public async Task RejectsInvalidRequests()
    {
        LoadFFmpeg();
        var sample = FFmpegMediaFactAttribute.Sample;
        var output = Path.Combine(_directory, "clips.tscutpoints");
        await File.WriteAllTextAsync(output, "existing");
        (string Tool, object Arguments, string Message)[] cases =
        [
            ("contact_sheet", new { path = sample, start = -1 }, "start must be seconds (a non-negative number) or HH:MM:SS.mmm."),
            ("contact_sheet", new { path = sample, start = 20 }, "is outside the video"),
            ("contact_sheet", new { path = sample, count = 61 }, "count must be an integer from 1 to 60."),
            ("contact_sheet", new { path = sample, count = 4, interval = 1 }, "Give either count or interval, not both."),
            ("contact_sheet", new { path = sample, interval = 0 }, "interval must be greater than 0."),
            ("contact_sheet", new { path = sample, interval = 0.1 }, "gives 121 frames from 00:00:00.000 to 00:00:12.012"),
            ("contact_sheet", new { path = sample, tile_width = 961 }, "tile_width must be an integer from 96 to 960."),
            ("frames_around", new { path = sample, time = 1, before = 25 }, "before must be an integer from 0 to 24."),
            ("frames_around", new { path = sample }, "time or pts is required."),
            ("frames_around", new { path = sample, time = 1, pts = 90000 }, "Give either time or pts, not both."),
            ("frames_around", new { path = sample, pts = 1.5 }, "pts must be an integer pts"),
            ("frames_around", new { path = sample, pts = -1 }, "pts -1 is outside the video"),
            ("write_clip_points", new { path = sample, output = Path.Combine(_directory, "d.tscutpoints"),
                clips = new[] { new { start = 1.0, start_pts = 90000L } } }, "clips[0]: give either start or start_pts, not both."),
            ("write_clip_points", new { path = sample, output = Path.Combine(_directory, "e.tscutpoints"),
                clips = new[] { new { end = 2.0 } } }, "clips[0].start or clips[0].start_pts is required."),
            ("write_clip_points", new { path = sample, output = Path.Combine(_directory, "f.tscutpoints"),
                clips = new[] { new { start_pts = "90000" } } }, "clips[0].start_pts must be an integer pts"),
            ("write_project", new { path = sample, output = Path.Combine(_directory, "g.tscut"),
                clips = new[] { new { start = 1.0, note = "x" } } },
                "clips[0] has an unknown field \"note\"; the fields of a clip are start, start_pts, end, end_pts, name, notes, selected."),
            ("write_clip_points", new { path = sample, output = Path.Combine(_directory, "h.tscutpoints"),
                clips = new[] { new { start = 1.0, selected = false } } }, "clips[0] has an unknown field \"selected\""),
            ("media_info", new { path = Path.Combine(_directory, "missing.ts") }, "File not found"),
            ("write_clip_points", new { path = sample, output, clips = new[] { new { start = 1 } } }, "already exists"),
            ("write_clip_points", new { path = sample, output = "clips.tscutpoints", clips = new[] { new { start = 1 } } },
                "output must be an absolute path."),
            ("write_clip_points", new { path = sample, output = Path.Combine(_directory, "clips.txt"), clips = new[] { new { start = 1 } } },
                ".tscutpoints extension"),
            ("write_clip_points", new { path = sample, output = Path.Combine(_directory, "a.tscutpoints"), clips = Array.Empty<object>() },
                "clips must be a non-empty array."),
            ("write_clip_points", new { path = sample, output = Path.Combine(_directory, "b.tscutpoints"),
                clips = new[] { new { start = 3.0, end = 2.0 } } }, "must not be earlier than start"),
            ("write_clip_points", new { path = sample, output = Path.Combine(_directory, "c.tscutpoints"), precision = "exact",
                clips = new[] { new { start = 1.0, end = 2.0 } } }, "precision must be"),
            ("write_project", new { path = sample, output = Path.Combine(_directory, "clips.tscutpoints"), clips = new[] { new { start = 1 } } },
                ".tscut extension"),
            ("export", new { file = sample, output = Path.Combine(_directory, "out.ts") }, "file must be a clip point file"),
            ("export", new { file = output, output = Path.Combine(_directory, "out.ts") }, "The clip point file is invalid"),
            ("export", new { file = Path.Combine(_directory, "missing.tscut"), output = Path.Combine(_directory, "out.ts") },
                "File not found"),
            ("export", new { file = output, output = "out.ts" }, "output must be an absolute path."),
            ("export", new { file = output, output = Path.Combine(_directory, "out.ts"), audio_delay_ms = 5001 },
                "audio_delay_ms must be an integer from -5000 to 5000."),
            ("write_clip_points", new { path = sample, output = Path.Combine(_directory, "i.tscutpoints"),
                clips = new[] { new { start = 1.0 } }, audio_delay_ms = 100 }, "A clip point file cannot store an audio delay"),
            ("write_clip_points", new { path = sample, output = Path.Combine(_directory, "j.tscutpoints"),
                clips = new[] { new { start = 1.0 } }, audio_delay_enabled = true }, "A clip point file cannot store an audio delay"),
            ("write_project", new { path = sample, output = Path.Combine(_directory, "k.tscut"),
                clips = new[] { new { start = 1.0 } }, audio_delay_enabled = true }, "audio_delay_ms is required with audio_delay_enabled true."),
            ("export", new { file = output, output = Path.Combine(_directory, "out.ts"), audio_delay_enabled = 1 },
                "audio_delay_enabled must be true or false."),
            ("audio_waveform", new { path = sample, track = 2 }, "track must be from 1 to 1; media_info lists the audio tracks."),
            ("audio_waveform", new { path = sample, start = 5, end = 4 }, "or empty"),
            ("audio_waveform", new { path = sample, quiet_db = -10 }, "quiet_db must be an integer from -90 to -20."),
            ("black_frames", new { path = sample, start = 5, end = 4 }, "or empty"),
            ("black_frames", new { path = sample, min_frames = 0 }, "min_frames must be an integer from 1 to 250."),
            // 29.97 帧/秒的样本在 1.5015 和 1.5349 秒各有一帧，两者之间没有画面可扫。
            ("black_frames", new { path = sample, start = 1.51, end = 1.52 }, "the range is shorter than one frame"),
            ("cut_video", new { path = sample }, "Unknown tool: cut_video")
        ];
        foreach (var (tool, arguments, message) in cases)
        {
            var result = await CallAsync(tool, arguments);
            Assert.True(result.IsError, $"{tool}: {Text(result)}");
            Assert.Contains(message, Text(result));
        }
        Assert.Equal("existing", await File.ReadAllTextAsync(output));
        Assert.Single(Directory.EnumerateFileSystemEntries(_directory));
    }

    private static string Fixture(string name)
    {
        var path = Path.Combine(Path.GetDirectoryName(FFmpegMediaFactAttribute.Sample)!, name);
        Assert.True(File.Exists(path), $"{name} is generated by tools/prepare-test-media.py --group frameaccurate.");
        return path;
    }

    private static Task<CallToolResult> CallAsync(string tool, object arguments) =>
        McpTools.CallToolAsync(tool, JsonSerializer.SerializeToElement(arguments).EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value.Clone()), CancellationToken.None);

    private static string Text(CallToolResult result) => string.Join('\n',
        result.Content.OfType<TextContentBlock>().Select(block => block.Text));

    private static void LoadFFmpeg()
    {
        FFmpegNativeBootstrapper.Configure(null, exclusive: false);
        try
        {
            FFmpegNativeBootstrapper.Initialize();
        }
        catch (FFmpegRuntimeException)
        {
        }
        Assert.Null(FFmpegNativeBootstrapper.Failure);
    }

    private static async Task<JsonNode> ReportAsync(params string[] args)
    {
        var output = new StringWriter();
        Assert.Equal(ExitCodes.Success, await RunAsync([.. args, "--format", "json"], output));
        return JsonNode.Parse(output.ToString())!;
    }

    private static Task<int> RunAsync(params string[] args) => RunAsync(args, new StringWriter());

    private static async Task<int> RunAsync(string[] args, TextWriter output)
    {
        var (previousOutput, previousError) = (Console.Out, Console.Error);
        Console.SetOut(output);
        Console.SetError(new StringWriter());
        try
        {
            return await CommandLine.RunAsync([.. args, "--lang", "en-US"], CancellationToken.None);
        }
        finally
        {
            Console.SetOut(previousOutput);
            Console.SetError(previousError);
        }
    }
}
