using System;
using System.Buffers.Binary;

namespace TSCutter.FFmpeg.Media;

public static partial class TsStreamCodecDetector
{
    // 只在完整私有 PES 的起点判断，避免在音频或位图中搜索短同步字。
    private static TsRemuxStreamCodec? ReadSubtitlePes(ReadOnlySpan<byte> body,
        out TsRemuxSubtitlePage? page, out bool ambiguous)
    {
        page = null;
        ambiguous = false;
        if (body.Length < 3)
            return null;
        if (body[0] == 0x20 && body[1] == 0)
            return ReadDvbSegments(body[2..], out page, out ambiguous) ? TsRemuxStreamCodec.DvbSubtitle : null;
        if (body[0] is >= 0x10 and <= 0x1F)
            return ReadTeletextUnits(body[1..], out page, out ambiguous) ? TsRemuxStreamCodec.DvbTeletext : null;
        return null;
    }

    private static bool ReadDvbSegments(ReadOnlySpan<byte> data, out TsRemuxSubtitlePage? page, out bool ambiguous)
    {
        page = null;
        ambiguous = false;
        ushort? composition = null;
        ushort? ancillary = null;
        var endOfDisplay = false;
        while (data.Length >= 6 && data[0] == 0x0F)
        {
            var type = data[1];
            var id = BinaryPrimitives.ReadUInt16BigEndian(data[2..]);
            var length = BinaryPrimitives.ReadUInt16BigEndian(data[4..]);
            if (length > data.Length - 6)
                return false;
            switch (type)
            {
                case 0x10: // 页合成段：超时、版本和每个区域的 6 字节位置。
                    if (length < 2 || (length - 2) % 6 != 0)
                        return false;
                    ambiguous |= composition.HasValue && composition != id;
                    composition = id;
                    break;
                case 0x12 or 0x13 when composition.HasValue && id != composition:
                    ambiguous |= ancillary.HasValue && ancillary != id;
                    ancillary = id;
                    break;
                case 0x80:
                    if (length != 0 || composition != id)
                        return false;
                    endOfDisplay = true;
                    break;
            }
            data = data[(6 + length)..];
        }
        if (!endOfDisplay || composition is not { } main || data.IsEmpty || data.ContainsAnyExcept((byte)0xFF))
            return false;
        page = new(main, ancillary ?? main);
        return true;
    }

    private static bool ReadTeletextUnits(ReadOnlySpan<byte> data, out TsRemuxSubtitlePage? page, out bool ambiguous)
    {
        page = null;
        ambiguous = false;
        var found = false;
        while (data.Length >= 2)
        {
            var type = data[0];
            var length = data[1];
            if (length > data.Length - 2)
                return false;
            var unit = data.Slice(2, length);
            data = data[(2 + length)..];
            if (type is not (0x02 or 0x03))
                continue;
            if (length != 44 || unit[1] != 0xE4)
                return false;
            var low = DecodeHamming(unit[2]);
            var high = DecodeHamming(unit[3]);
            if (low < 0 || high < 0)
                continue;
            found = true;
            // 仅字幕单元的第 0 行明确给出字幕页号。普通图文页不能推断节目表指定的首页。
            if (type != 0x03 || high != 0 || low >= 8)
                continue;
            var ones = DecodeHamming(unit[4]);
            var tens = DecodeHamming(unit[5]);
            if (ones is < 0 or > 9 || tens is < 0 or > 9)
                continue;
            var id = (ushort)((low << 8) | (tens << 4) | ones);
            ambiguous |= page.HasValue && page.Value.PageId != id;
            page = new(id, 0);
        }
        return found && data.IsEmpty;
    }

    private static int DecodeHamming(byte value)
    {
        // DVB 以最高位先传输图文数据。只接受完整的 Hamming(8,4) 码字。
        ReadOnlySpan<byte> codes = [0xA8, 0x40, 0x92, 0x7A, 0x26, 0xCE, 0x1C, 0xF4,
            0x0B, 0xE3, 0x31, 0xD9, 0x85, 0x6D, 0xBF, 0x57];
        return codes.IndexOf(value);
    }
}
