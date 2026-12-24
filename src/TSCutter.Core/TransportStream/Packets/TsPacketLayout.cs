using System;
using System.Buffers;
using System.IO;
using System.Threading;
using TSCutter.Core.TransportStream.Analysis;

namespace TSCutter.Core.TransportStream.Packets;

/// <summary>文件包步长与 188 字节传输包的位置分别记录，所有复制偏移均指向附加头起点。</summary>
public readonly record struct TsPacketLayout(int PacketSize, long SyncOffset)
{
    public const int M2tsHeaderSize = 4;
    public const int M2tsPacketSize = TsPacket.Size + M2tsHeaderSize;
    public const int FecPacketSize = 204;
    public const int SyncProbePacketCount = 4;
    public const int SyncProbeOverlapBytes = FecPacketSize * SyncProbePacketCount;
    /// <summary>探测时单次读取的字节数。</summary>
    public const int DetectBufferBytes = 64 * 1024;
    /// <summary>从起点向后最多扫描的字节数。</summary>
    public const int MaximumDetectBytes = 4 * 1024 * 1024;
    internal static ReadOnlySpan<int> DetectablePacketSizes => [TsPacket.Size, M2tsPacketSize, FecPacketSize];

    public bool IsM2ts => PacketSize == M2tsPacketSize;
    public int PrefixSize => GetPrefixSize(PacketSize);
    public long PacketOffset => SyncOffset - PrefixSize;
    public bool IsSupported => (PacketSize == TsPacket.Size || IsM2ts) && PacketOffset >= 0;
    public string Extension => IsM2ts ? "m2ts" : "ts";

    private static int GetPrefixSize(int packetSize) => packetSize == M2tsPacketSize ? M2tsHeaderSize : 0;

    public static TsPacketLayout FromPacketOffset(int packetSize, long packetOffset) =>
        new(packetSize, packetOffset + GetPrefixSize(packetSize));

    public bool IsAligned(long position) => PacketSize > 0 && position >= PacketOffset &&
        (position - PacketOffset) % PacketSize == 0;

    public long AlignPosition(long position) => PacketSize <= 0 || position < PacketOffset
        ? -1 : PacketOffset + (position - PacketOffset) / PacketSize * PacketSize;

    // 从整包或读缓冲中取出包体，不复制数据；附加头不会进入 TS/PES 解析器。
    public ReadOnlySpan<byte> GetPacketBody(ReadOnlySpan<byte> buffer, int packetOffset = 0) =>
        buffer.Slice(packetOffset + PrefixSize, TsPacket.Size);

    public Span<byte> GetPacketBody(Span<byte> buffer, int packetOffset = 0) =>
        buffer.Slice(packetOffset + PrefixSize, TsPacket.Size);

    public int FindPacketSync(ReadOnlySpan<byte> data, bool requireCompleteProbe = false) =>
        TsPacket.FindSync(data, PacketSize, PrefixSize, requireCompleteProbe);

    /// <summary>
    /// 判断当前布局能否用于剪辑和导出。204 字节包可以识别，但只能报告为不支持；
    /// <paramref name="standardOnly"/> 为真时只接受 188 字节 TS。
    /// </summary>
    public TsPacketLayoutSupport GetSupport(bool standardOnly = false)
    {
        if (PacketSize == 0 || PacketOffset < 0)
            return TsPacketLayoutSupport.NoSync;
        if (!IsSupported || (standardOnly && PacketSize != TsPacket.Size))
            return standardOnly ? TsPacketLayoutSupport.StandardOnly : TsPacketLayoutSupport.Unsupported;
        return TsPacketLayoutSupport.Supported;
    }

    /// <summary>
    /// 布局不可用时抛出 <see cref="TsPacketLayoutErrors.Create"/> 创建的异常，说明文字为英文；
    /// 需要本地化文案的宿主用 <see cref="TsPacketLayoutErrors.TryGet"/> 读取支持状态和包长自行呈现。
    /// </summary>
    public void EnsureSupported(bool standardOnly = false)
    {
        var support = GetSupport(standardOnly);
        if (support != TsPacketLayoutSupport.Supported)
            throw TsPacketLayoutErrors.Create(support, PacketSize);
    }

    /// <summary>
    /// 从 <paramref name="startPosition"/> 起在可定位流中探测包步长和同步点；未找到，或文件头表明是 MP4、MKV 等容器时返回 default。
    /// 返回或取消时都会恢复流原来的位置。
    /// </summary>
    public static TsPacketLayout Detect(Stream input, CancellationToken token = default, long startPosition = 0)
    {
        var savedPosition = input.Position;
        const int capacity = DetectBufferBytes;
        const int overlap = SyncProbeOverlapBytes;
        var buffer = ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            // 压缩数据中也可能碰巧出现间隔与 TS 包长相同的同步字节。
            if (TsScramblingDetector.HasContainerHeader(input))
                return default;
            input.Position = Math.Clamp(startPosition, 0, input.Length);
            var scanStart = input.Position;
            TsPacketLayout shortCandidate = default;
            long bytesRead = 0;
            var carry = 0;
            while (bytesRead < MaximumDetectBytes)
            {
                token.ThrowIfCancellationRequested();
                var requested = (int)Math.Min(capacity - carry, MaximumDetectBytes - bytesRead);
                var read = input.ReadAtLeast(buffer.AsSpan(carry, requested), requested, throwOnEndOfStream: false);
                bytesRead += read;
                var length = carry + read;
                var layout = FindLayout(buffer.AsSpan(0, length), validateHeaders: false);
                if (layout.PacketSize != 0)
                    return new(layout.PacketSize, scanStart + bytesRead - length + layout.SyncOffset);
                if (read < requested)
                {
                    // 小文件不足四包时仍按实际步长校验，不能将一个 204 字节包误认成 188 字节包。
                    var shortLayout = FindShortLayout(buffer.AsSpan(0, length));
                    if (shortLayout.PacketSize != 0)
                        shortCandidate = new(shortLayout.PacketSize, scanStart + bytesRead - length + shortLayout.SyncOffset);
                    break;
                }
                carry = Math.Min(length, overlap);
                buffer.AsSpan(length - carry, carry).CopyTo(buffer);
            }
            // 起点靠近 EOF 时可能不足四包；回看有界窗口确认步长，避免单包和尾部残留字节无法判定布局。
            if (scanStart > 0)
            {
                token.ThrowIfCancellationRequested();
                input.Position = Math.Max(0, scanStart - overlap);
                var lookBehindStart = input.Position;
                var requested = (int)Math.Min(overlap * 2, input.Length - lookBehindStart);
                var read = input.ReadAtLeast(buffer.AsSpan(0, requested), requested, throwOnEndOfStream: false);
                var preceding = buffer.AsSpan(0, read);
                var layout = FindLayout(preceding, validateHeaders: false);
                if (layout.PacketSize == 0 && lookBehindStart == 0 && read == input.Length)
                    layout = FindShortLayout(preceding);
                if (layout.PacketSize != 0)
                    return new(layout.PacketSize, lookBehindStart + layout.SyncOffset);
            }
            return shortCandidate;
        }
        finally
        {
            input.Position = savedPosition;
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static (int PacketSize, int SyncOffset) FindLayout(ReadOnlySpan<byte> data, bool validateHeaders = true,
        bool requireCompleteProbe = false)
    {
        var packetSizes = DetectablePacketSizes;
        // 分块输入等待同一候选位置的各个步长以及 M2TS 包头都可校验，再决定布局。
        var minimumProbeBytes = requireCompleteProbe
            ? (SyncProbePacketCount - 1) * FecPacketSize + TsPacket.Size + M2tsHeaderSize - 1
            : TsPacket.Size * (SyncProbePacketCount - 1) + 1;
        for (var offset = 0; offset <= data.Length - minimumProbeBytes; offset++)
        {
            if (data[offset] != TsPacket.SyncByte)
                continue;
            foreach (var size in packetSizes)
            {
                if (offset < GetPrefixSize(size) ||
                    data.Length - offset < size * (SyncProbePacketCount - 1) + (validateHeaders ? TsPacket.Size : 1))
                    continue;
                var valid = true;
                for (var index = 0; index < SyncProbePacketCount; index++)
                {
                    if (data[offset + size * index] != TsPacket.SyncByte ||
                        validateHeaders && !TsPacketParser.Parse(data.Slice(offset + size * index, TsPacket.Size)).IsValid)
                    {
                        valid = false;
                        break;
                    }
                }
                if (valid)
                    return (size, validateHeaders ? offset : PreferPacketSync(data, offset, size));
            }
        }
        return (0, -1);
    }

    // ATS 内的 0x47 也可能按 192 字节重复；优先选择同一附加头范围内有合法 TS 头的同步点。
    // 不跳到下一包，否则会漏报文件开头原有的损坏包。
    internal static int PreferPacketSync(ReadOnlySpan<byte> data, int syncOffset, int packetSize, int packetCount = SyncProbePacketCount)
    {
        if (packetSize != M2tsPacketSize || HasValidPacketHeaders(data, syncOffset, packetSize, packetCount))
            return syncOffset;
        for (var shift = 1; shift < M2tsHeaderSize; shift++)
            if (HasValidPacketHeaders(data, syncOffset + shift, packetSize, packetCount))
                return syncOffset + shift;
        return syncOffset;
    }

    private static bool HasValidPacketHeaders(ReadOnlySpan<byte> data, int syncOffset, int packetSize, int packetCount)
    {
        for (var index = 0; index < packetCount; index++)
        {
            var offset = syncOffset + index * packetSize;
            // 文件尾不足一包时，已验证的完整包仍可用于区分同步字节与到达头。
            if (data.Length - offset < TsPacket.Size)
                return index > 0 && offset < data.Length && data[offset] == TsPacket.SyncByte;
            if (!TsPacketParser.Parse(data.Slice(offset, TsPacket.Size)).IsValid)
                return false;
        }
        return true;
    }

    public static (int PacketSize, int SyncOffset) FindShortLayout(ReadOnlySpan<byte> data)
    {
        var sizes = DetectablePacketSizes;
        // 先根据重复同步点确定步长，包头损坏也不能让最后一包被当成另一种布局。
        for (var offset = Math.Max(0, data.Length - SyncProbeOverlapBytes); offset <= data.Length - TsPacket.Size; offset++)
        {
            if (data[offset] != TsPacket.SyncByte)
                continue;
            foreach (var size in sizes)
            {
                var count = Math.Min(SyncProbePacketCount, (data.Length - offset - TsPacket.Size) / size + 1);
                if (count < 2 || offset < GetPrefixSize(size))
                    continue;
                var valid = true;
                for (var index = 1; index < count; index++)
                    if (data[offset + index * size] != TsPacket.SyncByte)
                    {
                        valid = false;
                        break;
                    }
                if (valid)
                    return (size, PreferPacketSync(data, offset, size, count));
            }
        }
        // 仅一包时优先识别完整的 M2TS；否则其 188 字节包体会被误当作带前缀的 TS。
        if (data.Length == M2tsPacketSize && TsPacketParser.Parse(data[M2tsHeaderSize..]).IsValid)
            return (M2tsPacketSize, M2tsHeaderSize);
        for (var offset = Math.Max(0, data.Length - SyncProbeOverlapBytes); offset <= data.Length - TsPacket.Size; offset++)
        {
            if (data[offset] != TsPacket.SyncByte)
                continue;
            foreach (var size in sizes)
            {
                var start = offset - GetPrefixSize(size);
                if (start < 0)
                    continue;
                var count = Math.Min(SyncProbePacketCount, (data.Length - offset - TsPacket.Size) / size + 1);
                if (count == 1 && data.Length - start != size)
                    continue;
                var valid = true;
                for (var index = 0; index < count; index++)
                    if (!TsPacketParser.Parse(data.Slice(offset + index * size, TsPacket.Size)).IsValid)
                    {
                        valid = false;
                        break;
                    }
                if (valid)
                    return (size, offset);
            }
        }
        return default;
    }
}

public enum TsPacketLayoutSupport
{
    Supported,
    /// <summary>未找到有效同步点，或同步点前不足一个附加头。</summary>
    NoSync,
    /// <summary>可识别但不支持的包长，例如 204 字节。</summary>
    Unsupported,
    /// <summary>调用方只接受 188 字节 TS。</summary>
    StandardOnly
}
