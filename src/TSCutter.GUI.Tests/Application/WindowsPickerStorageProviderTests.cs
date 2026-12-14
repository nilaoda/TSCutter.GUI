using Avalonia.Headless;
using Avalonia.Threading;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Tests.UI;
using Xunit;

namespace TSCutter.GUI.Tests.Application;

[Collection("Avalonia UI")]
public sealed class WindowsPickerStorageProviderTests
{
    [Fact]
    public async Task PickerAndNestedLongRunningWorkRunQueuedOnUiThreadAndPropagateResults()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(async () =>
        {
            var uiThread = Environment.CurrentManagedThreadId;
            for (var attempt = 0; attempt < 12; attempt++)
            {
                var started = false;
                var picker = WindowsPickerStorageProvider.RunPickerAsync(() =>
                {
                    started = true;
                    Assert.True(Dispatcher.UIThread.CheckAccess());
                    // 模拟 Avalonia 选择器用当前调度器创建的 LongRunning 任务。
                    return Task.Factory.StartNew(() =>
                    {
                        Assert.Equal(uiThread, Environment.CurrentManagedThreadId);
                        return 42;
                    }, TaskCreationOptions.LongRunning);
                });
                // 选择器排到 UI 线程稍后执行，不在触发它的输入处理中直接打开。
                Assert.False(started);
                Assert.Equal(42, await picker);
                Assert.True(started);
            }

            await Assert.ThrowsAsync<IOException>(() => WindowsPickerStorageProvider.RunPickerAsync<int>(() =>
                throw new IOException("picker failed")));
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WindowsPickerStorageProvider.RunPickerAsync(() =>
                Task.FromCanceled<int>(cancellation.Token)));
            return true;
        }, CancellationToken.None);
    }
}
