using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;

namespace TSCutter.GUI.Web;

// 账号的编辑进程向服务进程请求列出、新建或撤销本账号的 MCP 访问令牌。
internal sealed partial class WebUiSession
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<WebUiMcpTokensReply>> mcpTokenRequests = [];

    /// <summary>多用户账号模式的编辑进程可以管理本账号的令牌；单用户配对模式没有账号，也就没有令牌。</summary>
    internal static bool HasAccountTokens => Current is not null &&
        Environment.GetEnvironmentVariable("TSCUTTER_WEB_MANAGED") == WebUiWorker.ManagedValue;

    internal async Task<WebUiMcpTokensReply> RequestMcpTokensAsync(WebUiMcpTokensRequest request)
    {
        var id = Guid.NewGuid().ToString("N");
        var reply = new TaskCompletionSource<WebUiMcpTokensReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        mcpTokenRequests[id] = reply;
        try
        {
            Console.WriteLine(WebUiMcpTokensProtocol.Request + WebUiMcpTokensProtocol.Encode(id, request));
            return await reply.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally { mcpTokenRequests.TryRemove(id, out _); }
    }

    private void ReceiveMcpTokens(string payload)
    {
        if (WebUiMcpTokensProtocol.TryDecode(payload, out var id, out WebUiMcpTokensReply? reply) &&
            mcpTokenRequests.TryGetValue(id, out var waiting))
            waiting.TrySetResult(reply!);
    }
}
