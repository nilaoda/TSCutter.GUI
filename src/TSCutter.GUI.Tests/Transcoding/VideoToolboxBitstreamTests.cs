using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Media;
using TSCutter.FFmpeg.Transcoding;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.GUI.Tests.Transcoding;

/// <summary>VideoToolbox 输出的修正；码流由测试写出，不需要 macOS。</summary>
public sealed unsafe class VideoToolboxBitstreamTests
{
    private static readonly AVRational Rate = new() { num = 60000, den = 1001 };

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 6)]
    [InlineData(true, 30)]
    [InlineData(true, 500)]
    public void FrameRateIsAddedWithoutChangingOtherFields(bool vui, int bufferedPictures)
    {
        var timed = H264Splice.WithFrameRate(Sps(vui, timing: false, bufferedPictures), Rate);
        // 没有 VUI 时补上的 VUI 只含帧率。
        Assert.Equal(vui ? Sps(true, true, bufferedPictures) : Sps(true, true, null, colors: false), timed);
        Assert.Equal((1001u, 120000u, true), H264Splice.ReadTiming(timed!));
        // 已有定时信息时保持原样。
        Assert.Null(H264Splice.WithFrameRate(timed, Rate));
    }

    [Fact]
    public void AFrameRateIsNotAddedToInvalidParameterSets()
    {
        var sps = Sps(true, false, 4);
        Assert.Null(H264Splice.WithFrameRate(sps.AsSpan(0, 5), Rate));
        Assert.Null(H264Splice.WithFrameRate([0x67, 0, 0, 0], Rate));
        Assert.Null(H264Splice.WithFrameRate(sps, new() { num = 0, den = 1 }));
        Assert.Null(H264Splice.WithFrameRate([0x68, .. sps[1..]], Rate));
    }

    [NativeRuntimeFact]
    public void KeyFramesAndTheGlobalHeaderReceiveTheFrameRate()
    {
        byte[] source = Sps(true, false, 4), timed = Sps(true, true, 4), pps = [0x68, 0xEE, 0x3C, 0x80], picture = [0x65, 1, 2, 3];
        using var packet = Create([0, 0, 0, 1, 9, 0xF0, 0, 0, 1, .. source, 0, 0, 0, 1, .. pps, 0, 0, 1, .. picture]);
        AVPacket* raw = packet;
        var original = Read(raw);
        VideoToolboxBitstream.AddFrameRate(raw, Rate);
        Assert.Equal(original, Read(raw));

        raw->flags |= ffmpeg.AV_PKT_FLAG_KEY;
        raw->pts = 7;
        VideoToolboxBitstream.AddFrameRate(raw, Rate);
        Assert.Equal((byte[])[0, 0, 0, 1, 9, 0xF0, 0, 0, 1, .. timed, 0, 0, 0, 1, .. pps, 0, 0, 1, .. picture], Read(raw));
        Assert.Equal((7L, ffmpeg.AV_PKT_FLAG_KEY), (raw->pts, raw->flags));

        var context = FF.avcodec_alloc_context3(null);
        try
        {
            context->framerate = Rate;
            // 没有全局头。
            VideoToolboxBitstream.AddFrameRate(context);
            Assert.True(context->extradata == null);

            byte[] header = [0, 0, 0, 1, .. source, 0, 0, 0, 1, .. pps];
            context->extradata = (byte*)FF.av_mallocz((ulong)header.Length + ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE);
            context->extradata_size = header.Length;
            header.CopyTo(new Span<byte>(context->extradata, header.Length));
            VideoToolboxBitstream.AddFrameRate(context);
            Assert.Equal((byte[])[0, 0, 0, 1, .. timed, 0, 0, 0, 1, .. pps], new ReadOnlySpan<byte>(context->extradata, context->extradata_size).ToArray());
        }
        finally { FF.avcodec_free_context(&context); }
    }

    [NativeRuntimeFact]
    public void OnlyDolbyVisionUnitsAreRemoved()
    {
        // 类型依次为 AUD、VPS、画面和杜比视界，每个 NAL 头两个字节。
        byte[] aud = [0, 0, 0, 1, 70, 1, 0x50], vps = [0, 0, 1, 64, 1, 9, 9], picture = [0, 0, 0, 1, 2, 1, 5, 6, 7], dolby = [0, 0, 1, 124, 1, 25, 8, 8];
        Check([.. aud, .. vps, .. picture, .. dolby], [.. aud, .. vps, .. picture]);
        Check([.. aud, .. dolby, .. vps, .. dolby, .. picture], [.. aud, .. vps, .. picture]);
        Check([.. dolby, .. picture], picture);
        Check([.. aud, .. picture], [.. aud, .. picture]);

        static void Check(byte[] data, byte[] expected)
        {
            using var packet = Create(data);
            AVPacket* raw = packet;
            VideoToolboxBitstream.RemoveDolbyVision(raw);
            Assert.Equal(expected, Read(raw));
            Assert.All(new ReadOnlySpan<byte>(raw->data + raw->size, ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE).ToArray(), value => Assert.Equal(0, value));
        }
    }

    private static Packet Create(byte[] data)
    {
        var packet = new Packet();
        AVPacket* raw = packet;
        FFmpegException.Check(FF.av_new_packet(raw, data.Length));
        data.CopyTo(new Span<byte>(raw->data, raw->size));
        return packet;
    }

    private static byte[] Read(AVPacket* packet) => new ReadOnlySpan<byte>(packet->data, packet->size).ToArray();

    // High 档次 1920×1080 逐行；bufferedPictures 为空时没有码流限制信息，不同的值使后面内容的位数不同。
    private static byte[] Sps(bool vui, bool timing, int? bufferedPictures, bool colors = true)
    {
        var rbsp = new byte[128];
        var w = new H264Splice.BitWriter(rbsp);
        w.WriteBits(0x640028, 24);
        w.WriteUe(0);
        w.WriteUe(1);
        w.WriteUe(0);
        w.WriteUe(0);
        w.WriteBits(0, 2);
        w.WriteUe(0);
        w.WriteUe(0);
        w.WriteUe(2);
        w.WriteUe(4);
        w.WriteBits(0, 1);
        w.WriteUe(119);
        w.WriteUe(67);
        w.WriteBits(0b11, 2);
        w.WriteBits(1, 1);
        w.WriteUe(0);
        w.WriteUe(0);
        w.WriteUe(0);
        w.WriteUe(4);
        w.WriteBits(vui ? 1u : 0, 1);
        if (vui)
        {
            w.WriteBits(0, 2);
            w.WriteBits(colors ? 1u : 0, 1);
            if (colors)
            {
                // 视频格式、有限范围，BT.709。
                w.WriteBits(0b101_0_1, 5);
                w.WriteBits(0x010101, 24);
            }
            w.WriteBits(0, 1);
            w.WriteBits(timing ? 1u : 0, 1);
            if (timing)
            {
                w.WriteBits(1001, 32);
                w.WriteBits(120000, 32);
                w.WriteBits(1, 1);
            }
            w.WriteBits(0, 3);
            w.WriteBits(bufferedPictures is null ? 0u : 1, 1);
            if (bufferedPictures is { } pictures)
            {
                w.WriteBits(1, 1);
                foreach (var value in new[] { 2, 1, 16, 16, 2, pictures })
                    w.WriteUe((uint)value);
            }
        }
        w.WriteBits(1, 1);
        while (w.Position % 8 != 0)
            w.WriteBits(0, 1);
        var escaped = new byte[H264Splice.MaxEscapedLength(w.Position / 8) + 1];
        escaped[0] = 0x67;
        return escaped.AsSpan(0, 1 + H264Splice.Escape(rbsp.AsSpan(0, w.Position / 8), escaped.AsSpan(1))).ToArray();
    }
}
