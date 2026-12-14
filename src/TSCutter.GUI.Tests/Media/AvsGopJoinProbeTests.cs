using FFmpeg.AutoGen.Abstractions;
using Xunit;

namespace TSCutter.GUI.Tests.Media;

public sealed class AvsGopJoinProbeTests
{
    [Fact]
    public void CavsNeedsTheSecondFieldAndBothAnchorsOfAReorderedPicture()
    {
        var intra = Convert.FromHexString("000001B048410F0021C24CC6B6C8002014F880000001B3FFFFFF4008C40600000100300000012230");
        var predicted = Convert.FromHexString("000001B6FFFFFF408C741180000001003A000001223A");
        var reordered = Convert.FromHexString("000001B6FFFFFF804C749180000001003A000001223A");
        var closed = new AvsGopJoinProbe(AVCodecID.AV_CODEC_ID_CAVS);
        closed.Observe(intra, 0, 0, false);
        closed.Observe(predicted, 2, 188, false);
        closed.Observe(reordered, 1, 376, false);
        Assert.Null(closed.FindBoundary(0));
        closed.Observe(intra, 3, 564, false);
        Assert.True(closed.FindBoundary(0)?.Continuity?.VerifyEntry);

        var open = new AvsGopJoinProbe(AVCodecID.AV_CODEC_ID_CAVS);
        open.Observe(intra, 0, 0, false);
        open.Observe(reordered, 1, 188, false);
        open.Observe(intra, 2, 376, false);
        Assert.Null(open.FindBoundary(0));
        open.Observe(intra.AsSpan(0, intra.Length - 5), 3, 564, false);
        Assert.False(open.HasValidEntry);
    }

    [Theory]
    [InlineData("7FFFFFFFCC8484893CAC00", true)]  // L0 和 L1 均指向本组的 I 图像。
    [InlineData("7FFFFFFFCC8484C93CAC00", false)] // L0 引用了 I 图像之前的画面，仅凭 B0/B3 起始码或显示时间无法判断切点是否安全。
    public void Avs3RejectsReferencesBeforeTheSequence(string interHeader, bool valid)
    {
        const string sequence = "000001B022668BC0143814A2D13E1200240815F9F820C282020CE0780221";
        const string patch = "000001002B0000018F";
        var probe = new AvsGopJoinProbe(AVCodecID.AV_CODEC_ID_AVS3);
        probe.Observe(Convert.FromHexString(sequence + "000001B3FFFFFFFF319232B42125" + patch), 0, 0, false);
        probe.Observe(Convert.FromHexString("000001B6" + interHeader + patch), 1, 188, false);
        probe.Observe(Convert.FromHexString(sequence + "000001B3FFFFFFFF329232B42125" + patch), 2, 376, false);
        Assert.Equal(valid, probe.FindBoundary(0) is not null);
    }

    [Fact]
    public void AcceptsClosedReorderingAndCodingOrderWrap()
    {
        var probe = new AvsGopJoinProbe(AVCodecID.AV_CODEC_ID_AVS2);
        var intra = Intra(255);
        probe.Observe(intra, 100, 0, corrupt: false);
        probe.Observe(Picture(0, codingType: 1, delay: 4, reference: 1, usePreset: true), 102, 188, corrupt: false);
        probe.Observe([.. Picture(1, codingType: 2, delay: 2, reference: 2), 0, 0, 1, 0xB1, 0x80],
            101, 376, corrupt: false);

        var boundary = probe.FindBoundary(0, atEof: true);
        Assert.NotNull(boundary);
        Assert.False(boundary.Continuity?.VerifyEntry);
        Assert.Equal(255, boundary.Continuity!.Signature!.Value.Order);
        Assert.Equal(boundary.Continuity.SequencePrefix, AvsGopJoinProbe.ReadSequencePrefix([0, 0, 1, 0xB1, 0x80, .. intra]));
        Assert.Null(probe.FindBoundary(0, atEof: false));
    }

    [Theory]
    [InlineData(2, 3, true, 101)]  // 虽已设置随机访问标志，但参考图像在切点之前。
    [InlineData(1, 1, true, 101)]  // 虽然 PTS 晚于 I 帧，但按图像顺序计数（POC）应先于 I 帧显示。
    [InlineData(1, 3, true, 99)]   // PTS 早于 I 帧，属于前导画面。
    [InlineData(1, 3, false, 101)]
    public void RejectsDependencyOrLeadingPicture(int reference, int delay, bool randomAccess, long pts)
    {
        var probe = new AvsGopJoinProbe(AVCodecID.AV_CODEC_ID_AVS2);
        probe.Observe(Intra(20), 100, 0, corrupt: false);
        probe.Observe(Picture(21, codingType: 1, delay, reference, randomAccess), pts, 188, corrupt: false);

        Assert.Null(probe.FindBoundary(0, atEof: true));
    }

    [Fact]
    public void ChecksReferenceDistancesAcrossTheWholeWindow()
    {
        var open = Window(crossBoundary: true);
        var closed = Window(crossBoundary: false);
        Assert.Null(open.FindBoundary(0, atEof: false));
        Assert.NotNull(closed.FindBoundary(0, atEof: false));

        static AvsGopJoinProbe Window(bool crossBoundary)
        {
            var probe = new AvsGopJoinProbe(AVCodecID.AV_CODEC_ID_AVS2);
            probe.Observe(Intra(240), 0, 0, corrupt: false);
            for (var distance = 1; distance <= probe.LookAhead; distance++)
            {
                var reference = distance == 62 && crossBoundary || distance == 63 ? 63 : 1;
                probe.Observe(Picture((240 + distance) % 256, codingType: 1, delay: 3, reference), distance,
                    distance * 188, corrupt: false);
            }
            return probe;
        }
    }

    [Fact]
    public void Avs2KeepsCompletedCutsWhenTheReferenceWindowWraps()
    {
        var probe = new AvsGopJoinProbe(AVCodecID.AV_CODEC_ID_AVS2, fromStart: false);
        for (var i = 0; i <= 256; i++)
        {
            var data = i % 64 == 0 ? Intra(i % 256) : Picture(i % 256, codingType: 1, delay: 3, reference: 1);
            probe.Observe(data, i, i * 188, corrupt: i == 65);
        }

        Assert.False(probe.FindBoundary(0)?.Continuity?.CanEndPreviousRange);
        Assert.Null(probe.FindBoundary(64));
        Assert.False(probe.FindBoundary(128)?.Continuity?.CanEndPreviousRange);
        Assert.True(probe.FindBoundary(192)?.Continuity?.CanEndPreviousRange);
        Assert.Null(probe.FindBoundary(256));
        Assert.True(probe.FindBoundary(256, atEof: true)?.Continuity?.CanEndPreviousRange);
    }

    [Fact]
    public void RequiresInBandSequenceAndChecksPicturesCodedBeforeTheEnd()
    {
        var probe = new AvsGopJoinProbe(AVCodecID.AV_CODEC_ID_AVS2);
        probe.Observe(Intra(7), 90, 0, corrupt: false);
        probe.Observe(Picture(8, codingType: 0, delay: 3), 91, 188, corrupt: false);
        probe.Observe(Picture(9, codingType: 1, delay: 5, reference: 1), 92, 376, corrupt: false);
        probe.Observe(Intra(10), 100, 564, corrupt: false);

        Assert.Null(probe.FindBoundary(1, atEof: true));
        var boundary = probe.FindBoundary(3, atEof: true);
        Assert.NotNull(boundary);
        Assert.False(boundary.Continuity!.CanEndPreviousRange);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EndRequiresEveryPictureInTheLookbackWindowToBeReadable(bool corrupt)
    {
        var probe = new AvsGopJoinProbe(AVCodecID.AV_CODEC_ID_AVS2);
        probe.Observe(Intra(7), 90, 0, corrupt);
        probe.Observe(Intra(8), 91, 188, corrupt: false);
        probe.Observe(Intra(9), 92, 376, corrupt: false);

        var boundary = probe.FindBoundary(2, atEof: true);
        Assert.NotNull(boundary);
        Assert.Equal(!corrupt, boundary.Continuity!.CanEndPreviousRange);
    }

    private static byte[] Intra(int codingOrder)
    {
        Span<byte> buffer = stackalloc byte[32];
        buffer.Clear();
        var bits = new H264Splice.BitWriter(buffer);
        bits.WriteBits(0x2054, 16); // 主档次（0x20），级别标识为 0x54。
        bits.WriteBits(0b10, 2); // 逐行扫描序列，不采用场编码。
        bits.WriteBits(64, 14);
        bits.WriteBits(48, 14);
        bits.WriteBits(1, 2); // 色度采样格式为 4:2:0。
        bits.WriteBits(1, 3); // 采样位深为 8 位。
        bits.WriteBits(0x36, 8); // 宽高比代码为 3，帧率为 50 帧/秒。
        bits.WriteBits(10, 18);
        bits.WriteBits(1, 1); // 标记位
        bits.WriteBits(0, 12);
        bits.WriteBits(0b010, 3); // 不启用低延迟模式，标记位为 1，不写入时间层标识。
        bits.WriteBits(1024, 18);
        bits.WriteBits(0b10001, 5); // 最大编码块为 16×16，禁用加权量化和背景图像。
        bits.WriteBits(1, 11); // 10 个编码工具标志均为 0，末尾标记位为 1。
        bits.WriteBits(1, 6); // 在序列头中预设一个参考图像集（RPS）。
        WriteReferenceSet(ref bits, 1);
        bits.WriteBits(3, 5); // 图像重排延迟（picture_reorder_delay）
        bits.WriteBits(0, 3);
        bits.WriteBits(1, 1);
        return [0, 0, 1, 0xB0, .. buffer[..((bits.Position + 7) / 8)], .. Picture(codingOrder, 0, 3)];
    }

    private static byte[] Picture(int codingOrder, int codingType, int delay, int reference = 0,
        bool randomAccess = true, bool usePreset = false)
    {
        Span<byte> buffer = stackalloc byte[32];
        buffer.Clear();
        var bits = new H264Splice.BitWriter(buffer);
        bits.WriteBits(uint.MaxValue, 32);
        bits.WriteBits((uint)codingType, codingType == 0 ? 1 : 2); // I 图像不带时间码（time_code_flag=0），其他图像写入两位编码类型。
        bits.WriteBits((uint)codingOrder, 8);
        bits.WriteUe((uint)delay);
        bits.WriteBits(usePreset ? 1u : 0u, 1);
        if (usePreset)
            bits.WriteBits(0, 5);
        else
            WriteReferenceSet(ref bits, reference);
        bits.WriteBits(0b100, 3); // 逐行帧，顶场优先和重复首场标志均为 0。
        bits.WriteBits(24, 8); // 固定量化参数标志为 0，图像量化参数（QP）为 24。
        if (codingType == 1)
            bits.WriteBits(0, 1);
        if (codingType != 0)
            bits.WriteBits(randomAccess ? 1u : 0u, 1);
        bits.WriteBits(1, 1); // 禁用环路滤波（loop_filter_disable=1）。
        bits.WriteBits(1, 1);
        return [0, 0, 1, codingType == 0 ? (byte)0xB3 : (byte)0xB6, .. buffer[..((bits.Position + 7) / 8)],
            0, 0, 1, 0x00, 0xFF];
    }

    private static void WriteReferenceSet(ref H264Splice.BitWriter bits, int reference)
    {
        bits.WriteBits(reference == 0 ? 0b1000u : 0b1001u, 4);
        if (reference > 0)
            bits.WriteBits((uint)reference, 6);
        bits.WriteBits(0b0001, 4); // 不移除参考图像，末尾标记位为 1。
    }
}
