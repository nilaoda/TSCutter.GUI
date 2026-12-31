using System.Runtime.InteropServices;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Transcoding;
using TSCutter.GUI.Rendering.Gpu;
using Xunit;

namespace TSCutter.GUI.Tests.FFmpeg;

public sealed partial class IntelDriverGateTests
{
    [NativeMediaTheory]
    [HardwareInlineData(TranscodeVideoEncoder.Intel, TranscodeVideoCodec.H264)]
    public async Task EncodersWaitWhileAnotherOneIsOpening(TranscodeVideoEncoder encoder, TranscodeVideoCodec codec)
    {
        if (!OperatingSystem.IsWindows())
            return;
        Task<bool> encoding;
        using (IntelDriverGate.EnterEncoder())
        {
            encoding = Task.Run(() => HardwareEncoderProbe.CanEncode(new(encoder, codec, TenBit: false)));
            Thread.Sleep(1500);
            Assert.False(encoding.IsCompleted);
        }
        Assert.True(await encoding);
    }

    /// <summary>解码用的显卡关闭后驱动组件不能被卸载，否则其他线程同时使用显卡时进程会直接退出。</summary>
    [NativeMediaTheory]
    [HardwareInlineData(TranscodeVideoEncoder.Intel, TranscodeVideoCodec.H264)]
    public void DriverStaysLoadedAfterHardwareDecoding(TranscodeVideoEncoder encoder, TranscodeVideoCodec codec)
    {
        if (!OperatingSystem.IsWindows())
            return;
        Assert.Equal((TranscodeVideoEncoder.Intel, TranscodeVideoCodec.H264), (encoder, codec));
        var adapter = WindowsD3D11.EnumerateAdapters().First(adapter => adapter.Vendor == 0x8086);
        using (var decoder = new CodecContext(Codec.FindDecoders(AVCodecID.AV_CODEC_ID_H264).First()))
            decoder.AttachHardwareDevice(AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA, adapter.Index.ToString());

        Assert.NotEqual(0, GetModuleHandle("IntelControlLib.dll"));
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandle(string name);
}
