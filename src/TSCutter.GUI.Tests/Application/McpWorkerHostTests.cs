using System.Text.Json;
using ModelContextProtocol.Protocol;
using TSCutter.GUI.Services.Mcp;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.Mcp;
using Xunit;

namespace TSCutter.GUI.Tests.Application;

/// <summary>
/// 桌面端程序充当 MCP 工具调用的子进程：以隐藏参数启动、不显示界面，执行工具并遵守随请求给出的读写范围；
/// FFmpeg 无法加载时说明原因。
/// </summary>
public sealed class McpWorkerHostTests : IDisposable
{
    private readonly DirectoryInfo _directory = new(MediaFileUtil.CanonicalDirectory(
        Directory.CreateTempSubdirectory("tscutter-gui-mcp-worker-").FullName));

    public void Dispose()
    {
        try
        {
            _directory.Delete(recursive: true);
        }
        catch (IOException)
        {
            // 清理失败不覆盖测试断言。
        }
    }

    private static string Executable =>
        Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "TSCutterGUI.exe" : "TSCutterGUI");

    [NativeMediaFact("frameaccurate")]
    public async Task DesktopAppRunsToolsWithinTheScope()
    {
        var worker = new McpWorker(Executable, [McpWorkerHost.Option, "--ffmpeg-root", NativeTestEnvironment.RuntimeDirectory!]);
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.ts");
        var input = _directory.CreateSubdirectory("input").FullName;
        var inside = Path.Combine(input, "h264.ts");
        File.Copy(source, inside);
        var scope = new MediaWorkspace(input, _directory.CreateSubdirectory("output").FullName);

        var info = await McpTools.CallToolInWorkerAsync(worker, "media_info", Arguments(new { path = inside }),
            CancellationToken.None, scope: scope);
        Assert.NotEqual(true, info.IsError);
        Assert.Contains("\"duration_seconds\"", Text(info));
        var refused = await McpTools.CallToolInWorkerAsync(worker, "media_info", Arguments(new { path = source }),
            CancellationToken.None, scope: scope);
        Assert.True(refused.IsError);
        Assert.Contains("path is outside", Text(refused));
        var unscoped = await McpTools.CallToolInWorkerAsync(worker, "media_info", Arguments(new { path = source }),
            CancellationToken.None);
        Assert.NotEqual(true, unscoped.IsError);
    }

    [Fact]
    public async Task MissingFFmpegIsReported()
    {
        var worker = new McpWorker(Executable, [McpWorkerHost.Option, "--ffmpeg-root", _directory.FullName]);
        var result = await McpTools.CallToolInWorkerAsync(worker, "list_files", Arguments(new { folder = _directory.FullName }),
            CancellationToken.None);
        Assert.True(result.IsError);
        Assert.Contains("FFmpeg", Text(result));
    }

    /// <summary>工具进程运行期间，桌面端关闭的文件可以立即改名或删除。</summary>
    [NativeMediaFact("frameaccurate")]
    public async Task ToolProcessesDoNotHoldFilesOfTheApplication()
    {
        var worker = new McpWorker(Executable, [McpWorkerHost.Option, "--ffmpeg-root", NativeTestEnvironment.RuntimeDirectory!]);
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.ts");
        var path = Path.Combine(_directory.FullName, "statistics");
        Task<CallToolResult> call;
        // x264、x265 打开的文件同样可以被子进程继承。
        await using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Inheritable))
            call = McpTools.CallToolInWorkerAsync(worker, "media_info", Arguments(new { path = source }), CancellationToken.None);
        File.Delete(path);
        Assert.False(call.IsCompleted);
        Assert.NotEqual(true, (await call).IsError);
    }

    private static Dictionary<string, JsonElement> Arguments(object arguments) =>
        JsonSerializer.SerializeToElement(arguments).EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value.Clone());

    private static string Text(CallToolResult result) => string.Join('\n',
        result.Content.OfType<TextContentBlock>().Select(block => block.Text));
}
