using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.Editing;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.FFmpeg.Muxing;
using Xunit;

namespace TSCutter.CLI.Tests;

[Collection(nameof(ConsoleCollection))]
public sealed class MediaCommandsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"tscutter-media-{Guid.NewGuid():N}");

    public MediaCommandsTests() => Directory.CreateDirectory(_directory);
    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public async Task ReportAndIndexSyntaxAreCheckedBeforeOpeningTheInput()
    {
        var rejected = await RunAsync(1, "mediainfo", "missing.mkv", "--format", "kv");
        Assert.Contains("Allowed values: text, json", rejected.Error);
        Assert.Empty(rejected.Output);
        foreach (var index in new[] { "-1", "2147483648", "0x2", "audio", "1:", ":1", "1:2:3" })
            Assert.Contains("Invalid --track", (await RunAsync(1, "remux", "-i", "missing.mkv", "-o",
                Path.Combine(_directory, "out.mp4"), "--track=" + index)).Error);
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [FFmpegMediaFact]
    public async Task DefaultProbeIndicesDriveOrderedSelectionAndOnlySelectedTracksAreChecked()
    {
        var source = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(FFmpegMediaFactAttribute.Sample))!, "remux", "multi.mkv");
        var summary = await RunAsync(0, "probe", source, "--format", "json");
        var service = new MediaMuxService();
        var media = await service.ProbeAsync(source);
        Assert.Equal(media.AllStreams.Select(stream => stream.Index), summary.Output.Report().Rows("tracks")
            .Select(track => (int)track.Number("stream_index")));
        Assert.DoesNotContain("General", summary.Output);
        var video = media.Streams.First(stream => stream.Type == AVMediaType.AVMEDIA_TYPE_VIDEO);
        var audio = media.Streams.Last(stream => stream.Type == AVMediaType.AVMEDIA_TYPE_AUDIO);
        var subtitle = media.Streams.First(stream => !stream.CanCopyTo("mp4"));
        var output = Path.Combine(_directory, "selected.mp4");
        // 顺序故意不同于源文件，确认使用原始流索引且不重新排序。
        await RunAsync(0, "remux", "-i", source, "-o", output, "--track", audio.Index.ToString(), "--track", video.Index.ToString());
        var selected = await service.ProbeAsync(output);
        Assert.Equal([audio.Type, video.Type], selected.Streams.Select(stream => stream.Type));
        Assert.Equal([audio.CodecId, video.CodecId], selected.Streams.Select(stream => stream.CodecId));
        Assert.Equal(audio.Language, selected.Streams[0].Language);

        var rejected = Path.Combine(_directory, "rejected.mp4");
        Assert.Contains("cannot hold these tracks", (await RunAsync(3, "remux", "-i", source, "-o", rejected,
            "--track", video.Index.ToString(), "--track", subtitle.Index.ToString())).Error);
        foreach (var indices in new[] { new[] { video.Index.ToString(), "0" + video.Index }, new[] { "999999" } })
            await RunAsync(1, ["remux", "-i", source, "-o", rejected, .. indices.SelectMany(index => new[] { "--track", index })]);
        Assert.Equal([output], Directory.GetFiles(_directory));

        var json = (await RunAsync(0, "mediainfo", source, "--format", "json")).Output.Report();
        Assert.Equal(1, json.Number("schema_version"));
        Assert.Equal("mediainfo", json.Text("command"));
        Assert.Equal(source, json.GetProperty("general").Text("complete_name"));
        Assert.Equal(media.AllStreams.Select(stream => stream.Index), json.Rows("streams").Select(stream => (int)stream.Number("stream_index")));

        var report = await RunAsync(0, "mediainfo", source);
        Assert.StartsWith("General", report.Output);
        Assert.Contains("English", report.Output);
        Assert.DoesNotContain("input-format:", report.Output);
        Assert.Equal(report.Output, (await RunAsync(0, "mediainfo", source, "--format", "text")).Output);
    }

    /// <summary>没有视频轨的文件（包括只有封面图片的音频）不能剪辑和截图：给出一句说明，不写文件。</summary>
    [FFmpegMediaFact]
    public async Task FilesWithoutVideoAreRejected()
    {
        var fixtures = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(FFmpegMediaFactAttribute.Sample))!, "remux");
        foreach (var (name, original, tracks) in new[]
                 {
                     ("audio.ts", "multi.mkv", new[] { "0:1" }),
                     ("audio.mkv", "multi.mkv", ["0:1"]),
                     ("cover.mp4", "cover.mp4", ["0:1", "0:5"])
                 })
        {
            var source = Path.Combine(_directory, name);
            await RunAsync(0, ["remux", "-i", Path.Combine(fixtures, original), "-o", source,
                .. tracks.SelectMany(track => new[] { "--track", track })]);
            var output = Path.Combine(_directory, "out" + Path.GetExtension(name));
            string[][] commands =
            [
                ["cut", source, "-o", output, "--range", "0:1"],
                ["cut", source, "-o", output, "--range", "0:1", "--frame-accurate"],
                ["snapshot", source, "-o", Path.Combine(_directory, "out.png")]
            ];
            foreach (var command in commands)
                Assert.Equal("The file has no video track.", (await RunAsync(ExitCodes.InvalidInput, command)).Error.Trim());
            Assert.Equal([source], Directory.GetFiles(_directory));
            File.Delete(source);
        }
    }

    /// <summary>MP4、MKV 来源剪辑与按工程导出为 TS：放不下的轨道列在标准错误中，输出处理生效，不能写成 M2TS。</summary>
    [FFmpegMediaFact]
    public async Task OtherSourcesAreCutToTs()
    {
        var source = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(FFmpegMediaFactAttribute.Sample))!, "remux", "multi.mkv");
        var service = new MediaMuxService();
        async Task CheckAsync(string path, int audioTracks)
        {
            var probed = await service.ProbeAsync(path);
            Assert.Equal("ts", TsPacketLayout.Detect(path).Extension);
            Assert.Equal(1, probed.Streams.Count(stream => stream.Type == AVMediaType.AVMEDIA_TYPE_VIDEO));
            Assert.Equal(audioTracks, probed.Streams.Count(stream => stream.Type == AVMediaType.AVMEDIA_TYPE_AUDIO));
            Assert.Equal(audioTracks + 1, probed.AllStreams.Count);
        }
        foreach (var arguments in new[] { [], new[] { "--frame-accurate" }, ["--remove"], ["--zero-start-time", "--remove-null-packets", "--remove-stuffing-packets"] })
        {
            var output = Path.Combine(_directory, "cut.ts");
            var cut = await RunAsync(0, ["cut", source, "-o", output, "--range", "2:4", "--overwrite", .. arguments]);
            Assert.Contains("TS cannot hold these source tracks", cut.Error);
            await CheckAsync(output, 2);
        }
        Assert.Contains("cannot be cut to M2TS", (await RunAsync(1, "cut", source, "-o", Path.Combine(_directory, "cut.m2ts"), "--range", "2:4")).Error);

        // 工程保存了 TS 格式和一条音轨：分别导出时各写一个 TS，不再提示未选择的轨道。
        var tracks = (await service.ProbeAsync(source)).Streams;
        var kept = new[] { AVMediaType.AVMEDIA_TYPE_VIDEO, AVMediaType.AVMEDIA_TYPE_AUDIO }
            .Select(type => tracks.First(stream => stream.Type == type).Index).ToList();
        using var index = MediaClipIndex.Open(source);
        long Pts(double seconds) => ClipCutPlanning.FirstPtsFrom(index, seconds);
        foreach (var mode in new[] { ClipCutMode.KeyFrame, ClipCutMode.FrameAccurate })
        {
            var project = new CutterProject
            {
                Version = 8, CutMode = mode, Source = CutterProjectFile.Snapshot(source),
                RemuxSettings = new RemuxExportSettings { Container = "ts", ReferenceVideoIndex = kept[0], StreamIndices = kept },
                Clips = [.. new[] { 1.0, 4.0 }.Select(start => new ProjectClip
                {
                    Name = $"part {start}", StartTime = start, EndTime = start + 2, StartPts = Pts(start), EndPts = Pts(start + 2),
                    StartPosition = 0, EndPosition = 1, FrameAccurate = mode == ClipCutMode.FrameAccurate,
                    IsSelected = true
                })]
            };
            var path = Path.Combine(_directory, "project.tscut");
            await File.WriteAllTextAsync(path, CutterProjectFile.Serialize(project));
            var folder = Directory.CreateDirectory(Path.Combine(_directory, mode.ToString())).FullName;
            var exported = await RunAsync(0, "export", path, "--separate", "--output-dir", folder);
            Assert.DoesNotContain("cannot hold", exported.Error);
            var files = Directory.GetFiles(folder);
            Assert.Equal(2, files.Length);
            foreach (var file in files)
            {
                Assert.EndsWith(".ts", file);
                await CheckAsync(file, 1);
            }

            // 没有保存导出设置的工程（MCP 写出的）按扩展名输出全部轨道，放不下的轨道只在写 TS 时排除；分别导出保持来源格式。
            project.RemuxSettings = null;
            await File.WriteAllTextAsync(path, CutterProjectFile.Serialize(project));
            var joined = Path.Combine(_directory, $"{mode}.ts");
            Assert.Contains("cannot hold these source tracks", (await RunAsync(0, "export", path, "-o", joined)).Error);
            await CheckAsync(joined, 2);
            var original = Directory.CreateDirectory(Path.Combine(_directory, mode + "-original")).FullName;
            Assert.DoesNotContain("cannot hold", (await RunAsync(0, "export", path, "--separate", "--output-dir", original)).Error);
            foreach (var file in Directory.GetFiles(original))
            {
                Assert.EndsWith(".mkv", file);
                Assert.Equal((await service.ProbeAsync(source)).AllStreams.Count, (await service.ProbeAsync(file)).AllStreams.Count);
            }
            Assert.Equal(2, Directory.GetFiles(original).Length);
        }
    }

    [FFmpegMediaFact]
    public async Task MediaInfoJsonListsTrackDetailsFromTheReport()
    {
        var directory = Path.GetDirectoryName(FFmpegMediaFactAttribute.Sample)!;
        var streams = (await RunAsync(0, "mediainfo", Path.Combine(directory, "hevc-hdr10.mp4"), "--format", "json")).Output
            .Report().Rows("streams").ToArray();
        var video = streams.Single(stream => stream.Text("type") == "video");
        Assert.Equal(["Main 10"], video.Rows("profiles").Select(profile => profile.GetString()));
        Assert.Equal("hvc1", video.Text("codec_id"));
        Assert.Contains("HDR10", video.Text("hdr_format"));
        Assert.Equal("16:9", video.Text("display_aspect_ratio"));
        Assert.Equal("yuv", video.Text("color_space"));
        Assert.Equal("4:2:0", video.Text("chroma_subsampling"));
        Assert.Equal(10, video.Number("bit_depth"));
        Assert.Equal("limited", video.Text("color_range"));
        Assert.Equal("bt2020", video.Text("color_primaries"));
        Assert.Equal("smpte2084", video.Text("transfer_characteristics"));
        Assert.Equal("bt2020_ncl", video.Text("matrix_coefficients"));
        Assert.True(video.Number("stream_size") > 0);
        Assert.Equal("VideoHandler", video.GetProperty("metadata").Text("handler_name"));
        var audio = streams.Single(stream => stream.Text("type") == "audio");
        Assert.Equal("mono", audio.Text("channel_layout"));
        Assert.Null(audio.Text("color_primaries"));
    }

    [FFmpegMediaFact]
    public async Task MediaInfoJsonDescribesVideoScanType()
    {
        var directory = Path.GetDirectoryName(FFmpegMediaFactAttribute.Sample)!;
        (string Name, string ScanType, string? StoreMethod, string? ScanOrder, string? PictureStructure)[] cases =
        [
            ("interlaced.ts", "mbaff", "interleaved_fields", "bff", null),
            ("mpeg2.ts", "interlaced", null, "tff", "frame"),
            ("h264.ts", "progressive", null, null, null)
        ];
        foreach (var (name, scanType, storeMethod, scanOrder, pictureStructure) in cases)
        {
            var streams = (await RunAsync(0, "mediainfo", Path.Combine(directory, name), "--format", "json")).Output.Report()
                .Rows("streams").ToArray();
            var video = streams.Single(stream => stream.Text("type") == "video");
            Assert.Equal(scanType, video.Text("scan_type"));
            Assert.Equal(storeMethod, video.Text("scan_store_method"));
            Assert.Equal(scanOrder, video.Text("scan_order"));
            Assert.Equal(pictureStructure, video.Text("picture_structure"));
            // 音轨也带这几个字段，值为 null。
            Assert.All(streams.Where(stream => stream.Text("type") != "video"), stream =>
                Assert.Null(stream.Text("scan_type")));
        }
    }

    [FFmpegMediaFact]
    public async Task OverwriteReplacesExistingCutAndRemuxTargets()
    {
        var source = Path.Combine(_directory, "recording.ts");
        File.Copy(FFmpegMediaFactAttribute.Sample, source);
        var cut = Path.Combine(_directory, "cut.mkv");
        var remux = Path.Combine(_directory, "remux.mkv");
        File.WriteAllText(cut, "existing");
        File.WriteAllText(remux, "existing");
        string[] cutArgs = ["cut", source, "-o", cut, "--range", "1:3"];
        string[] remuxArgs = ["remux", "-i", source, "-o", remux];

        Assert.Contains("add --overwrite", (await RunAsync(ExitCodes.FileError, cutArgs)).Error);
        Assert.Contains("add --overwrite", (await RunAsync(ExitCodes.FileError, remuxArgs)).Error);
        Assert.Contains("different file", (await RunAsync(ExitCodes.FileError, "remux", "-i", source, "-o", source,
            "--overwrite")).Error);
        Assert.Equal("existing", File.ReadAllText(cut));
        Assert.Equal("existing", File.ReadAllText(remux));

        await RunAsync(0, [.. cutArgs, "--overwrite"]);
        await RunAsync(0, [.. remuxArgs, "--overwrite"]);
        var service = new MediaMuxService();
        Assert.NotEmpty((await service.ProbeAsync(cut)).Streams);
        Assert.NotEmpty((await service.ProbeAsync(remux)).Streams);
        Assert.Equal(File.ReadAllBytes(FFmpegMediaFactAttribute.Sample), File.ReadAllBytes(source));
        Assert.Equal(["cut.mkv", "recording.ts", "remux.mkv"],
            Directory.EnumerateFileSystemEntries(_directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [FFmpegMediaFact]
    public async Task AudioCommandsReportCancellationDuringInputOpen()
    {
        var source = Path.Combine(_directory, "recording.ts");
        File.Copy(FFmpegMediaFactAttribute.Sample, source);
        var output = Path.Combine(_directory, "cut.ts");
        var previous = MediaFileAccessHost.Current;
        try
        {
            // audio 在重新打开媒体进行静音检测时取消，cut 在准备合并分析时取消。
            foreach (var (open, args) in new (int Open, string[] Args)[]
                     {
                         (2, ["audio", source]),
                         (1, ["cut", source, "-o", output, "--range", "1:3", "--merge-stereo", "auto"])
                     })
            {
                using var cancellation = new CancellationTokenSource();
                MediaFileAccessHost.Current = new CancelOnInputOpen(open, cancellation);
                var result = await RunAsync(ExitCodes.Cancelled, cancellation.Token, args);
                Assert.Equal("Cancelled.", result.Error.Trim());
                Assert.Empty(result.Output);
                using var released = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.None);
            }
        }
        finally
        {
            MediaFileAccessHost.Current = previous;
        }
        Assert.False(File.Exists(output));
    }

    private static Task<(string Output, string Error)> RunAsync(int expected, params string[] args) =>
        RunAsync(expected, CancellationToken.None, args);

    private static async Task<(string Output, string Error)> RunAsync(int expected, CancellationToken token, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var previous = (Console.Out, Console.Error);
        try
        {
            Console.SetOut(output);
            Console.SetError(error);
            var code = await CommandLine.RunAsync([.. args, "--lang", "en-US"], token);
            Assert.True(code == expected, $"exit {code}: {error} {output}");
            return (output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(previous.Out);
            Console.SetError(previous.Error);
        }
    }

    private sealed class CancelOnInputOpen(int cancelOnOpen, CancellationTokenSource cancellation) : IMediaFileAccess
    {
        private int opens;
        public bool IsRestricted => false;

        public void DemandReadable(string path)
        {
            if (++opens == cancelOnOpen)
                cancellation.Cancel();
        }

        public void DemandOutput(string path) => throw new NotSupportedException();
        public void BeginMediaOutput(string path, IEnumerable<string> sources) => throw new NotSupportedException();
        public void PublishOutput(string temporaryPath, string outputPath, bool overwrite) => throw new NotSupportedException();
    }
}
