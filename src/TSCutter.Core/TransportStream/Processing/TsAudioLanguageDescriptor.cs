using System;
using System.Collections.Generic;
using System.Text;

namespace TSCutter.Core.TransportStream.Processing;

/// <summary>改写 PMT 中一条音轨的语言。</summary>
internal static class TsAudioLanguageDescriptor
{
    private const byte LanguageTag = 0x0A;
    private const byte ExtensionTag = 0x7F;
    private const byte SupplementaryAudioTag = 0x06;

    /// <summary>
    /// 返回语言为 <paramref name="code"/>（三个字母）的描述符：语言描述符只留这一个语言，保留原来的音频类型，没有时在末尾添加；
    /// 补充音频描述符中的语言一并改写。其他描述符与末尾不完整的数据保持不变。
    /// </summary>
    public static byte[] Set(ReadOnlySpan<byte> descriptors, string code)
    {
        var language = Encoding.ASCII.GetBytes(code);
        var output = new List<byte>(descriptors.Length + 6);
        var written = false;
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
            output.AddRange(descriptor);
        }
        if (!written)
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
