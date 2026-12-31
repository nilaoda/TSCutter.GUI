using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Media;
using TSCutter.FFmpeg.Transcoding;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;

namespace TSCutter.GUI.Tests.Transcoding;

/// <summary>由本程序写入码流的隐藏字幕。</summary>
public sealed unsafe class ClosedCaptionSeiTests
{
    [Fact]
    public void CaptionsAreWrittenAsRegisteredUserData()
    {
        Assert.Empty(ClosedCaptionSei.Create([], hevc: false));
        // 连续两个 0 之后的 1 需要防竞争字节。
        byte[] body = [4, 20, 0xb5, 0, 0x31, 0x47, 0x41, 0x39, 0x34, 3, 0x43, 0xff, 0xfc, 0x94, 0x2c, 0xfa, 0, 0, 3, 1, 0x20, 0x20, 0xff, 0x80];
        Assert.Equal([0, 0, 1, 6, .. body], ClosedCaptionSei.Create([0xfc, 0x94, 0x2c, 0xfa, 0, 0, 1, 0x20, 0x20], hevc: false));
        Assert.Equal([0, 0, 1, 0x4e, 1, .. body], ClosedCaptionSei.Create([0xfc, 0x94, 0x2c, 0xfa, 0, 0, 1, 0x20, 0x20], hevc: true));
    }

    [Fact]
    public void CaptionsBeyondTheFormatLimitAreDropped()
    {
        var sei = ClosedCaptionSei.Create([.. Enumerable.Repeat<byte>(0xfc, 40 * 3)], hevc: false);
        Assert.Equal(11 + 31 * 3, sei[5]);
        Assert.Equal(0x40 | 31, sei[14]);
        Assert.Equal(4 + 2 + sei[5] + 1, sei.Length);
    }

    [NativeMediaTheory]
    [InlineData(false, new byte[] { 0, 0, 0, 1, 9, 0x10, 0, 0, 1, 0x67, 1 }, new byte[] { 0, 0, 1, 0x65, 0x88 })]
    [InlineData(true, new byte[] { 0, 0, 0, 1, 0x46, 1, 0x10, 0, 0, 1, 0x42, 1, 1 }, new byte[] { 0, 0, 1, 0x26, 1, 0x88 })]
    public void TheMessageGoesRightBeforeThePicture(bool hevc, byte[] headers, byte[] picture)
    {
        FFmpegNativeBootstrapper.Initialize();
        byte[] message = [0, 0, 1, 6, 4];
        using var packet = new Packet();
        AVPacket* raw = packet;
        Fill(raw, [.. headers, .. picture]);
        Assert.True(VideoBitstream.InsertBeforePicture(raw, message, hevc));
        Assert.Equal([.. headers, .. message, .. picture], new ReadOnlySpan<byte>(raw->data, raw->size).ToArray());

        packet.Unref();
        Fill(raw, headers);
        Assert.False(VideoBitstream.InsertBeforePicture(raw, message, hevc));
        Assert.Equal(headers, new ReadOnlySpan<byte>(raw->data, raw->size).ToArray());
    }

    private static void Fill(AVPacket* packet, byte[] data)
    {
        FFmpegException.Check(NativeMethods.av_new_packet(packet, data.Length));
        data.CopyTo(new Span<byte>(packet->data, data.Length));
    }
}
