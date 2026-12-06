using System;
using System.Text;
using System.Threading;
using TSCutter.CLI;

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

return await CommandLine.RunAsync(args, cancellation.Token);
