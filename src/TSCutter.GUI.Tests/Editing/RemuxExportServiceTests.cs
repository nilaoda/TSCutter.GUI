using System.Security.Cryptography;
using FFmpeg.AutoGen.Abstractions;
using Xunit;
using TSCutter.Core.Media;
using TSCutter.FFmpeg.Editing.AudioRebuild;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Services.Preview;
using TSCutter.GUI.Services.TransportStream.Analysis;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Utils.Media;
using TSCutter.GUI.ViewModels.Editing;

namespace TSCutter.GUI.Tests.Editing;

public sealed class RemuxExportFactAttribute : TSCutter.GUI.Tests.FFmpeg.NativeMediaFactAttribute
{
    public unsafe RemuxExportFactAttribute(string? requiredVariable = null, bool requireSubtitleEncoders = false)
        : base(requiredVariable is null ? "remux" : null, requiredVariable)
    {
        if (Skip is null && requireSubtitleEncoders &&
            (NativeMethods.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_SUBRIP) == null ||
             NativeMethods.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_MOV_TEXT) == null))
            Skip = "Subtitle conversion requires an FFmpeg runtime with SRT and mov_text encoders. See src/TSCutter.GUI.Tests/README.md.";
    }
}

public sealed class RemuxExportServiceTests
{
    private static string Fixture(string name) => Path.Combine(TSCutter.GUI.Tests.FFmpeg.NativeTestEnvironment.FixtureDirectory("remux"), name);
    private static RemuxExportSettings Settings(string container, params int[] indices) => new()
    {
        Container = container, ReferenceVideoIndex = 0, TimelineOriginSeconds = 0, StreamIndices = [.. indices]
    };

    [Theory]
    [InlineData("mp4", true)]
    [InlineData("mkv", true)]
    [InlineData("mov", true)]
    [InlineData("m4v", true)]
    [InlineData("webm", true)]
    [InlineData("ts", true)]
    [InlineData("m2ts", false)]
    public void SettingsRejectUnsupportedContainersAndDuplicateTracks(string container, bool expected)
    {
        var settings = Settings(container, 0, 1);
        Assert.Equal(expected, settings.IsValid);
        settings.StreamIndices.Add(0);
        Assert.False(settings.IsValid);
    }

    [Fact]
    public unsafe void StreamCompatibilityIncludesContainerSampleAspectRatio()
    {
        AVCodecParameters codec = new()
        {
            codec_type = AVMediaType.AVMEDIA_TYPE_VIDEO, codec_id = AVCodecID.AV_CODEC_ID_H264,
            width = 128, height = 72, sample_aspect_ratio = new AVRational { num = 1, den = 1 }
        };
        AVStream first = new() { codecpar = &codec };
        AVStream other = new() { codecpar = &codec, sample_aspect_ratio = new AVRational { num = 4, den = 3 } };
        Assert.StartsWith("sample aspect ratio", RemuxExportService.StreamMismatch(&first, &other, compareMetadata: false));
    }

    [NativeMediaTheory]
    [InlineData(true, 6, 0UL, 6, 0x60FUL, true)]
    [InlineData(true, 6, 0x60FUL, 6, 0UL, true)]
    [InlineData(true, 6, 0x3FUL, 6, 0x60FUL, false)]
    [InlineData(true, 2, 0UL, 6, 0x60FUL, false)]
    [InlineData(false, 6, 0UL, 6, 0x60FUL, false)]
    public unsafe void UnknownChannelLayoutIsCompatibleOnlyWithinTheSameTrack(bool sameTrack, int firstChannels, ulong firstMask,
        int otherChannels, ulong otherMask, bool compatible)
    {
        // 掩码为 0 表示只知道声道数、布局未知。
        AVCodecParameters Parameters(int channels, ulong mask) => new()
        {
            codec_type = AVMediaType.AVMEDIA_TYPE_AUDIO, codec_id = AVCodecID.AV_CODEC_ID_AC3, sample_rate = 48000,
            ch_layout = new AVChannelLayout
            {
                order = mask == 0 ? AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC : AVChannelOrder.AV_CHANNEL_ORDER_NATIVE,
                nb_channels = channels, u = new AVChannelLayout_u { mask = mask }
            }
        };
        var firstParameters = Parameters(firstChannels, firstMask);
        var otherParameters = Parameters(otherChannels, otherMask);
        AVStream first = new() { codecpar = &firstParameters };
        AVStream other = new() { codecpar = &otherParameters };
        Assert.Equal(compatible, RemuxExportService.StreamMismatch(&first, &other, compareMetadata: false, sameTrack) is null);
    }

    [NativeMediaTheory]
    [InlineData(AVCodecID.AV_CODEC_ID_AC3, 2, 0x3UL)]
    [InlineData(AVCodecID.AV_CODEC_ID_AC3, 3, 0UL)]
    [InlineData(AVCodecID.AV_CODEC_ID_PCM_S16LE, 6, 0x3FUL)]
    public unsafe void DefaultChannelLayoutIsNotGuessedForSelfDescribingAudio(AVCodecID codec, int channels, ulong expectedMask)
    {
        AVCodecParameters parameters = new()
        {
            codec_type = AVMediaType.AVMEDIA_TYPE_AUDIO, codec_id = codec,
            ch_layout = new AVChannelLayout { order = AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC, nb_channels = channels }
        };
        RemuxCodecTag.FillChannelLayout(&parameters);
        Assert.Equal(channels, parameters.ch_layout.nb_channels);
        Assert.Equal(expectedMask, parameters.ch_layout.order == AVChannelOrder.AV_CHANNEL_ORDER_NATIVE ? parameters.ch_layout.u.mask : 0);
    }

    [RemuxExportFact]
    public async Task MergeAcceptsAudioThatStartsLate()
    {
        const int delay = 14;
        var muxer = new MediaMuxService();
        var video = await muxer.ProbeAsync(Fixture("seek-subtitles.mkv"));
        var audio = await muxer.ProbeAsync(Fixture("silent-tracks.ts"));
        foreach (var codec in new[] { AVCodecID.AV_CODEC_ID_MP2, AVCodecID.AV_CODEC_ID_AC3 })
        {
            // 第一段在音轨开始之前，第二段在音轨开始之后；两段读到的声道信息详细程度不同，仍是同一条音轨。
            using var source = new TemporaryOutput("mkv");
            var track = audio.Streams.First(stream => stream.CodecId == codec);
            await muxer.ExportAsync(new(source.Path, "mkv",
                [new(video, video.Streams[0], "", "", 0, false, false), new(audio, track, "", "", delay * 1000, false, false)]));
            Assert.InRange(FirstPacketSeconds(source.Path)[1], delay - 0.1, delay + 0.1);
            using var target = new TemporaryOutput("mkv");
            await new RemuxExportService().ExportAsync(new(target.Path,
                [new(source.Path, 0, 4, Settings("mkv", 0, 1)), new(source.Path, 20, 34, Settings("mkv", 0, 1))]));
            var written = HashPackets(target.Path, 0, 100, streamIndex: 1);
            Assert.InRange(FirstPacketSeconds(target.Path)[1], 4, 4.2);
            var original = HashPackets(source.Path, 20, 34, streamIndex: 1);
            Assert.InRange(written.Length, original.Length, original.Length + 5);
            Assert.Equal(original, written.Take(original.Length));
        }
    }

    /// <summary>TS 的音轨在探测范围之后才有数据时，换封装前补全参数；始终没有数据的音轨不写入 MKV。</summary>
    [RemuxExportFact]
    public async Task TransportStreamAudioThatStartsLateIsRemuxed()
    {
        var muxer = new MediaMuxService();
        var video = await muxer.ProbeAsync(Fixture("seek-subtitles.mkv"));
        var audio = await muxer.ProbeAsync(Fixture("silent-tracks.ts"));
        using var source = new TemporaryOutput("ts");
        await muxer.ExportAsync(new(source.Path, "ts",
            [new(video, video.Streams[0], "", "", 0, false, false),
             new(audio, audio.Streams.First(stream => stream.CodecId == AVCodecID.AV_CODEC_ID_AAC), "", "", 14_000, false, false)]));

        int pid;
        long[] times;
        using (var input = InterruptibleInputFormatContext.Open(source.Path, static () => false))
        {
            input.LoadStreamInfo();
            pid = input.Streams[1].Id;
            Assert.True(IsIncomplete(input));
            AudioStreamParameters.Recover(input, [0, 1], default);
            Assert.False(IsIncomplete(input));
            input.SeekFrame(0, -1);
            // 每个 PES 含多帧，补全之后每一帧都有各自的时间戳。
            times = input.ReadPackets().Where(packet => packet.StreamIndex == 1).Select(packet => packet.Pts).ToArray();
            Assert.False(IsIncomplete(input));
        }
        Assert.NotEmpty(times);
        Assert.All(times.Zip(times.Skip(1)), pair => Assert.InRange(pair.Second - pair.First, 1, 90_000 / 10));

        using var target = new TemporaryOutput("mkv");
        await muxer.ExportAsync(new(target.Path, "mkv", MediaMuxDefaults.WholeFile(await muxer.ProbeAsync(source.Path))));
        Assert.InRange(FirstPacketSeconds(target.Path)[1], 13.9, 14.1);
        Assert.Equal(times.Length, HashPackets(target.Path, 0, 200, streamIndex: 1).Length);

        var data = File.ReadAllBytes(source.Path);
        bool IsAudio(int offset) => ((data[offset + 1] & 0x1F) << 8 | data[offset + 2]) == pid;

        // 剪辑中只有首帧的开头：剪辑本身得不到参数，从来源的其他位置取得，不影响导出。
        var firstAudio = Enumerable.Range(0, data.Length / 188).First(index => IsAudio(index * 188)) * 188;
        var clip = Enumerable.Range(0, data.Length / 188).Select(index => index * 188)
            .Where(offset => offset <= firstAudio || !IsAudio(offset)).SelectMany(offset => data[offset..(offset + 188)]).ToArray();
        await muxer.ExportTransportAsync(source.Path, target.Path, "mkv", new MemoryStream(clip), null, default,
            reopenClip: () => new MemoryStream(clip));
        using (var partial = InterruptibleInputFormatContext.Open(target.Path, static () => false))
        {
            partial.LoadStreamInfo();
            Assert.Equal(2, partial.Streams.Count);
        }

        for (var offset = 0; offset < data.Length; offset += 188)
            if (IsAudio(offset))
                (data[offset + 1], data[offset + 2]) = (0x1F, 0xFF);
        File.WriteAllBytes(source.Path, data);
        await muxer.ExportAsync(new(target.Path, "mkv", MediaMuxDefaults.WholeFile(await muxer.ProbeAsync(source.Path))));
        using var output = InterruptibleInputFormatContext.Open(target.Path, static () => false);
        output.LoadStreamInfo();
        Assert.Single(output.Streams);

        static unsafe bool IsIncomplete(FormatContext input) =>
            AudioStreamParameters.IsIncomplete(((AVFormatContext*)input)->streams[1]->codecpar);
    }

    /// <summary>
    /// M2TS 把 AAC 声明为私有数据，剪辑中到探测范围之后才有声音时仍要识别出来；所选范围内没有声音时不写入音轨。
    /// </summary>
    [RemuxExportFact]
    public async Task PrivateDataAudioThatStartsLateIsIdentified()
    {
        var muxer = new MediaMuxService();
        var video = await muxer.ProbeAsync(Fixture("seek-subtitles.mkv"));
        var audio = await muxer.ProbeAsync(Fixture("silent-tracks.ts"));
        using var source = new TemporaryOutput("m2ts");
        await muxer.ExportAsync(new(source.Path, "m2ts",
            [new(video, video.Streams[0], "", "", 0, false, false),
             new(audio, audio.Streams.First(stream => stream.CodecId == AVCodecID.AV_CODEC_ID_AAC), "", "", 14_000, false, false)]));
        int pid;
        int expected;
        using (var input = InterruptibleInputFormatContext.Open(source.Path, static () => false))
        {
            input.LoadStreamInfo();
            pid = input.Streams[1].Id;
            AudioStreamParameters.Recover(input, [1], default);
            input.SeekFrame(0, -1);
            expected = input.ReadPackets().Count(packet => packet.StreamIndex == 1);
        }
        var data = File.ReadAllBytes(source.Path);
        var firstAudio = Enumerable.Range(0, data.Length / 192).Select(index => index * 192)
            .First(offset => ((data[offset + 5] & 0x1F) << 8 | data[offset + 6]) == pid);

        using var target = new TemporaryOutput("mkv");
        foreach (var (length, tracks) in new[] { (data.Length, 2), (firstAudio, 1) })
        {
            await muxer.ExportTransportAsync(source.Path, target.Path, "mkv", new MemoryStream(data, 0, length), null, default,
                reopenClip: () => new MemoryStream(data, 0, length));
            using var output = InterruptibleInputFormatContext.Open(target.Path, static () => false);
            output.LoadStreamInfo();
            Assert.Equal(tracks, output.Streams.Count);
            if (tracks == 1)
                continue;
            Assert.InRange(FirstPacketSeconds(target.Path)[1], 13.9, 14.1);
            Assert.Equal(expected, HashPackets(target.Path, 0, 200, streamIndex: 1).Length);
        }
    }

    /// <summary>
    /// 剪辑时把三条立体声合并为 5.1 再换封装：其他音轨或合并的来源到探测范围之后才有数据时都能导出，
    /// 重建的 FLAC 直接放在 MKV 中，不另存文件。
    /// </summary>
    [NativeMediaTheory(group: "remux")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RebuiltAudioIsRemuxedWhenTracksStartLate(bool rebuiltStartsLate)
    {
        var muxer = new MediaMuxService();
        var video = await muxer.ProbeAsync(Fixture("seek-subtitles.mkv"));
        var stereo = await muxer.ProbeAsync(Fixture("channel-merge.ts"));
        var other = await muxer.ProbeAsync(Fixture("silent-tracks.ts"));
        var directory = Directory.CreateTempSubdirectory("tscutter-rebuild-").FullName;
        try
        {
            var (stereoOffset, otherOffset) = rebuiltStartsLate ? (14_000, 0) : (0, 14_000);
            var source = Path.Combine(directory, "source.ts");
            await muxer.ExportAsync(new(source, "ts",
            [
                new(video, video.Streams[0], "", "", 0, false, false),
                .. stereo.Streams.Where(stream => stream.CodecId == AVCodecID.AV_CODEC_ID_MP2)
                    .Select(stream => new MediaMuxTrack(stereo, stream, "", "", stereoOffset, false, false)),
                new(other, other.Streams.First(stream => stream.CodecId == AVCodecID.AV_CODEC_ID_AAC), "", "", otherOffset, false, false)
            ]));
            // MPEG 音频在读到帧之前不能确定是哪一层，这里按“不是 AAC 的音轨”选取。
            var pids = (await muxer.ProbeAsync(source)).Streams
                .Where(stream => stream.Type == AVMediaType.AVMEDIA_TYPE_AUDIO && stream.CodecId != AVCodecID.AV_CODEC_ID_AAC)
                .Select(stream => stream.Pid!.Value).ToArray();
            Assert.Equal(3, pids.Length);
            var rebuild = AudioRebuildPlan.Create([],
            [
                new ChannelMergeSettings
                {
                    ProgramId = 1, Merge = true, Sources = [.. pids.Select(pid => new ChannelMergeSource { Pid = pid })],
                    Outputs = [new AudioOutput { Codec = AudioOutputCodec.Ac3 }, new AudioOutput { Codec = AudioOutputCodec.Flac }]
                }
            ]);

            var target = Path.Combine(directory, "out.mkv");
            await ClipExportTask.TsSingle("cut", source, target, 0, -1, null, 0, null, rebuild, null, remuxContainer: "mkv")
                .Run(new AudioRebuildSideFiles(target), null, CancellationToken.None);

            Assert.Equal(["out.mkv", "source.ts"],
                Directory.GetFiles(directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));
            using var output = InterruptibleInputFormatContext.Open(target, static () => false);
            output.LoadStreamInfo();
            Assert.Equal([AVCodecID.AV_CODEC_ID_H264, AVCodecID.AV_CODEC_ID_AC3, AVCodecID.AV_CODEC_ID_FLAC, AVCodecID.AV_CODEC_ID_AAC],
                output.Streams.Select(stream => stream.Codecpar!.CodecId));
            var starts = FirstPacketSeconds(target);
            Assert.InRange(starts[1], stereoOffset / 1000d - 0.1, stereoOffset / 1000d + 0.2);
            Assert.InRange(starts[2], starts[1] - 0.01, starts[1] + 0.01);
            Assert.InRange(starts[3], otherOffset / 1000d - 0.1, otherOffset / 1000d + 0.2);
            // 约 20 秒，AC-3 每帧 32 毫秒，FLAC 每帧 24 毫秒。
            Assert.InRange(HashPackets(target, 0, 200, streamIndex: 1).Length, 610, 630);
            Assert.InRange(HashPackets(target, 0, 200, streamIndex: 2).Length, 813, 840);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FastSubtitleOptionFollowsSourceAndSelectedSubtitles(bool isMatroskaSource)
    {
        var settings = Settings("mkv", 0, 1);
        Assert.True(settings.FastSubtitleSeek);
        var dialog = new RemuxExportOptionsViewModel();
        dialog.Initialize(settings,
            [new() { Index = 0, IsSelected = true, CanChange = false },
             new() { Index = 1, IsSelected = true, UsesSubtitleSeek = true },
             new() { Index = 2, IsSelected = true, Description = "PGS" }], isMatroskaSource ? "mkv" : "mp4", matchesFile: true);
        Assert.Equal(isMatroskaSource, dialog.CanUseFastSubtitleSeek);
        dialog.Container = "mp4";
        Assert.Equal(isMatroskaSource, dialog.CanUseFastSubtitleSeek);
        var notified = false;
        dialog.PropertyChanged += (_, args) => notified |= args.PropertyName == nameof(dialog.CanUseFastSubtitleSeek);
        dialog.Tracks[1].IsSelected = false;
        Assert.True(notified);
        Assert.False(dialog.CanUseFastSubtitleSeek);
        dialog.Tracks[1].IsSelected = true;
        dialog.FastSubtitleSeek = false;
        var updated = dialog.Apply(settings);
        Assert.False(updated.FastSubtitleSeek);
        Assert.True(settings.FastSubtitleSeek);
        Assert.Equal(isMatroskaSource, dialog.CanUseFastSubtitleSeek);
    }

    [Fact]
    public void ValidationProtectsEverySourceAndRequiresMatchingContainers()
    {
        var source = Path.Combine(Path.GetTempPath(), "source.mp4");
        var segment = new RemuxExportSegment(source, 0, 2, Settings("mp4", 0));
        Assert.Equal(RemuxExportError.SameFile, Assert.Throws<RemuxExportException>(() =>
            RemuxExportService.Validate(new RemuxExportRequest(source, [segment]))).Code);
        Assert.Equal(RemuxExportError.UnsupportedContainer, Assert.Throws<RemuxExportException>(() =>
            RemuxExportService.Validate(new RemuxExportRequest(Path.ChangeExtension(source, ".mkv"), [segment]))).Code);
        var copy = segment.Settings.Snapshot();
        copy.StreamIndices.Clear();
        Assert.Single(segment.Settings.StreamIndices);
    }

    [Fact]
    public void SourceProtectionRecognizesDirectoryAliasesAndCaseVariants()
    {
        using var files = new TemporaryOutput("mp4");
        var root = Path.GetDirectoryName(files.Path)!;
        var sourceDirectory = Path.Combine(root, "source");
        Directory.CreateDirectory(sourceDirectory);
        var source = Path.Combine(sourceDirectory, "Source.mp4");
        File.WriteAllText(source, "source must survive");
        void AssertProtected(string output, string? input = null) => Assert.Equal(RemuxExportError.SameFile,
            Assert.Throws<RemuxExportException>(() => RemuxExportService.Validate(new RemuxExportRequest(output,
                [new(input ?? source, 0, 2, Settings("mp4", 0))]))).Code);
        var caseVariant = Path.Combine(sourceDirectory, "source.mp4");
        if (File.Exists(caseVariant)) AssertProtected(caseVariant);
        if (!OperatingSystem.IsWindows())
        {
            var alias = Path.Combine(root, "alias");
            Directory.CreateSymbolicLink(alias, sourceDirectory);
            AssertProtected(Path.Combine(alias, "Source.mp4"));
        }
        var unicodeSource = Path.Combine(sourceDirectory, "Café.mp4");
        File.WriteAllText(unicodeSource, "source must survive");
        var unicodeAlias = Path.Combine(sourceDirectory, "Cafe\u0301.mp4");
        if (OperatingSystem.IsMacOS() && File.Exists(unicodeAlias)) AssertProtected(unicodeAlias, unicodeSource);
        Assert.Equal("source must survive", File.ReadAllText(source));
    }

    [Fact]
    public void SourceStampTracksChangesToSymbolicLinkTarget()
    {
        if (OperatingSystem.IsWindows()) // Windows 上创建符号链接可能需要额外权限。
            return;

        using var files = new TemporaryOutput("mp4");
        var source = Path.ChangeExtension(files.Path, ".source.mp4");
        var originalTime = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.WriteAllBytes(source, [1, 2, 3]);
        File.SetLastWriteTimeUtc(source, originalTime);
        File.CreateSymbolicLink(files.Path, Path.GetFileName(source));

        var stamp = Assert.Single(RemuxExportService.CaptureSource(files.Path, disc: null));
        Assert.Equal(3L, stamp.Length);
        Assert.Equal(originalTime, stamp.Modified);

        var modifiedTime = originalTime.AddMinutes(1);
        File.WriteAllBytes(source, [1, 2, 3, 4]);
        File.SetLastWriteTimeUtc(source, modifiedTime);
        Assert.Equal(stamp with { Length = 4, Modified = modifiedTime },
            Assert.Single(RemuxExportService.CaptureSource(files.Path, disc: null)));
    }

    [TSCutter.GUI.Tests.FFmpeg.NativeRuntimeFact]
    public unsafe void M2tsMuxerBytesReachIncrementalDetectorThroughCustomAvio()
    {
        var directory = Path.Combine(Path.GetTempPath(), "tscutter-avio-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, ".tscutter-test.tmp");
        var session = new ExportTsCheckSession(temporary);
        session.Begin();
        AVFormatContext* format = null;
        try
        {
            // mpegts 复用器 + m2ts 模式：封装器写出的最终字节必须全部经自定义 AVIO 到达检测会话。
            FFmpegException.Check(NativeMethods.avformat_alloc_output_context2(&format, null, "mpegts", temporary));
            var stream = NativeMethods.avformat_new_stream(format, null);
            Assert.True(stream != null);
            stream->codecpar->codec_type = AVMediaType.AVMEDIA_TYPE_VIDEO;
            stream->codecpar->codec_id = AVCodecID.AV_CODEC_ID_MPEG2VIDEO;
            stream->codecpar->width = 1920;
            stream->codecpar->height = 1080;
            stream->codecpar->format = 0;
            stream->time_base = new AVRational { num = 1, den = 90_000 };
            AVDictionary* options = null;
            var writer = M2tsAvioWriteContext.Open(temporary, session);
            try
            {
                format->pb = writer.Io;
                FFmpegException.Check(NativeMethods.av_dict_set(&options, "mpegts_m2ts_mode", "1", 0));
                FFmpegException.Check(NativeMethods.avformat_write_header(format, &options));
                using var packet = new Packet();
                for (var index = 0; index < 24; index++)
                {
                    AVPacket* raw = packet;
                    FFmpegException.Check(NativeMethods.av_new_packet(raw, 2000));
                    new Span<byte>(raw->data, raw->size).Fill(0xAF);
                    raw->stream_index = 0;
                    raw->pts = raw->dts = index * 3_000L;
                    raw->duration = 3_000;
                    if (index == 0)
                        raw->flags |= 1;
                    FFmpegException.Check(NativeMethods.av_interleaved_write_frame(format, raw));
                }
                FFmpegException.Check(NativeMethods.av_write_trailer(format));
                format->pb = null;
                writer.Complete();
                session.Complete();
            }
            finally
            {
                NativeMethods.av_dict_free(&options);
                writer.Dispose();
                if (format->pb != null)
                    format->pb = null;
                NativeMethods.avformat_free_context(format);
                format = null;
            }

            Assert.Equal(TsExportCheckState.Completed, session.State);
            var result = session.Result!;
            Assert.False(result.WasCancelled);
            // 检测的是封装器写出的最终 M2TS 字节：长度与文件一致，未读回输出。
            Assert.Equal(new FileInfo(temporary).Length, result.FileSize);
            Assert.True(result.PacketCount > 0);
            Assert.Equal(192, result.PacketSize);
            // PAT/PMT 在输出开头，检测器能识别节目表。
            Assert.Contains(0x0000, result.Pids.Keys);
        }
        finally
        {
            session.Abort();
            if (format != null)
                NativeMethods.avformat_free_context(format);
            if (File.Exists(temporary))
                File.Delete(temporary);
            Directory.Delete(directory, true);
        }
    }

    [TSCutter.GUI.Tests.FFmpeg.NativeRuntimeFact]
    public unsafe void CustomAvioFinalFlushPropagatesWriteFailureAndClosesTheStream()
    {
        var session = new ExportTsCheckSession("failed.m2ts");
        session.Begin();
        var stream = new FailingAvioStream();
        using var writer = M2tsAvioWriteContext.Open(stream, session);
        // 最后一个未满的 AVIO 缓冲直到 Complete 才触发写回调。
        new Span<byte>(writer.Io->buffer, 192).Fill(0x47);
        writer.Io->buf_ptr = writer.Io->buffer + 192;
        Assert.Throws<IOException>(writer.Complete);
        Assert.True(stream.Disposed);
        Assert.True(writer.Io == null);
        session.Abort();
        Assert.Equal(TsExportCheckState.Aborted, session.State);
        Assert.Equal(0, session.Result!.FileSize);
    }

    private sealed class FailingAvioStream : MemoryStream
    {
        public bool Disposed { get; private set; }
        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("Simulated disk failure");
        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    [RemuxExportFact]
    public async Task MarkedEndFrameSurvivesDecodingInBothContainers()
    {
        foreach (var name in new[] { "multi.mp4", "multi.mkv", "hdr.mp4", "vfr.mp4", "last-keyframe.mp4" })
        {
            var source = Fixture(name);
            var origin = VideoStart(source);
            var end = name switch { "hdr.mp4" => 2d, "vfr.mp4" => 7d, _ => 4d };
            var frameEnd = end + (name == "vfr.mp4" ? 0.1 : 0.04);
            var expected = DecodeVideoFrames(source).Where(frame => frame.Time <= origin + end + 0.002).ToArray();
            Assert.InRange(expected[^1].Time, origin + end - 0.002, origin + end + 0.002);
            foreach (var container in new[] { "mp4", "mkv" })
            {
                var settings = Settings(container, 0);
                settings.TimelineOriginSeconds = origin;
                using var target = new TemporaryOutput(container);
                await new RemuxExportService().ExportAsync(new RemuxExportRequest(target.Path,
                    [new(source, 0, end, settings)]));
                var actual = DecodeVideoFrames(target.Path);
                Assert.Equal(expected.Select(frame => frame.Hash), actual.Select(frame => frame.Hash));
                Assert.InRange(actual[^1].Time, end - 0.002, end + 0.002);
                using var output = Open(target.Path);
                Assert.InRange(output.Duration / 1e6, frameEnd - 0.002, frameEnd + 0.002);
                AssertMonotonicDts(target.Path, allowMissingInitialVideoDts: container == "mkv");
            }
        }
    }

    [RemuxExportFact]
    public async Task VariableFrameRateRangesMergeWithDifferentDecoderPreroll()
    {
        var source = Fixture("vfr.mp4");
        var frames = DecodeVideoFrames(source);
        var expected = frames.Where(frame => frame.Time <= 2.002)
            .Concat(frames.Where(frame => frame.Time >= 4.498 && frame.Time <= 7.002)
                .Select(frame => (Time: frame.Time - 4.5 + 2.1, frame.Hash))).ToArray();
        foreach (var container in new[] { "mp4", "mkv" })
        {
            using var target = new TemporaryOutput(container);
            await new RemuxExportService().ExportAsync(new RemuxExportRequest(target.Path,
                [new(source, 0, 2, Settings(container, 0)), new(source, 4.5, 7, Settings(container, 0))]));
            var actual = DecodeVideoFrames(target.Path);
            Assert.Equal(expected.Select(frame => frame.Hash), actual.Select(frame => frame.Hash));
            Assert.Equal(expected.Select(frame => Math.Round(frame.Time, 3)),
                actual.Select(frame => Math.Round(frame.Time, 3)));
            using var output = Open(target.Path);
            Assert.InRange(output.Duration / 1e6, 4.698, 4.702);
            AssertMonotonicDts(target.Path, allowMissingInitialVideoDts: container == "mkv");
        }
    }

    internal static unsafe List<(double Time, string Hash)> DecodeVideoFrames(string path)
    {
        using var input = Open(path);
        var stream = input.GetVideoStream();
        using var decoder = new CodecContext(Codec.FindDecoderById(stream.Codecpar!.CodecId));
        decoder.FillParameters(stream.Codecpar);
        decoder.PacketTimeBase = stream.TimeBase;
        decoder.Open();
        using var frame = new Frame();
        var frames = new List<(double, string)>();
        foreach (var packet in input.ReadPackets())
        {
            if (packet.StreamIndex != stream.Index)
                continue;
            foreach (var decoded in decoder.DecodePacket(packet, frame))
                AddFrame(decoded);
        }
        foreach (var decoded in decoder.DecodePacket(null, frame))
            AddFrame(decoded);
        return frames;

        void AddFrame(Frame decoded)
        {
            Assert.Contains((AVPixelFormat)decoded.Format,
                new[] { AVPixelFormat.AV_PIX_FMT_YUV420P, AVPixelFormat.AV_PIX_FMT_YUV420P10LE });
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var bytes = decoded.Format == (int)AVPixelFormat.AV_PIX_FMT_YUV420P10LE ? 2 : 1;
            for (var plane = 0; plane < 3; plane++)
            {
                var width = plane == 0 ? decoded.Width : (decoded.Width + 1) / 2;
                var height = plane == 0 ? decoded.Height : (decoded.Height + 1) / 2;
                for (var row = 0; row < height; row++)
                    hash.AppendData(new ReadOnlySpan<byte>(decoded.Data[(uint)plane] + row * decoded.Linesize[(uint)plane], width * bytes));
            }
            frames.Add((decoded.Pts * (double)stream.TimeBase.num / stream.TimeBase.den,
                Convert.ToHexString(hash.GetHashAndReset())));
        }
    }

    [RemuxExportFact]
    public async Task Mp4CutPreservesCompressedVideoMultipleAudioAndClippedSubtitles()
    {
        var source = Fixture("multi.mp4");
        using var target = new TemporaryOutput("mp4");
        await new RemuxExportService().ExportAsync(new RemuxExportRequest(target.Path,
            [new(source, 2, 4, Settings("mp4", 0, 1, 2, 3))]));
        using var input = Open(target.Path);
        Assert.Equal(4, input.Streams.Count(stream => stream.Codecpar!.CodecType != AVMediaType.AVMEDIA_TYPE_DATA));
        Assert.Equal(2, input.Streams.Count(stream => stream.Codecpar!.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO));
        Assert.InRange(input.Duration / 1e6, 2.039, 2.1);
        Assert.Equal(HashPackets(source, 2, 4.04), HashPackets(target.Path, 0, double.MaxValue));
        Assert.Equal(HashPackets(source, 2, 4.04, 1), HashPackets(target.Path, 0, double.MaxValue, 1));
        Assert.Equal(HashPackets(source, 2, 4.04, 2), HashPackets(target.Path, 0, double.MaxValue, 2));
        AssertSubtitleRange(target.Path, 0, 2.04);
        AssertMetadataAndChapters(input, "Export regression", 2.04);
        AssertMonotonicDts(target.Path);
    }

    [RemuxExportFact]
    public async Task BoundedCutsWithoutSubtitlesKeepSelectedMediaAndAttachments()
    {
        foreach (var name in new[] { "multi.mp4", "multi.mkv", "cover.mp4" })
        {
            var source = Fixture(name);
            using var original = Open(source);
            var indices = original.Streams.Where(stream => stream.Codecpar!.CodecType is not
                (AVMediaType.AVMEDIA_TYPE_SUBTITLE or AVMediaType.AVMEDIA_TYPE_DATA))
                .Select(stream => stream.Index).ToArray();
            var container = Path.GetExtension(source)[1..];
            var origin = VideoStart(source);
            var settings = Settings(container, indices);
            settings.TimelineOriginSeconds = origin;
            using var target = new TemporaryOutput(container);
            await new RemuxExportService().ExportAsync(new RemuxExportRequest(target.Path,
                [new(source, 2, 4, settings)]));
            using var exported = Open(target.Path);
            Assert.DoesNotContain(exported.Streams, stream => stream.Codecpar!.CodecType == AVMediaType.AVMEDIA_TYPE_SUBTITLE);
            Assert.Equal(indices.Length, exported.Streams.Count(stream => stream.Codecpar!.CodecType != AVMediaType.AVMEDIA_TYPE_DATA));
            Assert.InRange(exported.Duration / 1e6, 2.039, 2.1);
            for (var i = 0; i < indices.Length; i++)
            {
                var stream = original.Streams[indices[i]];
                if (stream.IsAttachedPicture) AssertCover(stream, Assert.Single(exported.Streams, value => value.IsAttachedPicture));
                else if (stream.Codecpar!.CodecType is AVMediaType.AVMEDIA_TYPE_VIDEO or AVMediaType.AVMEDIA_TYPE_AUDIO)
                    Assert.Equal(HashPackets(source, 2 + origin, 4.04 + origin, indices[i]), HashPackets(target.Path, 0, double.MaxValue, i));
                else Assert.Equal(stream.Codecpar.CodecType, exported.Streams[i].Codecpar!.CodecType);
            }
            AssertMonotonicDts(target.Path, allowMissingInitialVideoDts: container == "mkv");
        }
    }

    [RemuxExportFact]
    public async Task Mp4TrackNamesSurviveExportWithAndWithoutCoverArt()
    {
        foreach (var name in new[] { "multi.mp4", "cover.mp4" })
        {
            var source = Fixture(name);
            using var original = Open(source);
            var indices = original.Streams.Where(stream => stream.Codecpar!.CodecType != AVMediaType.AVMEDIA_TYPE_DATA)
                .Select(stream => stream.Index).ToArray();
            var subtitle = Assert.Single(original.Streams, stream => stream.Codecpar!.CodecType == AVMediaType.AVMEDIA_TYPE_SUBTITLE);
            Assert.True(subtitle.Metadata.TryGetValue("name", out var title));
            Assert.Equal("简体中文字幕", title);
            Assert.Equal(title, RemuxExportService.DescribeTracks(original).Single(track => track.Index == subtitle.Index).Title);
            Assert.Contains(title, TSCutter.GUI.Utils.Media.PreviewStreamUtil.CreateSubtitleOptions(original, null).Single().DisplayText);
            using var target = new TemporaryOutput("mp4");
            await new RemuxExportService().ExportAsync(new RemuxExportRequest(target.Path,
                [new(source, 2, 4, Settings("mp4", indices))]));
            using var exported = Open(target.Path);
            var actual = Assert.Single(exported.Streams, stream => stream.Codecpar!.CodecType == AVMediaType.AVMEDIA_TYPE_SUBTITLE);
            Assert.True(actual.Metadata.TryGetValue("name", out var actualTitle));
            Assert.Equal(title, actualTitle);
            Assert.True(actual.Metadata.TryGetValue("handler_name", out var handler));
            Assert.Equal("SubtitleHandler", handler);
            Assert.True(exported.Streams[1].Metadata.TryGetValue("name", out var audioTitle));
            Assert.Equal("English", audioTitle);
            Assert.True(exported.Streams[2].Metadata.TryGetValue("name", out audioTitle));
            Assert.Equal("Japanese", audioTitle);
        }
    }

    [RemuxExportFact]
    public async Task MkvCutRetainsAssAttachmentAndChapterTimes()
    {
        var source = Fixture("multi.mkv");
        using var target = new TemporaryOutput("mkv");
        var origin = VideoStart(source);
        var settings = Settings("mkv", 0, 1, 2, 3, 4);
        settings.TimelineOriginSeconds = origin;
        await new RemuxExportService().ExportAsync(new RemuxExportRequest(target.Path, [new(source, 2, 4, settings)]));
        using var input = Open(target.Path);
        Assert.Equal(5, input.Streams.Count);
        Assert.True(input.Streams[3].Metadata.TryGetValue("title", out var subtitleTitle));
        Assert.Equal("简体中文字幕", subtitleTitle);
        Assert.Contains(input.Streams, stream => stream.Codecpar!.CodecType == AVMediaType.AVMEDIA_TYPE_ATTACHMENT);
        Assert.Equal(HashPackets(source, 2 + origin, 4.04 + origin), HashPackets(target.Path, 0, double.MaxValue));
        AssertSubtitleRange(target.Path, 0, 2.04);
        AssertMetadataAndChapters(input, "Export regression", 2.04);
        using var merged = new TemporaryOutput("mkv");
        await new RemuxExportService().ExportAsync(new RemuxExportRequest(merged.Path,
            [new(source, 0, 2, settings), new(source, 4, 6, settings)]));
        AssertSubtitleRange(merged.Path, 0, 4.08);
        AssertUniqueAssEvents(merged.Path);
    }

    [RemuxExportFact]
    public async Task NonAdjacentRangesMergeWithoutVideoReencoding()
    {
        var source = Fixture("multi.mp4");
        using var target = new TemporaryOutput("mp4");
        await new RemuxExportService().ExportAsync(new RemuxExportRequest(target.Path,
            [new(source, 0, 2, Settings("mp4", 0, 1, 2, 3)), new(source, 4, 6, Settings("mp4", 0, 1, 2, 3))]));
        using var input = Open(target.Path);
        Assert.InRange(input.Duration / 1e6, 4.079, 4.15);
        var expected = HashPackets(source, 0, 2.04).Concat(HashPackets(source, 4, 6.04)).ToArray();
        Assert.Equal(expected, HashPackets(target.Path, 0, double.MaxValue));
        var decoded = DecodeVideoFrames(source);
        var expectedFrames = decoded.Where(frame => frame.Time <= 2.002)
            .Concat(decoded.Where(frame => frame.Time >= 3.998 && frame.Time <= 6.002));
        Assert.Equal(expectedFrames.Select(frame => frame.Hash), DecodeVideoFrames(target.Path).Select(frame => frame.Hash));
        AssertMonotonicDts(target.Path);
        AssertSubtitleRange(target.Path, 0, 4.08);
    }

    [RemuxExportFact]
    public async Task EofKeepsLongerAudioAndMergeStartsAfterAllRetainedTracks()
    {
        var source = Fixture("long-audio.mp4");
        using var target = new TemporaryOutput("mp4");
        await new RemuxExportService().ExportAsync(new RemuxExportRequest(target.Path,
            [new(source, 0, null, Settings("mp4", 0, 1)), new(source, 0, 2, Settings("mp4", 0, 1))]));
        using var output = Open(target.Path);
        Assert.InRange(output.Duration / 1e6, 12.039, 12.1);
        Assert.Equal(HashPackets(source, 0, double.MaxValue, 1), HashPackets(target.Path, 0, 10, 1));
        AssertLastChapterStarts(output, 10);
        AssertMonotonicDts(target.Path);
        using var videoOnly = new TemporaryOutput("mp4");
        await new RemuxExportService().ExportAsync(new RemuxExportRequest(videoOnly.Path,
            [new(source, 0, null, Settings("mp4", 0)), new(source, 0, null, Settings("mp4", 0))]));
        using var videoOutput = Open(videoOnly.Path);
        Assert.InRange(videoOutput.Duration / 1e6, 15.99, 16.03);
        AssertLastChapterStarts(videoOutput, 11);
    }

    [RemuxExportFact]
    public async Task ExplicitVideoEofKeepsLastFrameButNotLongAudioTail()
    {
        using var source = new TemporaryOutput("mkv");
        var settings = Settings("mkv", 0, 1);
        var service = new RemuxExportService();
        await service.ExportAsync(new(source.Path, [new(Fixture("long-audio.mp4"), 0, null, settings)]));
        settings.TimelineOriginSeconds = VideoStart(source.Path);
        using var target = new TemporaryOutput("mkv");
        var segment = new RemuxExportSegment(source.Path, 0, 8, settings, EndExclusive: true)
        {
            EndAtVideoEof = true, VerifyJoinerBoundary = true
        };
        await RemuxExportService.CheckJoinerBoundariesAsync([segment], CancellationToken.None);
        await service.ExportAsync(new(target.Path, [segment]));

        using var output = Open(target.Path);
        Assert.InRange(output.Duration / 1e6, 7.99, 8.03);
        Assert.Equal(HashPackets(source.Path, settings.TimelineOriginSeconds, double.MaxValue), HashPackets(target.Path, 0, double.MaxValue));
    }

    [RemuxExportFact]
    public async Task JoinerMkvCopyDoesNotReapplyDiscardedAacPriming()
    {
        using var source = new TemporaryOutput("mkv");
        var settings = Settings("mkv", 0, 1);
        await JoinerTranscodeService.ExportAsync(new(source.Path, [new(Fixture("multi.mp4"), 0, 2, settings)]), new HashSet<int> { 1 });
        unsafe
        {
            using var input = Open(source.Path);
            AVStream* audio = input.GetAudioStream();
            Assert.True(audio->codecpar->initial_padding > 0);
        }

        using var target = new TemporaryOutput("mkv");
        var segment = new RemuxExportSegment(source.Path, 0, null, settings) { VerifyJoinerBoundary = true };
        await new RemuxExportService().ExportAsync(new(target.Path, [segment]));
        unsafe
        {
            using var output = Open(target.Path);
            AVStream* audio = output.GetAudioStream();
            Assert.Equal(0, audio->codecpar->initial_padding);
        }
        Assert.Equal(HashPackets(source.Path, 0, double.MaxValue, 1), HashPackets(target.Path, 0, double.MaxValue, 1));
    }

    private static unsafe void AssertLastChapterStarts(FormatContext input, double seconds)
    {
        AVFormatContext* raw = input;
        Assert.True(raw->nb_chapters > 0);
        var chapter = raw->chapters[raw->nb_chapters - 1];
        Assert.InRange(chapter->start * (double)chapter->time_base.num / chapter->time_base.den, seconds - 0.002, seconds + 0.002);
    }

    [RemuxExportFact]
    public async Task Mp4SeekKeepsActiveEventsFromMultipleSubtitleTracks()
    {
        var source = Fixture("seek-subtitles.mp4");
        using var target = new TemporaryOutput("mp4");
        await new RemuxExportService().ExportAsync(new RemuxExportRequest(target.Path,
            [new(source, 60, 62, new RemuxExportSettings
            {
                Container = "mp4", ReferenceVideoIndex = 0, StreamIndices = [0, 1, 2], FastSubtitleSeek = true
            })]));
        Assert.Equal(HashPackets(source, 60, 62.04), HashPackets(target.Path, 0, double.MaxValue));
        var overlapping = ReadMovTextCues(target.Path, 1);
        Assert.Equal(new[] { (0d, 0.5), (0.5, 1.5), (1.5, 2d), (2d, 2.04) },
            overlapping.Select(cue => (cue.Start, cue.End)).ToArray());
        Assert.Contains("Long subtitle", overlapping[0].Text);
        Assert.Contains("Overlapping subtitle", overlapping[1].Text);
        Assert.Empty(overlapping[2].Text);
        var sparse = Assert.Single(ReadMovTextCues(target.Path, 2));
        Assert.Equal((0d, 2.04), (sparse.Start, sparse.End));
        Assert.Contains("Sparse subtitle", sparse.Text);
    }

    private static unsafe List<(double Start, double End, string Text)> ReadMovTextCues(string path, int index)
    {
        using var input = Open(path);
        var stream = input.Streams[index];
        var scale = stream.TimeBase.num / (double)stream.TimeBase.den;
        var cues = new List<(double, double, string)>();
        foreach (var packet in input.ReadPackets())
        {
            if (packet.StreamIndex != index) continue;
            AVPacket* raw = packet;
            if (raw->duration <= 0) continue;
            var data = new ReadOnlySpan<byte>(raw->data, raw->size);
            var length = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(data);
            var text = System.Text.Encoding.UTF8.GetString(data.Slice(2, length));
            cues.Add((Math.Round(raw->pts * scale, 3), Math.Round((raw->pts + raw->duration) * scale, 3), text));
        }
        return cues;
    }

    [RemuxExportFact]
    public async Task Mp4LateRangesMergeWithSubtitleEventsAtEachBoundary()
    {
        var source = Fixture("seek-subtitles.mp4");
        using var direct = new TemporaryOutput("mp4");
        var service = new RemuxExportService();
        await service.ExportAsync(new RemuxExportRequest(direct.Path,
            [new(source, 54, 56, Settings("mp4", 0, 1, 2)), new(source, 60, 62, Settings("mp4", 0, 1, 2))]));
        var expected = HashPackets(source, 54, 56.04).Concat(HashPackets(source, 60, 62.04)).ToArray();
        Assert.Equal(expected, HashPackets(direct.Path, 0, double.MaxValue));
        AssertMonotonicDts(direct.Path);
        using var output = Open(direct.Path);
        Assert.InRange(output.Duration / 1e6, 4.079, 4.15);
        Assert.Equal(new[] { (0d, 2.04), (2.04, 2.54), (2.54, 3.54), (3.54, 4.04), (4.04, 4.08) },
            ReadMovTextCues(direct.Path, 1).Select(cue => (cue.Start, cue.End)).ToArray());
        Assert.Equal(new[] { (0d, 2.04), (2.04, 4.08) },
            ReadMovTextCues(direct.Path, 2).Select(cue => (cue.Start, cue.End)).ToArray());
    }

    [RemuxExportFact]
    public async Task MkvSubtitleLookbackWorksForSingleCutsAndMergedRanges()
    {
        var source = Fixture("seek-subtitles.mkv");
        foreach (var fast in new[] { false, true })
        foreach (var merge in new[] { false, true })
        {
            var settings = Settings("mkv", 0, 1);
            settings.TimelineOriginSeconds = VideoStart(source);
            settings.FastSubtitleSeek = fast;
            using var target = new TemporaryOutput("mkv");
            List<RemuxExportSegment> segments = [new(source, 60, 62, settings)];
            if (merge) segments.Insert(0, new(source, 54, 56, settings.Snapshot()));
            await new RemuxExportService().ExportAsync(new RemuxExportRequest(target.Path, segments));
            var expected = HashPackets(source, 60, 62.04);
            if (merge) expected = HashPackets(source, 54, 56.04).Concat(expected).ToArray();
            Assert.Equal(expected, HashPackets(target.Path, 0, double.MaxValue));
            AssertMonotonicDts(target.Path, allowMissingInitialVideoDts: true);
            using var output = Open(target.Path);
            Assert.InRange(output.Duration / 1e6, merge ? 4.079 : 2.039, merge ? 4.11 : 2.07);
            var cues = ReadAssCues(target.Path);
            var offset = merge ? 2.04 : 0d;
            var expectedCues = new List<(double, double, string)>();
            if (merge)
            {
                if (!fast) expectedCues.Add((0, 2.04, "Long subtitle"));
                expectedCues.Add((0, 2.04, "Recent subtitle"));
            }
            if (!fast) expectedCues.Add((offset, offset + 2.04, "Long subtitle"));
            expectedCues.Add((offset, offset + 2.04, "Recent subtitle"));
            expectedCues.Add((offset + 0.5, offset + 1.5, "Overlapping subtitle"));
            expectedCues.Add((offset + 2, offset + 2.04, "After cut"));
            Assert.Equal(expectedCues, cues);
            AssertUniqueAssEvents(target.Path);
        }
    }

    [RemuxExportFact]
    public async Task FastMkvSeekHandlesAnEmptySubtitleTrackAndMergingThroughEof()
    {
        var source = Fixture("seek-subtitles.mkv");
        var settings = Settings("mkv", 0, 1);
        settings.TimelineOriginSeconds = VideoStart(source);
        using var target = new TemporaryOutput("mkv");
        await new RemuxExportService().ExportAsync(new RemuxExportRequest(target.Path,
            [new(source, 70, 72, settings), new(source, 74, null, settings.Snapshot())]));
        Assert.Equal(HashPackets(source, 70, 72.04).Concat(HashPackets(source, 74, 80)).ToArray(),
            HashPackets(target.Path, 0, double.MaxValue));
        Assert.Empty(ReadAssCues(target.Path));
        using var output = Open(target.Path);
        Assert.Contains(output.Streams, stream => stream.Codecpar!.CodecType == AVMediaType.AVMEDIA_TYPE_SUBTITLE);
        Assert.InRange(output.Duration / 1e6, 8.039, 8.07);
        AssertMonotonicDts(target.Path, allowMissingInitialVideoDts: true);
    }

    /// <summary>跨越多段的字幕在智能剪辑中写出多次，编号仍须唯一，否则播放器会当作重复的丢掉。</summary>
    [RemuxExportFact]
    public async Task MergedSmartCutsNumberRepeatedSubtitlesUniquely()
    {
        var source = Fixture("seek-subtitles.mkv");
        using var index = MediaClipIndex.Open(source);
        FrameAccurateExportSettings settings;
        using (var input = Open(source))
            settings = ClipExportSettings.CreateFrameAccurate(input, 0, Settings("mkv", 0, 1), "mkv");
        using var target = new TemporaryOutput("mkv");
        await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(target.Path,
            new[] { (Start: 60.2, End: 65.2), (Start: 61, End: 66) }.Select(range => new FrameAccurateExportSegment(source,
                index.ToPts(range.Start), index.ToPts(range.End), settings, EndExclusive: true)).ToArray()));
        Assert.Equal([
            (0, 4.8, "Recent subtitle"), (0.3, 1.3, "Overlapping subtitle"), (1.8, 2.8, "After cut"),
            (5, 9, "Recent subtitle"), (5, 5.5, "Overlapping subtitle"), (6, 7, "After cut")
        ], ReadAssCues(target.Path));
        AssertUniqueAssEvents(target.Path);
    }

    private static unsafe List<(double Start, double End, string Text)> ReadAssCues(string path)
    {
        using var input = Open(path);
        var cues = new List<(double, double, string)>();
        foreach (var packet in input.ReadPackets())
        {
            var stream = input.Streams[packet.StreamIndex];
            if (stream.Codecpar!.CodecId != AVCodecID.AV_CODEC_ID_ASS) continue;
            AVPacket* raw = packet;
            var scale = stream.TimeBase.num / (double)stream.TimeBase.den;
            var text = System.Text.Encoding.UTF8.GetString(new ReadOnlySpan<byte>(raw->data, raw->size)).Split(',', 9)[8];
            cues.Add((Math.Round(raw->pts * scale, 3), Math.Round((raw->pts + raw->duration) * scale, 3), text));
        }
        return cues;
    }

    [RemuxExportFact]
    public async Task LongSubtitleIsClippedWithoutLosingLaterOverlappingEvents()
    {
        var source = Fixture("overlapping.mkv");
        foreach (var fast in new[] { false, true })
        {
            using var target = new TemporaryOutput("mkv");
            var settings = Settings("mkv", 0, 1, 2);
            settings.TimelineOriginSeconds = VideoStart(source);
            settings.FastSubtitleSeek = fast;
            await new RemuxExportService().ExportAsync(new RemuxExportRequest(target.Path, [new(source, 2, 4, settings)]));
            AssertOverlappingSubtitleTimes(target.Path);
        }
    }

    private static unsafe void AssertOverlappingSubtitleTimes(string path)
    {
        using var input = Open(path);
        var times = new List<(double Start, double End)>();
        foreach (var packet in input.ReadPackets())
        {
            var stream = input.Streams[packet.StreamIndex];
            if (stream.Codecpar!.CodecType != AVMediaType.AVMEDIA_TYPE_SUBTITLE) continue;
            AVPacket* raw = packet;
            var scale = stream.TimeBase.num / (double)stream.TimeBase.den;
            times.Add((raw->pts * scale, (raw->pts + raw->duration) * scale));
        }
        Assert.Equal(3, times.Count);
        Assert.InRange(times[0].Start, 0, 0.002);
        Assert.InRange(times[0].End, 2.038, 2.042);
        Assert.InRange(times[1].Start, 0.498, 0.502);
        Assert.InRange(times[1].End, 1.498, 1.502);
        Assert.InRange(times[2].Start, 1.998, 2.002);
        Assert.InRange(times[2].End, 2.038, 2.042);
    }

    [RemuxExportFact]
    public async Task AnimatedAssEventsAreClippedWithTheirFades()
    {
        var source = Fixture("animated.mkv");
        var settings = Settings("mkv", 0, 1, 2);
        settings.TimelineOriginSeconds = VideoStart(source);
        using var target = new TemporaryOutput("mkv");
        await new RemuxExportService().ExportAsync(new RemuxExportRequest(target.Path, [new(source, 2, 4, settings)]));
        // 素材在 1 秒到 5 秒之间显示，淡入淡出各 0.5 秒。
        Assert.Equal([(0, 2.04, @"{\fade(255,0,255,-1000,-500,2500,3000)}Animated subtitle")], ReadAssCues(target.Path));
        File.Delete(target.Path);
        await new RemuxExportService().ExportAsync(new RemuxExportRequest(target.Path, [new(source, 0, 6, settings)]));
        AssertSubtitleRange(target.Path, 0, 6);
    }

    /// <summary>
    /// 开放 GOP 的切点：终点关键帧之后、显示更早的前导画面属于片段，随截止帧写入；起点的前导画面缺少参考帧，
    /// 能丢弃时丢弃（HEVC 的 RASL、H.264 的非参考 B 帧），输出的数据包与源文件中显示时间在片段内的包逐个相同。
    /// 整个文件仍可完整复制。
    /// </summary>
    [RemuxExportFact]
    public async Task OpenGopBoundariesKeepEndLeadingPicturesAndDropDisposableStartOnes()
    {
        RemuxExportSettings Timeline(string container, double origin)
        {
            var settings = Settings(container, 0);
            settings.TimelineOriginSeconds = origin;
            return settings;
        }

        async Task AssertCopied(string name, string container, double start, double end, double frame, double origin = 0)
        {
            var source = Fixture(name);
            using var target = new TemporaryOutput(container);
            await new RemuxExportService().ExportAsync(new RemuxExportRequest(target.Path,
                [new(source, start, end, Timeline(container, origin))]));
            Assert.Equal(HashPackets(source, origin + start, origin + end + frame), HashPackets(target.Path, 0, double.MaxValue));
        }

        // HEVC：2 秒与 4 秒是带 RASL 的 CRA。
        await AssertCopied("open-gop.mp4", "mp4", 0, 2, 0.04);
        await AssertCopied("open-gop.mp4", "mp4", 2, 4, 0.04);
        // H.264 不用 B 金字塔：2 秒关键帧之后的 3 个前导 B 帧都不被参考。
        await AssertCopied("open-gop-h264-flat.mkv", "mkv", 2, 4, 1 / 24.0);
        // H.264 B 金字塔（时间轴原点 10 秒）：终点可以落在前导 B 帧中有参考帧的关键帧上。
        await AssertCopied("open-gop-h264-pyramid.mkv", "mkv", 0, 2, 1 / 24.0, origin: 10);

        var whole = Fixture("open-gop.mp4");
        using var target = new TemporaryOutput("mp4");
        await new RemuxExportService().ExportAsync(new RemuxExportRequest(target.Path,
            [new(whole, 0, null, Settings("mp4", 0))]));
        Assert.Equal(HashPackets(whole, 0, double.MaxValue), HashPackets(target.Path, 0, double.MaxValue));
    }

    /// <summary>
    /// H.264 B 金字塔：起点关键帧的前导画面中有参考帧，丢弃后起点改写为 IDR，其后的画面与完整解码时逐帧相同。
    /// 单段、多段以及 MP4 输出都适用；从文件开头开始的片段不改写。
    /// </summary>
    [RemuxExportFact]
    public async Task H264StartsWithReferencedLeadingPicturesAreRewritten()
    {
        var source = Fixture("open-gop-h264-pyramid.mkv");
        var frames = DecodeVideoFrames(source).Select(frame => frame.Hash).ToList();
        foreach (var container in new[] { "mkv", "mp4" })
        {
            var settings = Settings(container, 0);
            settings.TimelineOriginSeconds = 10;
            await AssertFrames(true, true, (48, 96));
            await AssertFrames(true, true, (96, 143));
            await AssertFrames(true, false, (0, 48), (96, 143));
            await AssertFrames(true, true, (48, 96), (48, 96));
            await AssertFrames(false, false, (0, 96));

            async Task AssertFrames(bool rewritten, bool firstRewritten, params (int First, int Last)[] clips)
            {
                using var target = new TemporaryOutput(container);
                var modifiers = await new RemuxExportService().ExportAsync(new RemuxExportRequest(target.Path,
                    [.. clips.Select(clip => new RemuxExportSegment(source, clip.First / 24.0, clip.Last == 143 ? null : clip.Last / 24.0, settings))]));
                Assert.Equal(rewritten, modifiers.HasFlag(ExportModifiers.StartKeyframeRewritten));
                Assert.Equal(clips.SelectMany(clip => frames.GetRange(clip.First, clip.Last - clip.First + 1)),
                    DecodeVideoFrames(target.Path).Select(frame => frame.Hash));
                Assert.Equal(firstRewritten ? HashPackets(source, 10, 10.01).Length : 0,
                    HashPackets(target.Path, 0, 0.01).Except(clips.SelectMany(clip =>
                        HashPackets(source, 10 + clip.First / 24.0, 10.01 + clip.First / 24.0))).Count());
            }
        }
    }

    /// <summary>其后的画面依赖起点之前的画面时不能开始复制：不写文件，并给出附近可用的关键帧（与片段同一时间轴）。</summary>
    [RemuxExportFact]
    public async Task H264StartsThatDependOnEarlierPicturesAreRejected()
    {
        using var source = new TemporaryOutput("mkv");
        ClearReference(Fixture("open-gop-h264-pyramid.mkv"), source.Path, 12);
        var settings = Settings("mkv", 0);
        settings.TimelineOriginSeconds = 10;
        using var target = new TemporaryOutput("mkv");
        var error = await Assert.ThrowsAsync<RemuxExportException>(() => new RemuxExportService().ExportAsync(
            new RemuxExportRequest(target.Path, [new(source.Path, 2, 4, settings)])));
        Assert.Equal(RemuxExportError.UnsafeGop, error.Code);
        Assert.False(File.Exists(target.Path));
        Assert.Equal(0, Assert.Single(error.UsableStarts), 3);
    }

    /// <summary>复制 MKV，把指定时间的 I 帧改为不作参考的画面（nal_ref_idc 为 0）：其后的画面只能参考它之前的画面。</summary>
    internal static unsafe void ClearReference(string source, string target, double time)
    {
        var bytes = File.ReadAllBytes(source);
        using (var input = Open(source))
            foreach (var packet in input.ReadPackets())
            {
                AVPacket* raw = packet;
                var stream = input.Streams[packet.StreamIndex];
                if (stream.Codecpar!.CodecType != AVMediaType.AVMEDIA_TYPE_VIDEO ||
                    Math.Abs(raw->pts * (double)stream.TimeBase.num / stream.TimeBase.den - time) > 0.002)
                    continue;
                var data = new ReadOnlySpan<byte>(raw->data, raw->size);
                var position = bytes.AsSpan().IndexOf(data);
                foreach (var range in VideoBitstream.EnumerateNals(data, 4))
                    if ((data[range][0] & 0x1F) == 1)
                        bytes[position + range.Start.Value] &= 0x9F;
                File.WriteAllBytes(target, bytes);
                return;
            }
        Assert.Fail("The picture was not found.");
    }

    [RemuxExportFact]
    public async Task JoinerRejectsExclusiveEndWithLeadingPicturesOnlyForCopiedVideo()
    {
        var segment = new RemuxExportSegment(Fixture("open-gop.mp4"), 0, 2, Settings("mp4", 0), EndExclusive: true)
        {
            VerifyJoinerBoundary = true
        };
        var error = await Assert.ThrowsAsync<RemuxExportException>(() =>
            RemuxExportService.CheckJoinerBoundariesAsync([segment], CancellationToken.None));
        Assert.Equal(RemuxExportError.UnsafeGop, error.Code);
        await RemuxExportService.CheckJoinerBoundariesAsync([segment], CancellationToken.None, new HashSet<int> { 0 });

        using var target = new TemporaryOutput("mp4");
        error = await Assert.ThrowsAsync<RemuxExportException>(() => new RemuxExportService().ExportAsync(new(target.Path, [segment])));
        Assert.Equal(RemuxExportError.UnsafeGop, error.Code);
        Assert.False(File.Exists(target.Path));
        await new RemuxExportService().ExportAsync(new(target.Path, [segment with { VerifyJoinerBoundary = false }]));
        Assert.True(File.Exists(target.Path));
    }

    [RemuxExportFact]
    public async Task JoinerExactVideoCanStartBeforeTheKeyframeReturnedByMovSeek()
    {
        var segment = new RemuxExportSegment(Fixture("open-gop.mp4"), 1.96, 2.08, Settings("mp4", 0), EndExclusive: true)
        {
            ExactTranscodedVideo = true, VerifyJoinerBoundary = true
        };
        using var target = new TemporaryOutput("mp4");
        await JoinerTranscodeService.ExportAsync(new(target.Path, [segment]), new HashSet<int> { 0 });
        var frames = DecodeVideoFrames(target.Path);
        Assert.Equal(3, frames.Count);
        Assert.Equal(0, frames[0].Time, 3);
        Assert.Equal(0.08, frames[^1].Time, 3);
        Assert.Equal(0, FrameAccurateExportTests.EncoderSettingsCount(target.Path));
    }

    [RemuxExportFact]
    public async Task OpenGopStartSuggestionsStayWithinTwentySeconds()
    {
        using var source = new TemporaryOutput("mkv");
        ClearReference(Fixture("open-gop-h264-sparse.mkv"), source.Path, 24);
        using var target = new TemporaryOutput("mkv");
        var error = await Assert.ThrowsAsync<RemuxExportException>(() => new RemuxExportService().ExportAsync(
            new RemuxExportRequest(target.Path, [new(source.Path, 24, 48, Settings("mkv", 0))])));
        Assert.Equal(RemuxExportError.UnsafeGop, error.Code);
        Assert.Empty(error.UsableStarts);
    }

    [RemuxExportFact]
    public async Task HdrColorParametersAndHevcPayloadSurviveExport()
    {
        var source = Fixture("hdr.mp4");
        using var target = new TemporaryOutput("mp4");
        await new RemuxExportService().ExportAsync(new RemuxExportRequest(target.Path, [new(source, 0, 2, Settings("mp4", 0))]));
        Assert.Equal(HashPackets(source, 0, 2.04), HashPackets(target.Path, 0, double.MaxValue));
        AssertVideoParameters(source, target.Path);
    }

    [RemuxExportFact("TSCUTTER_DOVI_TEST_SAMPLE")]
    public Task DolbyVisionConfigAndRpuPayloadSurviveMp4AndMkvExports() =>
        DolbyVisionSurvivesExports(Environment.GetEnvironmentVariable("TSCUTTER_DOVI_TEST_SAMPLE")!,
            VideoDynamicRangeDetector.MakeCodecTag('d', 'v', 'h', '1'), 5, 0);

    /// <summary>Profile 8.1 的基础层兼容 HDR10：MP4 保留 hvc1，配置记录仍写入。</summary>
    [RemuxExportFact("TSCUTTER_DOVI_P81_TEST_SAMPLE")]
    public Task CompatibleDolbyVisionKeepsHvc1InMp4() =>
        DolbyVisionSurvivesExports(Environment.GetEnvironmentVariable("TSCUTTER_DOVI_P81_TEST_SAMPLE")!,
            VideoDynamicRangeDetector.MakeCodecTag('h', 'v', 'c', '1'), 8, 1);

    /// <summary>Profile 8.4 的基础层兼容 HLG：MP4 保留 hvc1，配置记录仍写入。</summary>
    [RemuxExportFact("TSCUTTER_DOVI_P84_TEST_SAMPLE")]
    public Task HlgCompatibleDolbyVisionKeepsHvc1InMp4() =>
        DolbyVisionSurvivesExports(Environment.GetEnvironmentVariable("TSCUTTER_DOVI_P84_TEST_SAMPLE")!,
            VideoDynamicRangeDetector.MakeCodecTag('h', 'v', 'c', '1'), 8, 4);

    private static async Task DolbyVisionSurvivesExports(string source, uint mp4Tag, byte profile, byte compatibility)
    {
        unsafe
        {
            using var input = Open(source);
            AVStream* video = input.GetVideoStream();
            var record = FrameAccurateVideoEncoder.DolbyVisionConfiguration(video->codecpar);
            Assert.True(record.HasValue, "DOVI configuration record in source sample");
            Assert.Equal(profile, record.Value.Profile);
            Assert.Equal(compatibility, record.Value.Compatibility);
        }

        var expected = HashPackets(source, 0, double.MaxValue);
        foreach (var container in new[] { "mp4", "mkv" })
        {
            using var target = new TemporaryOutput(container);
            var settings = Settings(container, 0, 1);
            settings.TimelineOriginSeconds = VideoStart(source);
            await new RemuxExportService().ExportAsync(new RemuxExportRequest(target.Path,
                [new(source, 0, 2, settings)]));
            var actual = HashPackets(target.Path, 0, double.MaxValue);
            Assert.NotEmpty(actual);
            Assert.Equal(expected.Take(actual.Length), actual);
            AssertVideoParameters(source, target.Path);
            if (container == "mp4")
            {
                using var mp4 = Open(target.Path);
                Assert.Equal(mp4Tag, mp4.GetVideoStream().Codecpar!.CodecTag);
            }
            else
            {
                using var mkv = Open(target.Path);
                Assert.Equal(AVCodecID.AV_CODEC_ID_HEVC, mkv.GetVideoStream().Codecpar!.CodecId);
                Assert.Equal(0u, mkv.GetVideoStream().Codecpar!.CodecTag);
            }
        }
    }

    [RemuxExportFact("TSCUTTER_AV3A_TEST_SAMPLE")]
    public async Task AudioVividPacketsAndConfigurationSurviveMp4Export()
    {
        var source = Environment.GetEnvironmentVariable("TSCUTTER_AV3A_TEST_SAMPLE")!;
        using var original = Open(source);
        var audio = Assert.Single(original.Streams, stream => stream.Codecpar!.IsAv3a);
        Assert.True(audio.Codecpar!.HasReliableCodecParameters);
        var settings = Settings("mp4", original.GetVideoStream().Index, audio.Index);
        settings.ReferenceVideoIndex = original.GetVideoStream().Index;
        settings.TimelineOriginSeconds = VideoStart(source);
        using var target = new TemporaryOutput("mp4");
        await new RemuxExportService().ExportAsync(new RemuxExportRequest(target.Path,
            [new(source, 0, null, settings)]));
        // 素材可能以开放 GOP 开头：首个关键帧之前显示的前导画面缺少参考帧，画面与声音都从关键帧开始。
        var start = Assert.Single(VideoKeyframeTimes(source, 1));
        Assert.Equal(HashPackets(source, start, double.MaxValue, audio.Index), HashPackets(target.Path, 0, double.MaxValue, 1));
        AssertAv3aParameters(source, audio.Index, target.Path);
        AssertMonotonicDts(target.Path);
        using var mkv = new TemporaryOutput("mkv");
        settings.Container = "mkv";
        var error = await Assert.ThrowsAsync<RemuxExportException>(() => new RemuxExportService().ExportAsync(
            new RemuxExportRequest(mkv.Path, [new(source, 0, null, settings)])));
        Assert.Equal(RemuxExportError.UnsupportedTrack, error.Code);
        Assert.False(File.Exists(mkv.Path));
    }

    [RemuxExportFact("TSCUTTER_AV3A_TEST_SAMPLE")]
    public async Task AudioVividRangesMergeInRequestedOrder()
    {
        var source = Environment.GetEnvironmentVariable("TSCUTTER_AV3A_TEST_SAMPLE")!;
        using var original = Open(source);
        var video = original.GetVideoStream();
        var audio = Assert.Single(original.Streams, stream => stream.Codecpar!.IsAv3a);
        var origin = VideoStart(source);
        var boundaries = VideoKeyframeTimes(source, 12);
        Assert.Equal(12, boundaries.Length);
        var ranges = new[] { (boundaries[1], boundaries[3]), (boundaries[5], boundaries[7]),
            (boundaries[9], boundaries[11]) };
        var settings = Settings("mp4", video.Index, audio.Index);
        settings.ReferenceVideoIndex = video.Index;
        settings.TimelineOriginSeconds = origin;
        var service = new RemuxExportService();
        using var direct = new TemporaryOutput("mp4");
        await service.ExportAsync(new RemuxExportRequest(direct.Path, ranges.Select(range =>
            new RemuxExportSegment(source, range.Item1 - origin, range.Item2 - origin, settings)).ToArray()));
        for (var track = 0; track < 2; track++)
        {
            var sourceIndex = track == 0 ? video.Index : audio.Index;
            var hashes = ranges.Select(range => HashPackets(source, range.Item1,
                VideoPacketEnd(source, range.Item2), sourceIndex)).ToArray();
            Assert.Equal(hashes.SelectMany(value => value).ToArray(), HashPackets(direct.Path, 0, double.MaxValue, track));
        }
        using var output = Open(direct.Path);
        var expectedDuration = ranges.Sum(range => VideoPacketEnd(source, range.Item2) - range.Item1);
        Assert.InRange(output.Duration / 1e6, expectedDuration - 0.01, expectedDuration + 0.1);
        AssertMonotonicDts(direct.Path);
        AssertAv3aParameters(source, audio.Index, direct.Path);
    }

    private static unsafe double VideoPacketEnd(string path, double time)
    {
        using var input = Open(path);
        var video = input.GetVideoStream();
        input.SeekFrame((long)Math.Round(time * video.TimeBase.den / video.TimeBase.num), video.Index);
        foreach (var packet in input.ReadPackets())
        {
            if (packet.StreamIndex != video.Index)
                continue;
            AVPacket* raw = packet;
            var pts = raw->pts * (double)video.TimeBase.num / video.TimeBase.den;
            if (Math.Abs(pts - time) > 0.002)
                continue;
            Assert.True(raw->duration > 0);
            return (raw->pts + raw->duration) * (double)video.TimeBase.num / video.TimeBase.den;
        }
        throw new InvalidOperationException("Missing boundary frame.");
    }

    private static unsafe double[] VideoKeyframeTimes(string path, int count)
    {
        using var input = Open(path);
        var video = input.GetVideoStream();
        var times = new List<double>();
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* raw = packet;
            if (packet.StreamIndex != video.Index || (raw->flags & 1) == 0) continue;
            times.Add(raw->pts * (double)video.TimeBase.num / video.TimeBase.den);
            if (times.Count == count) break;
        }
        return times.ToArray();
    }

    private static unsafe void AssertAv3aParameters(string source, int index, string target)
    {
        using var original = Open(source);
        using var exported = Open(target);
        var audio = Assert.Single(exported.Streams, stream => stream.Codecpar!.IsAv3a);
        AVStream* left = original.Streams[index], right = audio;
        var a = left->codecpar;
        var b = right->codecpar;
        Assert.Equal((a->codec_id, a->sample_rate, a->ch_layout.nb_channels, a->bits_per_raw_sample),
            (b->codec_id, b->sample_rate, b->ch_layout.nb_channels, b->bits_per_raw_sample));
        Assert.True(a->extradata_size > 0);
        Assert.Equal(new ReadOnlySpan<byte>(a->extradata, a->extradata_size).ToArray(),
            new ReadOnlySpan<byte>(b->extradata, b->extradata_size).ToArray());
    }

    [RemuxExportFact]
    public async Task CoverPictureIsWrittenOnce()
    {
        var source = Fixture("cover.mp4");
        using var original = Open(source);
        var indices = original.Streams.Where(stream => stream.Codecpar!.CodecType != AVMediaType.AVMEDIA_TYPE_DATA).Select(stream => stream.Index).ToArray();
        using var target = new TemporaryOutput("mp4");
        await new RemuxExportService().ExportAsync(new RemuxExportRequest(target.Path, [new(source, 2, 4, Settings("mp4", indices))]));
        using var exported = Open(target.Path);
        var expected = Assert.Single(original.Streams, stream => stream.IsAttachedPicture);
        var actual = Assert.Single(exported.Streams, stream => stream.IsAttachedPicture);
        AssertCover(expected, actual);
    }

    private static unsafe void AssertCover(MediaStream expected, MediaStream actual)
    {
        AVStream* left = expected, right = actual;
        Assert.Equal(new ReadOnlySpan<byte>(left->attached_pic.data, left->attached_pic.size).ToArray(),
            new ReadOnlySpan<byte>(right->attached_pic.data, right->attached_pic.size).ToArray());
    }

    private static unsafe void AssertVideoParameters(string source, string target)
    {
        using var original = Open(source);
        using var exported = Open(target);
        AVStream* left = original.GetVideoStream(), right = exported.GetVideoStream();
        var a = left->codecpar;
        var b = right->codecpar;
        Assert.Equal((a->color_primaries, a->color_trc, a->color_space, a->color_range, a->format),
            (b->color_primaries, b->color_trc, b->color_space, b->color_range, b->format));
        // 复用器写出附加数据的顺序可能与源不同（如 MP4 的 dvvC、mdcv、clli），按类型比较内容。
        static SortedDictionary<AVPacketSideDataType, byte[]> SideData(AVCodecParameters* parameters)
        {
            var result = new SortedDictionary<AVPacketSideDataType, byte[]>();
            for (var i = 0; i < parameters->nb_coded_side_data; i++)
            {
                var side = parameters->coded_side_data[i];
                result.Add(side.type, new ReadOnlySpan<byte>(side.data, checked((int)side.size)).ToArray());
            }
            return result;
        }
        var x = SideData(a);
        var y = SideData(b);
        Assert.Equal(x.Keys, y.Keys);
        foreach (var type in x.Keys)
        {
            if (type != AVPacketSideDataType.AV_PKT_DATA_MASTERING_DISPLAY_METADATA)
            {
                Assert.Equal(x[type], y[type]);
                continue;
            }
            // 母版显示元数据为分数，MP4 的 mdcv 读回时分母可能不同（如 x/50000 与约分后的值），比较数值。
            Assert.Equal(MasteringValues(x[type]), MasteringValues(y[type]));
        }
    }

    private static unsafe double[] MasteringValues(byte[] data)
    {
        Assert.True(data.Length >= sizeof(AVMasteringDisplayMetadata));
        fixed (byte* pointer = data)
        {
            var metadata = (AVMasteringDisplayMetadata*)pointer;
            static double Value(AVRational value) => value.den == 0 ? 0 : Math.Round((double)value.num / value.den, 6);
            var p = metadata->display_primaries;
            return [Value(p[0][0]), Value(p[0][1]), Value(p[1][0]), Value(p[1][1]), Value(p[2][0]), Value(p[2][1]),
                Value(metadata->white_point[0]), Value(metadata->white_point[1]),
                Value(metadata->min_luminance), Value(metadata->max_luminance), metadata->has_primaries, metadata->has_luminance];
        }
    }

    [RemuxExportFact]
    public async Task IncompatibleTracksAndContainerNeverReplaceExistingOutput()
    {
        var source = Fixture("multi.mp4");
        using var target = new TemporaryOutput("mkv");
        var original = new byte[] { 1, 2, 3 };
        await File.WriteAllBytesAsync(target.Path, original);
        var error = await Assert.ThrowsAsync<RemuxExportException>(() => new RemuxExportService().ExportAsync(
            new RemuxExportRequest(target.Path, [new(source, 0, 2, Settings("mkv", 0, 3))])));
        Assert.Equal(RemuxExportError.UnsupportedTrack, error.Code);
        Assert.Equal(original, await File.ReadAllBytesAsync(target.Path));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(target.Path)!, ".tscutter-*.tmp"));
        using var mp4 = new TemporaryOutput("mp4");
        var mismatch = await Assert.ThrowsAsync<RemuxExportException>(() => new RemuxExportService().ExportAsync(
            new RemuxExportRequest(mp4.Path, [new(source, 0, 2, Settings("mp4", 0, 1)),
                new(source, 4, 6, Settings("mp4", 0, 2))])));
        Assert.Equal(RemuxExportError.IncompatibleStreams, mismatch.Code);
        Assert.False(File.Exists(mp4.Path));
    }

    [RemuxExportFact]
    public async Task CancellationBeforeWritingKeepsExistingOutputAndCancellationDuringWritingRemovesIt()
    {
        using var target = new TemporaryOutput("mp4");
        await File.WriteAllTextAsync(target.Path, "existing");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new RemuxExportService().ExportAsync(
            new RemuxExportRequest(target.Path, [new(Fixture("multi.mp4"), 0, 2, Settings("mp4", 0))]),
            cancellationToken: cancellation.Token));
        Assert.Equal("existing", await File.ReadAllTextAsync(target.Path));
        using var duringExport = new CancellationTokenSource();
        var progress = new InlineProgress<RemuxExportProgress>(_ => duringExport.Cancel());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new RemuxExportService().ExportAsync(
            new RemuxExportRequest(target.Path, [new(Fixture("multi.mp4"), 0, 2, Settings("mp4", 0))]),
            progress, duringExport.Token));
        Assert.False(File.Exists(target.Path));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(target.Path)!, ".tscutter-*.tmp"));
    }

    [RemuxExportFact]
    public async Task FractionalMatroskaPrerollKeepsTheSameMarkedFramesWithSubtitles()
    {
        var source = Fixture("fractional-subtitles.mkv");
        var origin = VideoStart(source);
        var keys = VideoKeyframeTimes(source, 34);
        var start = keys[30];
        var end = keys[32];
        var expected = HashPackets(source, start, end + 0.0021);
        Assert.NotEmpty(expected);
        foreach (var fast in new[] { true, false })
        {
            var settings = Settings("mkv", 0, 1);
            settings.TimelineOriginSeconds = origin;
            settings.FastSubtitleSeek = fast;
            using var output = new TemporaryOutput("mkv");
            await new RemuxExportService().ExportAsync(new(output.Path,
                [new(source, start - origin, end - origin, settings)]));
            Assert.Equal(expected, HashPackets(output.Path, 0, double.MaxValue));
            AssertMonotonicDts(output.Path, allowMissingInitialVideoDts: true);
        }
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    [RemuxExportFact]
    public async Task AudioDelayShiftsOnlyTheAudioTrack()
    {
        // 同一片段分别不加与加 200 ms 音频延迟导出：音频相对视频推后 200 ms。
        var source = Fixture("multi.mp4");
        async Task<double> AudioOffset(int delayMs)
        {
            using var target = new TemporaryOutput("mp4");
            var settings = Settings("mp4", 0, 1);
            settings.AudioDelayMs = delayMs;
            await new RemuxExportService().ExportAsync(new RemuxExportRequest(target.Path, [new(source, 2, 4, settings)]));
            var first = FirstPacketSeconds(target.Path);
            return first[1] - first[0];
        }
        Assert.Equal(await AudioOffset(0) + 0.2, await AudioOffset(200), 3);
    }

    // 一次读取得到各流第一个带时间戳的包的秒数。
    private static Dictionary<int, double> FirstPacketSeconds(string path)
    {
        using var input = Open(path);
        var first = new Dictionary<int, double>();
        foreach (var packet in input.ReadPackets())
        {
            if (packet.Pts == NativeMethods.AV_NOPTS_VALUE || first.ContainsKey(packet.StreamIndex))
                continue;
            var timeBase = input.Streams[packet.StreamIndex].TimeBase;
            first[packet.StreamIndex] = packet.Pts * (double)timeBase.num / timeBase.den;
            if (first.Count == input.Streams.Count)
                break;
        }
        return first;
    }

    private static FormatContext Open(string path)
    {
        var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        return input;
    }

    private static double VideoStart(string path)
    {
        using var input = Open(path);
        var video = input.GetVideoStream();
        return video.StartTime * (double)video.TimeBase.num / video.TimeBase.den;
    }

    private static unsafe string[] HashPackets(string path, double start, double end, int streamIndex = 0)
    {
        using var input = Open(path);
        var hashes = new List<string>();
        foreach (var packet in input.ReadPackets())
        {
            if (packet.StreamIndex != streamIndex) continue;
            AVPacket* raw = packet;
            var stream = input.Streams[streamIndex];
            var seconds = raw->pts * (double)stream.TimeBase.num / stream.TimeBase.den;
            if (seconds < start - 0.002 || seconds >= end - 0.002) continue;
            hashes.Add(Convert.ToHexString(SHA256.HashData(new ReadOnlySpan<byte>(raw->data, raw->size))));
        }
        return hashes.ToArray();
    }

    private static unsafe void AssertUniqueAssEvents(string path)
    {
        using var input = Open(path);
        var orders = new HashSet<string>();
        foreach (var packet in input.ReadPackets())
        {
            if (input.Streams[packet.StreamIndex].Codecpar!.CodecId != AVCodecID.AV_CODEC_ID_ASS) continue;
            AVPacket* raw = packet;
            var text = System.Text.Encoding.UTF8.GetString(new ReadOnlySpan<byte>(raw->data, raw->size));
            Assert.True(orders.Add(text.Split(',')[0]));
        }
        Assert.True(orders.Count >= 2);
    }

    private static unsafe void AssertSubtitleRange(string path, double start, double end)
    {
        using var input = Open(path);
        var found = false;
        foreach (var packet in input.ReadPackets())
        {
            var stream = input.Streams[packet.StreamIndex];
            if (stream.Codecpar!.CodecType != AVMediaType.AVMEDIA_TYPE_SUBTITLE) continue;
            AVPacket* raw = packet;
            var seconds = raw->pts * (double)stream.TimeBase.num / stream.TimeBase.den;
            var duration = raw->duration * (double)stream.TimeBase.num / stream.TimeBase.den;
            Assert.InRange(seconds, start - 0.002, end + 0.002);
            Assert.True(seconds + duration <= end + 0.002);
            if (raw->size > 2 && duration > 0) found = true;
        }
        Assert.True(found);
    }

    private static unsafe void AssertMetadataAndChapters(FormatContext input, string title, double duration)
    {
        AVFormatContext* raw = input;
        Assert.True(new NativeMetadata(raw->metadata).TryGetValue("title", out var actual));
        Assert.Equal(title, actual);
        Assert.True(raw->nb_chapters > 0);
        for (var i = 0; i < raw->nb_chapters; i++)
        {
            var chapter = raw->chapters[i];
            Assert.InRange(chapter->start * (double)chapter->time_base.num / chapter->time_base.den, 0, duration);
            Assert.InRange(chapter->end * (double)chapter->time_base.num / chapter->time_base.den, 0, duration + 0.002);
        }
        Assert.True(input.Streams[1].Metadata.TryGetValue("language", out var language));
        Assert.Equal("eng", language);
    }

    private static unsafe void AssertMonotonicDts(string path, bool allowMissingInitialVideoDts = false)
    {
        using var input = Open(path);
        var previous = Enumerable.Repeat(long.MinValue, input.Streams.Count).ToArray();
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* raw = packet;
            if (input.Streams[packet.StreamIndex].IsAttachedPicture) continue;
            if (allowMissingInitialVideoDts && raw->dts == NativeMethods.AV_NOPTS_VALUE &&
                input.Streams[packet.StreamIndex].Codecpar!.CodecType == AVMediaType.AVMEDIA_TYPE_VIDEO)
            {
                Assert.Equal(long.MinValue, previous[packet.StreamIndex]);
                continue;
            }
            if (input.Streams[packet.StreamIndex].Codecpar!.CodecType is not
                (AVMediaType.AVMEDIA_TYPE_VIDEO or AVMediaType.AVMEDIA_TYPE_AUDIO)) continue;
            Assert.True(raw->dts > previous[packet.StreamIndex]);
            previous[packet.StreamIndex] = raw->dts;
        }
    }

    private sealed class TemporaryOutput : IDisposable
    {
        private readonly string directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tscutter-media-" + Guid.NewGuid().ToString("N"));
        public string Path { get; }
        public TemporaryOutput(string extension) { Directory.CreateDirectory(directory); Path = System.IO.Path.Combine(directory, "out." + extension); }
        public void Dispose() => Directory.Delete(directory, true);
    }
}
