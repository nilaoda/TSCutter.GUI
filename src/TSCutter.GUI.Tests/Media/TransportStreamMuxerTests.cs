using System.IO;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Media;
using TSCutter.FFmpeg.Muxing;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.GUI.Tests.Media;

/// <summary>TS 封装器：节目表中的编码与 HDR 标识、PCR 与连续计数、音频帧头。</summary>
public sealed unsafe class TransportStreamMuxerTests
{
    private const int VideoPid = 0x100;
    private static readonly byte[] Delimiter = [0, 0, 0, 1, 0x09, 0xF0];
    private static readonly byte[] KeyFrame = [0, 0, 0, 1, 0x65, 0x88, 0x84, 0x21, 0xA0];
    private static readonly byte[] Frame = [0, 0, 0, 1, 0x41, 0x9A, 0x24, 0x6C, 0x41];

    private sealed record Sample(int Stream, byte[] Data, long Dts, long Pts, bool Key = false, uint SkipStart = 0, uint SkipEnd = 0);

    private delegate void Configure(AVFormatContext* output);

    private static byte[] Mux(Configure configure, IEnumerable<Sample> samples)
    {
        AVFormatContext* output = null;
        byte* bytes = null;
        try
        {
            FFmpegException.Check(FF.avformat_alloc_output_context2(&output, null, "mpegts", null!));
            configure(output);
            FFmpegException.Check(FF.avio_open_dyn_buf(&output->pb));
            var muxer = new TransportStreamMuxer(output);
            foreach (var sample in samples)
            {
                using var packet = new Packet();
                AVPacket* raw = packet;
                FFmpegException.Check(FF.av_new_packet(raw, sample.Data.Length));
                sample.Data.CopyTo(new Span<byte>(raw->data, raw->size));
                (raw->stream_index, raw->dts, raw->pts, raw->flags) = (sample.Stream, sample.Dts, sample.Pts, sample.Key ? 1 : 0);
                if (sample.SkipStart != 0 || sample.SkipEnd != 0)
                {
                    var skip = (uint*)FF.av_packet_new_side_data(raw, AVPacketSideDataType.AV_PKT_DATA_SKIP_SAMPLES, 10);
                    (skip[0], skip[1]) = (sample.SkipStart, sample.SkipEnd);
                }
                muxer.Write(raw);
            }
            muxer.Complete();
            var size = FF.avio_close_dyn_buf(output->pb, &bytes);
            output->pb = null;
            return new ReadOnlySpan<byte>(bytes, size).ToArray();
        }
        finally
        {
            FF.av_free(bytes);
            if (output != null)
            {
                if (output->pb != null)
                {
                    FF.avio_close_dyn_buf(output->pb, &bytes);
                    FF.av_free(bytes);
                }
                FF.avformat_free_context(output);
            }
        }
    }

    private static AVCodecParameters* AddStream(AVFormatContext* output, AVCodecID codec, byte[]? extradata = null)
    {
        var stream = FF.avformat_new_stream(output, null);
        var parameters = stream->codecpar;
        parameters->codec_id = codec;
        var video = codec is AVCodecID.AV_CODEC_ID_H264 or AVCodecID.AV_CODEC_ID_HEVC;
        parameters->codec_type = video ? AVMediaType.AVMEDIA_TYPE_VIDEO : AVMediaType.AVMEDIA_TYPE_AUDIO;
        if (!video)
        {
            parameters->sample_rate = 48000;
            FF.av_channel_layout_default(&parameters->ch_layout, 2);
        }
        if (extradata is not null)
        {
            parameters->extradata = (byte*)FF.av_mallocz((ulong)(extradata.Length + ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE));
            Marshal.Copy(extradata, 0, (nint)parameters->extradata, extradata.Length);
            parameters->extradata_size = extradata.Length;
        }
        return parameters;
    }

    private static void AddDolbyVision(AVCodecParameters* parameters, params byte[] record)
    {
        var side = FF.av_packet_side_data_new(&parameters->coded_side_data, &parameters->nb_coded_side_data,
            AVPacketSideDataType.AV_PKT_DATA_DOVI_CONF, (ulong)record.Length, 0);
        record.CopyTo(new Span<byte>(side->data, record.Length));
    }

    private static TsCheckProgramSummary Program(byte[] output, out TsCheckResult result)
    {
        result = new TsStreamAnalyzer().AnalyzeAsync(new MemoryStream(output), "test.ts",
            options: new TsStreamAnalyzeOptions { IncludeServiceMetadata = true }).GetAwaiter().GetResult();
        Assert.Equal(0, result.TotalErrorCount);
        return Assert.Single(result.Programs).Value;
    }

    /// <summary>指定 PID 的各个 PES 负载（去掉 PES 头）。</summary>
    private static List<byte[]> Payloads(byte[] output, int pid)
    {
        var result = new List<List<byte>>();
        foreach (var packet in Packets(output).Where(packet => Pid(packet) == pid && (packet[3] & 0x10) != 0))
        {
            if ((packet[1] & 0x40) != 0)
                result.Add([]);
            result[^1].AddRange(packet.Skip((packet[3] & 0x20) != 0 ? 5 + packet[4] : 4));
        }
        return result.Select(pes => pes.Skip(9 + pes[8]).ToArray()).ToList();
    }

    private static IEnumerable<byte[]> Packets(byte[] output) => output.Chunk(188);

    private static int Pid(byte[] packet) => (packet[1] & 0x1F) << 8 | packet[2];

    private static string Hex(params byte[] data) => Convert.ToHexString(data);

    /// <summary>杜比视界的配置和 HDR Vivid 的标识写入 PMT，重新打开后仍能读出同样的配置。</summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData(5, 7, 0, false, "0504444F5649B00501000A3D03")]
    [InlineData(8, 7, 1, false, "0504444F5649B0050100103D13")]
    [InlineData(8, 7, 4, true, "0504444F5649B0050100103D43050463757676F30A63757676000100040005")]
    [InlineData(0, 0, 0, true, "050463757676F30A63757676000100040005")]
    [InlineData(0, 0, 0, false, "050448455643")]
    public void HevcDynamicRangeIsSignalledInTheProgramMap(byte profile, byte level, byte compatibility, bool vivid, string expected)
    {
        // 含动态元数据的 SEI 放在参数集之前即可被识别。
        byte[] sei = vivid ? [0, 0, 0, 1, 0x4E, 1, 4, 13, 0x26, 0, 4, 0, 5, 1, 1, 1, 1, 1, 1, 1, 1, 0x80] : [];
        using var input = FormatContext.OpenInputUrl(Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "hevc-hdr10.mp4"));
        input.LoadStreamInfo();
        AVStream* source = input.GetVideoStream();
        using var converter = TsVideoPacketConverter.Create(source->codecpar);
        long Ticks(long value) => value * 90000 * source->time_base.num / source->time_base.den;
        var samples = new List<Sample>();
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* raw = packet;
            if (raw->stream_index != source->index)
                continue;
            var (dts, pts) = (Ticks(raw->dts), Ticks(raw->pts));
            var converted = converter.Convert(raw);
            samples.Add(new Sample(0, [.. sei, .. new ReadOnlySpan<byte>(converted->data, converted->size)], dts, pts, (converted->flags & 1) != 0));
        }
        var output = Mux(context =>
        {
            var parameters = FF.avformat_new_stream(context, null)->codecpar;
            FFmpegException.Check(FF.avcodec_parameters_copy(parameters, source->codecpar));
            if (profile != 0)
                AddDolbyVision(parameters, 1, 0, profile, level, 1, 0, 1, compatibility, 0);
        }, samples);

        var video = Program(output, out _).StreamDefinitions[VideoPid];
        Assert.Equal((TsStreamTypes.Hevc, expected), (video.StreamType, Hex(video.Descriptors)));
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, output);
            using var result = FormatContext.OpenInputUrl(path);
            result.LoadStreamInfo();
            AVStream* stream = result.GetVideoStream();
            Assert.Equal(AVCodecID.AV_CODEC_ID_HEVC, stream->codecpar->codec_id);
            var record = FrameAccurateVideoEncoder.DolbyVisionConfiguration(stream->codecpar);
            Assert.Equal(profile != 0 ? new DolbyVisionRecord(profile, true, false, true, compatibility, 0) : null, record);
        }
        finally { File.Delete(path); }
    }

    /// <summary>单独存放的增强层依赖另一条轨道，不能写成 TS。</summary>
    [NativeRuntimeFact]
    public void SeparateDolbyVisionEnhancementLayerIsRejected()
    {
        foreach (var baseLayer in new byte[] { 0, 1 })
            Mux(output =>
            {
                var parameters = AddStream(output, AVCodecID.AV_CODEC_ID_HEVC);
                AddDolbyVision(parameters, 1, 0, 7, 6, 1, 1, baseLayer, 6, 0);
                Assert.Equal(baseLayer == 1, TransportStreamMuxer.Supports(parameters));
                parameters->nb_coded_side_data = 0;
            }, []);
    }

    /// <summary>
    /// 每秒一帧且中间有长静止画面：PCR 间隔不超过 0.1 秒并领先解码时间，节目表按时重复，连续计数无跳号，
    /// 每个访问单元以分隔符开头；从负的解码时间开始时整体后移。
    /// </summary>
    [NativeRuntimeFact]
    public void ClockAndTablesKeepRunningBetweenSparsePictures()
    {
        long[] times = [-3000, 90_000, 180_000, 630_000];
        var output = Mux(context => AddStream(context, AVCodecID.AV_CODEC_ID_H264), times.Select((time, index) => new Sample(0,
            // 第三个画面自带分隔符，但不在开头。
            index == 2 ? [0, 0, 0, 1, 0x06, 5, 1, 0, 0x80, .. Delimiter, .. Frame] : index == 0 ? KeyFrame : Frame, time, time + 3000, index == 0)));

        Program(output, out _);
        var clocks = new List<(int Index, long Value)>();
        var tables = new List<int>();
        var packets = Packets(output).ToList();
        for (var index = 0; index < packets.Count; index++)
        {
            var packet = packets[index];
            if (Pid(packet) == 0)
                tables.Add(clocks.Count);
            if ((packet[3] & 0x20) != 0 && packet[4] >= 7 && (packet[5] & 0x10) != 0)
                clocks.Add((index, (long)packet[6] << 25 | (long)packet[7] << 17 | (long)packet[8] << 9 | (long)packet[9] << 1 | (long)packet[10] >> 7));
        }
        var intervals = clocks.Zip(clocks.Skip(1), (left, right) => right.Value - left.Value).ToList();
        Assert.All(intervals, interval => Assert.InRange(interval, 1, 9000));
        // 节目表之间最多隔几个 PCR；首个包就是节目表。
        Assert.Equal(0, Pid(packets[0]));
        Assert.All(tables.Zip(tables.Skip(1)), pair => Assert.InRange(pair.Second - pair.First, 0, 3));

        // 首帧的随机访问标志与 PCR 在同一个包中，PCR 比解码时间早 0.7 秒。
        var first = packets.First(packet => Pid(packet) == VideoPid);
        Assert.Equal(0x50, first[5]);
        var pes = first.AsSpan(5 + first[4]);
        Assert.Equal(0xC0, pes[7]);
        Assert.Equal(63_000, TSCutter.Core.TransportStream.Packets.TsTimestampFieldCodec.ReadPesTimestamp(pes[14..]) - clocks[0].Value);

        var payloads = Payloads(output, VideoPid);
        Assert.Equal(times.Length, payloads.Count);
        Assert.All(payloads, payload => Assert.Equal(Delimiter, payload[..6]));
        Assert.Equal([.. Delimiter, .. KeyFrame], payloads[0]);
        Assert.Equal([.. Delimiter, 0, 0, 0, 1, 0x06, 5, 1, 0, 0x80, .. Frame], payloads[2]);
    }

    /// <summary>各轨按解码时间交织；音频带语言与用途，标题写成节目名称。</summary>
    [NativeRuntimeFact]
    public void TracksAreInterleavedAndDescribed()
    {
        var samples = Enumerable.Range(0, 50).Select(index => new Sample(0, index == 0 ? KeyFrame : Frame, index * 3600, index * 3600, index == 0))
            .Concat(Enumerable.Range(0, 90).Select(index => new Sample(1, [0xFF, 0xF1, 0x4C, 0x80, 1, 0x1F, 0xFC, 0], index * 1920, index * 1920)));
        var output = Mux(context =>
        {
            AddStream(context, AVCodecID.AV_CODEC_ID_H264);
            AddStream(context, AVCodecID.AV_CODEC_ID_AAC);
            FF.av_dict_set(&context->metadata, "title", "节目", 0);
            FF.av_dict_set(&context->streams[1]->metadata, "language", "chi", 0);
            context->streams[1]->disposition = 0x80;
        }, samples);
        var program = Program(output, out var result);
        Assert.Equal((TsStreamTypes.Aac, "0A0463686902"),
            (program.StreamDefinitions[VideoPid + 1].StreamType, Hex(program.StreamDefinitions[VideoPid + 1].Descriptors)));
        Assert.Equal("节目", Assert.Single(result.Services).Value.ServiceName);
        // 先写完全部视频再给音频，输出仍按时间交织。
        var order = Packets(output).Where(packet => Pid(packet) >= VideoPid && Pid(packet) < 0x110 && (packet[1] & 0x40) != 0).Select(Pid).ToList();
        Assert.InRange(order.Take(20).Count(pid => pid == VideoPid), 4, 10);
        Assert.Equal((50, 90), (order.Count(pid => pid == VideoPid), order.Count(pid => pid != VideoPid)));
    }

    /// <summary>Opus 控制头写入包长与首尾不播放的样本数。</summary>
    [NativeRuntimeFact]
    public void OpusPacketsCarryLengthAndTrims()
    {
        // 48 kHz、20 毫秒一帧；300 字节的包长分两个字节表示。
        byte[] packet = [0xFC, .. new byte[299]];
        var output = Mux(context => AddStream(context, AVCodecID.AV_CODEC_ID_OPUS),
        [
            new Sample(0, packet, 0, 0, SkipStart: 312), new Sample(0, packet, 1800, 1800), new Sample(0, packet, 3600, 3600, SkipEnd: 5000)
        ]);
        Assert.Equal("05044F7075737F028002", Hex(Program(output, out _).StreamDefinitions[VideoPid].Descriptors));
        var payloads = Payloads(output, VideoPid);
        Assert.Equal(["7FF0FF2D0138", "7FE0FF2D", "7FE8FF2D03C0"], payloads.Select(payload => Hex(payload[..^300])));
        Assert.All(payloads, payload => Assert.Equal(packet, payload[^300..]));
    }

    /// <summary>能用 ADTS 表示的配置写出帧头，声道布局在码流中说明时每帧都带上；其他配置不写。</summary>
    [Theory]
    [InlineData("1190", "FFF14C800D7FFC")]
    // HE-AAC 显式标记：写基本层的 24 kHz 与 LC。
    [InlineData("2B118800", "FFF158800D7FFC")]
    [InlineData("118004C4040021100454657374", "FFF14C000EDFFCA098808004220454657374")]
    // 960 样本帧、超出三位的声道编号、ELD、不完整的配置。
    [InlineData("1194", null)]
    [InlineData("11E0", null)]
    [InlineData("F8E85000", null)]
    [InlineData("11", null)]
    public void AacConfigurationIsWrittenAsAdts(string configuration, string? expected)
    {
        var header = AacConfiguration.Parse(Convert.FromHexString(configuration))?.Header(100);
        if (expected is null)
            Assert.Null(header);
        else
            Assert.StartsWith(expected, Hex(header!));
        if (header is null)
            return;
        // 帧长包含帧头与声道布局。
        Assert.Equal(header.Length + 100, (header[3] & 3) << 11 | header[4] << 3 | header[5] >> 5);
        Assert.Throws<InvalidDataException>(() => AacConfiguration.Parse(Convert.FromHexString(configuration))!.Header(8191));
    }
}
