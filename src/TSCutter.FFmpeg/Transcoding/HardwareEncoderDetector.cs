using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TSCutter.FFmpeg.Transcoding;

/// <summary>
/// 在后台线程检测本机能用哪些显卡编码，不阻塞界面。程序运行期间只检测一次，之后直接给出结果。
/// </summary>
public sealed class HardwareEncoderDetector
{
    /// <summary>等待显卡驱动的最长时间，正常只需几秒。</summary>
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);
    private readonly Func<IEnumerable<HardwareEncoderSupport>> probe;
    private readonly Lock sync = new();
    private readonly List<HardwareEncoderSupport> found = [];
    private Task? detection;

    internal HardwareEncoderDetector(Func<IEnumerable<HardwareEncoderSupport>> probe) => this.probe = probe;

    public static HardwareEncoderDetector Shared { get; } = new(HardwareEncoderProbe.Run);

    /// <summary>
    /// 等待检测完成。显卡驱动长时间不返回时，到时间先给出已经确认的编码；检测仍在后台继续，再次调用可以得到新的结果。
    /// </summary>
    public async Task<IReadOnlyList<HardwareEncoderSupport>> DetectAsync(CancellationToken token, TimeSpan? timeout = null)
    {
        Task running;
        lock (sync)
            // 驱动可能一直不返回，使用单独的后台线程，不占用线程池，也不妨碍程序退出。
            running = detection ??= Task.Factory.StartNew(Detect, CancellationToken.None, TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        try
        {
            await running.WaitAsync(timeout ?? DefaultTimeout, token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
        lock (sync)
            return [.. found];
    }

    private void Detect()
    {
        try
        {
            foreach (var support in probe())
                lock (sync)
                    found.Add(support);
        }
        catch (FFmpegRuntimeException)
        {
            // 没有可用的 FFmpeg 时不保留结果，下次再检测。
            lock (sync)
                detection = null;
        }
    }
}
