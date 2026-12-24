using System;
using System.Threading;

namespace TSCutter.FFmpeg.Editing;

/// <summary>
/// 片段开始前从更早的位置读取字幕时的提示。读取期间导出进度不前进，超过 <see cref="Delay"/> 才报告 true，
/// 释放时报告 false；很快读完时什么都不报告。读取可能长时间不返回数据包，所以由计时器触发。
/// </summary>
internal sealed class SubtitleLookbackNotice : IDisposable
{
    internal static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(500);

    private readonly Lock gate = new();
    private readonly IProgress<bool> progress;
    private readonly Timer timer;
    private bool shown;
    private bool ended;

    private SubtitleLookbackNotice(IProgress<bool> progress, TimeSpan delay)
    {
        this.progress = progress;
        timer = new Timer(_ => Show(), null, delay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>开始读取；<paramref name="progress"/> 为 null 时不需要提示，返回 null。</summary>
    public static SubtitleLookbackNotice? Begin(IProgress<bool>? progress, TimeSpan? delay = null) =>
        progress is null ? null : new SubtitleLookbackNotice(progress, delay ?? Delay);

    private void Show()
    {
        lock (gate)
        {
            if (ended)
                return;
            shown = true;
            Report(true);
        }
    }

    // 计时器线程上的异常会使整个程序退出；提示显示不了不影响导出。
    private void Report(bool value)
    {
        try { progress.Report(value); }
        catch (Exception) { }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (ended)
                return;
            ended = true;
            if (shown)
                Report(false);
        }
        timer.Dispose();
    }
}
