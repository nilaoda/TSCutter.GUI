using System.Buffers.Binary;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

public sealed class MediaClipIndexTests
{
    private const int VideoPid = 0x101;
    private const long Origin = 90_000;

    [NativeMediaFact]
    public void ComplementaryH264FieldsUseTheFirstFieldTimestampAndPosition()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tscutter-field-pairs-{Guid.NewGuid():N}.ts");
        try
        {
            WriteFieldPairs(path);
            using var index = MediaClipIndex.Open(path);
            Assert.Equal(Origin, index.OriginPts);
            // 每个场对是一帧，取第一场的时间戳与位置；两场都是关键包。
            long[] pts = [90_000, 93_600, 97_200, 100_800];
            long[] positions = [2 * 188, 10 * 188, 18 * 188, 26 * 188];
            var frames = pts.Select(value => index.FrameAtOrAfter(value)!.Value).ToArray();
            Assert.Equal(pts, frames.Select(frame => frame.Pts));
            Assert.Equal(positions, frames.Select(frame => frame.Position));
            Assert.All(frames, frame => Assert.True(frame.KeyFrame));
            Assert.Equal(frames[1], index.KeyFrameAtOrBefore(95_400));
            Assert.Equal(frames[2], index.KeyFrameAfter(93_600));
            // 按时间选帧与逐帧编码的视频相同：取不早于该时刻的第一帧，第二场的时刻取下一帧。
            Assert.Equal(frames[1], index.FrameAtOrAfter(index.ToPts(0.04)));
            Assert.Equal(frames[2], index.FrameAtOrAfter(index.ToPts(0.05)));
            Assert.Equal(frames[2], index.FrameAtOrAfter(index.ToPts(0.06)));
            Assert.Equal(frames[2], index.FrameAtOrAfter(index.ToPts(0.08)));
            Assert.Null(index.FrameAtOrAfter(index.ToPts(0.14)));
            Assert.Equal(frames[3], index.FrameAtOrBefore(index.ToPts(0.14)));
            // 第二场或两场之间的时间戳归入所在的帧。
            Assert.Equal(93_600, index.ResolveFramePts(93_600));
            Assert.Equal(93_600, index.ResolveFramePts(95_400));
            Assert.Equal(93_600, index.ResolveFramePts(94_500));
            Assert.Equal(97_200, index.ResolveFramePts(97_200));
            Assert.Equal(100_800, index.ResolveFramePts(102_600));
            Assert.Equal(108_000, index.ResolveFramePts(108_000));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void WriteFieldPairs(string path)
    {
        // 16×32 的 H.264 Main SPS/PPS。首场和底场各有一个 I_PCM 宏块，像素值恒为 128。
        var top = Convert.FromHexString("0000010910000001674D000ADA648000000168CE388000000165B8521A");
        var bottom = Convert.FromHexString("000001091000000165B8721A");
        var layout = TsPacketLayout.FromPacketOffset(188, 0);
        byte[] pat = TsPsiSectionBuilder.BuildPat(1, 0, [new(1, 0x100)]);
        byte[] pmt = TsPsiSectionBuilder.BuildPmt(1, 0, VideoPid, [], [new(VideoPid, new() { StreamType = 0x1b })]);
        var tableContinuities = new int[8192];
        var videoContinuity = 0;
        using var output = File.Create(path);
        for (var pair = 0; pair < 4; pair++)
        {
            output.Write(TsProgramTablePacketizer.Create([(0, pat), (0x100, pmt)], layout, 0, tableContinuities));
            WriteField(output, top, Origin + pair * 3600, ref videoContinuity);
            WriteField(output, bottom, Origin + pair * 3600 + 1800, ref videoContinuity);
        }
    }

    private static void WriteField(Stream output, byte[] nals, long pts, ref int continuity)
    {
        var pes = new byte[14 + nals.Length + 384 + 1];
        new byte[] { 0, 0, 1, 0xe0, 0, 0, 0x80, 0x80, 5, 0x21, 0, 1, 0, 1 }.CopyTo(pes, 0);
        BinaryPrimitives.WriteUInt16BigEndian(pes.AsSpan(4), (ushort)(pes.Length - 6));
        TsTimestampFieldCodec.RewritePesTimestamps(pes, pts, ptsOffset: 9, dtsOffset: -1);
        nals.CopyTo(pes, 14);
        pes.AsSpan(14 + nals.Length).Fill(0x80);

        Span<byte> packet = stackalloc byte[188];
        for (var offset = 0; offset < pes.Length; offset += 176)
        {
            var count = Math.Min(176, pes.Length - offset);
            packet.Fill(0xff);
            packet[0] = 0x47;
            packet[1] = (byte)(VideoPid >> 8 | (offset == 0 ? 0x40 : 0));
            packet[2] = VideoPid & 0xff;
            packet[3] = (byte)(0x30 | (continuity++ & 15));
            packet[4] = (byte)(183 - count);
            packet[5] = 0;
            if (offset == 0)
            {
                packet[5] = 0x10;
                packet[10] = 0x7e;
                packet[11] = 0;
                TsTimestampFieldCodec.WritePcrBase(packet[6..], pts);
            }
            pes.AsSpan(offset, count).CopyTo(packet[^count..]);
            output.Write(packet);
        }
    }
}
