using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using TSCutter.GUI.Controls;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

/// <summary>普通滚轮按事件步进，精细滚动每次连续手势只步进一次。</summary>
[Collection("Avalonia UI")]
public sealed class KeyFrameStripWheelTests
{
    [Theory]
    // macOS 普通滚轮：每格增量不足 1，且随滚动加速变化（Avalonia 换算为 scrollingDeltaY / 5）。
    [InlineData(new[] { -0.2, -0.4, -0.2, -1.2 }, 4)]
    // Windows：每格固定为 1。
    [InlineData(new[] { -1.0, -1.0 }, 2)]
    // 向上滚后退。
    [InlineData(new[] { 0.2, 0.6 }, -2)]
    public async Task EachSpacedWheelEventMovesOneStep(double[] deltas, int expected)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            var strip = new KeyFrameStripControl();
            var steps = new List<int>();
            strip.WheelStepRequested += (_, step) => steps.Add(step);
            ulong time = 1000;
            foreach (var delta in deltas)
            {
                Assert.True(strip.ApplyWheel(new Vector(0, delta), KeyModifiers.None, time));
                time += 120;
            }
            Assert.Equal(expected, steps.Sum());
            Assert.All(steps, step => Assert.Equal(1, Math.Abs(step)));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task DiscreteWheelBurstsRespectTheMinimumInterval()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            var strip = new KeyFrameStripControl();
            var steps = new List<int>();
            strip.WheelStepRequested += (_, step) => steps.Add(step);
            // 普通滚轮的密集事件仍受最小间隔限制。
            for (ulong time = 0; time < 100; time += 4)
                Assert.True(strip.ApplyWheel(new Vector(0, -0.02), KeyModifiers.None, 5000 + time));
            Assert.Equal(7, steps.Count);
            Assert.All(steps, step => Assert.Equal(1, step));
            // 增量为 0 的事件不处理。
            Assert.False(strip.ApplyWheel(default, KeyModifiers.None, 9000));
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(-0.02, 50, 1)]
    [InlineData(-8.0, 200, 1)]
    [InlineData(4.0, 200, -1)]
    public async Task PreciseGestureMovesOnceRegardlessOfDistance(double amount, int count, int expected)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            var strip = new KeyFrameStripControl();
            var steps = new List<int>();
            strip.WheelStepRequested += (_, step) => steps.Add(step);
            strip.ApplyWheel(new Vector(0, amount), KeyModifiers.None, 1000, precise: true);
            Assert.Equal(new[] { expected }, steps);
            // 持续滑动超过旧的限速间隔也只能移动一次，距离大小不影响结果。
            for (var index = 1; index < count; index++)
                strip.ApplyWheel(new Vector(0, amount), KeyModifiers.None, (ulong)(1000 + index * 4), precise: true);
            Assert.Equal(new[] { expected }, steps);

            // 停下后重新滑动才移动下一格，不累计上一次手势的余量。
            strip.ApplyWheel(new Vector(0, amount), KeyModifiers.None, 3000, precise: true);
            Assert.Equal(new[] { expected, expected }, steps);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task NativeGesturePhaseKeepsOneStepDespiteDirectionAndModifierChanges()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            var strip = new KeyFrameStripControl { WheelStep = 3, ShiftWheelStep = 12 };
            var steps = new List<int>();
            strip.WheelStepRequested += (_, step) => steps.Add(step);
            strip.ApplyWheel(new Vector(0, -0.02), KeyModifiers.None, 1000, precise: true, phase: 1);
            strip.ApplyWheel(new Vector(0, 8), KeyModifiers.Shift, 1020, precise: true, phase: 4);
            Assert.Equal(new[] { 3 }, steps);
            strip.ApplyWheel(new Vector(0, -4), KeyModifiers.Shift, 2000, precise: true, phase: 1);
            Assert.Equal(new[] { 3, 12 }, steps);
            strip.ReverseWheel = true;
            strip.ApplyWheel(new Vector(0, -0.02), KeyModifiers.None, 3000, precise: true, phase: 1);
            Assert.Equal(new[] { 3, 12, -3 }, steps);
            // 切回普通滚轮后仍按刻度处理，重新使用精细滚动则开始新手势。
            strip.ApplyWheel(new Vector(0, -0.2), KeyModifiers.None, 3020);
            strip.ApplyWheel(new Vector(0, -0.02), KeyModifiers.None, 3040, precise: true, phase: 1);
            Assert.Equal(new[] { 3, 12, -3, -3, -3 }, steps);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task NewGestureMovesAgainWithoutWaitingForPreviousMomentum()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            var strip = new KeyFrameStripControl();
            var steps = new List<int>();
            strip.WheelStepRequested += (_, step) => steps.Add(step);
            strip.ApplyWheel(new Vector(0, -1), KeyModifiers.None, 1000, precise: true, phase: 1);
            // 有原生阶段标记时，即使手指停留超过空闲间隔也仍是同一次手势。
            strip.ApplyWheel(new Vector(0, -8), KeyModifiers.None, 1500, precise: true, phase: 4);
            // 惯性即使超过空闲间隔也不增加步数，新的手指滑动可以立即再次移动。
            strip.ApplyWheel(new Vector(0, -8), KeyModifiers.None, 2000, precise: true, momentum: true);
            strip.ApplyWheel(new Vector(0, -1), KeyModifiers.None, 2001, precise: true, phase: 1);
            strip.ApplyWheel(new Vector(0, -8), KeyModifiers.None, 2002, precise: true);
            Assert.Equal(new[] { 1, 1 }, steps);
            // 手势开始事件可能没有位移，下一条有效事件仍应移动。
            strip.ApplyWheel(default, KeyModifiers.None, 2010, precise: true, phase: 1);
            strip.ApplyWheel(new Vector(0, 1), KeyModifiers.None, 2011, precise: true);
            Assert.Equal(new[] { 1, 1, -1 }, steps);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task WindowsRecordedFractionalGestureMovesOnceAndDiscreteTicksStillRepeat()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            var strip = new KeyFrameStripControl();
            var steps = new List<int>();
            strip.WheelStepRequested += (_, step) => steps.Add(step);
            // 实际 RDP 日志中的第一段滑动：保留到达间隔和原始 WHEEL_DELTA 增量。
            (ulong Time, int Delta)[] events =
            [
                (0UL, -1), (141UL, -333), (149UL, -38), (173UL, -37),
                (183UL, -39), (209UL, -36), (230UL, -32), (236UL, -30),
                (252UL, -27), (269UL, -26), (284UL, -24), (351UL, -21),
                (375UL, -20), (376UL, -18), (376UL, -17), (415UL, -16),
                (416UL, -25), (442UL, -11), (472UL, -11), (473UL, -10),
                (481UL, -9), (499UL, -8), (528UL, -8), (563UL, -7),
                (569UL, -7), (604UL, -6), (647UL, -6), (657UL, -5),
                (675UL, -4), (689UL, -4), (738UL, -4), (746UL, -4),
                (753UL, -4), (772UL, -3), (809UL, -3), (831UL, -3),
                (847UL, -3), (849UL, -2), (914UL, -2), (935UL, -2),
                (937UL, -2), (1051UL, -6), (1083UL, -1), (1126UL, -1),
                (1152UL, -1),
            ];
            foreach (var (time, delta) in events)
                strip.ApplyWheel(new Vector(0, delta / 120.0), KeyModifiers.None, 1000 + time, windowsWheel: true);
            Assert.Equal(new[] { 1 }, steps);
            // 停下后再次滑动可以继续定位；普通鼠标的快速连续刻度仍分别移动。
            strip.ApplyWheel(new Vector(0, -1.0 / 120), KeyModifiers.None, 3000, windowsWheel: true);
            Assert.Equal(new[] { 1, 1 }, steps);
            for (ulong time = 4000; time < 4200; time += 20)
                strip.ApplyWheel(new Vector(0, -1), KeyModifiers.None, time, windowsWheel: true);
            Assert.Equal(12, steps.Count);
            Assert.All(steps, step => Assert.Equal(1, step));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task WindowsContinuousGestureCanContainIntegerDeltasWithoutMovingAgain()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            var strip = new KeyFrameStripControl();
            var steps = new List<int>();
            strip.WheelStepRequested += (_, step) => steps.Add(step);
            // 第一条可能恰好是整数，随后出现小数时不可重复消费这次滑动。
            strip.ApplyWheel(new Vector(0, -1), KeyModifiers.None, 1000, windowsWheel: true);
            strip.ApplyWheel(new Vector(0, -0.25), KeyModifiers.None, 1020, windowsWheel: true);
            strip.ApplyWheel(new Vector(0, -2), KeyModifiers.None, 1040, windowsWheel: true);
            strip.ApplyWheel(new Vector(0, -1), KeyModifiers.None, 1060, windowsWheel: true);
            Assert.Equal(new[] { 1 }, steps);
            // 空闲后不沿用连续滑动状态；Shift 横向事件沿用同一判断。
            strip.ApplyWheel(new Vector(-0.25, 0), KeyModifiers.Shift, 2000, windowsWheel: true);
            strip.ApplyWheel(new Vector(-1, 0), KeyModifiers.Shift, 2020, windowsWheel: true);
            Assert.Equal(new[] { 1, 10 }, steps);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ContinuousGesturesCanRestartAndReverseWithoutAnIdleGap(bool windowsWheel)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            var strip = new KeyFrameStripControl();
            var steps = new List<int>();
            strip.WheelStepRequested += (_, step) => steps.Add(step);
            void Scroll(int delta, ulong time) =>
                strip.ApplyWheel(new Vector(0, delta / 120.0), KeyModifiers.None, time,
                    precise: !windowsWheel, windowsWheel: windowsWheel);
            // 新日志中的起始波动不应拆成多次手势。
            Scroll(-1, 1000);
            Scroll(-108, 1038);
            Scroll(-37, 1062);
            Scroll(-24, 1075);
            Scroll(-89, 1114);
            Scroll(-34, 1145);
            Assert.Equal(new[] { 1 }, steps);
            Scroll(-4, 1300);
            Scroll(-1, 1500);
            Scroll(-1, 1700);
            // 新一滑发生在惯性尾部之后 226ms，无需等到超时或点击别处。
            Scroll(-1, 1926);
            Scroll(-28, 1942);
            Scroll(-48, 1958);
            Assert.Equal(new[] { 1, 1 }, steps);
            // 立即换向也能定位，后续加速仍只移动一次。
            Scroll(1, 2000);
            Scroll(14, 2016);
            Scroll(16, 2032);
            Assert.Equal(new[] { 1, 1, -1 }, steps);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task StepSizeShiftAccelerationAndDirectionFollowTheSettings()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            var strip = new KeyFrameStripControl { WheelStep = 3, ShiftWheelStep = 12 };
            var steps = new List<int>();
            strip.WheelStepRequested += (_, step) => steps.Add(step);
            strip.ApplyWheel(new Vector(0, -1), KeyModifiers.None, 1000);
            strip.ApplyWheel(new Vector(0, 1), KeyModifiers.None, 2000);
            strip.ApplyWheel(new Vector(0, -1), KeyModifiers.Shift, 3000);
            // macOS 按住 Shift 滚动时增量落在 X 上，仍按纵向滚动处理。
            strip.ApplyWheel(new Vector(-0.4, 0), KeyModifiers.Shift, 4000);
            // 不按 Shift 的横向滚动（触控板左右滑动、滚轮左右拨动）不处理。
            Assert.False(strip.ApplyWheel(new Vector(-1, 0), KeyModifiers.None, 5000));
            strip.ReverseWheel = true;
            strip.ApplyWheel(new Vector(0, -1), KeyModifiers.None, 6000);
            Assert.Equal(new[] { 3, -3, 12, 12, -3 }, steps);
        }, CancellationToken.None);
    }
}
