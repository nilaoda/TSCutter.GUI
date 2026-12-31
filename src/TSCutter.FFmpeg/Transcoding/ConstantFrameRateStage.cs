using System;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Transcoding;

/// <summary>
/// 把按时间到达的画面排到固定间隔上：每个画面放在时间最接近的位置，空缺的位置重复前一个画面，
/// 同一位置有多个画面时只用时间最接近的一个。首个画面的时间是输出的起点。
/// </summary>
internal sealed unsafe class ConstantFrameRateStage(AVRational rate, Action<Frame, long> emit) : IDisposable
{
    private static readonly AVRational Microseconds = new() { num = 1, den = 1_000_000 };
    private readonly AVRational interval = new() { num = rate.den, den = rate.num };
    private readonly Frame held = new();
    private bool holding;
    private long heldIndex;
    // 暂存的画面与所在位置相差的时间，以百万分之一秒计。
    private long heldDistance;
    private long origin;
    private AVRational originTimeBase;

    /// <summary>首个画面的时间及其时基；还没有画面时为空。</summary>
    public (long Time, AVRational TimeBase)? Origin => holding ? (origin, originTimeBase) : null;

    public void Push(Frame frame, long time, AVRational timeBase)
    {
        if (!holding)
            (origin, originTimeBase, heldIndex, heldDistance) = (time, timeBase, 0, 0);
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
    public void Complete()
    {
        if (holding)
            EmitUntil(heldIndex + 1);
    }

    private void EmitUntil(long end)
    {
        for (var index = heldIndex; index < end; index++)
            emit(held, index);
    }

    public void Dispose() => held.Dispose();
}
