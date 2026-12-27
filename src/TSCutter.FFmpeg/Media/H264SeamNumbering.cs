using System;
using System.Collections.Generic;
using System.IO;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// 多段合并时让后一段 H.264 的画面编号接着前一段继续。后一段从非 IDR 关键帧开始时，frame_num 与 pic_order_cnt_lsb
/// 仍是源文件中的值，解码器会按前一段推断显示顺序，把它们排到前面或丢弃。此处给后一段的两个编号各加一个固定差值，
/// 到下一个 IDR（或 MMCO5）为止；两者都是定长字段，画面数据不变，只有防竞争字节可能增减。
/// 依次读入各段写出的 NAL；IDR 开始的片段不改写。同一片段始终加同一个差值，源文件中原有的丢帧与断号保持不变；
/// 损坏的数据不会让改写提前结束。
/// </summary>
internal sealed class H264SeamNumbering
{
    /// <summary>改写一个切片需要的 NAL 开头字节数；更长的切片头只取前部字段，不检查其中的 MMCO5。</summary>
    public const int HeadBytes = 256;

    /// <summary>改写后开头的最大长度。</summary>
    public const int RewrittenHeadBytes = HeadBytes * 3 / 2 + 2;

    private readonly H264Splice.ParameterSets sets = new();
    private readonly List<H264Splice.Mmco> mmco = [];
    private H264Splice.Sps? sequence;
    private H264Splice.PictureInfo? firstField;
    // 解码器读完已写出画面后的状态：上一参考画面的 frame_num 与显示序号，以及最大的显示序号。
    private int previousFrameNum;
    private long previousOrder;
    private long highestOrder;
    private bool known;
    private bool starting;
    private bool resetAfterPicture;
    private int leadingDepth;
    private int frameShift;
    private int orderShift;

    /// <summary>当前片段的编号正在改写。</summary>
    public bool Shifting { get; private set; }

    /// <summary>下一个画面是新片段的开头，或当前片段正在改写：读入的 NAL 可能需要改写。</summary>
    public bool MayRewrite => starting || Shifting;

    /// <summary>已读入的画面数（两场分开编码时各算一个）。</summary>
    public int PictureCount { get; private set; }

    /// <summary>
    /// 开始一个片段。<paramref name="leading"/> 是片段中显示早于首个关键帧的画面比它早多少（显示序号），没有写出时为 0。
    /// </summary>
    public void BeginSegment(int leading = 0)
    {
        starting = known;
        leadingDepth = leading;
        Shifting = false;
        resetAfterPicture = false;
        firstField = null;
    }

    /// <summary>此前写出的画面未知（如由其他编码器写出）：下一片段不改写。</summary>
    public void Forget()
    {
        known = starting = Shifting = false;
        firstField = null;
    }

    public void AddParameterSets(IEnumerable<byte[]> nals) => sets.AddAll(nals);

    /// <summary>
    /// 读入一个 NAL（可以只有前 <see cref="HeadBytes"/> 字节，参数集须完整）。需要改写时返回 true：
    /// NAL 开头的 <paramref name="consumed"/> 字节换成 <paramref name="head"/> 的前 <paramref name="written"/> 字节。
    /// <paramref name="damaged"/> 表示数据可能有误：切片头能完整解析时照样改写，但不据此判断编号重新开始。
    /// </summary>
    public bool Read(ReadOnlySpan<byte> nal, Span<byte> head, out int consumed, out int written, bool damaged = false)
    {
        consumed = written = 0;
        if (nal.Length < 2)
            return false;
        var type = nal[0] & 0x1F;
        if (type is 7 or 8 && !damaged)
            sets.Add(nal);
        if (type is not (1 or 5))
            return false;

        Span<byte> rbsp = stackalloc byte[HeadBytes];
        var source = nal[..Math.Min(nal.Length, HeadBytes)];
        // 截断处恰好是防竞争字节时把它留给后面的数据。
        if (source.EndsWith<byte>([0, 0, 3]))
            source = source[..^1];
        var length = H264Splice.Unescape(source[1..], rbsp);
        rbsp = rbsp[..length];
        var complete = H264Splice.TryParseSlice(rbsp, nal[0], sets, mmco, out var header);
        var usesOrder = header.Sps?.PocType == 0;
        // 切片头没有读完时，两个编号仍可能已经取得。
        if (!complete && (header.Sps is null || header.AfterFieldBit == 0 || usesOrder && header.PocLsbBit == 0))
        {
            // 无法解析的 IDR 之后编号已重新开始，不能继续加差值。
            if (type == 5 && !damaged)
                Forget();
            return false;
        }
        // IDR 只含 I 切片，作参考，frame_num 为 0；不符合的是损坏的数据，不处理。
        if (type == 5 && (!header.Intra || header.NalRefIdc == 0 || header.FrameNum != 0) || damaged && !complete)
            return false;
        // IDR 的首个切片可能丢失，读到它的任何切片都结束改写。
        // 损坏的画面只在编号紧接上一画面时计入，片段的差值从第一个完好的画面推算。
        if (damaged ? !MayRewrite && header.FirstMb == 0 && Follows(header) : header.FirstMb == 0 || type == 5 && Shifting)
            StartPicture(header, complete && !damaged && mmco.Exists(op => op.Op == 5));
        if (!Shifting)
            return false;

        // 只重写到编号字段之后的首个非零字节：防竞争字节的位置只取决于它之前的数据，其后原样保留。
        var end = usesOrder ? header.PocLsbBit + header.Sps!.Log2MaxPocLsb : header.FrameNumBit + header.Sps!.Log2MaxFrameNum;
        if (!TryFindRewriteEnd(source, (end + 7) / 8, out consumed, out var rawLength))
            return false;
        rbsp = rbsp[..rawLength];
        // 重新写出后与原数据不同，说明原数据本身有误，不改写。
        if (H264Splice.Escape(rbsp, head[1..]) != consumed - 1 || !head[1..consumed].SequenceEqual(source[1..consumed]))
        {
            consumed = 0;
            return false;
        }
        var writer = new H264Splice.BitWriter(rbsp);
        writer.CopyBits(rbsp, 0, header.FrameNumBit);
        writer.WriteBits((uint)Wrap(header.FrameNum + frameShift, header.Sps.MaxFrameNum), header.Sps.Log2MaxFrameNum);
        if (usesOrder)
        {
            writer.CopyBits(rbsp, writer.Position, header.PocLsbBit - writer.Position);
            writer.WriteBits((uint)Wrap(header.PocLsb + orderShift, 1 << header.Sps.Log2MaxPocLsb), header.Sps.Log2MaxPocLsb);
        }
        head[0] = nal[0];
        written = 1 + H264Splice.Escape(rbsp, head[1..]);
        return true;
    }

    /// <summary>找出 RBSP 第 <paramref name="end"/> 字节起首个非零字节，返回到它为止的 NAL 长度与 RBSP 长度。</summary>
    private static bool TryFindRewriteEnd(ReadOnlySpan<byte> nal, int end, out int length, out int rawLength)
    {
        rawLength = 0;
        var zeros = 0;
        for (length = 1; length < nal.Length; length++)
        {
            var value = nal[length];
            if (zeros >= 2 && value == 3)
            {
                zeros = 0;
                continue;
            }
            zeros = value == 0 ? zeros + 1 : 0;
            if (++rawLength > end && value != 0)
            {
                length++;
                return true;
            }
        }
        length = 0;
        return false;
    }

    private bool Follows(in H264Splice.SliceHeader header) => known && header.NalType != 5 &&
        Wrap(header.FrameNum - previousFrameNum, header.Sps!.MaxFrameNum) <= 1;

    private void StartPicture(in H264Splice.SliceHeader header, bool resets)
    {
        PictureCount++;
        if (resetAfterPicture || header.NalType == 5)
            Shifting = resetAfterPicture = false;
        var sps = header.Sps;
        var range = sps.PocType == 0 ? 1 << sps.Log2MaxPocLsb : 0;
        var picture = new H264Splice.PictureInfo(header.Field, header.Bottom, header.FrameNum, header.NalRefIdc != 0);
        var secondField = H264Splice.IsSecondField(picture, ref firstField);
        if (starting && !secondField)
        {
            starting = false;
            // 参数集不同的片段无法接着编号。
            if (header.NalType != 5 && sps == sequence)
            {
                Shifting = true;
                frameShift = previousFrameNum + 1 - header.FrameNum;
                // 显示序号接在前一段最后显示的画面之后；一次最多前进取值范围的一半，否则解码器会当作后退。
                var order = Math.Min(highestOrder + 2 + leadingDepth, previousOrder + range / 2);
                orderShift = range == 0 ? 0 : (int)Wrap(order - header.PocLsb, range);
            }
        }
        sequence = sps;
        var frameNum = Shifting ? (int)Wrap(header.FrameNum + frameShift, sps.MaxFrameNum) : header.FrameNum;
        var lsb = Shifting && range > 0 ? Wrap(header.PocLsb + orderShift, range) : header.PocLsb;
        if (header.NalType == 5 || !known)
        {
            previousOrder = highestOrder = lsb;
            known = true;
        }
        else if (range > 0)
        {
            // 与解码器相同：取离上一参考画面最近的序号，恰好相距一半时视为前进。
            var forward = Wrap(lsb - previousOrder, range);
            var order = previousOrder + (forward > range / 2 ? forward - range : forward);
            if (!secondField)
                highestOrder = Math.Max(highestOrder, order);
            if (picture.Reference)
                previousOrder = order;
        }
        if (picture.Reference)
            previousFrameNum = frameNum;
        if (resets)
        {
            // MMCO5 之后解码器与源码流都从 0 重新编号，差值到本画面为止。
            previousFrameNum = 0;
            previousOrder = highestOrder = 0;
            resetAfterPicture = true;
        }
    }

    private static long Wrap(long value, int range)
    {
        var result = value % range;
        return result < 0 ? result + range : result;
    }
}
