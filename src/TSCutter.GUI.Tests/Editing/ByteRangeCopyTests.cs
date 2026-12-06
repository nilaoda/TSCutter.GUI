using TSCutter.Core.Editing;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

public sealed class ByteRangeCopyTests
{
    [Fact]
    public async Task SourceShrinkingDuringCopyIsNotTreatedAsComplete()
    {
        // 长度先报告 10 MB，实际只能读到 5 MB，模拟复制途中源文件被截短。
        var data = new byte[5 * 1024 * 1024];
        new Random(7).NextBytes(data);
        using var source = new ShrinkingStream(data, reportedLength: 10 * 1024 * 1024);
        using var destination = new MemoryStream();
        var (start, end) = ByteRangeCopy.ResolveRange(source.Length, 0, -1);
        long reported = 0;

        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            ByteRangeCopy.CopyAsync(source, destination, start, end, (_, bytes) => reported += bytes));

        Assert.Equal(data.Length, reported);
        Assert.Equal(data, destination.ToArray());
    }

    [Theory]
    [InlineData(-1, 10, typeof(ArgumentOutOfRangeException))]
    [InlineData(0, 101, typeof(EndOfStreamException))]
    [InlineData(101, -1, typeof(EndOfStreamException))]
    public void InvalidRangesFailBeforeCopying(long start, long end, Type exception)
    {
        Assert.Throws(exception, () => ByteRangeCopy.ResolveRange(100, start, end));
    }

    [Fact]
    public void TsRangesAreByteExactAndM2tsRangesFollowPacketBoundaries()
    {
        var ts = new TsPacketLayout(188, 0);
        Assert.Equal((7L, 100L), TsClipRange.Resolve(ts, 1000, 7, 100));

        var m2ts = TsPacketLayout.FromPacketOffset(192, 10);
        Assert.Equal((10L, 10L + 192 * 5), TsClipRange.Resolve(m2ts, 10 + 192 * 5 + 50, 0, -1));
        Assert.Equal((202L, 394L), TsClipRange.Resolve(m2ts, 1000, 202, 394));
        Assert.Null(TsClipRange.Resolve(m2ts, 1000, 203, 394));
        Assert.Null(TsClipRange.Resolve(m2ts, 1000, 202, 202));
        Assert.Null(TsClipRange.Resolve(m2ts, 500, 202, 586));
    }

    private sealed class ShrinkingStream(byte[] data, long reportedLength) : MemoryStream(data, writable: false)
    {
        public override long Length => reportedLength;
    }
}
