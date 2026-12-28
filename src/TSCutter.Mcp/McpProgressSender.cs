using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace TSCutter.Mcp;

/// <summary>
/// 一次工具调用的进度通知：排队时的通知与执行时转发的进度共用一个只增不减的进度值。
/// 客户端在请求中给出进度标记时才有；同一请求的服务端与工具代码取到的是同一个对象。
/// </summary>
internal sealed class McpProgressSender
{
    private const string Key = "TSCutter.Mcp.Progress";
    private readonly McpServer _server;
    private readonly ProgressToken _token;
    private readonly Lock _gate = new();
    private double _last = double.NegativeInfinity;
    private double? _offset;

    private McpProgressSender(McpServer server, ProgressToken token)
    {
        _server = server;
        _token = token;
    }

    internal static McpProgressSender? For(RequestContext<CallToolRequestParams> request)
    {
        if (request.Params?.ProgressToken is not { } token)
            return null;
        if (request.Items.TryGetValue(Key, out var existing) && existing is McpProgressSender sender)
            return sender;
        sender = new McpProgressSender(request.Server, token);
        request.Items[Key] = sender;
        return sender;
    }

    /// <summary>调用还在排队，前面有 <paramref name="ahead"/> 个调用在等。开始执行后不再发送。</summary>
    internal Task QueuedAsync(int ahead, CancellationToken token)
    {
        double value;
        lock (_gate)
        {
            if (_offset is not null)
                return Task.CompletedTask;
            value = _last = (double.IsNegativeInfinity(_last) ? 0 : _last) + 1;
        }
        return SendAsync(value, ahead == 0
            ? "Waiting to start: the call runs as soon as a running call finishes."
            : string.Create(CultureInfo.InvariantCulture, $"Waiting to start: {ahead} earlier call(s) are queued ahead of this one."), token);
    }

    /// <summary>执行中的进度：接在排队时发出的进度值之后，进度值不增加时不发送。</summary>
    internal Task ReportAsync(ProgressNotificationValue progress, CancellationToken token)
    {
        double value;
        lock (_gate)
        {
            _offset ??= double.IsNegativeInfinity(_last) ? 0 : _last;
            value = _offset.Value + progress.Progress;
            if (value <= _last)
                return Task.CompletedTask;
            _last = value;
        }
        return SendAsync(value, progress.Message, token);
    }

    private async Task SendAsync(double value, string? message, CancellationToken token)
    {
        try
        {
            await _server.NotifyProgressAsync(_token, new ProgressNotificationValue { Progress = (float)value, Message = message },
                cancellationToken: token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // 进度通知发不出去（例如客户端已断开）不影响工具调用本身。
        }
    }
}
