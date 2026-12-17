using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using TSCutter.Mcp;

namespace TSCutter.GUI.Services.Mcp;

/// <summary>
/// 桌面端程序充当 MCP 工具调用的子进程：桌面端或网页端提供 MCP 服务时，每次工具调用以隐藏参数 <see cref="Option"/>
/// 另起一个本程序的进程，不显示界面，加载 FFmpeg 后执行这一次调用（见 <see cref="McpTools.RunWorkerAsync"/>）。不依赖命令行工具。
/// </summary>
internal static class McpWorkerHost
{
    internal const string Option = "--mcp-worker";
    private const string FFmpegRootOption = "--ffmpeg-root";

    /// <summary>参数有误时的退出码。</summary>
    internal const int InvalidArguments = 2;

    /// <summary>FFmpeg 无法加载时的退出码，原因写到标准错误，由服务附在调用失败的说明中。</summary>
    internal const int FFmpegUnavailable = 5;

    /// <summary>
    /// 以本程序作为子进程：沿用指定的 FFmpeg 位置（为 null 时与桌面端相同，使用随程序附带的运行库）。
    /// 以 dotnet TSCutterGUI.dll 运行时子进程同样经由 dotnet 启动。
    /// </summary>
    internal static McpWorker Worker(string? ffmpegRoot)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The path of TSCutter is unknown.");
        List<string> arguments = [];
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            arguments.Add(Path.Combine(AppContext.BaseDirectory, typeof(McpWorkerHost).Assembly.GetName().Name + ".dll"));
        arguments.Add(Option);
        if (ffmpegRoot is not null)
            arguments.AddRange([FFmpegRootOption, Path.GetFullPath(ffmpegRoot)]);
        return new McpWorker(executable, arguments);
    }

    /// <summary>
    /// 子进程入口：<c>--mcp-worker [--ffmpeg-root 目录] --tool-result 文件 [--tool-progress 文件]</c>。
    /// 结果与进度的协议见 <see cref="McpTools.RunWorkerAsync"/>；FFmpeg 无法加载时说明原因并返回 <see cref="FFmpegUnavailable"/>。
    /// </summary>
    internal static int Run(string[] args)
    {
        string? ffmpegRoot = null, result = null, progress = null;
        for (var index = 1; index < args.Length; index += 2)
        {
            if (index + 1 >= args.Length)
                return Usage();
            switch (args[index])
            {
                case FFmpegRootOption when ffmpegRoot is null:
                    ffmpegRoot = args[index + 1];
                    break;
                case McpTools.ToolResultOption when result is null:
                    result = args[index + 1];
                    break;
                case McpTools.ToolProgressOption when progress is null:
                    progress = args[index + 1];
                    break;
                default:
                    return Usage();
            }
        }
        if (result is null)
            return Usage();

        FFmpegNativeBootstrapper.Configure(ffmpegRoot is null ? null : Path.GetFullPath(ffmpegRoot), exclusive: ffmpegRoot is not null);
        try
        {
            FFmpegNativeBootstrapper.Initialize();
        }
        catch (FFmpegRuntimeException)
        {
        }
        if (FFmpegNativeBootstrapper.Failure is { } failure)
        {
            Console.Error.WriteLine(failure.Message);
            return FFmpegUnavailable;
        }
        // 输出由服务读取，只在失败时附上最后几行：FFmpeg 的告警不再打印。
        FFmpegLogCapture.EchoToConsole = false;
        NativeMethods.av_log_set_level(-8);
        return McpTools.RunWorkerAsync(result, progress, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static int Usage()
    {
        Console.Error.WriteLine($"Usage: {Option} [{FFmpegRootOption} <folder>] {McpTools.ToolResultOption} <file> " +
                                $"[{McpTools.ToolProgressOption} <file>]");
        return InvalidArguments;
    }
}
