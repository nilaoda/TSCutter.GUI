using System.Reflection;
using Avalonia.Headless;
using FFmpeg.AutoGen.Abstractions;
using Splat;
using TSCutter.Core.Media;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.UI;
using TSCutter.GUI.Utils.Media;
using TSCutter.GUI.ViewModels;
using TSCutter.GUI.ViewModels.Editing;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>MOV、M4V、WebM 来源默认保持原格式：关键帧剪辑、智能剪辑、合并、编码标记、时间码与工程保存。</summary>
[Collection("Avalonia UI")]
public sealed class OriginalContainerExportTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _directory = Directory.CreateTempSubdirectory("tscutter-original-container-").FullName;

    public void Dispose() => Directory.Delete(_directory, true);

    private static string Fixture(string name, string group = "frameaccurate") =>
        Path.Combine(NativeTestEnvironment.FixtureDirectory(group), name);

    private string Output(string name) => Path.Combine(_directory, name);

    private static FormatContext Open(string path)
    {
        var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        return input;
    }

    /// <summary>以能原样写入 <paramref name="container"/> 的音视频轨道导出给定的时间范围。</summary>
    private static async Task RemuxAsync(string source, string output, string container, params (double Start, double? End)[] ranges)
    {
        RemuxExportSettings settings;
        using (var input = Open(source))
            settings = new RemuxExportSettings
            {
                Container = container, ReferenceVideoIndex = input.GetVideoStream().Index,
                StreamIndices = RemuxExportService.DescribeTracks(input)
                    .Where(track => track.CopyContainers!.Contains(container)).Select(track => track.Index).ToList()
            };
        await new RemuxExportService().ExportAsync(new RemuxExportRequest(output,
            ranges.Select(range => new RemuxExportSegment(source, range.Start, range.End, settings)).ToArray()));
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.mp4", "mov", "mp4")]
    [InlineData("h264.mp4", "m4v", "mp4")]
    [InlineData("hevc-hdr10.mp4", "mov", "mp4")]
    [InlineData("vp9.mkv", "webm", "mkv")]
    [InlineData("av1.mkv", "webm", "mkv")]
    public async Task CutsKeepTheSourceContainerAndMatchTheCommonOne(string fixture, string container, string common)
    {
        var source = Output("source." + container);
        await RemuxAsync(Fixture(fixture), source, container, (0, null));
        using (var input = Open(source))
        {
            Assert.Equal(container, RemuxExportService.SourceContainer(input, source));
            // MKV 与 WebM、MP4 与 MOV 使用同一个解复用器，以文件类型核对确实写成了目标格式。
            var header = File.ReadAllBytes(source).AsSpan(0, 64);
            var type = container switch { "webm" => "webm"u8, "mov" => "ftypqt  "u8, _ => "ftypisom"u8 };
            Assert.True(header.IndexOf(type) >= 0);
        }

        // 智能剪辑：两段都从关键帧之间开始，逐帧核对。
        var numbers = FrameAccurateExportTests.Decode(source, out _).OrderBy(frame => frame.Pts).ToList();
        var smart = Output("smart." + container);
        var settings = FrameAccurateExportTests.Settings(source);
        Assert.Equal(container, settings.Container);
        await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(smart,
            [new(source, numbers[31].Pts, numbers[60].Pts, settings), new(source, numbers[80].Pts, numbers[95].Pts, settings)]));
        Assert.Equal(numbers.Take(new Range(31, 61)).Concat(numbers.Take(new Range(80, 96))).Select(frame => frame.Number),
            FrameAccurateExportTests.DecodeNumbers(smart));

        // 关键帧剪辑与合并：画面与写成 MP4 或 MKV 时相同。
        var kept = Output("keyframe." + container);
        var reference = Output("keyframe." + common);
        await RemuxAsync(source, kept, container, (0, 1), (2, 3));
        await RemuxAsync(source, reference, common, (0, 1), (2, 3));
        Assert.Equal(FrameAccurateExportTests.DecodeNumbers(reference), FrameAccurateExportTests.DecodeNumbers(kept));
        using var expected = Open(reference);
        using var actual = Open(kept);
        Assert.Equal(expected.Streams.Select(stream => stream.Codecpar!.CodecId), actual.Streams.Select(stream => stream.Codecpar!.CodecId));
    }

    /// <summary>ProRes 的档次由四个字符的标记区分，须与源相同；PCM 不转换；丢帧计数的时间码推进到输出首帧。</summary>
    [NativeMediaFact("frameaccurate")]
    public async Task MovKeepsTheProResProfilePcmAndTimecode()
    {
        var source = Fixture("prores-timecode.mov");
        var output = Output("cut.mov");
        await RemuxAsync(source, output, "mov", (2.002, 3.003));
        using var input = Open(source);
        using var result = Open(output);
        unsafe
        {
            AVStream* before = input.GetVideoStream();
            AVStream* after = result.GetVideoStream();
            Assert.Equal(before->codecpar->codec_tag, after->codecpar->codec_tag);
        }
        Assert.Contains(result.Streams, stream => stream.Codecpar?.CodecId == AVCodecID.AV_CODEC_ID_PCM_S24LE);
        Assert.True(result.GetVideoStream().Metadata.TryGetValue("timecode", out var timecode));
        Assert.Equal("01:01:00;02", timecode);
        // MP4 放不下 ProRes，只列为可写入 MOV 与 MKV。
        var video = RemuxExportService.DescribeTracks(input).First(track => track.Type == AVMediaType.AVMEDIA_TYPE_VIDEO);
        Assert.Contains("mov", video.CopyContainers!);
        Assert.DoesNotContain("mp4", video.CopyContainers!);
        // 时间码随视频输出，不作为单独的轨道；导出设置只列出放得下 ProRes 的格式。
        var tracks = RemuxExportService.DescribeTracks(input);
        Assert.Equal([AVMediaType.AVMEDIA_TYPE_DATA], tracks.Where(track => track.IsVideoTimecode).Select(track => track.Type));
        var dialog = new RemuxExportOptionsViewModel();
        dialog.Initialize(new RemuxExportSettings { Container = "mov", ReferenceVideoIndex = video.Index, StreamIndices = [0, 1] },
            tracks.Where(track => !track.IsVideoTimecode).Select(track => new RemuxExportTrackChoice
            {
                Index = track.Index, CanChange = track.Index != video.Index, IsSelected = true, CopyContainers = track.CopyContainers
            }), "mov", matchesFile: true);
        Assert.Equal(["mov", "mkv"], dialog.Containers);
    }

    /// <summary>时间基的一个单位就是一帧时，按时间仍选中该时刻显示的帧，不早一帧；创建时间在输出中只有一份。</summary>
    [NativeMediaFact("frameaccurate")]
    public async Task TimesSelectTheShownFrameWithACoarseTimeBase()
    {
        var source = Fixture("coarse-timebase.mov");
        using (var index = MediaClipIndex.Open(source))
        {
            Assert.Equal((1, 24), (index.TimeBase.num, index.TimeBase.den));
            long Shown(double seconds) => ClipCutPlanning.ShownByPts(index, seconds) - index.OriginPts;
            long From(double seconds) => ClipCutPlanning.FirstPtsFrom(index, seconds) - index.OriginPts;
            // 第 50 帧的时间是 2.08333 秒，显示为 2.083。
            Assert.Equal([49, 50, 50, 48], new[] { 2.082, 2.083, 2.1, 2 }.Select(Shown));
            Assert.Equal([50, 50, 51, 48], new[] { 2.082, 2.083, 2.1, 2 }.Select(From));
            // 查看画面与剪辑选中同一帧；关键帧间隔为 12 帧。
            Assert.Equal([50, 51, 48], new[] { 2.083, 2.1, 2 }.Select(time => ClipCutPlanning.FrameAt(index, time, false).Pts - index.OriginPts));
            Assert.Equal([48, 36], new[] { 2.4, 1.99 }.Select(time => ClipCutPlanning.FrameAt(index, time, true).Pts - index.OriginPts));
            Assert.Equal(48, index.KeyFrameAtOrBefore(ClipCutPlanning.ShownByPts(index, 2)).Pts - index.OriginPts);
        }

        var remuxed = Output("remux.mov");
        await RemuxAsync(source, remuxed, "mov", (2, 3));
        var smart = Output("smart.mov");
        var frames = FrameAccurateExportTests.Decode(source, out _).OrderBy(frame => frame.Pts).ToList();
        await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(smart,
            [new(source, frames[17].Pts, frames[40].Pts, FrameAccurateExportTests.Settings(source))]));
        foreach (var path in new[] { remuxed, smart })
        {
            using var result = Open(path);
            unsafe
            {
                AVFormatContext* raw = result;
                Assert.True(new NativeMetadata(raw->metadata).TryGetValue("creation_time", out var created));
                Assert.Equal("2022-01-30T15:22:30.000000Z", created);
            }
        }
    }

    /// <summary>放不下来源轨道而 MP4 或 MKV 可以时使用后者：MOV 没有封面，WebM 只能放 VP8、VP9、AV1。</summary>
    [NativeMediaTheory("remux")]
    [InlineData("cover.mp4", "copy.mov", "mp4")]
    [InlineData("cover.mp4", "copy.m4v", "m4v")]
    [InlineData("multi.mkv", "copy.webm", "mkv")]
    [InlineData("multi.mkv", "copy.mov", "mkv")]
    [InlineData("multi.mp4", "copy.3gp", "mp4")]
    [InlineData("multi.mp4", "COPY.MOV", "mov")]
    public void TheDefaultContainerHoldsEveryTrack(string fixture, string name, string expected)
    {
        var path = Output(name);
        File.Copy(Fixture(fixture, "remux"), path);
        Assert.Equal(expected, RemuxExportService.SourceContainer(path, CancellationToken.None));
        // 没有保存导出设置的工程写出多个文件时使用同一规则。
        var project = new CutterProject { Source = new ProjectSource { Path = path } };
        Assert.Equal(expected, ProjectExportPlanner.TimelineContainer(project, null, CancellationToken.None));
    }

    [Theory]
    [InlineData("10:00:00:00", 2.32, 25, "10:00:02:08")]
    [InlineData("23:59:59:24", 0.04, 25, "00:00:00:00")]
    [InlineData("00:00:00:00", 3600, 24000.0 / 1001, "00:59:56:10")]
    // 丢帧计数：每分钟开头跳过两个编号，整十分钟不跳。
    [InlineData("00:00:59;29", 1001.0 / 30000, 30000.0 / 1001, "00:01:00;02")]
    [InlineData("00:09:59;29", 1001.0 / 30000, 30000.0 / 1001, "00:10:00;00")]
    [InlineData("00:00:00;00", 600, 30000.0 / 1001, "00:10:00;00")]
    [InlineData("00:00:59;59", 1001.0 / 60000, 60000.0 / 1001, "00:01:00;04")]
    [InlineData("00:00:59.29", 1001.0 / 30000, 30000.0 / 1001, "00:01:00.02")]
    [InlineData("00:00:00;00", 1, 25, null)]
    [InlineData("1:2:3", 1, 25, null)]
    [InlineData("00:00:00:00", double.NaN, 25, null)]
    public void StartTimecodeAdvancesByWholeFrames(string timecode, double seconds, double rate, string? expected) =>
        Assert.Equal(expected, StartTimecode.Shift(timecode, seconds, rate));

    [Theory]
    [InlineData("mov")]
    [InlineData("m4v")]
    [InlineData("webm")]
    public void OnlyProjectVersion8HoldsTheContainers(string container)
    {
        var path = Output("source." + container);
        File.WriteAllBytes(path, new byte[1024]);
        var project = new CutterProject
        {
            Version = 8, RemuxSettings = new RemuxExportSettings { Container = container, StreamIndices = [0] },
            Source = new ProjectSource { Path = path }
        };
        CutterProjectService.PopulateSources(project);
        Assert.True(CutterProjectFile.RequiresContainerVersion(project));
        CutterProjectFile.Validate(project);
        project.Version = 7;
        Assert.Throws<InvalidDataException>(() => CutterProjectFile.Validate(project));
        Assert.EndsWith("." + container, ClipOutputNaming.Generate("{name}", path, "clip", 1, 0, 1, container));
    }

    /// <summary>主窗口：载入 MOV 后文件名、导出设置和文件类型都是 MOV，工程以版本 8 保存；改选 MP4 后不再需要该版本，改选 TS 时需要。</summary>
    [NativeMediaFact("frameaccurate")]
    public async Task TheDesktopDefaultsToTheSourceContainer()
    {
        var source = Fixture("pcm-no-layout.mov");
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            locale.SwitchLanguage("zh-CN");
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            var configuration = new RemoveModeWorkflowTests.MemoryConfiguration();
            Locator.CurrentMutable.RegisterConstant<IConfigurationService>(configuration);
            var main = new MainWindowViewModel(null!, configuration) { VideoPath = source };
            T Get<T>(string name) => (T)typeof(MainWindowViewModel).GetProperty(name, Private)!.GetValue(main)!;
            CutterProject Capture() => (CutterProject)typeof(MainWindowViewModel).GetMethod("CaptureProject", Private)!.Invoke(main, [false])!;
            try
            {
                Assert.True(await (Task<bool>)typeof(MainWindowViewModel).GetMethod("LoadVideoAsync", Private)!.Invoke(main, [null])!);
                Assert.Equal("mov", Get<string>("ClipExtension"));
                Assert.Equal("MOV 文件", Get<string>("ExportFileFilterName"));
                var project = Capture();
                Assert.Equal((8, "mov"), (project.Version, project.RemuxSettings!.Container));
                Get<RemuxExportSettings>("CurrentRemuxSettings").Container = "mp4";
                Assert.True(Capture().Version < 8);
                Assert.Equal("MP4 文件", Get<string>("ExportFileFilterName"));
                Get<RemuxExportSettings>("CurrentRemuxSettings").Container = "ts";
                Assert.Equal((8, "ts"), (Capture().Version, Capture().RemuxSettings!.Container));
                Assert.Equal(("ts", "TS 文件"), (Get<string>("ClipExtension"), Get<string>("ExportFileFilterName")));
            }
            finally
            {
                main.Close();
                await main.KeyFrameStrip.IdleTask;
                await (Task)typeof(MainWindowViewModel).GetField("previewDisposalTask", Private)!.GetValue(main)!;
            }
            return true;
        }, CancellationToken.None);
    }
}
