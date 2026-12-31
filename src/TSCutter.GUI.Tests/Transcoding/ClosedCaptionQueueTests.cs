using TSCutter.FFmpeg.Transcoding;
using Xunit;

namespace TSCutter.GUI.Tests.Transcoding;

/// <summary>隐藏字幕按时间交给输出画面。</summary>
public sealed class ClosedCaptionQueueTests
{
    [Fact]
    public void CaptionsWaitForTheirTimeAndAreHandedOutOnce()
    {
        var queue = new ClosedCaptionQueue();
        queue.Add(10, [1, 1, 1]);
        queue.Add(20, []);
        queue.Add(30, [3, 3, 3]);
        Assert.Empty(queue.Take(9));
        Assert.Equal([1, 1, 1], queue.Take(10));
        Assert.Empty(queue.Take(29));
        Assert.Equal([3, 3, 3], queue.Take(50));
        Assert.Empty(queue.Take(50));
    }

    [Fact]
    public void CaptionsOfADroppedPictureJoinTheNextOneWithinTheLimit()
    {
        var queue = new ClosedCaptionQueue();
        queue.Add(1, Repeat(1, 20));
        queue.Add(2, Repeat(2, 11));
        queue.Add(3, Repeat(3, 1));
        Assert.Equal([.. Repeat(1, 20), .. Repeat(2, 11)], queue.Take(5));
        Assert.Equal(Repeat(3, 1), queue.Take(5));
    }

    [Fact]
    public void CaptionsWithABrokenTimeDoNotPileUp()
    {
        var queue = new ClosedCaptionQueue();
        queue.Add(1_000_000, [9, 9, 9]);
        for (var i = 0; i < 32; i++)
            queue.Add(i, [1, 1, 1]);
        Assert.StartsWith("9,9,9,1,1,1", string.Join(',', queue.Take(40)));
    }

    private static byte[] Repeat(byte value, int triplets) => [.. Enumerable.Repeat(value, triplets * 3)];
}
