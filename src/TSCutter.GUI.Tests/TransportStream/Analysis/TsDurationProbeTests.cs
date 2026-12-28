using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using Xunit;

namespace TSCutter.GUI.Tests.TransportStream.Analysis;

/// <summary>按内容核对 TS 时长：时钟跳变造成的异常要报告，码率变化大的正常录像不能误报。</summary>
public sealed class TsDurationProbeTests
{
    private const double Hour = 3600;
    private const long PacketCount = 40_000_000;

    [Theory]
    [InlineData(188)]
    [InlineData(192)]
    public void ANormalRecordingIsNotReported(int packetSize)
    {
        using var stream = new SyntheticTs(PacketCount, position => position * 3 * Hour, packetSize);
        Assert.Null(Estimate(stream, 3 * Hour));
    }

    [Fact]
    public void AClockThatSwitchesBackAndForthIsReportedWithTheContentDuration()
    {
        // 后三成内容中，时钟在原时间线与快 18 小时的时间线之间反复切换。
        using var stream = new SyntheticTs(PacketCount,
            position => position * 3 * Hour + (position > 0.7 && (int)(position * 200) % 2 == 0 ? 18 * Hour : 0));
        Assert.InRange(Estimate(stream, 21 * Hour)!.Value, 2.9 * Hour, 3.1 * Hour);
    }

    [Theory]
    [InlineData(0.05)]
    [InlineData(0.5)]
    [InlineData(0.999)]
    public void ASingleForwardJumpIsReported(double jumpAt)
    {
        using var stream = new SyntheticTs(PacketCount, position => position * Hour + (position > jumpAt ? 10 * Hour : 0));
        Assert.InRange(Estimate(stream, 11 * Hour)!.Value, 0.9 * Hour, 1.1 * Hour);
    }

    [Fact]
    public void AClockThatRestartsIsReportedWhenTheDurationIsTooShort()
    {
        // 时钟在八成处从零重新开始，按首尾时间戳只剩最后两成的时长。
        using var stream = new SyntheticTs(PacketCount,
            position => 0.001 * Hour + (position < 0.8 ? position : position - 0.8) * 5 * Hour);
        Assert.InRange(Estimate(stream, Hour)!.Value, 4.9 * Hour, 5.1 * Hour);
    }

    [Fact]
    public void ALongLowBitratePartIsNotMistakenForAJump()
    {
        // 开头 5% 的内容占了九成时间，按中位数估算只有实际时长的约十分之一，但时钟是连续的。
        using var stream = new SyntheticTs(PacketCount,
            position => position < 0.05 ? position / 0.05 * 9 * Hour : 9 * Hour + (position - 0.05) / 0.95 * Hour);
        Assert.Null(Estimate(stream, 10 * Hour));
    }

    [Fact]
    public void AVideoCoveringOnlyPartOfTheFileIsNotAJump()
    {
        // 画面只占录像的一小部分，显示的时长较短，但时钟始终连续，时间轴修复也无从下手。
        using var stream = new SyntheticTs(PacketCount, position => position * 4 * Hour);
        Assert.Null(Estimate(stream, Hour));
    }

    [Fact]
    public void ClockWrapIsNotAJump()
    {
        // 33 位时钟在录制中途回绕。
        using var stream = new SyntheticTs(PacketCount, position => (1L << 33) / 90000.0 - Hour + position * 3 * Hour);
        Assert.Null(Estimate(stream, 3 * Hour));
        Assert.Null(Estimate(stream, 26 * Hour));
    }

    [Fact]
    public void SmallDifferencesAndShortFilesAreNotReported()
    {
        using var stream = new SyntheticTs(PacketCount, position => position * 3 * Hour + (position > 0.5 ? 0.5 * Hour : 0));
        Assert.Null(Estimate(stream, 3.5 * Hour));
        using var brief = new SyntheticTs(20_000, position => position * 10 + (position > 0.5 ? 40 : 0));
        Assert.Null(Estimate(brief, 50));
        using var tiny = new SyntheticTs(4, position => position);
        Assert.Null(Estimate(tiny, 5 * Hour));
    }

    [Fact]
    public void LostSyncBetweenPacketsDoesNotStopTheCheck()
    {
        using var stream = new SyntheticTs(PacketCount, position => position * 3 * Hour + (position > 0.9 ? 18 * Hour : 0),
            lostBytesAt: PacketCount / 3);
        Assert.InRange(Estimate(stream, 21 * Hour)!.Value, 2.9 * Hour, 3.1 * Hour);
    }

    [Fact]
    public void OnlyASmallPartOfTheFileIsRead()
    {
        using var normal = new SyntheticTs(PacketCount, position => position * 3 * Hour);
        Assert.Null(Estimate(normal, 3 * Hour));
        Assert.InRange(normal.BytesRead, 1, 8L << 20);
        using var broken = new SyntheticTs(PacketCount, position => position * 3 * Hour + (position > 0.7 ? 18 * Hour : 0));
        Assert.NotNull(Estimate(broken, 21 * Hour));
        Assert.InRange(broken.BytesRead, 1, 32L << 20);
    }

    [Fact]
    public void ALongPartWithoutClocksIsNotReadThrough()
    {
        // 跳变所在的一段几乎都没有 PCR，无法确认是跳变，也不能为此一直往后读。
        using var stream = new SyntheticTs(PacketCount, position => position * Hour + (position > 0.52 ? 10 * Hour : 0),
            hasClock: position => position is < 0.501 or > 0.53);
        Assert.Null(Estimate(stream, 11 * Hour));
        Assert.InRange(stream.BytesRead, 1, 32L << 20);
    }

    [Fact]
    public void CancellationStopsTheCheck()
    {
        using var stream = new SyntheticTs(PacketCount, position => position * 3 * Hour);
        Assert.Throws<OperationCanceledException>(() => TsDurationProbe.EstimateIfSuspicious(stream,
            stream.Layout, 21 * Hour, null, new CancellationToken(canceled: true)));
    }

    [Fact]
    public void TheClockOfTheShownProgramIsUsed()
    {
        // 两个节目各有时钟，只有第二个节目的时钟跳变。
        using var stream = new SyntheticTs(PacketCount, position => position * 3 * Hour,
            secondClock: position => position * 3 * Hour + (position > 0.7 ? 18 * Hour : 0));
        Assert.NotNull(Estimate(stream, 21 * Hour, SyntheticTs.SecondPid));
        Assert.Null(Estimate(stream, 21 * Hour, SyntheticTs.FirstPid));
        // 声明的 PID 没有 PCR 时仍能检查。
        using var single = new SyntheticTs(PacketCount, position => position * 3 * Hour + (position > 0.7 ? 18 * Hour : 0));
        Assert.NotNull(Estimate(single, 21 * Hour, 0x1FFF));
    }

    private static double? Estimate(SyntheticTs stream, double durationSeconds, int? programPcrPid = null) =>
        TsDurationProbe.EstimateIfSuspicious(stream, stream.Layout, durationSeconds, programPcrPid, CancellationToken.None);

    /// <summary>读取时才生成内容的 TS：每 100 个包有一个 PCR，其余为空包，不占用磁盘和内存。</summary>
    private sealed class SyntheticTs(long packetCount, Func<double, double> secondsAt, int packetSize = 188,
        long lostBytesAt = -1, Func<double, bool>? hasClock = null, Func<double, double>? secondClock = null) : Stream
    {
        public const int FirstPid = 0x100;
        public const int SecondPid = 0x101;

        // 失步处丢掉的字节数，不是包长的整数倍。
        private const int LostBytes = 77;
        private readonly byte[] packet = new byte[packetSize];
        private long packetIndex = -1;

        public TsPacketLayout Layout => TsPacketLayout.FromPacketOffset(packetSize, 0);
        public long BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => packetCount * packetSize - (lostBytesAt >= 0 ? LostBytes : 0);
        public override long Position { get; set; }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var total = (int)Math.Min(buffer.Length, Math.Max(0, Length - Position));
            for (var written = 0; written < total;)
            {
                var source = Position + (lostBytesAt >= 0 && Position >= lostBytesAt * packetSize ? LostBytes : 0);
                Fill(source / packetSize);
                var start = (int)(source % packetSize);
                var length = Math.Min(packetSize - start, total - written);
                if (lostBytesAt >= 0 && Position < lostBytesAt * packetSize)
                    length = (int)Math.Min(length, lostBytesAt * packetSize - Position);
                packet.AsSpan(start, length).CopyTo(buffer[written..]);
                written += length;
                Position += length;
            }
            BytesRead += total;
            return total;
        }

        private void Fill(long index)
        {
            if (packetIndex == index)
                return;
            packetIndex = index;
            Array.Clear(packet);
            var body = packet.AsSpan(packetSize - 188);
            body[0] = 0x47;
            var second = secondClock is not null && index % 100 == 50;
            if (index % 100 != 0 && !second || hasClock?.Invoke(index / (double)packetCount) == false)
            {
                body[1] = 0x1F;
                body[2] = 0xFF;
                body[3] = 0x10;
                return;
            }
            body[1] = 0x01;
            body[2] = (byte)(second ? SecondPid : FirstPid);
            body[3] = 0x20;
            body[4] = 183;
            body[5] = 0x10;
            TsTimestampFieldCodec.WritePcrBase(body[6..11],
                (long)((second ? secondClock! : secondsAt)(index / (double)packetCount) * 90000) & ((1L << 33) - 1));
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
    }
}
