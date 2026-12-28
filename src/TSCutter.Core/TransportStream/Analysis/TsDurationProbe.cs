using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Packets;

namespace TSCutter.Core.TransportStream.Analysis;

/// <summary>
/// 判断 TS 按时间戳算出的时长是否明显不符合内容：沿文件均匀取点读 PCR，用各段“每字节时长”的中位数估算内容时长，
/// 相差数倍时再确认时钟确有跳变。只读取少量数据，不扫描整个文件。
/// </summary>
public static class TsDurationProbe
{
    /// <summary>沿文件读取 PCR 的位置数。</summary>
    internal const int SampleCount = 32;
    /// <summary>时长与估算相差达到这个倍数才视为异常。</summary>
    internal const double SuspiciousRatio = 3;
    /// <summary>相差不足这么多秒时不提示，避免对很短的文件报告。</summary>
    internal const double MinimumDifferenceSeconds = 60;
    /// <summary>相邻两个 PCR 向前超过这么多秒视为时钟跳变；倒退一律视为跳变。</summary>
    internal const double JumpSeconds = 10;

    private const int ChunkBytes = 64 * 1024;
    private const int MaximumSampleBytes = 1024 * 1024;
    private const int MinimumSamples = 8;
    private const long ClockWrap = 1L << 33;
    private const double ClockRate = 90000;

    /// <summary>
    /// 时长异常时返回按内容估算的秒数；时长正常、文件过短或读不到足够的 PCR 时返回 null。
    /// </summary>
    /// <param name="layout">已探测到的包结构。</param>
    /// <param name="durationSeconds">按时间戳算出、正在显示的时长。</param>
    /// <param name="programPcrPid">正在显示的节目声明的 PCR PID；为 null 或文件开头没有它的 PCR 时，取开头 PCR 最多的 PID。</param>
    public static Task<double?> EstimateIfSuspiciousAsync(string path, TsPacketLayout layout, double durationSeconds,
        int? programPcrPid, CancellationToken token) => Task.Run(() =>
    {
        using var stream = MediaFileUtil.OpenRead(path, 1, FileOptions.RandomAccess);
        return EstimateIfSuspicious(stream, layout, durationSeconds, programPcrPid, token);
    }, token);

    internal static double? EstimateIfSuspicious(Stream stream, TsPacketLayout layout, double durationSeconds,
        int? programPcrPid, CancellationToken token)
    {
        if (!layout.IsSupported || durationSeconds <= 0)
            return null;
        var buffer = ArrayPool<byte>.Shared.Rent(ChunkBytes + layout.PacketSize);
        try
        {
            return new Probe(stream, layout, buffer, token).Run(durationSeconds, programPcrPid);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>一个 PCR 及其所在包的文件位置。</summary>
    private readonly record struct Clock(long Position, long Value);

    private sealed class Probe(Stream stream, TsPacketLayout layout, byte[] buffer, CancellationToken token)
    {
        private readonly long length = stream.Length;
        private int pcrPid = -1;

        public double? Run(double durationSeconds, int? programPcrPid)
        {
            pcrPid = FindPcrPid(programPcrPid);
            if (pcrPid < 0)
                return null;
            var samples = new List<Clock>(SampleCount);
            for (var index = 0; index < SampleCount; index++)
            {
                var start = layout.PacketOffset + (long)((length - layout.PacketOffset) * (index / (double)SampleCount));
                if (ReadClock(start, Math.Min(length, start + MaximumSampleBytes)) is { } clock &&
                    (samples.Count == 0 || clock.Position > samples[^1].Position))
                    samples.Add(clock);
            }
            // 补上文件末尾的 PCR，最后一个取点之后的跳变也能发现。
            if (samples.Count > 0 && ReadLastClock() is { } last && last.Position > samples[^1].Position)
                samples.Add(last);
            if (samples.Count < MinimumSamples)
                return null;

            var intervals = samples.Zip(samples.Skip(1), (left, right) => (Left: left, Right: right)).ToArray();
            var rates = intervals.Select(item => Elapsed(item.Left, item.Right) / (item.Right.Position - item.Left.Position))
                .Order().ToArray();
            var rate = rates[rates.Length / 2];
            var estimate = rate * (length - layout.PacketOffset);
            if (estimate <= 0 || !IsFarApart(durationSeconds, estimate))
                return null;

            // 码率悬殊或画面只占一部分的正常录像也会偏离估算，但时钟是连续的；只有找到跳变才算异常。
            var suspect = intervals.MaxBy(item => Deviation(item.Left, item.Right, rate));
            return HasJump(suspect.Left, suspect.Right, rate) ? estimate : null;
        }

        private static bool IsFarApart(double duration, double expected) =>
            Math.Abs(duration - expected) >= MinimumDifferenceSeconds &&
            (duration >= expected * SuspiciousRatio || duration * SuspiciousRatio <= expected);

        /// <summary>两个 PCR 之间的秒数；33 位回绕按连续处理，倒退为负。</summary>
        private static double Elapsed(Clock left, Clock right)
        {
            var delta = (right.Value - left.Value) & (ClockWrap - 1);
            return (delta > ClockWrap / 2 ? delta - ClockWrap : delta) / ClockRate;
        }

        private static double Deviation(Clock left, Clock right, double rate) =>
            Math.Abs(Elapsed(left, right) - rate * (right.Position - left.Position));

        /// <summary>在一段范围内二分，逐步靠近偏差最大的位置，最后逐个比较相邻的 PCR。</summary>
        private bool HasJump(Clock left, Clock right, double rate)
        {
            while (right.Position - left.Position > MaximumSampleBytes)
            {
                var middle = left.Position + (right.Position - left.Position) / 2;
                // 中点之后读不到 PCR 时改读中点之前的一段；两边都没有就无法确认，倒退以外不算跳变。
                if ((ReadClock(middle, Math.Min(right.Position, middle + MaximumSampleBytes)) ??
                     ReadClock(Math.Max(left.Position + layout.PacketSize, middle - MaximumSampleBytes), middle)) is not { } clock)
                    return Elapsed(left, right) < 0;
                if (Deviation(left, clock, rate) >= Deviation(clock, right, rate))
                    right = clock;
                else
                    left = clock;
            }

            var previous = left;
            var found = false;
            Scan(left.Position + layout.PacketSize, right.Position, (pid, position, value) =>
            {
                if (pid != pcrPid)
                    return false;
                var clock = new Clock(position, value);
                found = IsJump(previous, clock);
                previous = clock;
                return found;
            });
            return found || IsJump(previous, right);
        }

        private static bool IsJump(Clock left, Clock right) => Elapsed(left, right) is < 0 or > JumpSeconds;

        /// <summary>优先用节目声明的 PID；文件开头一段没有它的 PCR 时，取这段中 PCR 最多的 PID。</summary>
        private int FindPcrPid(int? preferred)
        {
            var counts = new Dictionary<int, int>();
            Scan(layout.PacketOffset, Math.Min(length, layout.PacketOffset + MaximumSampleBytes), (found, _, _) =>
            {
                counts[found] = counts.GetValueOrDefault(found) + 1;
                return false;
            });
            if (preferred is { } pid && counts.ContainsKey(pid))
                return pid;
            return counts.Count == 0 ? -1 : counts.MaxBy(item => item.Value).Key;
        }

        /// <summary>文件末尾一段中的最后一个 PCR。</summary>
        private Clock? ReadLastClock()
        {
            Clock? result = null;
            Scan(Math.Max(layout.PacketOffset, length - MaximumSampleBytes), length, (pid, position, value) =>
            {
                if (pid == pcrPid)
                    result = new Clock(position, value);
                return false;
            });
            return result;
        }

        private Clock? ReadClock(long start, long end)
        {
            Clock? result = null;
            Scan(start, end, (pid, position, value) =>
            {
                if (pid != pcrPid)
                    return false;
                result = new Clock(position, value);
                return true;
            });
            return result;
        }

        /// <summary>按包读取一段范围并逐个交出 PCR，直到 <paramref name="found"/> 返回 true；失步处重新寻找同步。</summary>
        private void Scan(long start, long end, Func<int, long, long, bool> found)
        {
            var position = layout.AlignPosition(start);
            while (position >= 0 && position < end)
            {
                token.ThrowIfCancellationRequested();
                stream.Position = position;
                var count = stream.ReadAtLeast(buffer.AsSpan(0, ChunkBytes), ChunkBytes, throwOnEndOfStream: false);
                var offset = 0;
                while (offset + layout.PacketSize <= count)
                {
                    var packet = layout.GetPacketBody(buffer.AsSpan(0, count), offset);
                    if (packet[0] != TsPacket.SyncByte)
                    {
                        var sync = layout.FindPacketSync(buffer.AsSpan(offset, count - offset));
                        if (sync <= 0)
                        {
                            offset = Math.Max(offset + 1, count - layout.PacketSize * TsPacketLayout.SyncProbePacketCount);
                            break;
                        }
                        offset += sync;
                        continue;
                    }
                    if (position + offset >= end)
                        return;
                    // 传输错误的包内容不可信。
                    if ((packet[1] & 0x80) == 0 && TsTimestampFieldCodec.TryReadPcr(packet, out var value, out _, out _) &&
                        found(((packet[1] & 0x1F) << 8) | packet[2], position + offset, value))
                        return;
                    offset += layout.PacketSize;
                }
                if (offset == 0 || count < ChunkBytes)
                    return;
                position += offset;
            }
        }
    }
}
