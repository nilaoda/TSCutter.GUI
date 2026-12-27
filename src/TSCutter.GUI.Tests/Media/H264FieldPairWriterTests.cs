using System.Security.Cryptography;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Media;
using TSCutter.GUI.Tests.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Utils.Media;
using Xunit;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.GUI.Tests.Media;

/// <summary>
/// H.264 场编码的录像写成 MP4、MKV 时一帧一个样本：两场分成两个样本会使记录的帧率加倍，
/// 与重编码的整帧接在一起时成为可变帧率。其他画面类型与编码的样本不变。
/// </summary>
public sealed class H264FieldPairWriterTests
{
    private const string FieldCoded = "field-pair-pes.ts";
    private static string Fixture(string name) => Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name);

    [NativeMediaTheory("frameaccurate", requiredFiles: new[] { FieldCoded })]
    [InlineData("mp4")]
    [InlineData("mkv")]
    public async Task TransportStreamExportsWriteOneSamplePerFrame(string container)
    {
        using var directory = new TemporaryDirectory();
        var source = Fixture(FieldCoded);
        var output = Path.Combine(directory.Path, "out." + container);
        var frames = FrameAccurateExportTests.DecodeFrames(source);

        // 关键帧剪辑边剪边封装，媒体混流直接打开文件。
        await RemuxAsync(source);
        Check(output, Enumerable.Range(0, 75));
        await MuxAsync(source, output, container);
        Check(output, Enumerable.Range(0, 75));

        // 智能剪辑先写成 TS 再封装：首尾重新编码为整帧，中间复制场编码画面。
        var clip = Path.Combine(directory.Path, "clip.ts");
        await SmartCutAsync(source, clip, frames[10], frames[60], "ts");
        await RemuxAsync(clip);
        Check(output, Enumerable.Range(10, 51));

        Task RemuxAsync(string path) =>
            new MediaMuxService().ExportTransportAsync(path, output, container, new MemoryStream(File.ReadAllBytes(path)), null, default);
    }

    /// <summary>来源的 MP4、MKV 已是一场一个样本时，再次导出同样合并。</summary>
    [NativeMediaTheory("frameaccurate", requiredFiles: new[] { FieldCoded })]
    [InlineData("mp4")]
    [InlineData("mkv")]
    public async Task SourcesWithOneFieldPerSampleAreJoined(string container)
    {
        using var directory = new TemporaryDirectory();
        var source = Path.Combine(directory.Path, "fields." + container);
        var output = Path.Combine(directory.Path, "out." + container);
        WriteFieldSamples(Fixture(FieldCoded), source);
        Assert.Equal(150, Samples(source).Count);
        var frames = FrameAccurateExportTests.DecodeFrames(source);

        await SmartCutAsync(source, output, frames[10], frames[60], container);
        Check(output, Enumerable.Range(10, 51));
        await new RemuxExportService().ExportAsync(new RemuxExportRequest(output, [new(source, 0, null, new RemuxExportSettings
        {
            Container = container, ReferenceVideoIndex = 0, TimelineOriginSeconds = 0, StreamIndices = [0]
        })]));
        Check(output, Enumerable.Range(0, 75));
        await MuxAsync(source, output, container);
        Check(output, Enumerable.Range(0, 75));

        using var index = MediaClipIndex.Open(source);
        JoinerEntry[] entries = [new(source, [Range(25, 49)]), new(source, [Range(0, 24)])];
        var inspection = await JoinerExportService.InspectAsync(entries, JoinerPrecision.KeyFrame, container);
        await JoinerExportService.ExportAsync(output, entries, JoinerPrecision.KeyFrame, inspection.RequiresTranscode, approvedInspection: inspection);
        Check(output, Enumerable.Range(25, 25).Concat(Enumerable.Range(0, 25)));

        KeptRange Range(int first, int last) =>
            new(new(index.Seconds(frames[first]), frames[first], -1), new KeptBoundary(index.Seconds(frames[last]), frames[last], -1));
    }

    /// <summary>
    /// 来源一场一个样本时，关键帧剪辑的终点帧两场都要写入，时长为完整的一帧；多段合并后接缝处间隔不变。
    /// </summary>
    [NativeMediaTheory("frameaccurate", requiredFiles: new[] { FieldCoded })]
    [InlineData("mp4", "mp4")]
    [InlineData("mkv", "mp4")]
    [InlineData("flv", "mkv")]
    [InlineData("mp4", "ts")]
    public async Task KeyFrameClipsKeepBothFieldsOfTheLastFrame(string from, string container)
    {
        using var directory = new TemporaryDirectory();
        var source = Path.Combine(directory.Path, "fields." + from);
        var output = Path.Combine(directory.Path, "out." + container);
        WriteFieldSamples(Fixture(FieldCoded), source);
        var slices = Slices(source);
        Assert.Equal(150, slices.Count);

        await ExportAsync((0, 1));
        CheckClip([.. Enumerable.Range(0, 26)]);
        await ExportAsync((1, 2), (0, 1), (1, 2));
        CheckClip([.. Enumerable.Range(25, 26), .. Enumerable.Range(0, 26), .. Enumerable.Range(25, 26)]);

        Task ExportAsync(params (double Start, double End)[] ranges) =>
            new RemuxExportService().ExportAsync(new RemuxExportRequest(output, [.. ranges.Select(range =>
                new RemuxExportSegment(source, range.Start, range.End, new RemuxExportSettings
                {
                    Container = container, ReferenceVideoIndex = 0, TimelineOriginSeconds = 0, StreamIndices = [0]
                }))]));

        void CheckClip(int[] numbers)
        {
            Assert.Equal(numbers.SelectMany(number => slices.Skip(number * 2).Take(2)), Slices(output));
            if (container == "ts")
                Assert.Equal(numbers, FrameAccurateExportTests.DecodeNumbers(output));
            else
                Check(output, numbers);
            File.Delete(output);
        }
    }

    /// <summary>终点帧之后还有显示时间更早的画面（开放 GOP 的 B 帧）时，写完终点帧的第二场后继续写入它们。</summary>
    [NativeMediaTheory("frameaccurate", requiredFiles: new[] { FieldCoded })]
    [InlineData("mp4")]
    [InlineData("mkv")]
    public async Task PicturesShownBeforeTheLastFrameAreKept(string container)
    {
        using var directory = new TemporaryDirectory();
        var source = Path.Combine(directory.Path, "fields.mp4");
        var output = Path.Combine(directory.Path, "out." + container);
        // 第二个关键帧推迟两帧显示，排在它之后的两帧先显示，解码顺序不变。
        WriteFieldSamples(Fixture(FieldCoded), source, display: frame => frame + frame switch { 25 => 3, 26 or 27 => 0, _ => 1 });
        var origin = Samples(source)[0].Pts;
        await new RemuxExportService().ExportAsync(new RemuxExportRequest(output, [new(source, 0, 27 * 0.04, new RemuxExportSettings
        {
            Container = container, ReferenceVideoIndex = 0, TimelineOriginSeconds = origin, StreamIndices = [0]
        })]));
        Assert.Equal(Slices(source).Take(28 * 2), Slices(output));
        var samples = Samples(output);
        Assert.Equal(28, samples.Count);
        var times = samples.Select(sample => sample.Pts).Order().ToArray();
        Assert.All(times.Zip(times.Skip(1)), pair => Assert.Equal(0.04, pair.Second - pair.First, 6));
        Assert.Equal(times[^1], samples[25].Pts, 6);
    }

    /// <summary>
    /// MKV 只存显示时间。一场一个样本且有重排序时，解码时间按帧推算：逐场递增，不晚于显示时间，与 MP4 中记录的相同；
    /// 导出后画面间隔均匀。两场同在一个样本时沿用解复用器推算的结果。
    /// </summary>
    [NativeMediaTheory("frameaccurate", requiredFiles: new[] { FieldCoded })]
    [InlineData("mp4", false)]
    [InlineData("mkv", false)]
    [InlineData("mp4", true)]
    [InlineData("mkv", true)]
    public async Task ReorderedFieldsInMatroskaKeepTheirTimes(string container, bool joined)
    {
        using var directory = new TemporaryDirectory();
        var source = Path.Combine(directory.Path, "fields.mkv");
        var reference = Path.Combine(directory.Path, "fields.mp4");
        var output = Path.Combine(directory.Path, "out." + container);
        // 从第二组起，每 5 帧中的第一帧推迟两帧显示，它之后的两帧先显示。
        static int Display(int frame) => frame + (frame < 5 ? 1 : (frame % 5) switch { 0 => 3, 1 or 2 => 0, _ => 1 });
        foreach (var path in new[] { source, reference })
            WriteFieldSamples(Fixture(FieldCoded), path, joined: joined, display: Display, reorder: 1);
        var expected = Samples(reference);
        var origin = expected[0].Pts;
        var actual = Samples(source);
        Assert.Equal(joined ? 75 : 150, actual.Count);
        Assert.Equal(expected.Select(sample => Math.Round(sample.Pts - origin, 3)), actual.Select(sample => Math.Round(sample.Pts - actual[0].Pts, 3)));
        // 开头一帧之前没有画面可以推算。
        var skipped = joined ? 1 : 2;
        Assert.Equal(expected.Skip(skipped).Select(sample => Math.Round(sample.Dts - origin, 3)),
            actual.Skip(skipped).Select(sample => Math.Round(sample.Dts - actual[0].Pts, 3)));

        await MuxAsync(source, output, container);
        CheckTimes(75);
        await new RemuxExportService().ExportAsync(new RemuxExportRequest(output, [new(source, 0, 52 * 0.04, new RemuxExportSettings
        {
            Container = container, ReferenceVideoIndex = 0, TimelineOriginSeconds = actual[0].Pts, StreamIndices = [0]
        })]));
        CheckTimes(53);

        void CheckTimes(int frames)
        {
            Assert.Equal(Slices(source).Take(frames * 2), Slices(output));
            var samples = Samples(output);
            Assert.Equal(frames, samples.Count);
            Assert.Equal(Enumerable.Range(0, frames).Select(Display), samples.Select(sample => (int)Math.Round((sample.Pts - samples[0].Pts) / 0.04) + 1));
            var times = samples.Select(sample => sample.Pts).Order().ToArray();
            Assert.All(times.Zip(times.Skip(1)), pair => Assert.Equal(0.04, pair.Second - pair.First, 6));
            if (container == "mp4")
                Assert.All(samples.Zip(samples.Skip(1)), pair => Assert.Equal(0.04, pair.Second.Dts - pair.First.Dts, 6));
            File.Delete(output);
        }
    }

    /// <summary>
    /// MKV 从开放 GOP 开始时，首个关键帧之后的画面先显示，而开头几帧没有解码时间：混流按后面已知的解码时间回推，
    /// 不会因为估算偏晚而报时间戳倒退，画面时间不变。
    /// </summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("open-gop.ts", "mp4")]
    [InlineData("open-gop.ts", "mkv")]
    [InlineData("hevc-cra.ts", "mp4")]
    [InlineData("hevc-cra.ts", "mkv")]
    public async Task MatroskaStartingWithAnOpenGopIsMuxed(string name, string container)
    {
        using var directory = new TemporaryDirectory();
        var source = Path.Combine(directory.Path, "open.mkv");
        var output = Path.Combine(directory.Path, "out." + container);
        WriteFromSecondKeyFrame(Fixture(name), source);
        var expected = Samples(source);
        Assert.Contains(expected, sample => sample.Pts < expected[0].Pts);
        var media = await new MediaMuxService().ProbeAsync(source);
        await new MediaMuxService().ExportAsync(new(output, container, [.. media.Streams.Select(stream =>
            new MediaMuxTrack(media, stream, "eng", "", 0, true, false))]));
        var actual = Samples(output);
        Assert.Equal(expected.Count, actual.Count);
        Assert.All(expected.Zip(actual), pair => Assert.Equal(pair.First.Pts - expected[0].Pts, pair.Second.Pts - actual[0].Pts, 0.0011));
        // MP4 按解码时间的间隔记录每帧时长，间隔均匀才是恒定帧率。
        if (container == "mp4")
            Assert.All(actual.Zip(actual.Skip(1)), pair => Assert.Equal(0.04, pair.Second.Dts - pair.First.Dts, 0.0011));
    }

    /// <summary>同一个 MKV 有两条视频轨时，后一条的开头几包可能在推算前一条时已经读过，两条的解码时间都要正确。</summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("open-gop.ts")]
    [InlineData("hevc-cra.ts")]
    public async Task EveryVideoTrackOfAMatroskaFileIsMuxed(string name)
    {
        using var directory = new TemporaryDirectory();
        var first = Path.Combine(directory.Path, "first.mkv");
        var second = Path.Combine(directory.Path, "second.mkv");
        var both = Path.Combine(directory.Path, "both.mkv");
        var output = Path.Combine(directory.Path, "out.mp4");
        WriteFromSecondKeyFrame(Fixture(name), first);
        File.Copy(first, second);
        var service = new MediaMuxService();
        MediaMuxSource[] sources = [await service.ProbeAsync(first), await service.ProbeAsync(second)];
        await service.ExportAsync(new(both, "mkv", [.. sources.Select(media => new MediaMuxTrack(media,
            media.Streams.First(stream => stream.Type == AVMediaType.AVMEDIA_TYPE_VIDEO), "eng", "", 0, true, false))]));
        var source = await service.ProbeAsync(both);
        await service.ExportAsync(new(output, "mp4", [.. source.Streams.Select(stream =>
            new MediaMuxTrack(source, stream, "eng", "", 0, true, false))]));
        for (var track = 0; track < 2; track++)
        {
            var expected = Samples(both, track);
            var actual = Samples(output, track);
            Assert.Equal(expected.Count, actual.Count);
            Assert.All(expected.Zip(actual), pair => Assert.Equal(pair.First.Pts - expected[0].Pts, pair.Second.Pts - actual[0].Pts, 0.0011));
            Assert.All(actual.Zip(actual.Skip(1)), pair => Assert.Equal(0.04, pair.Second.Dts - pair.First.Dts, 0.0011));
        }
    }

    /// <summary>
    /// 两场同在一个样本、除开头外只有普通 I 帧（开放 GOP 的广播录像导出成 MP4、MKV 后就是这样）：智能剪辑仍能在 I 帧处衔接，
    /// I 帧的第二场是 P 切片，不影响判断；重新导出后画面与顺序不变。
    /// </summary>
    [NativeMediaTheory("frameaccurate", requiredFiles: new[] { FieldCoded })]
    [InlineData("mp4")]
    [InlineData("mkv")]
    public async Task JoinedFieldsAreSplicedAtOrdinaryIntraPictures(string container)
    {
        using var directory = new TemporaryDirectory();
        var source = Path.Combine(directory.Path, "joined." + container);
        var output = Path.Combine(directory.Path, "out." + container);
        WriteFieldSamples(Fixture(FieldCoded), source, joined: true, convert: OrdinaryIntraPictures());
        Assert.Equal(75, Samples(source).Count);
        var frames = FrameAccurateExportTests.DecodeFrames(source);
        await SmartCutAsync(source, output, frames[10], frames[60], container);
        Check(output, Enumerable.Range(10, 51));
        // 起点就是普通 I 帧：没有重新编码的画面，从 I 帧开始原样复制。
        await SmartCutAsync(source, output, frames[25], frames[70], container, encodes: false);
        Check(output, Enumerable.Range(25, 46));
    }

    /// <summary>切片前有很长的 SEI 时照样配对：切片头的位置逐场移动，依次落在包开头 4 KB 之内、跨过边界和之后。</summary>
    [NativeMediaFact("frameaccurate", requiredFiles: new[] { FieldCoded })]
    public void FieldsAreJoinedWhereverTheSliceHeaderStarts()
    {
        using var directory = new TemporaryDirectory();
        var output = Path.Combine(directory.Path, "out.mkv");
        var field = 0;
        WriteFieldSamples(Fixture(FieldCoded), output, joined: true, convert: data =>
        {
            var slice = VideoBitstream.SplitNals(data, 0).First(range => (data[range][0] & 0x1F) is 1 or 5).Start.Value - 4;
            // user_data_unregistered：每 255 字节一个长度字节，内容不为 0，不需要防竞争字节。
            var target = 4096 - 60 + field++;
            var payload = target - slice - 7;
            while (payload + payload / 255 > target - slice - 7)
                payload--;
            byte[] sei = [0, 0, 0, 1, 6, 5, .. Enumerable.Repeat((byte)255, payload / 255), (byte)(payload % 255),
                .. Enumerable.Repeat((byte)0x55, payload), 0x80];
            return [.. data[..slice], .. sei, .. data[slice..]];
        });
        Assert.Equal(75, Samples(output).Count);
        Assert.Equal(Enumerable.Range(0, 75), FrameAccurateExportTests.DecodeNumbers(output));
    }

    /// <summary>
    /// 把第一帧之后的 IDR 改为普通 I 帧：去掉 idr_pic_id，参考标记改为滑动窗口，此后各帧的 frame_num 连续编号。
    /// 素材的显示顺序由 frame_num 决定（POC 类型 2），画面数据不变。
    /// </summary>
    private static Func<byte[], byte[]> OrdinaryIntraPictures()
    {
        var sets = new H264Splice.ParameterSets();
        List<H264Splice.Mmco> mmco = [];
        var field = 0;
        return data =>
        {
            var frame = field++ / 2;
            using var output = new MemoryStream();
            foreach (var range in VideoBitstream.SplitNals(data, 0))
            {
                var nal = data[range];
                output.Write([0, 0, 0, 1]);
                sets.Add(nal);
                if (frame == 0 || (nal[0] & 0x1F) is not (1 or 5))
                {
                    output.Write(nal);
                    continue;
                }
                var rbsp = new byte[nal.Length];
                var length = H264Splice.Unescape(nal.AsSpan(1), rbsp);
                Assert.True(H264Splice.TryParseSlice(rbsp.AsSpan(0, length), nal[0], sets, mmco, out var header));
                var number = frame % header.Sps.MaxFrameNum;
                var rewritten = new byte[length + 64];
                int size;
                if (header.NalType == 1)
                    size = H264Splice.RewriteSlice(rbsp.AsSpan(0, length), header, number, false, 0, null, rewritten);
                else
                {
                    var end = length * 8;
                    while ((rbsp[(end - 1) / 8] >> (7 - (end - 1) % 8) & 1) == 0)
                        end--;
                    var writer = new H264Splice.BitWriter(rewritten);
                    writer.CopyBits(rbsp, 0, header.FrameNumBit);
                    writer.WriteBits((uint)number, header.Sps.Log2MaxFrameNum);
                    var flags = header.FrameNumBit + header.Sps.Log2MaxFrameNum;
                    writer.CopyBits(rbsp, flags, header.AfterFieldBit - flags);
                    writer.CopyBits(rbsp, header.AfterIdrBit, header.MarkingStart - header.AfterIdrBit);
                    writer.WriteBits(0, 1);
                    writer.CopyBits(rbsp, header.MarkingEnd, end - header.MarkingEnd);
                    while (writer.Position % 8 != 0)
                        writer.WriteBits(0, 1);
                    size = writer.Position / 8;
                }
                var escaped = new byte[H264Splice.MaxEscapedLength(size)];
                output.WriteByte((byte)(nal[0] & 0xE0 | 1));
                output.Write(escaped, 0, H264Splice.Escape(rewritten.AsSpan(0, size), escaped));
            }
            return output.ToArray();
        };
    }

    /// <summary>录像断开处只剩一场时单独成为样本，不与后面另一帧的场接在一起，此后各帧照常配对。</summary>
    [NativeMediaTheory("frameaccurate", requiredFiles: new[] { FieldCoded })]
    [InlineData("mp4")]
    [InlineData("mkv")]
    public async Task UnpairedFieldStaysOnItsOwn(string container)
    {
        using var directory = new TemporaryDirectory();
        var source = Fixture(FieldCoded);
        var data = File.ReadAllBytes(source);
        long[] positions;
        using (var input = FormatContext.OpenInputUrl(source))
        {
            input.LoadStreamInfo();
            positions = input.ReadPackets().Where(packet => (packet.Flags & ffmpeg.AV_PKT_FLAG_KEY) != 0).Select(packet => packet.Position).ToArray();
        }
        // 第二个关键帧只留下第一场开头的几个 TS 包，之后接上第三个关键帧。
        var broken = Path.Combine(directory.Path, "broken.ts");
        File.WriteAllBytes(broken, [.. data[..(int)(positions[1] + 188 * 4)], .. data[(int)positions[2]..]]);
        var output = Path.Combine(directory.Path, "out." + container);
        await new MediaMuxService().ExportTransportAsync(broken, output, container, new MemoryStream(File.ReadAllBytes(broken)), null, default);
        Assert.Equal(25 + 1 + 25, Samples(output).Count);
        var numbers = FrameAccurateExportTests.Decode(output, out _).Select(frame => frame.Number).ToArray();
        Assert.Equal(Enumerable.Range(0, 25), numbers[..25]);
        Assert.Equal(Enumerable.Range(50, 25), numbers[^25..]);
    }

    /// <summary>录像中途由逐行变为场编码：码流中换了参数集之后开始配对，此前的画面不变。</summary>
    [NativeMediaFact("frameaccurate", requiredFiles: new[] { "h264.ts", FieldCoded })]
    public void FieldsAreJoinedAfterTheStreamTurnsInterlaced()
    {
        using var directory = new TemporaryDirectory();
        var output = Path.Combine(directory.Path, "out.mkv");
        WriteFieldSamples(Fixture(FieldCoded), output, Fixture("h264.ts"), 20, joined: true);
        var samples = Samples(output);
        Assert.Equal(20 + 75, samples.Count);
        // 逐行画面间隔 20 毫秒，此后一帧两场共 40 毫秒。
        Assert.All(samples.Zip(samples.Skip(1)).Select((pair, index) => (Step: pair.Second.Pts - pair.First.Pts, index)),
            item => Assert.Equal(item.index < 20 ? 0.02 : 0.04, item.Step, 6));
    }

    /// <summary>逐行、MBAFF 的 H.264 与其他编码：样本与来源的包一一对应，画面数据与时间不变。</summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.mp4")]
    [InlineData("h264.mkv")]
    [InlineData("h264.ts")]
    [InlineData("interlaced.ts")]
    [InlineData("gradual-refresh-mbaff.ts")]
    [InlineData("hevc-cra.ts")]
    [InlineData("mpeg2.ts")]
    public async Task OtherPicturesKeepTheirSamples(string name)
    {
        using var directory = new TemporaryDirectory();
        var source = Fixture(name);
        var media = await new MediaMuxService().ProbeAsync(source);
        var video = media.Streams.First(stream => stream.Type == AVMediaType.AVMEDIA_TYPE_VIDEO);
        var output = Path.Combine(directory.Path, "out.mkv");
        await new MediaMuxService().ExportAsync(new(output, "mkv", [new(media, video, "eng", "", 0, true, false)]));
        var expected = Samples(source);
        var actual = Samples(output);
        Assert.Equal(expected.Select(sample => sample.Key), actual.Select(sample => sample.Key));
        Assert.All(expected.Zip(actual), pair =>
            Assert.Equal(pair.First.Pts - expected[0].Pts, pair.Second.Pts - actual[0].Pts, 0.0021));
        Assert.Equal(Pictures(source), Pictures(output));
    }

    private static async Task SmartCutAsync(string source, string output, long start, long end, string container, bool encodes = true)
    {
        var settings = FrameAccurateExportTests.Settings(source);
        settings.Container = container;
        var service = new FrameAccurateExportService();
        await service.ExportAsync(new FrameAccurateExportRequest(output, [new FrameAccurateExportSegment(source, start, end, settings)]));
        var report = Assert.Single(service.Reports);
        Assert.Equal(encodes, report.EncodedFrames > 0);
        Assert.True(report.CopiedPackets > 0);
    }

    private static async Task MuxAsync(string source, string output, string container)
    {
        var media = await new MediaMuxService().ProbeAsync(source);
        await new MediaMuxService().ExportAsync(new(output, container, [new(media, media.Streams[0], "eng", "", 0, true, false)]));
    }

    /// <summary>输出的画面与顺序正确，每帧一个样本，间隔固定，末帧显示完整的一帧；MKV 的时间基为毫秒，40 毫秒没有取整误差。</summary>
    private static void Check(string output, IEnumerable<int> numbers)
    {
        var expected = numbers.ToArray();
        Assert.Equal(expected, FrameAccurateExportTests.DecodeNumbers(output));
        var samples = Samples(output);
        Assert.Equal(expected.Length, samples.Count);
        Assert.All(samples.Zip(samples.Skip(1)), pair => Assert.Equal(0.04, pair.Second.Dts - pair.First.Dts, 6));
        Assert.Equal(0.04, samples[^1].Duration, 6);
        File.Delete(output);
    }

    /// <summary>
    /// 把每个包（一场）按 20 毫秒的间隔写成一个样本；给出 <paramref name="leading"/> 时先写它开头的若干包，参数集也取自它。
    /// <paramref name="joined"/> 为 true 时经 <see cref="H264FieldPairWriter"/> 写出；<paramref name="convert"/> 改写每个包的数据；
    /// <paramref name="display"/> 由帧的解码序号给出显示序号，不给时两者相同；<paramref name="reorder"/> 是参数集声明的重排序深度；
    /// <paramref name="missing"/> 是不写出的场的序号，其他场的时间不变。
    /// </summary>
    internal static unsafe void WriteFieldSamples(string source, string target, string? leading = null, int leadingCount = 0,
        bool joined = false, Func<byte[], byte[]>? convert = null, Func<int, int>? display = null,
        int reorder = 0, int missing = -1)
    {
        using var first = FormatContext.OpenInputUrl(leading ?? source);
        first.LoadStreamInfo();
        AVStream* video = first.GetVideoStream();
        AVFormatContext* output = null;
        FFmpegException.Check(FF.avformat_alloc_output_context2(&output, null, null!, target));
        try
        {
            var stream = FF.avformat_new_stream(output, null);
            FFmpegException.Check(FF.avcodec_parameters_copy(stream->codecpar, video->codecpar));
            stream->codecpar->codec_tag = 0;
            if (reorder > 0)
            {
                convert ??= DeclareReorder;
                HevcMp4PacketConverter.SetExtradata(stream->codecpar,
                    DeclareReorder(new ReadOnlySpan<byte>(stream->codecpar->extradata, stream->codecpar->extradata_size).ToArray()));
            }
            var milliseconds = new AVRational { num = 1, den = 1000 };
            stream->time_base = milliseconds;
            // MKV 按帧率写默认时长，读取时即为每个样本的时长。
            stream->avg_frame_rate = new AVRational { num = joined ? 25 : 50, den = 1 };
            FFmpegException.Check(FF.avio_open2(&output->pb, target, 2, null, null));
            FFmpegException.Check(FF.avformat_write_header(output, null));
            using var writer = new H264FieldPairWriter(output, joined ? "mkv" : "ts");
            var field = 0L;
            if (leading is not null)
            {
                foreach (var packet in first.ReadPackets().Where(packet => packet.StreamIndex == video->index).Take(leadingCount))
                    Write(packet);
                using var input = FormatContext.OpenInputUrl(source);
                input.LoadStreamInfo();
                foreach (var packet in input.ReadPackets())
                    Write(packet);
            }
            else
                foreach (var packet in first.ReadPackets())
                    Write(packet);
            writer.Flush();
            FFmpegException.Check(FF.av_write_trailer(output));

            byte[] DeclareReorder(byte[] data) => [.. VideoBitstream.SplitNals(data, 0).SelectMany(range =>
                (byte[])[0, 0, 0, 1, .. H264Splice.WithReorderDepth(data[range], reorder)])];

            void Write(AVPacket* raw)
            {
                if (field == missing)
                {
                    field++;
                    return;
                }
                using var converted = new Packet();
                if (convert is not null)
                {
                    var data = convert(new ReadOnlySpan<byte>(raw->data, raw->size).ToArray());
                    AVPacket* replacement = converted;
                    FFmpegException.Check(FF.av_new_packet(replacement, data.Length));
                    FFmpegException.Check(FF.av_packet_copy_props(replacement, raw));
                    data.CopyTo(new Span<byte>(replacement->data, data.Length));
                    raw = replacement;
                }
                raw->pts = raw->dts = MediaTime.Rescale(20 * field, milliseconds, stream->time_base);
                if (display is not null)
                    raw->pts = MediaTime.Rescale(20 * (2 * display((int)field / 2) + field % 2), milliseconds, stream->time_base);
                field++;
                raw->duration = MediaTime.Rescale(20, milliseconds, stream->time_base);
                raw->stream_index = 0;
                raw->pos = -1;
                writer.Write(raw);
            }
        }
        finally
        {
            FF.avio_closep(&output->pb);
            FF.avformat_free_context(output);
        }
    }

    /// <summary>从第二个视频关键帧所在的位置开始复制视频和音频，时间减去该关键帧的解码时间，并留出一段音频的提前量。</summary>
    private static unsafe void WriteFromSecondKeyFrame(string source, string target)
    {
        using var input = FormatContext.OpenInputUrl(source);
        input.LoadStreamInfo();
        AVStream* video = input.GetVideoStream();
        AVStream* audio = input.GetAudioStream();
        AVFormatContext* output = null;
        FFmpegException.Check(FF.avformat_alloc_output_context2(&output, null, null!, target));
        try
        {
            foreach (var stream in input.Streams)
            {
                if (stream.Index != video->index && stream.Index != audio->index)
                    continue;
                AVStream* from = stream;
                var copy = FF.avformat_new_stream(output, null);
                FFmpegException.Check(FF.avcodec_parameters_copy(copy->codecpar, from->codecpar));
                copy->codecpar->codec_tag = 0;
                copy->time_base = from->time_base;
                copy->avg_frame_rate = from->avg_frame_rate;
            }
            FFmpegException.Check(FF.avio_open2(&output->pb, target, 2, null, null));
            FFmpegException.Check(FF.avformat_write_header(output, null));
            var keys = 0;
            var origin = 0L;
            foreach (var packet in input.ReadPackets())
            {
                AVPacket* raw = packet;
                if (raw->stream_index != video->index && raw->stream_index != audio->index)
                    continue;
                if (raw->stream_index == video->index && (raw->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0 && ++keys == 2)
                    origin = raw->dts - video->time_base.den / video->time_base.num;
                if (keys < 2)
                    continue;
                var stream = output->streams[raw->stream_index == video->index ^ video->index > audio->index ? 0 : 1];
                AVStream* from = input.Streams[raw->stream_index];
                raw->pts = MediaTime.Rescale(raw->pts - origin, from->time_base, stream->time_base);
                raw->dts = MediaTime.Rescale(raw->dts - origin, from->time_base, stream->time_base);
                raw->duration = MediaTime.Rescale(raw->duration, from->time_base, stream->time_base);
                raw->stream_index = stream->index;
                raw->pos = -1;
                FFmpegException.Check(FF.av_interleaved_write_frame(output, raw));
            }
            FFmpegException.Check(FF.av_write_trailer(output));
        }
        finally
        {
            FF.avio_closep(&output->pb);
            FF.avformat_free_context(output);
        }
    }

    private sealed record Sample(double Pts, double Dts, double Duration, bool Key);

    private static unsafe List<Sample> Samples(string path, int? track = null)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* stream = track is { } index ? input.Streams[index] : input.GetVideoStream();
        var unit = stream->time_base.num / (double)stream->time_base.den;
        var result = new List<Sample>();
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* raw = packet;
            if (raw->stream_index == stream->index)
                result.Add(new(raw->pts * unit, raw->dts * unit, raw->duration * unit, (raw->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0));
        }
        return result;
    }

    /// <summary>H.264 各切片数据的哈希，按解码顺序排列，与一个样本装一场还是两场无关。</summary>
    private static unsafe List<string> Slices(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* stream = input.GetVideoStream();
        var lengthSize = VideoBitstream.ReadParameterSets(
            new ReadOnlySpan<byte>(stream->codecpar->extradata, stream->codecpar->extradata_size), hevc: false, []);
        var result = new List<string>();
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* raw = packet;
            if (raw->stream_index != stream->index)
                continue;
            var data = new ReadOnlySpan<byte>(raw->data, raw->size);
            foreach (var range in VideoBitstream.EnumerateNals(data, lengthSize))
                if ((data[range][0] & 0x1F) is 1 or 5)
                    result.Add(Convert.ToHexString(SHA256.HashData(data[range])));
        }
        return result;
    }

    /// <summary>每个样本中各切片数据的哈希，与封装使用起始码还是长度前缀无关。</summary>
    private static unsafe List<string> Pictures(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* stream = input.GetVideoStream();
        var codec = stream->codecpar->codec_id;
        var hevc = codec == AVCodecID.AV_CODEC_ID_HEVC;
        var lengthSize = codec == AVCodecID.AV_CODEC_ID_MPEG2VIDEO ? 0 : VideoBitstream.ReadParameterSets(
            new ReadOnlySpan<byte>(stream->codecpar->extradata, stream->codecpar->extradata_size), hevc, []);
        var result = new List<string>();
        foreach (var packet in input.ReadPackets())
        {
            if (packet.StreamIndex != stream->index)
                continue;
            AVPacket* raw = packet;
            var data = new ReadOnlySpan<byte>(raw->data, raw->size);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var range in VideoBitstream.EnumerateNals(data, lengthSize))
                hash.AppendData(data[range]);
            result.Add(Convert.ToHexString(hash.GetHashAndReset()));
        }
        return result;
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tscutter-field-test-" + Guid.NewGuid().ToString("N"));
        public TemporaryDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, true);
    }
}
