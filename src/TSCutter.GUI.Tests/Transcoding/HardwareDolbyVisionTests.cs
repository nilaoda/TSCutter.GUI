using System.Buffers.Binary;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.CLI;
using TSCutter.Core.TransportStream.Psi;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Media;
using TSCutter.FFmpeg.Media.Colors;
using TSCutter.FFmpeg.Transcoding;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;
using static TSCutter.GUI.Tests.Transcoding.MediaMuxTranscodeTests;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.GUI.Tests.Transcoding;

/// <summary>显卡编码保留杜比视界：逐帧元数据与画面对应、缩小画面、压缩写法的还原和配置记录。</summary>
[Collection("Media file access")]
public sealed class HardwareDolbyVisionTests
{
    private const TranscodeVideoEncoder Nvidia = TranscodeVideoEncoder.Nvidia;
    private const TranscodeVideoEncoder Intel = TranscodeVideoEncoder.Intel;
    private const TranscodeVideoEncoder Apple = TranscodeVideoEncoder.Apple;
    private const int Rpu = 62;

    [NativeMediaTheory(sampleVariable: "TSCUTTER_DOVI_TEST_SAMPLE")]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Hevc, "mp4", TenBit = true)]
    [HardwareInlineData(Intel, TranscodeVideoCodec.Hevc, "mp4", TenBit = true)]
    [HardwareInlineData(Apple, TranscodeVideoCodec.Hevc, "mp4", TenBit = true)]
    public Task Profile5StaysWithItsPictures(TranscodeVideoEncoder encoder, TranscodeVideoCodec codec, string container) =>
        CheckAsync("TSCUTTER_DOVI_TEST_SAMPLE", encoder, codec, container);

    [NativeMediaTheory(sampleVariable: "TSCUTTER_DOVI_P81_TEST_SAMPLE")]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Hevc, "ts", TenBit = true)]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Hevc, "mkv", TenBit = true)]
    [HardwareInlineData(Intel, TranscodeVideoCodec.Hevc, "mp4", TenBit = true)]
    [HardwareInlineData(Apple, TranscodeVideoCodec.Hevc, "mp4", TenBit = true)]
    [HardwareInlineData(Apple, TranscodeVideoCodec.Hevc, "ts", TenBit = true)]
    public Task Profile81StaysWithItsPictures(TranscodeVideoEncoder encoder, TranscodeVideoCodec codec, string container) =>
        CheckAsync("TSCUTTER_DOVI_P81_TEST_SAMPLE", encoder, codec, container);

    [NativeMediaTheory(sampleVariable: "TSCUTTER_DOVI_P84_TEST_SAMPLE")]
    [HardwareInlineData(Nvidia, TranscodeVideoCodec.Hevc, "mp4", TenBit = true)]
    [HardwareInlineData(Intel, TranscodeVideoCodec.Hevc, "mkv", TenBit = true)]
    [HardwareInlineData(Apple, TranscodeVideoCodec.Hevc, "mp4", TenBit = true)]
    public Task Profile84StaysWithItsPictures(TranscodeVideoEncoder encoder, TranscodeVideoCodec codec, string container) =>
        CheckAsync("TSCUTTER_DOVI_P84_TEST_SAMPLE", encoder, codec, container);

    private static async Task CheckAsync(string variable, TranscodeVideoEncoder encoder, TranscodeVideoCodec codec, string container)
    {
        using var directory = new TemporaryDirectory();
        // 输出 TS 时来源也用 TS，此时包使用起始码，没有 NAL 长度字段。
        var source = Path.Combine(directory.Path, container == "ts" ? "source.ts" : "source.mp4");
        Assert.Equal(0, await CommandLine.RunAsync(["cut", Environment.GetEnvironmentVariable(variable)!, "-o", source, "--range", "1:3"], CancellationToken.None));
        var (before, expected) = (DolbyVision(source)!.Value, Metadata(source));
        Assert.NotEmpty(expected);
        var video = Video(codec) with { Encoder = encoder };

        var output = await TranscodeAsync(source, Path.Combine(directory.Path, "out." + container), video);
        var after = DolbyVision(output)!.Value;
        Assert.Equal((before.Profile, before.Compatibility, true, false), (after.Profile, after.Compatibility, after.Rpu, after.EnhancementLayer));
        Assert.Equal(ColorDescription(source), ColorDescription(output));
        // 编码改变了包的先后和关键帧位置，按显示顺序比较，每个画面的元数据都与来源相同。
        Assert.Equal(expected.Select(frame => Convert.ToHexString(frame.Metadata)), Metadata(output).Select(frame => Convert.ToHexString(frame.Metadata)));
        Assert.All(Units(output), types => Assert.Equal((1, Rpu), (types.Count(type => type == Rpu), types[^1])));

        // 缩小画面时黑边随画面缩小，其他内容不变；自动选择同样保留。
        var small = await TranscodeAsync(source, Path.Combine(directory.Path, "small.mp4"),
            video with { MaximumHeight = 720, Encoder = TranscodeVideoEncoder.Automatic });
        Assert.Equal((before.Profile, before.Compatibility), (DolbyVision(small)!.Value.Profile, DolbyVision(small)!.Value.Compatibility));
        Assert.Equal(expected.Select(frame => frame.Area?.Select(edge => (int)Math.Round(edge / 3.0)).ToArray()),
            Metadata(small).Select(frame => frame.Area?.Select(edge => (int)edge).ToArray()));
    }

    [NativeMediaTheory(sampleVariable: "TSCUTTER_DOVI_P81_TEST_SAMPLE")]
    [InlineData(0)]
    [InlineData(4)]
    public unsafe void CompressedMetadataBecomesIndependentOfThePreviousPicture(int outputLengthSize)
    {
        using var input = FormatContext.OpenInputUrl(Environment.GetEnvironmentVariable("TSCUTTER_DOVI_P81_TEST_SAMPLE")!);
        input.LoadStreamInfo();
        AVStream* video = input.GetVideoStream();
        var record = DolbyVisionRpuTransfer.CreateRecord(FrameAccurateVideoEncoder.DolbyVisionConfiguration(video->codecpar),
            video->codecpar->color_trc, 1920, 1080, new() { num = 25, den = 1 });
        var lengthSize = VideoBitstream.ReadParameterSets(
            new ReadOnlySpan<byte>(video->codecpar->extradata, video->codecpar->extradata_size), true, []);
        using var reference = new DolbyVisionRpuTransfer(lengthSize, record);
        // 配置记录声明了压缩写法时，不完整的元数据才会被接受。
        using var transfer = new DolbyVisionRpuTransfer(outputLengthSize, [.. record[..^1], 1]);
        AVBSFContext* compressor = null;
        FFmpegException.Check(FF.av_bsf_alloc(FF.av_bsf_get_by_name("dovi_rpu"), &compressor));
        try
        {
            FFmpegException.Check(FF.av_opt_set(compressor->priv_data, "compression", "limited", 0));
            FFmpegException.Check(FF.avcodec_parameters_copy(compressor->par_in, video->codecpar));
            FFmpegException.Check(FF.av_bsf_init(compressor));
            using var copy = new Packet();
            var shorter = 0;
            foreach (var packet in input.ReadPackets().Where(packet => packet.StreamIndex == video->index).Take(50))
            {
                var expected = Read(reference.Expand(packet), lengthSize);
                AVPacket* compressed = copy;
                FFmpegException.Check(FF.av_packet_ref(compressed, packet));
                FFmpegException.Check(FF.av_bsf_send_packet(compressor, compressed));
                FFmpegException.Check(FF.av_bsf_receive_packet(compressor, compressed));
                // 过滤器输出起始码格式。
                var rpu = Read(compressed, 0);
                if (rpu.Length < expected.Length)
                    shorter++;
                var others = Others(compressed, 0);
                copy.Unref();
                Write(copy, [.. others, rpu], outputLengthSize);
                compressed->pts = 1234;
                var result = transfer.Expand(compressed);
                Assert.Equal(expected, Read(result, outputLengthSize));
                Assert.Equal(1234, result->pts);
                Assert.Equal(others, Others(result, outputLengthSize));
                copy.Unref();
            }
            Assert.True(shorter > 0);
            // 损坏的包原样交给解码器。
            Write(copy, [[0xFF, 0xFF, 0xFF], [124, 1, 25, 1, 2, 3]], outputLengthSize);
            AVPacket* damaged = copy;
            damaged->data[0] = 0x7F;
            Assert.True(transfer.Expand(damaged) == damaged);
        }
        finally { FF.av_bsf_free(&compressor); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(301)]
    public void TheActiveAreaIsScaledAndTheChecksumUpdated(int leadingBits)
    {
        ushort[] edges = [0, 480, 276, 277];
        var rpu = Build(leadingBits, edges);
        Assert.Equal(Build(leadingBits, [0, 160, 92, 92]), DolbyVisionRpuTransfer.ScaleActiveArea(rpu, edges, 1 / 3.0, 1 / 3.0));
        // 找不到相同的边距或校验和不符时不改。
        Assert.Null(DolbyVisionRpuTransfer.ScaleActiveArea(rpu, [0, 480, 276, 278], 0.5, 0.5));
        rpu[2] ^= 0x40;
        Assert.Null(DolbyVisionRpuTransfer.ScaleActiveArea(rpu, edges, 0.5, 0.5));
        Assert.Null(DolbyVisionRpuTransfer.ScaleActiveArea([25, 0x80], edges, 0.5, 0.5));
    }

    [Fact]
    public void TheConfigurationRecordFollowsTheSourceAndTheOutputSize()
    {
        var profile5 = new DolbyVisionRecord(5, true, false, true, 0, 0);
        var pq = AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084;
        Assert.Equal([1, 0, 5, 9, 1, 0, 1, 0, 0], DolbyVisionRpuTransfer.CreateRecord(profile5, pq, 3840, 2160, new() { num = 60000, den = 1001 }));
        Assert.Equal([1, 0, 5, 3, 1, 0, 1, 0, 0], DolbyVisionRpuTransfer.CreateRecord(profile5, pq, 1920, 1080, new() { num = 24, den = 1 }));
        // 来源没有配置记录时，按传输特性区分 8.1 与 8.4。
        Assert.Equal([1, 0, 8, 1, 1, 0, 1, 1, 0], DolbyVisionRpuTransfer.CreateRecord(null, pq, 1280, 720, new() { num = 24, den = 1 }));
        Assert.Equal([1, 0, 8, 7, 1, 0, 1, 4, 0], DolbyVisionRpuTransfer.CreateRecord(null, AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67,
            3840, 2160, new() { num = 30, den = 1 }));
        Assert.Equal(13, DolbyVisionRpuTransfer.CreateRecord(null, pq, 8192, 4320, new() { num = 120, den = 1 })[3]);
    }

    // 首字节、长度不定的内容、有效画面范围扩展块、校验和与结束字节；内容中的连续 0 需要防竞争字节。
    private static byte[] Build(int leadingBits, ushort[] edges)
    {
        var data = new byte[128];
        data[0] = 25;
        var w = new H264Splice.BitWriter(data.AsSpan(1));
        for (var bit = 0; bit < leadingBits; bit++)
            w.WriteBits(bit % 50 == 0 ? 1u : 0, 1);
        w.WriteBits(0b0001000, 7);
        w.WriteBits(5, 8);
        foreach (var edge in edges)
            w.WriteBits(edge, 13);
        w.WriteBits(1, 9);
        while (w.Position % 8 != 0)
            w.WriteBits(0, 1);
        var length = w.Position / 8;
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(1 + length), TsPsiCrc.Compute(data.AsSpan(1, length)));
        data[length + 5] = 0x80;
        var escaped = new byte[H264Splice.MaxEscapedLength(length + 6)];
        return escaped[..H264Splice.Escape(data.AsSpan(0, length + 6), escaped)];
    }

    private static unsafe void Write(Packet packet, byte[][] units, int lengthSize)
    {
        AVPacket* raw = packet;
        FFmpegException.Check(FF.av_new_packet(raw, units.Sum(unit => unit.Length + 4)));
        var target = new Span<byte>(raw->data, raw->size);
        foreach (var unit in units)
        {
            BinaryPrimitives.WriteInt32BigEndian(target, lengthSize == 0 ? 1 : unit.Length);
            unit.CopyTo(target[4..]);
            target = target[(unit.Length + 4)..];
        }
    }

    private static unsafe byte[] Read(AVPacket* packet, int lengthSize)
    {
        var data = new ReadOnlySpan<byte>(packet->data, packet->size);
        foreach (var range in VideoBitstream.EnumerateNals(data, lengthSize))
            if (VideoBitstream.NalType(data[range], true) == Rpu)
                return data[range].ToArray();
        return [];
    }

    private static unsafe List<byte[]> Others(AVPacket* packet, int lengthSize)
    {
        var data = new ReadOnlySpan<byte>(packet->data, packet->size);
        var result = new List<byte[]>();
        foreach (var range in VideoBitstream.EnumerateNals(data, lengthSize))
            if (VideoBitstream.NalType(data[range], true) != Rpu)
                result.Add(data[range].ToArray());
        return result;
    }

    // 每个包中各 NAL 的类型。
    private static unsafe List<int[]> Units(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* video = input.GetVideoStream();
        var lengthSize = VideoBitstream.ReadParameterSets(
            new ReadOnlySpan<byte>(video->codecpar->extradata, video->codecpar->extradata_size), true, []);
        var result = new List<int[]>();
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* raw = packet;
            if (raw->stream_index != video->index)
                continue;
            var data = new ReadOnlySpan<byte>(raw->data, raw->size);
            var types = new List<int>();
            foreach (var range in VideoBitstream.EnumerateNals(data, lengthSize))
                types.Add(VideoBitstream.NalType(data[range], true));
            result.Add([.. types]);
        }
        return result;
    }

    // 按显示顺序解码，读出每个画面的完整元数据和有效画面范围。
    private static unsafe List<(byte[] Metadata, ushort[]? Area)> Metadata(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* video = input.GetVideoStream();
        using var decoder = new CodecContext(Codec.FindDecoderById(video->codecpar->codec_id));
        decoder.FillParameters(new CodecParameters(video->codecpar));
        FFmpegException.Check(FF.avcodec_open2(decoder, FF.avcodec_find_decoder(video->codecpar->codec_id), null));
        var result = new List<(byte[], ushort[]?)>();
        using var frame = new Frame();
        void Receive()
        {
            while (FF.avcodec_receive_frame(decoder, frame) >= 0)
            {
                var side = FF.av_frame_get_side_data(frame, AVFrameSideDataType.AV_FRAME_DATA_DOVI_METADATA);
                Assert.True(side != null);
                result.Add((new ReadOnlySpan<byte>(side->data, (int)side->size).ToArray(), DolbyVisionMetadata.ActiveArea(frame)));
                frame.Unref();
            }
        }
        foreach (var packet in input.ReadPackets())
        {
            if (packet.StreamIndex != video->index)
                continue;
            FFmpegException.Check(FF.avcodec_send_packet(decoder, packet));
            Receive();
        }
        FF.avcodec_send_packet(decoder, null);
        Receive();
        return result;
    }
}
