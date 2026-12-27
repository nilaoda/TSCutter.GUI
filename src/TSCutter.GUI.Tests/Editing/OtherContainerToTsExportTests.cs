using System.Buffers.Binary;
using System.Text;
using FFmpeg.AutoGen.Abstractions;
using Splat;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.FFmpeg.Muxing;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Utils.Media;
using TSCutter.GUI.ViewModels.Editing;
using Xunit;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>MP4、MKV 等来源导出 TS：画面与同格式导出一致，参数集随关键帧写入，放不下的轨道不输出。</summary>
[Collection("Avalonia UI")]
public sealed class OtherContainerToTsExportTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("tscutter-to-ts-").FullName;

    public void Dispose() => Directory.Delete(_directory, true);

    private static DiscInput Disc => new(DiscKind.BluRay, "disc.iso", 1, 1, TimeSpan.FromSeconds(10), []);

    private static string Fixture(string name, string group = "frameaccurate") =>
        Path.Combine(NativeTestEnvironment.FixtureDirectory(group), name);

    private string Output(string name) => Path.Combine(_directory, name);

    private static FormatContext Open(string path)
    {
        var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        return input;
    }

    private static RemuxExportSettings Settings(string source, string container)
    {
        using var input = Open(source);
        return new RemuxExportSettings
        {
            Container = container, ReferenceVideoIndex = input.GetVideoStream().Index,
            StreamIndices = RemuxExportService.DescribeTracks(input)
                .Where(track => track.CopyContainers!.Contains(container)).Select(track => track.Index).ToList()
        };
    }

    private static Task RemuxAsync(string source, string output, string container, params (double Start, double? End)[] ranges)
    {
        var settings = Settings(source, container);
        return new RemuxExportService().ExportAsync(new RemuxExportRequest(output,
            ranges.Select(range => new RemuxExportSegment(source, range.Start, range.End, settings)).ToArray()));
    }

    // 页面合成段中超时秒数的位置。补写的字幕只剩余下的显示时间。
    private static int PageTimeout(byte[] data)
    {
        var position = 0;
        while (data[position + 1] != 0x10)
            position += 6 + BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(position + 4));
        return position + 6;
    }

    private static byte[] WithoutTimeout(byte[] data)
    {
        var copy = data.ToArray();
        copy[PageTimeout(copy)] = 0;
        return copy;
    }

    /// <summary>附加数据中的合成页与辅助页编号，播放器据此选取字幕。</summary>
    private static unsafe byte[] SubtitlePage(string path)
    {
        using var input = Open(path);
        var parameters = ((AVStream*)input.Streams.Single(stream => stream.Codecpar!.CodecType == AVMediaType.AVMEDIA_TYPE_SUBTITLE))->codecpar;
        return new ReadOnlySpan<byte>(parameters->extradata, 4).ToArray();
    }

    private static List<byte[]> Packets(string path, AVMediaType type)
    {
        using var input = Open(path);
        var result = new List<byte[]>();
        var index = input.Streams.First(stream => stream.Codecpar!.CodecType == type).Index;
        foreach (var packet in input.ReadPackets())
            unsafe
            {
                AVPacket* raw = packet;
                if (raw->stream_index == index)
                    result.Add(new ReadOnlySpan<byte>(raw->data, raw->size).ToArray());
            }
        return result;
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.mp4", "mp4")]
    [InlineData("h264.mkv", "mkv")]
    [InlineData("hevc-cra.mp4", "mp4")]
    [InlineData("hevc-cra.mkv", "mkv")]
    [InlineData("hevc-hdr10.mp4", "mp4")]
    public async Task CutsMatchTheSourceContainer(string fixture, string container)
    {
        var source = Fixture(fixture);
        var reference = Output("reference." + container);
        var output = Output("keyframe.ts");
        // 首个关键帧可能晚于时间零点，留出余量。
        await RemuxAsync(source, reference, container, (0.03, 1.03), (2.03, 3.03));
        await RemuxAsync(source, output, "ts", (0.03, 1.03), (2.03, 3.03));
        var expected = FrameAccurateExportTests.Decode(reference, out var expectedErrors).Select(frame => frame.Number).ToList();
        var actual = FrameAccurateExportTests.Decode(output, out var actualErrors).Select(frame => frame.Number).ToList();
        Assert.Equal((expectedErrors, expected.Count), (actualErrors, actual.Count));
        Assert.Equal(expected, actual);

        // 智能剪辑：两段都从关键帧之间开始，逐帧核对。
        var numbers = FrameAccurateExportTests.Decode(source, out _).OrderBy(frame => frame.Pts).ToList();
        FrameAccurateExportSettings settings;
        using (var index = MediaClipIndex.Open(source))
            settings = ClipCutPlanning.FrameAccurateSettings(source, index, "ts", null, null);
        var smart = Output("smart.ts");
        await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(smart,
            [new(source, numbers[31].Pts, numbers[60].Pts, settings), new(source, numbers[80].Pts, numbers[95].Pts, settings)]));
        Assert.Equal(numbers.Take(new Range(31, 61)).Concat(numbers.Take(new Range(80, 96))).Select(frame => frame.Number),
            FrameAccurateExportTests.DecodeNumbers(smart));

        foreach (var path in new[] { output, smart })
        {
            using var result = Open(path);
            Assert.Equal("mpegts", result.InputFormat?.Name);
            Assert.Contains(result.Streams, stream => stream.Codecpar!.CodecId == AVCodecID.AV_CODEC_ID_AAC);
            // 包长为 188 字节，每个包都以同步字节开头。
            var bytes = await File.ReadAllBytesAsync(path);
            Assert.Equal(0, bytes.Length % 188);
            Assert.All(Enumerable.Range(0, bytes.Length / 188), packet => Assert.Equal(0x47, bytes[packet * 188]));
        }
    }

    /// <summary>样本描述中的参数集和静态 HDR 信息须写进码流：从任一关键帧开始都能解码。</summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.mp4", false)]
    [InlineData("hevc-hdr10.mp4", true)]
    public async Task EveryKeyFrameCarriesItsParameterSets(string fixture, bool hevc)
    {
        var output = Output("output.ts");
        await RemuxAsync(Fixture(fixture), output, "ts", (0, 4));
        var keys = 0;
        foreach (var packet in Packets(output, AVMediaType.AVMEDIA_TYPE_VIDEO))
        {
            var types = VideoBitstream.SplitNals(packet, 0)
                .Select(range => hevc ? packet[range.Start.Value] >> 1 & 0x3F : packet[range.Start.Value] & 0x1F).ToList();
            var picture = types.FindIndex(type => hevc ? type is >= 16 and <= 21 : type == 5);
            if (picture < 0)
                continue;
            keys++;
            Assert.Contains(hevc ? 33 : 7, types.Take(picture));
            Assert.Contains(hevc ? 34 : 8, types.Take(picture));
        }
        Assert.True(keys > 1);
    }

    /// <summary>文字字幕、PGS、封面与附件不写入 TS：设置中排除并报告，直接要求写入时拒绝。</summary>
    [NativeMediaTheory("remux")]
    [InlineData("cover.mp4", 3, 2)]
    [InlineData("multi.mkv", 3, 2)]
    [InlineData("bitmap.mkv", 2, 1)]
    public async Task TracksThatTsCannotHoldAreLeftOut(string fixture, int kept, int excluded)
    {
        var source = Fixture(fixture, "remux");
        using var index = MediaClipIndex.Open(source);
        foreach (var smart in new[] { false, true })
        {
            var reports = new List<(string Container, IReadOnlyList<string> Tracks)>();
            void Report(string container, IReadOnlyList<string> tracks) => reports.Add((container, tracks));
            var indices = smart
                ? ClipCutPlanning.FrameAccurateSettings(source, index, "ts", null, null, tracksExcluded: Report).StreamIndices
                : ClipCutPlanning.RemuxSettings(source, index, "ts", null, 0, Report).StreamIndices;
            Assert.Equal(kept, indices.Count);
            var (reported, tracks) = Assert.Single(reports);
            Assert.Equal(("ts", excluded), (reported, tracks.Count));
        }
        // 同一来源写成 MKV 时不排除轨道。
        ClipCutPlanning.RemuxSettings(source, index, "mkv", null, 0, (_, _) => Assert.Fail("MKV holds these tracks."));

        var all = Settings(source, "ts");
        all.StreamIndices = [.. all.StreamIndices, all.StreamIndices.Max() + 1];
        var output = Output("rejected.ts");
        await Assert.ThrowsAsync<RemuxExportException>(() => new RemuxExportService().ExportAsync(
            new RemuxExportRequest(output, [new RemuxExportSegment(source, 0, 2, all)])));
        Assert.Empty(Directory.GetFiles(_directory));
    }

    /// <summary>MKV 中的 DVB 字幕写入 TS 与 MKV：混流时全部保留；剪辑时保留选择范围内的字幕，
    /// 起点正在显示的字幕补写在起点。</summary>
    [NativeMediaFact("subtitles")]
    public async Task DvbSubtitlesStayInTsAndMkv()
    {
        var service = new MediaMuxService();
        var broadcast = await service.ProbeAsync(Fixture("bitmap.ts", "subtitles"));
        var source = Output("source.mkv");
        await service.ExportAsync(new MediaMuxRequest(source, "mkv", MediaMuxDefaults.WholeFile(broadcast, [])));
        var muxed = Output("muxed.ts");
        await service.ExportAsync(new MediaMuxRequest(muxed, "ts", MediaMuxDefaults.WholeFile(await service.ProbeAsync(source), [])));
        var expected = Packets(broadcast.Path, AVMediaType.AVMEDIA_TYPE_SUBTITLE);
        Assert.Equal(6, expected.Count);
        Assert.Equal(expected.Take(4), Packets(muxed, AVMediaType.AVMEDIA_TYPE_SUBTITLE).Take(4));

        var frames = FrameAccurateExportTests.Decode(source, out _).OrderBy(frame => frame.Pts).ToList();
        foreach (var container in new[] { "ts", "mkv" })
        {
            var keyframe = Output("keyframe." + container);
            await RemuxAsync(source, keyframe, container, (2, 4));
            var smart = Output("smart." + container);
            FrameAccurateExportSettings settings;
            using (var index = MediaClipIndex.Open(source))
                settings = ClipCutPlanning.FrameAccurateSettings(source, index, container, null, null);
            Assert.Equal(2, settings.StreamIndices.Count);
            await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(smart,
                [new(source, frames[22].Pts, frames[45].Pts, settings)]));
            foreach (var path in new[] { keyframe, smart })
            {
                var packets = Packets(path, AVMediaType.AVMEDIA_TYPE_SUBTITLE);
                Assert.Equal(3, packets.Count);
                Assert.Equal(expected.Skip(1).Take(2), packets.Skip(1).Take(2));
                Assert.Equal(WithoutTimeout(expected[0]), WithoutTimeout(packets[0]));
                Assert.InRange(packets[0][PageTimeout(packets[0])], 1, expected[0][PageTimeout(expected[0])]);
                Assert.Equal(SubtitlePage(source), SubtitlePage(path));
            }
        }

        // MP4 放不下 DVB 字幕。
        using var input = Open(source);
        var subtitle = input.Streams.Single(stream => stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_SUBTITLE);
        Assert.False(RemuxExportService.CanCopyTrack("mp4", subtitle));
    }

    [NativeMediaFact("frameaccurate")]
    public void UnsupportedVideoDoesNotOfferTs()
    {
        using var resolver = new ModernDependencyResolver();
        using var scope = resolver.WithResolver();
        var locale = new LocalizationService();
        locale.SwitchLanguage("zh-CN");
        Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
        foreach (var (fixture, offered) in new[] { ("h264.mp4", true), ("av1.mp4", false), ("vp9.mkv", false), ("prores-timecode.mov", false) })
        {
            var source = Fixture(fixture);
            using var input = Open(source);
            var tracks = RemuxExportService.DescribeTracks(input);
            var video = input.GetVideoStream().Index;
            var container = RemuxExportService.SourceContainer(input, source);
            var dialog = new RemuxExportOptionsViewModel();
            dialog.Initialize(new RemuxExportSettings { Container = container, ReferenceVideoIndex = video, StreamIndices = [video] },
                tracks.Where(track => !track.IsVideoTimecode).Select(track => new RemuxExportTrackChoice
                {
                    Index = track.Index, CanChange = track.Index != video, IsSelected = true, CopyContainers = track.CopyContainers
                }), container, matchesFile: true, "processing");
            Assert.Equal(offered, dialog.Containers.Contains("ts"));
            if (!offered)
                continue;
            Assert.Equal(["mp4", "mkv", "ts"], dialog.Containers);
            Assert.False(dialog.ShowsTsOutputHint || dialog.ShowsProcessingNotice);
            // 换成 TS：说明 TS 的限制和已开启的输出处理，文字字幕取消勾选；换回后恢复。
            dialog.Container = "ts";
            Assert.True(dialog.ShowsTsOutputHint && dialog.ShowsProcessingNotice);
            Assert.False(dialog.ShowsProcessingAvailableHint);
            Assert.Contains(dialog.Tracks, track => track.IsUnsupported && !track.IsSelected);
            dialog.Container = "mp4";
            Assert.All(dialog.Tracks, track => Assert.True(track.IsSelected));
        }
        // 光盘标题没有普通 TS。
        var disc = new RemuxExportOptionsViewModel();
        disc.Initialize(new RemuxExportSettings { Container = "m2ts", Disc = Disc }, [], "m2ts", matchesFile: true);
        Assert.Equal(["m2ts", "mp4", "mkv"], disc.Containers);
    }

    [NativeMediaFact("frameaccurate")]
    public async Task CancellationLeavesNoOutput()
    {
        var source = Fixture("h264.mp4");
        var output = Output("cancelled.ts");
        using var remux = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new RemuxExportService().ExportAsync(
            new RemuxExportRequest(output, [new RemuxExportSegment(source, 0, null, Settings(source, "ts"))]),
            new CancelOnReport<RemuxExportProgress>(remux), remux.Token));
        var frames = FrameAccurateExportTests.DecodeFrames(source);
        using var frameAccurate = new CancellationTokenSource();
        var settings = FrameAccurateExportTests.Settings(source);
        settings.Container = "ts";
        settings.StreamIndices = Settings(source, "ts").StreamIndices;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new FrameAccurateExportService().ExportAsync(
            new FrameAccurateExportRequest(output, [new FrameAccurateExportSegment(source, frames[40], frames[300], settings)]),
            new CancelOnReport<FrameAccurateExportProgress>(frameAccurate), frameAccurate.Token));
        Assert.Empty(Directory.GetFiles(_directory));
    }

    private sealed class CancelOnReport<T>(CancellationTokenSource cancellation) : IProgress<T>
    {
        public void Report(T value) => cancellation.Cancel();
    }

    /// <summary>节目名称的长度只有一个字节：过长的标题截短，不切开字符；较短的不变。</summary>
    [NativeMediaFact("frameaccurate")]
    public unsafe void LongTitlesAreShortenedToFitTheProgramName()
    {
        foreach (var (title, bytes) in new[] { (string.Concat(Enumerable.Repeat("标题", 60)), 249), (new string('a', 300), 250), ("短标题", 9) })
        {
            AVDictionary* metadata = null;
            try
            {
                Assert.True(FF.av_dict_set(&metadata, "title", title, 0) >= 0);
                RemuxExportService.LimitServiceName(&metadata);
                Assert.True(new NativeMetadata(metadata).TryGetValue("title", out var name));
                Assert.StartsWith(name, title);
                Assert.Equal(bytes, Encoding.UTF8.GetByteCount(name));
            }
            finally
            {
                FF.av_dict_free(&metadata);
            }
        }
    }

    [Fact]
    public void OnlyProjectVersion8HoldsTsFromOtherFormats()
    {
        var path = Output("source.mp4");
        File.WriteAllBytes(path, new byte[1024]);
        var project = new CutterProject
        {
            Version = 8, RemuxSettings = new RemuxExportSettings { Container = "ts", StreamIndices = [0] },
            Source = new ProjectSource { Path = path }
        };
        CutterProjectService.PopulateSources(project);
        Assert.True(CutterProjectFile.RequiresContainerVersion(project));
        CutterProjectFile.Validate(project);
        // 按工程保存的格式写出，关键帧与智能剪辑相同。
        Assert.Equal("ts", ProjectExportPlanner.TimelineContainer(project, null, CancellationToken.None));
        project.CutMode = ClipCutMode.FrameAccurate;
        Assert.Equal("ts", ProjectExportPlanner.TimelineContainer(project, null, CancellationToken.None));
        project.Version = 7;
        Assert.Throws<InvalidDataException>(() => CutterProjectFile.Validate(project));
        Assert.False(new RemuxExportSettings { Container = "ts", Disc = Disc }.IsValid);
    }
}
