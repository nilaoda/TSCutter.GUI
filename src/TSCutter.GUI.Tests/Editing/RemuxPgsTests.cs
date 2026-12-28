using Avalonia;
using Avalonia.Headless;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using FFmpeg.AutoGen.Abstractions;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Splat;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Services.Preview;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Tests.UI;
using TSCutter.GUI.Utils.Media;
using TSCutter.GUI.ViewModels;
using TSCutter.GUI.ViewModels.Editing;
using Xunit;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.GUI.Tests.Editing;

[Collection("Avalonia UI")]
public sealed class RemuxPgsTests
{
    [RemuxExportFact]
    public async Task PgsClipsPreserveActivePicturesPaletteUpdatesAndClears()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "bitmap.mkv");
            using var originalVideo = OpenVideo(source);
            using var original = Load(source, originalVideo);
            var settings = new RemuxExportSettings
            {
                Container = "mkv", ReferenceVideoIndex = 0, StreamIndices = [0, 1, 2],
                TimelineOriginSeconds = originalVideo.TimelineOriginSeconds
            };
            foreach (var (start, end) in new (double, double?)[] { (0, 2), (2, 4), (4, 6), (6, null) })
            {
                var output = Path.Combine(Path.GetTempPath(), $"tscutter-pgs-{Guid.NewGuid():N}.mkv");
                try
                {
                    await new RemuxExportService().ExportAsync(new(output, [new(source, start, end, settings)]));
                    using var video = OpenVideo(output);
                    using var subtitles = Load(output, video);
                    foreach (var time in new[] { 0d, 0.5, 1.5, 2.02 })
                    {
                        if (time >= video.GetVideoDurationInSeconds() - 0.002)
                            continue;
                        using var expected = original.Render(start + time, new PixelSize(320, 180));
                        using var actual = subtitles.Render(time, new PixelSize(320, 180));
                        Assert.Equal(Signature(expected), Signature(actual));
                    }
                    Assert.Null(subtitles.Render(video.GetVideoDurationInSeconds() + 0.1, new PixelSize(320, 180)));
                }
                finally { File.Delete(output); }
            }
            return true;
        }, CancellationToken.None);
    }

    /// <summary>
    /// 拼接时刻正好落在两个毫秒之间时，前一段的清屏与后一段的起点状态须取整到同一毫秒。
    /// 改写素材的时间刻度，使第二段与第三段的接缝在 5.9145 秒。
    /// </summary>
    [RemuxExportFact]
    public async Task PgsMergeKeepsTheClearAndTheNextStateInOrderBetweenMilliseconds()
    {
        const int scale = 985_750;
        var source = Path.Combine(Path.GetTempPath(), $"tscutter-pgs-{Guid.NewGuid():N}-source.mkv");
        var output = Path.Combine(Path.GetTempPath(), $"tscutter-pgs-{Guid.NewGuid():N}.mkv");
        try
        {
            var data = File.ReadAllBytes(Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "bitmap.mkv"));
            // TimestampScale：默认 1,000,000 纳秒。
            var position = data.AsSpan().IndexOf<byte>([0x2A, 0xD7, 0xB1, 0x83, 0x0F, 0x42, 0x40]);
            Assert.True(position >= 0);
            data[position + 4] = scale >> 16;
            data[position + 5] = (scale >> 8) & 0xFF;
            data[position + 6] = scale & 0xFF;
            File.WriteAllBytes(source, data);
            var settings = new RemuxExportSettings { Container = "mkv", ReferenceVideoIndex = 0, StreamIndices = [0, 2] };
            // 关键帧间隔 2000 个刻度。
            const double interval = 2000 * scale / 1e9;
            RemuxExportSegment Clip(int start, int end) =>
                new(source, start * interval, end * interval, settings, EndExclusive: true);
            await new RemuxExportService().ExportAsync(new(output, [Clip(1, 3), Clip(1, 2), Clip(1, 2)]));
            using var input = FormatContext.OpenInputUrl(output);
            input.LoadStreamInfo();
            var times = input.ReadPackets().Where(packet => packet.StreamIndex == 1).Select(packet => packet.Pts).ToArray();
            Assert.Equal(times.Order(), times);
            // 接缝处依次是清屏与起点状态。
            Assert.Equal(2, times.Count(time => Math.Abs(time - 5914.5) < 1));
        }
        finally { File.Delete(source); File.Delete(output); }
    }

    [RemuxExportFact]
    public async Task PgsMergeStartsTheNextPictureAtTheSpliceAndMp4StillRejectsPgs()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "bitmap.mkv");
            using var originalVideo = OpenVideo(source);
            using var original = Load(source, originalVideo);
            var settings = new RemuxExportSettings
            {
                Container = "mkv", ReferenceVideoIndex = 0, StreamIndices = [0, 2],
                TimelineOriginSeconds = originalVideo.TimelineOriginSeconds
            };
            var output = Path.Combine(Path.GetTempPath(), $"tscutter-pgs-{Guid.NewGuid():N}.mkv");
            var mp4 = Path.ChangeExtension(output, ".mp4");
            try
            {
                await new RemuxExportService().ExportAsync(new(output,
                    [new(source, 0, 2, settings), new(source, 6, null, settings)]));
                using var video = OpenVideo(output);
                using var subtitles = Load(output, video);
                using var expected = original.Render(6.5, new PixelSize(320, 180));
                using var actual = subtitles.Render(2.54, new PixelSize(320, 180));
                Assert.Equal(Signature(expected), Signature(actual));
                Assert.Null(subtitles.Render(3.54, new PixelSize(320, 180)));
                settings.Container = "mp4";
                var error = await Assert.ThrowsAsync<RemuxExportException>(() => new RemuxExportService()
                    .ExportAsync(new(mp4, [new(source, 0, 2, settings)])));
                Assert.Equal(RemuxExportError.UnsupportedTrack, error.Code);
                Assert.False(File.Exists(mp4));
            }
            finally { File.Delete(output); File.Delete(mp4); }
            return true;
        }, CancellationToken.None);
    }

    /// <summary>
    /// M2TS 来源剪辑后封装为 MKV 或直接写出 M2TS：每段起点显示当时的字幕，接缝处不延续上一段的字幕，
    /// 起点之前的显示集合不写入。素材每 2 秒一个关键帧。
    /// </summary>
    [RemuxExportFact]
    public async Task TransportStreamClipsStartWithTheActivePicture()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("tscutter-pgs-clips-").FullName;
            try
            {
                var source = Path.Combine(directory, "source.m2ts");
                var muxer = new MediaMuxService();
                var media = await muxer.ProbeAsync(Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "bitmap.mkv"));
                await muxer.ExportAsync(new(source, "m2ts", media.Streams
                    .Where(stream => stream.Type is AVMediaType.AVMEDIA_TYPE_VIDEO or AVMediaType.AVMEDIA_TYPE_SUBTITLE)
                    .Select(stream => new MediaMuxTrack(media, stream, "", "", 0, false, false)).ToArray()));
                using var originalVideo = OpenVideo(source);
                using var original = Load(source, originalVideo);
                using var index = MediaClipIndex.Open(source);

                foreach (var container in new[] { "mkv", "m2ts" })
                foreach (var ranges in new (double Start, double End)[][]
                         {
                             [(2, 4)], [(4, 6)], [(2, 4), (6, 8)], [(0, 2), (4, 6)], [(0, 4), (6, 8)]
                         })
                {
                    // 单段的 M2TS 与来源逐字节相同，不补写。
                    if (container == "m2ts" && ranges.Length == 1)
                        continue;
                    var keyFrames = Path.Combine(directory, "keyframes." + container);
                    // 从头保留时从文件开头开始，第一个包不是画面。
                    long Position(double seconds) => seconds <= 0 ? 0 :
                        seconds >= 8 ? new FileInfo(source).Length : index.KeyFrameAtOrBefore(index.ToPts(seconds + 0.01)).Position;
                    var merge = new TsClipMergeRequest
                    {
                        SourcePath = source,
                        OutputPath = container == "m2ts" ? keyFrames : ClipExportTask.TemporaryCutPath(keyFrames, "m2ts"),
                        Ranges = ranges.Select(range => new TsClipMergeRange(Position(range.Start), Position(range.End),
                            range.Start, range.End)).ToArray()
                    };
                    await ExportAsync(ClipExportTask.TsMerge("cut", merge, null, null), keyFrames, ranges);
                }
                foreach (var container in new[] { "mkv", "m2ts" })
                foreach (var ranges in new (double Start, double End)[][]
                         {
                             [(2.2, 2.8)], [(3.52, 4.6)], [(0, 2.88), (3.52, 5.6)], [(0, 4), (6, 7.6)], [(2.2, 2.8), (6.2, 7.4), (3.2, 3.8)]
                         })
                {
                    var smart = Path.Combine(directory, "smart." + container);
                    using var input = FormatContext.OpenInputUrl(source);
                    input.LoadStreamInfo();
                    var settings = ClipExportSettings.CreateFrameAccurate(input, index.VideoIndex, null, "m2ts");
                    var request = new FrameAccurateExportRequest(
                        container == "m2ts" ? smart : ClipExportTask.TemporaryCutPath(smart, "m2ts"),
                        ranges.Select(range => new FrameAccurateExportSegment(source, index.ToPts(range.Start),
                            index.ToPts(range.End), settings, EndExclusive: true)).ToArray());
                    await ExportAsync(ClipExportTask.FrameAccurate("smart", request, null, null), smart, ranges);
                }

                async Task ExportAsync(ClipExportTask task, string output, (double Start, double End)[] ranges)
                {
                    await (output.EndsWith(".mkv", StringComparison.Ordinal) ? task.ThenRemux(output, "mkv") : task).Run(new AudioRebuildSideFiles(output), null, CancellationToken.None);
                    using var video = OpenVideo(output);
                    using var subtitles = Load(output, video);
                    var position = 0d;
                    foreach (var (start, end) in ranges)
                    {
                        for (var time = 0.02; time < end - start; time += 0.2)
                        {
                            using var expected = original.Render(start + time, new PixelSize(320, 180));
                            using var actual = subtitles.Render(position + time, new PixelSize(320, 180));
                            Assert.True(Signature(expected) == Signature(actual),
                                $"{Path.GetFileName(output)} {string.Join(" ", ranges)}: {start + time:F2}");
                        }
                        position += end - start;
                    }
                }
            }
            finally { Directory.Delete(directory, recursive: true); }
            return true;
        }, CancellationToken.None);
    }

    /// <summary>MKV 来源的智能剪辑：每段显示的字幕与原片同一时刻相同，接缝处不延续上一段的字幕；拼接两个文件时相同。</summary>
    [RemuxExportFact]
    public async Task MatroskaSmartCutsShowTheSamePictures()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("tscutter-pgs-smart-").FullName;
            try
            {
                var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "bitmap.mkv");
                var copy = Path.Combine(directory, "copy.mkv");
                File.Copy(source, copy);
                using var originalVideo = OpenVideo(source);
                using var original = Load(source, originalVideo);
                using var index = MediaClipIndex.Open(source);
                var length = originalVideo.GetVideoDurationInSeconds();
                FrameAccurateExportSettings settings;
                using (var input = FormatContext.OpenInputUrl(source))
                {
                    input.LoadStreamInfo();
                    var remux = ClipExportSettings.CreateRemux(input, index.VideoIndex, index.OriginPts, index.TimeBase, "mkv");
                    settings = ClipExportSettings.CreateFrameAccurate(input, index.VideoIndex, remux, "mkv");
                    Assert.Equal([0, 1, 2], settings.StreamIndices.Order());
                    remux.Container = "mp4";
                    Assert.DoesNotContain(2, ClipExportSettings.CreateFrameAccurate(input, index.VideoIndex, remux, "mp4").StreamIndices);
                }
                foreach (var joined in new[] { false, true })
                foreach (var ranges in new (double Start, double? End)[][]
                         {
                             [(2.2, 2.8)], [(3.52, 4.6)], [(5.2, null)], [(0, 2.88), (3.52, 5.6)], [(2.2, 2.8), (6.2, 7.4), (3.2, 3.8)]
                         })
                {
                    var output = Path.Combine(directory, "smart.mkv");
                    var segments = ranges.Select((range, i) => new FrameAccurateExportSegment(joined && i % 2 == 1 ? copy : source,
                        index.ToPts(range.Start), range.End is { } end ? index.ToPts(end) : null, settings, EndExclusive: range.End is not null));
                    await new FrameAccurateExportService().ExportAsync(new(output, segments.ToArray()) { IsOrdinaryJoiner = joined });
                    using (var video = OpenVideo(output))
                    using (var subtitles = Load(output, video))
                    {
                        var position = 0d;
                        foreach (var (start, end) in ranges)
                        {
                            var stop = end ?? length;
                            for (var time = 0.02; time < stop - start; time += 0.2)
                            {
                                using var expected = original.Render(start + time, new PixelSize(320, 180));
                                using var actual = subtitles.Render(position + time, new PixelSize(320, 180));
                                Assert.True(Signature(expected) == Signature(actual), $"{joined} {string.Join(" ", ranges)}: {start + time:F2}");
                            }
                            position += stop - start;
                        }
                    }
                    File.Delete(output);
                }
            }
            finally { Directory.Delete(directory, recursive: true); }
            return true;
        }, CancellationToken.None);
    }

    /// <summary>
    /// MKV 来源的 DVD 字幕与文字字幕：起点处仍在显示的保留剩余时间，跨越终点的在终点结束。素材在 1 秒处显示 4 秒的字幕，
    /// 起点前隔着多个关键帧。直播式写出的 MKV 不记录时长，保留到末尾时同样输出。
    /// </summary>
    [NativeMediaTheory("remux")]
    [InlineData(AVCodecID.AV_CODEC_ID_DVD_SUBTITLE, false)]
    [InlineData(AVCodecID.AV_CODEC_ID_DVD_SUBTITLE, true)]
    [InlineData(AVCodecID.AV_CODEC_ID_SUBRIP, false)]
    public async Task MatroskaSmartCutsClipSubtitles(AVCodecID codec, bool live)
    {
        var directory = Directory.CreateTempSubdirectory("tscutter-dvd-subtitles-").FullName;
        try
        {
            var source = Path.Combine(directory, "source.mkv");
            var output = Path.Combine(directory, "smart.mkv");
            var stop = (ushort)Math.Round(4 * 90_000 / 1024.0);
            // DVD 字幕：长度与控制段位置、一字节图形数据、显示（日期 0）和停止两组控制。
            byte[] data = codec == AVCodecID.AV_CODEC_ID_SUBRIP ? [0x31]
                : [0, 17, 0, 5, 0xFF, 0, 0, 0, 11, 1, 0xFF, (byte)(stop >> 8), (byte)stop, 0, 11, 2, 0xFF];
            WriteSubtitle(source, codec, data, 1000, 4000, live);
            var settings = new FrameAccurateExportSettings { Container = "mkv", VideoIndex = 0, StreamIndices = [0, 1] };
            using var index = MediaClipIndex.Open(source);
            FrameAccurateExportSegment Clip(double start, double? end) => new(source, index.ToPts(start),
                end is { } value ? index.ToPts(value) : null, settings, EndExclusive: end is not null);
            await new FrameAccurateExportService().ExportAsync(new(output, [Clip(4.52, 6), Clip(0.52, 2), Clip(6, 7), Clip(2.52, null)]));
            using var input = FormatContext.OpenInputUrl(output);
            input.LoadStreamInfo();
            var subtitles = ReadTimes(input, 1);
            // 显示控制的时间单位约 11 毫秒，写入的结束时间会取整到该单位。
            Assert.Collection(subtitles, first => Near(0, 480, first), second => Near(1960, 1000, second), third => Near(3960, 2480, third));

            static void Near(long pts, long duration, (long Pts, long Duration) actual)
            {
                Assert.InRange(actual.Pts, pts - 1, pts + 1);
                Assert.InRange(actual.Duration, duration - 15, duration + 15);
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    /// <summary>
    /// 裁剪跨越切点的 ASS 动画时改写其中的时间，两种剪辑以及拼接两个文件的画面都与原片相同。素材在 1 秒处显示 5 秒，
    /// 动画分别在切点前结束、恰好在切点结束和跨越切点。
    /// </summary>
    [NativeMediaTheory("remux")]
    [InlineData(@"{\move(10,20,300,150)}text")]
    [InlineData(@"{\move(10,20,300,150,500,3500)}text")]
    [InlineData(@"{\move(10,20,300,150,0,600)}text")]
    [InlineData(@"{\fad(1600,2000)}text")]
    [InlineData(@"{\fade(200,40,160,0,1500,2500,4800)}text")]
    [InlineData(@"{\t(\fscx200\frz40)}text")]
    [InlineData(@"{\t(2,\fscx200)\t(500,3000,0.5,\clip(0,0,200,170))}te{\t(0,1000,\fs40)}xt")]
    [InlineData(@"{\k}one {\k200}two {\k100}three")]
    [InlineData(@"{\an5\1c&H0000FF&}字{\kf300}one {\k80}two {\K120}three {\kt350\ko100}four")]
    public async Task ClippedAssEffectsKeepTheirPictures(string text)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var directory = Directory.CreateTempSubdirectory("tscutter-ass-effects-").FullName;
            try
            {
                var source = Path.Combine(directory, "source.mkv");
                var output = Path.Combine(directory, "output.mkv");
                WriteSubtitle(source, AVCodecID.AV_CODEC_ID_ASS, Encoding.UTF8.GetBytes("0,0,Default,,0,0,0,," + text), 1000, 5000,
                    header: "[Script Info]\nScriptType: v4.00+\nPlayResX: 320\nPlayResY: 180\n\n[V4+ Styles]\n" +
                        "Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, " +
                        "Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, " +
                        "MarginR, MarginV, Encoding\nStyle: Default,Arial,28,&H00FFFFFF,&H0000FF00,&H00000000,&H00000000,0,0,0,0," +
                        "100,100,0,0,1,1,0,2,5,5,5,1\n\n[Events]\n" +
                        "Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n");
                using var originalVideo = OpenVideo(source);
                using var original = Load(source, originalVideo);
                using var index = MediaClipIndex.Open(source);
                var copy = Path.Combine(directory, "copy.mkv");
                File.Copy(source, copy);
                foreach (var mode in new[] { "keyframe", "smart", "joined" })
                {
                    (double Start, double End)[] ranges = [(2, 4), (4, 5)];
                    if (mode != "keyframe")
                        await new FrameAccurateExportService().ExportAsync(new(output, ranges.Select((range, i) => new FrameAccurateExportSegment(
                            mode == "joined" && i > 0 ? copy : source, index.ToPts(range.Start), index.ToPts(range.End), new FrameAccurateExportSettings
                                { Container = "mkv", VideoIndex = 0, StreamIndices = [0, 1] }, EndExclusive: true)).ToArray()));
                    else
                        await new RemuxExportService().ExportAsync(new(output, ranges.Select(range => new RemuxExportSegment(source,
                            range.Start, range.End, new RemuxExportSettings
                            {
                                Container = "mkv", ReferenceVideoIndex = 0, StreamIndices = [0, 1],
                                TimelineOriginSeconds = originalVideo.TimelineOriginSeconds
                            }, EndExclusive: true)).ToArray()));
                    using (var video = OpenVideo(output))
                    using (var subtitles = Load(output, video))
                    {
                        var offset = 0d;
                        foreach (var (start, end) in ranges)
                        {
                            for (var time = 0.02; time < end - start; time += 0.12)
                            {
                                using var expected = original.Render(start + time, new PixelSize(320, 180));
                                using var actual = subtitles.Render(offset + time, new PixelSize(320, 180));
                                Assert.True(expected is not null && Signature(expected) == Signature(actual), $"{mode} {start + time:F2}");
                            }
                            offset += end - start;
                        }
                    }
                    File.Delete(output);
                }
            }
            finally { Directory.Delete(directory, recursive: true); }
            return true;
        }, CancellationToken.None);
    }

    /// <summary>PGS 包带有显示时长时，跨越片段终点的部分不计入，否则输出的总时长会变长。</summary>
    [RemuxExportFact]
    public async Task MatroskaSmartCutsEndPgsDurationsWithTheClip()
    {
        var directory = Directory.CreateTempSubdirectory("tscutter-pgs-duration-").FullName;
        try
        {
            var source = Path.Combine(directory, "source.mkv");
            var output = Path.Combine(directory, "smart.mkv");
            byte[] displaySet = [0x16, 0, 11, 1, 64, 0, 180, 0x10, 0, 0, 0x80, 0, 0, 0, 0x80, 0, 0];
            WriteSubtitle(source, AVCodecID.AV_CODEC_ID_HDMV_PGS_SUBTITLE, displaySet, 1000, 4000);
            using var index = MediaClipIndex.Open(source);
            await new FrameAccurateExportService().ExportAsync(new(output, [new(source, index.ToPts(0.52), index.ToPts(2),
                new FrameAccurateExportSettings { Container = "mkv", VideoIndex = 0, StreamIndices = [0, 1] }, EndExclusive: true)]));
            using var input = FormatContext.OpenInputUrl(output);
            input.LoadStreamInfo();
            Assert.Equal((480L, 1000L), ReadTimes(input, 1)[0]);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static unsafe List<(long Pts, long Duration)> ReadTimes(FormatContext input, int index)
    {
        var result = new List<(long, long)>();
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* raw = packet;
            if (raw->stream_index == index)
                result.Add((raw->pts, raw->duration));
        }
        return result;
    }

    // 用素材的画面和一个字幕包写出 MKV，时间单位为毫秒。
    private static unsafe void WriteSubtitle(string path, AVCodecID codec, byte[] data, long pts, long duration, bool live = false,
        string? header = null)
    {
        using var input = FormatContext.OpenInputUrl(Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "bitmap.mkv"));
        input.LoadStreamInfo();
        AVFormatContext* output = null;
        FFmpegException.Check(FF.avformat_alloc_output_context2(&output, null, "matroska", path));
        try
        {
            var picture = FF.avformat_new_stream(output, null);
            FFmpegException.Check(FF.avcodec_parameters_copy(picture->codecpar, ((AVStream*)input.Streams[0])->codecpar));
            var subtitle = FF.avformat_new_stream(output, null);
            subtitle->codecpar->codec_type = AVMediaType.AVMEDIA_TYPE_SUBTITLE;
            subtitle->codecpar->codec_id = codec;
            if (header is not null)
            {
                var bytes = Encoding.UTF8.GetBytes(header);
                subtitle->codecpar->extradata = (byte*)FF.av_mallocz((ulong)bytes.Length + 64);
                subtitle->codecpar->extradata_size = bytes.Length;
                bytes.CopyTo(new Span<byte>(subtitle->codecpar->extradata, bytes.Length));
            }
            FFmpegException.Check(FF.avio_open2(&output->pb, path, 2, null, null));
            if (live)
                FFmpegException.Check(FF.av_opt_set(output->priv_data, "live", "1", 0));
            FFmpegException.Check(FF.avformat_write_header(output, null));
            var written = false;
            foreach (var packet in input.ReadPackets())
            {
                AVPacket* raw = packet;
                if (raw->stream_index != 0)
                    continue;
                if (!written && raw->pts >= pts)
                {
                    written = true;
                    using var added = new Packet();
                    AVPacket* target = added;
                    FFmpegException.Check(FF.av_new_packet(target, data.Length));
                    data.CopyTo(new Span<byte>(target->data, target->size));
                    target->stream_index = 1;
                    target->pts = target->dts = pts;
                    target->duration = duration;
                    FFmpegException.Check(FF.av_interleaved_write_frame(output, target));
                }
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

    /// <summary>导出设置只在所选字幕会用到“快速定位”时显示这个选项：PGS 不用，文字字幕和 DVD 字幕使用。</summary>
    [NativeMediaTheory("remux")]
    [InlineData(AVCodecID.AV_CODEC_ID_HDMV_PGS_SUBTITLE, false)]
    [InlineData(AVCodecID.AV_CODEC_ID_DVD_SUBTITLE, true)]
    [InlineData(AVCodecID.AV_CODEC_ID_SUBRIP, true)]
    public async Task ExportSettingsOfferSubtitleSeekingOnlyWhenItIsUsed(AVCodecID codec, bool offered)
    {
        var directory = Directory.CreateTempSubdirectory("tscutter-subtitle-seek-").FullName;
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        try
        {
            await session.Dispatch<bool>(async () =>
            {
                using var resolver = new ModernDependencyResolver();
                using var scope = resolver.WithResolver();
                var localization = new LocalizationService();
                localization.SwitchLanguage("en-US");
                Locator.CurrentMutable.RegisterConstant<ILocalizationService>(localization);
                var source = Path.Combine(directory, "source.mkv");
                WriteSubtitle(source, codec, [0x31], 1000, 1000);
                var manager = DispatchProxy.Create<IDialogManager, OptionsDialogs>();
                var vm = new MainWindowViewModel(new DialogService(manager,
                    viewModelFactory: type => Activator.CreateInstance(type)!), new MemoryConfiguration()) { VideoPath = source };
                try
                {
                    Assert.True(await (Task<bool>)typeof(MainWindowViewModel)
                        .GetMethod("LoadVideoAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, [null])!);
                    await vm.ExportSettings.Format.ConfigureCommand.ExecuteAsync(null);
                    var options = Assert.IsType<RemuxExportOptionsViewModel>(((OptionsDialogs)manager).Options);
                    Assert.True(options.Tracks.Single(track => track.Index == 1).IsSelected);
                    Assert.Equal(offered, options.CanUseFastSubtitleSeek);
                }
                finally { vm.Close(); }
                // 后台取帧结束后才释放文件。
                for (var attempt = 0; ; attempt++)
                {
                    try { File.Delete(source); break; }
                    catch (IOException) when (attempt < 100) { await Task.Delay(50); }
                }
                return true;
            }, CancellationToken.None);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    public class OptionsDialogs : DispatchProxy
    {
        internal RemuxExportOptionsViewModel? Options { get; private set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name != "ShowDialogAsync")
                throw new NotSupportedException(method.ToString());
            Options = (RemuxExportOptionsViewModel)args![1]!;
            return Task.FromResult<bool?>(false);
        }
    }

    private sealed class MemoryConfiguration : IConfigurationService
    {
        public AppConfig CurrentConfig { get; } = new() { PreferHardwareDecoding = false };
        public void Load() { }
        public void Save() { }
        public void ApplyTheme(string theme) { }
        public void ApplyLanguage(string language) { }
    }

    // 与分类起始值共用枚举值的编码，显示编码自己的名称。
    [Theory]
    [InlineData(AVCodecID.AV_CODEC_ID_DVD_SUBTITLE, "DVD_SUBTITLE")]
    [InlineData(AVCodecID.AV_CODEC_ID_PCM_S16LE, "PCM_S16LE")]
    [InlineData(AVCodecID.AV_CODEC_ID_TTF, "TTF")]
    [InlineData(AVCodecID.AV_CODEC_ID_HDMV_PGS_SUBTITLE, "HDMV_PGS_SUBTITLE")]
    public void CodecsSharingAnEnumValueKeepTheirOwnName(AVCodecID id, string name) => Assert.Equal(name, CodecNames.Get(id));

    [Fact]
    public void ZlibPgsRestoresTheSameDisplaySetWithoutChangingGraphics()
    {
        byte[] displaySet = [0x16, 0, 11, 1, 64, 0, 180, 0x10, 0, 0, 0x80, 0, 0, 0, 0x80, 0, 0];
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            zlib.Write(displaySet);
        var compressed = output.ToArray();
        Assert.Equal(displaySet, PgsSubtitlePacket.Decompress(compressed));
        Assert.Null(PgsSubtitlePacket.Decompress(displaySet));
        var original = new PgsSubtitleState();
        var restored = new PgsSubtitleState();
        original.Read(displaySet.AsSpan(0, displaySet.Length - 3));
        Assert.Null(original.CreateEpoch(false));
        original.Read(displaySet.AsSpan(displaySet.Length - 3));
        Assert.Equal(displaySet, original.CreateEpoch(false));
        restored.Read(compressed);
        Assert.Equal(original.CreateEpoch(false), restored.CreateEpoch(false));
    }

    /// <summary>
    /// 光盘的显示集合按段分包：PCS 在前且显示时间最晚，其后的段更早，只有 DTS 单调。
    /// 集合按 PCS 识别；输出沿用源时间戳，只在补齐的状态或清屏之后把更早的 DTS 抬到上一包的 DTS，
    /// 此时早于该 DTS 的段 PTS 一并抬高（集合在拼接时刻之后不久开始时，PCS 之后的段会早于拼接时刻）。
    /// </summary>
    [Fact]
    public void DiscDisplaySetSegmentsKeepTheirDecodeOrder()
    {
        Assert.True(PgsSubtitlePacket.StartsDisplaySet([0x16, 0, 11]));
        Assert.False(PgsSubtitlePacket.StartsDisplaySet([0x17, 0, 1]));
        Assert.False(PgsSubtitlePacket.StartsDisplaySet([]));

        const long none = long.MinValue;
        // PCS、WDS、PDS、ODS、END：PTS 先降后升，DTS 单调不减，原样沿用。
        (long Pts, long Dts)[] segments = [(5_990, 5_984), (5_989, 5_984), (5_984, 5_984), (5_985, 5_984), (5_985, 5_985)];
        var last = none;
        foreach (var (pts, dts) in segments)
        {
            Assert.Equal((pts, dts), RemuxExportService.PgsTimestamps(pts, dts, last));
            last = dts;
        }
        // 起点补齐的状态写在拼接时刻 5_986，集合的 PCS 在 5_986 之后：各段 DTS 抬到 5_986，
        // PCS 与 WDS 的 PTS 不变，早于 5_986 的 PDS、ODS 与 END 的 PTS 也抬到 5_986。
        last = 5_986;
        (long Pts, long Dts)[] expected = [(5_990, 5_986), (5_989, 5_986), (5_986, 5_986), (5_986, 5_986), (5_986, 5_986)];
        for (var i = 0; i < segments.Length; i++)
        {
            var output = RemuxExportService.PgsTimestamps(segments[i].Pts, segments[i].Dts, last);
            Assert.Equal(expected[i], output);
            Assert.True(output.Dts >= last && output.Dts <= output.Pts);
            last = output.Dts;
        }
    }

    /// <summary>相邻片段在拼接时刻各写一个集合，只抹平取整造成的一个刻度，不掩盖更大的倒退。</summary>
    [Theory]
    [InlineData(5_041, 5_042, 5_042)]
    [InlineData(5_042, 5_042, 5_042)]
    [InlineData(5_043, 5_042, 5_043)]
    [InlineData(5_040, 5_042, 5_040)]
    [InlineData(0, long.MinValue, 0)]
    public void SpliceDisplaySetsOnlyAbsorbRounding(long time, long last, long expected) =>
        Assert.Equal(expected, RemuxExportService.PgsSpliceTime(time, last));

    [Fact]
    public void TruncatedPgsIsRejectedBeforeRebuildingAFrame()
    {
        var state = new PgsSubtitleState();
        Assert.Throws<RemuxExportException>(() => state.Read(new byte[] { 0x16, 0, 11 }));
    }

    private static VideoInstance OpenVideo(string path)
    {
        var video = new VideoInstance(path, enableHardwareDecoding: false);
        try { video.InitVideo(); return video; }
        catch { video.Dispose(); throw; }
    }

    private static SubtitlePreviewService Load(string path, VideoInstance video) => SubtitlePreviewService.Load(path,
        Assert.Single(video.PreviewSubtitleTracks).Selection!, video.CodedVideoSize, video.TimelineOriginSeconds,
        video.GetVideoDurationInSeconds(), video.TsSyncOffset, CancellationToken.None);

    private static unsafe string? Signature(SubtitleOverlay? overlay)
    {
        if (overlay is null)
            return null;
        using var bytes = new MemoryStream();
        foreach (var part in overlay.Parts)
        {
            var size = part.Bitmap.PixelSize;
            var pixels = new byte[size.Width * size.Height * 4];
            fixed (byte* data = pixels)
                part.Bitmap.CopyPixels(new PixelRect(0, 0, size.Width, size.Height), (nint)data, pixels.Length, size.Width * 4);
            bytes.Write(BitConverter.GetBytes(part.X));
            bytes.Write(BitConverter.GetBytes(part.Y));
            bytes.Write(pixels);
        }
        return Convert.ToHexString(SHA256.HashData(bytes.ToArray()));
    }
}
