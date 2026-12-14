using System;
using System.IO;

namespace TSCutter.FFmpeg.Media;

internal sealed partial class AvsGopJoinProbe
{
    private readonly record struct Rps(int FarthestReference, ulong RemovedReferences);
    private sealed record Sequence(bool Progressive, bool LowDelay, int FieldRow = 0,
        bool TemporalId = false, int Reorder = 0, int Dpb = 0, int Active0 = 0, int Active1 = 0, Rps[]? Presets = null);
    private readonly record struct Picture(int Order, int Display, int Type, bool Fields = false, bool TopFirst = false,
        ulong References = 0, Rps Rps = default, bool RandomAccess = false);

    private static Sequence ReadCavsSequence(ReadOnlySpan<byte> payload)
    {
        var bits = new Bits(payload);
        Require(bits.Read(8) == 0x48); // AVS+ 广播档次
        bits.Read(8);
        var progressive = bits.Read() != 0;
        var width = bits.Read(14);
        var height = bits.Read(14);
        Require(width is >= 176 and <= 1920 && height is >= 128 and <= 1088 && bits.Read(2) == 1 && bits.Read(3) == 1);
        Require(bits.Read(4) is >= 1 and <= 4 && bits.Read(4) is >= 1 and <= 8);
        bits.Read(18);
        Require(bits.Read() == 1);
        bits.Read(12);
        var lowDelay = bits.Read() != 0;
        Require(bits.Read() == 1);
        bits.Read(18);
        Require(bits.Read(3) == 0);
        return new(progressive, lowDelay, (height + 31) / 32);
    }

    private static Picture ReadCavsPicture(ReadOnlySpan<byte> payload, Sequence sequence, bool intra)
    {
        var bits = new Bits(payload, escaped: true);
        bits.Read(16); // 缓冲区验证器延迟（bbv_delay）
        Require(bits.Read() == 1);
        bits.Read(7);
        var type = 0;
        if (intra)
        {
            if (bits.Read() != 0)
                bits.Read(24);
            Require(bits.Read() == 1);
        }
        else
        {
            type = bits.Read(2);
            Require(type == 1 || type == 2 && !sequence.LowDelay);
        }
        var display = bits.Read(8);
        if (sequence.LowDelay)
            bits.ReadUe();
        var progressive = bits.Read() != 0;
        Require(progressive == sequence.Progressive);
        var fields = !progressive && bits.Read() == 0;
        if (fields && !intra)
            Require(bits.Read() == 1); // 场编码时要求禁用高级预测模式（advanced_pred_mode_disable）。
        var topFirst = bits.Read() != 0;
        Require(bits.Read() == 0); // 不支持重复首场（repeat_first_field）。
        bits.Read(7);
        ulong references = 0;
        if (intra)
        {
            if (fields)
                bits.Read(); // 第二场可以是 P 场，两场的画面另行解码比对。
            Require(bits.Read(4) == 0);
        }
        else
        {
            if (type != 2 || fields)
                references = bits.Read() != 0 ? 1UL : 2UL;
            bits.Read(2); // 跳过前向参考限制标志和 P/B 场增强标志。
            Require(bits.Read(2) == 0);
        }
        return new(0, display, type, fields, topFirst, references);
    }

    // AVS2 和 AVS3 共用序列起始码和档次值。按各自的尺寸、精度和标记位布局验证，
    // 无需对后续的参考图像列表、背景图像等拼接条件作限制。
    internal static TsRemuxStreamCodec? IdentifySequence(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 15 || payload[0] is not (0x20 or 0x22))
            return null;
        var avs2 = MatchesSequencePrefix(payload, avs3: false);
        var avs3 = MatchesSequencePrefix(payload, avs3: true);
        if (avs2 == avs3)
            return null;
        return avs3 ? TsRemuxStreamCodec.Avs3 : TsRemuxStreamCodec.Avs2;
    }

    private static bool MatchesSequencePrefix(ReadOnlySpan<byte> payload, bool avs3)
    {
        var bits = new Bits(payload);
        try
        {
            if (avs3)
                ReadAvs3SequencePrefix(ref bits);
            else
                ReadAvs2SequencePrefix(ref bits);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static (bool LowDelay, bool TemporalId) ReadAvs2SequencePrefix(ref Bits bits)
    {
        var profile = bits.Read(8);
        bits.Read(8); // 级别编号（level_id）
        if (profile is not (0x20 or 0x22) || bits.Read(2) != 0b10 ||
            bits.Read(14) < 16 || bits.Read(14) < 16 || bits.Read(2) != 1 ||
            bits.Read(3) is not (1 or 2) || profile == 0x22 && bits.Read(3) is not (1 or 2))
            throw new InvalidDataException("Unsupported AVS2 sequence header.");
        bits.Read(4); // 宽高比信息（aspect_ratio_information）
        if (bits.Read(4) == 0)
            throw new InvalidDataException("Invalid AVS2 frame rate.");
        bits.Read(18); // 码率的低 18 位（bit_rate_lower）
        ReadMarker(ref bits);
        bits.Read(12); // 码率的高 12 位（bit_rate_upper）
        var lowDelay = bits.Read() != 0;
        ReadMarker(ref bits);
        var temporalId = bits.Read() != 0;
        bits.Read(18); // 缓冲区大小（bbv_buffer_size）
        if (bits.Read(3) is < 4 or > 6)
            throw new InvalidDataException("Invalid AVS2 coding block size.");
        return (lowDelay, temporalId);
    }

    private static Sequence ReadAvs2Sequence(ReadOnlySpan<byte> payload)
    {
        var bits = new Bits(payload);
        var (lowDelay, temporalId) = ReadAvs2SequencePrefix(ref bits);
        if (bits.Read() != 0 && bits.Read() != 0) // 启用加权量化并在序列头中提供量化矩阵时，跳过两张矩阵。
            for (var entry = 0; entry < 16 + 64; entry++)
                bits.ReadUe();
        if (bits.Read() == 0) // 要求禁用背景图像，以免跨切点引用。
            throw new InvalidDataException("AVS2 background pictures can reference across this cut.");
        bits.Read(10); // 跳过各编码工具的开关标志。
        ReadMarker(ref bits);
        var count = bits.Read(6);
        if (count > 32)
            throw new InvalidDataException("Invalid AVS2 sequence reference set count.");
        var presets = new Rps[count];
        for (var i = 0; i < presets.Length; i++)
            presets[i] = ReadRps(ref bits);
        var reorderDelay = lowDelay ? 0 : bits.Read(5);
        bits.Read(3); // 跨边界环路滤波标志和保留位
        return new(true, lowDelay, TemporalId: temporalId, Reorder: reorderDelay, Presets: presets);
    }

    private static Picture ReadAvs2Picture(ReadOnlySpan<byte> payload, Sequence sequence, bool intra)
    {
        var bits = new Bits(payload, escaped: true);
        bits.Read(32); // 缓冲区验证器延迟（bbv_delay）
        var codingType = 0;
        if (intra)
        {
            if (bits.Read() != 0)
                bits.Read(24); // 时间码（time_code）
        }
        else if ((codingType = bits.Read(2)) == 0)
            throw new InvalidDataException("Invalid AVS2 inter picture type.");
        var codingOrder = bits.Read(8);
        if (sequence.TemporalId)
            bits.Read(3);
        var delay = sequence.LowDelay ? 0 : bits.ReadUe();
        if (delay > ReferenceDistance)
            throw new InvalidDataException("Invalid AVS2 picture output delay.");
        Rps references;
        if (bits.Read() != 0)
        {
            var index = bits.Read(5);
            if (sequence.Presets is null || index >= sequence.Presets.Length)
                throw new InvalidDataException("Invalid AVS2 reference set index.");
            references = sequence.Presets[index];
        }
        else
            references = ReadRps(ref bits);
        if (sequence.LowDelay)
            bits.ReadUe(); // 缓冲区检查次数（bbv_check_times）
        if (bits.Read() == 0)
            throw new InvalidDataException("AVS2 field pictures cannot be joined.");
        bits.Read(); // 上场优先标志（top_field_first）
        if (bits.Read() != 0)
            throw new InvalidDataException("AVS2 repeated fields cannot be joined.");
        bits.Read(8); // 图像量化参数的固定标志和参数值
        if (!intra && codingType != 2)
            bits.Read(); // 保留位
        // 只有 B6 图像头含 random_access_decodable_flag。B3 不读此位，但仍须检查参考图像集和显示顺序。
        var randomAccess = intra || bits.Read() != 0;
        bits.Read(); // 确认图像头至少包含环路滤波禁用标志。这里只读头部，不解析切片。
        return new(codingOrder, delay - sequence.Reorder, codingType, Rps: references, RandomAccess: randomAccess);
    }

    private static Rps ReadRps(ref Bits bits)
    {
        bits.Read(); // 当前图像是否供其他图像参考（referred_by_others）
        var references = bits.Read(3);
        if (references > 4)
            throw new InvalidDataException("Invalid AVS2 reference picture count.");
        var farthest = 0;
        for (var i = 0; i < references; i++)
        {
            var distance = bits.Read(6);
            if (distance == 0)
                throw new InvalidDataException("An AVS2 picture cannot reference itself.");
            farthest = Math.Max(farthest, distance);
        }
        var removed = bits.Read(3);
        var removedReferences = 0UL;
        for (var i = 0; i < removed; i++)
            removedReferences |= 1UL << bits.Read(6);
        ReadMarker(ref bits);
        return new(farthest, removedReferences);
    }

    private static void ReadMarker(ref Bits bits)
    {
        if (bits.Read() != 1)
            throw new InvalidDataException("Missing AVS2 marker bit.");
    }

    private static (bool LowDelay, bool Temporal, int Dpb) ReadAvs3SequencePrefix(ref Bits bits)
    {
        var profile = bits.Read(8);
        bits.Read(8);
        // 仅支持逐行序列，不支持场编码、库码流或引用库图像。
        Require(profile is 0x20 or 0x22 && bits.Read(4) == 0b1000 && bits.Read() == 1);
        Require(bits.Read(14) >= 16 && bits.Read() == 1 && bits.Read(14) >= 16 && bits.Read(2) == 1);
        Require(bits.Read(3) is 1 or 2 && (profile != 0x22 || bits.Read(3) is 1 or 2));
        Require(bits.Read() == 1 && bits.Read(4) is >= 1 and <= 4 && bits.Read(4) is >= 1 and <= 13 && bits.Read() == 1);
        bits.Read(18);
        Require(bits.Read() == 1);
        bits.Read(12);
        var lowDelay = bits.Read() != 0;
        var temporal = bits.Read() != 0;
        Require(bits.Read() == 1);
        bits.Read(18);
        Require(bits.Read() == 1);
        var dpb = bits.Read(4) + 1;
        return (lowDelay, temporal, dpb);
    }

    private static Sequence ReadAvs3Sequence(ReadOnlySpan<byte> payload)
    {
        var bits = new Bits(payload);
        var (lowDelay, temporal, dpb) = ReadAvs3SequencePrefix(ref bits);
        // 仅支持在每个图像头中显式给出参考图像列表（RPL），不使用序列头中的预置列表。
        Require(bits.Read(2) == 0 && bits.Read() == 1 && bits.ReadUe() == 0 && bits.ReadUe() == 0);
        var active0 = bits.ReadUe() + 1;
        var active1 = bits.ReadUe() + 1;
        Require(active0 <= 15 && active1 <= 15 && bits.Read(3) is >= 3 and <= 5 && bits.Read(2) == 0);
        bits.Read(13);
        Require(bits.Read() == 1);
        if (bits.Read() != 0 && bits.Read() != 0)
            for (var i = 0; i < 80; i++)
                bits.ReadUe();
        bits.Read(6);
        var amvr = bits.Read() != 0;
        var hmvp = bits.Read(4);
        bits.Read();
        if (amvr && hmvp > 0)
            bits.Read();
        bits.Read(2);
        Require(bits.Read() == 1);
        if (bits.Read() != 0)
            bits.Read(2);
        bits.Read();
        var reorder = lowDelay ? 0 : bits.Read(5);
        bits.Read(2);
        Require(bits.Read(3) == 0b111); // 要求图像块分区（Patch）布局固定且均匀，标记位为 1。
        bits.ReadUe();
        bits.ReadUe();
        bits.Read(2);
        Require(bits.Read() == 1);
        return new(true, lowDelay, TemporalId: temporal, Reorder: reorder, Dpb: dpb, Active0: active0, Active1: active1);
    }

    private static Picture ReadAvs3Picture(ReadOnlySpan<byte> payload, Sequence sequence, bool intra)
    {
        var bits = new Bits(payload, escaped: true);
        if (!intra)
            bits.Read(); // 不能仅凭随机访问标志判定切点，还要检查参考图像列表和显示顺序。
        bits.Read(32);
        var type = intra ? 0 : bits.Read(2);
        Require(intra || type is 1 or 2);
        if (intra && bits.Read() != 0)
            bits.Read(24);
        var order = bits.Read(8);
        if (sequence.TemporalId)
            bits.Read(3);
        var delay = bits.ReadUe(); // 低延迟模式下此字段表示缓冲区检查次数，而非输出延迟。
        if (sequence.LowDelay)
            delay = 0;
        Require(delay <= 63 && bits.Read() == 1);
        bits.Read();
        Require(bits.Read() == 0 && bits.Read() == 0); // 不重复首场，不使用预置参考图像列表。
        var references = ReadList(ref bits, sequence.Dpb, out var count0) | ReadList(ref bits, sequence.Dpb, out var count1);
        if (!intra)
        {
            var custom = bits.Read() != 0;
            Require((custom ? bits.ReadUe() + 1 : sequence.Active0) <= count0);
            if (type == 2)
                Require((custom ? bits.ReadUe() + 1 : sequence.Active1) <= count1);
        }
        bits.Read(8); // 图像量化参数的固定标志和参数值
        return new(order, delay - sequence.Reorder, type, false, false, references);
    }

    private static ulong ReadList(ref Bits bits, int dpb, out int count)
    {
        count = bits.ReadUe();
        Require(count <= dpb);
        var distance = 0;
        ulong result = 0;
        for (var i = 0; i < count; i++)
        {
            var delta = bits.ReadUe();
            Require(delta <= 255);
            distance += delta != 0 && bits.Read() != 0 ? -delta : delta;
            Require(distance is > 0 and <= MaxPictures);
            result |= 1UL << (distance - 1);
        }
        return result;
    }

    private static void Require(bool valid)
    {
        if (!valid)
            throw new InvalidDataException("Unsupported or invalid AVS picture or sequence header.");
    }

    private ref struct Bits(ReadOnlySpan<byte> data, bool escaped = false)
    {
        private readonly ReadOnlySpan<byte> data = data;
        private readonly bool escaped = escaped;
        private int index;
        private int value;
        private int remaining;
        private int zeroBytes;

        internal int Read(int count = 1)
        {
            var result = 0;
            while (count-- > 0)
            {
                if (remaining == 0)
                {
                    if (index == data.Length)
                        throw new InvalidDataException("Truncated AVS header.");
                    value = data[index++];
                    // 遇到 AVS 防竞争序列 00 00 02 时，只去掉 02 的低两位，不能像 H.26x 那样跳过整个字节。
                    remaining = 8;
                    if (escaped && zeroBytes == 2 && value == 2)
                    {
                        value >>= 2;
                        remaining = 6;
                    }
                    zeroBytes = data[index - 1] == 0 ? zeroBytes + 1 : 0;
                }
                result = (result << 1) | ((value >> --remaining) & 1);
            }
            return result;
        }

        internal int ReadUe()
        {
            var zeroBits = 0;
            while (Read() == 0)
                if (++zeroBits > 30)
                    throw new InvalidDataException("Invalid AVS Exp-Golomb code.");
            return (1 << zeroBits) - 1 + Read(zeroBits);
        }
    }
}
