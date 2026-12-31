using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using TSCutter.GUI.Web;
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
    private const string FFmpegPathOption = "--ffmpeg-path";

    /// <summary>参数有误时的退出码。</summary>
    internal const int InvalidArguments = 2;

    /// <summary>FFmpeg 无法加载时的退出码，原因写到标准错误，由服务附在调用失败的说明中。</summary>
    internal const int FFmpegUnavailable = 5;

    /// <summary>
    /// 以本程序作为子进程，只使用 <paramref name="ffmpegRoot"/> 中的 FFmpeg（为 null 时与桌面端相同，使用随程序附带的运行库）。
    /// 以 dotnet TSCutterGUI.dll 运行时子进程同样经由 dotnet 启动。
    /// </summary>
    internal static McpWorker Worker(string? ffmpegRoot) => Worker(ffmpegRoot, null);

    /// <summary>
    /// 网页端服务的子进程：<paramref name="ffmpegPath"/> 是桌面端设置中的 FFmpeg 位置，与桌面端一样作为查找运行库的位置之一。
    /// <paramref name="executable"/> 与 <paramref name="assembly"/> 与网页端编辑进程的启动方式相同，为 null 时使用本程序。
    /// </summary>
    internal static McpWorker Worker(string? ffmpegRoot, string? ffmpegPath, string? executable = null, string? assembly = null)
    {
        executable ??= Environment.ProcessPath ?? throw new InvalidOperationException("The path of TSCutter is unknown.");
        List<string> arguments = [];
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            arguments.Add(assembly ?? Path.Combine(AppContext.BaseDirectory, typeof(McpWorkerHost).Assembly.GetName().Name + ".dll"));
        arguments.Add(Option);
        if (ffmpegRoot is not null)
            arguments.AddRange([FFmpegRootOption, Path.GetFullPath(ffmpegRoot)]);
        else if (!string.IsNullOrWhiteSpace(ffmpegPath))
            arguments.AddRange([FFmpegPathOption, ffmpegPath]);
        return new McpWorker(executable, arguments);
    }

    /// <summary>
    /// 子进程入口：<c>--mcp-worker [--ffmpeg-root 目录 | --ffmpeg-path 目录] --tool-result 文件 [--tool-progress 文件]</c>。
    /// <c>--ffmpeg-root</c> 只使用该目录中的 FFmpeg；<c>--ffmpeg-path</c> 与桌面端设置的 FFmpeg 位置相同，只是查找的位置之一。
    /// 结果与进度的协议见 <see cref="McpTools.RunWorkerAsync"/>；FFmpeg 无法加载时说明原因并返回 <see cref="FFmpegUnavailable"/>。
    /// </summary>
    internal static int Run(string[] args)
    {
        string? ffmpegRoot = null, ffmpegPath = null, result = null, progress = null;
        for (var index = 1; index < args.Length; index += 2)
        {
            if (index + 1 >= args.Length)
                return Usage();
            switch (args[index])
            {
                case FFmpegRootOption when ffmpegRoot is null && ffmpegPath is null:
                    ffmpegRoot = args[index + 1];
                    break;
                case FFmpegPathOption when ffmpegRoot is null && ffmpegPath is null:
                    ffmpegPath = args[index + 1];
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

        // 服务结束时会关闭标准输入，本进程据此取消并清理。
        using var interrupts = WebUiTerminalLifetime.IgnoreInterrupts();
        FFmpegNativeBootstrapper.Configure(ffmpegRoot is null ? ffmpegPath : Path.GetFullPath(ffmpegRoot), exclusive: ffmpegRoot is not null);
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
        Console.Error.WriteLine($"Usage: {Option} [{FFmpegRootOption} <folder> | {FFmpegPathOption} <folder>] {McpTools.ToolResultOption} <file> " +
                                $"[{McpTools.ToolProgressOption} <file>]");
        return InvalidArguments;
    }
}
