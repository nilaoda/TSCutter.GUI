using System;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Transcoding;

/// <summary>
/// 把按时间到达的画面排到固定间隔上：每个画面放在时间最接近的位置，空缺的位置重复前一个画面，
/// 同一位置有多个画面时只用时间最接近的一个。首个画面的时间是输出的起点。
/// 来源分为几段时，每段的首个画面紧接在上一段之后。
/// </summary>
internal sealed unsafe class ConstantFrameRateStage(AVRational rate, Action<Frame, long> emit) : IDisposable
{
    private static readonly AVRational Microseconds = new() { num = 1, den = 1_000_000 };
    private readonly AVRational interval = new() { num = rate.den, den = rate.num };
    private readonly Frame held = new();
    private bool started;
    // 有暂存的画面；一段结束后到下一段的首个画面之前没有。
    private bool holding;
    // 暂存画面的位置；没有暂存的画面时，是下一段首个画面的位置。
    private long heldIndex;
    // 暂存的画面与所在位置相差的时间，以百万分之一秒计。
    private long heldDistance;
    private long origin;
    private AVRational originTimeBase;

    /// <summary>首个画面的时间及其时基；还没有画面时为空。</summary>
    public (long Time, AVRational TimeBase)? Origin => started ? (origin, originTimeBase) : null;

    /// <summary>已经写出的画面数。</summary>
    public long Written { get; private set; }

    /// <summary>来源分为几段时在每段之前调用：时间已接在一起，从 0 起算，这一段的首个画面放在 <see cref="CompleteRange"/> 返回的位置。</summary>
    public void BeginRange(AVRational timeBase)
    {
        if (started)
            return;
        (origin, originTimeBase, heldIndex) = (0, timeBase, 0);
        started = true;
    }

    public void Push(Frame frame, long time, AVRational timeBase)
    {
        if (!started)
        {
            (origin, originTimeBase, heldIndex, heldDistance) = (time, timeBase, 0, 0);
            started = true;
        }
        else if (!holding)
            heldDistance = 0;
        else
        {
            // 滤镜重建后时基可能不同，起点按各自的时基换算。
            var elapsed = time - MediaTime.Rescale(origin, originTimeBase, timeBase);
            var index = MediaTime.Rescale(elapsed, timeBase, interval);
            var distance = Math.Abs(MediaTime.Rescale(elapsed, timeBase, Microseconds) - MediaTime.Rescale(index, interval, Microseconds));
            if (index < heldIndex || index == heldIndex && distance >= heldDistance)
                return;
            EmitUntil(index);
            (heldIndex, heldDistance) = (index, distance);
        }
        held.Unref();
        FFmpegException.Check(FF.av_frame_ref(held, frame));
        holding = true;
    }

    /// <summary>写出最后一个画面。</summary>
    public void Complete() => CompleteRange(null);

    /// <summary>
    /// 结束一段，返回下一段首个画面的位置。<paramref name="end"/> 是这一段结束的位置，最后的画面缺失时重复前一个补足；
    /// 为空时到最后一个画面为止。
    /// </summary>
    public long CompleteRange(long? end)
    {
        if (!holding)
            return heldIndex;
        var next = Math.Max(end ?? heldIndex + 1, heldIndex);
        EmitUntil(next);
        held.Unref();
        holding = false;
        return heldIndex = next;
    }

    private void EmitUntil(long end)
    {
        for (var index = heldIndex; index < end; index++)
        {
            emit(held, index);
            Written = index + 1;
        }
    }

    public void Dispose() => held.Dispose();
}
