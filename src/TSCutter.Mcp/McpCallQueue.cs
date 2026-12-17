using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TSCutter.Mcp;

/// <summary>
/// 工具调用的排队：同时执行的调用不超过上限，其余按到达的先后等候。等候期间立即、之后每隔几秒报告前面还有几个调用在等，
/// 服务据此发送进度通知，按无进度时长计算超时的客户端就不会因排队而放弃调用。
/// </summary>
internal sealed class McpCallQueue(int limit, TimeSpan? reportInterval = null)
{
    private readonly SemaphoreSlim _slots = new(Math.Max(limit, 1), Math.Max(limit, 1));
    private readonly TimeSpan _interval = reportInterval ?? TimeSpan.FromSeconds(5);
    private readonly Lock _gate = new();
    private readonly List<long> _waiting = [];
    private long _next;

    /// <summary>
    /// 等到可以执行；释放返回的对象时让出位置。<paramref name="report"/> 收到排在前面、仍在等候的调用数，
    /// 它抛出的异常不影响排队。取消时抛出 <see cref="OperationCanceledException"/>，不占用位置。
    /// </summary>
    internal async Task<IDisposable> EnterAsync(Func<int, Task>? report, CancellationToken token)
    {
        if (_slots.Wait(0, CancellationToken.None))
            return new Slot(_slots);
        long ticket;
        lock (_gate)
        {
            ticket = ++_next;
            _waiting.Add(ticket);
        }
        try
        {
            // 位置按等候的先后分配；只在拿到位置或取消时结束等候，不会因报告而失去位置。
            var entered = _slots.WaitAsync(token);
            while (!entered.IsCompleted)
            {
                if (report is not null)
                {
                    try
                    {
                        await report(Ahead(ticket)).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        // 进度发不出去（例如客户端已断开）不影响排队。
                    }
                }
                await Task.WhenAny(entered, Task.Delay(_interval, CancellationToken.None)).ConfigureAwait(false);
            }
            await entered.ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
                _waiting.Remove(ticket);
        }
        return new Slot(_slots);
    }

    private int Ahead(long ticket)
    {
        lock (_gate)
            return _waiting.FindIndex(waiting => waiting == ticket) is var index and >= 0 ? index : 0;
    }

    private sealed class Slot(SemaphoreSlim slots) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                slots.Release();
        }
    }
}
