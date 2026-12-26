using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Repair;

namespace TSCutter.Core.Editing;

public sealed partial class TsClipMergeAudioFrames
{
    // 在片尾前后查找音频的上限。码率很高的录像中几个 PES 也在此范围内；音轨已经没有数据时不再继续读取。
    private const long FramedTailBytes = 8L * 1024 * 1024;

    /// <summary>取得各音轨在 <paramref name="end"/> 处的音频终点，写入 <paramref name="ends"/>；查不到的音轨不写入。</summary>
    private static async Task ReadFramedEndsAsync(Stream source, long start, long end, IReadOnlyList<int> pids,
        TsPacketLayout layout, Dictionary<int, long> ends, CancellationToken token)
    {
        var pending = pids.ToList();
        for (var window = (long)layout.PacketSize * 512; pending.Count > 0; window *= 4)
        {
            var tailStart = end - Math.Min(end - start, window);
            tailStart += (end - tailStart) % layout.PacketSize;
            var records = await ReadPesAsync(source, tailStart, pending, layout, end, token,
                scanLimit: end - tailStart + window).ConfigureAwait(false);
            var widest = tailStart == start && end + window >= source.Length || window * 4 > FramedTailBytes;
            foreach (var pid in pending.ToArray())
            {
                // 读到片尾之后的 PES 才能确定没有漏掉尚未读完的最后一个；已读到最大范围时直接采用。
                if (!widest && !records[pid].Any(record => record.Start >= end) ||
                    FramedAudioEnd(records[pid], end) is not { } audioEnd)
                    continue;
                ends[pid] = audioEnd;
                pending.Remove(pid);
            }
            if (widest)
                break;
        }
    }

    /// <summary>
    /// <paramref name="end"/> 之前最后一个 PES 中音频的结束时间（33 位 PTS），用于 MPEG 音频、ADTS 与 LATM。
    /// 各 PES 的帧数可以不同，不能用相邻 PES 的间隔代替。无法确认帧边界时返回 null。
    /// </summary>
    private static long? FramedAudioEnd(List<Pes> records, long end)
    {
        var selected = records.FindLastIndex(record => record.Start < end);
        if (selected < 0 || !records[selected].Reliable || CountFrames(records[selected].Body) is not { } last)
            return null;
        var pts = PesPts(records[selected]);
        double duration;
        if (last.SampleRate > 0)
            duration = last.Samples * 90_000d / last.SampleRate;
        else
        {
            // LATM 的帧头不含采样率，帧长取自前一个 PES 的间隔与帧数。
            if (selected == 0 || !records[selected - 1].Reliable || CountFrames(records[selected - 1].Body) is not { } previous)
                return null;
            duration = (double)((pts - PesPts(records[selected - 1])) & TimestampMask) / previous.Frames * last.Frames;
        }
        // 一个 PES 不会包含数秒的音频，超出时说明时间戳不连续。
        return duration <= 5 * 90_000 ? (pts + (long)Math.Round(duration)) & TimestampMask : null;
    }

    private const long TimestampMask = (1L << 33) - 1;
    private const int FramedHeaderLength = 7;

    private static long PesPts(Pes pes) => TsTimestampFieldCodec.ReadPesTimestamp(pes.Header.AsSpan(9, 5));

    /// <summary>
    /// 统计在一个 PES 中开始的帧，包括在下一个 PES 中才结束的最后一帧；开头属于上一帧的数据不计，PES 的 PTS 对应首个在其中开始的帧。
    /// </summary>
    private static (int Start, int Frames, long Samples, int SampleRate)? CountFrames(ReadOnlySpan<byte> body, bool av3a = false)
    {
        for (var start = 0; start < body.Length; start++)
        {
            var frames = 0;
            long samples = 0;
            var rate = 0;
            var offset = start;
            while (offset < body.Length && TryFramedHeader(body[offset..], out var length, out var count, out var sampleRate, av3a) &&
                   (frames == 0 || sampleRate == rate && SameFraming(body[start..], body[offset..])))
            {
                frames++;
                samples += count;
                rate = sampleRate;
                offset += length;
                // 余下的数据不够一个帧头，也是下一帧的开头。
                if (body.Length - offset is > 0 and < FramedHeaderLength && body[offset] == body[start])
                {
                    frames++;
                    samples += count;
                    offset = body.Length;
                }
            }
            // 各帧须首尾相接直到 PES 末尾；不从 PES 开头开始时，还须至少有一个完整的帧，避免误认载荷中的同步字。
            if (frames > 0 && offset >= body.Length && (start == 0 || frames > 1 || offset == body.Length))
                return (start, frames, samples, rate);
        }
        return null;
    }

    /// <summary>首个在 PES 中开始的帧的位置，用于 MPEG 音频、ADTS、LATM 与菁彩声；无法确认帧边界时返回 null。</summary>
    internal static int? FirstFrameStart(ReadOnlySpan<byte> body) => (CountFrames(body) ?? CountFrames(body, av3a: true))?.Start;

    /// <summary>数据以 MPEG 音频、ADTS、LATM、菁彩声、AC-3 或 E-AC-3 的帧头开始。</summary>
    internal static bool StartsWithFrameHeader(ReadOnlySpan<byte> data) =>
        TryFramedHeader(data, out _, out _, out _) || TryFramedHeader(data, out _, out _, out _, av3a: true) ||
        TryFrame(data, out _, out _, requireComplete: false);

    // ADTS 与 MPEG 音频的前两个字节在同一音轨中不变；LATM 的第二个字节含帧长，只比较同步字。
    private static bool SameFraming(ReadOnlySpan<byte> first, ReadOnlySpan<byte> next) =>
        first[0] == next[0] && (first[0] == 0x56 || first[1] == next[1]);

    private static bool TryFramedHeader(ReadOnlySpan<byte> data, out int length, out int samples, out int sampleRate, bool av3a = false)
    {
        length = samples = sampleRate = 0;
        if (av3a)
            return data.Length >= 9 && TsMultiSourceRepairService.TryGetAv3aFrameLength(data[..9], out length);
        if (data.Length < FramedHeaderLength)
            return false;
        if (data[0] == 0x56 && (data[1] & 0xE0) == 0xE0)
        {
            length = 3 + (((data[1] & 0x1F) << 8) | data[2]);
            return length > 3;
        }
        if ((data[1] & 0xF6) == 0xF0)
            return TryAdtsHeader(data, out length, out samples, out sampleRate);
        length = ReadMpegAudioFrameLength(data, out sampleRate, out var layer);
        samples = layer == 3 ? 384 : layer == 2 || (data[1] & 0x18) == 0x18 ? 1152 : 576;
        return length > 0;
    }
}
