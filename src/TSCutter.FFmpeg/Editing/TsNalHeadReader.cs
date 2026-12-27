using System;
using TSCutter.Core.TransportStream.Packets;

namespace TSCutter.FFmpeg.Editing;

/// <summary>
/// 从一个视频 PID 的 TS 包中依次取出 NAL 的开头，并记下每个字节在调用方缓冲中的位置，供就地改写。
/// 只收集切片和参数集需要的长度，其余数据只查找起始码。起始码和 NAL 开头可以跨包。
/// 带 TEI 的包照常读取并标明；连续计数器跳号时放弃跨越缺口的 NAL，重复包不重复读取。
/// </summary>
internal sealed class TsNalHeadReader(int pid, bool hevc)
{
    // 参数集要读到完整内容；切片只需要切片头。
    private const int ParameterSetBytes = 1024;
    private const int HevcSliceBytes = 8;
    private const int PesHeaderBytes = 9;

    private readonly byte[] bytes = new byte[ParameterSetBytes];
    // 前四项是起始码（及其前一个字节）的位置，其后是 NAL 各字节的位置。
    private readonly int[] positions = new int[ParameterSetBytes + 4];
    private readonly int[] recent = new int[3];
    private int length;
    private int limit;
    private bool collecting;
    private int zeros;
    private int lastCounter = -1;
    private int headerRead;
    private int headerLength;
    private bool damagedPacket;

    /// <summary>读完一个 NAL 的开头：已达到需要的长度，或 NAL 结束。</summary>
    public event Action? HeadRead;

    /// <summary>当前 NAL 开头的数据有一部分来自带 TEI 的包，内容可能有误。</summary>
    public bool IsDamaged { get; private set; }

    public ReadOnlySpan<byte> Head => bytes.AsSpan(0, length);

    /// <summary>起始码 00 00 01 之前还有一个零字节，可以并入改写的范围。</summary>
    public bool HasLeadingZero { get; private set; }

    /// <summary>可改写的位置：起始码前的零字节（没有时跳过）、起始码、NAL 开头。</summary>
    public ReadOnlySpan<int> Positions => positions.AsSpan(HasLeadingZero ? 0 : 1, length + (HasLeadingZero ? 4 : 3));

    /// <summary>还不能写出的最早位置：正在收集的 NAL，或可能属于起始码的零字节。没有时为 null。</summary>
    public int? PendingPosition => collecting ? positions[HasLeadingZero ? 0 : 1] : zeros > 0 ? recent[3 - Math.Min(zeros, 3)] : null;

    /// <summary>缓冲前移 <paramref name="count"/> 字节（负数为在 <paramref name="from"/> 处插入数据）后更新位置。</summary>
    public void Shift(int count, int from = 0)
    {
        for (var index = 0; index < length + 4; index++)
            if (positions[index] >= from)
                positions[index] -= count;
        for (var index = 0; index < recent.Length; index++)
            if (recent[index] >= from)
                recent[index] -= count;
    }

    /// <summary>数据不连续：放弃未读完的 NAL。</summary>
    public void Abort()
    {
        collecting = false;
        zeros = 0;
        lastCounter = -1;
        headerRead = headerLength = 0;
    }

    /// <summary>数据结束：交出正在收集的 NAL。</summary>
    public void Complete()
    {
        Emit(trim: true);
        Abort();
    }

    /// <summary>读入一个包；<paramref name="position"/> 是包的同步字节在缓冲中的位置。重复包返回 false。</summary>
    public bool ReadPacket(ReadOnlySpan<byte> packet, int position)
    {
        if (((packet[1] & 0x1F) << 8 | packet[2]) != pid || !TsPacketParser.TryParse(packet, out var info) ||
            info.ScramblingControl != 0 || !info.HasPayload)
            return true;
        if (info.ContinuityCounter == lastCounter && !info.Discontinuity)
            return false;
        damagedPacket = info.TransportError;
        if (lastCounter >= 0 && info.ContinuityCounter != ((lastCounter + 1) & 15))
            Abort();
        lastCounter = info.ContinuityCounter;
        var offset = info.PayloadOffset;
        if (info.PayloadStart)
        {
            headerRead = 0;
            headerLength = PesHeaderBytes;
        }
        while (headerRead < headerLength && offset < packet.Length)
        {
            if (headerRead == PesHeaderBytes - 1)
                headerLength += packet[offset];
            headerRead++;
            offset++;
        }
        ReadPayload(packet[offset..], position + offset);
        return true;
    }

    private void ReadPayload(ReadOnlySpan<byte> data, int position)
    {
        var index = 0;
        while (index < data.Length)
        {
            if (!collecting && zeros == 0)
            {
                var found = data[index..].IndexOf((byte)0);
                if (found < 0)
                    return;
                index += found;
            }
            var value = data[index];
            if (zeros >= 2 && value == 1)
            {
                Emit(trim: true);
                HasLeadingZero = zeros > 2;
                recent.CopyTo(positions, 0);
                positions[3] = position + index;
                collecting = true;
                IsDamaged = damagedPacket;
                length = zeros = 0;
                limit = 1;
                index++;
                continue;
            }
            if (collecting)
            {
                if (length == 0)
                    limit = HeadLimit(value);
                IsDamaged |= damagedPacket;
                positions[length + 4] = position + index;
                bytes[length++] = value;
            }
            zeros = value == 0 ? zeros + 1 : 0;
            (recent[0], recent[1], recent[2]) = (recent[1], recent[2], position + index);
            if (collecting && length >= limit)
                Emit(trim: false);
            index++;
        }
    }

    private void Emit(bool trim)
    {
        if (!collecting)
            return;
        // 收集到下一个起始码时，末尾的零属于起始码或填充。
        while (trim && length > 0 && bytes[length - 1] == 0)
            length--;
        collecting = false;
        if (limit > 1 && length > 0)
            HeadRead?.Invoke();
    }

    /// <summary>不需要内容的 NAL 只读首字节。</summary>
    private int HeadLimit(byte header)
    {
        if (hevc)
            return (header >> 1 & 0x3F) < 32 ? HevcSliceBytes : 1;
        return (header & 0x1F) switch
        {
            1 or 5 => Media.H264SeamNumbering.HeadBytes,
            7 or 8 => ParameterSetBytes,
            _ => 1
        };
    }
}
