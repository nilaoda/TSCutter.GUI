using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Server;
using TSCutter.Mcp;

namespace TSCutter.CLI;

/// <summary>tscutter mcp：以标准输入输出提供 MCP 服务。工具与子进程协议在共用的 MCP 库中，这里只负责启动服务与子进程。</summary>
internal static partial class Commands
{
    /// <summary>
    /// 以标准输入输出运行 MCP 服务，直到客户端关闭输入或收到取消。服务本身不加载 FFmpeg，每次工具调用在子进程中执行；
    /// 给出 --tool-result 时本进程就是这样的子进程：加载 FFmpeg 后执行一次工具调用。
    /// </summary>
    internal static async Task<int> McpAsync(CLIText text, string? language, string? ffmpegRoot, string? toolResult,
        string? toolProgress, CancellationToken token)
    {
        if (toolResult is not null)
        {
            if (LoadFFmpeg(text, ffmpegRoot) is { } unavailable)
                return unavailable;
            return await McpTools.RunWorkerAsync(toolResult, toolProgress, token).ConfigureAwait(false);
        }
        // 标准输出只传送协议消息：其他代码写到 Console.Out 的内容改到标准错误。
        Console.SetOut(Console.Error);
        var worker = McpWorkerFor(language, ffmpegRoot);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        var transport = new StdioServerTransport(McpTools.ServerName);
        // 客户端关闭输入（包括客户端进程退出）时传输断开，消息通道随之结束。服务要等正在执行的工具调用结束才停止，
        // 而它们的结果已无人接收：此时就取消，子进程删除导出的半成品后退出，服务随即结束，不等长时间的导出做完。
        _ = transport.MessageReader.Completion.ContinueWith(_ => StopMcpCalls(stopping), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        var version = typeof(Commands).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        await using var server = McpServer.Create(transport, McpTools.ServerOptions(worker, version, stopping.Token));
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

    /// <summary>
    /// 执行工具调用的子进程就是 tscutter 本身：沿用本次的界面语言与 FFmpeg 位置。以 dotnet tscutter.dll 运行时
    /// 子进程同样经由 dotnet 启动。
    /// </summary>
    internal static McpWorker McpWorkerFor(string? language, string? ffmpegRoot)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The path of tscutter is unknown.");
        List<string> arguments = [];
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            arguments.Add(Path.Combine(AppContext.BaseDirectory, typeof(Commands).Assembly.GetName().Name + ".dll"));
        arguments.Add("mcp");
        if (language is not null)
            arguments.AddRange(["--lang", language]);
        if (ffmpegRoot is not null)
            arguments.AddRange(["--ffmpeg-root", Path.GetFullPath(ffmpegRoot)]);
        return new McpWorker(executable, arguments);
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
}
