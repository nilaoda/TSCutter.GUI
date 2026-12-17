using System.Collections.Concurrent;
using TSCutter.Mcp;
using Xunit;

namespace TSCutter.CLI.Tests;

/// <summary>
/// 工具调用的排队：超过上限的调用按先后等候，等候期间报告前面还有几个调用；取消等候不占用位置，报告出错不影响排队。
/// </summary>
public sealed class McpCallQueueTests
{
    [Fact]
    public async Task CallsBeyondTheLimitWaitInOrderAndReportHowManyAreAhead()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var queue = new McpCallQueue(2, TimeSpan.FromMilliseconds(50));
        var reports = new ConcurrentQueue<(int Call, int Ahead)>();
        Func<int, Task> Report(int call) => ahead =>
        {
            reports.Enqueue((call, ahead));
            return Task.CompletedTask;
        };

        var first = await queue.EnterAsync(Report(1), token);
        var second = await queue.EnterAsync(Report(2), token);
        Assert.Empty(reports);
        var third = queue.EnterAsync(Report(3), token);
        await WaitForAsync(() => reports.Contains((3, 0)), token);
        var fourth = queue.EnterAsync(Report(4), token);
        await WaitForAsync(() => reports.Contains((4, 1)), token);
        Assert.False(third.IsCompleted);
        Assert.False(fourth.IsCompleted);

        // 重复释放只让出一个位置：先到的第三个调用开始执行，第四个继续等候，排到了最前面。
        first.Dispose();
        first.Dispose();
        var thirdSlot = await third;
        await WaitForAsync(() => reports.Contains((4, 0)), token);
        Assert.False(fourth.IsCompleted);

        second.Dispose();
        var fourthSlot = await fourth;
        thirdSlot.Dispose();
        fourthSlot.Dispose();
        using var again = await queue.EnterAsync(null, token);
        using var andAgain = await queue.EnterAsync(null, token);
    }

    [Fact]
    public async Task ACancelledWaitGivesUpItsPlaceWithoutTakingASlot()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var queue = new McpCallQueue(1, TimeSpan.FromMilliseconds(50));
        var running = await queue.EnterAsync(null, token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var reported = 0;
        // 报告出错（例如客户端已断开）时照样排队。
        var abandoned = queue.EnterAsync(_ =>
        {
            Interlocked.Increment(ref reported);
            throw new IOException("The client went away.");
        }, cancel.Token);
        var later = new ConcurrentQueue<int>();
        var next = queue.EnterAsync(ahead =>
        {
            later.Enqueue(ahead);
            return Task.CompletedTask;
        }, token);
        await WaitForAsync(() => Volatile.Read(ref reported) >= 2 && later.Contains(1), token);
        Assert.False(abandoned.IsCompleted);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        await WaitForAsync(() => later.Contains(0), token);
        running.Dispose();
        var slot = await next;

        // 上限为一时，占着位置期间新的调用仍须等候。
        var waiting = queue.EnterAsync(null, token);
        await Task.Delay(200, token);
        Assert.False(waiting.IsCompleted);
        slot.Dispose();
        (await waiting).Dispose();
    }

    private static async Task WaitForAsync(Func<bool> condition, CancellationToken token)
    {
        while (!condition())
            await Task.Delay(10, token);
    }
}
