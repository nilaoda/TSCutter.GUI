using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using TSCutter.CLI;
using TSCutter.Core.IO;

Console.OutputEncoding = new UTF8Encoding(false);
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    // 第一次 Ctrl+C 交给命令清理并以 130 退出；再次按下时由运行时直接结束进程。
    if (cancellation.IsCancellationRequested)
        return;
    e.Cancel = true;
    cancellation.Cancel();
};
// 进程被要求结束（SIGTERM，例如服务管理器或 MCP 客户端退出）或终端关闭（SIGHUP）时与 Ctrl+C 相同：第一次交给命令清理，
// 不留下写了一半的输出；再次收到时按默认方式直接结束。
using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, StopOnFirstSignal);
using var hangUp = PosixSignalRegistration.Create(PosixSignal.SIGHUP, StopOnFirstSignal);

TemporaryOutputLog.Enable();
return await CommandLine.RunAsync(args, cancellation.Token);

void StopOnFirstSignal(PosixSignalContext context)
{
    if (cancellation.IsCancellationRequested)
        return;
    context.Cancel = true;
    cancellation.Cancel();
}
