using System;
using System.Threading;

namespace TSCutter.GUI.ViewModels.Media;

/// <summary>控制正在进行的转码暂停和继续。</summary>
internal sealed class TranscodePauseGate : IDisposable
{
    private readonly ManualResetEventSlim open = new(true);

    public void Pause() => open.Reset();
    public void Resume() => open.Set();
    public void Wait(CancellationToken token) => open.Wait(token);
    public void Dispose() => open.Dispose();
}

/// <summary>转发进度，暂停期间不返回，让报告进度的转码线程停在两个包之间；取消时立即结束等待。</summary>
internal sealed class PausableProgress(IProgress<MediaMuxProgress> inner, TranscodePauseGate gate, CancellationToken token)
    : IProgress<MediaMuxProgress>
{
    public void Report(MediaMuxProgress value)
    {
        inner.Report(value);
        // 100% 在输出文件已经完成之后才报告，此时不再等待。
        if (value.Percent < 100)
            gate.Wait(token);
    }
}
