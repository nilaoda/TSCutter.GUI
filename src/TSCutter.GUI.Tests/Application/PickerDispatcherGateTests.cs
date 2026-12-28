using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using TSCutter.GUI.Services.Application;
using Xunit;

namespace TSCutter.GUI.Tests.Application;

[SupportedOSPlatform("windows")]
public sealed class PickerDispatcherGateTests
{
    private const uint Popup = 0x80000000;
    private const nint MessageOnly = -3;

    [Fact]
    public void DispatcherWorkWaitsOnlyWhileTheDialogIsHidden()
    {
        if (!OperatingSystem.IsWindows())
            return;
        RunOnOwnThread(() =>
        {
            var owner = CreateWindowEx(0, "STATIC", null, Popup, 0, 0, 10, 10, 0, 0, 0, 0);
            var receiver = CreateWindowEx(0, "STATIC", null, 0, 0, 0, 0, 0, MessageOnly, 0, 0, 0);
            nint dialog = 0;
            try
            {
                using (var gate = PickerDispatcherGate.Enter(owner))
                {
                    Assert.NotNull(gate);
                    // 同时只处理一个对话框。
                    Assert.Null(PickerDispatcherGate.Enter(owner));
                    Signal(receiver);
                    Assert.Equal(1, CountSignals(TimeSpan.FromMilliseconds(100)));

                    dialog = CreateWindowEx(0, "#32770", null, Popup, 0, 0, 10, 10, owner, 0, 0, 0);
                    CountSignals(TimeSpan.FromMilliseconds(300));
                    Signal(receiver);
                    Assert.Equal(0, CountSignals(TimeSpan.FromMilliseconds(300)));

                    // 显示后补发被留下的通知，之后不再拦截。
                    ShowWindow(dialog, 4);
                    Assert.Equal(1, CountSignals(TimeSpan.FromMilliseconds(500)));
                    Signal(receiver);
                    Assert.Equal(1, CountSignals(TimeSpan.FromMilliseconds(100)));
                }

                // 对话框没有显示就结束时，留下的通知同样补发。
                ShowWindow(dialog, 0);
                using (PickerDispatcherGate.Enter(owner))
                {
                    CountSignals(TimeSpan.FromMilliseconds(300));
                    Signal(receiver);
                    Assert.Equal(0, CountSignals(TimeSpan.FromMilliseconds(200)));
                }
                Assert.Equal(1, CountSignals(TimeSpan.FromMilliseconds(200)));

                // 一直没有显示的对话框会被主动显示。
                using (PickerDispatcherGate.Enter(owner))
                {
                    var elapsed = Stopwatch.StartNew();
                    while (!IsWindowVisible(dialog) && elapsed.Elapsed < TimeSpan.FromSeconds(9))
                        CountSignals(TimeSpan.FromMilliseconds(50));
                    Assert.True(IsWindowVisible(dialog));
                }
            }
            finally
            {
                if (dialog != 0)
                    DestroyWindow(dialog);
                DestroyWindow(receiver);
                DestroyWindow(owner);
            }
        });
    }

    private static void Signal(nint window) => PostMessage(window, PickerDispatcherGate.DispatchMessage,
        PickerDispatcherGate.DispatchW, PickerDispatcherGate.DispatchL);

    private static int CountSignals(TimeSpan duration)
    {
        var count = 0;
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < duration)
        {
            while (PeekMessage(out var message, 0, 0, 0, 1))
            {
                if (message.Message == PickerDispatcherGate.DispatchMessage)
                    count++;
                else
                    DispatchMessage(in message);
            }
            Thread.Sleep(5);
        }
        return count;
    }

    private static void RunOnOwnThread(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception error) { failure = error; }
        });
        thread.Start();
        thread.Join();
        if (failure is not null)
            throw new AggregateException(failure);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public nint Window;
        public uint Message;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(uint exStyle, string className, string? title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint window);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint window, int command);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll", EntryPoint = "PeekMessageW")]
    private static extern bool PeekMessage(out NativeMessage message, nint window, uint first, uint last, uint remove);

    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern nint DispatchMessage(in NativeMessage message);
}
