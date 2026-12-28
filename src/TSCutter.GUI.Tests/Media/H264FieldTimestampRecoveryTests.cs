using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Media;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.GUI.Tests.Media;

public sealed class H264FieldTimestampRecoveryTests
{
    // 场编码（PAFF）的一帧顶场与底场；两场的 frame_num 相同、场性互补。
    private static readonly byte[] TopField = Convert.FromHexString("0000010910000001674D000ADA648000000168CE388000000165B8521A");
    private static readonly byte[] BottomField = Convert.FromHexString("000001091000000165B8721A");

    [NativeRuntimeFact]
    public unsafe void ComplementarySecondFieldKeepingThePesPositionGetsTheFirstFieldTimestamp()
    {
        // 有些素材解析器拆出同 PES 的第二场时，位置不是 -1，而是沿用第一场所在的 PES 位置。
        var recovery = new H264FieldTimestampRecovery(1800, TopField);
        using var first = CreatePacket(TopField, 90_000, 88_200, 4096);
        using var second = CreatePacket(BottomField, FF.AV_NOPTS_VALUE, FF.AV_NOPTS_VALUE, 4096);
        recovery.Observe(first);
        recovery.Observe(second);
        var raw = (AVPacket*)second;
        Assert.Equal(91_800, raw->pts);
        Assert.Equal(90_000, raw->dts);
    }

    private static Packet CreatePacket(byte[] data, long pts, long dts, long position)
    {
        var packet = new Packet();
        unsafe
        {
            AVPacket* raw = packet;
            FFmpegException.Check(FF.av_new_packet(raw, data.Length));
            data.CopyTo(new Span<byte>(raw->data, data.Length));
            raw->pts = pts;
            raw->dts = dts;
            raw->duration = 1800;
            raw->pos = position;
        }
        return packet;
    }
}
