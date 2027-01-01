using System.Security.Cryptography;
using Avalonia.Headless;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.CLI;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.UI;
using Xunit;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.GUI.Tests.Media;

/// <summary>
/// 从不标记关键帧的 H.264 TS：没有 IDR，也没有恢复点 SEI，只在每个 GOP 开头的 I 画面前重复参数集。
/// 素材由开放 GOP 的录像改成，去掉首个 IDR 并让恢复点 SEI 失效，画面与带标记的同一录像相同。
/// </summary>
[Collection("Media file access")]
public sealed class H264UnmarkedKeyFramesTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("tscutter-unmarked-").FullName;
    public void Dispose() => Directory.Delete(directory, recursive: true);

    [NativeMediaTheory("frameaccurate")]
    [InlineData("open-gop-flat.ts")]
    [InlineData("open-gop.ts")]
    [InlineData("open-gop-cavlc.ts")]
    [InlineData("open-gop-mbaff.ts")]
    public void KeyPicturesAreMarkedLikeInTheOrdinaryRecording(string name)
    {
        var (marked, unmarked) = CreatePair(name);
        var expected = ReadKeys(marked);
        Assert.True(expected.Count >= 5);
        // 按原样读取时确实一个关键包都没有。
        Assert.DoesNotContain(ReadNativePackets(unmarked), packet => packet.Key);
        Assert.Equal(expected, ReadKeys(unmarked));
        // 第二次打开沿用判断结果；内容变化后重新判断。
        Assert.Equal(expected, ReadKeys(unmarked));
        File.Copy(marked, unmarked, overwrite: true);
        File.SetLastWriteTimeUtc(unmarked, DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(expected, ReadKeys(unmarked));
    }

    /// <summary>常规录像中只要有标记就不改动，读到的压缩数据与标记都和直接读取相同。</summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts")]
    [InlineData("open-gop-flat.ts")]
    [InlineData("gradual-refresh.ts")]
    [InlineData("field-pair-pes.ts")]
    public void OrdinaryRecordingsAreReadUnchanged(string name)
    {
        var path = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name);
        // 场编码的第二场另有补时间戳的处理，只比较内容与标记。
        Assert.Equal(ReadNativePackets(path).Select(packet => (packet.Key, packet.Hash)),
            ReadPackets(path).Select(packet => (packet.Key, packet.Hash)));
    }

    /// <summary>后面的画面还参考 I 画面之前的内容时，从它开始解码会花屏，不能当作关键帧。</summary>
    [NativeMediaFact("frameaccurate")]
    public void PicturesThatLaterOnesLookPastAreNotUsed()
    {
        var path = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "past-references.ts");
        Assert.True(File.Exists(path), "缺少 past-references.ts；请重新运行 python tools/prepare-test-media.py --group frameaccurate。");
        Assert.Empty(ReadKeys(path));
    }

    /// <summary>中途取消时的判断不完整，不能留给下次使用。</summary>
    [NativeMediaFact("frameaccurate")]
    public void CancelledDetectionIsRepeated()
    {
        var (marked, unmarked) = CreatePair("open-gop-flat.ts");
        var cancelled = false;
        using (var input = MediaInputFile.Open(unmarked, () => cancelled))
        {
            cancelled = true;
            try { input.LoadStreamInfo(); }
            catch (FFmpegException) { }
        }
        Assert.Equal(ReadKeys(marked), ReadKeys(unmarked));
    }

    /// <summary>各种剪辑的画面与带标记的同一录像相同，成品读回有关键帧，可以再剪。</summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("open-gop-flat.ts", false)]
    [InlineData("open-gop-flat.ts", true)]
    [InlineData("open-gop-mbaff.ts", false)]
    [InlineData("open-gop-mbaff.ts", true)]
    public async Task CutsMatchTheOrdinaryRecordingAndCanBeCutAgain(string name, bool frameAccurate)
    {
        var (marked, unmarked) = CreatePair(name);
        string[][] selections =
        [
            ["--range", "1.2:4.2"], ["--range", "1.2:2.6", "--range", "4.1:5.5"], ["--range", "2.1:4.1", "--remove"]
        ];
        foreach (var container in new[] { "ts", "mp4", "mkv" })
            for (var index = 0; index < selections.Length; index++)
            {
                string[] options = frameAccurate ? [.. selections[index], "--frame-accurate"] : selections[index];
                var expected = Path.Combine(directory, $"marked-{index}.{container}");
                var output = Path.Combine(directory, $"unmarked-{index}.{container}");
                await CutAsync(marked, expected, options);
                await CutAsync(unmarked, output, options);
                var frames = Decode(output);
                Assert.True(frames.Count > 20);
                Assert.Equal(Decode(expected), frames);
                Assert.Equal(ReadKeys(expected), ReadKeys(output));

                // 成品再剪一次。
                string[] again = ["--range", "0.4:1.6", .. frameAccurate ? new[] { "--frame-accurate" } : []];
                var expectedAgain = Path.Combine(directory, $"marked-again-{index}-{container}.mp4");
                var outputAgain = Path.Combine(directory, $"unmarked-again-{index}-{container}.mp4");
                await CutAsync(expected, expectedAgain, again);
                await CutAsync(output, outputAgain, again);
                Assert.NotEmpty(Decode(outputAgain));
                Assert.Equal(Decode(expectedAgain), Decode(outputAgain));
            }
    }

    /// <summary>单段关键帧剪辑输出 TS 时原样复制，不补入任何内容。</summary>
    [NativeMediaFact("frameaccurate")]
    public async Task SingleRangeTransportCutKeepsEveryByte()
    {
        var (_, unmarked) = CreatePair("open-gop-flat.ts");
        var output = Path.Combine(directory, "copy.ts");
        await CutAsync(unmarked, output, ["--range", "1.2:4.2"]);
        var source = File.ReadAllBytes(unmarked);
        var copy = File.ReadAllBytes(output);
        // 开头可能补有节目表，其余与来源连续的一段相同。
        var start = Enumerable.Range(0, 20).Select(index => index * 188)
            .First(offset => source.AsSpan().IndexOf(copy.AsSpan(offset, 188 * 4)) >= 0);
        var position = source.AsSpan().IndexOf(copy.AsSpan(start, 188 * 4));
        Assert.True(copy.AsSpan(start).SequenceEqual(source.AsSpan(position, copy.Length - start)));
    }

    /// <summary>片段拼接的画面与带标记的同一录像相同。</summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JoinedClipsMatchTheOrdinaryRecording(bool frameAccurate)
    {
        var (marked, unmarked) = CreatePair("open-gop-flat.ts");
        var precision = frameAccurate ? JoinerPrecision.FrameAccurate : JoinerPrecision.KeyFrame;
        Assert.Equal(await JoinAsync(marked), await JoinAsync(unmarked));

        async Task<List<(long Pts, string Hash)>> JoinAsync(string path)
        {
            KeptRange[] ranges;
            using (var index = MediaClipIndex.Open(path))
            {
                var keys = ReadKeys(path);
                // 精确拼接的边界落在两个关键帧之间；每帧 3600 个时钟周期。
                var shift = frameAccurate ? 3600 * 7 : 0;
                ranges = [Range(index, keys[1] + shift, keys[3] - 3600 + shift), Range(index, keys[4] + shift, keys[5] - 3600 + shift)];
            }
            var output = Path.Combine(directory, Path.GetFileNameWithoutExtension(path) + "-joined.ts");
            await JoinerExportService.ExportAsync(output, [new JoinerEntry(path, [ranges[0]]), new JoinerEntry(path, [ranges[1]])],
                precision, allowTranscode: true);
            var frames = Decode(output);
            Assert.InRange(frames.Count, 70, 80);
            return frames;
        }

        static KeptRange Range(MediaClipIndex index, long start, long end) =>
            new(new(index.Seconds(start), start, -1), new KeptBoundary(index.Seconds(end), end, -1));
    }

    [NativeMediaFact("frameaccurate")]
    public async Task PreviewJumpsBetweenKeyFramesAndStepsFrames()
    {
        var (marked, unmarked) = CreatePair("open-gop-flat.ts");
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            foreach (var hardware in new[] { false, true })
                Assert.Equal(await NavigateAsync(marked, hardware), await NavigateAsync(unmarked, hardware));
            return true;
        }, CancellationToken.None);
    }

    private static async Task<List<long>> NavigateAsync(string path, bool hardware)
    {
        using var video = new VideoInstance(path, hardware);
        await video.InitVideoAsync();
        var times = new List<long>();
        Add(await video.DecodeAtTimeAsync(TimeSpan.Zero));
        foreach (var count in new[] { 1, 1, -1, 2 })
        {
            var result = await video.DecodeNextFrameAsync(count);
            // 剪辑终点按压缩包签名在来源文件中查找，签名不能含补入的内容。
            times.Add(await TsClipBoundaryResolver.ResolveEndAsync(path, result.FramePosition, result.FramePts90k,
                result.FrameEndSignature, CancellationToken.None, video.EndFieldContinuation));
            Add(result);
        }
        foreach (var direction in new[] { 1, 1, -1, -1, -1 })
            Add(await video.DecodeAdjacentFrameAsync(times[^1], direction));
        Add(await video.DecodeAtTimeAsync(TimeSpan.FromSeconds(4.3)));
        return times;

        void Add(DecodeResult? result)
        {
            Assert.NotNull(result);
            times.Add(result.FramePts);
            result.BitmapLease?.Dispose();
            if (result.BitmapLease is null)
                result.Bitmap?.Dispose();
            result.GpuFrame?.Dispose();
        }
    }

    private static async Task CutAsync(string source, string output, string[] options) =>
        Assert.Equal(0, await CommandLine.RunAsync(["cut", source, "-o", output, "--format", "json", .. options], CancellationToken.None));

    /// <summary>从第二个关键帧开始截取，去掉唯一的 IDR；另存一份让恢复点 SEI 失效的副本，两份长度与位置相同。</summary>
    private (string Marked, string Unmarked) CreatePair(string name)
    {
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name);
        int pid;
        long position;
        using (var input = FormatContext.OpenInputUrl(source))
        {
            input.LoadStreamInfo();
            var stream = input.Streams.First(stream => stream.Codecpar!.CodecType == AVMediaType.AVMEDIA_TYPE_VIDEO);
            pid = stream.Id;
            position = input.ReadPackets().Where(packet => packet.StreamIndex == stream.Index && (packet.Flags & 1) != 0)
                .Select(packet => packet.Position).Skip(1).First();
        }
        var data = File.ReadAllBytes(source);
        // 节目表在文件开头，之后接上第二个关键帧。
        byte[] cut = [.. data[..(188 * 3)], .. data[(int)position..]];
        var marked = Path.Combine(directory, "marked.ts");
        File.WriteAllBytes(marked, cut);

        // 视频载荷的各字节在文件中的位置，SEI 可能跨 TS 包。
        var offsets = new List<int>();
        for (var packet = 0; packet + 188 <= cut.Length; packet += 188)
            if (((cut[packet + 1] & 0x1F) << 8 | cut[packet + 2]) == pid && (cut[packet + 3] & 0x10) != 0)
                offsets.AddRange(Enumerable.Range(packet + 4, 184)
                    .Skip((cut[packet + 3] & 0x20) != 0 ? cut[packet + 4] + 1 : 0));
        var video = offsets.Select(offset => cut[offset]).ToArray();
        ReadOnlySpan<byte> recovery = [0, 0, 1, 6, 6, 1];
        var changed = 0;
        for (var at = video.AsSpan().IndexOf(recovery); at >= 0; changed++)
        {
            // 改成未定义的 SEI 类型。
            cut[offsets[at + 4]] = 200;
            var next = video.AsSpan(at + 6).IndexOf(recovery);
            at = next < 0 ? -1 : at + 6 + next;
        }
        Assert.True(changed >= 5);
        var unmarked = Path.Combine(directory, "unmarked.ts");
        File.WriteAllBytes(unmarked, cut);
        return (marked, unmarked);
    }

    private static List<long> ReadKeys(string path) =>
        ReadPackets(path).Where(packet => packet.Key).Select(packet => packet.Pts).ToList();

    private static unsafe (long Pts, long Dts, bool Key, string Hash) Describe(AVPacket* packet) =>
        (packet->pts, packet->dts, (packet->flags & 1) != 0,
            Convert.ToHexString(SHA256.HashData(new ReadOnlySpan<byte>(packet->data, packet->size))));

    /// <summary>不经过程序的读取层，直接由 FFmpeg 读出的视频包。</summary>
    private static unsafe List<(long Pts, long Dts, bool Key, string Hash)> ReadNativePackets(string path)
    {
        AVFormatContext* input = null;
        using var packet = new Packet();
        var packets = new List<(long, long, bool, string)>();
        try
        {
            FFmpegException.Check(FF.avformat_open_input(&input, path, null, null));
            FFmpegException.Check(FF.avformat_find_stream_info(input, null));
            while (FF.av_read_frame(input, packet) >= 0)
            {
                if (input->streams[packet.StreamIndex]->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO)
                    packets.Add(Describe(packet));
                packet.Unref();
            }
        }
        finally { FF.avformat_close_input(&input); }
        return packets;
    }

    private static unsafe List<(long Pts, long Dts, bool Key, string Hash)> ReadPackets(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        var index = input.Streams.First(stream => stream.Codecpar!.CodecType == AVMediaType.AVMEDIA_TYPE_VIDEO).Index;
        var packets = new List<(long, long, bool, string)>();
        foreach (var packet in input.ReadPackets())
            if (packet.StreamIndex == index)
                packets.Add(Describe(packet));
        return packets;
    }

    private static unsafe List<(long Pts, string Hash)> Decode(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        var stream = input.Streams.First(stream => stream.Codecpar!.CodecType == AVMediaType.AVMEDIA_TYPE_VIDEO);
        using var decoder = new CodecContext(Codec.FindDecoderById(stream.Codecpar!.CodecId));
        decoder.FillParameters(stream.Codecpar);
        decoder.Open();
        using var destination = new Frame();
        var frames = new List<(long, string)>();
        foreach (var packet in input.ReadPackets())
            if (packet.StreamIndex == stream.Index)
                Add(packet);
        Add(null);
        return frames;

        void Add(Packet? packet)
        {
            foreach (var decoded in decoder.DecodePacket(packet, destination))
            {
                AVFrame* frame = decoded;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                for (var row = 0; row < frame->height; row++)
                    hash.AppendData(new ReadOnlySpan<byte>(frame->data[0] + (long)row * frame->linesize[0], frame->width));
                frames.Add((frame->best_effort_timestamp, Convert.ToHexString(hash.GetHashAndReset())));
            }
        }
    }
}
