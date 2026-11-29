using System;
using System.Buffers;
using System.IO;
using TSCutter.GUI.Utils.Files;

namespace TSCutter.GUI.Utils.Media;

internal static class MatroskaHeaderProbe
{
    internal const int MaximumHeaderBytes = 64 * 1024;
    private const uint Ebml = 0x1a45dfa3;
    private const uint Segment = 0x18538067;
    private const uint SeekHead = 0x114d9b74;
    private const uint Cues = 0x1c53bb6b;

    internal static bool IsIncomplete(string path, Action checkInterrupted)
    {
        checkInterrupted();
        try
        {
            using var input = MediaFileUtil.OpenRead(path, allowConcurrentWrite: true);
            return IsIncomplete(input, checkInterrupted);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return false;
    }

    internal static bool IsIncomplete(Stream input, Action checkInterrupted)
    {
        checkInterrupted();
        var length = input.Length;
        var buffer = ArrayPool<byte>.Shared.Rent(MaximumHeaderBytes);
        try
        {
            // 只检查文件头中的声明，不跳到索引或文件尾，也不遍历媒体数据。
            var count = input.ReadAtLeast(buffer.AsSpan(0, (int)Math.Min(length, MaximumHeaderBytes)),
                (int)Math.Min(length, MaximumHeaderBytes), throwOnEndOfStream: false);
            checkInterrupted();
            var header = buffer.AsSpan(0, count);
            if (!TryReadElement(header, 0, out var ebml) || ebml.Id != Ebml ||
                !TryGetEnd(ebml, header.Length, out var position))
                return false;
            while (TryReadElement(header, position, out var element))
            {
                checkInterrupted();
                if (element.Id == Segment)
                {
                    if (!element.UnknownSize && element.Size > (ulong)Math.Max(0, length - element.DataOffset))
                        return true;
                    var end = !element.UnknownSize && element.Size <= (ulong)(header.Length - element.DataOffset)
                        ? element.DataOffset + (int)element.Size : header.Length;
                    return HasIndexOutsideFile(header, element.DataOffset, end, length, checkInterrupted);
                }
                if (!TryGetEnd(element, header.Length, out position))
                    break;
            }
            return false;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static bool HasIndexOutsideFile(ReadOnlySpan<byte> header, int segmentStart, int end,
        long length, Action checkInterrupted)
    {
        var position = segmentStart;
        while (TryReadElement(header[..end], position, out var element))
        {
            checkInterrupted();
            // 索引目录必须完整位于读取预算内，缺少字节时不作损坏判断。
            if (!TryGetEnd(element, end, out position))
                break;
            if (element.Id != SeekHead)
                continue;
            var entryPosition = element.DataOffset;
            while (TryReadElement(header[..position], entryPosition, out var entry))
            {
                if (!TryGetEnd(entry, position, out entryPosition))
                    break;
                if (entry.Id != 0x4dbb)
                    continue;
                var fieldPosition = entry.DataOffset;
                ulong? id = null, target = null;
                while (TryReadElement(header[..entryPosition], fieldPosition, out var field))
                {
                    if (!TryGetEnd(field, entryPosition, out fieldPosition))
                        break;
                    if (field.Size is 0 or > 8)
                        continue;
                    ulong value = 0;
                    foreach (var item in header[field.DataOffset..fieldPosition])
                        value = value << 8 | item;
                    if (field.Id == 0x53ab)
                        id = value;
                    else if (field.Id == 0x53ac)
                        target = value;
                }
                if (id == Cues && target is { } offset && offset >= (ulong)(length - segmentStart))
                    return true;
            }
        }
        return false;
    }

    private readonly record struct Element(uint Id, int DataOffset, ulong Size, bool UnknownSize);

    private static bool TryGetEnd(Element element, int limit, out int end)
    {
        end = 0;
        if (element.UnknownSize || element.Size > (ulong)(limit - element.DataOffset))
            return false;
        end = element.DataOffset + (int)element.Size;
        return true;
    }

    private static bool TryReadElement(ReadOnlySpan<byte> data, int position, out Element element)
    {
        element = default;
        if (!TryReadVint(data, ref position, true, out var id, out _) ||
            !TryReadVint(data, ref position, false, out var size, out var unknown))
            return false;
        element = new((uint)id, position, size, unknown);
        return true;
    }

    private static bool TryReadVint(ReadOnlySpan<byte> data, ref int position, bool id, out ulong value, out bool unknown)
    {
        value = 0;
        unknown = false;
        if (position >= data.Length || data[position] == 0)
            return false;
        var first = data[position++];
        var width = 1;
        var marker = 0x80;
        while ((first & marker) == 0)
        {
            width++;
            marker >>= 1;
        }
        if (width > (id ? 4 : 8) || width - 1 > data.Length - position)
            return false;
        value = id ? first : (ulong)(first & (marker - 1));
        for (var index = 1; index < width; index++)
            value = value << 8 | data[position++];
        unknown = !id && value == (1UL << (7 * width)) - 1;
        return true;
    }
}
