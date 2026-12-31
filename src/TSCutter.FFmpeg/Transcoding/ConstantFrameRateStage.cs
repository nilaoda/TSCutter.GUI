using System;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Transcoding;

/// <summary>
/// 把按时间到达的画面排到固定间隔上：每个画面放在时间最接近的位置，空缺的位置重复前一个画面，
/// 同一位置多出的画面丢弃。首个画面的时间是输出的起点。
/// </summary>
internal sealed unsafe class ConstantFrameRateStage(AVRational rate, Action<Frame, long> emit) : IDisposable
{
    private readonly AVRational interval = new() { num = rate.den, den = rate.num };
    private readonly Frame held = new();
    private bool holding;
    private long heldIndex;
    private long origin;
    private AVRational originTimeBase;

    /// <summary>首个画面的时间及其时基；还没有画面时为空。</summary>
    public (long Time, AVRational TimeBase)? Origin => holding ? (origin, originTimeBase) : null;

    public void Push(Frame frame, long time, AVRational timeBase)
    {
        if (!holding)
            (origin, originTimeBase, heldIndex) = (time, timeBase, 0);
        else
        {
            // 滤镜重建后时基可能不同，起点按各自的时基换算。
            var index = MediaTime.Rescale(time - MediaTime.Rescale(origin, originTimeBase, timeBase), timeBase, interval);
            if (index <= heldIndex)
                return;
            EmitUntil(index);
            heldIndex = index;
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
