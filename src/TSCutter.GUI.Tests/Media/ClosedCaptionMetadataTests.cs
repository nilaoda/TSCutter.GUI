using FFmpeg.AutoGen.Abstractions;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;

namespace TSCutter.GUI.Tests.Media;

/// <summary>由本程序写入码流的隐藏字幕。</summary>
public sealed unsafe class ClosedCaptionMetadataTests
{
    private const AVCodecID H264 = AVCodecID.AV_CODEC_ID_H264;
    private const AVCodecID Hevc = AVCodecID.AV_CODEC_ID_HEVC;
    private const AVCodecID Av1 = AVCodecID.AV_CODEC_ID_AV1;

    [Fact]
    public void CaptionsAreWrittenAsRegisteredUserData()
    {
        byte[] captions = [0xfc, 0x94, 0x2c, 0xfa, 0, 0, 1, 0x20, 0x20];
        byte[] start = [0xb5, 0, 0x31, 0x47, 0x41, 0x39, 0x34, 3, 0x43, 0xff, 0xfc, 0x94, 0x2c, 0xfa, 0, 0];
        byte[] end = [1, 0x20, 0x20, 0xff, 0x80];
        Assert.Empty(ClosedCaptionMetadata.Create([], H264));
        // SEI 中连续两个 0 之后的 1 需要防竞争字节，OBU 不需要。
        Assert.Equal([0, 0, 1, 6, 4, 20, .. start, 3, .. end], ClosedCaptionMetadata.Create(captions, H264));
        Assert.Equal([0, 0, 1, 0x4e, 1, 4, 20, .. start, 3, .. end], ClosedCaptionMetadata.Create(captions, Hevc));
        Assert.Equal([0x2a, 22, 4, .. start, .. end], ClosedCaptionMetadata.Create(captions, Av1));
    }

    [Fact]
    public void CaptionsBeyondTheFormatLimitAreDropped()
    {
        byte[] captions = [.. Enumerable.Repeat<byte>(0xfc, 40 * 3)];
        var sei = ClosedCaptionMetadata.Create(captions, H264);
        Assert.Equal(11 + 31 * 3, sei[5]);
        Assert.Equal(0x40 | 31, sei[14]);
        Assert.Equal(4 + 2 + sei[5] + 1, sei.Length);
        var obu = ClosedCaptionMetadata.Create(captions, Av1);
        Assert.Equal(obu.Length - 2, obu[1]);
    }

    [NativeMediaTheory]
    [InlineData(H264, new byte[] { 0, 0, 0, 1, 9, 0x10, 0, 0, 1, 0x67, 1 }, new byte[] { 0, 0, 1, 0x65, 0x88 })]
    [InlineData(Hevc, new byte[] { 0, 0, 0, 1, 0x46, 1, 0x10, 0, 0, 1, 0x42, 1, 1 }, new byte[] { 0, 0, 1, 0x26, 1, 0x88 })]
    // 时间单元依次为分隔符、序列头、隐藏的参考画面与显示的画面。
    [InlineData(Av1, new byte[] { 0x12, 0, 0x0a, 1, 0, 0x32, 2, 0, 0 }, new byte[] { 0x32, 1, 0x10 })]
    [InlineData(Av1, new byte[] { 0x12, 0 }, new byte[] { 0x1a, 1, 0x80 })]
    public void CaptionsGoRightBeforeTheShownPicture(AVCodecID codec, byte[] before, byte[] picture)
    {
        FFmpegNativeBootstrapper.Initialize();
        byte[] unit = [1, 2, 3, 4, 5];
        using var packet = new Packet();
        AVPacket* raw = packet;
        Fill(raw, [.. before, .. picture]);
        ClosedCaptionMetadata.Insert(raw, unit, codec);
        Assert.Equal([.. before, .. unit, .. picture], new ReadOnlySpan<byte>(raw->data, raw->size).ToArray());
    }

    [NativeMediaTheory]
    [InlineData(H264, new byte[] { 0, 0, 0, 1, 9, 0x10, 0, 0, 1, 0x67, 1 })]
    [InlineData(Hevc, new byte[] { 0, 0, 0, 1, 0x46, 1, 0x10 })]
    [InlineData(Av1, new byte[] { 0x12, 0, 0x0a, 1, 0 })]
    public void APacketWithoutAPictureStaysUnchanged(AVCodecID codec, byte[] data)
    {
        FFmpegNativeBootstrapper.Initialize();
        using var packet = new Packet();
        AVPacket* raw = packet;
        Fill(raw, data);
        ClosedCaptionMetadata.Insert(raw, [1, 2, 3], codec);
        Assert.Equal(data, new ReadOnlySpan<byte>(raw->data, raw->size).ToArray());
    }

    private static void Fill(AVPacket* packet, byte[] data)
    {
        FFmpegException.Check(NativeMethods.av_new_packet(packet, data.Length));
        data.CopyTo(new Span<byte>(packet->data, data.Length));
    }
}
