using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.TransportStream.Packets;

namespace TSCutter.Core.Editing;

// 非视频 PES 可能跨过视频切点。只丢弃由剪切造成的残缺载荷，保留源流本身的传输异常。
internal sealed class TsJoinPesBoundary(string path, int pid, bool audio, bool dolby = false, bool enhancedDolby = false)
{
    private readonly byte[] previousPayload = new byte[TsPacket.Size];
    private readonly Queue<long>? dolbyTailStarts = dolby ? new Queue<long>(5) : null;
    private long firstPesStart = -1;
    private int lastCounter = -1;
    private bool hasLeadingContinuation;
    private bool protectBoundary;
    private long pesStart = -1;
    private long prefix;
    private int prefixBytes;
    private long payloadBytes;
    private long keepFrom;
    private long keepUntil = long.MaxValue;

    internal bool IsAudio => audio;

    // 返回 false 表示片头载荷缺少 PES 头。若这部分数据本身有传输错误，预检会拒绝拼接，而不是直接丢包。
    public bool Observe(ReadOnlySpan<byte> packet, TsPacketInfo info, long position, out bool startsPes)
    {
        startsPes = false;
        if (!info.IsValid || info.TransportError)
        {
            protectBoundary = true;
            if (info.TransportError)
                lastCounter = -1;
            return true;
        }
        if (!info.HasPayload)
        {
            if (info.Discontinuity)
            {
                protectBoundary = true;
                lastCounter = -1;
            }
            return true;
        }

        var duplicate = lastCounter == info.ContinuityCounter && packet.SequenceEqual(previousPayload);
        var gap = !duplicate && lastCounter >= 0 && !info.Discontinuity && info.ContinuityCounter != ((lastCounter + 1) & 15);
        if (!duplicate)
        {
            lastCounter = info.ContinuityCounter;
            packet.CopyTo(previousPayload);
        }
        if (info.PayloadStart && !duplicate)
        {
            if (pesStart < 0 && hasLeadingContinuation)
            {
                if (protectBoundary || gap)
                    throw BoundaryError(TsJoinError.LeadingPes,
                        "Cannot trim PES continuation at the start without losing source transport data.");
                keepFrom = position;
            }
            startsPes = true;
            pesStart = position;
            if (firstPesStart < 0)
                firstPesStart = position;
            if (dolbyTailStarts is not null)
            {
                if (dolbyTailStarts.Count == 5)
                    dolbyTailStarts.Dequeue();
                dolbyTailStarts.Enqueue(position);
            }
            prefix = 0;
            prefixBytes = 0;
            payloadBytes = 0;
            protectBoundary = false;
        }

        // 不能丢失重复包、源流中的连续计数器跳变或适配字段中的独立信息（如 PCR、不连续标志和拼接信息）。
        var hasBoundaryMetadata = info.Discontinuity || info.PcrFlag || info.OpcrFlag ||
            info.HasSplicingPoint || info.HasPrivateData || info.HasAdaptationExtension;
        protectBoundary |= duplicate || gap || hasBoundaryMetadata;
        if (pesStart < 0)
        {
            hasLeadingContinuation = true;
            return false;
        }
        if (!duplicate)
        {
            AppendPayload(packet[info.PayloadOffset..]);
        }
        return true;
    }

    private void AppendPayload(ReadOnlySpan<byte> payload)
    {
        payloadBytes += payload.Length;
        foreach (var value in payload[..Math.Min(6 - prefixBytes, payload.Length)])
        {
            prefix = (prefix << 8) | value;
            prefixBytes++;
        }
    }

    // true 表示片尾最后一个 PES 被剪掉；调用方回滚该 PES 对首包 CC 及时间线的统计。
    public async ValueTask<bool> CompleteAsync(Stream source, long end, TsPacketLayout layout, byte[] buffer,
        CancellationToken token)
    {
        if (pesStart < 0)
        {
            if (hasLeadingContinuation)
            {
                if (protectBoundary)
                    throw BoundaryError(TsJoinError.LeadingPes,
                        "Cannot trim PES continuation at the start without losing source transport data.");
                keepFrom = long.MaxValue;
            }
            return false;
        }
        if (source.Length - end < layout.PacketSize)
            return false; // 源文件末尾已有的残缺不算剪切造成的截断。
        var pes = audio ? "audio PES" : "PES";
        if (prefixBytes == 6 && payloadBytes >= DeclaredLength())
            return false;
        if (protectBoundary)
            throw CannotTrim();

        // 仅凭声明长度无法区分切点截断和源流丢包。还要检查切点后的续包能否补齐声明的长度。
        source.Position = end;
        var remaining = Math.Min(source.Length - end, TsClipMerger.MaximumScanBytes);
        while (remaining >= layout.PacketSize)
        {
            var position = source.Position;
            var count = (int)Math.Min(remaining, Math.Min(buffer.Length, layout.PacketSize * 348));
            count -= count % layout.PacketSize;
            await source.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            remaining -= count;
            for (var offset = 0; offset < count; offset += layout.PacketSize)
            {
                var packet = layout.GetPacketBody(buffer.AsSpan(), offset);
                if (TsJoinService.ReadPid(packet, position + offset) != pid)
                    continue;
                var info = TsPacketParser.Parse(packet);
                if (!info.IsValid || info.TransportError || info.Discontinuity || info.ScramblingControl != 0)
                    throw CannotTrim();
                if (!info.HasPayload)
                    continue;
                if (info.PayloadStart || info.ContinuityCounter != ((lastCounter + 1) & 15))
                    throw CannotTrim();
                lastCounter = info.ContinuityCounter;
                AppendPayload(packet[info.PayloadOffset..]);
                if (prefixBytes < 6 || payloadBytes < DeclaredLength())
                    continue;
                if (payloadBytes != DeclaredLength())
                    throw CannotTrim();
                keepUntil = pesStart;
                return true;
            }
        }
        throw CannotTrim();

        long DeclaredLength()
        {
            if ((prefix >> 24) != 1 || (prefix & 0xFFFF) == 0)
                throw BoundaryError(TsJoinError.TailPesLength, $"Cannot verify the {pes} length at the end of this cut.");
            return (prefix & 0xFFFF) + 6;
        }

        InvalidDataException CannotTrim() => BoundaryError(TsJoinError.TailPesTrim,
            $"Cannot trim the final {pes} without losing source transport data.");
    }

    public bool KeepsPayloadAt(long position) => position >= keepFrom && position < keepUntil;
    public bool ChecksDolbyFrames => dolbyTailStarts is not null;

    public async ValueTask<long?> VerifyDolbyEdgesAsync(Stream source, long end, TsPacketLayout layout, CancellationToken token)
    {
        if (dolbyTailStarts is null || firstPesStart < 0 || firstPesStart >= keepUntil)
            return null;
        var cut = Math.Min(end, keepUntil);
        var tailStarts = dolbyTailStarts.Where(position => position < cut).Reverse().ToArray();
        var verifyDependentFrames = enhancedDolby && source.Length - cut >= layout.PacketSize;
        var (safe, endPts) = await TsClipMergeAudioFrames.VerifyJoinDolbyEdgesAsync(source, pid, layout,
            firstPesStart, tailStarts, cut, verifyDependentFrames, token).ConfigureAwait(false);
        if (!safe)
            throw BoundaryError(TsJoinError.DolbyBoundary, "Cannot verify complete AC-3/E-AC-3 audio frames at the cut.");
        return endPts;
    }

    private InvalidDataException BoundaryError(TsJoinError code, string message) =>
        TsJoinFailure.Create(code, path, $"{message} (PID 0x{pid:X4}, {path})", pid, audio: audio);
}
