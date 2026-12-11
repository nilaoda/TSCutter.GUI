using System.CommandLine;

namespace TSCutter.CLI;

internal sealed partial class CLICommands
{
    private Command AddMcpCommand(CLIText text)
    {
        var mcp = AddCommand("mcp", text.String_Mcp_Description);
        var ffmpegRoot = AddValueOption(mcp, "--ffmpeg-root", text.String_Remux_FFmpegRootOption, "dir", _ => null);
        GroupOptions(OptionGroup.General, ffmpegRoot);
        // 服务为每次工具调用启动的子进程使用：从标准输入读取请求，把结果写到这个文件。不在帮助中列出。
        var toolResult = AddValueOption(mcp, "--tool-result", "", "file", _ => null);
        toolResult.Hidden = true;
        mcp.SetAction((result, token) => Commands.McpAsync(text, result.GetValue(Language), result.GetValue(ffmpegRoot),
            result.GetValue(toolResult), token));
        return mcp;
    }
}
