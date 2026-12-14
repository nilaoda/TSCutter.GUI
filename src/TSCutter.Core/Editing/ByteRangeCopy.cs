using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TSCutter.Core.Editing;

/// <summary>按左闭右开的字节范围复制可定位源流。只负责范围校验和复制，不创建或清理输出。</summary>
public static class ByteRangeCopy
{
    /// <summary>大块顺序 IO，减少每块异步读写的调度开销。</summary>
    public const int BufferSize = 4 * 1024 * 1024;

    /// <summary>
    /// 补全并校验范围：<paramref name="end"/> 为负数或小于起点时复制到源结尾。
    /// 起点为负数时抛出 <see cref="ArgumentOutOfRangeException"/>；范围超出源长度时抛出 <see cref="EndOfStreamException"/>。
    /// </summary>
    public static (long Start, long End) ResolveRange(long sourceLength, long start, long end)
    {
        if (end < 0 || end < start)
            end = sourceLength;
        if (start < 0)
            throw new ArgumentOutOfRangeException(nameof(start));
        if (end < start || start > sourceLength || end > sourceLength)
            throw new EndOfStreamException();
        return (start, end);
    }

    /// <summary>
    /// 把 [<paramref name="start"/>, <paramref name="end"/>) 写入目标流。每写完一块报告累计百分比和本块字节数，结束时报告 (100, 0)。
    /// 源在复制中途变短时抛出 <see cref="EndOfStreamException"/>；取消时抛出 <see cref="OperationCanceledException"/>。
    /// </summary>
    public static async Task CopyAsync(Stream source, Stream destination, long start, long end,
        Action<double, long>? progress = null, CancellationToken cancellationToken = default)
    {
        var totalBytes = end - start;
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            source.Seek(start, SeekOrigin.Begin);
            var totalBytesRead = 0L;
            while (totalBytesRead < totalBytes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var bytesToRead = (int)Math.Min(BufferSize, totalBytes - totalBytesRead);
                var bytesRead = await source.ReadAsync(buffer.AsMemory(0, bytesToRead), cancellationToken).ConfigureAwait(false);
                if (bytesRead <= 0)
                    throw new EndOfStreamException();

                await destination.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
                totalBytesRead += bytesRead;
                progress?.Invoke(totalBytesRead * 100.0 / totalBytes, bytesRead);
            }
            progress?.Invoke(100, 0);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
