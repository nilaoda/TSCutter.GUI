using TSCutter.Core.Editing;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Player;
using TSCutter.GUI.Utils;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

public sealed class ResultPreviewPlanTests
{
    private const double Frame = 0.04;

    private static PickedClip Clip(double start, double end, long endPosition = 188) => new()
    {
        InFileInfo = new FileInfo(typeof(ResultPreviewPlanTests).Assembly.Location),
        StartTime = start, EndTime = end, EndPosition = endPosition
    };

    private static ResultPreviewPlan Merged(params PickedClip[] clips) => ResultPreviewPlan.FromClips([clips], 100, Frame)!;

    [Fact]
    public void MergedClipsPlayInTimeOrderAndSharedPartsPlayOnce()
    {
        var clips = new[] { Clip(50, 60), Clip(10, 20), Clip(15, 25), Clip(25 + Frame, 30), Clip(70, 100, -1) };

        var plan = Merged(clips);

        Assert.Equal([10, 50, 70], plan.Segments.Select(segment => segment.Start));
        // 片段包含终点画面，成片时长多出这一帧；没有标记终点的片段播到文件尾。
        Assert.Equal([30 + Frame, 60 + Frame, 100], plan.Segments.Select(segment => segment.End));
        Assert.Equal([30, 60, null], plan.Segments.Select(segment => segment.Range.End));
        Assert.All(plan.Segments, segment => Assert.False(segment.Range.EndExclusive));
        Assert.Equal(20 + Frame + 10 + Frame + 30, plan.Duration, 6);
        Assert.Same(clips[1], plan.Segments[0].StartClip);
        Assert.Same(clips[3], plan.Segments[0].EndClip);
        Assert.Equal(2, plan.JointCount);
    }

    [Fact]
    public void SeparateFilesFollowEachOtherAndKeepOverlaps()
    {
        var plan = ResultPreviewPlan.FromClips([[Clip(10, 20), Clip(40, 50)], [Clip(15, 30)]], 100, Frame)!;

        Assert.Equal([10, 40, 15], plan.Segments.Select(segment => segment.Start));
        // 两个文件都包含的位置保持在正在看的那一段。
        Assert.Equal(2, plan.Locate(17, preferred: 2));
        Assert.Equal(0, plan.Locate(17, preferred: 0));
        Assert.Equal(1, plan.Locate(35));
    }

    [Fact]
    public void RemovedRangesEndBeforeTheCutAndPointAtTheRemovedClip()
    {
        var removed = new[] { Clip(20, 30), Clip(60, 70) };
        KeptRange[] kept =
        [
            new(new(0, 0, 0), new(20, 1, 1)), new(new(30, 2, 2), new(60, 3, 3)), new(new(70, 4, 4), null)
        ];

        var plan = ResultPreviewPlan.FromKept(kept, removed, 100)!;

        Assert.Equal([0, 30, 70], plan.Segments.Select(segment => segment.Start));
        Assert.Equal([20, 60, 100], plan.Segments.Select(segment => segment.End));
        Assert.True(plan.Segments[0].Range.EndExclusive);
        Assert.Equal(80, plan.Duration);
        Assert.Null(plan.Segments[0].StartClip);
        Assert.Same(removed[0], plan.Segments[0].EndClip);
        Assert.Same(removed[0], plan.Segments[1].StartClip);
        Assert.Same(removed[1], plan.Segments[2].StartClip);
        Assert.Null(plan.Segments[2].EndClip);
        Assert.Null(ResultPreviewPlan.FromKept([], removed, 100));
    }

    [Fact]
    public void TimesConvertBetweenSourceAndResult()
    {
        var plan = ResultPreviewPlan.FromKept(
            [new(new(0, 0, 0), new(20, 1, 1)), new(new(30, 2, 2), new(60, 3, 3))], [Clip(20, 30), Clip(60, 100, -1)], 100)!;

        Assert.Equal(5, plan.ToResult(0, 5));
        Assert.Equal(25, plan.ToResult(1, 35));
        Assert.Equal((0, 5.0), plan.FromResult(5));
        Assert.Equal((1, 30.0), plan.FromResult(20));
        Assert.Equal((1, 60.0), plan.FromResult(1000));
        // 落在删除部分时取其后的内容，片尾之后没有内容时取最后一段。
        Assert.Equal(1, plan.Locate(25));
        Assert.Equal(1, plan.Locate(90));
        Assert.False(plan.Contains(1, 60));
        Assert.Equal(17, plan.JointLeadTime(0));
        // 每段 4 秒加一帧，累加的误差不影响显示的毫秒。
        var clips = ResultPreviewPlan.FromClips([[Clip(10, 14), Clip(24, 28)]], 100, 1 / 25.0)!;
        Assert.Equal("00:00:08.080", CommonUtil.FormatSeconds(clips.Duration));
        Assert.Equal("00:00:05.040", CommonUtil.FormatSeconds(clips.ToResult(1, 25)));
    }

    [Fact]
    public void ResultTimesNeverLoseAMillisecondWhenShown()
    {
        var plan = ResultPreviewPlan.FromClips([[Clip(0, 20000)]], 30000, 1 / 25.0)!;
        // 25 fps 的每一帧都恰好落在整毫秒上，共覆盖 5 个多小时。
        for (var frame = 0; frame < 500000; frame++)
        {
            var milliseconds = frame * 40L;
            var shown = TimeSpan.FromSeconds(plan.ToResult(0, frame / 25.0));
            Assert.True((long)shown.TotalMilliseconds == milliseconds, $"{milliseconds} ms was shown as {shown}");
        }
        Assert.Equal("00:00:18.080", CommonUtil.FormatSeconds(plan.ToResult(0, 18.08)));
    }

    [Fact]
    public void JointsOnlyPlaysAFewSecondsAroundEachJoint()
    {
        var plan = Merged(Clip(0, 20), Clip(30, 34), Clip(50, 80));

        var pieces = plan.CreatePieces(jointsOnly: true);

        Assert.Equal([0, 1, 2], pieces.Select(piece => piece.Segment));
        Assert.Equal(20 + Frame - 3, pieces[0].Range.Start, 6);
        Assert.Equal(20, pieces[0].Range.End);
        // 中间的段比前后两小段之和短，整段播放。
        Assert.Equal(new PlaybackRange(30, 34), pieces[1].Range);
        Assert.Equal(new PlaybackRange(50, 53, EndExclusive: true), pieces[2].Range);

        var longer = Merged(Clip(0, 20), Clip(30, 50), Clip(60, 61)).CreatePieces(jointsOnly: true);
        Assert.Equal([0, 1, 1, 2], longer.Select(piece => piece.Segment));
        Assert.Equal(new PlaybackRange(60, 61), longer[3].Range);
        // 没有接缝时仍播放全部内容。
        Assert.Equal(new PlaybackRange(5, 9), Assert.Single(Merged(Clip(5, 9)).CreatePieces(jointsOnly: true)).Range);
    }
}
