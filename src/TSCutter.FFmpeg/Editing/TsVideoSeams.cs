using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Editing;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.FFmpeg.Media;

namespace TSCutter.FFmpeg.Editing;

/// <summary>
/// 合并同一 TS 的多个区间时检查各接缝，判断后一段的视频是否需要改写：H.264 从非 IDR 关键帧开始时接着前一段编号，
/// HEVC 从 CRA 开始时改为 BLA。只读取接缝附近；其他编码、只有一段和从 IDR 开始的片段不改写。
/// </summary>
internal sealed class TsVideoSeams : IDisposable
{
    private const int ReadPacketCount = 4096;
    private const int InitialTailBytes = 4 * 1024 * 1024;
    // 显示顺序最多落后解码顺序 16 帧，两场分开编码时各算一个画面。
    private const int TailPictures = 40;

    private readonly Stream source;
    private readonly TsPacketLayout layout;
    private readonly IReadOnlyList<TsClipMergeSegment> segments;

    private TsVideoSeams(Stream source, TsPacketLayout layout, IReadOnlyList<TsClipMergeSegment> segments, int pid, bool hevc)
    {
        this.source = source;
        this.layout = layout;
        this.segments = segments;
        VideoPid = pid;
        Hevc = hevc;
    }

    public int VideoPid { get; }
    public bool Hevc { get; }
    public int PacketSize => layout.PacketSize;
    public int PrefixSize => layout.PrefixSize;

    /// <summary>没有接缝或不是 H.264、HEVC 时返回 null。<paramref name="videoPid"/> 为负时取第一个视频流。</summary>
    public static async Task<TsVideoSeams?> CreateAsync(string sourcePath, TsPacketLayout layout,
        IReadOnlyList<TsClipMergeSegment> segments, int videoPid, int? programId, CancellationToken token)
    {
        if (segments.Count < 2)
            return null;
        var source = MediaFileUtil.OpenRead(sourcePath, layout.PacketSize * ReadPacketCount, FileOptions.SequentialScan);
        try
        {
            var start = segments[0].StartPosition;
            if (videoPid < 0)
                videoPid = await TsClipMerger.FindVideoPidAsync(source, start, programId, token).ConfigureAwait(false);
            if (videoPid >= 0)
            {
                var type = await TsClipMerger.FindStreamTypeAsync(source, start, videoPid, token).ConfigureAwait(false) ??
                           await TsClipMerger.FindStreamTypeAsync(source, 0, videoPid, token).ConfigureAwait(false);
                if (type is 0x1B or 0x24)
                    return new TsVideoSeams(source, layout, segments, videoPid, hevc: type == 0x24);
            }
        }
        catch
        {
            await source.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        await source.DisposeAsync().ConfigureAwait(false);
        return null;
    }

    /// <summary>
    /// 准备第 <paramref name="index"/> 段的编号接续。<paramref name="previous"/> 是读过前一段全部切片的编号状态，
    /// 没有时从前一段末尾读取。这一段从 IDR 开始，或缺少参数集时返回 null。
    /// </summary>
    public H264SeamNumbering? BeginH264(int index, H264SeamNumbering? previous)
    {
        if (ReadLeadingDepth(segments[index]) is not { } leading)
            return null;
        var numbering = previous ?? ReadTail(segments[index - 1]);
        numbering.BeginSegment(leading);
        return numbering;
    }

    private H264SeamNumbering ReadTail(TsClipMergeSegment segment)
    {
        var length = segment.EndPosition - segment.StartPosition;
        for (long window = InitialTailBytes; ; window *= 2)
        {
            var numbering = new H264SeamNumbering();
            var start = window >= length ? segment.StartPosition
                : segment.EndPosition - window / PacketSize * PacketSize;
            var output = new byte[H264SeamNumbering.RewrittenHeadBytes];
            ReadHeads(start, segment.EndPosition, (head, damaged) =>
            {
                numbering.Read(head, output, out _, out _, damaged);
                return true;
            });
            if (window >= length || window >= TsClipMerger.MaximumScanBytes || numbering.PictureCount >= TailPictures)
                return numbering;
        }
    }

    /// <summary>首个画面之后、显示更早的画面比它早多少（显示序号）；首个画面是 IDR 或无法解析时返回 null。</summary>
    private int? ReadLeadingDepth(TsClipMergeSegment segment)
    {
        var sets = new H264Splice.ParameterSets();
        List<H264Splice.Mmco> scratch = [];
        H264Splice.PictureInfo? firstField = null;
        H264Splice.PictureInfo? key = null;
        int? depth = null;
        ReadHeads(segment.StartPosition,
            Math.Min(segment.EndPosition, segment.StartPosition + TsClipMerger.MaximumScanBytes), (head, damaged) =>
            {
                if (damaged)
                    return true;
                if ((head[0] & 0x1F) is 7 or 8)
                    sets.Add(head);
                if ((head[0] & 0x1F) == 5)
                    return key is not null || depth is not null;
                // 每个画面只看首个切片：first_mb_in_slice 为 0 时编码为一个 1。
                if ((head[0] & 0x1F) != 1 || head.Length < 2 || (head[1] & 0x80) == 0)
                    return true;
                if (H264Splice.ReadSlicePicture(head, sets, scratch) is not { } picture)
                    return key is not null;
                var secondField = H264Splice.IsSecondField(picture, ref firstField);
                if (key is not { } start)
                {
                    key = picture;
                    depth = 0;
                    return picture.PocRange > 0;
                }
                if (secondField)
                    return true;
                var earlier = (start.PocLsb - picture.PocLsb + start.PocRange) % start.PocRange;
                if (earlier == 0 || earlier >= start.PocRange / 2)
                    return false;
                depth = Math.Max(depth!.Value, earlier);
                return true;
            });
        return depth;
    }

    private delegate bool HeadHandler(ReadOnlySpan<byte> head, bool damaged);

    /// <summary>依次读出区间内视频 NAL 的开头，直到 <paramref name="handle"/> 返回 false。</summary>
    private void ReadHeads(long start, long end, HeadHandler handle)
    {
        var proceed = true;
        var reader = new TsNalHeadReader(VideoPid, Hevc);
        reader.HeadRead += () => proceed = proceed && handle(reader.Head, reader.IsDamaged);
        var buffer = new byte[PacketSize * ReadPacketCount];
        source.Position = start;
        var synchronized = true;
        var count = 0;
        while (proceed && source.Position < end)
        {
            var requested = (int)Math.Min(buffer.Length - count, end - source.Position);
            var read = source.Read(buffer, count, requested);
            if (read == 0)
                break;
            count += read;
            var offset = 0;
            while (proceed && offset + PacketSize <= count)
            {
                if (!FindPacket(buffer.AsSpan(0, count), ref offset, ref synchronized, complete: source.Position >= end))
                {
                    reader.Abort();
                    if (!synchronized)
                        break;
                    continue;
                }
                reader.ReadPacket(buffer.AsSpan(offset + PrefixSize, TsPacket.Size), offset + PrefixSize);
                offset += PacketSize;
            }
            buffer.AsSpan(offset, count - offset).CopyTo(buffer);
            count -= offset;
        }
        if (proceed)
            reader.Complete();
    }

    /// <summary>
    /// 检查 <paramref name="offset"/> 处是否为包头。失步时返回 false 并向后查找，两个相邻包的同步字节都对得上才恢复；
    /// 数据不够判断时停在候选位置，<paramref name="synchronized"/> 保持为 false，等读入更多数据再继续。
    /// </summary>
    public bool FindPacket(ReadOnlySpan<byte> data, ref int offset, ref bool synchronized, bool complete)
    {
        if (synchronized && data[offset + PrefixSize] == TsPacket.SyncByte)
            return true;
        synchronized = false;
        for (; offset + PacketSize <= data.Length; offset++)
        {
            if (data[offset + PrefixSize] != TsPacket.SyncByte)
                continue;
            var next = offset + PacketSize + PrefixSize;
            if (next >= data.Length ? !complete : data[next] != TsPacket.SyncByte)
            {
                if (next >= data.Length)
                    break;
                continue;
            }
            synchronized = true;
            break;
        }
        return false;
    }

    public void Dispose() => source.Dispose();
}
