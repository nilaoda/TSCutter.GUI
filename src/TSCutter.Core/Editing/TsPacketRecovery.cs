using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.TransportStream.Packets;

namespace TSCutter.Core.Editing;

/// <summary>普通 TS 中途失步时才查找下一组同步包，所有切点和改写位置仍使用原文件偏移。</summary>
internal static class TsPacketRecovery
{
    // 仅在包头缺失时调用。先检查附近的完整包头，短间隙无需读满整个探测上限。
    internal static async ValueTask<long> ResumeAsync(Stream source, long lost, long end, CancellationToken token,
        TsClipMergeStreamOutput? copy = null)
    {
        var length = (int)Math.Min(end - lost, TsPacketLayout.MaximumDetectBytes);
        var probe = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            source.Position = lost;
            var count = Math.Min(length, 4096);
            await source.ReadExactlyAsync(probe.AsMemory(0, count), token).ConfigureAwait(false);
            var (size, sync) = TsPacketLayout.FindLayout(probe.AsSpan(0, count));
            if (size == 0 && count < length)
            {
                await source.ReadExactlyAsync(probe.AsMemory(count, length - count), token).ConfigureAwait(false);
                (size, sync) = TsPacketLayout.FindLayout(probe.AsSpan(0, length));
            }
            if (size != TsPacket.Size || sync <= 0)
                throw new TsClipMergeException(TsClipMergeErrorCode.SourceChanged, lost);
            // 原流合并保留异常字节，不改写其中的时间戳和连续计数器；按节目组包只保留可识别的包。
            if (copy is not null)
                await copy.WriteAsync(probe.AsMemory(0, sync), lost, token).ConfigureAwait(false);
            source.Position = lost + sync;
            return source.Position;
        }
        finally { ArrayPool<byte>.Shared.Return(probe); }
    }

    // 文件末尾按最后一组同步包对齐，不能沿用失步之前的包相位。
    internal static long CompleteEnd(Stream source, TsPacketLayout layout, long length)
    {
        if (layout.IsM2ts)
            return layout.AlignPosition(length);
        Span<byte> tail = stackalloc byte[TsPacket.Size * (TsPacketLayout.SyncProbePacketCount + 1)];
        var saved = source.Position;
        try
        {
            tail = tail[..(int)Math.Min(length, tail.Length)];
            source.Position = length - tail.Length;
            source.ReadExactly(tail);
            var (size, sync) = TsPacketLayout.FindLayout(tail);
            return size == TsPacket.Size ? length - (tail.Length - sync) % TsPacket.Size : layout.AlignPosition(length);
        }
        finally { source.Position = saved; }
    }
}
