using System;
using System.Collections.Generic;
using System.IO;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Media;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;

namespace TSCutter.GUI.Tests.Preview;

public sealed class ScanTypeProbeTests
{
    private const int Log2MaxFrameNum = 4;

    [Fact]
    public void FieldPairsGiveSeparatedFieldsAndSkipTheUnpairedFirstField()
    {
        foreach (var bottomFirst in new[] { false, true })
        {
            var probe = new ScanTypeProbe(AVCodecID.AV_CODEC_ID_H264);
            probe.ReadPacket(AnnexB(Sps(frameMbsOnly: false, mbaff: false), Pps()));
            // 录像从上一对场的第二场开始：单独的这一场与后面的场序相反，不应计入。
            probe.ReadPacket(AnnexB(Slice(field: true, bottom: !bottomFirst, frameNum: 0)));
            for (var frame = 1; frame <= 5; frame++)
            {
                probe.ReadPacket(AnnexB(Slice(field: true, bottom: bottomFirst, frameNum: frame)));
                probe.ReadPacket(AnnexB(Slice(field: true, bottom: !bottomFirst, frameNum: frame)));
            }
            Assert.Equal(new ScanDescription("Interlaced", "Separated fields",
                bottomFirst ? "Bottom Field First" : "Top Field First", null), probe.Describe(AVFieldOrder.AV_FIELD_UNKNOWN));
        }
    }

    [Fact]
    public void MbaffFramesTakeTheFieldOrderMostPicturesSignal()
    {
        var probe = new ScanTypeProbe(AVCodecID.AV_CODEC_ID_H264);
        // SPS 带 HRD 延迟字段，pic_struct 要跳过两个延迟才能读到。
        probe.ReadConfiguration(AnnexB(Sps(frameMbsOnly: false, mbaff: true, picStruct: true, hrd: true), Pps()));
        var picStructs = new[] { 3, 3, 4, 4, 4, 4, 4 };
        for (var frame = 0; frame < picStructs.Length; frame++)
            probe.ReadPacket(AnnexB(PicTiming(picStructs[frame], hrd: true), Slice(field: false, bottom: false, frameNum: frame)));
        Assert.Equal(new ScanDescription("MBAFF", "Interleaved fields", "Bottom Field First", null),
            probe.Describe(AVFieldOrder.AV_FIELD_TT));
    }

    [Fact]
    public void FrameOnlyStreamsAreProgressiveUnlessPicStructSaysInterleaved()
    {
        var progressive = new ScanTypeProbe(AVCodecID.AV_CODEC_ID_H264);
        progressive.ReadPacket(AnnexB(Sps(frameMbsOnly: true, mbaff: false), Pps(), Slice(field: false, bottom: false, frameNum: 0, frameMbsOnly: true)));
        Assert.Equal(new ScanDescription("Progressive", null, null, null), progressive.Describe(AVFieldOrder.AV_FIELD_TT));

        var interleaved = new ScanTypeProbe(AVCodecID.AV_CODEC_ID_H264);
        interleaved.ReadPacket(AnnexB(Sps(frameMbsOnly: true, mbaff: false, picStruct: true), Pps()));
        interleaved.ReadPacket(AnnexB(PicTiming(3, hrd: false), Slice(field: false, bottom: false, frameNum: 0, frameMbsOnly: true)));
        Assert.Equal(new ScanDescription("Interlaced", "Interleaved fields", "Top Field First", "Frame"),
            interleaved.Describe(AVFieldOrder.AV_FIELD_PROGRESSIVE));
    }

    [Fact]
    public void Mpeg2FollowsThePictureCodingExtension()
    {
        var interlaced = new ScanTypeProbe(AVCodecID.AV_CODEC_ID_MPEG2VIDEO);
        interlaced.ReadConfiguration(SequenceHeader(progressiveSequence: false));
        for (var frame = 0; frame < 4; frame++)
            interlaced.ReadPacket(Picture(frame, top: false, repeat: false, progressive: false));
        Assert.Equal(new ScanDescription("Interlaced", null, "Bottom Field First", "Frame"),
            interlaced.Describe(AVFieldOrder.AV_FIELD_UNKNOWN));

        // 2:3 下拉：逐行帧按上场、下场交替，每隔一帧重复首场。
        var pulldown = new ScanTypeProbe(AVCodecID.AV_CODEC_ID_MPEG2VIDEO);
        pulldown.ReadPacket(SequenceHeader(progressiveSequence: false));
        for (var frame = 0; frame < 8; frame++)
            pulldown.ReadPacket(Picture(frame, top: frame % 4 < 2, repeat: frame % 2 == 1, progressive: true));
        Assert.Equal(new ScanDescription("Progressive", null, "2:3 Pulldown", null), pulldown.Describe(AVFieldOrder.AV_FIELD_UNKNOWN));

        // 逐行帧与隔行帧混合时不给出扫描方式。
        var mixed = new ScanTypeProbe(AVCodecID.AV_CODEC_ID_MPEG2VIDEO);
        mixed.ReadPacket(SequenceHeader(progressiveSequence: false));
        mixed.ReadPacket(Picture(0, top: true, repeat: false, progressive: true));
        mixed.ReadPacket(Picture(1, top: true, repeat: false, progressive: false));
        Assert.Equal(default, mixed.Describe(AVFieldOrder.AV_FIELD_TT));

        // 只有序列头、没有序列扩展的是 MPEG-1。
        var mpeg1 = new ScanTypeProbe(AVCodecID.AV_CODEC_ID_MPEG2VIDEO);
        mpeg1.ReadPacket([0, 0, 1, 0xB3, 0x16, 0x01, 0x20, 0x13, 0xFF, 0xFF, 0xE0, 0x18]);
        Assert.Equal(new ScanDescription("Progressive", null, null, null), mpeg1.Describe(AVFieldOrder.AV_FIELD_UNKNOWN));
    }

    [Fact]
    public void OtherCodecsOnlyReportInterlacingFromFFmpeg()
    {
        // AV1、VP9 没有隔行编码，FFmpeg 不知道场序时也是逐行。
        Assert.Equal(new ScanDescription("Progressive", null, null, null),
            ScanTypeProbe.FromFieldOrder(AVFieldOrder.AV_FIELD_UNKNOWN, AVCodecID.AV_CODEC_ID_AV1));
        Assert.Equal(new ScanDescription("Progressive", null, null, null),
            ScanTypeProbe.FromFieldOrder(AVFieldOrder.AV_FIELD_PROGRESSIVE, AVCodecID.AV_CODEC_ID_VP9));
        Assert.Equal(default, ScanTypeProbe.FromFieldOrder(AVFieldOrder.AV_FIELD_PROGRESSIVE, AVCodecID.AV_CODEC_ID_VC1));
        Assert.Equal(new ScanDescription("Progressive", null, null, null),
            ScanTypeProbe.FromFieldOrder(AVFieldOrder.AV_FIELD_PROGRESSIVE, AVCodecID.AV_CODEC_ID_H264));
        // TB 表示先显示下场。
        Assert.Equal(new ScanDescription("Interlaced", null, "Bottom Field First", null),
            ScanTypeProbe.FromFieldOrder(AVFieldOrder.AV_FIELD_TB, AVCodecID.AV_CODEC_ID_VC1));
        Assert.Equal(default, ScanTypeProbe.FromFieldOrder(AVFieldOrder.AV_FIELD_UNKNOWN, AVCodecID.AV_CODEC_ID_H264));
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData("interlaced.ts", "MBAFF", "Interleaved fields", "Bottom Field First", null)]
    [InlineData("mpeg2.ts", "Interlaced", null, "Top Field First", "Frame")]
    [InlineData("mpeg2-422.ts", "Interlaced", null, "Bottom Field First", "Frame")]
    [InlineData("h264.ts", "Progressive", null, null, null)]
    [InlineData("hevc-cra.mp4", "Progressive", null, null, null)]
    [InlineData("av1.mp4", "Progressive", null, null, null)]
    [InlineData("vp9.mkv", "Progressive", null, null, null)]
    public void ReportListsScanFieldsAfterBitDepth(string name, string scanType, string? storeMethod, string? scanOrder,
        string? pictureStructure)
    {
        var text = MediaInfoBuilder.Build(Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name))
            .ReplaceLineEndings("\n");
        var video = text[text.IndexOf("\nVideo", StringComparison.Ordinal)..];
        video = video[..video.IndexOf("\n\n", StringComparison.Ordinal)];
        var lines = new List<string>(video.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        var bitDepth = lines.FindIndex(line => line.StartsWith("Bit depth", StringComparison.Ordinal));
        var expected = new List<string> { Field("Scan type", scanType) };
        if (storeMethod is not null) expected.Add(Field("Scan type, store method", storeMethod));
        if (scanOrder is not null) expected.Add(Field("Scan order", scanOrder));
        if (pictureStructure is not null) expected.Add(Field("Format settings, picture structure", pictureStructure));
        Assert.True(bitDepth >= 0);
        Assert.Equal(expected, lines.GetRange(bitDepth + 1, expected.Count));
        Assert.Single(lines, line => line.StartsWith("Scan type ", StringComparison.Ordinal));

        static string Field(string name, string value) => name.PadRight(35) + ": " + value;
    }

    private delegate void Syntax(ref H264Splice.BitWriter writer);

    private static byte[] AnnexB(params byte[][] nals)
    {
        var data = new List<byte>();
        foreach (var nal in nals)
        {
            data.AddRange([0, 0, 0, 1]);
            data.AddRange(nal);
        }
        return [.. data];
    }

    private static byte[] Nal(int header, Syntax body)
    {
        var rbsp = new byte[256];
        var writer = new H264Splice.BitWriter(rbsp);
        body(ref writer);
        var length = writer.Position / 8;
        var escaped = new byte[H264Splice.MaxEscapedLength(length) + 1];
        escaped[0] = (byte)header;
        return escaped.AsSpan(0, 1 + H264Splice.Escape(rbsp.AsSpan(0, length), escaped.AsSpan(1))).ToArray();
    }

    private static void Trailing(ref H264Splice.BitWriter w)
    {
        w.WriteBits(1, 1);
        while (w.Position % 8 != 0)
            w.WriteBits(0, 1);
    }

    // High 档次 4:2:0、POC 类型 0；可带 VUI 的 pic_struct_present_flag 与 NAL HRD（延迟长度 24 与 16 位）。
    private static byte[] Sps(bool frameMbsOnly, bool mbaff, bool picStruct = false, bool hrd = false) =>
        Nal(0x67, (ref H264Splice.BitWriter w) =>
        {
            w.WriteBits(100, 8);
            w.WriteBits(0, 8);
            w.WriteBits(40, 8);
            w.WriteUe(0);
            w.WriteUe(1);
            w.WriteUe(0);
            w.WriteUe(0);
            w.WriteBits(0, 1);
            w.WriteBits(0, 1);
            w.WriteUe(Log2MaxFrameNum - 4);
            w.WriteUe(0);
            w.WriteUe(0);
            w.WriteUe(4);
            w.WriteBits(0, 1);
            w.WriteUe(119);
            w.WriteUe(33);
            w.WriteBits(frameMbsOnly ? 1u : 0, 1);
            if (!frameMbsOnly)
                w.WriteBits(mbaff ? 1u : 0, 1);
            w.WriteBits(1, 1);
            w.WriteBits(0, 1);
            w.WriteBits(picStruct ? 1u : 0, 1);
            if (picStruct)
            {
                w.WriteBits(0, 4);
                w.WriteBits(1, 1);
                w.WriteBits(1, 32);
                w.WriteBits(50, 32);
                w.WriteBits(1, 1);
                w.WriteBits(hrd ? 1u : 0, 1);
                if (hrd)
                {
                    w.WriteUe(0);
                    w.WriteBits(0, 4);
                    w.WriteBits(0, 4);
                    w.WriteUe(999);
                    w.WriteUe(999);
                    w.WriteBits(0, 1);
                    w.WriteBits(23, 5);
                    w.WriteBits(23, 5);
                    w.WriteBits(15, 5);
                    w.WriteBits(24, 5);
                }
                w.WriteBits(0, 1);
                if (hrd)
                    w.WriteBits(0, 1);
                w.WriteBits(1, 1);
                w.WriteBits(0, 1);
            }
            Trailing(ref w);
        });

    private static byte[] Pps() => Nal(0x68, (ref H264Splice.BitWriter w) =>
    {
        w.WriteUe(0);
        w.WriteUe(0);
        w.WriteBits(0, 1);
        w.WriteBits(0, 1);
        w.WriteUe(0);
        w.WriteUe(0);
        w.WriteUe(0);
        w.WriteBits(0, 1);
        w.WriteBits(0, 2);
        w.WriteUe(0);
        w.WriteUe(0);
        w.WriteUe(0);
        w.WriteBits(1, 1);
        w.WriteBits(0, 1);
        w.WriteBits(0, 1);
        Trailing(ref w);
    });

    // P 切片头到 pic_order_cnt_lsb 为止，场标志之后的字段不影响扫描方式。
    private static byte[] Slice(bool field, bool bottom, int frameNum, bool frameMbsOnly = false) =>
        Nal(0x21, (ref H264Splice.BitWriter w) =>
        {
            w.WriteUe(0);
            w.WriteUe(5);
            w.WriteUe(0);
            w.WriteBits((uint)frameNum, Log2MaxFrameNum);
            if (!frameMbsOnly)
            {
                w.WriteBits(field ? 1u : 0, 1);
                if (field)
                    w.WriteBits(bottom ? 1u : 0, 1);
            }
            w.WriteBits((uint)(frameNum * 4 + (bottom ? 1 : 0)), 4);
            Trailing(ref w);
        });

    private static byte[] PicTiming(int picStruct, bool hrd) => Nal(0x06, (ref H264Splice.BitWriter w) =>
    {
        var payload = new byte[16];
        var body = new H264Splice.BitWriter(payload);
        if (hrd)
        {
            body.WriteBits(0xABCDEF, 24);
            body.WriteBits(0x1234, 16);
        }
        body.WriteBits((uint)picStruct, 4);
        for (var clock = 0; clock < (picStruct is 3 or 4 ? 2 : 1); clock++)
            body.WriteBits(0, 1);
        while (body.Position % 8 != 0)
            body.WriteBits(0, 1);
        w.WriteBits(1, 8);
        w.WriteBits((uint)(body.Position / 8), 8);
        for (var index = 0; index < body.Position / 8; index++)
            w.WriteBits(payload[index], 8);
        Trailing(ref w);
    });

    private static byte[] SequenceHeader(bool progressiveSequence) =>
    [
        0, 0, 1, 0xB3, 0x16, 0x01, 0x20, 0x13, 0xFF, 0xFF, 0xE0, 0x18,
        0, 0, 1, 0xB5, 0x14, (byte)(0x82 | (progressiveSequence ? 0x08 : 0)), 0x00, 0x01, 0x00, 0x00
    ];

    private static byte[] Picture(int temporalReference, bool top, bool repeat, bool progressive) =>
    [
        0, 0, 1, 0x00, (byte)(temporalReference >> 2), (byte)((temporalReference & 3) << 6 | 2 << 3), 0xFF, 0xF8,
        0, 0, 1, 0xB5, 0x81, 0x1F, 0xF3, (byte)((top ? 0x80 : 0) | 0x40 | (repeat ? 0x02 : 0)),
        (byte)(progressive ? 0x80 : 0)
    ];
}
