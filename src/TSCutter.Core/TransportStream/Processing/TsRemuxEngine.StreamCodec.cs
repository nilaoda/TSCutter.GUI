using System;
using System.Collections.Generic;
using System.Text;
using TSCutter.Core.TransportStream.Analysis;

namespace TSCutter.Core.TransportStream.Processing;

internal sealed partial class TsRemuxEngine
{
    private static TsStreamDefinition ChangeStreamCodec(TsStreamDefinition source, TsRemuxTrackConfiguration track)
    {
        if (track.OutputCodec is not { } target)
            return source;
        var pid = track.SourcePid;
        if (!Enum.IsDefined(target))
            throw new TsRemuxException(TsRemuxErrorCode.InvalidStreamCodec, FormatPid(pid));

        var descriptors = new List<byte>(source.Descriptors.Length + 6);
        var subtitle = target is TsRemuxStreamCodec.DvbSubtitle or TsRemuxStreamCodec.DvbTeletext;
        var hasPages = false;
        var offset = 0;
        while (offset < source.Descriptors.Length)
        {
            if (offset + 2 > source.Descriptors.Length ||
                offset + 2 + source.Descriptors[offset + 1] > source.Descriptors.Length)
                throw new TsRemuxException(TsRemuxErrorCode.InvalidStreamDescriptors, FormatPid(pid));
            var length = source.Descriptors[offset + 1] + 2;
            var descriptor = source.Descriptors.AsSpan(offset, length);
            // 语言、流标识、CA 及未知描述符保留；删除旧编码的声明，避免和新类型冲突。
            if (subtitle && descriptor[0] == (byte)target)
            {
                if (!IsSubtitleDescriptor(descriptor, target))
                    throw new TsRemuxException(TsRemuxErrorCode.InvalidStreamDescriptors, FormatPid(pid));
                // 同一 PID 可以承载多种语言和多个页面，保留所有原始条目及听障标志。
                hasPages = true;
                descriptors.AddRange(descriptor);
            }
            else if (!IsCodecDescriptor(descriptor))
                descriptors.AddRange(descriptor);
            offset += length;
        }
        if (subtitle && !hasPages)
        {
            if (track.SubtitlePage is not { } page)
                throw new TsRemuxException(TsRemuxErrorCode.MissingSubtitlePage, FormatPid(pid));
            var language = TsStreamAnalyzer.ReadStreamLanguage(source) ?? "und";
            if (language.Length != 3 || !TryNormalizeLanguage(language, out _))
                language = "und";
            descriptors.Add((byte)target);
            descriptors.Add(target == TsRemuxStreamCodec.DvbSubtitle ? (byte)8 : (byte)5);
            descriptors.AddRange(Encoding.ASCII.GetBytes(language));
            if (target == TsRemuxStreamCodec.DvbSubtitle)
            {
                descriptors.Add(0x10);
                descriptors.Add((byte)(page.PageId >> 8));
                descriptors.Add((byte)page.PageId);
                descriptors.Add((byte)(page.AncillaryPageId >> 8));
                descriptors.Add((byte)page.AncillaryPageId);
            }
            else
            {
                if (page.PageId > 0x799 || (page.PageId & 0xF) > 9 || (page.PageId & 0xF0) > 0x90)
                    throw new TsRemuxException(TsRemuxErrorCode.MissingSubtitlePage, FormatPid(pid));
                descriptors.Add((byte)(0x10 | (page.PageId >> 8)));
                descriptors.Add((byte)page.PageId);
            }
        }
        descriptors.AddRange(target switch
        {
            TsRemuxStreamCodec.Ac3 => (byte[])[0x6A, 1, 0],
            TsRemuxStreamCodec.Eac3 => [0x7A, 1, 0],
            TsRemuxStreamCodec.Dts => [0x05, 4, (byte)'D', (byte)'T', (byte)'S', (byte)'1'],
            TsRemuxStreamCodec.Av3a => [0x05, 4, (byte)'a', (byte)'v', (byte)'3', (byte)'a'],
            _ => []
        });
        return new TsStreamDefinition
        {
            StreamType = subtitle || target is TsRemuxStreamCodec.Ac3 or TsRemuxStreamCodec.Eac3
                ? TsStreamTypes.PrivateData : (byte)target,
            Descriptors = descriptors.ToArray()
        };
    }

    internal static bool HasSubtitlePages(TsStreamDefinition definition, TsRemuxStreamCodec codec)
    {
        var descriptors = definition.Descriptors.AsSpan();
        while (descriptors.Length >= 2 && descriptors[1] + 2 <= descriptors.Length)
        {
            var entry = descriptors[..(descriptors[1] + 2)];
            if (IsSubtitleDescriptor(entry, codec))
                return true;
            descriptors = descriptors[entry.Length..];
        }
        return false;
    }

    internal static bool IsSubtitleDescriptor(ReadOnlySpan<byte> descriptor, TsRemuxStreamCodec codec) =>
        codec is TsRemuxStreamCodec.DvbSubtitle or TsRemuxStreamCodec.DvbTeletext &&
        descriptor.Length > 2 && descriptor[0] == (byte)codec &&
        descriptor[1] == descriptor.Length - 2 && descriptor[1] % (codec == TsRemuxStreamCodec.DvbSubtitle ? 8 : 5) == 0;

    private static bool IsCodecDescriptor(ReadOnlySpan<byte> descriptor)
    {
        if (descriptor[0] is 0x02 or 0x03 or 0x1B or 0x1C or 0x28 or 0x2A or 0x2B or
            0x38 or 0x39 or 0x3A or 0x56 or 0x59 or 0x6A or 0x7A or 0x7B or 0x7C)
            return true;
        // ARIB 字幕标记在改成私有 PES 音频后仍可能使播放器把轨道当作字幕。
        if (descriptor[0] == 0xFD && descriptor.Length >= 4 && descriptor[2] == 0 && descriptor[3] is 0x08 or 0x12)
            return true;
        // DVB extension_descriptor 中的 DTS-HD、DTS Neural、AC-4、DTS-UHD 及 Opus 编码声明。
        if (descriptor[0] == 0x7F && descriptor.Length >= 3 &&
            descriptor[2] is 0x0E or 0x0F or 0x15 or 0x21 or 0x80)
            return true;
        if (descriptor[0] != 0x05 || descriptor.Length < 6)
            return false;
        return Encoding.ASCII.GetString(descriptor.Slice(2, 4)) is
            "AC-3" or "EAC3" or "AC-4" or "DRA1" or "DTS1" or "DTS2" or "DTS3" or "HEVC" or "VVC " or
            "AVS1" or "AVS2" or "AVS3" or "av3a" or "AV01" or "VC-1" or "drac" or "Opus" or "BSSD" or
            "KLVA" or "VANC" or "ID3 ";
    }
}
