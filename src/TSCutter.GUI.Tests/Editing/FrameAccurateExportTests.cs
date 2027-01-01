using System.Buffers.Binary;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Services.TransportStream.Analysis;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Utils.Media;
using TSCutter.GUI.Utils.TransportStream.Packets;
using Xunit;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>
/// 帧精确导出的端到端验证：解码真实输出，按画面中的帧序号核对首尾和帧数，
/// 并逐字节核对复制区间的切片数据与源码流一致。
/// </summary>
public sealed class FrameAccurateExportTests
{
    private static string Fixture(string name) => Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name);

    internal static FrameAccurateExportSettings Settings(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        var container = Path.GetExtension(path).TrimStart('.');
        return new FrameAccurateExportSettings
        {
            Container = container,
            VideoIndex = input.GetVideoStream().Index,
            StreamIndices = input.Streams.Where(stream => stream.Codecpar?.CodecType is AVMediaType.AVMEDIA_TYPE_VIDEO or
                AVMediaType.AVMEDIA_TYPE_AUDIO or AVMediaType.AVMEDIA_TYPE_SUBTITLE).Select(stream => stream.Index).ToList()
        };
    }

    [NativeMediaFact("frameaccurate")]
    public async Task SplicesBoundariesAndCopiesTheMiddle()
    {
        foreach (var name in new[] { "h264.ts", "h264.m2ts", "h264.mp4", "h264.mkv" })
        foreach (var (start, end, expectCopy) in new (int, int?, bool)[]
                 {
                     (40, 200, true),   // 起止都在非关键帧，跨多个 GOP
                     (65, 80, false),   // 同一 GOP 内
                     (60, 179, true),   // 恰好是完整 GOP：不重编码
                     (77, 77, false),   // 单帧
                     (0, 10, false),    // 首帧
                     (60, 60, true),    // 只取一个 IDR：直接复制
                     (300, null, true), // 到文件末尾
                 })
        {
            var source = Fixture(name);
            var frames = Decode(source, out _);
            var output = Temporary(name);
            try
            {
                var service = new FrameAccurateExportService();
                await service.ExportAsync(new FrameAccurateExportRequest(output,
                    [new FrameAccurateExportSegment(source, frames[start].Pts, end is { } e ? frames[e].Pts : null, Settings(source))]));
                var decoded = Decode(output, out var errors);
                var last = end ?? frames.Count - 1;
                Assert.Equal(0, errors);
                Assert.Equal(Enumerable.Range(start, last - start + 1), decoded.Select(frame => frame.Number));
                var report = Assert.Single(service.Reports);
                Assert.Equal(expectCopy, report.CopiedPackets > 0);
                if (end is { } finish && (finish - start + 1) % 30 == 0 && start % 30 == 0)
                    Assert.Equal(0, report.EncodedFrames);
                if (report.CopyStartPts is { } copyStart)
                    AssertSlicesCopied(source, output, copyStart, report.CopyEndPts);
                AssertTimestamps(output);
            }
            finally { File.Delete(output); }
        }
    }

    /// <summary>重编码画面不带编码器的参数说明；复制区保留源视频自带的说明。</summary>
    [NativeMediaFact("frameaccurate")]
    public async Task ReencodedVideoCarriesNoEncoderSettings()
    {
        foreach (var (name, start, end) in new[]
                 {
                     ("h264.ts", 40, 200), ("h264.mp4", 40, 200), ("h264.mkv", 65, 80), ("h264.ts", 0, 200), ("hevc-hlg.ts", 60, 70)
                 })
        {
            var source = Fixture(name);
            var frames = Decode(source, out _);
            var output = Temporary(name);
            try
            {
                var service = new FrameAccurateExportService();
                await service.ExportAsync(new FrameAccurateExportRequest(output,
                    [new FrameAccurateExportSegment(source, frames[start].Pts, frames[end].Pts, Settings(source))]));
                Assert.True(Assert.Single(service.Reports).EncodedFrames > 0, $"{name} {start}-{end}");
                // 从首帧开始的片段直接复制开头，其中有源视频自带的一份说明。
                Assert.Equal(start == 0 ? 1 : 0, EncoderSettingsCount(output));
            }
            finally { File.Delete(output); }
        }
    }

    internal static int EncoderSettingsCount(string path)
    {
        var data = File.ReadAllBytes(path).AsSpan();
        return data.Count("x264 - core"u8) + data.Count("x265 (build"u8);
    }

    /// <summary>
    /// 进度报告附带导出计划：各片段按输出时间轴依次排列的重新编码/直接复制部分（时长与帧数成比例、首尾相接、总和等于总时长），
    /// 阶段按 定位 → 片头重编码 → 复制 → 片尾重编码 → 完成 的顺序推进，位置不回退，最终计数与实际处理结果一致。
    /// </summary>
    [NativeMediaFact("frameaccurate")]
    public async Task ReportsPlanPhasesAndCounts()
    {
        var source = Fixture("h264.mp4");
        var frames = Decode(source, out _);
        var output = Temporary("plan.mp4");
        var values = new List<FrameAccurateExportProgress>();
        try
        {
            var service = new FrameAccurateExportService();
            // 两段：40–200（片头 40–59、复制 60–179、片尾 180–200）与 250–290（片头 250–269、复制 270 起）。
            await service.ExportAsync(new FrameAccurateExportRequest(output,
                [
                    new FrameAccurateExportSegment(source, frames[40].Pts, frames[200].Pts, Settings(source)),
                    new FrameAccurateExportSegment(source, frames[250].Pts, frames[290].Pts, Settings(source))
                ]), new SynchronousProgress(values.Add));
            var last = values[^1];
            Assert.Equal(100, last.Percent);
            Assert.Equal(FrameAccuratePhase.Finishing, last.Phase);
            Assert.Equal(service.Reports.Sum(report => report.EncodedFrames), last.EncodedFrames);
            Assert.Equal(service.Reports.Sum(report => report.CopiedPackets), last.CopiedPackets);
            var plan = last.Plan;
            Assert.Equal([FrameAccuratePartKind.Encode, FrameAccuratePartKind.Copy, FrameAccuratePartKind.Encode],
                plan.Where(part => part.Segment == 0).Select(part => part.Kind));
            Assert.Equal(FrameAccuratePartKind.Encode, plan.First(part => part.Segment == 1).Kind);
            var first = plan.Where(part => part.Segment == 0).ToList();
            var frame = first[1].Duration / 120;
            Assert.Equal(20 * frame, first[0].Duration, 6);
            Assert.Equal(21 * frame, first[2].Duration, 6);
            Assert.Equal(0, plan[0].Start);
            for (var i = 1; i < plan.Count; i++)
                Assert.Equal(plan[i - 1].Start + plan[i - 1].Duration, plan[i].Start, 6);
            Assert.Equal(last.TotalSeconds, plan.Sum(part => part.Duration), 6);
            Assert.Equal(161 + 41, (int)Math.Round(last.TotalSeconds / frame));
            // 各报告共用同一份计划；阶段在片段内只前进，片段序号与位置不回退。
            Assert.All(values, value => Assert.Same(plan, value.Plan));
            for (var i = 1; i < values.Count; i++)
            {
                Assert.True(values[i].Position >= values[i - 1].Position);
                Assert.True(values[i].Segment >= values[i - 1].Segment);
                if (values[i].Segment == values[i - 1].Segment)
                    Assert.True(values[i].Phase >= values[i - 1].Phase, $"{values[i - 1].Phase} -> {values[i].Phase}");
            }
            foreach (var segment in new[] { 0, 1 })
                Assert.Contains(values, value => value.Segment == segment && value.Phase == FrameAccuratePhase.Copying);
            Assert.Contains(values, value => value.Segment == 0 && value.Phase == FrameAccuratePhase.EncodingHead);
            Assert.Contains(values, value => value.Segment == 0 && value.Phase == FrameAccuratePhase.EncodingTail);
        }
        finally { File.Delete(output); }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task SplicesHevcWithLeadingPicturesAndKeepsHdr()
    {
        // HEVC 10 位：IDR 带 RADL 前导画面；TS 为 HLG，MP4 为 HDR10（静态元数据在 SEI 中）。
        foreach (var (name, transfer) in new[]
                 {
                     ("hevc-hlg.ts", AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67),
                     ("hevc-hdr10.mp4", AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084)
                 })
        {
            var source = Fixture(name);
            var frames = DecodeFrames(source);
            foreach (var (start, end, expectCopy) in new (int, int?, bool)[] { (40, 160, true), (60, 70, false), (5, 5, false), (150, null, true) })
            {
                var output = Temporary(name);
                try
                {
                    var service = new FrameAccurateExportService();
                    await service.ExportAsync(new FrameAccurateExportRequest(output,
                        [new FrameAccurateExportSegment(source, frames[start], end is { } e ? frames[e] : null, Settings(source))]));
                    Assert.Equal(Enumerable.Range(start, (end ?? frames.Count - 1) - start + 1), DecodeNumbers(output));
                    var report = Assert.Single(service.Reports);
                    Assert.Equal(expectCopy, report.CopiedPackets > 0);
                    if (report.CopyStartPts is { } copyStart)
                        AssertSlicesCopied(source, output, copyStart, report.CopyEndPts);
                    AssertTimestamps(output);
                    AssertFirstFrameHdr(output, transfer, expectMastering: name.EndsWith(".mp4"));
                    if (name.EndsWith(".mp4"))
                        AssertHvc1(output, reencoded: report.EncodedFrames > 0);
                }
                finally { File.Delete(output); }
            }
            var merged = Temporary(name);
            try
            {
                var settings = Settings(source);
                await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(merged,
                [
                    new FrameAccurateExportSegment(source, frames[30], frames[80], settings),
                    new FrameAccurateExportSegment(source, frames[120], frames[170], settings.Snapshot())
                ]));
                Assert.Equal(Enumerable.Range(30, 51).Concat(Enumerable.Range(120, 51)), DecodeNumbers(merged));
                AssertTimestamps(merged);
            }
            finally { File.Delete(merged); }
        }
    }

    /// <summary>重编码的首帧保留传输特性；源带 HDR10 静态元数据时，首帧也带有。</summary>
    /// <summary>
    /// HEVC MP4 为严格的 hvc1：样本中没有 VPS/SPS/PPS，只有一个样本描述，包上没有中途切换的附加数据；
    /// 有重编码画面时，改号后的重编码参数集与原始参数集同在这个 hvcC 中（VPS、SPS、PPS 各两个，编号不同）。
    /// </summary>
    private static unsafe void AssertHvc1(string path, bool reencoded)
    {
        using (var input = FormatContext.OpenInputUrl(path))
        {
            input.LoadStreamInfo();
            AVStream* stream = input.GetVideoStream();
            Assert.Equal(0x31637668u, stream->codecpar->codec_tag);
            var sets = new List<byte[]>();
            var lengthSize = VideoBitstream.ReadParameterSets(new ReadOnlySpan<byte>(stream->codecpar->extradata,
                stream->codecpar->extradata_size), true, sets);
            foreach (var type in new[] { 32, 33, 34 })
            {
                var ofType = VideoBitstream.OfType(sets, true, type).ToList();
                Assert.Equal(reencoded ? 2 : 1, ofType.Count);
                // VPS 编号是 NAL 头之后首字节的高 4 位；SPS、PPS 的编号为变长编码，由复制区与重编码段都能正确解码间接核对。
                if (type == 32 && reencoded)
                    Assert.NotEqual(ofType[0][2] >> 4, ofType[1][2] >> 4);
            }
            foreach (var packet in input.ReadPackets())
            {
                if (packet.StreamIndex != stream->index)
                    continue;
                AVPacket* raw = packet;
                var data = new ReadOnlySpan<byte>(raw->data, raw->size);
                Assert.False(VideoBitstream.Contains(data, lengthSize, true, type => VideoBitstream.ParameterSetOrder(type, true) >= 0),
                    "parameter set inside an hvc1 sample");
                for (var i = 0; i < raw->side_data_elems; i++)
                    Assert.NotEqual(AVPacketSideDataType.AV_PKT_DATA_NEW_EXTRADATA, raw->side_data[i].type);
            }
        }
        var file = File.ReadAllBytes(path);
        var stsd = FindBox(file, ["moov", "trak", "mdia", "minf", "stbl", "stsd"]);
        var entries = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(stsd + 12));
        Assert.Equal(1u, entries);
    }

    private static int FindBox(byte[] file, string[] path)
    {
        int offset = 0, end = file.Length;
        foreach (var name in path)
        {
            var found = -1;
            for (var position = offset; position + 8 <= end;)
            {
                var size = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(position));
                if (System.Text.Encoding.ASCII.GetString(file, position + 4, 4) == name)
                {
                    found = position;
                    end = position + size;
                    break;
                }
                position += size;
            }
            Assert.True(found >= 0, name);
            offset = found + 8;
        }
        return offset - 8;
    }

    internal static void AssertFirstFrameHdr(string path, AVColorTransferCharacteristic transfer, bool expectMastering)
    {
        var (actualTransfer, format, mastering) = FirstFrameHdr(path);
        Assert.Equal(transfer, actualTransfer);
        Assert.Equal(AVPixelFormat.AV_PIX_FMT_YUV420P10LE, format);
        Assert.Equal(expectMastering, mastering);
    }

    /// <summary>MPEG-2 按固定量化编码，每帧都要带上起始量化值，否则编码器从 0 起逐级重编整帧。</summary>
    [NativeMediaFact("frameaccurate")]
    public unsafe void Mpeg2FramesCarryTheStartingQuantizer()
    {
        using var input = FormatContext.OpenInputUrl(Fixture("mpeg2.ts"));
        input.LoadStreamInfo();
        AVStream* stream = input.GetVideoStream();
        using var decoder = new CodecContext(Codec.FindDecoderById(stream->codecpar->codec_id));
        decoder.FillParameters(new CodecParameters(stream->codecpar));
        FFmpegException.Check(FF.avcodec_open2(decoder, FF.avcodec_find_decoder(stream->codecpar->codec_id), null));
        using var frame = new Frame();
        AVFrame* raw = frame;
        FrameAccurateVideoEncoder? encoder = null;
        var encoded = 0;
        try
        {
            foreach (var packet in input.ReadPackets().Where(packet => packet.StreamIndex == stream->index).Take(20))
            {
                FFmpegException.Check(FF.avcodec_send_packet(decoder, packet));
                if (FF.avcodec_receive_frame(decoder, frame) < 0)
                    continue;
                encoder ??= FrameAccurateVideoEncoder.Open(stream, 0, hevc: false, highTier: false,
                    FrameAccurateExportService.FieldOrder(raw), 0);
                raw->pts = encoded++;
                raw->quality = 0;
                encoder.Send(raw, _ => { });
                Assert.Equal(ffmpeg.FF_QP2LAMBDA, raw->quality);
            }
        }
        finally { encoder?.Dispose(); }
        Assert.True(encoded > 0);
    }

    /// <summary>首个解码画面的传输特性、像素格式，以及是否带有母版显示元数据。</summary>
    private static unsafe (AVColorTransferCharacteristic Transfer, AVPixelFormat Format, bool Mastering) FirstFrameHdr(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* stream = input.GetVideoStream();
        using var decoder = new CodecContext(Codec.FindDecoderById(stream->codecpar->codec_id));
        decoder.FillParameters(new CodecParameters(stream->codecpar));
        FFmpegException.Check(FF.avcodec_open2(decoder, FF.avcodec_find_decoder(stream->codecpar->codec_id), null));
        using var frame = new Frame();
        foreach (var packet in input.ReadPackets())
        {
            if (packet.StreamIndex != stream->index)
                continue;
            FFmpegException.Check(FF.avcodec_send_packet(decoder, packet));
            if (FF.avcodec_receive_frame(decoder, frame) < 0)
                continue;
            AVFrame* raw = frame;
            return (raw->color_trc, (AVPixelFormat)raw->format,
                FF.av_frame_get_side_data(raw, AVFrameSideDataType.AV_FRAME_DATA_MASTERING_DISPLAY_METADATA) != null);
        }
        Assert.Fail("no decoded frame");
        return default;
    }

    /// <summary>
    /// 可选真实广播素材（4K HEVC、1080i H.264、1080i MPEG-2 开放 GOP）：在非关键帧处剪切，核对帧数、解码无错，
    /// 并用画面相似度确认首尾画面就是所选帧（与相邻帧相比 PSNR 最高）。
    /// </summary>
    [NativeRuntimeFact("TSCUTTER_FFMPEG_TEST_SAMPLES")]
    public async Task CutsRealBroadcastSamplesAtArbitraryFrames()
    {
        var directory = Environment.GetEnvironmentVariable("TSCUTTER_FFMPEG_TEST_SAMPLES")!;
        foreach (var name in new[] { "4K.ts", "1080i.ts", "MPEG2.ts" })
        {
            var source = Path.Combine(directory, name);
            var settings = Settings(source);
            var pts = SourceFramePts(source, 10, 16);
            var (start, end) = (pts[7], pts[^9]);
            var output = Temporary(name);
            try
            {
                var service = new FrameAccurateExportService();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                await service.ExportAsync(new FrameAccurateExportRequest(output,
                    [new FrameAccurateExportSegment(source, start, end, settings)]));
                var report = Assert.Single(service.Reports);
                Console.WriteLine($"{name}: {watch.Elapsed.TotalSeconds:0.0}s, encoded {report.EncodedFrames}, " +
                                  $"copied {report.CopiedPackets} packets, {new FileInfo(output).Length} bytes");
                var decoded = Decode(output, out var errors);
                Assert.Equal(0, errors);
                Assert.Equal(pts.Count(value => value >= start && value <= end), decoded.Count);
                Assert.True(report.CopiedPackets > 0);
                var wanted = new[] { pts[6], start, pts[8], pts[^10], end, pts[^8] };
                var reference = Luma(source, pts[0], value => wanted.Contains(value));
                var outputFrames = Luma(output, long.MinValue, _ => true);
                var first = outputFrames.First().Value;
                var last = outputFrames.Last().Value;
                Assert.True(Psnr(first, reference[start]) > Math.Max(Psnr(first, reference[pts[6]]), Psnr(first, reference[pts[8]])));
                Assert.True(Psnr(last, reference[end]) > Math.Max(Psnr(last, reference[pts[^10]]), Psnr(last, reference[pts[^8]])));
                Assert.True(Psnr(first, reference[start]) > 35, $"first frame PSNR {Psnr(first, reference[start]):0.0}");
                AssertTimestamps(output, audioTolerance: 0.04);
                if (name != "4K.ts")
                    AssertFieldFlags(output, 3 << 3);
            }
            finally { File.Delete(output); }
        }
    }

    /// <summary>
    /// 杜比视界 Profile 5：重编码画面由 x265 按解码出的杜比元数据重新生成 RPU，每一帧都带有杜比元数据；
    /// MP4 为 dvh1 并保留配置记录，MKV 保留配置记录；由样本转出、PMT 带杜比描述符的 TS 剪切后描述符原样保留。
    /// 设置 TSCUTTER_FRAME_ACCURATE_KEEP_DIR 时保留输出文件，供外部工具逐帧比对 RPU。
    /// </summary>
    [NativeRuntimeFact("TSCUTTER_DOVI_TEST_SAMPLE")]
    public Task CutsDolbyVisionProfile5AtArbitraryFrames() =>
        CutsDolbyVisionAtArbitraryFrames(Environment.GetEnvironmentVariable("TSCUTTER_DOVI_TEST_SAMPLE")!, 5, 0);

    /// <summary>
    /// 杜比视界 Profile 8.1（HDR10 兼容基础层）：除重新生成 RPU 外，重编码画面还须带有 HDR10 静态元数据与 PQ 颜色描述；
    /// MP4 保留 hvc1，使不支持杜比视界的播放器仍按 HDR10 播放。
    /// </summary>
    [NativeRuntimeFact("TSCUTTER_DOVI_P81_TEST_SAMPLE")]
    public Task CutsDolbyVisionProfile81AtArbitraryFrames() =>
        CutsDolbyVisionAtArbitraryFrames(Environment.GetEnvironmentVariable("TSCUTTER_DOVI_P81_TEST_SAMPLE")!, 8, 1);

    /// <summary>
    /// 杜比视界 Profile 8.4（HLG 兼容基础层）：除重新生成 RPU 外，重编码画面还须带有 HLG 颜色描述，
    /// 母版显示元数据与源一致；MP4 保留 hvc1，使不支持杜比视界的播放器仍按 HLG 播放。
    /// </summary>
    [NativeRuntimeFact("TSCUTTER_DOVI_P84_TEST_SAMPLE")]
    public Task CutsDolbyVisionProfile84AtArbitraryFrames() =>
        CutsDolbyVisionAtArbitraryFrames(Environment.GetEnvironmentVariable("TSCUTTER_DOVI_P84_TEST_SAMPLE")!, 8, 4);

    [NativeRuntimeFact("TSCUTTER_DOVI_P84_TEST_SAMPLE")]
    public async Task JoinerKeepsDolbyVisionWhenCuttingInsideTheFirstTransportGop()
    {
        var source = Temporary(".ts");
        var output = Temporary(".ts");
        try
        {
            WriteDolbyTransportStream(Environment.GetEnvironmentVariable("TSCUTTER_DOVI_P84_TEST_SAMPLE")!, source);
            using var index = MediaClipIndex.Open(source);
            using var input = FormatContext.OpenInputUrl(source);
            input.LoadStreamInfo();
            var video = input.GetVideoStream();
            // 顺序读取首段，避免用被测的时间定位逻辑推算预期切点。
            var pts = input.ReadPackets().Where(packet => packet.StreamIndex == video.Index)
                .Select(packet => packet.Pts).Take(32).Order().ToArray();
            KeptBoundary At(int i) => new(index.Seconds(pts[i]), pts[i], -1);
            JoinerEntry[] entries = [new(source, [new(At(4), At(9))]), new(source, [new(At(12), At(19))])];
            var inspection = await JoinerExportService.InspectAsync(entries, JoinerPrecision.FrameAccurate, "ts");
            await JoinerExportService.ExportAsync(output, entries, JoinerPrecision.FrameAccurate, allowTranscode: true,
                approvedInspection: inspection);

            Assert.Equal((14, 14), DolbyFrames(output));
            AssertDolbyConfiguration(output, "ts", 8, 4);
            Assert.Equal(AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67, FirstFrameHdr(output).Transfer);
        }
        finally
        {
            File.Delete(source);
            File.Delete(output);
        }
    }

    private static async Task CutsDolbyVisionAtArbitraryFrames(string sample, byte profile, byte compatibility)
    {
        // 与广播一致的杜比 TS：样本转为 TS（ffmpeg 不写杜比描述符），再在 PMT 的视频项后补上描述符。
        var transport = Temporary(".ts");
        try
        {
            WriteDolbyTransportStream(sample, transport);
            foreach (var container in new[] { "mp4", "mkv", "ts" })
                await CutDolbyVision(container == "ts" ? transport : sample, container, profile, compatibility);
            // MP4 直接写成 TS，描述符由配置记录生成。
            await CutDolbyVision(sample, "ts", profile, compatibility);
        }
        finally { File.Delete(transport); }
        await MergeDolbyVision(sample, profile, compatibility);
    }

    private static async Task CutDolbyVision(string source, string container, byte profile, byte compatibility)
    {
        // 窗口需跨越至少两个 IDR，使中间有直接复制的部分。
        var pts = SourceFramePts(source, 2, 12);
        var (start, end) = (pts[7], pts[^9]);
        {
            var settings = Settings(source);
            settings.Container = container;
            // MP4 源中的 mov_text 字幕不能写入 MKV 与 TS。
            if (container is "mkv" or "ts")
                settings.StreamIndices = settings.StreamIndices.Where(index => !IsSubtitle(source, index)).ToList();
            var output = Temporary("." + container);
            try
            {
                var service = new FrameAccurateExportService();
                Assert.Equal(FrameAccurateSupport.Supported, CheckSupport(source, settings));
                var watch = System.Diagnostics.Stopwatch.StartNew();
                await service.ExportAsync(new FrameAccurateExportRequest(output,
                    [new FrameAccurateExportSegment(source, start, end, settings)]));
                var report = Assert.Single(service.Reports);
                Console.WriteLine($"DoVi {container}: {watch.Elapsed.TotalSeconds:0.0}s, encoded {report.EncodedFrames}, " +
                                  $"copied {report.CopiedPackets} packets");
                if (Environment.GetEnvironmentVariable("TSCUTTER_FRAME_ACCURATE_KEEP_DIR") is { Length: > 0 } keep)
                    File.Copy(output, Path.Combine(keep, $"dovi{profile}{compatibility}-cut.{container}"), overwrite: true);
                Assert.True(report.EncodedFrames > 0 && report.CopiedPackets > 0);
                // 部分杜比片源自带 FFmpeg 严格模式无法解析的 SEI（原片同样报错），这里按常规模式解码；
                // 复制部分与原片逐字节一致由外部比对确认。
                Decode(output, out var errors, explode: false);
                Assert.Equal(0, errors);
                var colors = new HashSet<(AVColorPrimaries, AVColorTransferCharacteristic, AVColorSpace)>();
                var (frames, withMetadata) = DolbyFrames(output, colors);
                // 重编码画面的颜色描述与直接复制的部分一致。
                Assert.Single(colors);
                Assert.Equal(pts.Count(value => value >= start && value <= end), frames);
                Assert.Equal(frames, withMetadata);
                AssertDolbyConfiguration(output, container, profile, compatibility);
                // HDR10 兼容基础层：首帧（重编码）带母版显示元数据，颜色为 PQ。
                if (compatibility == 1)
                    AssertFirstFrameHdr(output, AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084, expectMastering: true);
                // HLG 兼容基础层：首帧（重编码）颜色为 HLG；母版显示元数据与源一致，源没有时不写。
                if (compatibility == 4)
                    AssertFirstFrameHdr(output, AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67,
                        expectMastering: FirstFrameHdr(source).Mastering);
                // 首尾画面与目标帧最接近，而不是相邻帧（Luma 在取满 6 帧后停止解码源文件）。
                var wanted = new[] { pts[6], start, pts[8], pts[^10], end, pts[^8] };
                var reference = Luma(source, pts[0], value => wanted.Contains(value));
                var outputFrames = Luma(output, long.MinValue, _ => true);
                var (first, last) = (outputFrames.First().Value, outputFrames.Last().Value);
                Assert.True(Psnr(first, reference[start]) > Math.Max(Psnr(first, reference[pts[6]]), Psnr(first, reference[pts[8]])));
                Assert.True(Psnr(last, reference[end]) > Math.Max(Psnr(last, reference[pts[^10]]), Psnr(last, reference[pts[^8]])));
                Assert.True(Psnr(first, reference[start]) > 35, $"first frame PSNR {Psnr(first, reference[start]):0.0}");
                // TS：按传输包写出，不新增传输层异常。
                if (container == "ts")
                    Assert.Equal(0, (await new TsStreamAnalyzer().AnalyzeAsync(output)).TotalErrorCount);
            }
            finally { File.Delete(output); }
        }
    }

    [NativeMediaFact("remux")]
    public async Task KeepsTrackNamesInMp4AndMkv()
    {
        foreach (var container in new[] { "mp4", "mkv" })
        {
            var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "multi." + container);
            var frames = SourceFramePts(source, 1, 7);
            var output = Temporary("." + container);
            try
            {
                var settings = Settings(source);
                var service = new FrameAccurateExportService();
                await service.ExportAsync(new FrameAccurateExportRequest(output,
                    [new FrameAccurateExportSegment(source, frames[5], frames[^5], settings)]));
                Assert.True(Assert.Single(service.Reports).EncodedFrames > 0);
                using var input = FormatContext.OpenInputUrl(output);
                input.LoadStreamInfo();
                // MP4 把轨道名读作 name，MKV 读作 title。
                var titles = input.Streams.Select(stream =>
                    stream.Metadata.TryGetValue("title", out var title) || stream.Metadata.TryGetValue("name", out title)
                        ? title : null).ToArray();
                Assert.Equal([null, "English", "Japanese", "简体中文字幕"], titles);
            }
            finally { File.Delete(output); }
        }
    }

    private static async Task MergeDolbyVision(string source, byte profile, byte compatibility)
    {
        var pts = SourceFramePts(source, 2, 12);
        var (start, end) = (pts[7], pts[^9]);
        // 同一源的两段合并：画面在原始与重编码参数集之间多次切换，每帧仍带杜比元数据。
        var merged = Temporary(".mp4");
        try
        {
            var settings = Settings(source);
            settings.Container = "mp4";
            settings.StreamIndices = settings.StreamIndices.Where(index => !IsSubtitle(source, index)).ToList();
            var middle = pts.Count / 2;
            var segments = new[] { (start, pts[middle - 10]), (pts[middle + 10], end) };
            await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(merged,
                segments.Select(segment => new FrameAccurateExportSegment(source, segment.Item1, segment.Item2, settings)).ToList()));
            Decode(merged, out var errors, explode: false);
            Assert.Equal(0, errors);
            var (frames, withMetadata) = DolbyFrames(merged);
            Assert.Equal(segments.Sum(segment => pts.Count(value => value >= segment.Item1 && value <= segment.Item2)), frames);
            Assert.Equal(frames, withMetadata);
            AssertDolbyConfiguration(merged, "mp4", profile, compatibility);
        }
        finally { File.Delete(merged); }
    }

    /// <summary>
    /// 杜比视界支持判断（在合成素材上附加配置记录）：单层 Profile 5、8.1 与 8.4 输出 MP4/MKV 可用；
    /// TS 输出同样可用（按传输包写出、保留杜比描述符）；其他 profile（含 8.2）、带增强层、压缩元数据导出前即说明原因。
    /// </summary>
    [NativeMediaFact("frameaccurate")]
    public unsafe void ClassifiesDolbyVisionConfigurations()
    {
        foreach (var (name, profile, compatibility, enhancementLayer, compression, expected) in new[]
                 {
                     ("hevc-hdr10.mp4", 5, 0, false, 0, FrameAccurateSupport.Supported),
                     ("hevc-hdr10.mp4", 8, 1, false, 0, FrameAccurateSupport.Supported),
                     ("hevc-hdr10.mp4", 8, 2, false, 0, FrameAccurateSupport.DolbyVision),
                     ("hevc-hlg.ts", 8, 4, false, 0, FrameAccurateSupport.Supported),
                     ("hevc-hlg.ts", 8, 4, false, 2, FrameAccurateSupport.DolbyVision),
                     ("hevc-hdr10.mp4", 5, 1, false, 0, FrameAccurateSupport.DolbyVision),
                     ("hevc-hdr10.mp4", 7, 6, true, 0, FrameAccurateSupport.DolbyVision),
                     ("hevc-hdr10.mp4", 5, 0, false, 2, FrameAccurateSupport.DolbyVision),
                     ("hevc-hlg.ts", 5, 0, false, 0, FrameAccurateSupport.Supported)
                 })
        {
            var path = Fixture(name);
            using var input = FormatContext.OpenInputUrl(path);
            input.LoadStreamInfo();
            AVStream* stream = input.GetVideoStream();
            var raw = stream->codecpar;
            var side = FF.av_packet_side_data_new(&raw->coded_side_data, &raw->nb_coded_side_data,
                AVPacketSideDataType.AV_PKT_DATA_DOVI_CONF, 9, 0);
            Assert.True(side != null);
            // 版本 1.0、profile、level 6、rpu、el、bl、基础层兼容编号、元数据压缩方式。
            byte[] record = [1, 0, (byte)profile, 6, 1, (byte)(enhancementLayer ? 1 : 0), 1, (byte)compatibility, (byte)compression];
            record.CopyTo(new Span<byte>(side->data, record.Length));
            var settings = Settings(path);
            foreach (var container in settings.Container == "ts" ? new[] { "ts" } : ["mp4", "mkv", "ts"])
                Assert.Equal(expected, FrameAccurateExportService.CheckSupport(input, settings.VideoIndex, settings.StreamIndices, container));
        }
    }

    /// <summary>
    /// SMPTE 302M 音轨的 AES3 头声明的长度与 PES 不符（部分广播源如此）时，解码器解析不了头，探测不到采样率；
    /// 302M 固定为 48 kHz，帧精确导出仍能写出 TS 并保留该音轨。
    /// </summary>
    [NativeMediaFact("frameaccurate")]
    public async Task Keeps302mTrackWithoutProbedSampleRate()
    {
        var source = Temporary("302m.ts");
        var output = Temporary("302m-cut.ts");
        try
        {
            Write302mTransportStream(Fixture("h264.ts"), source);
            var settings = Settings(source);
            using (var input = FormatContext.OpenInputUrl(source))
            {
                input.LoadStreamInfo();
                var audio = Assert.Single(input.Streams, stream => stream.Codecpar?.CodecId == AVCodecID.AV_CODEC_ID_S302M);
                Assert.Equal(0, audio.Codecpar!.SampleRate);
                Assert.Contains(audio.Index, settings.StreamIndices);
            }
            var frames = Decode(source, out _);
            await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(output,
                [new FrameAccurateExportSegment(source, frames[40].Pts, frames[200].Pts, settings)]));
            Assert.Equal(Enumerable.Range(40, 161), DecodeNumbers(output));
            using var result = FormatContext.OpenInputUrl(output);
            result.LoadStreamInfo();
            var kept = Assert.Single(result.Streams, stream => stream.Codecpar?.CodecId == AVCodecID.AV_CODEC_ID_S302M);
            Assert.Contains(result.ReadPackets(), packet => packet.StreamIndex == kept.Index);
        }
        finally
        {
            File.Delete(source);
            File.Delete(output);
        }
    }

    /// <summary>
    /// 高码率 TS 的首个音频包在 FFmpeg 默认探测范围（5 MB）之后，探测后音轨没有采样率与声道数
    /// （8K HEVC 广播、x264 ultrafast 录制常见）；导出时补全音轨参数，照常写出文件头并保留音轨。
    /// </summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("late-audio-h264.ts")]
    [InlineData("late-audio-hevc.ts")]
    public async Task CompletesAudioParametersMissingAfterProbe(string name)
    {
        var source = Fixture(name);
        var output = Temporary("late-audio-cut.ts");
        try
        {
            var settings = Settings(source);
            using (var input = FormatContext.OpenInputUrl(source))
            {
                input.LoadStreamInfo();
                var audio = input.GetAudioStream();
                Assert.Equal(0, audio.Codecpar!.SampleRate);
                Assert.Contains(audio.Index, settings.StreamIndices);
            }
            var frames = Decode(source, out _);
            // 片头 10–24 与片尾 75–80 重编码，中间按 GOP 复制。
            await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(output,
                [new FrameAccurateExportSegment(source, frames[10].Pts, frames[80].Pts, settings)]));
            Decode(output, out var errors);
            Assert.Equal(0, errors);
            Assert.Equal(Enumerable.Range(10, 71), DecodeNumbers(output));
            using var result = FormatContext.OpenInputUrl(output);
            result.LoadStreamInfo();
            var kept = result.GetAudioStream();
            Assert.Equal(48000, kept.Codecpar!.SampleRate);
            Assert.Contains(result.ReadPackets(), packet => packet.StreamIndex == kept.Index);
        }
        finally { File.Delete(output); }
    }

    /// <summary>
    /// 复制样本的视频，另加一条 20 位 302M 音轨：每 40 ms 一个 PES，AES3 头声明的长度与实际负载不符。
    /// </summary>
    private static unsafe void Write302mTransportStream(string source, string target)
    {
        // 头：声明的负载长度比实际多一个声道对、双声道、通道标识 0、20 位；样本全为 0。
        const int samples = 1920;
        var payload = new byte[4 + samples * 6];
        var header = ((uint)(samples * 6 + 6) << 16) | (1u << 4);
        payload[0] = (byte)(header >> 24);
        payload[1] = (byte)(header >> 16);
        payload[2] = (byte)(header >> 8);
        payload[3] = (byte)header;

        using var input = FormatContext.OpenInputUrl(source);
        input.LoadStreamInfo();
        AVStream* video = input.GetVideoStream();
        // 源与输出都是 TS，时间基同为 90 kHz，时间戳原样使用。
        Assert.Equal(90000, video->time_base.den / video->time_base.num);
        AVFormatContext* output = null;
        FFmpegException.Check(FF.avformat_alloc_output_context2(&output, null, "mpegts", target));
        try
        {
            var videoOut = FF.avformat_new_stream(output, null);
            FFmpegException.Check(FF.avcodec_parameters_copy(videoOut->codecpar, video->codecpar));
            videoOut->codecpar->codec_tag = 0;
            videoOut->time_base = video->time_base;
            var audioOut = FF.avformat_new_stream(output, null);
            audioOut->codecpar->codec_type = AVMediaType.AVMEDIA_TYPE_AUDIO;
            audioOut->codecpar->codec_id = AVCodecID.AV_CODEC_ID_S302M;
            audioOut->codecpar->sample_rate = 48000;
            audioOut->codecpar->bits_per_raw_sample = 20;
            FF.av_channel_layout_default(&audioOut->codecpar->ch_layout, 2);
            audioOut->time_base = new AVRational { num = 1, den = 90000 };
            FFmpegException.Check(FF.avio_open2(&output->pb, target, 2, null, null));
            FFmpegException.Check(FF.avformat_write_header(output, null));
            long? audioPts = null;
            long videoEnd = 0;
            foreach (var packet in input.ReadPackets())
            {
                AVPacket* p = packet;
                if (p->stream_index != video->index)
                    continue;
                audioPts ??= p->pts;
                videoEnd = Math.Max(videoEnd, p->pts);
                p->stream_index = videoOut->index;
                p->pos = -1;
                FFmpegException.Check(FF.av_interleaved_write_frame(output, p));
                // 音频按 90 kHz 的显示时间跟随视频写入，交错由复用器整理。
                while (audioPts <= videoEnd)
                {
                    using var audio = new Packet();
                    AVPacket* a = audio;
                    FFmpegException.Check(FF.av_new_packet(a, payload.Length));
                    payload.CopyTo(new Span<byte>(a->data, payload.Length));
                    a->pts = a->dts = audioPts.Value;
                    a->duration = 3600;
                    a->stream_index = audioOut->index;
                    FFmpegException.Check(FF.av_interleaved_write_frame(output, a));
                    audioPts += 3600;
                }
            }
            FFmpegException.Check(FF.av_write_trailer(output));
        }
        finally
        {
            FF.avio_closep(&output->pb);
            FF.avformat_free_context(output);
        }
    }

    /// <summary>
    /// 把杜比视界 MP4 转为 TS（视频与音频，时间戳换算到 TS 的时间基），并在每个 PMT 的 HEVC 项后补上
    /// DOVI_video_stream_descriptor（标签 0xB0，内容取自样本的配置记录），重算 CRC。
    /// </summary>
    private static unsafe void WriteDolbyTransportStream(string source, string target)
    {
        using (var input = FormatContext.OpenInputUrl(source))
        {
            input.LoadStreamInfo();
            AVFormatContext* raw = input;
            AVFormatContext* output = null;
            FFmpegException.Check(FF.avformat_alloc_output_context2(&output, null, "mpegts", target));
            try
            {
                var map = new int[raw->nb_streams];
                for (var i = 0; i < raw->nb_streams; i++)
                {
                    map[i] = -1;
                    var type = raw->streams[i]->codecpar->codec_type;
                    if (type is not (AVMediaType.AVMEDIA_TYPE_VIDEO or AVMediaType.AVMEDIA_TYPE_AUDIO) ||
                        (raw->streams[i]->disposition & 1024) != 0)
                        continue;
                    var stream = FF.avformat_new_stream(output, null);
                    FFmpegException.Check(FF.avcodec_parameters_copy(stream->codecpar, raw->streams[i]->codecpar));
                    stream->codecpar->codec_tag = 0;
                    map[i] = stream->index;
                }
                FFmpegException.Check(FF.avio_open2(&output->pb, target, 2, null, null));
                FFmpegException.Check(FF.avformat_write_header(output, null));
                foreach (var packet in input.ReadPackets())
                {
                    AVPacket* p = packet;
                    if (map[p->stream_index] < 0)
                        continue;
                    var from = raw->streams[p->stream_index]->time_base;
                    var to = output->streams[map[p->stream_index]]->time_base;
                    long Convert(long value) => value == FF.AV_NOPTS_VALUE ? value
                        : (long)Math.Round((decimal)value * from.num * to.den / ((decimal)from.den * to.num));
                    p->pts = Convert(p->pts);
                    p->dts = Convert(p->dts);
                    p->duration = Convert(p->duration);
                    p->stream_index = map[p->stream_index];
                    p->pos = -1;
                    FFmpegException.Check(FF.av_interleaved_write_frame(output, p));
                }
                FFmpegException.Check(FF.av_write_trailer(output));
            }
            finally
            {
                FF.avio_closep(&output->pb);
                FF.avformat_free_context(output);
            }
        }
        DolbyVisionRecord record;
        int level;
        using (var input = FormatContext.OpenInputUrl(source))
        {
            input.LoadStreamInfo();
            AVStream* stream = input.GetVideoStream();
            record = FrameAccurateVideoEncoder.DolbyVisionConfiguration(stream->codecpar)!.Value;
            level = DolbyLevel(stream->codecpar);
        }
        byte[] descriptor = [0xB0, 5, 1, 0, (byte)(record.Profile << 1 | level >> 5),
            (byte)((level & 0x1F) << 3 | (record.Rpu ? 4 : 0) | (record.EnhancementLayer ? 2 : 0) | (record.BaseLayer ? 1 : 0)),
            (byte)(record.Compatibility << 4)];
        var data = File.ReadAllBytes(target);
        var pmtPid = -1;
        var patched = 0;
        for (var offset = 0; offset + 188 <= data.Length; offset += 188)
        {
            var packet = data.AsSpan(offset, 188);
            var pid = ((packet[1] & 0x1F) << 8) | packet[2];
            if ((packet[1] & 0x40) == 0 || pid != 0 && pid != pmtPid)
                continue;
            var start = 4 + ((packet[3] & 0x20) != 0 ? 1 + packet[4] : 0);
            start += 1 + packet[start];
            if (pid == 0)
            {
                pmtPid = ((packet[start + 10] & 0x1F) << 8) | packet[start + 11];
                continue;
            }
            var length = ((packet[start + 1] & 0x0F) << 8) | packet[start + 2];
            var section = packet.Slice(start, 3 + length).ToArray().ToList();
            var position = 12 + (((section[10] & 0x0F) << 8) | section[11]);
            while (position < section.Count - 4 && section[position] != 0x24)
                position += 5 + (((section[position + 3] & 0x0F) << 8) | section[position + 4]);
            if (position >= section.Count - 4)
                continue;
            var info = ((section[position + 3] & 0x0F) << 8) | section[position + 4];
            section.InsertRange(position + 5 + info, descriptor);
            info += descriptor.Length;
            section[position + 3] = (byte)(0xF0 | info >> 8);
            section[position + 4] = (byte)info;
            length += descriptor.Length;
            section[1] = (byte)((section[1] & 0xF0) | length >> 8);
            section[2] = (byte)length;
            var bytes = section.ToArray();
            TsPsiSectionBuilder.WriteCrc(bytes);
            Assert.True(start + bytes.Length <= 188);
            packet[start..].Fill(0xFF);
            bytes.CopyTo(packet[start..]);
            patched++;
        }
        Assert.True(patched > 0);
        File.WriteAllBytes(target, data);
    }

    private static unsafe int DolbyLevel(AVCodecParameters* parameters)
    {
        for (var i = 0; i < parameters->nb_coded_side_data; i++)
            if (parameters->coded_side_data[i].type == AVPacketSideDataType.AV_PKT_DATA_DOVI_CONF)
                return parameters->coded_side_data[i].data[3];
        throw new InvalidOperationException("no DOVI configuration");
    }

    private static bool IsSubtitle(string source, int index)
    {
        using var input = FormatContext.OpenInputUrl(source);
        input.LoadStreamInfo();
        return input.Streams[index].Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_SUBTITLE;
    }

    private static FrameAccurateSupport CheckSupport(string source, FrameAccurateExportSettings settings)
    {
        using var input = FormatContext.OpenInputUrl(source);
        input.LoadStreamInfo();
        return FrameAccurateExportService.CheckSupport(input, settings.VideoIndex, settings.StreamIndices, settings.Container);
    }

    private static unsafe (int Frames, int WithMetadata) DolbyFrames(string path,
        HashSet<(AVColorPrimaries, AVColorTransferCharacteristic, AVColorSpace)>? colors = null)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* stream = input.GetVideoStream();
        using var decoder = new CodecContext(Codec.FindDecoderById(stream->codecpar->codec_id));
        decoder.FillParameters(new CodecParameters(stream->codecpar));
        decoder.PacketTimeBase = stream->time_base;
        FFmpegException.Check(FF.avcodec_open2(decoder, FF.avcodec_find_decoder(stream->codecpar->codec_id), null));
        int frames = 0, withMetadata = 0;
        using var frame = new Frame();
        void Receive()
        {
            while (FF.avcodec_receive_frame(decoder, frame) >= 0)
            {
                frames++;
                AVFrame* raw = frame;
                colors?.Add((raw->color_primaries, raw->color_trc, raw->colorspace));
                if (FF.av_frame_get_side_data(frame, AVFrameSideDataType.AV_FRAME_DATA_DOVI_METADATA) != null)
                    withMetadata++;
                frame.Unref();
            }
        }
        foreach (var packet in input.ReadPackets())
        {
            if (packet.StreamIndex != stream->index)
                continue;
            FF.avcodec_send_packet(decoder, packet);
            Receive();
        }
        FF.avcodec_send_packet(decoder, null);
        Receive();
        return (frames, withMetadata);
    }

    private static unsafe void AssertDolbyConfiguration(string path, string container, byte profile, byte compatibility)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* stream = input.GetVideoStream();
        var record = FrameAccurateVideoEncoder.DolbyVisionConfiguration(stream->codecpar);
        Assert.True(record.HasValue, "DOVI configuration record");
        Assert.Equal(profile, record.Value.Profile);
        Assert.Equal(compatibility, record.Value.Compatibility);
        if (container != "mp4")
            return;
        // 基础层不兼容（Profile 5）为 dvh1，兼容 HDR10 的 8.1 与兼容 HLG 的 8.4 保留 hvc1。
        Assert.Equal(compatibility == 0 ? 0x31687664u : 0x31637668u, stream->codecpar->codec_tag);
        // 原始与重编码参数集同在一个样本描述中，它带有配置盒：profile 不超过 7 为 dvcC，8 起为 dvvC。
        var box = profile <= 7 ? "dvcC"u8.ToArray() : "dvvC"u8.ToArray();
        var file = File.ReadAllBytes(path);
        var stsd = FindBox(file, ["moov", "trak", "mdia", "minf", "stbl", "stsd"]);
        var size = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(stsd));
        var body = file.AsSpan(stsd, size);
        var entries = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(body[12..]);
        var dvcc = 0;
        for (var i = body.IndexOf(box); i >= 0; i = body[(i + 4)..].IndexOf(box) is var next and >= 0 ? i + 4 + next : -1)
            dvcc++;
        Console.WriteLine($"DoVi mp4: stsd entries {entries}, configuration boxes {dvcc}");
        Assert.Equal(1u, entries);
        Assert.Equal((int)entries, dvcc);
    }

    /// <summary>读取时间窗口内全部视频包的 PTS（显示顺序），不解码。</summary>
    private static unsafe List<long> SourceFramePts(string path, double from, double to)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* stream = input.GetVideoStream();
        var origin = stream->start_time;
        var scale = stream->time_base.den / (double)stream->time_base.num;
        input.SeekFrame(origin + (long)(from * scale), stream->index);
        var result = new List<long>();
        foreach (var packet in input.ReadPackets())
        {
            if (packet.StreamIndex != stream->index || packet.Pts == FF.AV_NOPTS_VALUE)
                continue;
            if (packet.Pts > origin + (long)(to * scale))
                break;
            result.Add(packet.Pts);
        }
        result.Sort();
        // 去掉开头可能不完整的 GOP 预读，只取完整窗口内的帧。
        return result.Where(value => value >= origin + (long)((from + 1) * scale)).ToList();
    }

    /// <summary>按 8 像素间隔采样亮度平面，供 PSNR 比较；只保留满足条件的帧。</summary>
    private static unsafe SortedDictionary<long, ushort[]> Luma(string path, long seekPts, Func<long, bool> keep)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* stream = input.GetVideoStream();
        if (seekPts != long.MinValue)
        {
            // 预读范围包含流起点时直接顺序解码，避免时间定位漏掉 TS 的首个参考帧。
            var from = seekPts - stream->time_base.den / stream->time_base.num * 3;
            if (from > stream->start_time)
                input.SeekFrame(from, stream->index);
        }
        using var decoder = new CodecContext(Codec.FindDecoderById(stream->codecpar->codec_id));
        decoder.FillParameters(new CodecParameters(stream->codecpar));
        decoder.PacketTimeBase = stream->time_base;
        FFmpegException.Check(FF.avcodec_open2(decoder, FF.avcodec_find_decoder(stream->codecpar->codec_id), null));
        var result = new SortedDictionary<long, ushort[]>();
        using var frame = new Frame();
        void Receive()
        {
            while (FF.avcodec_receive_frame(decoder, frame) >= 0)
            {
                AVFrame* raw = frame;
                if (keep(raw->pts))
                {
                    var wide = (AVPixelFormat)raw->format == AVPixelFormat.AV_PIX_FMT_YUV420P10LE;
                    var samples = new List<ushort>();
                    for (var y = 0; y < raw->height; y += 8)
                    for (var x = 0; x < raw->width; x += 8)
                    {
                        var row = raw->data[0] + y * raw->linesize[0];
                        samples.Add(wide ? ((ushort*)row)[x] : (ushort)(row[x] << 2));
                    }
                    result[raw->pts] = samples.ToArray();
                }
                frame.Unref();
            }
        }
        foreach (var packet in input.ReadPackets())
        {
            if (packet.StreamIndex != stream->index)
                continue;
            FF.avcodec_send_packet(decoder, packet);
            Receive();
            // 源素材只需要定位点附近的 6 个参考帧。
            if (seekPts != long.MinValue && result.Count >= 6)
                break;
        }
        FF.avcodec_send_packet(decoder, null);
        Receive();
        return result;
    }

    private static double Psnr(ushort[] a, ushort[] b)
    {
        double error = 0;
        for (var i = 0; i < a.Length; i++)
            error += (a[i] - b[i]) * (double)(a[i] - b[i]);
        return 10 * Math.Log10(1023.0 * 1023.0 / Math.Max(error / a.Length, 1e-9));
    }

    [NativeMediaFact("frameaccurate")]
    public async Task SplicesOpenGopMpeg2()
    {
        // GOP 24 帧，第一个之后均为开放 GOP：每个 I 帧后有 3 个参考上一 GOP 的前导 B 帧；隔行上场优先。
        var source = Fixture("mpeg2.ts");
        var frames = DecodeFrames(source);
        foreach (var (start, end, expectCopy) in new (int, int?, bool)[]
                 {
                     (40, 160, true),  // 跨 GOP：复制起点的前导 B 帧并入头段重编码
                     (30, 40, false),  // 同一 GOP
                     (48, 95, true),   // 起点即开放 GOP 的 I 帧；终点落在下一个 I 帧的前导 B 帧上（尾段预热）
                     (47, 47, false),  // 单个前导 B 帧
                     (200, null, true)
                 })
        {
            var output = Temporary("mpeg2.ts");
            try
            {
                var service = new FrameAccurateExportService();
                await service.ExportAsync(new FrameAccurateExportRequest(output,
                    [new FrameAccurateExportSegment(source, frames[start], end is { } e ? frames[e] : null, Settings(source))]));
                Assert.Equal(Enumerable.Range(start, (end ?? frames.Count - 1) - start + 1), DecodeNumbers(output));
                var report = Assert.Single(service.Reports);
                Assert.Equal(expectCopy, report.CopiedPackets > 0);
                if (report.CopyStartPts is { } copyStart)
                    AssertSlicesCopied(source, output, copyStart, report.CopyEndPts);
                AssertTimestamps(output, audioTolerance: 1152 / 48000.0);
                AssertFieldFlags(output, FieldFlags(source).Single());
            }
            finally { File.Delete(output); }
        }
        var merged = Temporary("mpeg2.ts");
        try
        {
            var settings = Settings(source);
            await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(merged,
            [
                new FrameAccurateExportSegment(source, frames[30], frames[80], settings),
                new FrameAccurateExportSegment(source, frames[100], frames[150], settings.Snapshot())
            ]));
            Assert.Equal(Enumerable.Range(30, 51).Concat(Enumerable.Range(100, 51)), DecodeNumbers(merged));
            AssertTimestamps(merged, audioTolerance: 1152 / 48000.0);
        }
        finally { File.Delete(merged); }
    }

    /// <summary>
    /// MPEG-2 软下拉：重新编码的画面保留源画面的重复标记、场序与逐行标志，显示时间和时长与源一致，复制区逐字节不变。
    /// 覆盖隔行序列中的重复场、逐行序列中的重复帧，以及重编码段跨过电影与隔行视频交界的混编素材。
    /// </summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("mpeg2-pulldown.ts", 40, 160)]
    [InlineData("mpeg2-pulldown.ts", 41, 162)]
    [InlineData("mpeg2-pulldown.ts", 29, 34)]
    [InlineData("mpeg2-pulldown.ts", 59, 59)]
    [InlineData("mpeg2-pulldown.mkv", 40, 239)]
    [InlineData("mpeg2-pulldown.mp4", 43, 161)]
    [InlineData("mpeg2-pulldown.mp4", 41, 120)]
    [InlineData("mpeg2-pulldown.mp4", 41, 123)]
    [InlineData("mpeg2-pulldown-frames.ts", 40, 160)]
    [InlineData("mpeg2-pulldown-frames.ts", 41, 163)]
    [InlineData("mpeg2-pulldown-mixed.ts", 97, 191)]
    [InlineData("mpeg2-pulldown-mixed.ts", 97, 104)]
    [InlineData("mpeg2-pulldown-mixed.ts", 40, 101)]
    [InlineData("mpeg2-pulldown-mixed.ts", 187, 250)]
    [InlineData("mpeg2-pulldown-mixed.ts", 110, 150)]
    public async Task KeepsMpeg2SoftPulldown(string name, int start, int end)
    {
        var source = Fixture(name);
        var frames = DecodeFrames(source);
        var output = Temporary(name);
        try
        {
            var service = new FrameAccurateExportService();
            await service.ExportAsync(new FrameAccurateExportRequest(output,
                [new FrameAccurateExportSegment(source, frames[start], frames[end], Settings(source))]));
            var report = Assert.Single(service.Reports);
            Assert.Equal(Enumerable.Range(start, end - start + 1), DecodeNumbers(output));
            var expected = Repeats(source).GetRange(start, end - start + 1);
            var actual = Repeats(output);
            Assert.Equal(expected.Select(frame => frame.Flags), actual.Select(frame => frame.Flags));
            // MKV 的时间精度为 1 毫秒。
            for (var i = 0; i < expected.Count; i++)
                Assert.Equal(expected[i].Seconds - expected[0].Seconds, actual[i].Seconds - actual[0].Seconds,
                    name.EndsWith("mkv", StringComparison.Ordinal) ? 0.0011 : 0.00003);
            if (report.CopyStartPts is { } copyStart)
                AssertSlicesCopied(source, output, copyStart, report.CopyEndPts);
            if (name.EndsWith("ts", StringComparison.Ordinal))
                AssertTimestamps(output, audioTolerance: 1152 / 48000.0);
            Assert.Equal(DeclaredMpeg2FrameRates(source), DeclaredMpeg2FrameRates(output));
            if (name.EndsWith("mp4", StringComparison.Ordinal))
                Assert.Equal(Repeats(source)[end + 1].Seconds - expected[0].Seconds, Mp4VideoDuration(output), 0.0011);
        }
        finally { File.Delete(output); }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task MergesMpeg2SoftPulldownSegments()
    {
        var source = Fixture("mpeg2-pulldown.ts");
        var frames = DecodeFrames(source);
        var output = Temporary("mpeg2-pulldown.ts");
        try
        {
            var settings = Settings(source);
            await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(output,
            [
                new FrameAccurateExportSegment(source, frames[31], frames[90], settings),
                new FrameAccurateExportSegment(source, frames[130], frames[201], settings.Snapshot())
            ]));
            Assert.Equal(Enumerable.Range(31, 60).Concat(Enumerable.Range(130, 72)), DecodeNumbers(output));
            var flags = Repeats(source).Select(frame => frame.Flags).ToList();
            Assert.Equal(flags.GetRange(31, 60).Concat(flags.GetRange(130, 72)), Repeats(output).Select(frame => frame.Flags));
            AssertTimestamps(output, audioTolerance: 1152 / 48000.0);
        }
        finally { File.Delete(output); }
    }

    /// <summary>按显示顺序读出各画面的时间（秒）与重复次数、逐行、首场标志。</summary>
    internal static unsafe List<(double Seconds, (int Repeat, bool Interlaced, bool TopFirst) Flags)> Repeats(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* stream = input.GetVideoStream();
        using var decoder = new CodecContext(Codec.FindDecoderById(stream->codecpar->codec_id));
        decoder.FillParameters(new CodecParameters(stream->codecpar));
        FFmpegException.Check(FF.avcodec_open2(decoder, FF.avcodec_find_decoder(stream->codecpar->codec_id), null));
        var result = new List<(double, (int, bool, bool))>();
        using var frame = new Frame();
        void Receive()
        {
            while (FF.avcodec_receive_frame(decoder, frame) >= 0)
            {
                AVFrame* raw = frame;
                result.Add((raw->pts * (double)stream->time_base.num / stream->time_base.den,
                    (raw->repeat_pict, (raw->flags & (1 << 3)) != 0, (raw->flags & (1 << 4)) != 0)));
                frame.Unref();
            }
        }
        foreach (var packet in input.ReadPackets())
        {
            if (packet.StreamIndex != stream->index)
                continue;
            FFmpegException.Check(FF.avcodec_send_packet(decoder, packet));
            Receive();
        }
        FF.avcodec_send_packet(decoder, null);
        Receive();
        return result;
    }

    /// <summary>MP4 视频轨（首条轨道）编辑列表给出的显示总长（秒），精度为 1 毫秒。</summary>
    internal static double Mp4VideoDuration(string path)
    {
        var data = File.ReadAllBytes(path).AsSpan();
        var movie = data[data.LastIndexOf("moov"u8)..];
        var scale = BinaryPrimitives.ReadUInt32BigEndian(movie[(movie.IndexOf("mvhd"u8) + 16)..]);
        var edits = movie[(movie.IndexOf("elst"u8) + 8)..];
        long total = 0;
        for (var i = 0; i < BinaryPrimitives.ReadInt32BigEndian(edits); i++)
            total += BinaryPrimitives.ReadUInt32BigEndian(edits[(4 + 12 * i)..]);
        return total / (double)scale;
    }

    /// <summary>码流中全部序列头声明的帧率。</summary>
    private static unsafe HashSet<(int, int)?> DeclaredMpeg2FrameRates(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        var video = input.GetVideoStream().Index;
        var result = new HashSet<(int, int)?>();
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* raw = packet;
            if (packet.StreamIndex == video && VideoBitstream.ReadMpeg2Sequence(new ReadOnlySpan<byte>(raw->data, raw->size)) is { } units)
                result.Add(units.FrameRate);
        }
        return result;
    }

    /// <summary>
    /// MPEG-2 4:2:2 档次（广播制作与交换常用）：隔行下场优先的 Main 级别与逐行的 High 级别，均为开放 GOP。
    /// 重编码段的序列扩展沿用源的档次与级别（带转义位的 4:2:2 标识），像素格式不变；帧号连续、严格模式解码无错误，
    /// 复制区切片与源一致，隔行素材保持场序。
    /// </summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("mpeg2-422.ts", 20, 160)]
    [InlineData("mpeg2-422.ts", 7, 44)]
    [InlineData("mpeg2-422-hl.ts", 17, 80)]
    public async Task SplicesMpeg2Profile422(string name, int start, int end)
    {
        var source = Fixture(name);
        var frames = DecodeFrames(source);
        var output = Temporary(name);
        try
        {
            Assert.Equal(FrameAccurateSupport.Supported, CheckSupport(source, Settings(source)));
            var service = new FrameAccurateExportService();
            await service.ExportAsync(new FrameAccurateExportRequest(output,
                [new FrameAccurateExportSegment(source, frames[start], frames[end], Settings(source))]));
            var report = Assert.Single(service.Reports);
            Assert.True(report.CopiedPackets > 0);
            Assert.True(frames[start] < report.CopyStartPts);
            Assert.Equal(Enumerable.Range(start, end - start + 1), Decode(output, out var errors).Select(frame => frame.Number));
            Assert.Equal(0, errors);
            // 输出开头是重编码段：它的序列扩展与源一致（Main 级别 0x85、High 级别 0x82）。
            var profileLevel = Mpeg2ProfileLevel(source);
            Assert.Equal(name.Contains("hl", StringComparison.Ordinal) ? 0x82 : 0x85, profileLevel);
            Assert.Equal(profileLevel, Mpeg2ProfileLevel(output));
            Assert.Equal(StreamFormat(source), StreamFormat(output));
            Assert.Equal(AVPixelFormat.AV_PIX_FMT_YUV422P, StreamFormat(output).Format);
            AssertSlicesCopied(source, output, report.CopyStartPts!.Value, report.CopyEndPts);
            AssertTimestamps(output, audioTolerance: 1152 / 48000.0);
            if (!name.Contains("hl", StringComparison.Ordinal))
                AssertFieldFlags(output, FieldFlags(source).Single());
        }
        finally { File.Delete(output); }
    }

    /// <summary>第一个视频包中序列扩展的档次与级别字节（含转义位）。</summary>
    private static unsafe int Mpeg2ProfileLevel(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* stream = input.GetVideoStream();
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* p = packet;
            if (p->stream_index != stream->index)
                continue;
            var data = new ReadOnlySpan<byte>(p->data, p->size);
            for (var i = 0; i + 5 < data.Length; i++)
            {
                if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1 && data[i + 3] == 0xB5 && data[i + 4] >> 4 == 1)
                    return (data[i + 4] & 0x0F) << 4 | data[i + 5] >> 4;
            }
            throw new InvalidDataException("第一个视频包没有序列扩展。");
        }
        throw new InvalidDataException("没有视频包。");
    }

    /// <summary>
    /// 逐行刷新（只有 P 画面上的恢复点，没有 I 帧与 IDR）：以恢复点为复制起点，头段从起点之前 12 秒的恢复点解码后重新编码。
    /// H.264 头段改写到源参数集上并以 IDR 开始，复制区切片的 frame_num 与 POC 接续头段（逐行素材为 CABAC、8x8 变换、
    /// POC 类型 2、frame_num 只有 5 位会回绕；隔行素材为 MBAFF、CAVLC、POC 类型 0、带 pic_struct）；
    /// MPEG-2 头段的序列头与源一致，复制起点不结束序列（源声明 low_delay）。
    /// 输出严格解码无错、帧号与源相同；复制区的画面在一个刷新周期（25 帧）后与源连续解码逐帧相同，之前也接近源；
    /// 复制区的切片除编号外与源相同。导出前的时间戳检查不报错。
    /// </summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("gradual-refresh.ts", 340, 520)]
    [InlineData("gradual-refresh-mbaff.ts", 333, 470)]
    [InlineData("mpeg2-refresh-numbered.ts", 330, 520)]
    public async Task SplicesGradualRefreshAtRecoveryPoints(string name, int start, int end)
    {
        var source = Fixture(name);
        var frames = Decode(source, out _, explode: false);
        var output = Temporary(name);
        try
        {
            Assert.Equal(FrameAccurateSupport.Supported, CheckSupport(source, Settings(source)));
            var request = new FrameAccurateExportRequest(output,
                [new FrameAccurateExportSegment(source, frames[start].Pts, frames[end].Pts, Settings(source))]);
            // 导出前的时间戳检查（界面在选择保存位置之前调用）同样以恢复点为随机访问点，不因找不到 I 帧而报错。
            var service = new FrameAccurateExportService();
            Assert.False(await service.NeedsTimestampNormalizationAsync(request, default));
            await service.ExportAsync(request);
            var report = Assert.Single(service.Reports);
            Assert.True(report.CopiedPackets > 0);
            var copyIndex = frames.FindIndex(frame => frame.Pts == report.CopyStartPts) - start;
            Assert.InRange(copyIndex, 1, 25);
            var expected = frames.Skip(start).Take(end - start + 1).Select(frame => frame.Number).ToList();
            Assert.Equal(expected, Decode(output, out var errors).Select(frame => frame.Number));
            Assert.Equal(0, errors);
            Assert.Equal(expected, Decode(output, out errors, fresh: true).Select(frame => frame.Number));
            Assert.Equal(0, errors);
            // MPEG-2 素材是随机噪声（编码器在 VBV 限制下无法高画质重编码），只核对刷新周期之后逐帧相同。
            AssertRefreshPictures(source, output, frames[start].Pts, copyIndex, 25,
                name.StartsWith("mpeg2", StringComparison.Ordinal) ? double.NegativeInfinity : 30);
            if (name.StartsWith("mpeg2", StringComparison.Ordinal))
            {
                AssertSlicesCopied(source, output, report.CopyStartPts!.Value, report.CopyEndPts);
                AssertMpeg2SingleSequence(source, output);
                AssertTimestamps(output, audioTolerance: 1152 / 48000.0);
            }
            else
            {
                AssertRenumberedSlices(source, output, report.CopyStartPts!.Value, report.CopyEndPts, copyIndex);
                AssertTimestamps(output);
            }
            if (name.Contains("mbaff", StringComparison.Ordinal))
                AssertFieldFlags(output, FieldFlags(source).Single());
        }
        finally { File.Delete(output); }
    }

    /// <summary>
    /// 逐行刷新的规划：起点恰在恢复点上时头段至少要有一个画面，复制从下一个恢复点开始；
    /// 起止之间没有足够远的恢复点时整段重新编码；多片段合并（含保留到文件末尾）帧号连续、严格解码无错。
    /// </summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("gradual-refresh.ts")]
    [InlineData("mpeg2-refresh-numbered.ts")]
    public async Task PlansGradualRefreshSplices(string name)
    {
        var source = Fixture(name);
        var frames = Decode(source, out _, explode: false);
        var refresh = RecoveryPoints(source);
        var settings = Settings(source);
        // 恢复点在预滚之后的第一个与第二个。
        var first = frames.FindIndex(frame => frame.Pts == refresh.First(pts => pts > frames[320].Pts));
        var second = frames.FindIndex(frame => frame.Pts == refresh.First(pts => pts > frames[first].Pts));
        var output = Temporary(name);
        try
        {
            var service = new FrameAccurateExportService();
            await service.ExportAsync(new FrameAccurateExportRequest(output,
                [new FrameAccurateExportSegment(source, frames[first].Pts, frames[first + 60].Pts, settings)]));
            Assert.Equal(frames[second].Pts, Assert.Single(service.Reports).CopyStartPts);
            Assert.Equal(frames.Skip(first).Take(61).Select(frame => frame.Number), DecodeNumbers(output));

            service = new FrameAccurateExportService();
            await service.ExportAsync(new FrameAccurateExportRequest(output,
                [new FrameAccurateExportSegment(source, frames[first + 2].Pts, frames[second - 1].Pts, settings)]));
            Assert.Equal(0, Assert.Single(service.Reports).CopiedPackets);
            Assert.Equal(frames.Skip(first + 2).Take(second - first - 2).Select(frame => frame.Number), DecodeNumbers(output));

            service = new FrameAccurateExportService();
            await service.ExportAsync(new FrameAccurateExportRequest(output,
            [
                new FrameAccurateExportSegment(source, frames[first + 5].Pts, frames[first + 70].Pts, settings),
                new FrameAccurateExportSegment(source, frames[first + 100].Pts, null, settings.Snapshot())
            ]));
            Assert.All(service.Reports, segment => Assert.True(segment.CopiedPackets > 0));
            Assert.Equal(frames.Skip(first + 5).Take(66).Concat(frames.Skip(first + 100)).Select(frame => frame.Number),
                DecodeNumbers(output));
        }
        finally { File.Delete(output); }
    }

    /// <summary>
    /// 可选的真实逐行刷新素材（环境变量给出完整路径）：广播 H.264（场编码、3 个参考帧、POC 类型 0、带 HRD 与 pic_struct、
    /// 有 MMCO、恢复点间隔不规则）与 MPEG-2 4:2:2（场编码、low_delay、自定义量化矩阵）。在文件开头、中部与末尾附近各剪切 10 秒（短素材按时长收拢位置）：
    /// 确有复制区，画面数与源相同，头段与复制区画面接近源连续解码的结果，复制区在 8 秒内与之完全一致。
    /// </summary>
    [NativeRuntimeFact("TSCUTTER_GRADUAL_REFRESH_H264_SAMPLE")]
    public Task SplicesRealH264GradualRefresh() =>
        SpliceRealGradualRefresh(Environment.GetEnvironmentVariable("TSCUTTER_GRADUAL_REFRESH_H264_SAMPLE")!, "h264");

    [NativeRuntimeFact("TSCUTTER_GRADUAL_REFRESH_MPEG2_SAMPLE")]
    public Task SplicesRealMpeg2GradualRefresh() =>
        SpliceRealGradualRefresh(Environment.GetEnvironmentVariable("TSCUTTER_GRADUAL_REFRESH_MPEG2_SAMPLE")!, "mpeg2");

    /// <summary>
    /// 设置 TSCUTTER_FRAME_ACCURATE_KEEP_DIR 时保留各位置的输出（gradual-refresh-h264-1.ts 等），并写出逐帧对比
    /// （gradual-refresh-h264-1.csv：PTS、头段或复制区、与源连续解码的 PSNR、是否完全相同），供外部工具检查。
    /// 参考画面从剪切起点之前 20 秒定位后连续解码（超过刷新周期，起点之后的画面完整）。
    /// </summary>
    private static async Task SpliceRealGradualRefresh(string source, string kind)
    {
        var settings = Settings(source);
        long first, duration;
        unsafe
        {
            using var input = FormatContext.OpenInputUrl(source);
            input.LoadStreamInfo();
            AVStream* stream = input.GetVideoStream();
            first = stream->start_time;
            duration = stream->duration > 0 ? stream->duration
                : (long)(((AVFormatContext*)input)->duration / 1_000_000.0 * 90000);
        }
        const long second = 90000;
        // 开头（预滚之后）、中部与末尾附近；短素材收进 [13 秒, 末尾前 10.5 秒]，相距不足 2 秒的位置合并。
        var targets = new List<long>();
        foreach (var offset in new[] { 20 * second, duration * 45 / 100, duration - 20 * second })
        {
            var clamped = Math.Min(Math.Max(offset, 13 * second), duration - 21 * second / 2);
            if (clamped >= 13 * second && targets.All(existing => Math.Abs(existing - clamped) >= 2 * second))
                targets.Add(clamped);
        }
        Assert.NotEmpty(targets);
        for (var index = 0; index < targets.Count; index++)
        {
            var target = first + targets[index];
            var reference = DecodePictures(source, target, target + 10 * second, seek: target - 20 * second);
            var pts = reference.Keys.Order().ToList();
            var (start, end) = (pts[0], pts[^1]);
            var output = Temporary(source);
            try
            {
                var service = new FrameAccurateExportService();
                await service.ExportAsync(new FrameAccurateExportRequest(output,
                    [new FrameAccurateExportSegment(source, start, end, settings)]));
                var report = Assert.Single(service.Reports);
                var keep = Environment.GetEnvironmentVariable("TSCUTTER_FRAME_ACCURATE_KEEP_DIR");
                if (keep is { Length: > 0 })
                    File.Copy(output, Path.Combine(keep, $"gradual-refresh-{kind}-{index + 1}.ts"), overwrite: true);
                Assert.True(report.CopiedPackets > 0);
                var actual = DecodePictures(output, long.MinValue, long.MaxValue);
                Assert.Equal(pts, actual.Keys.Order());
                var copyStart = report.CopyStartPts!.Value;
                if (keep is { Length: > 0 })
                    File.WriteAllLines(Path.Combine(keep, $"gradual-refresh-{kind}-{index + 1}.csv"), actual.OrderBy(pair => pair.Key)
                        .Select(pair => FormattableString.Invariant(
                            $"{pair.Key},{(pair.Key >= copyStart ? "copy" : "head")},{Psnr(reference[pair.Key].Samples, pair.Value.Samples):F2},{reference[pair.Key].Hash == pair.Value.Hash}")));
                Assert.All(actual, pair => Assert.True(Psnr(reference[pair.Key].Samples, pair.Value.Samples) > 30,
                    $"{pair.Key}: {Psnr(reference[pair.Key].Samples, pair.Value.Samples):F1} dB"));
                var copied = actual.Where(pair => pair.Key >= copyStart).OrderBy(pair => pair.Key).ToList();
                var identical = copied.FindIndex(pair => pair.Key >= copyStart + 8 * second);
                Assert.True(identical >= 0);
                Assert.All(copied.Skip(identical), pair => Assert.Equal(reference[pair.Key].Hash, pair.Value.Hash));
            }
            finally { File.Delete(output); }
        }
    }

    /// <summary>
    /// 头段与复制区的画面与源连续解码的结果比较（按输出中的序号对齐 from 起的源画面）：头段接近源；
    /// 复制区开头接近源（PSNR 高于 minimumPsnr），经过 period 个画面后逐帧相同。
    /// </summary>
    private static void AssertRefreshPictures(string source, string output, long from, int copyIndex, int period,
        double minimumPsnr)
    {
        var reference = DecodePictures(source, from, long.MaxValue).OrderBy(pair => pair.Key).Select(pair => pair.Value).ToList();
        var actual = DecodePictures(output, long.MinValue, long.MaxValue).OrderBy(pair => pair.Key).Select(pair => pair.Value).ToList();
        Assert.True(reference.Count >= actual.Count);
        for (var i = 0; i < actual.Count; i++)
        {
            if (i >= copyIndex + period)
                Assert.True(reference[i].Hash == actual[i].Hash, $"picture {i} differs after the refresh period");
            else
            {
                var psnr = Psnr(reference[i].Samples, actual[i].Samples);
                Assert.True(psnr > minimumPsnr, $"picture {i}: {psnr:F1} dB");
            }
        }
    }

    /// <summary>
    /// 按 PTS 解码画面：亮度平面的哈希与亮度样本（高清画面每 4 个像素取一个，PSNR 用）；只保留 [from, to] 内的画面，
    /// seconds 不为空时只读开头这么长的视频；seek 不为空时先定位到该时间，读到 to 之后一秒为止。
    /// </summary>
    private static unsafe Dictionary<long, (ulong Hash, ushort[] Samples)> DecodePictures(string path, long from, long to,
        int? seconds = null, long? seek = null)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* stream = input.GetVideoStream();
        if (seek is { } position)
            input.SeekFrame(position, stream->index);
        using var decoder = new CodecContext(Codec.FindDecoderById(stream->codecpar->codec_id));
        decoder.FillParameters(new CodecParameters(stream->codecpar));
        decoder.PacketTimeBase = stream->time_base;
        FFmpegException.Check(FF.avcodec_open2(decoder, FF.avcodec_find_decoder(stream->codecpar->codec_id), null));
        var result = new Dictionary<long, (ulong, ushort[])>();
        var step = stream->codecpar->width >= 1280 ? 4 : 1;
        long first = long.MinValue;
        using var frame = new Frame();
        void Receive()
        {
            while (FF.avcodec_receive_frame(decoder, frame) >= 0)
            {
                AVFrame* raw = frame;
                if (raw->pts >= from && raw->pts <= to)
                {
                    var hash = 14695981039346656037UL;
                    var samples = new List<ushort>();
                    for (var y = 0; y < raw->height; y++)
                    {
                        var row = raw->data[0] + y * raw->linesize[0];
                        for (var x = 0; x < raw->width; x++)
                        {
                            hash = (hash ^ row[x]) * 1099511628211UL;
                            if (y % step == 0 && x % step == 0)
                                samples.Add((ushort)(row[x] << 2));
                        }
                    }
                    result[raw->pts] = (hash, samples.ToArray());
                }
                frame.Unref();
            }
        }
        foreach (var packet in input.ReadPackets())
        {
            if (packet.StreamIndex != stream->index)
                continue;
            if (first == long.MinValue)
                first = packet.Pts;
            if (seconds is { } limit && packet.Pts - first > limit * (long)stream->time_base.den / stream->time_base.num)
                break;
            if (seek is not null && to != long.MaxValue && packet.Pts > to + stream->time_base.den / stream->time_base.num)
                break;
            FF.avcodec_send_packet(decoder, packet);
            Receive();
        }
        FF.avcodec_send_packet(decoder, null);
        Receive();
        return result;
    }

    /// <summary>逐行刷新的恢复点（H.264 首个切片为 P 的关键包，MPEG-2 带序列头的 P 帧）的 PTS。</summary>
    private static unsafe List<long> RecoveryPoints(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* stream = input.GetVideoStream();
        var codec = stream->codecpar->codec_id;
        var result = new List<long>();
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* raw = packet;
            if (raw->stream_index == stream->index && (codec == AVCodecID.AV_CODEC_ID_MPEG2VIDEO || (raw->flags & 1) != 0) &&
                KeyFrameTypeReader.Read(new ReadOnlySpan<byte>(raw->data, raw->size), codec) == KeyFrameTypeReader.RecoveryPoint)
                result.Add(raw->pts);
        }
        return result;
    }

    /// <summary>
    /// H.264 逐行刷新衔接的码流：输出以源参数集与 IDR 开始（同一个编码视频序列，没有其他参数集），
    /// 复制区的切片除 frame_num 与 pic_order_cnt_lsb 外与源逐位相同，首个复制画面的 frame_num 接续头段的画面数。
    /// </summary>
    private static unsafe void AssertRenumberedSlices(string source, string output, long copyStart, long? copyEnd, int headPictures)
    {
        var sourceSets = new H264Splice.ParameterSets();
        var expected = new List<byte[]>();
        using (var input = FormatContext.OpenInputUrl(source))
        {
            input.LoadStreamInfo();
            AVStream* stream = input.GetVideoStream();
            var copying = false;
            foreach (var packet in input.ReadPackets())
            {
                if (packet.StreamIndex != stream->index)
                    continue;
                AVPacket* raw = packet;
                var data = new ReadOnlySpan<byte>(raw->data, raw->size);
                foreach (var range in VideoBitstream.SplitNals(data, 0))
                    sourceSets.Add(data[range]);
                copying |= raw->pts == copyStart;
                if (copying && raw->pts == copyEnd)
                    break;
                if (copying)
                    expected.AddRange(Slices(packet, 0, false));
            }
        }
        var outputSets = new H264Splice.ParameterSets();
        var actual = new List<byte[]>();
        var types = new List<int>();
        using (var input = FormatContext.OpenInputUrl(output))
        {
            input.LoadStreamInfo();
            AVStream* stream = input.GetVideoStream();
            foreach (var packet in input.ReadPackets())
            {
                if (packet.StreamIndex != stream->index)
                    continue;
                AVPacket* raw = packet;
                var data = new ReadOnlySpan<byte>(raw->data, raw->size);
                foreach (var range in VideoBitstream.SplitNals(data, 0))
                {
                    types.Add(data[range][0] & 0x1F);
                    outputSets.Add(data[range]);
                }
                actual.AddRange(Slices(packet, 0, false));
            }
        }
        // 输出开头：源参数集之后是 IDR，整个输出中只有这一个 IDR。
        Assert.Equal(5, types.First(type => type is 1 or 5));
        Assert.Equal(1, types.Count(type => type == 5));
        var copied = actual.Skip(actual.Count - expected.Count).ToList();
        var mmco = new List<H264Splice.Mmco>();
        for (var i = 0; i < expected.Count; i++)
        {
            var (sourceBits, _) = Masked(expected[i], sourceSets);
            var (outputBits, outputHeader) = Masked(copied[i], outputSets);
            Assert.True(sourceBits.AsSpan().SequenceEqual(outputBits), $"copied slice {i} differs");
            if (i == 0)
                Assert.Equal(headPictures % outputHeader.Sps.MaxFrameNum, outputHeader.FrameNum);
        }

        (byte[] Bits, H264Splice.SliceHeader Header) Masked(byte[] nal, H264Splice.ParameterSets sets)
        {
            var rbsp = new byte[nal.Length];
            var length = H264Splice.Unescape(nal.AsSpan(1), rbsp);
            Assert.True(H264Splice.TryParseSlice(rbsp.AsSpan(0, length), nal[0], sets, mmco, out var header));
            void Clear(int position, int count)
            {
                for (var bit = position; bit < position + count; bit++)
                    rbsp[bit >> 3] &= (byte)~(0x80 >> (bit & 7));
            }
            Clear(header.FrameNumBit, header.Sps.Log2MaxFrameNum);
            if (header.Sps.PocType == 0)
                Clear(header.PocLsbBit, header.Sps.Log2MaxPocLsb);
            return (rbsp.AsSpan(0, length).ToArray(), header);
        }
    }

    /// <summary>MPEG-2 逐行刷新衔接：输出中没有 sequence_end_code，头段的序列头与序列扩展与源相同（只有量化矩阵可以不同）。</summary>
    private static unsafe void AssertMpeg2SingleSequence(string source, string output)
    {
        VideoBitstream.Mpeg2SequenceUnits? First(string path, out bool sequenceEnd)
        {
            using var input = FormatContext.OpenInputUrl(path);
            input.LoadStreamInfo();
            AVStream* stream = input.GetVideoStream();
            VideoBitstream.Mpeg2SequenceUnits? units = null;
            sequenceEnd = false;
            foreach (var packet in input.ReadPackets())
            {
                if (packet.StreamIndex != stream->index)
                    continue;
                AVPacket* raw = packet;
                var data = new ReadOnlySpan<byte>(raw->data, raw->size);
                units ??= VideoBitstream.ReadMpeg2Sequence(data);
                // 文件末尾的结束码属于整个码流，不在衔接处。
                var end = data.IndexOf((ReadOnlySpan<byte>)[0, 0, 1, 0xB7]);
                sequenceEnd |= end >= 0 && end + 4 < data.Length;
            }
            return units;
        }
        var expected = First(source, out _)!;
        var actual = First(output, out var sequenceEnd)!;
        Assert.False(sequenceEnd);
        Assert.Equal(expected.Header.AsSpan(4, 7).ToArray(), actual.Header.AsSpan(4, 7).ToArray());
        Assert.Equal(expected.Header[11] & 0xFC, actual.Header[11] & 0xFC);
        // 序列扩展的起始码与 6 字节内容（之后可能是下一起始码的前导零）。
        Assert.Equal(expected.Extension.AsSpan(0, 10).ToArray(), actual.Extension.AsSpan(0, 10).ToArray());
        Assert.True(actual.LowDelay);
    }

    [NativeMediaFact("frameaccurate")]
    public async Task KeepsInterlacedFieldOrder()
    {
        // 隔行 H.264（MBAFF，上场优先）按完整帧剪切；重编码段保持隔行与场序。
        var source = Fixture("interlaced.ts");
        var frames = DecodeFrames(source);
        foreach (var (start, end) in new[] { (10, 80), (30, 35) })
        {
            var output = Temporary("interlaced.ts");
            try
            {
                var service = new FrameAccurateExportService();
                await service.ExportAsync(new FrameAccurateExportRequest(output,
                    [new FrameAccurateExportSegment(source, frames[start], frames[end], Settings(source))]));
                Assert.Equal(Enumerable.Range(start, end - start + 1), DecodeNumbers(output));
                AssertTimestamps(output);
                AssertFieldFlags(output, FieldFlags(source).Single());
            }
            finally { File.Delete(output); }
        }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task ReencodedSpsDeclaresTheSourceFrameRate()
    {
        // 有的播放器只按码流开头的 SPS 确定帧率：重编码段与源一样声明固定或可变帧率，固定帧率时帧率与源相同。
        foreach (var name in new[] { "interlaced.ts", "interlaced-fixed-rate.ts" })
        {
            var source = Fixture(name);
            var expected = Assert.Single(DeclaredFrameDurations(source));
            var frames = DecodeFrames(source);
            var output = Temporary(name);
            try
            {
                var service = new FrameAccurateExportService();
                await service.ExportAsync(new FrameAccurateExportRequest(output,
                    [new FrameAccurateExportSegment(source, frames[10], frames[80], Settings(source))]));
                Assert.True(Assert.Single(service.Reports).EncodedFrames > 0);
                Assert.Equal(expected, Assert.Single(DeclaredFrameDurations(output)));
            }
            finally { File.Delete(output); }
        }
        Assert.Null(Assert.Single(DeclaredFrameDurations(Fixture("interlaced.ts"))));
        Assert.NotNull(Assert.Single(DeclaredFrameDurations(Fixture("interlaced-fixed-rate.ts"))));
    }

    /// <summary>码流中各 SPS 声明的固定帧时长（秒）；没有声明固定帧率的 SPS 记为 null。</summary>
    private static unsafe HashSet<double?> DeclaredFrameDurations(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* stream = input.GetVideoStream();
        var result = new HashSet<double?>();
        foreach (var packet in input.ReadPackets())
        {
            if (packet.StreamIndex != stream->index)
                continue;
            AVPacket* raw = packet;
            var data = new ReadOnlySpan<byte>(raw->data, raw->size);
            foreach (var range in VideoBitstream.SplitNals(data, 0))
                if ((data[range][0] & 0x1F) == 7)
                    result.Add(H264Splice.ReadTiming(data[range]) is { FixedFrameRate: true } timing
                        ? 2.0 * timing.NumUnitsInTick / timing.TimeScale : null);
        }
        return result;
    }

    [NativeMediaFact("frameaccurate")]
    public async Task CutsFieldPairsSharingOnePes()
    {
        // 场编码（PAFF）的一帧两个场同在一个 PES，第二场解复用后没有时间戳：
        // 起点在 GOP 中间（片头重新编码后复制到末尾）、恰好一个完整 GOP（全部复制）、首尾都重新编码且中间复制。
        var source = Fixture("field-pair-pes.ts");
        var frames = DecodeFrames(source);
        foreach (var (start, end) in new (int, int?)[] { (30, null), (25, 49), (10, 60) })
        {
            var output = Temporary("field-pair-pes.ts");
            try
            {
                var service = new FrameAccurateExportService();
                await service.ExportAsync(new FrameAccurateExportRequest(output,
                    [new FrameAccurateExportSegment(source, frames[start], end is { } e ? frames[e] : null, Settings(source))]));
                Assert.Equal(Enumerable.Range(start, (end ?? frames.Count - 1) - start + 1), DecodeNumbers(output));
                var report = Assert.Single(service.Reports);
                Assert.True(report.CopiedPackets > 0);
                Assert.Equal(start % 25 == 0 && end is { } last && (last + 1) % 25 == 0, report.EncodedFrames == 0);
                AssertSlicesCopied(source, output, report.CopyStartPts!.Value, report.CopyEndPts);
                AssertTimestamps(output);
                AssertFieldFlags(output, FieldFlags(source).Single());
            }
            finally { File.Delete(output); }
        }
    }

    /// <summary>输出每一帧的隔行/场序标志（AV_FRAME_FLAG_INTERLACED、TOP_FIELD_FIRST）都与源一致。</summary>
    private static void AssertFieldFlags(string path, int expected)
    {
        var flags = FieldFlags(path);
        Assert.Equal(expected, Assert.Single(flags));
        Assert.NotEqual(0, expected);
    }

    private static unsafe HashSet<int> FieldFlags(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* stream = input.GetVideoStream();
        using var decoder = new CodecContext(Codec.FindDecoderById(stream->codecpar->codec_id));
        decoder.FillParameters(new CodecParameters(stream->codecpar));
        FFmpegException.Check(FF.avcodec_open2(decoder, FF.avcodec_find_decoder(stream->codecpar->codec_id), null));
        using var frame = new Frame();
        var flags = new HashSet<int>();
        var count = 0;
        foreach (var packet in input.ReadPackets())
        {
            if (packet.StreamIndex != stream->index)
                continue;
            FFmpegException.Check(FF.avcodec_send_packet(decoder, packet));
            while (FF.avcodec_receive_frame(decoder, frame) >= 0)
            {
                AVFrame* raw = frame;
                flags.Add(raw->flags & (3 << 3));
                frame.Unref();
            }
            // 真实素材只需检查开头若干帧。
            if (++count > 600)
                break;
        }
        FF.avcodec_send_packet(decoder, null);
        while (FF.avcodec_receive_frame(decoder, frame) >= 0)
        {
            AVFrame* raw = frame;
            flags.Add(raw->flags & (3 << 3));
            frame.Unref();
        }
        return flags;
    }

    [NativeMediaFact("frameaccurate")]
    public async Task KeepsFramesAcrossTsTimestampWrap()
    {
        // 33 位 PTS 约在第 92 帧回绕；跨回绕和回绕后单 GOP 内的范围都必须精确。
        var source = Fixture("wrap.ts");
        var frames = DecodeFrames(source);
        foreach (var (start, end) in new[] { (60, 140), (90, 99), (100, 124) })
        {
            var output = Temporary("wrap.ts");
            try
            {
                await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(output,
                    [new FrameAccurateExportSegment(source, frames[start], frames[end], Settings(source))]));
                Assert.Equal(Enumerable.Range(start, end - start + 1), DecodeNumbers(output));
                AssertTimestamps(output);
            }
            finally { File.Delete(output); }
        }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task MergesSegmentsOfTheSameSource()
    {
        foreach (var name in new[] { "h264.ts", "h264.mp4", "h264.mkv" })
        {
            var source = Fixture(name);
            var frames = Decode(source, out _);
            var output = Temporary(name);
            try
            {
                var settings = Settings(source);
                var check = name.EndsWith(".ts") ? new ExportTsCheckSession(output) : null;
                await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(output,
                [
                    new FrameAccurateExportSegment(source, frames[40].Pts, frames[100].Pts, settings),
                    new FrameAccurateExportSegment(source, frames[150].Pts, frames[230].Pts, settings.Snapshot()),
                    new FrameAccurateExportSegment(source, frames[240].Pts, frames[240].Pts, settings.Snapshot())
                ]), checkSession: check);
                if (check is not null)
                {
                    // 导出检测分析的是封装器写出的最终字节，结论须与对成品文件的独立分析一致且无错误。
                    check.Complete();
                    var reference = await new TsStreamAnalyzer().AnalyzeAsync(output);
                    Assert.Equal(TsExportCheckState.Completed, check.State);
                    Assert.Equal(new FileInfo(output).Length, check.Result!.FileSize);
                    Assert.Equal(reference.PacketCount, check.Result.PacketCount);
                    Assert.Equal(0, check.Result.TotalErrorCount);
                    Assert.Equal(reference.TotalErrorCount, check.Result.TotalErrorCount);
                    Assert.Equal(reference.TotalWarningCount, check.Result.TotalWarningCount);
                }
                var decoded = Decode(output, out var errors);
                Assert.Equal(0, errors);
                Assert.Equal(Enumerable.Range(40, 61).Concat(Enumerable.Range(150, 81)).Append(240),
                    decoded.Select(frame => frame.Number));
                AssertTimestamps(output);
            }
            finally { File.Delete(output); }
        }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task RejectsUnsupportedStructuresBeforeWriting()
    {
        // 4:4:4 H.264（High 4:4:4 Predictive 档次）不支持，在写文件前说明原因。
        var chroma = Fixture("h264-444.mp4");
        var chromaFrames = Decode(chroma, out _);
        var output = Temporary("h264-444.mp4");
        var error = await Assert.ThrowsAsync<FrameAccurateExportException>(() => new FrameAccurateExportService().ExportAsync(
            new FrameAccurateExportRequest(output, [new FrameAccurateExportSegment(chroma,
                chromaFrames[10].Pts, chromaFrames[40].Pts, Settings(chroma))])));
        Assert.Equal(FrameAccurateSupport.Codec, error.Support);
        Assert.False(File.Exists(output));
    }

    /// <summary>
    /// 相机 MOV 的 PCM 音频不带 chan 原子，声道布局只有声道数；MP4 的 PCM（ipcm）必须声明布局，否则写文件头时报“参数无效”。
    /// 智能剪辑与关键帧剪辑输出 MP4 时按声道数补默认布局（双声道为立体声），MKV 本来就不需要布局。
    /// </summary>
    [NativeMediaFact("frameaccurate")]
    public async Task FillsTheUnspecifiedPcmChannelLayout()
    {
        var source = Fixture("pcm-no-layout.mov");
        using (var input = FormatContext.OpenInputUrl(source))
        {
            input.LoadStreamInfo();
            var layout = input.Streams[1].Codecpar!.ChLayout;
            Assert.Equal(AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC, layout.order);
            Assert.Equal(2, layout.nb_channels);
        }
        var frames = Decode(source, out _).OrderBy(frame => frame.Pts).ToList();
        foreach (var container in new[] { "mp4", "mkv", "mov" })
        {
            var smart = Temporary("out." + container);
            var key = Temporary("out." + container);
            try
            {
                var settings = Settings(source);
                settings.Container = container;
                await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(smart,
                    [new FrameAccurateExportSegment(source, frames[10].Pts, frames[70].Pts, settings)]));
                Assert.Equal(Enumerable.Range(10, 61), DecodeNumbers(smart));
                await new RemuxExportService().ExportAsync(new RemuxExportRequest(key, [new RemuxExportSegment(source, 1, 3,
                    new RemuxExportSettings
                    {
                        Container = container, ReferenceVideoIndex = 0, TimelineOriginSeconds = 0, StreamIndices = [0, 1]
                    })]));
                foreach (var output in new[] { smart, key })
                {
                    using var result = FormatContext.OpenInputUrl(output);
                    result.LoadStreamInfo();
                    var audio = Assert.Single(result.Streams, stream => stream.Codecpar!.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO);
                    Assert.Equal(AVCodecID.AV_CODEC_ID_PCM_S24LE, audio.Codecpar!.CodecId);
                    Assert.Equal(2, audio.Codecpar.ChLayout.nb_channels);
                    Assert.Contains(result.ReadPackets(), packet => packet.StreamIndex == audio.Index);
                }
            }
            finally
            {
                File.Delete(smart);
                File.Delete(key);
            }
        }
    }

    /// <summary>
    /// H.264 High 4:2:2（广播交换常用）：8 位逐行 MP4（闭合 GOP）；10 位 50p 开放 GOP——B 帧金字塔，I 帧之后紧跟作参考的前导 B 帧，
    /// SPS 不声明重排序深度；8 位隔行（MBAFF）开放 GOP；HEVC 4:2:2 的 10 位 TS 与 8 位 MP4。剪切后档次与像素格式不变，严格模式解码无错、帧号连续，确有复制区；
    /// 不沿用探测得到的重排序深度解码（播放器从文件开头打开）也不丢帧。开放 GOP 素材的复制起点确实带有作参考的前导画面。
    /// </summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264-422.mp4", 10, 60, false)]
    // 复制起点为第 50 帧的 I 帧：其后紧跟作参考的前导 B 帧（带取消 I 帧之前画面的 MMCO）。
    [InlineData("h264-422-10bit.ts", 30, 330, true)]
    [InlineData("h264-422-10bit.ts", 51, 249, false)]
    [InlineData("h264-422-10bit.ts", 0, 399, false)]
    [InlineData("h264-422-interlaced.ts", 20, 250, false)]
    [InlineData("h264-422-interlaced.ts", 7, 99, false)]
    // HEVC 格式范围扩展 4:2:2（Main 4:2:2 10 档次）：10 位 TS 带 RADL 前导画面，8 位 MP4 为 hvc1。
    [InlineData("hevc-422.ts", 17, 160, false)]
    [InlineData("hevc-422.ts", 30, 99, false)]
    [InlineData("hevc-422-8bit.mp4", 33, 170, false)]
    public async Task Splices422Video(string name, int start, int end, bool leadingReference)
    {
        var source = Fixture(name);
        var frames = DecodeFrames(source);
        var output = Temporary(name);
        try
        {
            var service = new FrameAccurateExportService();
            await service.ExportAsync(new FrameAccurateExportRequest(output,
                [new FrameAccurateExportSegment(source, frames[start], frames[end], Settings(source))]));
            var report = Assert.Single(service.Reports);
            Assert.True(report.CopiedPackets > 0);
            Assert.Equal(Enumerable.Range(start, end - start + 1), Decode(output, out var errors).Select(frame => frame.Number));
            Assert.Equal(0, errors);
            // 有重编码片头时，输出从重编码段的 SPS 开始（复制起点为文件开头时与源文件相同，不在此列）。
            if (frames[start] < report.CopyStartPts)
            {
                Assert.Equal(Enumerable.Range(start, end - start + 1),
                    Decode(output, out errors, fresh: true).Select(frame => frame.Number));
                Assert.Equal(0, errors);
            }
            Assert.Equal(StreamFormat(source), StreamFormat(output));
            if (leadingReference)
                Assert.True(HasLeadingReference(source, report.CopyStartPts!.Value));
            AssertTimestamps(output);
            if (name.Contains("interlaced", StringComparison.Ordinal))
                AssertFieldFlags(output, FieldFlags(source).Single());
        }
        finally { File.Delete(output); }
    }

    /// <summary>
    /// AV1 与 VP9（在线视频站常见）：显示的关键帧作为衔接点，复制区的样本与源逐字节一致
    /// （AV1 含隐藏帧与 show_existing_frame，VP9 含带隐藏替代参考帧的超帧）；AV1 重编码段以编码器自己的序列头开始、
    /// 复制区沿用源的序列头，VP9 每个关键帧自带完整帧头；帧号连续、严格模式解码无错误，音频（Opus）随之复制。
    /// </summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("av1.mp4", 40, 160)]
    [InlineData("av1.mp4", 13, 77)]
    [InlineData("av1.mp4", 0, 199)]
    [InlineData("av1.mkv", 31, 130)]
    [InlineData("av1-10bit.mkv", 17, 140)]
    [InlineData("vp9.mp4", 40, 160)]
    [InlineData("vp9.mp4", 13, 77)]
    [InlineData("vp9.mp4", 0, 199)]
    [InlineData("vp9.mkv", 31, 130)]
    [InlineData("vp9-10bit.mkv", 17, 140)]
    public async Task SplicesAv1AndVp9(string name, int start, int end)
    {
        var source = Fixture(name);
        var frames = DecodeFrames(source);
        var output = Temporary(name);
        try
        {
            Assert.Equal(FrameAccurateSupport.Supported, CheckSupport(source, Settings(source)));
            var service = new FrameAccurateExportService();
            await service.ExportAsync(new FrameAccurateExportRequest(output,
                [new FrameAccurateExportSegment(source, frames[start], frames[end], Settings(source))]));
            var report = Assert.Single(service.Reports);
            Assert.True(report.CopiedPackets > 0);
            Assert.Equal(Enumerable.Range(start, end - start + 1), Decode(output, out var errors).Select(frame => frame.Number));
            Assert.Equal(0, errors);
            Assert.Equal(StreamFormat(source), StreamFormat(output));
            var copied = UnitsByPts(source, report.CopyStartPts!.Value, report.CopyEndPts);
            var written = UnitsByPts(output, long.MinValue, null);
            Assert.NotEmpty(copied);
            Assert.All(copied, unit => Assert.Contains(written, item => item.SequenceEqual(unit)));
            // VP9 复制区确实包含超帧（末尾为超帧索引）；AV1 重编码段用三层参考结构，每个样本最多三帧（含隐藏帧），编码器只缓存少量画面。
            if (name.StartsWith("vp9", StringComparison.Ordinal))
                Assert.Contains(copied, unit => (unit[^1] & 0xE0) == 0xC0);
            else
                Assert.All(written.Where(unit => !copied.Exists(item => item.SequenceEqual(unit))), unit => Assert.InRange(Av1FrameCount(unit), 1, 3));
            AssertTimestamps(output, audioTolerance: 0.03);
        }
        finally { File.Delete(output); }
    }

    /// <summary>AV1 时间单元（各 OBU 都带长度）中帧的数量，含隐藏帧与 show_existing_frame。</summary>
    private static int Av1FrameCount(ReadOnlySpan<byte> unit)
    {
        var count = 0;
        while (!unit.IsEmpty)
        {
            // OBU 类型 3 为帧头，6 为帧头与数据合在一起的帧。
            if (((unit[0] >> 3) & 0x0F) is 3 or 6)
                count++;
            var offset = (unit[0] & 0x04) != 0 ? 2 : 1;
            var size = 0;
            for (var shift = 0; ; shift += 7)
            {
                var value = unit[offset++];
                size |= (value & 0x7F) << shift;
                if ((value & 0x80) == 0)
                    break;
            }
            unit = unit[(offset + size)..];
        }
        return count;
    }

    /// <summary>显示时间在 [from, to) 内的视频包（AV1 时间单元、VP9 样本）数据。</summary>
    private static unsafe List<byte[]> UnitsByPts(string path, long from, long? to)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* stream = input.GetVideoStream();
        var result = new List<byte[]>();
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* p = packet;
            if (p->stream_index != stream->index || p->pts < from || to is { } end && p->pts >= end)
                continue;
            result.Add(new ReadOnlySpan<byte>(p->data, p->size).ToArray());
        }
        return result;
    }

    /// <summary>
    /// HEVC 录像丢失参考画面后，后面的画面虽在文件中却解不出来：起点选在这些画面上时，从之后第一个能解码的画面开始；
    /// 终点附近解不出来的画面不影响导出。输出的画面与直接解码来源得到的相同，音频与画面仍然对齐。
    /// </summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData(28, 120, false)]
    [InlineData(29, 60, false)]
    [InlineData(33, 120, false)]
    [InlineData(48, 120, false)]
    [InlineData(49, 74, false)]
    [InlineData(10, 36, false)]
    [InlineData(10, 48, false)]
    [InlineData(10, 49, false)]
    [InlineData(10, 52, false)]
    [InlineData(48, 52, false)]
    [InlineData(29, 60, true)]
    [InlineData(33, 120, true)]
    [InlineData(10, 36, true)]
    [InlineData(10, 49, true)]
    [InlineData(10, 52, true)]
    [InlineData(48, 52, true)]
    public async Task CutsAtUndecodablePictures(int start, int end, bool corrupt)
    {
        var damaged = Temporary(".ts");
        var output = Temporary(".ts");
        try
        {
            // 编号 30 的参考画面整个丢失，或切片头损坏并标为传输错误（显示时间没有缺口），
            // 到下一个关键帧（编号 50）之前引用它的画面都解不出来。
            var frames = DecodeFrames(Fixture("hevc-cra.ts"));
            if (corrupt)
                CorruptPicture(Fixture("hevc-cra.ts"), damaged, frames[30]);
            else
                RemovePackets(Fixture("hevc-cra.ts"), damaged, frames[30], null);
            var decodable = Decode(damaged, out _, explode: false).Select(frame => frame.Number).ToList();
            Assert.DoesNotContain(29, decodable);

            await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(output,
                [new(damaged, frames[start], frames[end], Settings(damaged))]));

            Assert.Equal(decodable.Where(number => number >= start && number <= end),
                Decode(output, out _, explode: false).Select(frame => frame.Number));
            AssertTimestamps(output);
        }
        finally { File.Delete(damaged); File.Delete(output); }
    }

    /// <summary>
    /// 时间戳跳变之后的第一个关键帧属于开放 GOP 时，它的前导画面解不出来，从前导画面开始的片段改从关键帧开始；
    /// 终点在跳变之后的第一个 GOP 内时，该 GOP 从关键帧单独解码。
    /// </summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData(3, 160)]
    [InlineData(40, 150)]
    [InlineData(149, 190)]
    [InlineData(149, 160)]
    public async Task CutsAroundOpenGroupAfterClockJump(int start, int end)
    {
        var damaged = Temporary(".ts");
        var output = Temporary(".ts");
        try
        {
            // 去掉编号 50 至 149 的关键帧与画面，编号 150 的关键帧紧接在编号 48 的画面之后，编号 149 是它的前导画面。
            const long jump = 60 * 90000;
            var frames = DecodeFrames(Fixture("hevc-cra.ts"));
            RemovePackets(Fixture("hevc-cra.ts"), damaged, frames[50], frames[150], jump);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(output,
                [new(damaged, start < 50 ? frames[start] : frames[start] + jump, frames[end] + jump, Settings(damaged))]),
                cancellationToken: timeout.Token);

            Assert.Equal(Enumerable.Range(start, end - start + 1).Where(number => number is < 49 or > 149),
                Decode(output, out _, explode: false).Select(frame => frame.Number));
            AssertTimestamps(output, alignedStart: false);
        }
        finally { File.Delete(damaged); File.Delete(output); }
    }

    /// <summary>
    /// 从关键帧之间开始的高码率录像：第一份视频参数在 FFmpeg 默认的探测范围之后。参数仍能读全，智能剪辑可用，
    /// 切出的画面与完整的源文件相同；文件开头有多余字节时也一样。
    /// </summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts", 0)]
    [InlineData("hevc-hlg.ts", 0)]
    [InlineData("hevc-hlg.ts", 77)]
    [InlineData("mpeg2.ts", 0)]
    public async Task CutsTsWhoseVideoParametersArriveLate(string name, int prefix)
    {
        var source = Fixture(name);
        var frames = Decode(source, out _, explode: false);
        var (start, end) = (frames.Count / 2 + 7, frames.Count * 3 / 4);
        var late = Temporary(name);
        var output = Temporary(name);
        try
        {
            WriteLateVideoParameters(source, late, prefix);
            Assert.Equal(StreamFormat(source), StreamFormat(late));
            // 预览按已知的起始偏移打开，扩大探测时沿用同一偏移。
            using (var input = MediaInputFile.Open(late, static () => false, prefix))
            {
                input.LoadStreamInfo();
                Assert.True(input.GetVideoStream().Codecpar!.Width > 0);
                Assert.All(input.ReadPackets().Take(50).Where(packet => packet.Position >= 0),
                    packet => Assert.Equal(prefix, packet.Position % 188));
            }
            Assert.Equal(FrameAccurateSupport.Supported, CheckSupport(late, Settings(late)));
            var service = new FrameAccurateExportService();
            await service.ExportAsync(new FrameAccurateExportRequest(output,
                [new FrameAccurateExportSegment(late, frames[start].Pts, frames[end].Pts, Settings(late))]));
            Assert.True(Assert.Single(service.Reports).EncodedFrames > 0);
            Assert.Equal(frames[start..(end + 1)].Select(frame => frame.Number), Decode(output, out var errors).Select(frame => frame.Number));
            Assert.Equal(0, errors);
            AssertTimestamps(output, audioTolerance: 1152 / 48000.0);
        }
        finally { File.Delete(late); File.Delete(output); }
    }

    /// <summary>
    /// 复制 TS，去掉第一个关键帧，并把第二个关键帧之前的各画面加大到共约 6 MB（这些画面缺少参数，本来就不能解码）；
    /// 开头另加 <paramref name="prefix"/> 个多余字节。
    /// </summary>
    internal static void WriteLateVideoParameters(string source, string target, int prefix)
    {
        const int addedPackets = 6_000_000 / 184;
        var keyFrames = KeyFramePts(source);
        RemovePackets(source, target, keyFrames[0], null);
        var packets = File.ReadAllBytes(target).Chunk(188).ToArray();
        var pictures = packets.Select((packet, index) => (Index: index, Pts: PicturePts(packet))).Where(entry => entry.Pts is not null).ToArray();
        var second = Array.FindIndex(pictures, entry => entry.Pts == keyFrames[1]);
        Assert.True(second > 0, "没有找到第二个关键帧。");
        var padded = pictures[..second].Select(entry => entry.Index).ToHashSet();
        var video = (packets[pictures[0].Index][1] & 0x1F) << 8 | packets[pictures[0].Index][2];
        var filler = new byte[188];
        Array.Fill(filler, (byte)0xFF);
        new byte[] { 0x47, (byte)(video >> 8), (byte)video, 0x10 }.CopyTo(filler, 0);
        var counter = 0;
        using var output = File.Create(target);
        output.Write(new byte[prefix]);
        for (var i = 0; i < packets.Length; i++)
        {
            Write(packets[i]);
            for (var added = 0; padded.Contains(i) && added < addedPackets / second; added++)
                Write(filler);
        }

        void Write(byte[] packet)
        {
            if (((packet[1] & 0x1F) << 8 | packet[2]) == video && (packet[3] & 0x10) != 0)
                packet[3] = (byte)(packet[3] & 0xF0 | counter++ & 15);
            output.Write(packet);
        }

        static long? PicturePts(byte[] packet) =>
            TsTimestampFieldCodec.TryLocatePesTimestamps(packet, out var offset, out _) &&
            packet.AsSpan(0, offset).IndexOf((ReadOnlySpan<byte>)[0, 0, 1, 0xE0]) >= 0
                ? TsTimestampFieldCodec.ReadPesTimestamp(packet.AsSpan(offset, 5)) : null;
    }

    private static List<long> KeyFramePts(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        var video = input.GetVideoStream().Index;
        var result = new List<long>();
        foreach (var packet in input.ReadPackets())
            if (packet.StreamIndex == video && (packet.Flags & ffmpeg.AV_PKT_FLAG_KEY) != 0)
                result.Add(packet.Pts);
        return result;
    }

    /// <summary>复制 TS，破坏 HEVC 画面 pts 的切片头，并给所在的传输包置传输错误标志。</summary>
    private static void CorruptPicture(string source, string target, long pts)
    {
        var data = File.ReadAllBytes(source);
        var found = false;
        for (var offset = 0; offset < data.Length && !found; offset += 188)
        {
            var packet = data.AsSpan(offset, 188);
            if (!TsTimestampFieldCodec.TryLocatePesTimestamps(packet, out var ptsOffset, out _) ||
                TsTimestampFieldCodec.ReadPesTimestamp(packet.Slice(ptsOffset, 5)) != pts)
                continue;
            for (var i = ptsOffset; i < packet.Length - 16 && !found; i++)
                if (packet[i..].StartsWith((ReadOnlySpan<byte>)[0, 0, 1]) && (packet[i + 3] >> 1 & 0x3F) < 32)
                {
                    packet.Slice(i + 5, 9).Fill(0xFF);
                    packet[1] |= 0x80;
                    found = true;
                }
        }
        Assert.True(found, "没有找到画面的切片头。");
        File.WriteAllBytes(target, data);
    }

    /// <summary>
    /// 复制 TS：end 为 null 时只去掉画面 first 的全部视频包；否则去掉画面 first 起、画面 end 之前的全部传输包，
    /// 之后的 PCR、PTS、DTS 加上 jump，模拟拼接留下的时钟跳变。
    /// </summary>
    private static void RemovePackets(string source, string target, long first, long? end, long jump = 0)
    {
        var video = 0;
        var removing = false;
        var removed = false;
        var result = new List<byte>();
        foreach (var packet in File.ReadAllBytes(source).Chunk(188))
        {
            var pid = (packet[1] & 0x1F) << 8 | packet[2];
            if (TsTimestampFieldCodec.TryLocatePesTimestamps(packet, out var ptsOffset, out _) &&
                (video == 0 && packet.AsSpan(0, ptsOffset).IndexOf((ReadOnlySpan<byte>)[0, 0, 1, 0xE0]) >= 0 || pid == video))
            {
                video = pid;
                var pts = TsTimestampFieldCodec.ReadPesTimestamp(packet.AsSpan(ptsOffset, 5));
                removing = pts == first || end is not null && removing && pts != end;
                removed |= removing;
            }
            if (removing && (end is not null || pid == video))
                continue;
            if (removed && jump != 0)
            {
                TsTimestampFieldCodec.RewritePcr(packet, jump);
                TsTimestampFieldCodec.RewritePesTimestamps(packet, jump);
            }
            result.AddRange(packet);
        }
        File.WriteAllBytes(target, [.. result]);
    }

    /// <summary>
    /// 接收中断的录制（信号丢失）：中断前最后一个 PES 不完整、时间戳向前跳变、恢复后从 GOP 中间开始（参考帧缺失）。
    /// 跨越中断、在中断前结束、从中断后第一个可解码画面开始，都能导出：输出画面与源文件连续解码得到的画面一一对应
    /// （按显示时间排列后帧号相同、时间间隔相同，原时间线中的跳变保留）。重编码时长按实际画面计算，
    /// 紧邻中断的切点不会因时间戳跳变被拒绝；中断处解码器输出顺序与时间戳不一致（中断前最后的画面晚于中断后的画面输出）时，
    /// 重编码按显示时间排列。
    /// </summary>
    [NativeMediaFact("frameaccurate")]
    public async Task CutsAroundSignalLoss()
    {
        var source = Fixture("h264-422-loss.ts");
        var frames = Decode(source, out _, explode: false).OrderBy(frame => frame.Pts).ToList();
        var gap = Enumerable.Range(1, frames.Count - 1).Single(i => frames[i].Pts - frames[i - 1].Pts > 2 * 3600);
        foreach (var (first, last) in new[] { (gap - 30, gap + 40), (gap, gap + 60), (gap - 50, gap - 1), (gap - 3, gap + 3) })
        {
            var output = Temporary("loss.ts");
            try
            {
                await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(output,
                    [new FrameAccurateExportSegment(source, frames[first].Pts, frames[last].Pts, Settings(source))]));
                var expected = frames.Skip(first).Take(last - first + 1).ToList();
                var decoded = Decode(output, out _, explode: false).OrderBy(frame => frame.Pts).ToList();
                Assert.Equal(expected.Select(frame => frame.Number), decoded.Select(frame => frame.Number));
                Assert.Equal(expected.Select(frame => frame.Pts - expected[0].Pts), decoded.Select(frame => frame.Pts - decoded[0].Pts));
                // 中断处同时丢失了一段音频（TS 中音频先于对应画面复用），输出音频从源文件中起点之后的第一个音频包开始。
                AssertTimestamps(output, alignedStart: false);
                Assert.Equal(FirstAudioAfter(source, expected[0].Pts) - Seconds(source, expected[0].Pts),
                    FirstAudioAfter(output, long.MinValue) - Seconds(output, decoded[0].Pts), 3);
            }
            finally { File.Delete(output); }
        }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task AudioDelayShiftsOnlyTheAudioTrack()
    {
        // 同一范围（片头片尾重编码、中间复制）分别不加与加 200 ms 音频延迟导出：音频相对视频推后 200 ms。
        const string name = "h264.ts";
        var source = Fixture(name);
        var frames = Decode(source, out _);
        async Task<double> AudioOffset(int delayMs)
        {
            var output = Temporary(name);
            try
            {
                var settings = Settings(source);
                settings.AudioDelayMs = delayMs;
                await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(output,
                    [new FrameAccurateExportSegment(source, frames[40].Pts, frames[200].Pts, settings)]));
                var decoded = Decode(output, out _);
                return FirstAudioAfter(output, long.MinValue) - Seconds(output, decoded[0].Pts);
            }
            finally { File.Delete(output); }
        }
        Assert.Equal(await AudioOffset(0) + 0.2, await AudioOffset(200), 3);
    }

    /// <summary>首个显示时间不早于视频时间戳 videoPts 的音频包时间（秒）。</summary>
    private static unsafe double FirstAudioAfter(string path, long videoPts)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVFormatContext* raw = input;
        var start = videoPts == long.MinValue ? double.MinValue : Seconds(path, videoPts);
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* p = packet;
            var stream = raw->streams[p->stream_index];
            if (stream->codecpar->codec_type != AVMediaType.AVMEDIA_TYPE_AUDIO || p->pts == FF.AV_NOPTS_VALUE)
                continue;
            var seconds = p->pts * (double)stream->time_base.num / stream->time_base.den;
            if (seconds >= start - 0.0005)
                return seconds;
        }
        throw new InvalidOperationException("no audio");
    }

    private static unsafe double Seconds(string path, long videoPts)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* stream = input.GetVideoStream();
        return videoPts * (double)stream->time_base.num / stream->time_base.den;
    }

    private static unsafe (int Profile, AVPixelFormat Format) StreamFormat(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* stream = input.GetVideoStream();
        return (stream->codecpar->profile, (AVPixelFormat)stream->codecpar->format);
    }

    /// <summary>解码顺序紧跟 splice 的包中，显示早于它（前导画面）且作参考的切片是否存在。</summary>
    private static unsafe bool HasLeadingReference(string path, long splice)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* stream = input.GetVideoStream();
        var found = false;
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* p = packet;
            if (p->stream_index != stream->index)
                continue;
            if (!found)
            {
                found = p->pts == splice;
                continue;
            }
            if (p->pts >= splice)
                return false;
            var data = new ReadOnlySpan<byte>(p->data, p->size);
            foreach (var range in VideoBitstream.EnumerateNals(data, 0))
                if ((data[range][0] & 0x1F) == 1 && (data[range][0] & 0x60) != 0)
                    return true;
        }
        return false;
    }

    /// <summary>
    /// 只有普通 I 帧（开放 GOP、前导 B 帧不作参考，与常见广播一致）的 H.264：复制区首个 I 帧改写为 IDR，
    /// 之后的 frame_num 重编号、删除指向 I 帧之前的 MMCO，前导画面并入片头重新编码。
    /// 严格模式解码无错误、帧号连续，且确实有复制区（不是整段重编码）。
    /// </summary>
    [NativeMediaTheory("frameaccurate")]
    // B 帧金字塔：I 帧之后的前导画面中有作参考的 B 帧，丢弃后其后画面重新编号；不能重新编号的 I 帧改用其他 I 帧衔接。
    [InlineData("open-gop.ts", 30, 120)]
    [InlineData("open-gop.ts", 60, 190)]
    [InlineData("open-gop-flat.ts", 30, 120)]
    [InlineData("open-gop-flat.ts", 49, 151)]
    [InlineData("open-gop-flat.ts", 50, 175)]
    [InlineData("open-gop-flat.mp4", 30, 120)]
    [InlineData("open-gop-cavlc.ts", 30, 120)]
    [InlineData("open-gop-cavlc.ts", 3, 199)]
    [InlineData("open-gop-mbaff.ts", 15, 100)]
    [InlineData("open-gop-mbaff.ts", 23, 61)]
    public async Task SplicesH264AtNonIdrIntraFrames(string name, int start, int end)
    {
        var source = Fixture(name);
        var frames = DecodeFrames(source);
        var output = Temporary(name);
        try
        {
            var service = new FrameAccurateExportService();
            await service.ExportAsync(new FrameAccurateExportRequest(output,
                [new FrameAccurateExportSegment(source, frames[start], frames[end], Settings(source))]));
            var decoded = Decode(output, out var errors);
            Assert.Equal(0, errors);
            Assert.Equal(Enumerable.Range(start, end - start + 1), decoded.Select(frame => frame.Number));
            AssertTimestamps(output);
            var report = Assert.Single(service.Reports);
            Assert.True(report.CopiedPackets > 0, "copy region");
            Assert.True(report.EncodedFrames < end - start + 1, "not fully re-encoded");
            if (name.Contains("mbaff"))
                AssertFieldFlags(output, FieldFlags(source).Single());
        }
        finally { File.Delete(output); }
    }

    /// <summary>
    /// 开放 GOP 合并多段：前一段在下一个关键帧之前的任意画面结束，接缝两侧仍相隔一帧，音频时间保持递增。
    /// 关键帧之后才读到的前导画面显示在关键帧之前，终点的下一帧要连同这些画面一起判断。
    /// </summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("open-gop.ts", 46, 51)]
    [InlineData("open-gop-flat.mp4", 46, 51)]
    [InlineData("hevc-cra.mp4", 46, 51)]
    [InlineData("hevc-cra.mkv", 46, 51)]
    [InlineData("mpeg2.ts", 43, 49)]
    public async Task JoinsClipsEndingBeforeOpenGroupWithoutPause(string name, int firstEnd, int lastEnd)
    {
        var source = Fixture(name);
        var frames = DecodeFrames(source);
        var settings = Settings(source);
        for (var end = firstEnd; end <= lastEnd; end++)
        {
            var output = Temporary(name);
            try
            {
                await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(output,
                [
                    new FrameAccurateExportSegment(source, frames[20], frames[end], settings.Snapshot()),
                    new FrameAccurateExportSegment(source, frames[130], frames[150], settings.Snapshot())
                ]));
                var decoded = Decode(output, out _, explode: false);
                Assert.Equal(Enumerable.Range(20, end - 19).Concat(Enumerable.Range(130, 21)), decoded.Select(frame => frame.Number));
                AssertTimestamps(output, audioTolerance: 1152 / 48000.0);
                var tick = Seconds(output, 1);
                for (var i = 1; i < decoded.Count; i++)
                    Assert.True(Math.Abs((decoded[i].Pts - decoded[i - 1].Pts) * tick - 0.04) < 0.0015,
                        $"end {end}: {(decoded[i].Pts - decoded[i - 1].Pts) * tick:F3}s before frame {decoded[i].Number}");
            }
            finally { File.Delete(output); }
        }
    }

    /// <summary>
    /// HEVC 开放 GOP（与常见 4K 广播一致，除开头外没有 IDR）：关键帧是 CRA，其后的 RASL 前导画面参考上一 GOP。
    /// 复制区从 CRA 开始，RASL 丢弃并随片头重新编码，CRA 改写为 BLA；尾段的 RASL 从上一个 CRA 起预热解码后重新编码。
    /// 严格模式解码无错误、帧号连续，不沿用探测延迟的解码也不丢帧；确有复制区，输出中有改写出的 BLA。
    /// 素材每 25 帧一个 CRA（显示第 25、50、75 帧……），其前一两帧是 RASL：起点或终点分别落在 RASL、CRA 本身、
    /// CRA 之后，以及 RASL 之前的最后一帧；多切片素材的 CRA 每个切片都要改写。
    /// </summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("hevc-cra.ts", 30, 120)]
    [InlineData("hevc-cra.ts", 13, 177)]
    [InlineData("hevc-cra.ts", 0, 199)]
    [InlineData("hevc-cra.ts", 24, 74)]
    [InlineData("hevc-cra.ts", 25, 75)]
    [InlineData("hevc-cra.ts", 26, 72)]
    [InlineData("hevc-cra.mp4", 30, 120)]
    [InlineData("hevc-cra.mkv", 30, 120)]
    [InlineData("hevc-cra.mkv", 24, 74)]
    [InlineData("hevc-cra-slices.ts", 30, 120)]
    [InlineData("hevc-cra-slices.ts", 24, 74)]
    public async Task SplicesHevcAtCra(string name, int start, int end)
    {
        var source = Fixture(name);
        var frames = DecodeFrames(source);
        var output = Temporary(name);
        try
        {
            Assert.Equal(FrameAccurateSupport.Supported, CheckSupport(source, Settings(source)));
            var service = new FrameAccurateExportService();
            await service.ExportAsync(new FrameAccurateExportRequest(output,
                [new FrameAccurateExportSegment(source, frames[start], frames[end], Settings(source))]));
            var report = Assert.Single(service.Reports);
            Assert.True(report.CopiedPackets > 0, "copy region");
            Assert.True(report.EncodedFrames < end - start + 1, "not fully re-encoded");
            Assert.Equal(Enumerable.Range(start, end - start + 1), DecodeNumbers(output));
            Assert.Equal(Enumerable.Range(start, end - start + 1),
                Decode(output, out var errors, fresh: true).Select(frame => frame.Number));
            Assert.Equal(0, errors);
            var bla = AssertBlaRewrite(output);
            // 起点为 0 时复制区从文件首个 IDR 开始，没有改写的 BLA；其余起点的复制区都从 CRA 开始。
            if (start > 0)
                Assert.True(bla > 0, "BLA");
            AssertTimestamps(output);
        }
        finally { File.Delete(output); }
    }

    /// <summary>
    /// HEVC 开放 GOP 的多段合并：每段复制区都从改写的 BLA 开始，段间帧号连续、严格解码无错误。
    /// TS 另开启起始时间归零：时间戳整体平移到从 0 开始，导出检测无错误，画面不变。
    /// </summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("hevc-cra.ts", false)]
    [InlineData("hevc-cra.ts", true)]
    [InlineData("hevc-cra.mkv", false)]
    [InlineData("hevc-cra-slices.ts", true)]
    public async Task MergesHevcCraSegments(string name, bool zeroStart)
    {
        var source = Fixture(name);
        var frames = DecodeFrames(source);
        var output = Temporary(name);
        (int Start, int End)[] ranges = [(10, 60), (90, 170)];
        try
        {
            var request = new FrameAccurateExportRequest(output, ranges.Select(range =>
                new FrameAccurateExportSegment(source, frames[range.Start], frames[range.End], Settings(source))).ToList());
            var service = new FrameAccurateExportService();
            var check = zeroStart ? new ExportTsCheckSession(output) : null;
            var setup = zeroStart
                ? new AudioRebuildSetup(null, source, output, check, null, TsOutputProcessing.ZeroStartTime) : null;
            TsOutputFile.Current = setup;
            try
            {
                await service.ExportAsync(request);
            }
            finally
            {
                TsOutputFile.Current = null;
            }
            check?.Complete();

            Assert.Equal(2, service.Reports.Count);
            Assert.All(service.Reports, report => Assert.True(report.CopiedPackets > 0, "copy region"));
            var expected = ranges.SelectMany(range => Enumerable.Range(range.Start, range.End - range.Start + 1)).ToList();
            Assert.Equal(expected, DecodeNumbers(output));
            Assert.Equal(expected, Decode(output, out var errors, fresh: true).Select(frame => frame.Number));
            Assert.Equal(0, errors);
            Assert.Equal(2, AssertBlaRewrite(output));
            AssertTimestamps(output);
            if (zeroStart)
            {
                Assert.Null(setup!.Error);
                Assert.Equal(TsExportCheckState.Completed, check!.State);
                Assert.Equal(0, check.Result!.TotalErrorCount);
                var timestamps = TsOutputProcessingWorkflowTests.Timestamps(await File.ReadAllBytesAsync(output), out _);
                Assert.Equal(0, timestamps.Min(item => item.Value));
            }
        }
        finally { File.Delete(output); }
    }

    /// <summary>
    /// 输出中改写出的 BLA：所在画面不再留有 CRA 切片（多切片时每个切片都已改写），
    /// 且 no_output_of_prior_pics_flag 为 0，衔接点之前尚未输出的画面不会被丢弃。返回含 BLA 的画面数。
    /// </summary>
    private static unsafe int AssertBlaRewrite(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* stream = input.GetVideoStream();
        // MP4/MKV 的附加数据是 hvcC（首字节为版本 1），样本为四字节长度前缀；TS 为 Annex B。
        var lengthSize = stream->codecpar->extradata_size > 0 && stream->codecpar->extradata[0] == 1 ? 4 : 0;
        var pictures = 0;
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* raw = packet;
            if (raw->stream_index != stream->index)
                continue;
            var data = new ReadOnlySpan<byte>(raw->data, raw->size);
            var bla = false;
            var cra = false;
            foreach (var range in VideoBitstream.EnumerateNals(data, lengthSize))
            {
                var nal = data[range];
                switch (VideoBitstream.NalType(nal, true))
                {
                    case 16:
                        bla = true;
                        Assert.Equal(0, nal[2] & 0x40);
                        break;
                    case 21:
                        cra = true;
                        break;
                }
            }
            Assert.False(bla && cra, "CRA slice left in a BLA picture");
            if (bla)
                pictures++;
        }
        return pictures;
    }

    /// <summary>
    /// 切片头解析与改写逐位正确：每个切片按原 frame_num、原标记重写后与原始 NAL 逐字节相同
    /// （覆盖 CABAC、CAVLC 与 MBAFF，含加权预测、参考列表修改与 MMCO）。
    /// </summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("open-gop-flat.ts")]
    [InlineData("open-gop-cavlc.ts")]
    [InlineData("open-gop-mbaff.ts")]
    [InlineData("open-gop.ts")]
    public unsafe void RewritesSliceHeadersBitExactly(string name)
    {
        using var input = FormatContext.OpenInputUrl(Fixture(name));
        input.LoadStreamInfo();
        AVStream* stream = input.GetVideoStream();
        var sets = new H264Splice.ParameterSets();
        var mmco = new List<H264Splice.Mmco>();
        var slices = 0;
        var withMarking = 0;
        foreach (var packet in input.ReadPackets())
        {
            if (packet.StreamIndex != stream->index)
                continue;
            AVPacket* raw = packet;
            var data = new ReadOnlySpan<byte>(raw->data, raw->size);
            foreach (var range in VideoBitstream.EnumerateNals(data, 0))
            {
                var nal = data[range];
                sets.Add(nal);
                if ((nal[0] & 0x1F) is not (1 or 5))
                    continue;
                var rbsp = new byte[nal.Length];
                var length = H264Splice.Unescape(nal[1..], rbsp);
                Assert.True(H264Splice.TryParseSlice(rbsp.AsSpan(0, length), nal[0], sets, mmco, out var header));
                var rewritten = new byte[length + 64];
                var size = H264Splice.RewriteSlice(rbsp.AsSpan(0, length), header, header.FrameNum, false, 0,
                    header.Adaptive ? mmco.ToList() : null, rewritten);
                var escaped = new byte[H264Splice.MaxEscapedLength(size)];
                var escapedLength = H264Splice.Escape(rewritten.AsSpan(0, size), escaped);
                Assert.Equal(nal[1..].ToArray(), escaped.AsSpan(0, escapedLength).ToArray());
                slices++;
                if (mmco.Count > 0)
                    withMarking++;
            }
        }
        Assert.True(slices >= 100);
        if (name is "open-gop-mbaff.ts" or "open-gop.ts")
            Assert.True(withMarking > 0);
    }

    [NativeMediaFact("frameaccurate")]
    public async Task MergesSegmentsSplicedAtNonIdrIntraFrames()
    {
        var source = Fixture("open-gop-flat.ts");
        var frames = DecodeFrames(source);
        var output = Temporary("open-gop-flat.ts");
        try
        {
            var service = new FrameAccurateExportService();
            await service.ExportAsync(new FrameAccurateExportRequest(output,
            [
                new FrameAccurateExportSegment(source, frames[30], frames[80], Settings(source)),
                new FrameAccurateExportSegment(source, frames[100], frames[160], Settings(source))
            ]));
            var decoded = Decode(output, out var errors);
            Assert.Equal(0, errors);
            Assert.Equal(Enumerable.Range(30, 51).Concat(Enumerable.Range(100, 61)), decoded.Select(frame => frame.Number));
            AssertTimestamps(output);
            Assert.All(service.Reports, report => Assert.True(report.CopiedPackets > 0));
        }
        finally { File.Delete(output); }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task CancellationLeavesNoOutput()
    {
        var source = Fixture("h264.ts");
        var frames = Decode(source, out _);
        var output = Temporary("h264.ts");
        using var cancellation = new CancellationTokenSource();
        // 首次进度在写完文件头后报告，此时取消会中断后续读写。
        var progress = new SynchronousProgress(_ => cancellation.Cancel());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new FrameAccurateExportService().ExportAsync(
            new FrameAccurateExportRequest(output, [new FrameAccurateExportSegment(source, frames[40].Pts, frames[300].Pts, Settings(source))]),
            progress, cancellation.Token));
        Assert.False(File.Exists(output));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(output)!, ".tscutter-*.tmp"));
    }

    private sealed class SynchronousProgress(Action<FrameAccurateExportProgress> handler) : IProgress<FrameAccurateExportProgress>
    {
        public void Report(FrameAccurateExportProgress value) => handler(value);
    }

    /// <summary>源素材的帧序号与显示顺序一致；返回按序号排列的原始 PTS。</summary>
    internal static List<long> DecodeFrames(string path)
    {
        var frames = Decode(path, out _);
        Assert.Equal(Enumerable.Range(0, frames.Count), frames.Select(frame => frame.Number));
        return frames.Select(frame => frame.Pts).ToList();
    }

    internal static List<int> DecodeNumbers(string path)
    {
        var frames = Decode(path, out var errors);
        Assert.Equal(0, errors);
        return frames.Select(frame => frame.Number).ToList();
    }

    private static string Temporary(string name) =>
        Path.Combine(Path.GetTempPath(), $"tscutter-frame-accurate-{Guid.NewGuid():N}{Path.GetExtension(name)}");

    /// <summary>
    /// 按显示顺序解码视频，读出每帧顶部条码中的帧序号；errors 统计解码错误和损坏帧。
    /// fresh 时不沿用探测得到的重排序深度，相当于播放器从文件开头打开、只按码流自身的声明输出画面。
    /// </summary>
    internal static unsafe List<(int Number, long Pts)> Decode(string path, out int errors, bool explode = true,
        bool fresh = false)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* stream = input.GetVideoStream();
        using var decoder = new CodecContext(Codec.FindDecoderById(stream->codecpar->codec_id));
        decoder.FillParameters(new CodecParameters(stream->codecpar));
        decoder.PacketTimeBase = stream->time_base;
        AVCodecContext* context = decoder;
        if (explode)
            context->err_recognition = 1 << 3; // AV_EF_EXPLODE：码流错误直接报错，不隐藏。
        if (fresh)
            context->has_b_frames = 0;
        FFmpegException.Check(FF.avcodec_open2(decoder, FF.avcodec_find_decoder(stream->codecpar->codec_id), null));
        var result = new List<(int, long)>();
        var failures = 0;
        using var frame = new Frame();
        void Receive()
        {
            while (FF.avcodec_receive_frame(decoder, frame) is var code && code >= 0)
            {
                AVFrame* raw = frame;
                if (raw->decode_error_flags != 0)
                    failures++;
                var row = raw->data[0] + 8 * raw->linesize[0];
                // 10 位格式每个样本占两字节，亮/暗阈值按位深缩放。
                var wide = (AVPixelFormat)raw->format is AVPixelFormat.AV_PIX_FMT_YUV420P10LE or AVPixelFormat.AV_PIX_FMT_YUV422P10LE;
                var number = 0;
                for (var bit = 0; bit < 16; bit++)
                {
                    var sum = 0;
                    for (var x = bit * 16 + 4; x < bit * 16 + 12; x++)
                        sum += wide ? ((ushort*)row)[x] : row[x];
                    if (sum / 8 > (wide ? 512 : 128))
                        number |= 1 << bit;
                }
                result.Add((number, raw->pts));
                frame.Unref();
            }
        }
        foreach (var packet in input.ReadPackets())
        {
            if (packet.StreamIndex != stream->index)
                continue;
            if (FF.avcodec_send_packet(decoder, packet) < 0)
                failures++;
            Receive();
        }
        FF.avcodec_send_packet(decoder, null);
        Receive();
        errors = failures;
        return result;
    }

    /// <summary>源复制区间内的切片 NAL 必须按原顺序、逐字节出现在输出中。</summary>
    private static unsafe void AssertSlicesCopied(string source, string output, long copyStart, long? copyEnd)
    {
        var expected = new List<byte[]>();
        using (var input = FormatContext.OpenInputUrl(source))
        {
            input.LoadStreamInfo();
            AVStream* stream = input.GetVideoStream();
            var hevc = stream->codecpar->codec_id == AVCodecID.AV_CODEC_ID_HEVC;
            var mpeg2 = stream->codecpar->codec_id == AVCodecID.AV_CODEC_ID_MPEG2VIDEO;
            var lengthSize = mpeg2 ? 0 : VideoBitstream.ReadParameterSets(new ReadOnlySpan<byte>(stream->codecpar->extradata,
                stream->codecpar->extradata_size), hevc, []);
            var copying = false;
            foreach (var packet in input.ReadPackets())
            {
                if (packet.StreamIndex != stream->index)
                    continue;
                if (packet.Pts == copyStart)
                    copying = true;
                if (copying && packet.Pts == copyEnd)
                    break;
                // MPEG-2 开放 GOP 复制起点之后的前导 B 帧不复制，由头段重编码。
                if (copying && mpeg2 && packet.Pts < copyStart)
                    continue;
                if (copying)
                    expected.AddRange(mpeg2 ? Pictures(packet) : Slices(packet, lengthSize, hevc));
            }
        }
        var actual = new List<byte[]>();
        using (var input = FormatContext.OpenInputUrl(output))
        {
            input.LoadStreamInfo();
            AVStream* stream = input.GetVideoStream();
            var hevc = stream->codecpar->codec_id == AVCodecID.AV_CODEC_ID_HEVC;
            var mpeg2 = stream->codecpar->codec_id == AVCodecID.AV_CODEC_ID_MPEG2VIDEO;
            var lengthSize = mpeg2 ? 0 : VideoBitstream.ReadParameterSets(new ReadOnlySpan<byte>(stream->codecpar->extradata,
                stream->codecpar->extradata_size), hevc, []);
            foreach (var packet in input.ReadPackets())
                if (packet.StreamIndex == stream->index)
                    actual.AddRange(mpeg2 ? Pictures(packet) : Slices(packet, lengthSize, hevc));
        }
        Assert.NotEmpty(expected);
        var first = actual.FindIndex(nal => nal.AsSpan().SequenceEqual(expected[0]));
        Assert.True(first >= 0, "copied region start not found");
        Assert.True(first + expected.Count <= actual.Count);
        for (var i = 0; i < expected.Count; i++)
            Assert.True(expected[i].AsSpan().SequenceEqual(actual[first + i]), $"slice {i} differs");
    }

    /// <summary>MPEG-2：从图像起始码起的图像头与全部条带（序列头、GOP 头不比较，复制起点的 GOP 头会改为闭合）。</summary>
    private static unsafe IEnumerable<byte[]> Pictures(Packet packet)
    {
        AVPacket* raw = packet;
        var data = new ReadOnlySpan<byte>(raw->data, raw->size);
        var picture = data.IndexOf((ReadOnlySpan<byte>)[0, 0, 1, 0]);
        if (picture < 0)
            return [];
        // 重编码段与复制段之间插入的 sequence_end_code 由解析器归到前一画面的包尾，不属于图像数据。
        var end = data.EndsWith((ReadOnlySpan<byte>)[0, 0, 1, 0xB7]) ? data.Length - 4 : data.Length;
        return [data[picture..end].ToArray()];
    }

    private static unsafe IEnumerable<byte[]> Slices(Packet packet, int lengthSize, bool hevc)
    {
        AVPacket* raw = packet;
        var data = new ReadOnlySpan<byte>(raw->data, raw->size);
        var result = new List<byte[]>();
        foreach (var range in VideoBitstream.SplitNals(data, lengthSize))
            if (IsSlice(VideoBitstream.NalType(data[range], hevc), hevc))
                result.Add(data[range].ToArray());
        return result;
    }

    /// <summary>VCL NAL：HEVC 为类型 0–31，H.264 为非 IDR 与 IDR 切片。</summary>
    private static bool IsSlice(int type, bool hevc) => hevc ? type is >= 0 and <= 31 : type is 1 or 5;

    /// <summary>
    /// 音视频轨道 DTS 严格递增、视频 PTS 不早于 DTS。alignedStart 时音频首包不早于视频起点，
    /// 且晚于视频起点不超过指定容差，默认为一个 AAC 帧（1024/48000 秒）。
    /// </summary>
    private static unsafe void AssertTimestamps(string output, double audioTolerance = 1024 / 48000.0, bool alignedStart = true)
    {
        using var input = FormatContext.OpenInputUrl(output);
        input.LoadStreamInfo();
        AVFormatContext* raw = input;
        var last = new Dictionary<int, long>();
        var first = new Dictionary<int, double>();
        var skip = new Dictionary<int, int>();
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* p = packet;
            var stream = raw->streams[p->stream_index];
            // 数据轨可重复时间戳，音视频的时序与同步检查不包含数据和字幕轨。
            if (stream->codecpar->codec_type is not (AVMediaType.AVMEDIA_TYPE_VIDEO or AVMediaType.AVMEDIA_TYPE_AUDIO))
                continue;
            var seconds = p->pts * (double)stream->time_base.num / stream->time_base.den;
            var seen = first.ContainsKey(p->stream_index);
            first[p->stream_index] = first.TryGetValue(p->stream_index, out var value) ? Math.Min(value, seconds) : seconds;
            // 音频 PES 与帧不对齐时，原样复制的首个 PES 以上一帧的后半截开头。解析器把这半帧拆成一个包并给它
            // PES 的时间戳，其后一帧读回的时间戳因此与再下一帧相同；这两个包不参与递增检查，起点仍按 PES 的时间戳。
            if (!seen && stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO && IsUndecodable(stream, p))
                skip[p->stream_index] = 2;
            if (skip.TryGetValue(p->stream_index, out var remaining) && remaining > 0)
            {
                skip[p->stream_index] = remaining - 1;
                continue;
            }
            // Matroska 不保存 DTS，读回的视频 DTS 由解复用器推测，不能据此判断；画面顺序由解码帧号核对。
            if (input.InputFormat!.Name.Contains("matroska") && stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO)
                continue;
            // TS 的 PES 头在 DTS 等于 PTS 时只写 PTS，读回时视为 DTS = PTS。
            if (p->dts == FF.AV_NOPTS_VALUE && input.InputFormat!.Name == "mpegts")
                p->dts = p->pts;
            Assert.NotEqual(FF.AV_NOPTS_VALUE, p->dts);
            if (last.TryGetValue(p->stream_index, out var previous))
                Assert.True(p->dts > previous, $"#{p->stream_index} dts {p->dts} <= {previous}");
            last[p->stream_index] = p->dts;
            if (stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO)
                Assert.True(p->pts >= p->dts);
        }
        var video = input.GetVideoStream().Index;
        if (!alignedStart)
            return;
        foreach (var (index, start) in first)
            Assert.True(start - first[video] >= -0.0005 && start - first[video] < audioTolerance + 0.0005,
                $"#{index} starts at {start}, video at {first[video]}");
    }

    /// <summary>解码器是否拒绝这个包（例如以上一帧的后半截开头的半帧）；没有解码器时视为可解码。</summary>
    private static unsafe bool IsUndecodable(AVStream* stream, AVPacket* packet)
    {
        var codec = FF.avcodec_find_decoder(stream->codecpar->codec_id);
        if (codec == null)
            return false;
        using var decoder = new CodecContext(Codec.FindDecoderById(stream->codecpar->codec_id));
        decoder.FillParameters(new CodecParameters(stream->codecpar));
        FFmpegException.Check(FF.avcodec_open2(decoder, codec, null));
        using var frame = new Frame();
        var result = FF.avcodec_send_packet(decoder, packet);
        if (result >= 0)
            result = FF.avcodec_receive_frame(decoder, frame);
        return result < 0 && result != FF.AVERROR_EAGAIN;
    }
}
