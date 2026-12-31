using System;
using System.Buffers.Binary;
using System.IO;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.TransportStream.Psi;
using TSCutter.FFmpeg.Media;
using TSCutter.FFmpeg.Media.Colors;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Transcoding;

/// <summary>
/// 显卡只编码画面，不生成杜比视界。来源的逐帧元数据（RPU）随解码出的画面传递，编码后写回对应的画面，内容不变；
/// 画面缩小时只改其中的有效画面范围。
/// </summary>
internal sealed unsafe class DolbyVisionRpuTransfer : IDisposable
{
    private const int NalType = 62;
    // 去掉防竞争字节后：首字节固定为 25，末尾是 4 字节校验和与结束字节 0x80。
    private const byte Prefix = 25;
    private const int TrailerBytes = 5;
    // 级别 5 的扩展块：长度 7（指数哥伦布码，7 位）、级别 8 位，之后是四个 13 位的边距。
    private const uint ActiveAreaHeader = 0b0001000_00000101;
    private const int ActiveAreaHeaderBits = 15;
    private const int EdgeBits = 13;

    private readonly int lengthSize;
    private readonly Packet unit = new();
    private readonly Packet expanded = new();
    private AVBSFContext* filter;

    /// <param name="lengthSize">来源包中 NAL 长度字段的字节数，使用起始码时为 0。</param>
    /// <param name="record">输出的配置记录。</param>
    public DolbyVisionRpuTransfer(int lengthSize, ReadOnlySpan<byte> record)
    {
        this.lengthSize = lengthSize;
        AVBSFContext* opened = null;
        FFmpegException.Check(FF.av_bsf_alloc(FF.av_bsf_get_by_name("dovi_rpu"), &opened));
        filter = opened;
        try
        {
            FFmpegException.Check(FF.av_opt_set(filter->priv_data, "compression", "none", 0));
            filter->par_in->codec_type = AVMediaType.AVMEDIA_TYPE_VIDEO;
            filter->par_in->codec_id = AVCodecID.AV_CODEC_ID_HEVC;
            WriteRecord(filter->par_in, record);
            FFmpegException.Check(FF.av_bsf_init(filter));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// 来源的元数据可能只写与前一个画面不同的部分，编码后画面的取舍和关键帧位置都会改变，不能再依赖前一个画面。
    /// 在解码之前按来源的顺序还原成完整的元数据；没有元数据或无法读取时返回原来的包。
    /// </summary>
    public AVPacket* Expand(AVPacket* source)
    {
        var data = new ReadOnlySpan<byte>(source->data, source->size);
        if (Find(data) is not { } found)
            return source;
        var original = data[found];
        unit.Unref();
        AVPacket* packet = unit;
        FFmpegException.Check(FF.av_new_packet(packet, original.Length + 4));
        var target = new Span<byte>(packet->data, packet->size);
        BinaryPrimitives.WriteInt32BigEndian(target, 1);
        original.CopyTo(target[4..]);
        if (FF.av_bsf_send_packet(filter, packet) < 0 || FF.av_bsf_receive_packet(filter, packet) < 0)
        {
            FF.av_bsf_flush(filter);
            return source;
        }
        var output = new ReadOnlySpan<byte>(packet->data, packet->size);
        var units = VideoBitstream.SplitNals(output, 0);
        if (units.Count != 1 || output[units[0]].SequenceEqual(original))
            return source;
        var full = output[units[0]];

        expanded.Unref();
        AVPacket* copy = expanded;
        var (start, end) = (found.Start.Value, found.End.Value);
        FFmpegException.Check(FF.av_new_packet(copy, data.Length - original.Length + full.Length));
        FFmpegException.Check(FF.av_packet_copy_props(copy, source));
        var result = new Span<byte>(copy->data, copy->size);
        data[..start].CopyTo(result);
        full.CopyTo(result[start..]);
        data[end..].CopyTo(result[(start + full.Length)..]);
        for (int index = 1, length = full.Length; index <= lengthSize; index++, length >>= 8)
            result[start - index] = (byte)length;
        return copy;
    }

    private Range? Find(ReadOnlySpan<byte> data)
    {
        Range? result = null;
        try
        {
            foreach (var range in VideoBitstream.EnumerateNals(data, lengthSize))
                if (VideoBitstream.NalType(data[range], true) == NalType)
                    result = range;
        }
        catch (InvalidDataException)
        {
            // 包已损坏，由解码器决定能否使用。
            return null;
        }
        return result;
    }

    /// <summary>画面附带的元数据，与码流中的写法相同；没有时为空。</summary>
    public static ReadOnlySpan<byte> Read(AVFrame* frame)
    {
        var side = FF.av_frame_get_side_data(frame, AVFrameSideDataType.AV_FRAME_DATA_DOVI_RPU_BUFFER);
        return side == null ? [] : new ReadOnlySpan<byte>(side->data, checked((int)side->size));
    }

    /// <summary>把元数据写在画面数据之后。</summary>
    public static void Append(AVPacket* packet, ReadOnlySpan<byte> rpu) =>
        VideoBitstream.Insert(packet, packet->size, [0, 0, 0, 1, NalType << 1, 1, .. rpu]);

    /// <summary>画面缩放后按比例调整画面附带的有效画面范围，见 <see cref="DolbyVisionMetadata.ScaleActiveArea"/>。</summary>
    public static void ScaleActiveArea(AVFrame* frame, double horizontal, double vertical)
    {
        var rpu = Read(frame);
        if (rpu.IsEmpty || DolbyVisionMetadata.ActiveArea(frame) is not { } edges || !edges.ContainsAnyExcept((ushort)0) ||
            ScaleActiveArea(rpu, edges, horizontal, vertical) is not { } scaled)
            return;
        FF.av_frame_remove_side_data(frame, AVFrameSideDataType.AV_FRAME_DATA_DOVI_RPU_BUFFER);
        var side = FF.av_frame_new_side_data(frame, AVFrameSideDataType.AV_FRAME_DATA_DOVI_RPU_BUFFER, (ulong)scaled.Length);
        if (side == null)
            throw new OutOfMemoryException();
        scaled.CopyTo(new Span<byte>(side->data, scaled.Length));
    }

    /// <param name="edges">元数据中原来的左、右、上、下边距，用来找到它们的位置。</param>
    /// <returns>校验和不符或找不到边距时返回 null。</returns>
    internal static byte[]? ScaleActiveArea(ReadOnlySpan<byte> rpu, ReadOnlySpan<ushort> edges, double horizontal, double vertical)
    {
        var data = new byte[rpu.Length];
        var size = H264Splice.Unescape(rpu, data);
        while (size > 0 && data[size - 1] == 0)
            size--;
        if (size <= TrailerBytes + 1 || data[0] != Prefix || data[size - 1] != 0x80)
            return null;
        var payload = data.AsSpan(1, size - 1 - TrailerBytes);
        var checksum = data.AsSpan(size - TrailerBytes, 4);
        if (TsPsiCrc.Compute(payload) != BinaryPrimitives.ReadUInt32BigEndian(checksum))
            return null;
        // 扩展块之前的内容长度不定，按已知的边距查找，67 位都相同才算找到。
        for (var start = 0; start + ActiveAreaHeaderBits + 4 * EdgeBits <= payload.Length * 8; start++)
        {
            if (ReadBits(payload, start, ActiveAreaHeaderBits) != ActiveAreaHeader)
                continue;
            var matched = true;
            for (var edge = 0; matched && edge < 4; edge++)
                matched = ReadBits(payload, start + ActiveAreaHeaderBits + edge * EdgeBits, EdgeBits) == edges[edge];
            if (!matched)
                continue;
            for (var edge = 0; edge < 4; edge++)
                WriteBits(payload, start + ActiveAreaHeaderBits + edge * EdgeBits, EdgeBits,
                    (uint)Math.Round(edges[edge] * (edge < 2 ? horizontal : vertical)));
            BinaryPrimitives.WriteUInt32BigEndian(checksum, TsPsiCrc.Compute(payload));
            var escaped = new byte[H264Splice.MaxEscapedLength(size)];
            return escaped[..H264Splice.Escape(data.AsSpan(0, size), escaped)];
        }
        return null;
    }

    private static uint ReadBits(ReadOnlySpan<byte> data, int start, int count)
    {
        var value = 0u;
        for (var index = start; index < start + count; index++)
            value = value << 1 | (uint)(data[index >> 3] >> (7 - (index & 7)) & 1);
        return value;
    }

    private static void WriteBits(Span<byte> data, int start, int count, uint value)
    {
        for (var index = start + count - 1; index >= start; index--, value >>= 1)
        {
            var mask = (byte)(0x80 >> (index & 7));
            data[index >> 3] = (byte)((value & 1) != 0 ? data[index >> 3] | mask : data[index >> 3] & ~mask);
        }
    }

    /// <summary>
    /// 输出的配置记录：配置与兼容编号沿用来源，来源没有记录时按 Profile 8 和传输特性得出；级别按输出的画面大小和帧率重新计算。
    /// </summary>
    public static byte[] CreateRecord(DolbyVisionRecord? source, AVColorTransferCharacteristic transfer, int width, int height, AVRational rate) =>
    [
        1, 0, source?.Profile ?? 8, Level(width, height, rate), 1, 0, 1,
        source?.Compatibility ?? (byte)(transfer == AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67 ? 4 : 1), 0
    ];

    public static void WriteRecord(AVCodecParameters* parameters, ReadOnlySpan<byte> record)
    {
        var side = FF.av_packet_side_data_new(&parameters->coded_side_data, &parameters->nb_coded_side_data,
            AVPacketSideDataType.AV_PKT_DATA_DOVI_CONF, (ulong)record.Length, 0);
        if (side == null)
            throw new OutOfMemoryException();
        record.CopyTo(new Span<byte>(side->data, record.Length));
    }

    // 各级别允许的每秒像素数与最大宽度；超出最高级别时仍写最高级别。
    private static byte Level(int width, int height, AVRational rate)
    {
        const long hd = 1280 * 720, fullHd = 1920 * 1080, ultraHd = 3840 * 2160, eightK = 7680 * 4320;
        ReadOnlySpan<(long Pixels, int Width)> levels =
        [
            (hd * 24, 1280), (hd * 30, 1280), (fullHd * 24, 1920), (fullHd * 30, 2560), (fullHd * 60, 3840), (ultraHd * 24, 3840),
            (ultraHd * 30, 3840), (ultraHd * 48, 3840), (ultraHd * 60, 3840), (ultraHd * 120, 3840), (ultraHd * 120, 7680),
            (eightK * 60, 7680), (eightK * 120, 7680)
        ];
        var pixels = (long)width * height * rate.num / rate.den;
        for (var index = 0; index < levels.Length; index++)
            if (pixels <= levels[index].Pixels && width <= levels[index].Width)
                return (byte)(index + 1);
        return (byte)levels.Length;
    }

    public void Dispose()
    {
        unit.Dispose();
        expanded.Dispose();
        if (filter == null)
            return;
        var raw = filter;
        FF.av_bsf_free(&raw);
        filter = null;
    }
}
