using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg;

/// <summary>
/// 避开 Intel 显卡驱动在多个线程同时打开、关闭显卡或编码器时的错误，否则进程会直接退出。只用于 Windows。
/// 编码器的打开和关闭始终逐个进行。解码用的显卡随最后一个画面释放，关闭时机不固定，
/// 因此改为让关闭时会被错误卸载的驱动组件一直留在内存中，留住之前逐个打开。
/// 打开编码器较慢，两者分别排队，解码不必等待编码器。
/// </summary>
internal static unsafe partial class IntelDriverGate
{
    private const string Component = "IntelControlLib.dll";
    private const uint IntelVendor = 0x8086;
    private const uint PinModule = 1;
    /// <summary>驱动没有响应时最多等待的时间，超过后直接打开。</summary>
    private static readonly TimeSpan MaximumWait = TimeSpan.FromSeconds(5);
    private static readonly Lock EncoderGate = new();
    private static readonly Lock DeviceGate = new();
    /// <summary>解码用的显卡可以同时打开：组件已留住，或驱动没有响应，不能让其他显卡每次都等。</summary>
    private static volatile bool devicesUnrestricted;
    private static volatile bool intelDeviceTried;

    /// <summary>与 av_hwdevice_ctx_create 相同，用于解码。</summary>
    public static int CreateDevice(AVBufferRef** device, AVHWDeviceType type, string? name)
    {
        if (!OperatingSystem.IsWindows() || devicesUnrestricted)
            return FF.av_hwdevice_ctx_create(device, type, name, null, 0);
        var entered = DeviceGate.TryEnter(MaximumWait);
        if (!entered)
            devicesUnrestricted = true;
        try
        {
            var result = FF.av_hwdevice_ctx_create(device, type, name, null, 0);
            if (GetModuleHandleEx(PinModule, Component, out _))
                devicesUnrestricted = true;
            return result;
        }
        finally
        {
            if (entered)
                DeviceGate.Exit();
        }
    }

    /// <summary>打开或关闭 Intel 编码器前调用，完成后在同一线程释放返回值。</summary>
    public static Turn EnterEncoder()
    {
        if (!OperatingSystem.IsWindows())
            return default;
        var turn = new Turn(EncoderGate.TryEnter(MaximumWait));
        if (!devicesUnrestricted && !intelDeviceTried)
            RetainComponent();
        return turn;
    }

    /// <summary>编码器自行打开显卡，不经过 <see cref="CreateDevice"/>，先打开一次来留住组件；打不开时由编码器报错。</summary>
    private static void RetainComponent()
    {
        if (FindIntelAdapter() is { } index)
        {
            AVBufferRef* device = null;
            CreateDevice(&device, AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA, index.ToString(CultureInfo.InvariantCulture));
            FF.av_buffer_unref(&device);
        }
        intelDeviceTried = true;
    }

    /// <summary>查找 Intel 显卡的 DXGI 序号，不打开显卡；没有时返回空。</summary>
    private static int? FindIntelAdapter()
    {
        var factoryId = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
        nint factory;
        if (CreateDXGIFactory1(&factoryId, &factory) < 0)
            return null;
        try
        {
            // DXGI_ADAPTER_DESC1 开头是 128 个 UTF-16 字符的名称，随后是厂商编号。
            var description = stackalloc uint[80];
            nint adapter;
            for (var index = 0; ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)(*(void***)factory)[12])(
                     factory, (uint)index, &adapter) >= 0; index++)
            {
                var result = ((delegate* unmanaged[Stdcall]<nint, uint*, int>)(*(void***)adapter)[10])(adapter, description);
                Marshal.Release(adapter);
                if (result >= 0 && description[64] == IntelVendor)
                    return index;
            }
            return null;
        }
        finally
        {
            Marshal.Release(factory);
        }
    }

    internal readonly ref struct Turn(bool entered)
    {
        public void Dispose()
        {
            if (entered)
                EncoderGate.Exit();
        }
    }

    [LibraryImport("dxgi.dll")]
    private static partial int CreateDXGIFactory1(Guid* id, nint* factory);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleExW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetModuleHandleEx(uint flags, string name, out nint module);
}
