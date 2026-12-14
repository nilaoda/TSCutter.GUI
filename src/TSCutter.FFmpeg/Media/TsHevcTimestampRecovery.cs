using System;
using System.IO;
using FFmpeg.AutoGen.Abstractions;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// HEVC 参数集在上一个 PES 末尾、AUD 和 IDR 在下一个 PES 时，FFmpeg 的解析器可能把它们
/// 合成一个没有位置和时间戳的关键包。只接受从同流上一包起能逐字节验证的相邻 PES，不按帧率推算。
/// </summary>
internal sealed unsafe class TsHevcTimestampRecovery(MediaInputFile input, string path, int pid)
{
    private const long TimestampMask = (1L << 33) - 1;
    private const int ScanLimit = 8 * 1024 * 1024;
    private readonly record struct Anchor(long Position, long Pts, int Size);
    private Anchor previous;

    public static TsHevcTimestampRecovery?[]? Create(MediaInputFile input)
    {
        if (input.InputPath is not { } path || input.InputFormat?.Name != "mpegts" ||
            input.Pb == null || input.Pb->seekable == 0 || (!Path.IsPathFullyQualified(path) && path.Contains(':')))
            return null;

        TsHevcTimestampRecovery?[]? streams = null;
        foreach (var stream in input.Streams)
        {
            if (stream.Codecpar?.CodecId != AVCodecID.AV_CODEC_ID_HEVC || stream.TimeBase is not { num: 1, den: 90000 })
                continue;
            streams ??= new TsHevcTimestampRecovery?[input.Streams.Count];
            streams[stream.Index] = new(input, path, stream.Id);
        }
        return streams;
    }

    // 仅供重新打包使用；这里没有上一 PES 末尾的参数集，不能作为字节直拷的起点。
    public long? PicturePesPosition { get; private set; }

    public void Reset()
    {
        previous = default;
        PicturePesPosition = null;
    }

    public void Observe(AVPacket* packet)
    {
        var anchor = previous;
        Reset();
        if ((packet->flags & ffmpeg.AV_PKT_FLAG_CORRUPT) != 0 || packet->size <= 0 || packet->data == null)
            return;
        if (packet->pts != TimelinePts.None)
        {
            if (packet->pos >= 0)
                previous = new(packet->pos, packet->pts, packet->size);
            return;
        }
        if (anchor.Size == 0 || packet->pos >= 0 || (packet->flags & ffmpeg.AV_PKT_FLAG_KEY) == 0 ||
            packet->size > ScanLimit - anchor.Size)
            return;

        var data = new ReadOnlySpan<byte>(packet->data, packet->size);
        var aud = FindAudHeader(data);
        if (aud < 0 || input.IsInterrupted)
            return;
        try
        {
            using var source = MediaFileUtil.OpenRead(path, 64 * 1024, allowConcurrentWrite: true);
            if (!TryMatch(source, anchor, data, aud, out var pts, out var dts, out var position) ||
                (packet->dts != TimelinePts.None && packet->dts != dts))
                return;
            // AUD 所在 PES 不含解码必需的参数集，不是独立的二进制剪切点；保留 pos = -1。
            PicturePesPosition = position;
            packet->pts = pts;
            if (packet->dts == TimelinePts.None)
                packet->dts = dts;
        }
        catch (IOException)
        {
            // 辅助读取不可用时，保留原始包。
        }
    }

    private static int FindAudHeader(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> types = [32, 33, 34, 35]; // 参数集 VPS、SPS、PPS 之后必须紧跟访问单元分隔符 AUD。
        var index = 0;
        var aud = -1;
        foreach (var range in VideoBitstream.EnumerateNals(data[..Math.Min(data.Length, 4096)], 0))
        {
            var type = VideoBitstream.NalType(data[range], hevc: true);
            if (index == types.Length)
                return VideoBitstream.IsIdr(type, hevc: true) ? aud : -1;
            if (type != types[index++])
                return -1;
            if (type == 35)
                aud = range.Start.Value;
        }
        return -1;
    }

    private bool TryMatch(FileStream source, Anchor anchor, ReadOnlySpan<byte> data, int aud,
        out long pts, out long dts, out long position)
    {
        position = -1;
        pts = dts = TimelinePts.None;
        source.Position = anchor.Position;
        Span<byte> packet = stackalloc byte[TsPacket.Size];
        var continuity = -1;
        int? declaredEnd = null;
        // 首个 PES 载荷的前 Size 字节已归入上一包，剩余字节必须与当前包开头的参数集完全一致。
        var offset = -anchor.Size;
        for (var scanned = 0; scanned <= ScanLimit - packet.Length; scanned += packet.Length)
        {
            if (scanned % (256 * TsPacket.Size) == 0 && input.IsInterrupted)
                return false;
            source.ReadExactly(packet);
            if (!TsPacketParser.TryParse(packet, out var info))
                return false;
            if (scanned == 0 && (info.Pid != pid || !info.PayloadStart || !info.HasPayload))
                return false;
            if (info.Pid != pid)
                continue;
            if (info.TransportError || info.Discontinuity || info.ScramblingControl != 0)
                return false;
            if (!info.HasPayload)
                continue;
            if (continuity >= 0 && info.ContinuityCounter != ((continuity + 1) & 15))
                return false;
            continuity = info.ContinuityCounter;

            ReadOnlySpan<byte> payload = packet[info.PayloadOffset..];
            if (info.PayloadStart)
            {
                if (!TsTimestampFieldCodec.HasValidPesTimestampHeader(payload, out var hasDts) ||
                    payload[3] is < 0xE0 or > 0xEF || (payload[6] & 0x30) != 0 || 9 + payload[8] > payload.Length)
                    return false;
                if (declaredEnd.HasValue && declaredEnd != offset)
                    return false;
                var length = (payload[4] << 8) | payload[5];
                declaredEnd = length == 0 ? null : offset + length - 3 - payload[8];
                var rawPts = TsTimestampFieldCodec.ReadPesTimestamp(payload[9..]);
                var anchorRaw = anchor.Pts & TimestampMask;
                if (scanned == 0)
                {
                    if (rawPts != anchorRaw)
                        return false;
                }
                else
                {
                    // 只允许跨越一个 PES 边界，且新 PES 的载荷必须从 AUD 的三字节或四字节起始码开始。
                    if (pts != TimelinePts.None || aud - offset is not (3 or 4) || data[offset] != 0)
                        return false;
                    // PES 仅标 PTS 时，DTS 与 PTS 相同；沿用上一包所在的 33 位回绕周期。
                    position = anchor.Position + scanned;
                    var rawDts = hasDts ? TsTimestampFieldCodec.ReadPesTimestamp(payload[14..]) : rawPts;
                    pts = TsTimestampFieldCodec.UnwrapTimestamp(rawPts, anchorRaw, anchor.Pts - anchorRaw);
                    dts = TsTimestampFieldCodec.UnwrapTimestamp(rawDts, rawPts, pts - rawPts);
                }
                payload = payload[(9 + payload[8])..];
            }
            var skip = Math.Clamp(-offset, 0, payload.Length);
            offset += skip;
            payload = payload[skip..];
            if (payload.IsEmpty)
                continue;
            if (!data[offset..].StartsWith(payload))
                return false;
            offset += payload.Length;
            if (offset == data.Length)
                return pts != TimelinePts.None && (!declaredEnd.HasValue || declaredEnd == offset);
        }
        return false;
    }
}
