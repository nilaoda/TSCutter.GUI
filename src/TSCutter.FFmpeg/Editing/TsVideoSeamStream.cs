using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.FFmpeg.Media;

namespace TSCutter.FFmpeg.Editing;

/// <summary>
/// 包装合并输出，在写出时改写需要接续的片段（见 <see cref="TsVideoSeams"/>）；其余数据直接写入，不经缓冲。
/// 源文件中原有的 TEI、连续计数器跳号、重复包和失步处的数据都保留，只改能完整解析的切片头。
/// 切片头就地改写，包的数量和排列不变。防竞争字节增加而起始码前没有可用的零字节时，才在其后补一个包并顺延连续计数。
/// </summary>
internal sealed class TsVideoSeamStream(Stream inner, TsVideoSeams seams, bool leaveOpen) : Stream
{
    // 等待切片头读完时最多保留的数据；视频中断后仍有其他数据写入时不会一直积累。
    private const int MaximumHeldBytes = 1024 * 1024;

    private readonly List<(int[] Positions, byte[] Head)> growth = [];
    private readonly TsNalHeadReader reader = new(seams.VideoPid, seams.Hevc);
    private readonly byte[] rewritten = new byte[H264SeamNumbering.RewrittenHeadBytes];
    private readonly byte[] slice = new byte[H264SeamNumbering.RewrittenHeadBytes];
    private byte[] held = [];
    private int heldLength;
    private int parsed;
    private int segment = -1;
    private int counterShift;
    private bool active;
    private bool keyStarted;
    private bool subscribed;
    private bool synchronized = true;
    // 最近一个视频包的位置，后面可能跟着它的重复包；重复包等原包改完后取相同的载荷。
    private int lastVideoPacket = -1;
    private readonly List<(int Duplicate, int Original)> duplicates = [];
    private H264SeamNumbering? numbering;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    /// <summary>改写过的切片头个数。</summary>
    public long RewrittenHeaders { get; private set; }

    /// <summary>防竞争字节增加时补写的包的字节数。</summary>
    public long InsertedBytes { get; private set; }

    /// <summary>此后写入的数据属于下一段。</summary>
    public void BeginSegment()
    {
        Release(all: true);
        if (!subscribed)
            reader.HeadRead += RewriteHead;
        subscribed = true;
        segment++;
        keyStarted = false;
        if (segment == 0)
            return;
        lastVideoPacket = -1;
        numbering = seams.Hevc ? null : seams.BeginH264(segment, numbering is { Shifting: true } ? numbering : null);
        active = seams.Hevc || numbering is { MayRewrite: true };
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (PassesThrough)
        {
            inner.Write(buffer);
            return;
        }
        Append(buffer);
        Release(all: false);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (PassesThrough)
        {
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            return;
        }
        Append(buffer.Span);
        var ready = PrepareRelease(all: false);
        await inner.WriteAsync(held.AsMemory(0, ready), cancellationToken).ConfigureAwait(false);
        Discard(ready);
    }

    public override void Flush()
    {
        Release(all: true);
        inner.Flush();
    }

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        Release(all: true);
        await inner.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private bool PassesThrough => !active && counterShift == 0 && heldLength == 0;

    private void Append(ReadOnlySpan<byte> data)
    {
        EnsureCapacity(heldLength + data.Length);
        data.CopyTo(held.AsSpan(heldLength));
        heldLength += data.Length;
        while (parsed + seams.PacketSize <= heldLength)
        {
            // 源文件失步处的数据原样保留。
            if (!seams.FindPacket(held.AsSpan(0, heldLength), ref parsed, ref synchronized, complete: false))
            {
                reader.Abort();
                lastVideoPacket = -1;
                if (!synchronized)
                    break;
                continue;
            }
            var packet = held.AsSpan(parsed + seams.PrefixSize, TsPacket.Size);
            var end = parsed + seams.PacketSize;
            if (IsVideo(packet))
            {
                if (active && !reader.ReadPacket(packet, parsed + seams.PrefixSize))
                {
                    if (lastVideoPacket >= 0)
                        duplicates.Add((parsed + seams.PrefixSize, lastVideoPacket));
                }
                else if ((packet[3] & 0x10) != 0)
                    lastVideoPacket = parsed + seams.PrefixSize;
                ShiftCounter(packet, counterShift);
            }
            parsed = end;
            InsertGrowth();
        }
    }

    private void Release(bool all)
    {
        var ready = PrepareRelease(all);
        if (ready > 0)
            inner.Write(held, 0, ready);
        Discard(ready);
    }

    private int PrepareRelease(bool all)
    {
        if (all || parsed - (reader.PendingPosition ?? parsed) > MaximumHeldBytes)
        {
            reader.Complete();
            InsertGrowth();
        }
        var pending = active ? reader.PendingPosition ?? parsed : parsed;
        for (var index = duplicates.Count - 1; index >= 0; index--)
            if (all || duplicates[index].Original + TsPacket.Size <= pending)
            {
                CopyToDuplicate(duplicates[index].Original, duplicates[index].Duplicate);
                duplicates.RemoveAt(index);
            }
        if (all)
            return heldLength;
        // 最近的视频包留到下一个视频包到来，以便处理它的重复包。
        if (active && lastVideoPacket >= 0 && parsed - lastVideoPacket <= MaximumHeldBytes)
            pending = Math.Min(pending, lastVideoPacket - seams.PrefixSize);
        return Math.Min(pending, parsed);
    }

    private void CopyToDuplicate(int original, int duplicate)
    {
        var source = held.AsSpan(original, TsPacket.Size);
        var target = held.AsSpan(duplicate, TsPacket.Size);
        // 重复包的适配域（如 PCR）可以不同，只有载荷相同。
        if (TsPacketParser.TryParse(source, out var from) && TsPacketParser.TryParse(target, out var to) &&
            from.PayloadOffset == to.PayloadOffset)
            source[from.PayloadOffset..].CopyTo(target[to.PayloadOffset..]);
    }

    private void Discard(int count)
    {
        if (count == 0)
            return;
        held.AsSpan(count, heldLength - count).CopyTo(held);
        heldLength -= count;
        parsed = Math.Max(0, parsed - count);
        lastVideoPacket = lastVideoPacket < count ? -1 : lastVideoPacket - count;
        for (var index = 0; index < duplicates.Count; index++)
            duplicates[index] = (duplicates[index].Duplicate - count, duplicates[index].Original - count);
        reader.Shift(count);
    }

    private void RewriteHead()
    {
        if (!active)
            return;
        var head = reader.Head;
        if (seams.Hevc)
        {
            RewriteKeySlice(head);
            return;
        }
        if (numbering!.Read(head, rewritten, out var consumed, out var written, reader.IsDamaged))
        {
            RewrittenHeaders++;
            var positions = reader.Positions;
            var zeros = positions.Length - head.Length - 3;
            var spare = zeros + consumed - written;
            if (spare < 0)
                growth.Add((positions[..(zeros + 3 + consumed)].ToArray(), rewritten[..written]));
            else
            {
                // 长度差由起始码之前的零字节吸收。
                for (var index = 0; index < spare; index++)
                    held[positions[index]] = 0;
                held[positions[spare]] = held[positions[spare + 1]] = 0;
                held[positions[spare + 2]] = 1;
                for (var index = 0; index < written; index++)
                    held[positions[spare + 3 + index]] = rewritten[index];
            }
        }
        active = numbering.MayRewrite;
    }

    /// <summary>只改段首画面的切片；段首不是 CRA，或读到下一个画面时结束。</summary>
    private void RewriteKeySlice(ReadOnlySpan<byte> head)
    {
        // 损坏的数据不能用来判断段首画面是否结束。
        if (reader.IsDamaged && VideoBitstream.NalType(head, true) != 21)
            return;
        var firstSlice = head.Length > 2 && (head[2] & 0x80) != 0;
        if (VideoBitstream.NalType(head, true) != 21 || firstSlice && keyStarted)
        {
            active = false;
            return;
        }
        keyStarted = true;
        RewrittenHeaders++;
        // 补上起始码和一个非零字节，使截取的开头按完整 NAL 处理。
        slice[0] = slice[1] = 0;
        slice[2] = 1;
        head.CopyTo(slice.AsSpan(3));
        slice[3 + head.Length] = 0xFF;
        VideoBitstream.ConvertCraToBla(slice.AsSpan(0, head.Length + 4), 0);
        var positions = reader.Positions[^head.Length..];
        for (var index = 0; index < head.Length; index++)
            held[positions[index]] = slice[3 + index];
    }

    private void InsertGrowth()
    {
        for (var item = 0; item < growth.Count; item++)
        {
            var insertedAt = InsertPacket(growth[item].Positions, growth[item].Head);
            for (var next = item + 1; next < growth.Count; next++)
                foreach (ref var position in growth[next].Positions.AsSpan())
                    if (position >= insertedAt)
                        position += seams.PacketSize;
        }
        growth.Clear();
    }

    /// <summary>
    /// 写入变长的开头：放不下的字节接到所在包余下的载荷之前，顶出的末尾字节放进紧随其后的新包。返回新包的位置。
    /// </summary>
    private int InsertPacket(int[] positions, byte[] head)
    {
        var last = positions[^1];
        // 开头所在的包与已处理的末尾之间都是完整的包。
        var packetEnd = parsed - (parsed - last - 1) / seams.PacketSize * seams.PacketSize;
        var content = new byte[3 + head.Length + packetEnd - last - 1];
        content[2] = 1;
        head.CopyTo(content, 3);
        held.AsSpan(last + 1, packetEnd - last - 1).CopyTo(content.AsSpan(3 + head.Length));
        var count = 0;
        foreach (var position in positions)
            held[position] = content[count++];
        for (var position = last + 1; position < packetEnd; position++)
            held[position] = content[count++];

        EnsureCapacity(heldLength + seams.PacketSize);
        held.AsSpan(packetEnd, heldLength - packetEnd).CopyTo(held.AsSpan(packetEnd + seams.PacketSize));
        heldLength += seams.PacketSize;
        parsed += seams.PacketSize;
        reader.Shift(-seams.PacketSize, packetEnd);
        var remainder = content.AsSpan(count);
        var extra = held.AsSpan(packetEnd, seams.PacketSize);
        held.AsSpan(packetEnd - seams.PacketSize, seams.PrefixSize + 4).CopyTo(extra);
        var body = extra[seams.PrefixSize..];
        body[1] &= 0x1F;
        body[3] = (byte)(0x30 | body[3] & 0x0F);
        body[4] = (byte)(TsPacket.Size - 5 - remainder.Length);
        body[5] = 0;
        body[6..^remainder.Length].Fill(0xFF);
        remainder.CopyTo(body[^remainder.Length..]);
        for (var position = packetEnd; position + seams.PacketSize <= parsed; position += seams.PacketSize)
        {
            var packet = held.AsSpan(position + seams.PrefixSize, TsPacket.Size);
            if (packet[0] == TsPacket.SyncByte && IsVideo(packet))
                ShiftCounter(packet, 1);
        }
        counterShift = counterShift + 1 & 15;
        InsertedBytes += seams.PacketSize;
        if (lastVideoPacket >= packetEnd)
            lastVideoPacket += seams.PacketSize;
        for (var index = 0; index < duplicates.Count; index++)
            duplicates[index] = (duplicates[index].Duplicate >= packetEnd ? duplicates[index].Duplicate + seams.PacketSize : duplicates[index].Duplicate,
                duplicates[index].Original >= packetEnd ? duplicates[index].Original + seams.PacketSize : duplicates[index].Original);
        return packetEnd;
    }

    private bool IsVideo(ReadOnlySpan<byte> packet) => ((packet[1] & 0x1F) << 8 | packet[2]) == seams.VideoPid;

    private static void ShiftCounter(Span<byte> packet, int count) =>
        packet[3] = (byte)(packet[3] & 0xF0 | packet[3] + count & 0x0F);

    private void EnsureCapacity(int size)
    {
        if (held.Length < size)
            Array.Resize(ref held, Math.Max(size, held.Length * 2));
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            seams.Dispose();
            if (!leaveOpen)
                inner.Dispose();
        }
        base.Dispose(disposing);
    }
}
