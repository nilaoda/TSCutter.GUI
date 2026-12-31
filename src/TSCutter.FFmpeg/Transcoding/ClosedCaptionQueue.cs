using System;
using System.Collections.Generic;

namespace TSCutter.FFmpeg.Transcoding;

/// <summary>
/// 从解码画面上取下的隐藏字幕，按时间交给输出画面，每段只交出一次。去隔行会把一帧变成两帧，恒定帧率输出会重复或丢弃画面，
/// 字幕留在画面上会重复或缺失。
/// </summary>
internal sealed class ClosedCaptionQueue
{
    // 滤镜和帧率处理只滞后几个画面；积压过多说明时间异常，不再等待。
    private const int MaximumPending = 32;

    private readonly Queue<(long Time, byte[] Captions)> pending = new();

    public void Add(long time, ReadOnlySpan<byte> captions)
    {
        if (!captions.IsEmpty)
            pending.Enqueue((time, captions.ToArray()));
    }

    /// <summary>取出不晚于 <paramref name="time"/> 的字幕，依次合并；一个画面放不下的留给下一个画面。</summary>
    public byte[] Take(long time)
    {
        byte[] result = [];
        while (pending.TryPeek(out var next) && (next.Time <= time || pending.Count > MaximumPending) &&
               (result.Length == 0 || result.Length + next.Captions.Length <= ClosedCaptionMetadata.MaximumBytes))
        {
            pending.Dequeue();
            result = result.Length == 0 ? next.Captions : [.. result, .. next.Captions];
        }
        return result;
    }
}
