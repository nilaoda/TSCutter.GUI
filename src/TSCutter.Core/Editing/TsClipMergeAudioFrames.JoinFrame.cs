using System;
using System.Buffers.Binary;

namespace TSCutter.Core.Editing;

public sealed partial class TsClipMergeAudioFrames
{
    private static readonly int[][] MpegBitrates =
    [
        [0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448], // MPEG-1 第 I 层码率（kb/s）
        [0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384],    // MPEG-1 第 II 层码率（kb/s）
        [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320],     // MPEG-1 第 III 层码率（kb/s）
        [0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256],    // MPEG-2/2.5 第 I 层码率（kb/s）
        [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160]          // MPEG-2/2.5 第 II、III 层码率（kb/s）
    ];

    // 只读取从当前字节开始的完整帧，不向后搜索同步字。调用方累计采样数后再换算为 90 kHz 时钟计数。
    internal static bool TryReadJoinFrame(TsJoinAudioFormat format, ReadOnlySpan<byte> data, out TsJoinAudioFrame frame)
    {
        frame = default;
        return format switch
        {
            TsJoinAudioFormat.Ac3 => TryReadJoinDolbyFrame(data, enhanced: false, out frame),
            TsJoinAudioFormat.Eac3 => TryReadJoinDolbyFrame(data, enhanced: true, out frame),
            TsJoinAudioFormat.Mp2 => TryReadJoinMp2Frame(data, out frame),
            TsJoinAudioFormat.Adts => TryReadJoinAdtsFrame(data, out frame),
            _ => false
        };
    }

    private static bool TryReadJoinDolbyFrame(ReadOnlySpan<byte> data, bool enhanced, out TsJoinAudioFrame frame)
    {
        frame = default;
        if (!TryFrame(data, out var length, out _))
            return false;
        var bsid = data[5] >> 3;
        if ((bsid > 10) != enhanced)
            return false;

        var (samples, sampleRate) = DolbyFrameTiming(data);
        if (!enhanced)
        {
            frame = new(length, sampleRate, samples);
            return true;
        }

        var streamType = data[2] >> 6;
        if (!HasJoinEac3HeaderRoom(data[..length], streamType, samples / 256))
            return false;
        frame = new(length, sampleRate, samples, streamType, (data[2] >> 3) & 7);
        return true;
    }

    private static bool HasJoinEac3HeaderRoom(ReadOnlySpan<byte> frame, int streamType, int blocks)
    {
        // 为帧尾的 auxdatae、encinfo 和 crc2 留出 18 位，再检查能否容纳基本码流信息（BSI）和依赖子流的可选声道映射。
        var bitLimit = frame.Length * 8 - 18;
        var bitOffset = 51; // 从同步字到第一个 compre 的总位数。
        if ((frame[6] & 0x20) != 0)
            bitOffset += 8;
        if (((frame[4] >> 1) & 7) == 0) // acmod 为 0，表示两个独立的单声道。
        {
            bitOffset += 5; // 第二个声道的对白归一化参数 dialnorm2
            if (bitOffset >= bitLimit)
                return false;
            var hasCompression = (frame[bitOffset / 8] & (0x80 >> (bitOffset & 7))) != 0;
            bitOffset += hasCompression ? 9 : 1; // 压缩增益标志 compr2e 和可选的增益值 compr2
        }
        if (streamType == 1)
        {
            if (bitOffset >= bitLimit)
                return false;
            var hasChannelMap = (frame[bitOffset / 8] & (0x80 >> (bitOffset & 7))) != 0;
            bitOffset += hasChannelMap ? 17 : 1; // 声道映射标志 chanmape 和可选的映射表 chanmap
        }

        var remainingBsiBits = 3; // mixmdate、infomdate、addbsie，至少各占一位。
        if (streamType == 0 && blocks != 6)
            remainingBsiBits++; // 独立子流的转换同步标志 convsync
        else if (streamType == 2)
            remainingBsiBits += blocks == 6 ? 6 : 1; // 六个音频块时为 frmsizecod 预留 6 位，否则至少为 blkid 预留 1 位。
        return bitOffset + remainingBsiBits <= bitLimit;
    }

    internal static bool TryReadJoinAdtsFrame(ReadOnlySpan<byte> data, out TsJoinAudioFrame frame,
        bool requireChannelConfiguration = true)
    {
        frame = default;
        const int fixedHeaderLength = 7;
        if (!TryAdtsHeader(data, out var length, out var samples, out var sampleRate))
            return false;
        var channelConfiguration = ((data[2] & 1) << 2) | (data[3] >> 6);
        // 声道配置为 0 时可能沿用此前的 PCE，仅凭 ADTS 头无法确认剪切后能否独立解码。
        if (requireChannelConfiguration && channelConfiguration == 0)
            return false;

        var blocks = samples / 1024;
        var hasCrc = (data[1] & 1) == 0;
        // 启用 CRC 时，头部含后续各数据块的位置和一个 CRC。若有多个数据块，每块末尾还各有两字节 CRC。
        var headerLength = fixedHeaderLength + (hasCrc ? 2 * blocks : 0);
        var minimumBlockLength = hasCrc && blocks > 1 ? 3 : 1;
        var payloadLength = length - headerLength;
        if (length > data.Length || payloadLength < blocks * minimumBlockLength)
            return false;
        if (hasCrc && blocks > 1)
        {
            var previousPosition = 0;
            for (var i = 0; i < blocks - 1; i++)
            {
                // 位置相对于首个 raw_data_block，块长包含其尾部的 CRC。
                var position = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(fixedHeaderLength + 2 * i, 2));
                if (position - previousPosition < minimumBlockLength || payloadLength - position < minimumBlockLength)
                    return false;
                previousPosition = position;
            }
        }
        frame = new(length, sampleRate, samples);
        return true;
    }

    /// <summary>只读 ADTS 帧头，不要求帧完整；帧长包含帧头。</summary>
    private static bool TryAdtsHeader(ReadOnlySpan<byte> data, out int length, out int samples, out int sampleRate)
    {
        length = samples = sampleRate = 0;
        if (data.Length < 7 || data[0] != 0xFF || (data[1] & 0xF6) != 0xF0)
            return false;
        ReadOnlySpan<int> sampleRates = [96_000, 88_200, 64_000, 48_000, 44_100, 32_000, 24_000,
            22_050, 16_000, 12_000, 11_025, 8_000, 7_350];
        var rateIndex = (data[2] >> 2) & 15;
        if (rateIndex >= sampleRates.Length)
            return false;
        length = ((data[3] & 3) << 11) | (data[4] << 3) | (data[5] >> 5);
        samples = ((data[6] & 3) + 1) * 1024;
        sampleRate = sampleRates[rateIndex];
        return length > 7;
    }

    private static bool TryReadJoinMp2Frame(ReadOnlySpan<byte> data, out TsJoinAudioFrame frame)
    {
        frame = default;
        var length = ReadMpegAudioFrameLength(data, out var sampleRate, out var layerCode);
        if (length == 0 || layerCode != 2 || length > data.Length || (data[3] & 3) == 2) // 强调方式字段 emphasis 的值 2 为保留值。
            return false;
        if ((data[1] & 0x18) == 0x18) // MPEG-1 Layer II 限制码率与声道模式的组合。
        {
            var bitrateIndex = data[2] >> 4;
            var mono = data[3] >> 6 == 3;
            if (mono ? bitrateIndex >= 11 : bitrateIndex is 1 or 2 or 3 or 5)
                return false;
        }
        frame = new(length, sampleRate, 1152);
        return true;
    }

    // 和解码时的 HeaderFrameSplitter 共用帧长计算规则。这里只读帧头，调用方另行检查帧是否完整及格式是否符合要求。
    internal static int ReadMpegAudioFrameLength(ReadOnlySpan<byte> data, out int sampleRate, out int layerCode)
    {
        sampleRate = layerCode = 0;
        if (data.Length < 4 || data[0] != 0xFF || (data[1] & 0xE0) != 0xE0)
            return 0;
        var version = (data[1] >> 3) & 3; // 版本号：3 为 MPEG-1，2 为 MPEG-2，0 为 MPEG-2.5。
        var layer = (data[1] >> 1) & 3;   // 层编号：3 为第 I 层，2 为第 II 层，1 为第 III 层。
        var bitrateIndex = data[2] >> 4;
        var rateIndex = (data[2] >> 2) & 3;
        var padding = (data[2] >> 1) & 1;
        if (version == 1 || layer == 0 || bitrateIndex is 0 or 15 || rateIndex == 3)
            return 0;

        ReadOnlySpan<int> rates = [44_100, 48_000, 32_000];
        sampleRate = rates[rateIndex] / (version == 3 ? 1 : version == 2 ? 2 : 4);
        layerCode = layer;
        var table = version == 3 ? 3 - layer : layer == 3 ? 3 : 4;
        var bitrate = MpegBitrates[table][bitrateIndex] * 1_000;
        return layer switch
        {
            3 => (12 * bitrate / sampleRate + padding) * 4,
            2 => 144 * bitrate / sampleRate + padding,
            _ => (version == 3 ? 144 : 72) * bitrate / sampleRate + padding
        };
    }
}
