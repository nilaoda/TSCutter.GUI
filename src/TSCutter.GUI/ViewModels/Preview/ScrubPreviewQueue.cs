using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using TSCutter.GUI.Models.Preview;

namespace TSCutter.GUI.ViewModels.Preview;

/// <summary>拖动时间轴时的连续预览：只解码最新请求的位置，来不及显示的旧位置直接丢弃。</summary>
internal sealed class ScrubPreviewQueue(VideoPreviewViewModel preview)
{
    private const int DefaultWidth = 1280;
    private const int DefaultHeight = 720;

    private readonly Lock sync = new();
    private ScrubRequest? pending;
    private CancellationTokenSource? activeCancellation;
    private Task worker = Task.CompletedTask;
    private long generation;
    private bool accepting;
    private bool workerRunning;

    /// <summary>开始一次拖动，之后的 <see cref="Request"/> 才会被接受。</summary>
    public void Begin()
    {
        lock (sync)
        {
            if (preview.IsLoading)
                return;
            generation++;
            accepting = true;
            pending = null;
            activeCancellation?.Cancel();
        }
    }

    public void Request(double timeSeconds, PixelSize targetSize = default)
    {
        // 拖动预览暂停连续输出，保留播放会话供新位置复用。
        preview.Playback.Pause();
        var startWorker = false;
        lock (sync)
        {
            if (preview.IsLoading || !accepting || !preview.IsInitialized)
                return;

            pending = new ScrubRequest(
                generation,
                TimeSpan.FromSeconds(Math.Clamp(timeSeconds, 0, preview.DurationMax)),
                targetSize.Width > 0 && targetSize.Height > 0 ? targetSize : new PixelSize(DefaultWidth, DefaultHeight));
            if (!workerRunning)
            {
                workerRunning = true;
                startWorker = true;
            }
        }

        if (!startWorker)
            return;

        var started = ProcessAsync();
        lock (sync)
            worker = started;
    }

    /// <summary>不再接受新的位置并取消正在解码的画面，返回等待它退出的任务。</summary>
    public Task Stop()
    {
        lock (sync)
        {
            generation++;
            accepting = false;
            pending = null;
            activeCancellation?.Cancel();
            return worker;
        }
    }

    /// <summary>结束拖动预览，并等待正在解码的画面退出。</summary>
    public async Task CompleteAsync() => await Stop();

    private async Task ProcessAsync()
    {
        while (true)
        {
            ScrubRequest request;
            CancellationTokenSource cancellation;
            VideoInstance? video;
            lock (sync)
            {
                if (pending is not { } next)
                {
                    workerRunning = false;
                    return;
                }

                request = next;
                pending = null;
                cancellation = new CancellationTokenSource();
                activeCancellation = cancellation;
                video = preview.Video;
            }

            if (video is null)
            {
                Release(cancellation);
                continue;
            }

            preview.DecodingOpCount++;
            try
            {
                var stopwatch = Stopwatch.StartNew();
                var result = await video.DecodeAtTimeAsync(
                    request.Time,
                    request.TargetSize.Width,
                    request.TargetSize.Height,
                    cancellation.Token);
                stopwatch.Stop();

                bool shouldPublish;
                lock (sync)
                    shouldPublish = accepting && request.Generation == generation;

                if (shouldPublish)
                {
                    preview.DecodeCost = stopwatch.ElapsedMilliseconds;
                    preview.ShowFrame(result);
                    preview.UpdateDecodeMode();
                }
                else
                    VideoPreviewViewModel.DisposeResult(result);
            }
            catch (OperationCanceledException)
            {
                // 新拖动会话或最终 seek 已取代当前预览。
            }
            catch (Exception exception)
            {
                // 拖动预览失败时保留上一帧，最终 seek 仍会报告真正的解码错误。
                Console.WriteLine($"Scrub preview failed: {exception}");
            }
            finally
            {
                preview.DecodingOpCount = Math.Max(0, preview.DecodingOpCount - 1);
                Release(cancellation);
            }
        }
    }

    private void Release(CancellationTokenSource cancellation)
    {
        lock (sync)
        {
            if (ReferenceEquals(activeCancellation, cancellation))
                activeCancellation = null;
        }
        cancellation.Dispose();
    }

    private readonly record struct ScrubRequest(long Generation, TimeSpan Time, PixelSize TargetSize);
}
