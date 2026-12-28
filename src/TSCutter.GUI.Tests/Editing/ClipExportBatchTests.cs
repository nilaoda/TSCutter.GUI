using System.Collections.Concurrent;
using TSCutter.FFmpeg.Editing.Export;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

public sealed class ClipExportBatchTests
{
    /// <summary>把回调排到线程池执行、并在执行时设为当前上下文的同步上下文，用来判断代码是否回到了调用方的上下文。</summary>
    private sealed class PoolContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state) => ThreadPool.QueueUserWorkItem(_ =>
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try
            {
                callback(state);
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
        });

        public override SynchronizationContext CreateCopy() => this;
    }

    [Fact]
    public async Task EveryItemAndCallbackRunsInTheCallersContext()
    {
        var context = new PoolContext();
        var seen = new ConcurrentQueue<string>();
        void Record(string step) => seen.Enqueue(SynchronizationContext.Current == context ? "" : step);

        var done = new TaskCompletionSource<ClipExportBatchResult>();
        context.Post(async _ =>
        {
            try
            {
                // 每项都在线程池上完成，桌面端的导出服务也是这样；后续各项仍须回到调用方的上下文。
                done.SetResult(await ClipExportBatch.RunAsync(["a.ts", "b.ts", "c.ts"], (index, token) =>
                {
                    Record($"execute {index}");
                    return Task.Run(async () =>
                    {
                        await Task.Delay(1, token).ConfigureAwait(false);
                        return ExportModifiers.None;
                    }, token);
                }, new ClipExportBatchOptions
                {
                    Starting = index => Record($"starting {index}"),
                    Finished = (index, _) => Record($"finished {index}")
                }, CancellationToken.None));
            }
            catch (Exception exception)
            {
                done.SetException(exception);
            }
        }, null);

        var result = await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(3, result.Succeeded);
        Assert.Equal(9, seen.Count);
        Assert.All(seen, step => Assert.Equal("", step));
    }
}
