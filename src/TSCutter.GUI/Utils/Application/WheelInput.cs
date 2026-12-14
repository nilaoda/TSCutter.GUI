using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace TSCutter.GUI.Utils.Application;

/// <summary>读取原生或远程滚轮输入的连续滚动与手势信息。</summary>
internal static class WheelInput
{
    // WebUI 同步分发输入时提供滚动单位与浏览器时间；调用方处理后恢复，避免影响后续事件。
    [ThreadStatic]
    internal static (TopLevel Root, bool Precise, ulong? Timestamp)? RemoteInput;

    public static (bool Precise, ulong Phase, bool Momentum, ulong? Timestamp) Read(Control control, ulong timestamp)
    {
        var root = TopLevel.GetTopLevel(control);
        if (RemoteInput is { } remote && ReferenceEquals(remote.Root, root))
            return (remote.Precise, 0, false, remote.Timestamp);
        if (!OperatingSystem.IsMacOS() || root?.TryGetPlatformHandle() is not { HandleDescriptor: "NSWindow" } handle)
            return default;
        var app = Native.GetObject(Native.ApplicationClass, Native.SharedApplicationSelector);
        var input = ReadEvent(Native.GetObject(app, Native.CurrentEventSelector), handle.Handle, timestamp);
        return (input.Precise, input.Phase, input.Momentum, null);
    }

    internal static (bool Precise, ulong Phase, bool Momentum) ReadEvent(IntPtr ev, IntPtr window, ulong timestamp)
    {
        if (ev == IntPtr.Zero || Native.GetInteger(ev, Native.TypeSelector) != 22 ||
            Native.GetObject(ev, Native.WindowSelector) != window ||
            (ulong)(Native.GetDouble(ev, Native.TimestampSelector) * 1000) != timestamp ||
            Native.GetBool(ev, Native.PreciseSelector) == 0)
            return default;
        var phase = Native.GetInteger(ev, Native.PhaseSelector);
        var momentum = Native.GetInteger(ev, Native.MomentumPhaseSelector) != 0;
        return (true, phase, momentum);
    }

    // AppKit 同步分发滚轮输入；核对窗口和时间戳，避免将其他原生事件用于合成输入。
    private static class Native
    {
        private const string Library = "/usr/lib/libobjc.dylib";
        public static readonly IntPtr ApplicationClass = GetClass("NSApplication");
        public static readonly IntPtr SharedApplicationSelector = Selector("sharedApplication");
        public static readonly IntPtr CurrentEventSelector = Selector("currentEvent");
        public static readonly IntPtr TypeSelector = Selector("type");
        public static readonly IntPtr WindowSelector = Selector("window");
        public static readonly IntPtr TimestampSelector = Selector("timestamp");
        public static readonly IntPtr PreciseSelector = Selector("hasPreciseScrollingDeltas");
        public static readonly IntPtr PhaseSelector = Selector("phase");
        public static readonly IntPtr MomentumPhaseSelector = Selector("momentumPhase");

        [DllImport(Library, EntryPoint = "objc_getClass")]
        private static extern IntPtr GetClass(string name);
        [DllImport(Library, EntryPoint = "sel_registerName")]
        private static extern IntPtr Selector(string name);
        [DllImport(Library, EntryPoint = "objc_msgSend")]
        public static extern IntPtr GetObject(IntPtr target, IntPtr selector);
        [DllImport(Library, EntryPoint = "objc_msgSend")]
        public static extern double GetDouble(IntPtr target, IntPtr selector);
        [DllImport(Library, EntryPoint = "objc_msgSend")]
        public static extern byte GetBool(IntPtr target, IntPtr selector);
        [DllImport(Library, EntryPoint = "objc_msgSend")]
        public static extern ulong GetInteger(IntPtr target, IntPtr selector);
    }
}
