using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FFmpeg.AutoGen.Abstractions;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// 帧精确剪辑使用的 H.264、HEVC 和 MPEG-2 码流工具：识别随机访问点、读取参数集和序列头，
/// 按需改写接缝处的头部，并在 Annex B 和长度前缀格式之间转换。不解码画面。
/// </summary>
internal static class VideoBitstream
{
    public static int NalType(ReadOnlySpan<byte> nal, bool hevc) =>
        nal.IsEmpty ? -1 : hevc ? (nal[0] >> 1) & 0x3F : nal[0] & 0x1F;

    // HEVC 的两种 IDR 都不依赖前一 GOP。CRA 和 BLA 不按 IDR 处理，需另行检查前导画面。
    public static bool IsIdr(int type, bool hevc) => hevc ? type is 19 or 20 : type == 5;
    public static bool IsAud(int type, bool hevc) => hevc ? type == 35 : type == 9;

    /// <summary>参数集在附加数据中的顺序；非参数集返回 -1。</summary>
    public static int ParameterSetOrder(int type, bool hevc) => hevc
        ? type switch { 32 => 0, 33 => 1, 34 => 2, _ => -1 }
        : type switch { 7 => 1, 8 => 2, _ => -1 };

    public static bool IsSps(int type, bool hevc) => type == (hevc ? 33 : 7);

    /// <summary>
    /// 逐个取出 NAL 的位置，不分配集合；复制区每个包都要遍历，避免产生托管垃圾。
    /// lengthSize 为 0 表示 Annex B；否则为 avcC/hvcC 声明的长度字段字节数，长度不合法时抛出。
    /// </summary>
    public ref struct NalEnumerator
    {
        private readonly ReadOnlySpan<byte> data;
        private readonly int lengthSize;
        private int position;

        public NalEnumerator(ReadOnlySpan<byte> data, int lengthSize)
        {
            this.data = data;
            this.lengthSize = lengthSize;
            position = lengthSize == 0 ? FindStartCode(data, 0) : 0;
        }

        public Range Current { get; private set; }

        public readonly NalEnumerator GetEnumerator() => this;

        public bool MoveNext()
        {
            if (lengthSize == 0)
            {
                while (position >= 0)
                {
                    var payload = position + 3;
                    var next = FindStartCode(data, payload);
                    var end = next < 0 ? data.Length : next;
                    // 去掉 NAL 末尾的 trailing_zero_8bits，避免四字节起始码的首个零被算入前一 NAL。
                    while (end > payload && data[end - 1] == 0)
                        end--;
                    position = next;
                    if (end > payload)
                    {
                        Current = new Range(payload, end);
                        return true;
                    }
                }
                return false;
            }
            if (position == data.Length)
                return false;
            if (position + lengthSize > data.Length)
                throw new InvalidDataException("Trailing bytes after NAL units.");
            var size = 0;
            for (var i = 0; i < lengthSize; i++)
                size = (size << 8) | data[position + i];
            position += lengthSize;
            if (size <= 0 || size > data.Length - position)
                throw new InvalidDataException("Invalid NAL length.");
            Current = new Range(position, position + size);
            position += size;
            return true;
        }
    }

    public static NalEnumerator EnumerateNals(ReadOnlySpan<byte> data, int lengthSize) => new(data, lengthSize);

    /// <summary>把带起始码的 NAL 单元插到包中画面数据之前；包使用起始码格式，其中没有画面时返回 false。</summary>
    public static unsafe bool InsertBeforePicture(AVPacket* packet, ReadOnlySpan<byte> nal, bool hevc)
    {
        var insertion = -1;
        var data = new ReadOnlySpan<byte>(packet->data, packet->size);
        foreach (var range in EnumerateNals(data, 0))
        {
            if (hevc ? NalType(data[range], true) > 31 : NalType(data[range], false) is < 1 or > 5)
                continue;
            insertion = range.Start.Value - 3;
            break;
        }
        if (insertion < 0)
            return false;
        Insert(packet, insertion, nal);
        return true;
    }

    /// <summary>在包中的 <paramref name="offset"/> 处插入数据。</summary>
    public static unsafe void Insert(AVPacket* packet, int offset, ReadOnlySpan<byte> bytes)
    {
        var oldSize = packet->size;
        FFmpegException.Check(NativeMethods.av_grow_packet(packet, bytes.Length));
        var target = new Span<byte>(packet->data, packet->size);
        target[offset..oldSize].CopyTo(target[(offset + bytes.Length)..]);
        bytes.CopyTo(target[offset..]);
    }

    public static List<Range> SplitNals(ReadOnlySpan<byte> data, int lengthSize)
    {
        var result = new List<Range>();
        foreach (var range in EnumerateNals(data, lengthSize))
            result.Add(range);
        return result;
    }

    public static bool Contains(ReadOnlySpan<byte> data, int lengthSize, bool hevc, Func<int, bool> predicate)
    {
        foreach (var range in EnumerateNals(data, lengthSize))
            if (predicate(NalType(data[range], hevc)))
                return true;
        return false;
    }

    public static bool ContainsIdr(ReadOnlySpan<byte> data, int lengthSize, bool hevc)
    {
        foreach (var range in EnumerateNals(data, lengthSize))
            if (IsIdr(NalType(data[range], hevc), hevc))
                return true;
        return false;
    }

    /// <summary>HEVC 非 IDR 的随机访问点：BLA_W_LP/BLA_W_RADL/BLA_N_LP（16–18）或 CRA（21）。</summary>
    public static bool ContainsOpenIrap(ReadOnlySpan<byte> data, int lengthSize)
    {
        foreach (var range in EnumerateNals(data, lengthSize))
            if (NalType(data[range], true) is >= 16 and <= 18 or 21)
                return true;
        return false;
    }

    /// <summary>
    /// 把 HEVC 的 CRA 切片原地改为 BLA_W_LP（只改 NAL 头中的类型，切片头语法两者相同）。
    /// 解码器在 BLA 处像 IDR 一样开始新的编码视频序列：重新计算 POC，丢弃（此处已不存在的）RASL 画面。
    /// 同时把切片头的 no_output_of_prior_pics_flag 清零：CRA 在码流中间时该标志不起作用，改为 BLA 后若为 1，
    /// 解码器会丢弃衔接点之前尚未输出的画面（重编码头段的最后几帧）。
    /// </summary>
    public static void ConvertCraToBla(Span<byte> data, int lengthSize)
    {
        foreach (var range in EnumerateNals(data, lengthSize))
        {
            var nal = data[range];
            if (NalType(nal, true) != 21)
                continue;
            nal[0] = (byte)((nal[0] & 0x81) | (16 << 1));
            // 切片头首字节：first_slice_segment_in_pic_flag 之后即为该标志。NAL 头第二字节的 temporal_id_plus1 不为 0，
            // 清零后的首字节变为 0 时，只有位于 NAL 末尾或与其后两字节组成 00 00 0x（x ≤ 3）才不合法，
            // 此时（仅非首个切片段可能出现）保留原值。
            if (nal.Length < 3 || (nal[2] & 0x40) == 0)
                continue;
            var cleared = (byte)(nal[2] & ~0x40);
            if (cleared != 0 || nal.Length > 3 && (nal[3] != 0 || nal.Length > 4 && nal[4] > 3))
                nal[2] = cleared;
        }
    }

    /// <summary>
    /// 清除各 HEVC 随机访问切片的 no_output_of_prior_pics_flag，以保留前一段尚未显示的画面。
    /// 仅在要求闭合 GOP 时将 CRA 转为 BLA。返回改写后的 Annex B 数据；无需改写时返回 null。
    /// </summary>
    public static byte[]? RewriteHevcSplice(ReadOnlySpan<byte> data, int lengthSize, bool closeGop,
        IReadOnlyList<byte[]>? prefix = null)
    {
        foreach (var range in EnumerateNals(data, lengthSize))
        {
            var nal = data[range];
            var type = NalType(nal, true);
            if (type is not (>= 16 and <= 21))
                continue;
            if (nal.Length < 3)
                throw new InvalidDataException("Truncated HEVC IRAP slice.");
            if ((nal[2] & 0x40) != 0 || closeGop && type == 21)
                return Rewrite(data, lengthSize, closeGop, prefix);
        }
        return null;

        static byte[] Rewrite(ReadOnlySpan<byte> data, int lengthSize, bool closeGop, IReadOnlyList<byte[]>? prefix)
        {
            using var output = new MemoryStream(data.Length);
            var nals = EnumerateNals(data, lengthSize);
            var pending = nals.MoveNext();
            if (pending && IsAud(NalType(data[nals.Current], true), true))
            {
                WriteNal(output, data[nals.Current]);
                pending = nals.MoveNext();
            }
            if (prefix is not null)
                foreach (var nal in prefix)
                    WriteNal(output, nal);
            for (; pending; pending = nals.MoveNext())
            {
                var nal = data[nals.Current];
                var type = NalType(nal, true);
                if (type is >= 16 and <= 21)
                    WriteHevcSpliceSlice(output, nal, closeGop && type == 21);
                else
                    WriteNal(output, nal);
            }
            return output.ToArray();
        }

        static void WriteNal(Stream output, ReadOnlySpan<byte> nal)
        {
            output.Write([0, 0, 0, 1]);
            output.Write(nal);
        }
    }

    private static void WriteHevcSpliceSlice(Stream output, ReadOnlySpan<byte> nal, bool convertCra)
    {
        if (nal.Length < 3)
            throw new InvalidDataException("Truncated HEVC IRAP slice.");
        output.Write([0, 0, 0, 1]);
        output.WriteByte(convertCra ? (byte)((nal[0] & 0x81) | (16 << 1)) : nal[0]);
        output.WriteByte(nal[1]);
        var first = (byte)(nal[2] & ~0x40);
        if (first != 0 || first == nal[2])
        {
            output.WriteByte(first);
            output.Write(nal[3..]);
            return;
        }

        // 非首个切片的首字节清零后，可能形成类似起始码的字节序列，或改变防竞争字节的位置。
        // 因此按完整的 RBSP 重新插入防竞争字节，保持切片数据及其在 RBSP 中的偏移不变。
        var rbsp = ArrayPool<byte>.Shared.Rent(nal.Length - 2);
        try
        {
            var length = H264Splice.Unescape(nal[2..], rbsp);
            rbsp[0] = first;
            var escaped = ArrayPool<byte>.Shared.Rent(H264Splice.MaxEscapedLength(length));
            try
            {
                var count = H264Splice.Escape(rbsp.AsSpan(0, length), escaped);
                output.Write(escaped.AsSpan(0, count));
            }
            finally { ArrayPool<byte>.Shared.Return(escaped); }
        }
        finally { ArrayPool<byte>.Shared.Return(rbsp); }
    }

    public static bool ContainsSps(ReadOnlySpan<byte> data, int lengthSize, bool hevc)
    {
        foreach (var range in EnumerateNals(data, lengthSize))
            if (IsSps(NalType(data[range], hevc), hevc))
                return true;
        return false;
    }

    /// <summary>转为 Annex B（每个 NAL 前加四字节起始码，可插入额外 NAL）后的字节数。</summary>
    public static int AnnexBSize(ReadOnlySpan<byte> data, int lengthSize, IReadOnlyList<byte[]>? prefix = null)
    {
        var size = 0;
        if (prefix is not null)
            foreach (var nal in prefix)
                size = checked(size + 4 + nal.Length);
        foreach (var range in EnumerateNals(data, lengthSize))
            size = checked(size + 4 + (range.End.Value - range.Start.Value));
        return size;
    }

    /// <summary>按出现顺序拼接为 Annex B，可在访问单元分隔符之后插入参数集等额外 NAL。</summary>
    public static byte[] ToAnnexB(ReadOnlySpan<byte> data, int lengthSize, bool hevc, IReadOnlyList<byte[]>? prefix = null)
    {
        var output = new byte[AnnexBSize(data, lengthSize, prefix)];
        WriteAnnexB(data, lengthSize, hevc, prefix, output);
        return output;
    }

    /// <summary>写入 Annex B 到目标缓冲区（长度须为 <see cref="AnnexBSize"/>），供直接写入原生包，不经过托管数组。</summary>
    public static void WriteAnnexB(ReadOnlySpan<byte> data, int lengthSize, bool hevc, IReadOnlyList<byte[]>? prefix,
        Span<byte> destination)
    {
        var target = destination;
        var nals = EnumerateNals(data, lengthSize);
        var pending = nals.MoveNext();
        // 访问单元分隔符必须位于访问单元开头，插入的参数集放在其后。
        if (pending && IsAud(NalType(data[nals.Current], hevc), hevc))
        {
            Write(ref target, data[nals.Current]);
            pending = nals.MoveNext();
        }
        if (prefix is not null)
            foreach (var nal in prefix)
                Write(ref target, nal);
        for (; pending; pending = nals.MoveNext())
            Write(ref target, data[nals.Current]);
        if (!target.IsEmpty)
            throw new ArgumentException("Destination size does not match the Annex B size.", nameof(destination));

        static void Write(ref Span<byte> destination, ReadOnlySpan<byte> nal)
        {
            BinaryPrimitives.WriteInt32BigEndian(destination, 1);
            nal.CopyTo(destination[4..]);
            destination = destination[(4 + nal.Length)..];
        }
    }

    /// <summary>
    /// 四字节长度前缀原地改为四字节起始码，NAL 顺序与内容不变，结果与不插入参数集的 <see cref="ToAnnexB"/> 相同。
    /// 先校验全部长度再改写，长度不合法时抛出且不修改数据。
    /// </summary>
    public static void ConvertToAnnexBInPlace(Span<byte> data)
    {
        foreach (var _ in EnumerateNals(data, 4)) { }
        for (var position = 0; position < data.Length;)
        {
            var size = BinaryPrimitives.ReadInt32BigEndian(data[position..]);
            BinaryPrimitives.WriteInt32BigEndian(data[position..], 1);
            position += 4 + size;
        }
    }

    // x264 写入编码参数说明时使用的 user_data_unregistered 标识。
    private static ReadOnlySpan<byte> X264InfoId =>
        [0xDC, 0x45, 0xE9, 0xBD, 0xE6, 0xD9, 0x48, 0xB7, 0x96, 0x2C, 0xD8, 0x20, 0xD9, 0x23, 0xEE, 0xEF];

    /// <summary>
    /// 从 Annex B 访问单元中原地去掉 x264 的编码参数说明（版本与全部参数文字），返回剩余长度；没有时数据不变。
    /// 只检查首个切片之前的 SEI，其他 SEI 保留。说明不参与解码。
    /// </summary>
    public static int RemoveX264Info(Span<byte> data)
    {
        foreach (var range in EnumerateNals(data, 0))
        {
            var nal = data[range];
            var type = NalType(nal, false);
            if (type is >= 1 and <= 5)
                break;
            if (type != 6 || !IsX264Info(nal))
                continue;
            var start = range.Start.Value - 3;
            if (start > 0 && data[start - 1] == 0)
                start--;
            data[range.End.Value..].CopyTo(data[start..]);
            return data.Length - (range.End.Value - start);
        }
        return data.Length;
    }

    private static bool IsX264Info(ReadOnlySpan<byte> sei)
    {
        // SEI 头之后依次为消息类型 5、按 255 累加的长度和 16 字节标识。
        if (sei.Length < 2 || sei[1] != 5)
            return false;
        var position = 2;
        while (position < sei.Length && sei[position] == 0xFF)
            position++;
        position++;
        return position < sei.Length && sei[position..].StartsWith(X264InfoId);
    }

    /// <summary>从 avcC/hvcC 或 Annex B 附加数据中按原顺序取出参数集；返回长度字段字节数（Annex B 为 0）。</summary>
    /// <param name="keepLatestById">源参数集遇到同类型、同编号时采用最后读取的一份。</param>
    public static int ReadParameterSets(ReadOnlySpan<byte> extradata, bool hevc, List<byte[]> sets, bool keepLatestById = false,
        List<byte[]>? configurationSei = null)
    {
        if (extradata.IsEmpty)
            return 0;
        if (extradata[0] != 1)
        {
            foreach (var range in SplitNals(extradata, 0))
                ReadSet(extradata[range]);
            return 0;
        }
        try
        {
            if (hevc)
            {
                var lengthSize = (extradata[21] & 3) + 1;
                var position = 23;
                for (var array = 0; array < extradata[22]; array++)
                {
                    var count = BinaryPrimitives.ReadUInt16BigEndian(extradata[(position + 1)..]);
                    position += 3;
                    for (var i = 0; i < count; i++)
                    {
                        var size = BinaryPrimitives.ReadUInt16BigEndian(extradata[position..]);
                        var nal = extradata.Slice(position + 2, size);
                        if (configurationSei is not null && nal.Length >= 2 && NalType(nal, true) is 39 or 40)
                            configurationSei.Add(nal.ToArray());
                        else
                            ReadSet(nal);
                        position += 2 + size;
                    }
                }
                return lengthSize;
            }
            var avcLength = (extradata[4] & 3) + 1;
            var offset = 5;
            for (var kind = 0; kind < 2; kind++)
            {
                var count = kind == 0 ? extradata[offset++] & 0x1F : extradata[offset++];
                for (var i = 0; i < count; i++)
                {
                    var size = BinaryPrimitives.ReadUInt16BigEndian(extradata[offset..]);
                    ReadSet(extradata.Slice(offset + 2, size));
                    offset += 2 + size;
                }
            }
            return avcLength;
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new InvalidDataException("Invalid decoder configuration record.", exception);
        }

        void ReadSet(ReadOnlySpan<byte> nal)
        {
            if (keepLatestById)
                RecordParameterSet(nal, hevc, sets);
            else
                AddParameterSet(nal, hevc, sets);
        }
    }

    /// <summary>加入不重复的参数集，保持 VPS、SPS、PPS 的顺序。</summary>
    public static void AddParameterSet(ReadOnlySpan<byte> nal, bool hevc, List<byte[]> sets)
    {
        var order = ParameterSetOrder(NalType(nal, hevc), hevc);
        if (order < 0)
            return;
        foreach (var existing in sets)
            if (nal.SequenceEqual(existing))
                return;
        var index = sets.FindIndex(set => ParameterSetOrder(NalType(set, hevc), hevc) > order);
        sets.Insert(index < 0 ? sets.Count : index, nal.ToArray());
    }

    /// <summary>
    /// 记录源码流带内的参数集：已有同类型、同编号的参数集时以新的一份替换，每个编号只保留一份。
    /// 解码器遇到同编号的参数集时也以后到的为准；有的源每个 IDR 前的参数集末尾字节都不同，逐份累积会让
    /// 样本描述和衔接处补发的参数集重复多份。读不出编号时按 <see cref="AddParameterSet"/> 加入。
    /// </summary>
    public static void RecordParameterSet(ReadOnlySpan<byte> nal, bool hevc, List<byte[]> sets)
    {
        var type = NalType(nal, hevc);
        if (ParameterSetOrder(type, hevc) >= 0 && ParameterSetId(nal, hevc) is { } id)
        {
            var index = sets.FindIndex(set => NalType(set, hevc) == type && ParameterSetId(set, hevc) == id);
            if (index >= 0)
            {
                if (!nal.SequenceEqual(sets[index]))
                    sets[index] = nal.ToArray();
                return;
            }
        }
        AddParameterSet(nal, hevc, sets);
    }

    /// <summary>VPS、SPS、PPS 自身的编号；不是参数集或数据不完整时返回 null。</summary>
    public static int? ParameterSetId(ReadOnlySpan<byte> nal, bool hevc)
    {
        try
        {
            return hevc
                ? HevcParameterSetRenumbering.ReadId(nal)
                : NalType(nal, false) switch { 7 => ReadSpsId(nal), 8 => ReadPpsIds(nal).PpsId, _ => null };
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    public static IEnumerable<byte[]> OfType(IEnumerable<byte[]> sets, bool hevc, int type) =>
        sets.Where(set => NalType(set, hevc) == type);

    /// <summary>H.264 seq_parameter_set_id 位于 profile/constraint/level 三个字节之后。</summary>
    public static int ReadSpsId(ReadOnlySpan<byte> sps) => (int)new BitReader(Unescape(sps[1..]), 24).ReadUe();

    // 大型 HEVC 关键帧可能占满整个窗口，裸流探测器此时看不到下一张图像。
    internal static bool HasHevcRandomAccessPoint(ReadOnlySpan<byte> data)
    {
        int? vps = null;
        int? sps = null;
        int? pps = null;
        try
        {
            foreach (var range in EnumerateNals(data, 0))
            {
                var nal = data[range];
                if (nal.Length < 3 || (nal[0] & 0x81) != 0 || nal[1] != 1)
                    continue;
                switch (NalType(nal, true))
                {
                    case 32 when nal.Length >= 6 && nal[4] == 0xFF && nal[5] == 0xFF:
                        vps = HevcParameterSetRenumbering.ReadId(nal);
                        sps = pps = null;
                        break;
                    case 33 when nal.Length <= 4096 && nal[2] >> 4 == vps:
                        sps = HevcParameterSetRenumbering.ReadId(nal);
                        pps = null;
                        break;
                    case 34 when nal.Length <= 4096 && sps is >= 0 and < 16:
                        var ids = ReadPpsIds(nal, hevc: true);
                        if (ids.SpsId == sps && ids.PpsId is >= 0 and < 64)
                            pps = ids.PpsId;
                        break;
                    case >= 16 and <= 21 when pps.HasValue && (nal[2] & 0x80) != 0:
                        // 首个 IRAP 切片的两个标志位之后是 slice_pic_parameter_set_id。
                        var prefix = nal[2..Math.Min(nal.Length, 8)];
                        return new BitReader(Unescape(prefix), 2).ReadUe() == pps;
                }
            }
        }
        catch (Exception error) when (error is InvalidDataException or EndOfStreamException)
        {
            return false;
        }
        return false;
    }

    public static (int PpsId, int SpsId) ReadPpsIds(ReadOnlySpan<byte> pps, bool hevc = false)
    {
        var reader = new BitReader(Unescape(pps[(hevc ? 2 : 1)..]), 0);
        var ppsId = (int)reader.ReadUe();
        return (ppsId, (int)reader.ReadUe());
    }

    /// <summary>HEVC SPS 的 general_tier_flag：两字节 NAL 头与 VPS 编号字节之后的第一个 profile 字节。</summary>
    public static bool IsHevcHighTier(ReadOnlySpan<byte> sps) => sps.Length > 3 && (sps[3] & 0x20) != 0;

    /// <summary>MPEG-2 包内首个图像之前的头信息：是否带序列头、图像类型（1=I、2=P、3=B）、GOP 头的 closed_gop。</summary>
    public readonly record struct Mpeg2Picture(bool SequenceHeader, int PictureType, bool? ClosedGop);

    public static Mpeg2Picture ReadMpeg2(ReadOnlySpan<byte> data)
    {
        var sequence = false;
        bool? closed = null;
        for (var start = FindStartCode(data, 0); start >= 0 && start + 5 < data.Length; start = FindStartCode(data, start + 3))
        {
            switch (data[start + 3])
            {
                case 0xB3:
                    sequence = true;
                    break;
                case 0xB8 when start + 7 < data.Length:
                    // time_code 25 位之后依次为 closed_gop、broken_link。
                    closed = (data[start + 7] & 0x40) != 0;
                    break;
                case 0x00:
                    return new Mpeg2Picture(sequence, (data[start + 5] >> 3) & 7, closed);
            }
        }
        return new Mpeg2Picture(sequence, 0, closed);
    }

    /// <summary>
    /// 把首个 GOP 头标为 closed_gop=1、broken_link=0。只在已移除该 I 帧之后的前导 B 帧时使用，此时该标志成立。
    /// </summary>
    public static bool CloseMpeg2Gop(Span<byte> data)
    {
        for (var start = FindStartCode(data, 0); start >= 0 && start + 7 < data.Length; start = FindStartCode(data, start + 3))
        {
            if (data[start + 3] == 0x00)
                return false;
            if (data[start + 3] != 0xB8)
                continue;
            data[start + 7] = (byte)((data[start + 7] | 0x40) & ~0x20);
            return true;
        }
        return false;
    }

    /// <summary>MPEG-2 序列头及其后的序列扩展、序列显示扩展（各含起始码）。</summary>
    public sealed record Mpeg2SequenceUnits(byte[] Header, byte[]? Extension, byte[]? Display)
    {
        /// <summary>序列扩展的 low_delay：码流不含 B 帧，解码器收到画面即输出。</summary>
        public bool LowDelay => Extension is { Length: >= 10 } extension && (extension[9] & 0x80) != 0;

        /// <summary>
        /// 声明的帧率：序列头中的标准帧率乘以序列扩展的比例；保留值为 null。软下拉时为重复之后的显示帧率，
        /// 高于按画面数统计的平均帧率。
        /// </summary>
        public (int Num, int Den)? FrameRate
        {
            get
            {
                (int Num, int Den)? standard = (Header[7] & 0x0F) switch
                {
                    1 => (24000, 1001), 2 => (24, 1), 3 => (25, 1), 4 => (30000, 1001),
                    5 => (30, 1), 6 => (50, 1), 7 => (60000, 1001), 8 => (60, 1),
                    _ => null
                };
                return standard is { } rate && Extension is { Length: >= 10 } extension
                    ? (rate.Num * (((extension[9] >> 5) & 3) + 1), rate.Den * ((extension[9] & 0x1F) + 1)) : standard;
            }
        }
    }

    /// <summary>
    /// 把软下拉标记写入编码器按逐行序列输出的画面：图像编码扩展的 top_field_first 与 repeat_first_field，
    /// 以及序列扩展（包内有时）的 progressive_sequence。逐行画面只用帧预测与帧 DCT，
    /// progressive_sequence 改为 0 不影响宏块语法；没有图像编码扩展时返回 false。
    /// </summary>
    public static bool SetMpeg2Pulldown(Span<byte> data, bool progressiveSequence, bool topFieldFirst, bool repeatFirstField)
    {
        for (var start = FindStartCode(data, 0); start >= 0 && start + 8 < data.Length; start = FindStartCode(data, start + 3))
        {
            var code = data[start + 3];
            if (code is >= 0x01 and <= 0xAF)
                return false;
            if (code != 0xB5)
                continue;
            switch (data[start + 4] >> 4)
            {
                case 1:
                    data[start + 5] = (byte)(data[start + 5] & ~0x08 | (progressiveSequence ? 0x08 : 0));
                    break;
                case 8:
                    data[start + 7] = (byte)(data[start + 7] & ~0x82 | (topFieldFirst ? 0x80 : 0) | (repeatFirstField ? 0x02 : 0));
                    return true;
            }
        }
        return false;
    }

    /// <summary>读取包内首个序列头及其扩展；没有序列头时返回 null。</summary>
    public static Mpeg2SequenceUnits? ReadMpeg2Sequence(ReadOnlySpan<byte> data)
    {
        byte[]? header = null, extension = null, display = null;
        for (var start = FindStartCode(data, 0); start >= 0 && start + 4 < data.Length;)
        {
            var next = FindStartCode(data, start + 3);
            var unit = data[start..(next < 0 ? data.Length : next)];
            var code = unit[3];
            if (code == 0xB3)
                header ??= unit.ToArray();
            else if (code == 0xB5 && header is not null && unit.Length > 4)
            {
                if ((unit[4] >> 4) == 1)
                    extension ??= unit.ToArray();
                else if ((unit[4] >> 4) == 2)
                    display ??= unit.ToArray();
            }
            else if (header is not null)
                break;
            start = next;
        }
        return header is { Length: >= 12 } ? new Mpeg2SequenceUnits(header, extension, display) : null;
    }

    /// <summary>
    /// 把编码器输出中的序列头改为与源一致：序列头中量化矩阵之前的字段（尺寸、宽高比、帧率、码率、VBV）、
    /// 序列扩展与序列显示扩展取源的值，量化矩阵仍是编码器的（同一序列中重复的序列头只允许量化矩阵不同）。
    /// 用于逐行刷新衔接：复制区的画面参考头段画面，两者必须属于同一个序列。包内没有序列头时返回 null。
    /// </summary>
    public static byte[]? AlignMpeg2Sequence(ReadOnlySpan<byte> data, Mpeg2SequenceUnits source)
    {
        var start = FindStartCode(data, 0);
        if (start < 0 || !ReadMpeg2(data).SequenceHeader)
            return null;
        var output = new List<byte>(data.Length + 32);
        output.AddRange(data[..start]);
        var inSequence = false;
        while (start >= 0)
        {
            var next = FindStartCode(data, start + 3);
            var unit = data[start..(next < 0 ? data.Length : next)];
            var code = unit.Length > 3 ? unit[3] : -1;
            var extensionId = code == 0xB5 && unit.Length > 4 ? unit[4] >> 4 : -1;
            if (code == 0xB3 && unit.Length >= 12)
            {
                // 前 62 位：水平与垂直尺寸、宽高比、帧率、码率、标记位、VBV 缓冲、受限参数标志。
                var copy = unit.ToArray();
                for (var bit = 0; bit < 62; bit++)
                {
                    var mask = (byte)(0x80 >> (bit & 7));
                    var index = 4 + (bit >> 3);
                    copy[index] = (source.Header[index] & mask) != 0 ? (byte)(copy[index] | mask) : (byte)(copy[index] & ~mask);
                }
                output.AddRange(copy);
                inSequence = true;
            }
            else if (inSequence && extensionId == 1)
            {
                output.AddRange(source.Extension ?? unit.ToArray());
                // 显示扩展与源一致：源有则写源的，编码器自己的显示扩展去掉。
                if (source.Display is not null)
                    output.AddRange(source.Display);
            }
            else if (inSequence && extensionId == 2)
            {
                // 编码器的显示扩展：已随序列扩展换成源的。
            }
            else
            {
                if (code is 0xB8 or 0x00)
                    inSequence = false;
                output.AddRange(unit);
            }
            start = next;
        }
        return output.ToArray();
    }

    private static byte[] Unescape(ReadOnlySpan<byte> data)
    {
        // 只需要开头几个字段，限制拷贝长度。
        var limit = Math.Min(data.Length, 64);
        var output = new List<byte>(limit);
        var zeros = 0;
        for (var i = 0; i < limit; i++)
        {
            if (zeros >= 2 && data[i] == 3)
            {
                zeros = 0;
                continue;
            }
            zeros = data[i] == 0 ? zeros + 1 : 0;
            output.Add(data[i]);
        }
        return output.ToArray();
    }

    internal static int FindStartCode(ReadOnlySpan<byte> data, int from)
    {
        if (from < 0 || from >= data.Length)
            return -1;
        var index = data[from..].IndexOf((ReadOnlySpan<byte>)[0, 0, 1]);
        return index < 0 ? -1 : index + from;
    }

    private ref struct BitReader(byte[] data, int bitOffset)
    {
        private int position = bitOffset;

        private int ReadBit()
        {
            if (position >= data.Length * 8)
                throw new InvalidDataException("Truncated parameter set.");
            var bit = (data[position >> 3] >> (7 - (position & 7))) & 1;
            position++;
            return bit;
        }

        public uint ReadUe()
        {
            var zeros = 0;
            while (ReadBit() == 0)
                if (++zeros > 31)
                    throw new InvalidDataException("Invalid Exp-Golomb code.");
            uint value = 0;
            for (var i = 0; i < zeros; i++)
                value = (value << 1) | (uint)ReadBit();
            return (1u << zeros) - 1 + value;
        }
    }
}
