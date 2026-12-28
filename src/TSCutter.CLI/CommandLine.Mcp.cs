using System.CommandLine;
using TSCutter.Mcp;

namespace TSCutter.CLI;

internal sealed partial class CLICommands
{
    private Command AddMcpCommand(CLIText text)
    {
        var mcp = AddCommand("mcp", text.String_Mcp_Description);
        var ffmpegRoot = AddValueOption(mcp, "--ffmpeg-root", text.String_Remux_FFmpegRootOption, "dir", _ => null);
        GroupOptions(OptionGroup.General, ffmpegRoot);
        // 服务为每次工具调用启动的子进程使用：从标准输入读取请求，把结果写到这个文件。不在帮助中列出。
        var toolResult = AddValueOption(mcp, McpTools.ToolResultOption, "", "file", _ => null);
        toolResult.Hidden = true;
        // 同一子进程的进度写到这个文件，服务边读边转为 MCP 进度通知。不在帮助中列出。
        var toolProgress = AddValueOption(mcp, McpTools.ToolProgressOption, "", "file", _ => null);
        toolProgress.Hidden = true;
        mcp.SetAction((result, token) => Commands.McpAsync(text, result.GetValue(Language), result.GetValue(ffmpegRoot),
            result.GetValue(toolResult), result.GetValue(toolProgress), token));
        return mcp;
    }
}
