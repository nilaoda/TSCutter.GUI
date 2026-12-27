using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Utils.Media;

namespace TSCutter.GUI.Services.Preview;

internal sealed class KeyFrameOverviewService : IAsyncDisposable
{
    private VideoInstance? decoder;

    public async Task<IReadOnlyList<KeyFrameIndexEntry>> OpenAsync(
        string filePath,
        CancellationToken cancellationToken = default,
        PreviewStreamSelection? streamSelection = null, bool enableSdrToneMapping = true,
        DiscInput? discInput = null)
    {
        await DisposeAsync().ConfigureAwait(false);
        // 总览只使用软件解码。缩略图尺寸很小，而硬件帧在回读到主机内存前
        // 仍需要完整的 4K/8K surface。保持软件解码可以限制 native surface
        // 的占用，同时不影响主预览使用硬件解码。
        decoder = new VideoInstance(filePath, enableHardwareDecoding: false, streamSelection,
            () => enableSdrToneMapping, discInput: discInput);
        try
        {
            await decoder.InitVideoAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return decoder.CreateEstimatedKeyFrameIndex();
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>解码 entry 时间处的关键帧，返回缩略图和画面的实际时间。</summary>
    public async Task<(Bitmap? Bitmap, TimeSpan Timestamp)> DecodeThumbnailAsync(
        KeyFrameIndexEntry entry,
        int width,
        int height,
        CancellationToken cancellationToken = default)
    {
        var activeDecoder = decoder ?? throw new InvalidOperationException("Overview decoder is not initialized.");
        var result = await activeDecoder.DecodeAtTimeAsync(
            entry.Timestamp,
            width,
            height,
            cancellationToken).ConfigureAwait(false);
        try
        {
            if (result.Bitmap is null)
                return (null, entry.Timestamp);
            var displayAspectRatio = result.RequiresSampleAspectRatioCorrection
                && result.SourcePixelSize.Width > 0
                && result.SourcePixelSize.Height > 0
                    ? result.SourcePixelSize.Width / (double)result.SourcePixelSize.Height
                    : 0;
            return (ImageUtil.CreateThumbnail(result.Bitmap, width, height, displayAspectRatio), result.FrameTimestamp);
        }
        finally
        {
            result.BitmapLease?.Dispose();
            if (result.BitmapLease is null)
                result.Bitmap?.Dispose();
            result.GpuFrame?.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        var activeDecoder = Interlocked.Exchange(ref decoder, null);
        if (activeDecoder is not null)
            activeDecoder.Dispose();
        await ValueTask.CompletedTask;
    }
}
