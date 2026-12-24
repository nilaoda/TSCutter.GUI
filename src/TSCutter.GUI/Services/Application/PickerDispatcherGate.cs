using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;

namespace TSCutter.GUI.Services.Application;

/// <summary>
/// Windows 创建文件对话框后，要等所属线程的消息队列空闲才显示它，而所属窗口在此之前已被禁用。
/// 界面任务接连不断时队列一直不空，对话框就始终不出现。这里在对话框已创建但尚未显示期间，
/// 暂不处理 Avalonia 的界面任务，显示后立即继续；其他窗口消息不受影响。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class PickerDispatcherGate : IDisposable
{
    // Avalonia 用这一组参数通知界面线程处理排队的任务，处理之前不会重复通知。
    internal const uint DispatchMessage = 0x0400;
    internal static readonly nint DispatchW = unchecked((int)0xdeadbeaf);
    internal const nint DispatchL = 0x12345678;
    private const uint TimerMessage = 0x0113;
    private const nint DispatcherTimerId = 1;
    private const int GetMessageHook = 3;
    private const uint OwnerWindow = 4;
    private const int ShowCommand = 5;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(15);
    // 队列空闲后仍未显示时主动显示；一直不出现则恢复界面任务，不无限期停住界面。
    private static readonly TimeSpan ForceShowAfter = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan MaximumHold = TimeSpan.FromSeconds(10);

    // 钩子回调没有上下文参数；同一时间只有一个对话框在打开。
    private static PickerDispatcherGate? s_current;

    private readonly Lock _gate = new();
    private readonly nint _owner;
    private readonly uint _thread;
    private readonly nint _hook;
    private readonly CancellationTokenSource _stop = new();
    private bool _holding;
    private nint _heldWindow;

    private PickerDispatcherGate(nint owner)
    {
        _owner = owner;
        _thread = GetCurrentThreadId();
        _hook = SetWindowsHookEx(GetMessageHook, &OnMessage, 0, _thread);
        if (_hook != 0)
            _ = WatchAsync(_stop.Token);
    }

    /// <summary>在界面线程上开始；已有对话框正在打开时返回 null。</summary>
    internal static PickerDispatcherGate? Enter(nint owner)
    {
        if (owner == 0 || s_current is not null)
            return null;
        return s_current = new PickerDispatcherGate(owner);
    }

    public void Dispose()
    {
        _stop.Cancel();
        SetHolding(false);
        if (_hook != 0)
            UnhookWindowsHookEx(_hook);
        Interlocked.CompareExchange(ref s_current, null, this);
    }

    private async Task WatchAsync(CancellationToken token)
    {
        long hiddenSince = 0;
        var forced = false;
        while (!token.IsCancellationRequested)
        {
            var dialog = FindDialog();
            if (dialog != 0 && IsWindowVisible(dialog))
            {
                SetHolding(false);
                return;
            }
            if (dialog != 0)
            {
                if (hiddenSince == 0)
                    hiddenSince = Environment.TickCount64;
                var hidden = TimeSpan.FromMilliseconds(Environment.TickCount64 - hiddenSince);
                if (hidden >= MaximumHold)
                {
                    SetHolding(false);
                    return;
                }
                if (!token.IsCancellationRequested)
                    SetHolding(true);
                if (!forced && hidden >= ForceShowAfter)
                {
                    forced = true;
                    ShowWindowAsync(dialog, ShowCommand);
                    SetForegroundWindow(dialog);
                }
            }
            else
                SetHolding(false);
            await Task.Delay(PollInterval, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private void SetHolding(bool holding)
    {
        nint release;
        lock (_gate)
        {
            // 结束后不能再开始，否则最后一次通知会丢失。
            _holding = holding && !_stop.IsCancellationRequested;
            if (_holding)
                return;
            release = _heldWindow;
            _heldWindow = 0;
        }
        if (release != 0)
            PostMessage(release, DispatchMessage, DispatchW, DispatchL);
    }

    // 由所属窗口拥有的系统对话框。
    private nint FindDialog()
    {
        var search = new DialogSearch { Owner = _owner };
        EnumThreadWindows(_thread, &OnWindow, &search);
        return search.Dialog;
    }

    private struct DialogSearch
    {
        public nint Owner;
        public nint Dialog;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int OnWindow(nint window, DialogSearch* search)
    {
        if (GetWindow(window, OwnerWindow) != search->Owner || !ClassNameStartsWith(window, "#32770"))
            return 1;
        search->Dialog = window;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint OnMessage(int code, nint removed, NativeMessage* message)
    {
        // PM_REMOVE：只处理真正取出的消息，预览队列时不改动。
        if (code == 0 && (removed & 1) != 0 && s_current is { } current)
            current.Hold(message);
        return CallNextHookEx(0, code, removed, (nint)message);
    }

    private void Hold(NativeMessage* message)
    {
        var dispatch = message->Message == DispatchMessage && message->WParam == DispatchW && message->LParam == DispatchL;
        if (!dispatch && (message->Message != TimerMessage || message->WParam != DispatcherTimerId))
            return;
        lock (_gate)
        {
            if (!_holding)
                return;
            if (dispatch)
                _heldWindow = message->Window;
            // Avalonia 的定时器同样会处理排队的任务；它会重复触发，不需要补发。
            else if (!ClassNameStartsWith(message->Window, "AvaloniaMessageWindow"))
                return;
            message->Message = 0;
        }
    }

    private static bool ClassNameStartsWith(nint window, string prefix)
    {
        var name = stackalloc char[64];
        var length = GetClassName(window, name, 64);
        return new ReadOnlySpan<char>(name, Math.Max(length, 0)).StartsWith(prefix, StringComparison.Ordinal);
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

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("user32.dll", EntryPoint = "SetWindowsHookExW")]
    private static partial nint SetWindowsHookEx(int type, delegate* unmanaged[Stdcall]<int, nint, NativeMessage*, nint> callback,
        nint module, uint thread);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnhookWindowsHookEx(nint hook);

    [LibraryImport("user32.dll")]
    private static partial nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumThreadWindows(uint thread, delegate* unmanaged[Stdcall]<nint, DialogSearch*, int> callback,
        DialogSearch* state);

    [LibraryImport("user32.dll")]
    private static partial nint GetWindow(nint window, uint relation);

    [LibraryImport("user32.dll", EntryPoint = "GetClassNameW")]
    private static partial int GetClassName(nint window, char* name, int capacity);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindowAsync(nint window, int command);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessage(nint window, uint message, nint wParam, nint lParam);
}
