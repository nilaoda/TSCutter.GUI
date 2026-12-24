using System;
using System.IO;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// 能用 ADTS 头表示的 AAC 配置（AudioSpecificConfig）。只含 Main、LC、SSR、LTP 四种基本档次，HE-AAC 按其基本层表示；
/// 960 样本帧、LD、ELD、USAC、没有对应编号的采样率与 8 及以上的声道编号无法表示。
/// </summary>
internal sealed class AacConfiguration
{
    private const int HeaderSize = 7;
    private const int MaximumFrameSize = (1 << 13) - 1;
    private static ReadOnlySpan<int> SampleRates =>
        [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];

    private readonly int profile;
    private readonly int rateIndex;
    private readonly int channels;
    // 声道编号为 0 时，声道布局由码流中的节目配置元素说明，每帧都带上，从任意位置开始都能解码。
    private readonly byte[] programConfiguration;

    private AacConfiguration(int profile, int rateIndex, int channels, byte[] programConfiguration)
    {
        this.profile = profile;
        this.rateIndex = rateIndex;
        this.channels = channels;
        this.programConfiguration = programConfiguration;
    }

    /// <summary>解析 AudioSpecificConfig；不能用 ADTS 表示或内容不完整时返回 null。</summary>
    public static AacConfiguration? Parse(ReadOnlySpan<byte> data)
    {
        try
        {
            var reader = new H264Splice.BitReader(data);
            var type = ReadObjectType(ref reader);
            var rate = ReadRateIndex(ref reader);
            var channels = (int)reader.ReadBits(4);
            if (type is 5 or 29)
            {
                // SBR/PS：前面是基本层的采样率，扩展采样率之后才是基本层的档次。
                ReadRateIndex(ref reader);
                type = ReadObjectType(ref reader);
            }
            if (type is < 1 or > 4 || rate < 0 || channels > 7 || reader.ReadBit())
                return null;
            if (reader.ReadBit())
                reader.Skip(14);
            reader.Skip(1);
            return new AacConfiguration(type - 1, rate, channels, channels == 0 ? CopyProgramConfiguration(data, ref reader) : []);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>一个原始帧之前的 ADTS 头，声道编号为 0 时后接节目配置元素。</summary>
    public byte[] Header(int frameSize)
    {
        var length = HeaderSize + programConfiguration.Length + frameSize;
        if (length > MaximumFrameSize)
            throw new InvalidDataException("AAC frame exceeds the ADTS length limit.");
        return
        [
            0xFF, 0xF1, (byte)(profile << 6 | rateIndex << 2 | channels >> 2), (byte)((channels & 3) << 6 | length >> 11),
            (byte)(length >> 3), (byte)((length & 7) << 5 | 0x1F), 0xFC, .. programConfiguration
        ];
    }

    private static int ReadObjectType(ref H264Splice.BitReader reader)
    {
        var type = (int)reader.ReadBits(5);
        return type == 31 ? 32 + (int)reader.ReadBits(6) : type;
    }

    private static int ReadRateIndex(ref H264Splice.BitReader reader)
    {
        var index = (int)reader.ReadBits(4);
        return index == 15 ? SampleRates.IndexOf((int)reader.ReadBits(24)) : index < SampleRates.Length ? index : -1;
    }

    /// <summary>复制 program_config_element 并加上元素类型；其中的字节对齐以各自所在数据的开头为准，末尾为整字节。</summary>
    private static byte[] CopyProgramConfiguration(ReadOnlySpan<byte> data, ref H264Splice.BitReader reader)
    {
        var buffer = new byte[data.Length + 2];
        var writer = new H264Splice.BitWriter(buffer);
        writer.WriteBits(5, 3);
        Copy(ref reader, ref writer, 4 + 2 + 4);
        Span<uint> counts = stackalloc uint[6];
        for (var index = 0; index < counts.Length; index++)
            counts[index] = Copy(ref reader, ref writer, index switch { 3 => 2, 4 => 3, _ => 4 });
        for (var index = 0; index < 3; index++)
            if (Copy(ref reader, ref writer, 1) != 0)
                Copy(ref reader, ref writer, index == 2 ? 3 : 4);
        // 前、侧、后声道与耦合声道各 5 位，低频与数据流各 4 位。
        for (var index = 0; index < counts.Length; index++)
            for (var element = 0; element < counts[index]; element++)
                Copy(ref reader, ref writer, index is 3 or 4 ? 4 : 5);
        reader.Skip(-reader.Position & 7);
        writer.WriteBits(0, -writer.Position & 7);
        for (var remaining = Copy(ref reader, ref writer, 8); remaining > 0; remaining--)
            Copy(ref reader, ref writer, 8);
        return buffer[..(writer.Position / 8)];
    }

    private static uint Copy(ref H264Splice.BitReader reader, ref H264Splice.BitWriter writer, int count)
    {
        var value = reader.ReadBits(count);
        writer.WriteBits(value, count);
        return value;
    }
}
