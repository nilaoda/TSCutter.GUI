using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Psi;
using TSCutter.FFmpeg.Media;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Muxing;

/// <summary>
/// 把 MP4、MKV 等来源的音视频包封装为单节目 TS（188 字节包）：生成 PAT、PMT 与 SDT，各轨按解码时间交织为 PES，视频轨携带 PCR。
/// <list type="bullet">
/// <item>PCR 比解码时间提前 <see cref="BufferDelay"/>，数据在解码之前到达；PTS/DTS 为此整体后移，使 PCR 从正值开始。</item>
/// <item>节目表至少每 0.1 秒重复一次，并写在每个视频关键帧之前；PCR 间隔不超过 0.1 秒，低帧率或长静止画面处补只含 PCR 的包。</item>
/// <item>杜比视界的配置与 HDR Vivid 的标识只在 PMT 中声明，按流参数与码流中的元数据写入描述符。</item>
/// <item>视频须已是起始码格式；没有访问单元分隔符时补上。AAC 原始帧加 ADTS 头，Opus 加控制头。</item>
/// </list>
/// 最终字节经 <see cref="AVFormatContext.pb"/> 顺序写出；<see cref="AVFormatContext"/> 只提供轨道参数、元数据与输出位置。
/// </summary>
internal sealed unsafe class TransportStreamMuxer
{
    // 0.7 秒与常见广播素材的提前量相当。
    private const long BufferDelay = 63_000;
    private const long TableInterval = 9_000;
    private const long ServiceInterval = 45_000;
    private const long PcrInterval = 1_800;
    private const long PcrFillStep = 3_600;
    private const long MaximumPcrGap = 8_100;
    // 某一轨迟迟没有数据时，其余轨道最多缓存的时长。
    private const long MaximumInterleave = 900_000;
    private const int ProgramNumber = 1;
    private const int PmtPid = 0x1000;
    private const int FirstPid = 0x100;
    private const int SdtPid = 0x11;

    private readonly record struct AccessUnit(byte[] Pes, long Pts, long Dts, bool Key);

    private sealed class Track(int pid, AVCodecID codec, bool video)
    {
        public int Pid { get; } = pid;
        public AVCodecID Codec { get; } = codec;
        public bool Video { get; } = video;
        public Queue<AccessUnit> Queue { get; } = new();
        public long LastDts { get; set; } = long.MinValue;
        public AacConfiguration? Aac { get; set; }
        public HdrMetadataProbe? Hdr { get; init; }
    }

    private readonly AVFormatContext* output;
    private readonly Track[] tracks;
    private readonly int[] continuity = Enumerable.Repeat(-1, 8192).ToArray();
    private readonly TsPacketLayout layout = TsPacketLayout.FromPacketOffset(TsPacket.Size, 0);
    private readonly byte[] buffer = new byte[TsPacket.Size * 348];
    private readonly Track clockTrack;
    private int buffered;
    private bool started;
    private IReadOnlyList<(int Pid, byte[] Data)> programTables = [];
    private IReadOnlyList<(int Pid, byte[] Data)> serviceTables = [];
    private long shift;
    private long lastPcr = long.MinValue;
    private long lastTables = long.MinValue;
    private long lastService = long.MinValue;

    /// <summary>建立封装器并把各输出轨道的时基设为 90 kHz；此后写入的包使用该时基。</summary>
    public TransportStreamMuxer(AVFormatContext* output)
    {
        this.output = output;
        tracks = new Track[output->nb_streams];
        for (var index = 0; index < tracks.Length; index++)
        {
            var stream = output->streams[index];
            var parameters = stream->codecpar;
            if (!Supports(parameters))
                throw new InvalidDataException($"TS stream type for {parameters->codec_id}");
            stream->time_base = new AVRational { num = 1, den = 90000 };
            var video = parameters->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO;
            tracks[index] = new Track(FirstPid + index, parameters->codec_id, video)
            {
                Aac = parameters->codec_id == AVCodecID.AV_CODEC_ID_AAC ? AacConfiguration.Parse(Extradata(parameters)) : null,
                Hdr = video && HdrMetadataProbe.Supports(parameters->codec_id) ? new HdrMetadataProbe(parameters->codec_id) : null
            };
        }
        if (tracks.Length == 0)
            throw new InvalidDataException("TS without streams");
        clockTrack = tracks.FirstOrDefault(track => track.Video) ?? tracks[0];
    }

    /// <summary>该轨道能否封装为 TS：有对应的流类型，且编码配置能用 TS 中的帧头表示。</summary>
    public static bool Supports(AVCodecParameters* parameters)
    {
        if (StreamType(parameters) is null)
            return false;
        return parameters->codec_id switch
        {
            // 没有配置记录时，码流本身须带 ADTS 头，写出时检查。
            AVCodecID.AV_CODEC_ID_AAC => parameters->extradata_size == 0
                ? parameters->profile is not (22 or 38 or 41) : AacConfiguration.Parse(Extradata(parameters)) is not null,
            AVCodecID.AV_CODEC_ID_OPUS => OpusChannels(parameters) is not null,
            // 单独存放的杜比视界增强层依赖另一条轨道，不能单独声明。
            _ => DolbyVision(parameters) is not { } record || record[6] != 0
        };
    }

    private static byte? StreamType(AVCodecParameters* parameters) => parameters->codec_id switch
    {
        AVCodecID.AV_CODEC_ID_MPEG1VIDEO => TsStreamTypes.Mpeg1Video,
        AVCodecID.AV_CODEC_ID_MPEG2VIDEO => TsStreamTypes.Mpeg2Video,
        AVCodecID.AV_CODEC_ID_MPEG4 => TsStreamTypes.Mpeg4Video,
        AVCodecID.AV_CODEC_ID_H264 => TsStreamTypes.H264,
        AVCodecID.AV_CODEC_ID_HEVC => TsStreamTypes.Hevc,
        AVCodecID.AV_CODEC_ID_CAVS => TsStreamTypes.Cavs,
        AVCodecID.AV_CODEC_ID_AVS2 => TsStreamTypes.Avs2,
        AVCodecID.AV_CODEC_ID_AVS3 => TsStreamTypes.Avs3,
        // 低于 32 kHz 的采样率只在 MPEG-2 音频中定义。
        AVCodecID.AV_CODEC_ID_MP1 or AVCodecID.AV_CODEC_ID_MP2 or AVCodecID.AV_CODEC_ID_MP3 =>
            parameters->sample_rate is > 0 and < 32000 ? TsStreamTypes.Mpeg2Audio : TsStreamTypes.Mpeg1Audio,
        AVCodecID.AV_CODEC_ID_AAC => TsStreamTypes.Aac,
        AVCodecID.AV_CODEC_ID_AC3 => TsStreamTypes.Ac3,
        AVCodecID.AV_CODEC_ID_EAC3 => TsStreamTypes.Eac3Atsc,
        AVCodecID.AV_CODEC_ID_DTS => TsStreamTypes.Dts,
        AVCodecID.AV_CODEC_ID_TRUEHD => TsStreamTypes.TrueHd,
        AVCodecID.AV_CODEC_ID_OPUS => TsStreamTypes.PrivateData,
        // AV3A 的编码编号随运行库而定，参数可靠时才写出。
        _ => new CodecParameters(parameters) is { IsAv3a: true, HasReliableCodecParameters: true } ? TsStreamTypes.Av3a : null
    };

    private static ReadOnlySpan<byte> Extradata(AVCodecParameters* parameters) =>
        new(parameters->extradata, parameters->extradata_size);

    /// <summary>接管一个包（时间戳为 90 kHz）；各轨都有数据后按解码时间写出。</summary>
    public void Write(AVPacket* packet)
    {
        try
        {
            var track = tracks[packet->stream_index];
            if (packet->size <= 0)
                return;
            if (packet->pts == FF.AV_NOPTS_VALUE || packet->dts == FF.AV_NOPTS_VALUE)
                throw new InvalidDataException($"#{packet->stream_index}: missing timestamp");
            var data = new ReadOnlySpan<byte>(packet->data, packet->size);
            if (!started)
                track.Hdr?.ReadPacket(data);
            track.LastDts = packet->dts;
            track.Queue.Enqueue(CreateAccessUnit(track, packet, data));
        }
        finally { FF.av_packet_unref(packet); }
        Interleave(flush: false);
    }

    public void Complete()
    {
        Interleave(flush: true);
        if (!started)
            Start();
        Flush();
        FF.avio_flush(output->pb);
        FFmpegException.Check(output->pb->error);
    }

    private void Interleave(bool flush)
    {
        while (true)
        {
            Track? next = null;
            var waiting = false;
            var latest = long.MinValue;
            foreach (var track in tracks)
            {
                latest = Math.Max(latest, track.LastDts);
                if (!track.Queue.TryPeek(out var head))
                    waiting = true;
                else if (next is null || head.Dts < next.Queue.Peek().Dts)
                    next = track;
            }
            if (next is null || waiting && !flush && latest - next.Queue.Peek().Dts < MaximumInterleave)
                return;
            if (!started)
                Start();
            WriteAccessUnit(next, next.Queue.Dequeue());
        }
    }

    private void Start()
    {
        started = true;
        // 带 B 帧的视频从负的解码时间开始，整体移到零点之后。
        var first = tracks.Where(track => track.Queue.Count > 0).Select(track => track.Queue.Peek().Dts).DefaultIfEmpty(0).Min();
        shift = 2 * BufferDelay - Math.Min(first, 0);
        var streams = new List<TsPsiSectionBuilder.PmtStream>();
        for (var index = 0; index < tracks.Length; index++)
            streams.Add(new TsPsiSectionBuilder.PmtStream(tracks[index].Pid, new TsStreamDefinition
            {
                StreamType = StreamType(output->streams[index]->codecpar)!.Value,
                Descriptors = Descriptors(tracks[index], output->streams[index])
            }));
        programTables =
        [
            (0, TsPsiSectionBuilder.BuildPat(1, 0, [new TsPsiSectionBuilder.PatProgram(ProgramNumber, PmtPid)])),
            (PmtPid, TsPsiSectionBuilder.BuildPmt(ProgramNumber, 0, clockTrack.Pid, [], streams))
        ];
        if (ServiceDescriptor() is { } descriptor)
            serviceTables = [(SdtPid, TsPsiSectionBuilder.BuildSdt(1, 0, 1,
                [new TsPsiSectionBuilder.SdtService(ProgramNumber, descriptor, false, false, 4, false)]))];
    }

    // ---------------- 描述符 ----------------

    private static byte[] Descriptors(Track track, AVStream* stream)
    {
        var result = new List<byte>();
        var parameters = stream->codecpar;
        switch (track.Codec)
        {
            case AVCodecID.AV_CODEC_ID_HEVC or AVCodecID.AV_CODEC_ID_H264:
                var dolby = DolbyVision(parameters);
                var vivid = track.Hdr?.VividVersion;
                if (dolby is not null)
                    result.AddRange(DolbyVisionDescriptors(dolby));
                if (vivid is not null)
                    result.AddRange(VividDescriptors(vivid.Value));
                if (track.Codec == AVCodecID.AV_CODEC_ID_HEVC && result.Count == 0)
                    result.AddRange(Registration("HEVC"u8));
                break;
            case AVCodecID.AV_CODEC_ID_CAVS or AVCodecID.AV_CODEC_ID_AVS2 or AVCodecID.AV_CODEC_ID_AVS3:
                result.AddRange(Registration("AVSV"u8));
                if (track.Hdr?.VividVersion is { } version)
                    result.AddRange(VividDescriptors(version));
                break;
            case AVCodecID.AV_CODEC_ID_AC3:
                result.AddRange(Registration("AC-3"u8));
                break;
            case AVCodecID.AV_CODEC_ID_EAC3:
                result.AddRange(Registration("EAC3"u8));
                break;
            case AVCodecID.AV_CODEC_ID_OPUS:
                result.AddRange(Registration("Opus"u8));
                result.AddRange([0x7F, 2, 0x80, OpusChannels(parameters)!.Value]);
                break;
        }
        if (StreamType(parameters) == TsStreamTypes.Av3a)
            result.AddRange(Registration("AVSA"u8));
        if (!track.Video)
            result.AddRange(LanguageDescriptor(stream));
        return [.. result];
    }

    private static byte[] Registration(ReadOnlySpan<byte> identifier) => [0x05, 4, .. identifier];

    /// <summary>
    /// 杜比视界的注册描述符与 DOVI_video_stream_descriptor：版本、profile、level、RPU/增强层/基础层标志、
    /// 基础层兼容编号与元数据压缩方式，内容与 MP4 的配置记录相同。
    /// </summary>
    private static byte[] DolbyVisionDescriptors(byte[] record)
    {
        var flags = (record[2] & 0x7F) << 9 | (record[3] & 0x3F) << 3 |
                    (record[4] != 0 ? 4 : 0) | (record[5] != 0 ? 2 : 0) | (record[6] != 0 ? 1 : 0);
        return [.. Registration("DOVI"u8), 0xB0, 5, record[0], record[1], (byte)(flags >> 8), (byte)flags,
            (byte)(record[7] << 4 | (record[8] & 3) << 2 | 3)];
    }

    /// <summary>流参数中的杜比视界配置，各字段一个字节：版本主/次、profile、level、RPU、增强层、基础层、兼容编号、压缩方式。</summary>
    private static byte[]? DolbyVision(AVCodecParameters* parameters)
    {
        for (var index = 0; parameters->coded_side_data != null && index < parameters->nb_coded_side_data; index++)
        {
            var side = parameters->coded_side_data[index];
            if (side.type != AVPacketSideDataType.AV_PKT_DATA_DOVI_CONF || side.data == null || side.size < 8)
                continue;
            var record = new byte[9];
            new ReadOnlySpan<byte>(side.data, (int)Math.Min(side.size, 9)).CopyTo(record);
            return record;
        }
        return null;
    }

    /// <summary>HDR Vivid 的注册描述符与 cuva_video_stream_descriptor：版本位图，以及元数据使用的 T.35 提供方编号 4、面向编号 5。</summary>
    private static byte[] VividDescriptors(byte version)
    {
        var map = 1 << (version - 1);
        return [.. Registration("cuvv"u8), 0xF3, 10, .. "cuvv"u8, (byte)(map >> 8), (byte)map, 0, 4, 0, 5];
    }

    private static byte[] LanguageDescriptor(AVStream* stream)
    {
        // 1 纯净效果声，2 听力障碍，3 视障解说。
        var type = (stream->disposition & 0x200) != 0 ? 1 : (stream->disposition & 0x80) != 0 ? 2 : (stream->disposition & 0x100) != 0 ? 3 : 0;
        var languages = (new NativeMetadata(stream->metadata).TryGetValue("language", out var value) ? value : "").Split(',')
            .Where(language => language.Length == 3 && language.All(char.IsAsciiLetter) && language != "und").Take(8).ToList();
        if (languages.Count == 0 && type != 0)
            languages.Add("und");
        if (languages.Count == 0)
            return [];
        return [0x0A, (byte)(languages.Count * 4), .. languages.SelectMany(language => (byte[])[.. Encoding.ASCII.GetBytes(language), (byte)type])];
    }

    /// <summary>节目名称取自文件标题；没有标题时不写服务描述表。</summary>
    private byte[]? ServiceDescriptor()
    {
        var metadata = new NativeMetadata(output->metadata);
        if (!metadata.TryGetValue("service_name", out var name) && !metadata.TryGetValue("title", out name) || string.IsNullOrWhiteSpace(name))
            return null;
        var encoded = name.All(character => character is >= ' ' and <= '~') ? Encoding.ASCII.GetBytes(name) : TsDvbTextCodec.Encode(name);
        return [0x48, (byte)(encoded.Length + 3), 1, 0, (byte)encoded.Length, .. encoded];
    }

    // ---------------- PES ----------------

    private AccessUnit CreateAccessUnit(Track track, AVPacket* packet, ReadOnlySpan<byte> data)
    {
        var key = track.Video && (packet->flags & 1) != 0;
        byte[] prefix = [];
        var (skipStart, skipEnd) = (0, 0);
        switch (track.Codec)
        {
            case AVCodecID.AV_CODEC_ID_H264 or AVCodecID.AV_CODEC_ID_HEVC:
                prefix = AccessUnitDelimiter(data, track.Codec == AVCodecID.AV_CODEC_ID_HEVC, out skipStart, out skipEnd);
                break;
            case AVCodecID.AV_CODEC_ID_AAC:
                for (var index = 0; index < packet->side_data_elems; index++)
                    if (packet->side_data[index] is { type: AVPacketSideDataType.AV_PKT_DATA_NEW_EXTRADATA } side && side.size > 0)
                        track.Aac = AacConfiguration.Parse(new ReadOnlySpan<byte>(side.data, checked((int)side.size)));
                if (data.Length < 2 || data[0] != 0xFF || (data[1] & 0xF0) != 0xF0)
                    prefix = track.Aac?.Header(data.Length) ?? throw new InvalidDataException($"#{packet->stream_index}: AAC configuration");
                break;
            case AVCodecID.AV_CODEC_ID_OPUS:
                prefix = OpusControlHeader(packet, data);
                break;
        }
        var both = packet->dts != packet->pts;
        var headerLength = both ? 19 : 14;
        var pes = new byte[headerLength + prefix.Length + data.Length - (skipEnd - skipStart)];
        pes[2] = 1;
        pes[3] = track.Video ? (byte)0xE0 : track.Codec is AVCodecID.AV_CODEC_ID_AAC or AVCodecID.AV_CODEC_ID_MP1 or
            AVCodecID.AV_CODEC_ID_MP2 or AVCodecID.AV_CODEC_ID_MP3 ? (byte)0xC0 : (byte)0xBD;
        // 视频 PES 不声明长度；其他轨道必须声明。
        if (!track.Video)
        {
            if (pes.Length - 6 > ushort.MaxValue)
                throw new InvalidDataException($"#{packet->stream_index}: PES length");
            pes[4] = (byte)((pes.Length - 6) >> 8);
            pes[5] = (byte)(pes.Length - 6);
        }
        // 每个 PES 从一个访问单元的开头开始。
        pes[6] = 0x84;
        pes[7] = (byte)(both ? 0xC0 : 0x80);
        pes[8] = (byte)(headerLength - 9);
        // 时间戳在写出时填入，那时整体偏移才确定；这里先写各字段的前缀。
        pes[9] = (byte)(both ? 0x30 : 0x20);
        if (both)
            pes[14] = 0x10;
        var target = pes.AsSpan(headerLength);
        prefix.CopyTo(target);
        target = target[prefix.Length..];
        data[..skipStart].CopyTo(target);
        data[skipEnd..].CopyTo(target[skipStart..]);
        return new AccessUnit(pes, packet->pts, packet->dts, key);
    }

    /// <summary>
    /// TS 中每个 H.264、HEVC 访问单元都以分隔符开头。返回须加在开头的分隔符，没有需要时为空；
    /// 分隔符不在开头时移到开头，原位置由 start、end 给出。
    /// </summary>
    private static byte[] AccessUnitDelimiter(ReadOnlySpan<byte> data, bool hevc, out int start, out int end)
    {
        (start, end) = (0, 0);
        if (VideoBitstream.FindStartCode(data, 0) is < 0 or > 1)
            throw new InvalidDataException("video start code");
        var first = true;
        foreach (var range in VideoBitstream.EnumerateNals(data, 0))
        {
            var type = VideoBitstream.NalType(data[range], hevc);
            if (VideoBitstream.IsAud(type, hevc))
            {
                if (first)
                    return [];
                start = range.Start.Value - 3;
                if (data[start - 1] == 0)
                    start--;
                end = range.End.Value;
                return [0, 0, 0, 1, .. data[range]];
            }
            if (hevc ? type < 32 : type is >= 1 and <= 5)
                break;
            first = false;
        }
        // 不限定画面中的切片类型。
        return hevc ? [0, 0, 0, 1, 0x46, 0x01, 0x50] : [0, 0, 0, 1, 0x09, 0xF0];
    }

    // ---------------- Opus ----------------

    /// <summary>
    /// Opus 描述符中的声道编号：1–8 为 Vorbis 声道顺序，0x80 加声道数为各声道独立编码；TS 不能表示的映射返回 null。
    /// </summary>
    private static byte? OpusChannels(AVCodecParameters* parameters)
    {
        var channels = parameters->ch_layout.nb_channels;
        var header = Extradata(parameters);
        if (header.Length < 19 || header[18] == 0)
            return channels is 1 or 2 ? (byte)channels : null;
        if (header[18] != 1 || channels is < 1 or > 8 || header.Length < 21 + channels)
            return null;
        ReadOnlySpan<byte> coupled = [1, 0, 1, 1, 2, 2, 2, 3, 3];
        ReadOnlySpan<byte> mapping = channels switch
        {
            3 => [0, 2, 1],
            5 => [0, 4, 1, 2, 3],
            6 => [0, 4, 1, 2, 3, 5],
            7 => [0, 4, 1, 2, 3, 5, 6],
            8 => [0, 6, 1, 2, 3, 4, 5, 7],
            _ => [0, 1, 2, 3]
        };
        ReadOnlySpan<byte> independent = [0, 1, 2, 3, 4, 5, 6, 7];
        var source = header.Slice(21, channels);
        if (header[19] == channels - coupled[channels] && header[20] == coupled[channels] && source.SequenceEqual(mapping[..channels]))
            return (byte)channels;
        return channels >= 2 && header[19] == channels && header[20] == 0 && source.SequenceEqual(independent[..channels])
            ? (byte)(channels | 0x80) : null;
    }

    /// <summary>Opus 包之前的控制头：包长，以及开头、末尾不播放的样本数。</summary>
    private static byte[] OpusControlHeader(AVPacket* packet, ReadOnlySpan<byte> data)
    {
        long start = 0, end = 0;
        for (var index = 0; index < packet->side_data_elems; index++)
            if (packet->side_data[index] is { type: AVPacketSideDataType.AV_PKT_DATA_SKIP_SAMPLES } side && side.size >= 8)
            {
                var skip = new ReadOnlySpan<byte>(side.data, 8);
                start = BinaryPrimitives.ReadUInt32LittleEndian(skip);
                end = BinaryPrimitives.ReadUInt32LittleEndian(skip[4..]);
            }
        var samples = OpusSamples(data);
        start = Math.Min(start, samples);
        end = Math.Min(end, samples - start);
        var result = new List<byte> { 0x7F, (byte)(0xE0 | (start > 0 ? 0x10 : 0) | (end > 0 ? 0x08 : 0)) };
        for (var size = data.Length; size >= 0; size -= 255)
            result.Add((byte)Math.Min(size, 255));
        if (start > 0)
            result.AddRange([(byte)(start >> 8), (byte)start]);
        if (end > 0)
            result.AddRange([(byte)(end >> 8), (byte)end]);
        return [.. result];
    }

    /// <summary>一个 Opus 包的样本数（48 kHz）。</summary>
    private static int OpusSamples(ReadOnlySpan<byte> data)
    {
        var configuration = data[0] >> 3;
        var frame = configuration < 12 ? (configuration & 3) switch { 0 => 480, 1 => 960, 2 => 1920, _ => 2880 }
            : configuration < 16 ? 480 << (configuration & 1) : 120 << (configuration & 3);
        var count = (data[0] & 3) switch { 0 => 1, 3 => data.Length > 1 ? data[1] & 0x3F : 0, _ => 2 };
        return frame * count;
    }

    // ---------------- 传输包 ----------------

    private void WriteAccessUnit(Track track, AccessUnit unit)
    {
        var clock = unit.Dts + shift - BufferDelay;
        AdvanceClock(clock, track == clockTrack);
        WriteTables(clock, unit.Key);
        var pes = unit.Pes;
        var both = (pes[7] & 0x40) != 0;
        TsTimestampFieldCodec.WritePesTimestamp(pes.AsSpan(9), unit.Pts + shift, preserveFirstMarkerBit: false);
        if (both)
            TsTimestampFieldCodec.WritePesTimestamp(pes.AsSpan(14), unit.Dts + shift, preserveFirstMarkerBit: false);
        var pcr = track == clockTrack && (lastPcr == long.MinValue || clock - lastPcr >= PcrInterval || unit.Key && clock > lastPcr);
        for (var offset = 0; offset < pes.Length;)
        {
            var packet = NextPacket(track.Pid);
            if (offset == 0)
                packet[1] |= 0x40;
            continuity[track.Pid] = (continuity[track.Pid] + 1) & 15;
            packet[3] = (byte)(0x10 | continuity[track.Pid]);
            // 适配字段：随机访问标志与 PCR 只在 PES 的首包，末包以填充补足。
            var hasPcr = offset == 0 && pcr;
            var adaptation = hasPcr ? 8 : offset == 0 && unit.Key ? 2 : 0;
            var count = Math.Min(pes.Length - offset, TsPacket.Size - 4 - adaptation);
            var length = TsPacket.Size - 4 - count;
            if (length > 0)
            {
                packet[3] |= 0x20;
                packet[4] = (byte)(length - 1);
                if (length > 1)
                {
                    packet[5] = (byte)((offset == 0 && unit.Key ? 0x40 : 0) | (hasPcr ? 0x10 : 0));
                    packet[6..(4 + length)].Fill(0xFF);
                    if (hasPcr)
                        WritePcr(packet[6..], clock);
                }
            }
            pes.AsSpan(offset, count).CopyTo(packet[(4 + length)..]);
            offset += count;
        }
    }

    /// <summary>在写出时刻为 clock 的内容之前补足 PCR：开头没有时钟时先写一个，间隔过长时分步补入。</summary>
    private void AdvanceClock(long clock, bool carriesClock)
    {
        if (lastPcr == long.MinValue)
        {
            if (carriesClock)
                return;
            WriteTables(clock, force: true);
            WriteClock(clock);
        }
        while (clock - lastPcr > MaximumPcrGap)
        {
            var next = lastPcr + PcrFillStep;
            WriteTables(next, force: false);
            WriteClock(next);
        }
    }

    /// <summary>只含 PCR 的包：没有负载，连续计数不递增。</summary>
    private void WriteClock(long clock)
    {
        var packet = NextPacket(clockTrack.Pid);
        packet[3] = (byte)(0x20 | continuity[clockTrack.Pid] & 15);
        packet[4] = 183;
        packet[5] = 0x10;
        packet[6..].Fill(0xFF);
        WritePcr(packet[6..], clock);
    }

    private void WriteTables(long clock, bool force)
    {
        if (force || lastTables == long.MinValue || clock - lastTables >= TableInterval)
        {
            WriteTables(programTables);
            lastTables = clock;
        }
        if (serviceTables.Count > 0 && (lastService == long.MinValue || clock - lastService >= ServiceInterval))
        {
            WriteTables(serviceTables);
            lastService = clock;
        }
    }

    private void WriteTables(IReadOnlyList<(int Pid, byte[] Data)> tables)
    {
        var data = TsProgramTablePacketizer.Create(tables, layout, 0, continuity);
        for (var offset = 0; offset < data.Length; offset += TsPacket.Size)
            data.AsSpan(offset, TsPacket.Size).CopyTo(NextPacket(0));
    }

    private void WritePcr(Span<byte> field, long clock)
    {
        lastPcr = clock;
        // 扩展部分为 0，保留位为 1。
        field[4] = 0x7E;
        field[5] = 0;
        TsTimestampFieldCodec.WritePcrBase(field, clock);
    }

    private Span<byte> NextPacket(int pid)
    {
        if (buffered == buffer.Length)
            Flush();
        var packet = buffer.AsSpan(buffered, TsPacket.Size);
        buffered += TsPacket.Size;
        packet[0] = TsPacket.SyncByte;
        packet[1] = (byte)(pid >> 8);
        packet[2] = (byte)pid;
        packet[3] = 0;
        return packet;
    }

    private void Flush()
    {
        fixed (byte* data = buffer)
            FF.avio_write(output->pb, data, buffered);
        buffered = 0;
        FFmpegException.Check(output->pb->error);
    }
}
