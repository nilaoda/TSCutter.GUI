using System.Buffers.Binary;
using System.Text;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.GUI.Tests.FFmpeg;

/// <summary>
/// 把 MP4 的 H.264、HEVC、AV1 视频与 AAC 音频原样写成 FLV。与录播文件一样不写元数据，时长只能从末尾标签得到。
/// </summary>
internal static class FlvTestFile
{
    /// <param name="offsets">把内容按顺序重复写入，每一遍的时间加上这个毫秒数：<c>[0, 0]</c> 是时间戳重新开始的录像。</param>
    /// <param name="videoCodec">改写视频标签中的编码编号，用于模拟旧编码。</param>
    /// <param name="audioLag">声音在文件中比同时刻的画面晚写入的毫秒数，时间戳不变。</param>
    /// <param name="append">接在已有文件之后写入，用于模拟中途更换参数的录像。</param>
    public static unsafe void Write(string source, string target, IReadOnlyList<long>? offsets = null, int? videoCodec = null,
        long audioLag = 0, bool append = false)
    {
        using var input = FormatContext.OpenInputUrl(source);
        input.LoadStreamInfo();
        AVStream* video = input.GetVideoStream();
        AVStream* audio = null;
        foreach (var stream in input.Streams)
            if (stream.Codecpar?.CodecId == AVCodecID.AV_CODEC_ID_AAC)
                audio = stream;
        var fourCc = video->codecpar->codec_id switch
        {
            AVCodecID.AV_CODEC_ID_HEVC => "hvc1",
            AVCodecID.AV_CODEC_ID_AV1 => "av01",
            _ => null
        };
        // 视频有重排序时，MP4 的首个解码时间早于 0：整体后移，保证 FLV 的时间不为负。
        const int Shift = 200;
        var tags = new List<(byte Type, long Time, byte[] Data)>();
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* raw = packet;
            if (raw->stream_index == video->index)
            {
                var dts = Milliseconds(raw->dts, video);
                tags.Add((9, dts, [.. VideoHeader((raw->flags & 1) != 0, 1, Milliseconds(raw->pts, video) - dts),
                    .. new ReadOnlySpan<byte>(raw->data, raw->size)]));
            }
            else if (audio != null && raw->stream_index == audio->index)
                tags.Add((8, Milliseconds(raw->dts, audio), [0xAF, 1, .. new ReadOnlySpan<byte>(raw->data, raw->size)]));
        }

        if (audioLag != 0)
            tags = tags.OrderBy(tag => tag.Time + (tag.Type == 8 ? audioLag : 0)).ToList();
        using var output = new FileStream(target, append ? FileMode.Append : FileMode.Create);
        if (!append)
            output.Write([(byte)'F', (byte)'L', (byte)'V', 1, (byte)(audio == null ? 1 : 5), 0, 0, 0, 9, 0, 0, 0, 0]);
        foreach (var offset in offsets ?? [0])
        {
            if (fourCc is not null)
                WriteTag(9, offset, ColorInfo());
            // 每次重连都会重新发送编码配置，结束时写序列结束标记。
            WriteTag(9, offset, [.. VideoHeader(true, 0, 0), .. new ReadOnlySpan<byte>(video->codecpar->extradata, video->codecpar->extradata_size)]);
            if (audio != null)
                WriteTag(8, offset, [0xAF, 0, .. new ReadOnlySpan<byte>(audio->codecpar->extradata, audio->codecpar->extradata_size)]);
            foreach (var (type, time, data) in tags)
                WriteTag(type, time + offset, data);
            WriteTag(9, tags[^1].Time + offset, VideoHeader(true, 2, 0));
        }

        static long Milliseconds(long value, AVStream* stream) =>
            (long)Math.Round(value * 1000.0 * stream->time_base.num / stream->time_base.den) + Shift;

        byte[] VideoHeader(bool key, byte type, long offset)
        {
            byte[] composition = [(byte)(offset >> 16), (byte)(offset >> 8), (byte)offset];
            if (fourCc is null)
                return [(byte)((key ? 0x10 : 0x20) | (videoCodec ?? 7)), type, .. composition];
            // 扩展头：最高位为 1，低 4 位是包类型；HEVC 的画面数据带显示时间偏移，AV1 没有。
            return [(byte)(0x80 | (key ? 0x10 : 0x20) | type), .. Encoding.ASCII.GetBytes(fourCc),
                .. type == 1 && fourCc == "hvc1" ? composition : []];
        }

        // 颜色信息：来源标明了矩阵时写出，否则 colorConfig 为空。
        byte[] ColorInfo()
        {
            var matrix = new byte[8];
            BinaryPrimitives.WriteDoubleBigEndian(matrix, (double)video->codecpar->color_space);
            byte[] known = video->codecpar->color_space == AVColorSpace.AVCOL_SPC_UNSPECIFIED ? []
                : [0, 18, .. "matrixCoefficients"u8, 0, .. matrix];
            return [0xD4, .. Encoding.ASCII.GetBytes(fourCc!), 2, 0, 9, .. "colorInfo"u8,
                3, 0, 11, .. "colorConfig"u8, 3, .. known, 0, 0, 9, 0, 0, 9];
        }

        void WriteTag(byte type, long time, ReadOnlySpan<byte> data)
        {
            Span<byte> header = stackalloc byte[11];
            BinaryPrimitives.WriteInt32BigEndian(header, data.Length);
            header[0] = type;
            BinaryPrimitives.WriteInt32BigEndian(header[4..], (int)(time << 8));
            header[7] = (byte)(time >> 24);
            output.Write(header);
            output.Write(data);
            BinaryPrimitives.WriteInt32BigEndian(header, data.Length + 11);
            output.Write(header[..4]);
        }
    }
}
