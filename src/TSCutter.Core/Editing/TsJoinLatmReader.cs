using System;

namespace TSCutter.Core.Editing;

// 拼接只需确定 LATM 帧边界、配置和时长，不解析 AAC 访问单元的内容。
internal sealed class TsJoinLatmReader
{
    private const int LoasHeaderLength = 3;
    private const int MaximumMuxLength = 0x1FFF;

    internal TsJoinLatmConfig? Configuration { get; private set; }

    // 只读传入数据开头的第一帧。若起始位置不对，不向后搜索同步字。
    internal bool TryRead(ReadOnlySpan<byte> payload, out TsJoinAudioFrame frame, out bool announcesConfig)
    {
        frame = default;
        announcesConfig = false;
        var mux = ReadMuxElement(payload);
        if (mux.IsEmpty)
            return false;

        var reader = new BitReader(mux, mux.Length * 8);
        if (reader.Read(1) == 1) // useSameStreamMux 为 1，沿用上一帧的配置。
        {
            if (Configuration is not { } known || !TryReadPayload(ref reader, out _))
                return false;
            frame = new(LoasHeaderLength + mux.Length, known.SampleRate, known.Samples);
            return true;
        }

        if (!TryReadStreamMuxConfig(ref reader, out var parameters))
            return false;
        var bitLength = reader.Position - 1;
        if (!TryReadPayload(ref reader, out _))
            return false;

        var bits = new byte[(bitLength + 7) / 8];
        CopyBits(mux, 1, bits, 0, bitLength);
        Configuration = new(bits, bitLength, parameters.SampleRate, parameters.Samples, parameters.ChannelConfiguration);
        frame = new(LoasHeaderLength + mux.Length, parameters.SampleRate, parameters.Samples);
        announcesConfig = true;
        return true;
    }

    internal static bool SameConfiguration(TsJoinLatmConfig? a, TsJoinLatmConfig? b)
    {
        // 接缝任一侧的配置未知时，无法确认沿用旧配置的帧能否直接复制。
        if (a is null || b is null || a.BitLength != b.BitLength || a.SampleRate != b.SampleRate ||
            a.Samples != b.Samples || a.ChannelConfiguration != b.ChannelConfiguration ||
            !HasConfigBits(a) || !HasConfigBits(b))
            return false;

        var wholeBytes = a.BitLength / 8;
        if (!a.Bits.AsSpan(0, wholeBytes).SequenceEqual(b.Bits.AsSpan(0, wholeBytes)))
            return false;
        var tailBits = a.BitLength % 8;
        return tailBits == 0 || ((a.Bits[wholeBytes] ^ b.Bits[wholeBytes]) >> (8 - tailBits)) == 0;
    }

    internal static byte[]? WithConfiguration(ReadOnlySpan<byte> loas, TsJoinLatmConfig config)
    {
        var mux = ReadMuxElement(loas);
        if (mux.IsEmpty || loas.Length != LoasHeaderLength + mux.Length || config is null || !HasConfigBits(config))
            return null;

        var configReader = new BitReader(config.Bits, config.BitLength);
        if (!TryReadStreamMuxConfig(ref configReader, out var parameters) || configReader.Remaining != 0 ||
            parameters != (config.SampleRate, config.Samples, config.ChannelConfiguration))
            return null;

        var reader = new BitReader(mux, mux.Length * 8);
        if (reader.Read(1) != 1 || !TryReadPayload(ref reader, out var payloadEnd))
            return null;

        var muxLength = (config.BitLength + payloadEnd + 7) / 8;
        if (muxLength > MaximumMuxLength)
            return null;
        var result = new byte[LoasHeaderLength + muxLength];
        result[0] = 0x56;
        result[1] = (byte)(0xE0 | (muxLength >> 8));
        result[2] = (byte)(muxLength & 0xFF);
        var resultMux = result.AsSpan(LoasHeaderLength);
        // useSameStreamMux 和末尾的对齐位保持为 0。插入配置后，原样复制长度字段和 AAC 数据。
        CopyBits(config.Bits, 0, resultMux, 1, config.BitLength);
        CopyBits(mux, 1, resultMux, 1 + config.BitLength, payloadEnd - 1);
        return result;
    }

    private static ReadOnlySpan<byte> ReadMuxElement(ReadOnlySpan<byte> loas)
    {
        if (loas.Length < LoasHeaderLength || loas[0] != 0x56 || (loas[1] & 0xE0) != 0xE0)
            return [];
        var length = ((loas[1] & 0x1F) << 8) | loas[2];
        return length != 0 && length <= loas.Length - LoasHeaderLength ? loas.Slice(LoasHeaderLength, length) : [];
    }

    private static bool TryReadStreamMuxConfig(ref BitReader reader,
        out (int SampleRate, int Samples, int ChannelConfiguration) parameters)
    {
        parameters = default;
        // 仅支持 LATM 版本 0 且各流时序相同。子帧、节目和层各限一个，对应的三个计数字段均为 0。
        if (reader.Read(1) != 0 || reader.Read(1) != 1 || reader.Read(6) != 0 ||
            reader.Read(4) != 0 || reader.Read(3) != 0)
            return false;

        if (reader.Read(5) != 2) // 仅支持音频对象类型为 AAC-LC 的配置。
            return false;
        var sampleRate = ReadSampleRate(ref reader);
        var channelConfiguration = reader.Read(4);
        if (sampleRate <= 0 || channelConfiguration is < 1 or > 7) // 不支持通过 PCE 指定声道或使用扩展声道布局。
            return false;

        var frameLengthFlag = reader.Read(1);
        if (frameLengthFlag < 0 || reader.Read(1) != 0 || reader.Read(1) != 0) // 要求核心编码器依赖标志和扩展标志均为 0。
            return false;

        // 只接受 frameLengthType 为 0 的变长帧。跳过 8 位缓冲区满度，不接受附加数据或 CRC。
        if (reader.Read(3) != 0 || reader.Read(8) < 0 || reader.Read(1) != 0 || reader.Read(1) != 0)
            return false;

        parameters = (sampleRate, frameLengthFlag == 0 ? 1024 : 960, channelConfiguration);
        return true;
    }

    private static int ReadSampleRate(ref BitReader reader)
    {
        ReadOnlySpan<int> sampleRates = [96_000, 88_200, 64_000, 48_000, 44_100, 32_000, 24_000,
            22_050, 16_000, 12_000, 11_025, 8_000, 7_350];
        var index = reader.Read(4);
        if (index == 15)
            return reader.Read(24);
        return index >= 0 && index < sampleRates.Length ? sampleRates[index] : -1;
    }

    private static bool TryReadPayload(ref BitReader reader, out int payloadEnd)
    {
        payloadEnd = 0;
        var payloadBytes = 0;
        int part;
        do
        {
            part = reader.Read(8);
            if (part < 0)
                return false;
            payloadBytes += part;
        } while (part == 255);

        if (payloadBytes == 0 || !reader.TrySkip(payloadBytes * 8) || reader.Remaining > 7)
            return false;
        payloadEnd = reader.Position;
        return reader.Read(reader.Remaining) == 0; // 帧尾只能有为字节对齐而填充的零。
    }

    private static bool HasConfigBits(TsJoinLatmConfig config) =>
        config.BitLength > 0 && (config.BitLength - 1) / 8 < config.Bits.AsSpan().Length;

    private static int ReadBit(ReadOnlySpan<byte> data, int offset) => (data[offset / 8] >> (7 - offset % 8)) & 1;

    private static void CopyBits(ReadOnlySpan<byte> source, int sourceOffset, Span<byte> target, int targetOffset,
        int count)
    {
        for (var i = 0; i < count; i++, sourceOffset++, targetOffset++)
            target[targetOffset / 8] |= (byte)(ReadBit(source, sourceOffset) << (7 - targetOffset % 8));
    }

    private ref struct BitReader(ReadOnlySpan<byte> data, int bitLength)
    {
        private readonly ReadOnlySpan<byte> data = data;
        public int Position { get; private set; }
        public int Remaining => bitLength - Position;

        // 这里的字段最长为 24 位。剩余位数不足时返回 -1，不移动读取位置。
        public int Read(int count)
        {
            if (count < 0 || count > Remaining)
                return -1;
            var value = 0;
            var end = Position + count;
            for (; Position < end; Position++)
                value = (value << 1) | ReadBit(data, Position);
            return value;
        }

        public bool TrySkip(int count)
        {
            if (count < 0 || count > Remaining)
                return false;
            Position += count;
            return true;
        }
    }
}
