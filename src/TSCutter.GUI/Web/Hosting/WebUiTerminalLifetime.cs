using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace TSCutter.GUI.Web;

/// <summary>
/// 从终端启动的网页端服务如何停止：有人正在使用时，第一次按 Ctrl+C 只说明情况，限时内再按一次才停止；
/// SIGTERM 等停止信号来自服务管理器，没有人可以确认，直接停止。
/// </summary>
/// <param name="describeUse">说明谁正在使用，没有人使用时返回 null；本参数为 null 时不处理 Ctrl+C。</param>
/// <param name="prompt">显示询问的终端；为 null 时没有终端可以询问，按 Ctrl+C 也直接停止。</param>
internal sealed class WebUiTerminalLifetime(IHostApplicationLifetime application, Func<Task<string?>>? describeUse,
    TextWriter? prompt, TimeProvider clock) : IHostLifetime, IDisposable
{
    internal static readonly TimeSpan ConfirmationPeriod = TimeSpan.FromSeconds(10);
    private PosixSignalRegistration[] signals = [];
    private long? asked;
    private int asking;

    internal WebUiTerminalLifetime(IHostApplicationLifetime application, Func<Task<string?>>? describeUse)
        : this(application, describeUse, !Console.IsOutputRedirected ? Console.Out : !Console.IsErrorRedirected ? Console.Error : null,
            TimeProvider.System)
    {
    }

    /// <summary>
    /// 终端把 Ctrl+C 同时发给服务和它启动的进程。这些进程由服务停止，自己不响应，否则服务还在询问时它们已经退出。
    /// </summary>
    internal static IDisposable IgnoreInterrupts() =>
        PosixSignalRegistration.Create(PosixSignal.SIGINT, context => context.Cancel = true);

    public Task WaitForStartAsync(CancellationToken cancellationToken)
    {
        signals = [PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop), PosixSignalRegistration.Create(PosixSignal.SIGQUIT, Stop)];
        if (describeUse is not null)
            signals = [.. signals, PosixSignalRegistration.Create(PosixSignal.SIGINT, context =>
            {
                // 已经在停止时再按一次，按默认方式立即结束，避免卡住后无法退出。
                if (application.ApplicationStopping.IsCancellationRequested)
                    return;
                context.Cancel = true;
                _ = InterruptAsync(describeUse);
            })];
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose()
    {
        foreach (var signal in signals)
            signal.Dispose();
    }

    internal async Task InterruptAsync(Func<Task<string?>> describeUse)
    {
        // 正在查询使用情况，询问还没有显示，此时再按不算确认。
        if (Interlocked.Exchange(ref asking, 1) != 0)
            return;
        try
        {
            if (prompt is null || asked is { } time && clock.GetElapsedTime(time) < ConfirmationPeriod ||
                await describeUse() is not { } use)
            {
                application.StopApplication();
                return;
            }
            // 终端会在当前行显示 ^C，从下一行开始提示。
            await prompt.WriteLineAsync($"{Environment.NewLine}{use} Stopping ends running exports and discards unsaved edits. Press Ctrl+C again within {ConfirmationPeriod.TotalSeconds:0} seconds to stop.");
            asked = clock.GetTimestamp();
        }
        finally { Volatile.Write(ref asking, 0); }
    }

    private void Stop(PosixSignalContext context)
    {
        context.Cancel = true;
        application.StopApplication();
    }
}
