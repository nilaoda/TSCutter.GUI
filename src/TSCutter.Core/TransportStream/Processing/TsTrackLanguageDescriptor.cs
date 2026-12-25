using System;
using System.Collections.Generic;
using System.Text;

namespace TSCutter.Core.TransportStream.Processing;

/// <summary>改写 PMT 中一条音轨或字幕轨的语言。</summary>
internal static class TsTrackLanguageDescriptor
{
    private const byte LanguageTag = 0x0A;
    private const byte ExtensionTag = 0x7F;
    private const byte SupplementaryAudioTag = 0x06;
    private const byte TeletextTag = 0x56;
    private const byte SubtitlingTag = 0x59;

    /// <summary>字幕轨是否按页分成了多种语言：同一个描述符中列有不同的语言，不能改写成一种。</summary>
    public static bool HasSeveralLanguages(ReadOnlySpan<byte> descriptors)
    {
        while (descriptors.Length >= 2 && descriptors[1] + 2 <= descriptors.Length)
        {
            var body = descriptors.Slice(2, descriptors[1]);
            var entrySize = descriptors[0] == LanguageTag ? 4 : PageEntrySize(descriptors[0]);
            for (var entry = entrySize; entry > 0 && entry + entrySize <= body.Length; entry += entrySize)
                if (!body.Slice(entry, 3).SequenceEqual(body[..3]))
                    return true;
            descriptors = descriptors[(body.Length + 2)..];
        }
        return false;
    }

    /// <summary>按页记录语言的描述符中每一项的字节数，依次为三个字母的语言、类型和页号；其他描述符为 0。</summary>
    private static int PageEntrySize(byte tag) => tag switch { TeletextTag => 5, SubtitlingTag => 8, _ => 0 };

    /// <summary>
    /// 返回语言为 <paramref name="code"/>（三个字母）的描述符：语言描述符只留这一个语言，保留原来的音频类型，没有时在末尾添加；
    /// 补充音频描述符中的语言一并改写。DVB 字幕与图文电视的语言同页号写在一起，只改写其中各项的语言，不另加语言描述符。
    /// 其他描述符与末尾不完整的数据保持不变。
    /// </summary>
    public static byte[] Set(ReadOnlySpan<byte> descriptors, string code)
    {
        var language = Encoding.ASCII.GetBytes(code);
        var output = new List<byte>(descriptors.Length + 6);
        var written = false;
        var subtitle = false;
        var offset = 0;
        while (offset + 2 <= descriptors.Length)
        {
            var length = descriptors[offset + 1];
            if (offset + 2 + length > descriptors.Length)
                break;
            var descriptor = descriptors.Slice(offset, length + 2).ToArray();
            offset += length + 2;
            if (descriptor[0] == LanguageTag)
            {
                if (!written)
                    Append(length >= 4 ? descriptor[5] : (byte)0);
                continue;
            }
            // 补充音频描述符：扩展标签之后一个字节的最低位表示后面有语言代码。
            if (descriptor[0] == ExtensionTag && length >= 5 && descriptor[2] == SupplementaryAudioTag && (descriptor[3] & 1) != 0)
                language.CopyTo(descriptor, 4);
            var entrySize = PageEntrySize(descriptor[0]);
            if (entrySize > 0 && length > 0 && length % entrySize == 0)
            {
                for (var entry = 2; entry < descriptor.Length; entry += entrySize)
                    language.CopyTo(descriptor, entry);
                subtitle = true;
            }
            output.AddRange(descriptor);
        }
        if (!written && !subtitle)
            Append(0);
        output.AddRange(descriptors[offset..].ToArray());
        return output.ToArray();

        void Append(byte audioType)
        {
            output.AddRange([LanguageTag, 4, .. language, audioType]);
            written = true;
        }
    }
}
