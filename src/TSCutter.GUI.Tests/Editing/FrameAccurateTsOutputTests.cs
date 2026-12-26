using FFmpeg.AutoGen.Abstractions;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.TransportStream.Analysis;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Services.TransportStream.Analysis;
using TSCutter.GUI.Tests.FFmpeg;
using TSCutter.GUI.Utils.TransportStream.Packets;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>
/// TS → TS 智能剪辑按源传输包写出：原片的传输层异常在输出中原样出现（TSCutter 检测得到同样的事件），
/// 剪接、改写、补包与删包本身不产生任何异常。
/// </summary>
public sealed class FrameAccurateTsOutputTests
{
    private static string Fixture(string name) => Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name);

    private static string Temporary(string extension) =>
        Path.Combine(Path.GetTempPath(), $"tscutter-ts-output-{Guid.NewGuid():N}{extension}");

    /// <summary>
    /// 接收中断的录制：中断处的 CC 跳号（视频、PAT、PMT、SDT）、视频与音频 PTS 跳变、PCR 跳变，
    /// 跨中断剪切与几乎整段剪切后，输出检测到的事件与源一一对应（类型、PID、缺失包数、跳变量）。
    /// </summary>
    [NativeMediaFact("frameaccurate")]
    public async Task KeepsTheSignalLossOfTheSource()
    {
        var source = Fixture("h264-422-loss.ts");
        var frames = FrameAccurateExportTests.Decode(source, out _, explode: false).OrderBy(frame => frame.Pts).ToList();
        var gap = Enumerable.Range(1, frames.Count - 1).Single(i => frames[i].Pts - frames[i - 1].Pts > 2 * 3600);
        var expected = Signature(await new TsStreamAnalyzer().AnalyzeAsync(source));
        Assert.Contains(expected, item => item.StartsWith("ContinuityGap/256/"));
        Assert.Contains(expected, item => item.StartsWith("PcrJump/256/"));
        foreach (var (first, last) in new[] { (gap - 30, gap + 40), (5, frames.Count - 5) })
        {
            var output = Temporary(".ts");
            try
            {
                await Export(source, output, frames[first].Pts, frames[last].Pts);
                Assert.Equal(expected, Signature(await new TsStreamAnalyzer().AnalyzeAsync(output)));
            }
            finally { File.Delete(output); }
        }
    }

    /// <summary>
    /// 在干净素材的副本中注入传输错误标志（TEI）、重复包与丢包，位置都在复制区中间：
    /// 闭合 GOP（复制区原样写出）与只有普通 I 帧的开放 GOP（复制区每个画面的切片头都要改写、写回原包位置）
    /// 剪切后，输出检测到同样的 TEI、重复包与 CC 跳号，且没有其他事件。
    /// </summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts")]
    [InlineData("open-gop-flat.ts")]
    [InlineData("h264-422-10bit.ts")]
    public async Task KeepsInjectedTransportErrors(string name)
    {
        var source = Temporary(".ts");
        var output = Temporary(".ts");
        try
        {
            Inject(Fixture(name), source);
            var expected = Signature(await new TsStreamAnalyzer().AnalyzeAsync(source));
            Assert.Contains(expected, item => item.StartsWith("TransportError/256"));
            Assert.Contains(expected, item => item.StartsWith("DuplicatePacket/256"));
            Assert.Contains(expected, item => item.StartsWith("ContinuityGap/256"));
            var frames = FrameAccurateExportTests.Decode(source, out _, explode: false).OrderBy(frame => frame.Pts).ToList();
            var service = new FrameAccurateExportService();
            await Export(source, output, frames[17].Pts, frames[^23].Pts, service);
            var report = Assert.Single(service.Reports);
            Assert.True(report.EncodedFrames > 0 && report.CopiedPackets > 0);
            Assert.Equal(expected, Signature(await new TsStreamAnalyzer().AnalyzeAsync(output)));
        }
        finally
        {
            File.Delete(source);
            File.Delete(output);
        }
    }

    /// <summary>
    /// 干净素材（闭合/开放 GOP、隔行 MBAFF、MPEG-2、HEVC（含 CRA 开放 GOP，起点落在 RASL 上，多切片）、10 位 4:2:2、33 位 PTS 回绕、M2TS）剪切后检测无任何错误与警告：
    /// 重编码画面填入原画面位置、改写 PES 写回、补包与删包后，CC、PCR、时间戳与 PES 长度都连续合规。
    /// 起点落在开放 GOP I 帧的前导画面上时，片头画面在源中排在 I 帧之后、没有可用位置，全部在复制起点前补包写出。
    /// </summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts", 17)]
    [InlineData("h264.m2ts", 17)]
    [InlineData("open-gop-flat.ts", 17)]
    [InlineData("open-gop-flat.ts", 74)]
    [InlineData("open-gop-mbaff.ts", 17)]
    [InlineData("mpeg2.ts", 17)]
    [InlineData("hevc-hlg.ts", 17)]
    [InlineData("hevc-422.ts", 17)]
    [InlineData("hevc-cra.ts", 17)]
    [InlineData("hevc-cra.ts", 24)]
    [InlineData("hevc-cra-slices.ts", 24)]
    [InlineData("h264-422-10bit.ts", 17)]
    [InlineData("h264-422-10bit.ts", 149)]
    [InlineData("h264-422-interlaced.ts", 17)]
    [InlineData("wrap.ts", 17)]
    public async Task AddsNoTransportErrors(string name, int start)
    {
        var source = Fixture(name);
        var reference = await new TsStreamAnalyzer().AnalyzeAsync(source);
        Assert.Equal(0, reference.TotalErrorCount + reference.TotalWarningCount);
        var frames = FrameAccurateExportTests.Decode(source, out _, explode: false).OrderBy(frame => frame.Pts).ToList();
        var output = Temporary(Path.GetExtension(name));
        try
        {
            if (name is "h264.m2ts" or "wrap.ts" or "hevc-cra.ts" or "hevc-cra-slices.ts")
                Assert.False(await new FrameAccurateExportService().NeedsTimestampNormalizationAsync(new(output,
                    [new(source, frames[start].Pts, frames[^23].Pts, FrameAccurateExportTests.Settings(source))]), default));
            await Export(source, output, frames[start].Pts, frames[^23].Pts);
            var result = await new TsStreamAnalyzer().AnalyzeAsync(output);
            Assert.Empty(Signature(result));
            Assert.Equal(reference.PacketSize, result.PacketSize);
        }
        finally { File.Delete(output); }
    }

    /// <summary>
    /// 双节目 TS：只输出预览视频所在的节目 1，节目表按该节目重建（与关键帧剪辑的按节目导出相同），节目 2 的 PID 不出现；
    /// 帧号连续、检测无错误；节目 1 视频上注入的 TEI、重复包、丢包与填充包在输出中同样检出。
    /// </summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WritesOnlyTheSelectedProgram(bool inject)
    {
        var source = Fixture("two-programs.ts");
        var copy = inject ? Temporary(".ts") : null;
        var output = Temporary(".ts");
        try
        {
            if (copy is not null)
            {
                Inject(source, copy);
                source = copy;
            }
            var reference = await new TsStreamAnalyzer().AnalyzeAsync(source);
            Assert.Equal(2, reference.Programs.Count);
            var frames = FrameAccurateExportTests.Decode(source, out _, explode: false).OrderBy(frame => frame.Pts).ToList();
            var start = frames[17].Pts;
            var end = frames[^23].Pts;
            var service = new FrameAccurateExportService();
            await service.ExportAsync(new FrameAccurateExportRequest(output, [new FrameAccurateExportSegment(source, start, end,
                new FrameAccurateExportSettings { Container = "ts", VideoIndex = 0, StreamIndices = [0, 1] })]));
            var report = Assert.Single(service.Reports);
            Assert.True(report.EncodedFrames > 0 && report.CopiedPackets > 0);
            var result = await new TsStreamAnalyzer().AnalyzeAsync(output);
            var program = Assert.Single(result.Programs).Value;
            Assert.Equal(reference.Programs.OrderBy(pair => pair.Key).First().Value.PmtPid, program.PmtPid);
            Assert.DoesNotContain(0x102, result.Pids.Keys);
            Assert.DoesNotContain(0x103, result.Pids.Keys);
            Assert.Equal(Signature(reference), Signature(result));
            var numbers = FrameAccurateExportTests.Decode(output, out _, explode: false).OrderBy(frame => frame.Pts)
                .Select(frame => frame.Number).ToList();
            Assert.Equal(Enumerable.Range(17, frames.Count - 23 - 17 + 1), numbers);
        }
        finally
        {
            if (copy is not null)
                File.Delete(copy);
            File.Delete(output);
        }
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData(17)]
    [InlineData(210)]
    public async Task HandlesEpgDiscoveredAfterOpening(int start)
    {
        var source = Temporary(".ts");
        var output = Temporary(".ts");
        try
        {
            var fixture = Fixture("h264.ts");
            var frames = FrameAccurateExportTests.DecodeFrames(fixture);
            long position;
            using (var input = FormatContext.OpenInputUrl(fixture))
            {
                input.LoadStreamInfo();
                position = input.ReadPackets().Where(packet => packet.StreamIndex == 0 && packet.Pts >= frames[180] &&
                    packet.Position >= 0).Select(packet => packet.Position).First();
            }
            // EIT 在第 6 秒才出现，打开文件时尚未发现 EPG 轨道。
            byte[] section = [0x4E, 0xB0, 15, 0, 1, 0xC1, 0, 0, 0, 1, 0, 1, 0, 0x4E, 0, 0, 0, 0];
            TsPsiSectionBuilder.WriteCrc(section);
            var eit = TsProgramTablePacketizer.Create([(0x12, section)], new TsPacketLayout(188, 0), 0, new int[8192]);
            var bytes = File.ReadAllBytes(fixture);
            File.WriteAllBytes(source, [.. bytes.AsSpan(0, (int)position), .. eit, .. bytes.AsSpan((int)position)]);
            using (var input = FormatContext.OpenInputUrl(source))
            {
                input.LoadStreamInfo();
                Assert.Equal(2, input.Streams.Count);
                Assert.Contains(input.ReadPackets(), packet => packet.StreamIndex >= input.Streams.Count);
            }
            // 早切点在实际写出时遇到新轨道，晚切点在导出前检查时遇到。
            var request = new FrameAccurateExportRequest(output,
                [new(source, frames[start], frames[^23], FrameAccurateExportTests.Settings(source))]);
            var service = new FrameAccurateExportService();
            Assert.False(await service.NeedsTimestampNormalizationAsync(request, default));
            Assert.False(File.Exists(output));
            await service.ExportAsync(request);
            var decoded = FrameAccurateExportTests.Decode(output, out var errors);
            Assert.Equal(0, errors);
            Assert.Equal(Enumerable.Range(start, frames.Count - 23 - start + 1), decoded.Select(frame => frame.Number));
            if (start < 180)
                Assert.Equal(eit, File.ReadAllBytes(output).Chunk(188).Single(packet =>
                    ((packet[1] & 0x1F) << 8 | packet[2]) == 0x12));
        }
        finally { File.Delete(source); File.Delete(output); }
    }

    [NativeMediaTheory("subtitles")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeepsDvbSubtitleTimestampRegressions(bool merge)
    {
        var source = Temporary(".ts");
        var output = Temporary(".ts");
        try
        {
            File.Copy(Path.Combine(NativeTestEnvironment.FixtureDirectory("subtitles"), "bitmap.ts"), source);
            var subtitles = ReadTrackPackets(source, AVCodecID.AV_CODEC_ID_DVB_SUBTITLE);
            Assert.True(subtitles.Count >= 5);
            // 清屏之后的新显示集比清屏早 10ms，模拟广播字幕的时间重叠。
            var bytes = File.ReadAllBytes(source);
            Assert.Equal(1, TsTimestampFieldCodec.RewritePesTimestamps(
                bytes.AsSpan((int)subtitles[4].Position, 188), subtitles[3].Pts - 900 - subtitles[4].Pts));
            File.WriteAllBytes(source, bytes);
            subtitles = ReadTrackPackets(source, AVCodecID.AV_CODEC_ID_DVB_SUBTITLE);
            Assert.True(subtitles[4].Dts < subtitles[3].Dts);
            var frames = FrameAccurateExportTests.Decode(source, out _).OrderBy(frame => frame.Pts).ToList();
            var start = frames[3].Pts;
            var end = frames[^3].Pts;
            var duration = end - start + frames[1].Pts - frames[0].Pts;
            var segment = new FrameAccurateExportSegment(source, start, end, FrameAccurateExportTests.Settings(source));
            await new FrameAccurateExportService().ExportAsync(new(output, merge ? [segment, segment] : [segment]));
            var expected = subtitles.Where(packet => packet.Pts >= start && packet.Pts <= end).ToList();
            var actual = ReadTrackPackets(output, AVCodecID.AV_CODEC_ID_DVB_SUBTITLE);
            Assert.Equal(expected.Count * (merge ? 2 : 1), actual.Count);
            for (var i = 0; i < actual.Count; i++)
            {
                var original = expected[i % expected.Count];
                var offset = i / expected.Count * duration;
                Assert.Equal(original.Pts + offset, actual[i].Pts);
                Assert.Equal(original.Dts + offset, actual[i].Dts);
                Assert.Equal(original.Data, actual[i].Data);
            }
        }
        finally { File.Delete(source); File.Delete(output); }
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(-900, false)]
    public async Task HevcNativeCopyKeepsEqualAndBackwardsSourceDts(int difference, bool merge)
    {
        static unsafe long ReadDts(Packet packet) => ((AVPacket*)packet)->dts;
        var source = Temporary(".ts");
        var output = Temporary(".ts");
        try
        {
            var fixture = Fixture("hevc-hlg.ts");
            var frames = FrameAccurateExportTests.DecodeFrames(fixture);
            var bytes = File.ReadAllBytes(fixture);
            long previousDts = long.MinValue, injectedPts = long.MinValue;
            using (var input = FormatContext.OpenInputUrl(fixture))
            {
                input.LoadStreamInfo();
                var video = input.GetVideoStream().Index;
                foreach (var packet in input.ReadPackets())
                {
                    if (packet.StreamIndex != video)
                        continue;
                    if (packet.Pts >= frames[100] && packet.Position >= 0)
                    {
                        var body = bytes.AsSpan((int)packet.Position, 188);
                        if (TsTimestampFieldCodec.TryLocatePesTimestamps(body, out _, out var dts) && dts >= 0)
                        {
                            Assert.Equal(1, TsTimestampFieldCodec.RewritePesTimestamps(body,
                                previousDts + difference - ReadDts(packet), dts, -1));
                            injectedPts = packet.Pts;
                            break;
                        }
                    }
                    previousDts = ReadDts(packet);
                }
            }
            Assert.NotEqual(long.MinValue, injectedPts);
            File.WriteAllBytes(source, bytes);
            var service = new FrameAccurateExportService();
            var segment = new FrameAccurateExportSegment(source, frames[17], frames[^23], FrameAccurateExportTests.Settings(source));
            await service.ExportAsync(new(output, merge ? [segment, segment] : [segment]));
            Assert.Equal(merge ? 2 : 1, service.Reports.Count);
            Assert.All(service.Reports, report => Assert.True(report.EncodedFrames > 0 && report.CopiedPackets > 0));
            var expected = Enumerable.Range(17, frames.Count - 23 - 17 + 1);
            Assert.Equal(merge ? expected.Concat(expected) : expected, FrameAccurateExportTests.DecodeNumbers(output));
            using var result = FormatContext.OpenInputUrl(output);
            result.LoadStreamInfo();
            var outputVideo = result.GetVideoStream().Index;
            var duration = frames[^23] - frames[17] + frames[1] - frames[0];
            var matched = 0;
            foreach (var packet in result.ReadPackets())
            {
                if (packet.StreamIndex != outputVideo)
                    continue;
                var offset = matched * duration;
                if (packet.Pts == injectedPts + offset && ReadDts(packet) == previousDts + difference + offset)
                    matched++;
            }
            Assert.Equal(merge ? 2 : 1, matched);
        }
        finally { File.Delete(source); File.Delete(output); }
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public async Task NativeTsCopyKeepsSourceRegressions(int streamIndex, bool merge)
    {
        var source = Temporary(".ts");
        var output = Temporary(".ts");
        try
        {
            var fixture = Fixture("h264.ts");
            var frames = FrameAccurateExportTests.DecodeFrames(fixture);
            var bytes = File.ReadAllBytes(fixture);
            long injectedPts = 0;
            using (var input = FormatContext.OpenInputUrl(fixture))
            {
                input.LoadStreamInfo();
                long previousDts = long.MinValue;
                var injected = false;
                foreach (var packet in input.ReadPackets())
                {
                    if (packet.StreamIndex != streamIndex)
                        continue;
                    long currentDts;
                    unsafe
                    {
                        AVPacket* raw = packet;
                        currentDts = raw->dts;
                    }
                    if (packet.Pts >= frames[150] && packet.Position >= 0)
                    {
                        var body = bytes.AsSpan((int)packet.Position, 188);
                        Assert.True(TsTimestampFieldCodec.TryLocatePesTimestamps(body, out var pts, out var dts));
                        // 视频只回退 DTS；音频未显式携带 DTS 时，它与 PTS 相同。
                        Assert.Equal(1, TsTimestampFieldCodec.RewritePesTimestamps(body, previousDts - 900 - currentDts,
                            dts >= 0 ? dts : pts, -1));
                        injected = true;
                        injectedPts = packet.Pts;
                        break;
                    }
                    previousDts = currentDts;
                }
                Assert.True(injected);
            }
            File.WriteAllBytes(source, bytes);
            var settings = FrameAccurateExportTests.Settings(source);
            var segment = new FrameAccurateExportSegment(source, frames[17], frames[^23], settings);
            var request = new FrameAccurateExportRequest(output, merge ? [segment, segment] : [segment]);
            var service = new FrameAccurateExportService();
            if (streamIndex == 0)
            {
                var originalVideo = ReadTrackPackets(source, AVCodecID.AV_CODEC_ID_H264).Single(packet => packet.Pts == injectedPts);
                await service.ExportAsync(request);
                var actualVideo = ReadTrackPackets(output, AVCodecID.AV_CODEC_ID_H264).Single(packet => packet.Pts == injectedPts);
                Assert.Equal(originalVideo.Dts, actualVideo.Dts);
                Assert.Equal(originalVideo.Data, actualVideo.Data);
                return;
            }
            var duration = frames[^23] - frames[17] + frames[1] - frames[0];
            var expected = ReadTrackPackets(source, AVCodecID.AV_CODEC_ID_AAC)
                .Where(packet => packet.Pts >= frames[17] && packet.Pts < frames[17] + duration).ToList();
            Assert.Contains(Enumerable.Range(1, expected.Count - 1), i => expected[i].Dts < expected[i - 1].Dts);
            await service.ExportAsync(request);
            Assert.All(service.Reports, report => Assert.True(report.EncodedFrames > 0 && report.CopiedPackets > 0));
            var actual = ReadTrackPackets(output, AVCodecID.AV_CODEC_ID_AAC);
            Assert.Equal(expected.Count * (merge ? 2 : 1), actual.Count);
            for (var i = 0; i < actual.Count; i++)
            {
                var original = expected[i % expected.Count];
                var offset = i / expected.Count * duration;
                Assert.Equal(original.Pts + offset, actual[i].Pts);
                Assert.Equal(original.Dts + offset, actual[i].Dts);
                Assert.Equal(original.Data, actual[i].Data);
            }
        }
        finally { File.Delete(source); File.Delete(output); }
    }

    private static unsafe List<(long Pts, long Dts, long Position, byte[] Data)> ReadTrackPackets(string path, AVCodecID codec)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        var index = input.Streams.Single(stream => stream.Codecpar?.CodecId == codec).Index;
        var result = new List<(long, long, long, byte[])>();
        foreach (var packet in input.ReadPackets())
        {
            AVPacket* raw = packet;
            if (raw->stream_index == index)
                result.Add((raw->pts, raw->dts, raw->pos, new ReadOnlySpan<byte>(raw->data, raw->size).ToArray()));
        }
        return result;
    }

    /// <summary>
    /// 多节目素材经节目过滤写出时，每段第一个写出位置回读切点之前的节目表使用本次导出的取消令牌：
    /// 已取消时在回读处抛出取消异常；释放后源与输出文件都不再被占用。
    /// </summary>
    [Fact]
    public async Task CancellationReachesTheProgramTableReadbackAtACut()
    {
        const int video = 0x100, audio = 0x101, other = 0x200;
        var source = Temporary(".ts");
        var output = Temporary(".ts");
        byte[][] packets = [TableSection(0, 0x00, 1, [0, 1, 0xF0, 0x00, 0, 2, 0xF0, 0x01]),
            TableSection(0x1000, 0x02, 1, [0xE1, 0x00, 0xF0, 0x00, 0x1B, 0xE1, 0x00, 0xF0, 0x00, 0x0F, 0xE1, 0x01, 0xF0, 0x00]),
            TableSection(0x1001, 0x02, 2, [0xE2, 0x00, 0xF0, 0x00, 0x1B, 0xE2, 0x00, 0xF0, 0x00]),
            MediaPacket(video), MediaPacket(audio), MediaPacket(other), MediaPacket(video)];
        try
        {
            File.WriteAllBytes(source, packets.SelectMany(packet => packet).ToArray());
            using var cancellation = new CancellationTokenSource();
            var filter = await TsProgramClipExportService.OpenWriterAsync(source, output, 1, CancellationToken.None);
            using (var writer = new FrameAccurateTsOutput(source, output, new TsPacketLayout(188, 0), video, [video, audio], [],
                       false, false, null, filter, cancellationToken: cancellation.Token))
            {
                writer.BeginSegment(0, null, 0);
                cancellation.Cancel();
                Assert.ThrowsAny<OperationCanceledException>(() => writer.Demuxed(video, 6 * 188));
            }
        }
        finally { File.Delete(source); File.Delete(output); }

        static byte[] MediaPacket(int pid)
        {
            var packet = Enumerable.Repeat((byte)0xFF, 188).ToArray();
            new byte[] { 0x47, (byte)(0x40 | (pid >> 8)), (byte)pid, 0x10, 0, 0, 1, (byte)(pid == audio ? 0xC0 : 0xE0), 0, 0, 0x80, 0, 0 }
                .CopyTo(packet, 0);
            return packet;
        }

        static byte[] TableSection(int pid, byte tableId, int extension, byte[] body)
        {
            var length = 5 + body.Length + 4;
            byte[] section = [tableId, (byte)(0xB0 | (length >> 8)), (byte)length, (byte)(extension >> 8), (byte)extension,
                0xC1, 0, 0, .. body, 0, 0, 0, 0];
            TSCutter.Core.TransportStream.Psi.TsPsiCrc.Write(section);
            var packet = Enumerable.Repeat((byte)0xFF, 188).ToArray();
            new byte[] { 0x47, (byte)(0x40 | (pid >> 8)), (byte)pid, 0x10, 0 }.CopyTo(packet, 0);
            section.CopyTo(packet, 5);
            return packet;
        }
    }

    [Theory]
    [InlineData(188)]
    [InlineData(192)]
    public void AudioReturnedBeforeEarlierVideoKeepsTheFirstVideoPes(int stride)
    {
        const int video = 256, audio = 257;
        var source = Temporary(".ts");
        var output = Temporary(".ts");
        var prefix = stride - 188;
        var packets = Enumerable.Range(0, 5).Select(index =>
        {
            var packet = new byte[stride];
            packet.AsSpan().Fill(0xFF);
            if (prefix > 0)
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(packet, (uint)index);
            var body = packet.AsSpan(prefix);
            var pid = index % 2 == 0 ? video : audio;
            body[0] = 0x47;
            body[1] = (byte)(0x40 | (pid >> 8));
            body[2] = (byte)pid;
            body[3] = (byte)(0x10 | index / 2);
            // 简单 PES 不带时间戳；本测试只核对包的位置、顺序和内容。
            new byte[] { 0, 0, 1, (byte)(pid == video ? 0xE0 : 0xC0), 0, 0, 0x80, 0, 0 }
                .CopyTo(body[4..]);
            return packet;
        }).ToArray();
        try
        {
            File.WriteAllBytes(source, packets.SelectMany(packet => packet).ToArray());
            using (var writer = new FrameAccurateTsOutput(source, output, new TsPacketLayout(stride, prefix),
                       video, [video, audio], [], false, false, null))
            {
                writer.BeginSegment(0, null, 0);
                foreach (var index in new[] { 1, 3, 0, 2, 4 })
                {
                    var pid = index % 2 == 0 ? video : audio;
                    writer.Demuxed(pid, index * stride);
                    if (index == 4)
                        continue;
                    if (pid == video)
                        writer.Video(TsVideoPiece.Source, index * stride, [1], long.MinValue, long.MinValue, false);
                    else
                        writer.Other(index * stride, [1], long.MinValue, long.MinValue);
                }
                writer.EndSegment();
                writer.Complete();
            }
            Assert.Equal(packets.Take(4).SelectMany(packet => packet), File.ReadAllBytes(output));
        }
        finally { File.Delete(source); File.Delete(output); }
    }

    /// <summary>
    /// 片段之前丢包时，解复用器用首个 PES 开头的数据补足残缺的上一帧，读出的首帧从帧中间开始。
    /// 输出仍从源数据中的帧头开始：没有上一帧残尾的 PES 原样写出，有残尾时只去掉残尾；只保留 PES 的前几帧时相同。
    /// 没有丢包时，残尾照常去掉。
    /// </summary>
    [Theory]
    [InlineData("adts", 0, 1, 1, 52)]
    [InlineData("adts", 0, 3, 3, 52)]
    [InlineData("adts", 0, 3, 2, 52)]
    [InlineData("adts", 100, 1, 1, 52)]
    [InlineData("adts", 100, 3, 3, 52)]
    [InlineData("adts", 100, 3, 2, 52)]
    [InlineData("adts", 100, 1, 1, 0)]
    [InlineData("adts", 100, 3, 3, 0)]
    [InlineData("latm", 0, 1, 1, 52)]
    [InlineData("latm", 100, 1, 1, 52)]
    [InlineData("latm", 100, 1, 1, 0)]
    [InlineData("mpeg", 0, 1, 1, 52)]
    [InlineData("mpeg", 100, 1, 1, 52)]
    [InlineData("mpeg", 100, 1, 1, 0)]
    [InlineData("av3a", 0, 1, 1, 52)]
    [InlineData("av3a", 100, 1, 1, 52)]
    [InlineData("av3a", 100, 1, 1, 0)]
    public void FirstAudioFrameStartsAtItsHeaderAfterLostPackets(string codec, int tail, int frameCount, int kept, int borrowed)
    {
        const int video = 256, audio = 257, pts = 90_000, step = 1920;
        var source = Temporary(".ts");
        var output = Temporary(".ts");
        // 帧头都是 48 kHz；MPEG-1 Layer II 为 192 kb/s，菁彩声为立体声 96 kb/s。其余字节不含同步字。
        (int length, byte[] header) = codec switch
        {
            "adts" => (300, new byte[] { 0xFF, 0xF1, 0x4C, 0x80, 300 >> 3, (300 & 7) << 5 | 0x1F, 0xFC }),
            "latm" => (300, [0x56, 0xE0 | 297 >> 8, 297 & 0xFF]),
            "mpeg" => (576, [0xFF, 0xFD, 0xA4, 0x00]),
            _ => (256, [0xFF, 0xF2, 0x10, 0x40, 0x00, 0x45, 0x00, 0x00, 0x00])
        };
        var frames = Enumerable.Range(0, frameCount).Select(index =>
            header.Concat(Enumerable.Range(header.Length, length - header.Length).Select(i => (byte)((i * 7 + index) % 200))).ToArray()).ToArray();
        var payload = Enumerable.Range(0, tail).Select(i => (byte)(i % 100 + 100)).Concat(frames.SelectMany(frame => frame)).ToArray();
        var packets = Pes(video, 0xE0, [1, 2, 3]).Concat(Pes(audio, 0xC0, payload)).Concat(Pes(video, 0xE0, [4, 5, 6])).ToArray();
        try
        {
            File.WriteAllBytes(source, packets.SelectMany(packet => packet).ToArray());
            using (var writer = new FrameAccurateTsOutput(source, output, new TsPacketLayout(188, 0), video, [video, audio], [],
                       false, false, null, audioPids: [audio]))
            {
                writer.BeginSegment(0, null, 0);
                writer.Demuxed(video, 0);
                writer.Video(TsVideoPiece.Source, 0, [1, 2, 3], pts, pts, true);
                for (var index = 0; index < frameCount; index++)
                {
                    writer.Demuxed(audio, 188);
                    if (index < kept)
                        writer.Other(188, index == 0 ? frames[0].AsSpan(borrowed) : frames[index], pts + index * step, pts + index * step);
                }
                writer.Demuxed(video, (packets.Length - 1) * 188);
                writer.EndSegment();
                writer.Complete();
            }

            Assert.Equal(frames.Take(kept).SelectMany(frame => frame), AudioData(output, audio));
            if (tail == 0 && kept == frameCount)
                Assert.Equal(packets.SkipLast(1).SelectMany(packet => packet), File.ReadAllBytes(output));
        }
        finally { File.Delete(source); File.Delete(output); }

        static IEnumerable<byte[]> Pes(int pid, byte streamId, byte[] payload)
        {
            byte[] pes = [0, 0, 1, streamId, (byte)((payload.Length + 8) >> 8), (byte)(payload.Length + 8), 0x80, 0x80, 5, 0x21, 0, 1, 0, 1, .. payload];
            TsTimestampFieldCodec.WritePesTimestamp(pes.AsSpan(9), pts, preserveFirstMarkerBit: true);
            for (int offset = 0, index = 0; offset < pes.Length; index++)
            {
                var size = Math.Min(184, pes.Length - offset);
                var packet = Enumerable.Repeat((byte)0xFF, 188).ToArray();
                (packet[0], packet[1], packet[2]) = (0x47, (byte)((offset == 0 ? 0x40 : 0) | pid >> 8), (byte)pid);
                packet[3] = (byte)((size < 184 ? 0x30 : 0x10) | index);
                if (size < 184)
                {
                    packet[4] = (byte)(183 - size);
                    if (size < 183)
                        packet[5] = 0;
                }
                pes.AsSpan(offset, size).CopyTo(packet.AsSpan(188 - size));
                offset += size;
                yield return packet;
            }
        }
    }

    /// <summary>
    /// 音频帧跨 PES 时，各片段的音频恰好是源中连续的完整帧：片段开头没有上一帧的后半截，接缝前后的帧不残缺、不重复。
    /// </summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData(0x101)] // AC-3
    [InlineData(0x102)] // AAC
    public async Task AudioFramesAcrossPesStayWholeAtTheCuts(int pid)
    {
        var aligned = Fixture("joiner-split-ac3.ts");
        var source = Temporary(".ts");
        var output = Temporary(".ts");
        try
        {
            File.WriteAllBytes(source, Media.MediaMuxServiceTests.StartAudioInsideFrame(aligned, pid));
            var frames = FrameAccurateExportTests.Decode(source, out _, explode: false).Select(frame => frame.Pts).Order().ToList();
            var settings = FrameAccurateExportTests.Settings(source);
            var audio = AudioFrames(aligned, pid);
            // 起止点依次移动，覆盖切点在 PES 中的各种位置。
            for (var shift = 0; shift < 8; shift++)
            {
                await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(output,
                [
                    new(source, frames[10 + shift], frames[35 + shift], settings),
                    new(source, frames[60 + shift], frames[80 + shift], settings.Snapshot())
                ]));

                var data = AudioData(output, pid);
                var kept = new List<int>();
                for (var offset = 0; offset < data.Length; offset += audio[kept[^1]].Length)
                {
                    var next = audio.FindIndex(kept.Count == 0 ? 0 : kept[^1] + 1, frame => data.AsSpan(offset).StartsWith(frame));
                    Assert.True(next >= 0, $"shift {shift}: incomplete audio frame at {offset} of {data.Length}");
                    kept.Add(next);
                }
                Assert.Single(kept.Zip(kept.Skip(1)), pair => pair.Second != pair.First + 1);
                File.Delete(output);
            }
        }
        finally { File.Delete(source); File.Delete(output); }

        static unsafe List<byte[]> AudioFrames(string path, int pid)
        {
            using var input = TSCutter.FFmpeg.FormatContext.OpenInputUrl(path);
            input.LoadStreamInfo();
            var result = new List<byte[]>();
            foreach (var packet in input.ReadPackets().Where(packet => input.Streams[packet.StreamIndex].Id == pid))
            {
                AVPacket* raw = packet;
                result.Add(new ReadOnlySpan<byte>(raw->data, raw->size).ToArray());
            }
            return result;
        }
    }

    /// <summary>片段之前的音频 PES 丢包时，解复用器会借用后面的数据补足残缺的帧；完整保留的首个 PES 仍从帧头开始。</summary>
    [NativeMediaFact("frameaccurate")]
    public async Task LostAudioBeforeTheCutKeepsTheFirstFrame()
    {
        const int pid = 0x102;
        var source = Fixture("joiner-split-ac3.ts");
        var damaged = Temporary(".ts");
        var output = Temporary(".ts");
        try
        {
            var frames = FrameAccurateExportTests.Decode(source, out _, explode: false).Select(frame => frame.Pts).Order().ToList();
            var packets = File.ReadAllBytes(source).Chunk(188).ToList();
            var checkedCuts = 0;
            for (var shift = 0; shift < 12; shift++)
            {
                await Cut(source, shift);
                var first = AudioData(output, pid).AsSpan(0, 64).ToArray();
                // 片段首帧所在的 PES 之前，最近一个该 PID 的非首包。
                var audio = Enumerable.Range(0, packets.Count).Where(index => Pid(packets[index]) == pid).ToList();
                var start = audio.FindIndex(index => packets[index].AsSpan().IndexOf(first.AsSpan(0, 16)) >= 0);
                // 只看片段从 PES 的第一帧开始的情况。
                if (start <= 0 || (packets[audio[start]][1] & 0x40) == 0)
                    continue;
                checkedCuts++;
                var lost = audio[start - 1];
                File.WriteAllBytes(damaged, packets.Where((_, index) => index != lost).SelectMany(packet => packet).ToArray());

                await Cut(damaged, shift);

                Assert.Equal(first, AudioData(output, pid).AsSpan(0, first.Length).ToArray());
            }
            Assert.True(checkedCuts > 0);

            Task Cut(string path, int shift) => new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(output,
                [new(path, frames[20 + shift], frames[60 + shift], FrameAccurateExportTests.Settings(path))]));
        }
        finally { File.Delete(damaged); File.Delete(output); }

        static int Pid(byte[] packet) => (packet[1] & 0x1F) << 8 | packet[2];
    }

    private static byte[] AudioData(string path, int pid)
    {
        var result = new List<byte>();
        foreach (var packet in File.ReadAllBytes(path).Chunk(188))
        {
            if (((packet[1] & 0x1F) << 8 | packet[2]) != pid || (packet[3] & 0x10) == 0)
                continue;
            var start = 4 + ((packet[3] & 0x20) != 0 ? 1 + packet[4] : 0);
            if ((packet[1] & 0x40) != 0)
                start += 9 + packet[start + 8];
            result.AddRange(packet.AsSpan(start));
        }
        return [.. result];
    }

    /// <summary>
    /// 帧精确 TS 输出写入调用方的流（命令行直接送往封装器）与写入文件的字节完全相同：按传输包写出的单节目与多节目输出，
    /// 以及修正 DTS 时由复用器写出的输出。写入流时不创建输出文件。
    /// </summary>
    [NativeMediaFact("frameaccurate")]
    public async Task WritingToAStreamMatchesTheFileOutput()
    {
        var fixture = Fixture("h264.ts");
        var late = Temporary(".ts");
        var output = Temporary(".ts");
        try
        {
            WriteLateDtsSource(fixture, late);
            var twoPrograms = Fixture("two-programs.ts");
            foreach (var (source, frameSource, normalize) in new[]
                     {
                         (fixture, fixture, false), (twoPrograms, twoPrograms, false), (late, fixture, true)
                     })
            {
                var frames = FrameAccurateExportTests.DecodeFrames(frameSource);
                // 多节目素材只导出第一个节目（经节目过滤写出）。
                var settings = source == twoPrograms
                    ? new FrameAccurateExportSettings { Container = "ts", VideoIndex = 0, StreamIndices = [0, 1] }
                    : FrameAccurateExportTests.Settings(source);
                var count = frames.Count;
                var request = new FrameAccurateExportRequest(output,
                [
                    new(source, frames[count / 9], frames[count / 4], settings),
                    new(source, frames[count / 2], frames[count * 2 / 3], settings)
                ])
                {
                    NormalizeTimestamps = normalize
                };
                await new FrameAccurateExportService().ExportAsync(request);
                var written = await File.ReadAllBytesAsync(output);
                File.Delete(output);
                using var stream = new MemoryStream();
                await new FrameAccurateExportService().ExportAsync(request, transport: stream);
                Assert.True(stream.CanWrite);
                Assert.Equal(written, stream.ToArray());
                Assert.False(File.Exists(output));
            }
        }
        finally { File.Delete(late); File.Delete(output); }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task LateDtsNeedsConsentAndNormalizationKeepsTheChosenFrames()
    {
        var fixture = Fixture("h264.ts");
        var source = Temporary(".ts");
        var output = Temporary(".ts");
        try
        {
            WriteLateDtsSource(fixture, source);
            var frames = FrameAccurateExportTests.DecodeFrames(fixture);
            var settings = FrameAccurateExportTests.Settings(source);
            var request = new FrameAccurateExportRequest(output,
                [new(source, frames[40], frames[100], settings), new(source, frames[150], frames[230], settings)]);
            var probe = new FrameAccurateExportService();
            var normal = new FrameAccurateExportRequest(output,
            [
                new(fixture, frames[40], frames[100], settings),
                new(fixture, frames[45], frames[50], settings),
                new(fixture, frames[150], frames[230], settings)
            ]);
            Assert.False(await probe.NeedsTimestampNormalizationAsync(normal, default));
            Assert.True(await probe.NeedsTimestampNormalizationAsync(request, default));
            Assert.False(File.Exists(output));
            byte[] previous = [1, 2, 3];
            await File.WriteAllBytesAsync(output, previous);
            var error = await Assert.ThrowsAsync<FrameAccurateExportException>(() =>
                new FrameAccurateExportService().ExportAsync(request));
            Assert.Equal(FrameAccurateExportError.TimestampNormalizationRequired, error.Code);
            Assert.Equal(previous, await File.ReadAllBytesAsync(output));

            var check = new ExportTsCheckSession(output);
            await new FrameAccurateExportService().ExportAsync(request with { NormalizeTimestamps = true }, checkSession: check);
            check.Complete();
            var decoded = FrameAccurateExportTests.Decode(output, out var decodeErrors);
            Assert.Equal(0, decodeErrors);
            Assert.Equal(Enumerable.Range(40, 61).Concat(Enumerable.Range(150, 81)), decoded.Select(frame => frame.Number));
            Assert.Equal(TsExportCheckState.Completed, check.State);
            Assert.Equal(0, check.Result!.TotalErrorCount);

            File.Delete(source);
            WriteLateDtsSource(fixture, source, 180_000);
            var excessive = await Assert.ThrowsAsync<FrameAccurateExportException>(() =>
                probe.NeedsTimestampNormalizationAsync(request, default));
            Assert.Equal(FrameAccurateExportError.NonMonotonicTimestamp, excessive.Code);
            excessive = await Assert.ThrowsAsync<FrameAccurateExportException>(() =>
                new FrameAccurateExportService().ExportAsync(request with { NormalizeTimestamps = true }));
            Assert.Equal(FrameAccurateExportError.NonMonotonicTimestamp, excessive.Code);
        }
        finally { File.Delete(source); File.Delete(output); }
    }

    /// <summary>
    /// 修正 DTS 时由复用器写出 TS/M2TS：PCR 领先各轨道的 DTS，留出解码缓冲，没有包晚于自己的解码时间到达；
    /// 两段合并的画面完整解码。
    /// </summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts", "ts")]
    [InlineData("h264.m2ts", "m2ts")]
    public async Task MuxerOutputLeavesDecoderBuffer(string name, string container)
    {
        var fixture = Fixture(name);
        var source = Temporary("." + container);
        var output = Temporary("." + container);
        try
        {
            WriteLateDtsSource(fixture, source);
            var frames = FrameAccurateExportTests.DecodeFrames(fixture);
            var settings = FrameAccurateExportTests.Settings(source);
            settings.Container = container;
            await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(output,
                [new(source, frames[40], frames[100], settings), new(source, frames[150], frames[230], settings)],
                NormalizeTimestamps: true));

            // 0.7 秒的缓冲减去音频交织的偏差，至少保留 0.4 秒。
            var lead = MinimumPesLead(output);
            Assert.True(lead >= 36_000, $"minimum lead {lead / 90.0:F1} ms");
            var decoded = FrameAccurateExportTests.Decode(output, out var errors);
            Assert.Equal(0, errors);
            Assert.Equal(Enumerable.Range(40, 61).Concat(Enumerable.Range(150, 81)), decoded.Select(frame => frame.Number));
        }
        finally { File.Delete(source); File.Delete(output); }
    }

    /// <summary>
    /// 视频 PID 为 0x0100（复用器 m2ts 模式固定的 PMT PID）的 M2TS 源：按传输包写出时保留源 PID 与节目表，
    /// 去掉每包 4 字节前缀后与 188 字节源剪出的 TS 相同；修正 DTS 时由复用器写出，视频改用 0x1011，其余轨道沿用源 PID。
    /// </summary>
    [NativeMediaFact("frameaccurate")]
    public async Task M2tsSourceWithVideoOnTheMuxerPmtPid()
    {
        var fixture = Fixture("h264.ts");
        var source = Temporary(".m2ts");
        var late = Temporary(".m2ts");
        var output = Temporary(".m2ts");
        var reference = Temporary(".ts");
        try
        {
            await File.WriteAllBytesAsync(source,
                (await File.ReadAllBytesAsync(fixture)).Chunk(188).SelectMany(packet => new byte[4].Concat(packet)).ToArray());
            var (videoPid, audioPid, pmtPid) = Pids(fixture);
            Assert.Equal(0x0100, videoPid);
            var frames = FrameAccurateExportTests.DecodeFrames(fixture);
            FrameAccurateExportSegment[] Segments(string path) =>
            [
                new(path, frames[40], frames[100], FrameAccurateExportTests.Settings(path)),
                new(path, frames[150], frames[230], FrameAccurateExportTests.Settings(path))
            ];
            var expected = Enumerable.Range(40, 61).Concat(Enumerable.Range(150, 81));

            await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(output, Segments(source)));
            await new FrameAccurateExportService().ExportAsync(new FrameAccurateExportRequest(reference, Segments(fixture)));
            Assert.Equal((videoPid, audioPid, pmtPid), Pids(output));
            var m2ts = await File.ReadAllBytesAsync(output);
            Assert.Equal(0, m2ts.Length % 192);
            Assert.Equal(await File.ReadAllBytesAsync(reference),
                m2ts.Chunk(192).SelectMany(packet => packet.Skip(4)).ToArray());
            Assert.Equal(expected, FrameAccurateExportTests.Decode(output, out var errors).Select(frame => frame.Number));
            Assert.Equal(0, errors);
            File.Delete(output);

            WriteLateDtsSource(source, late);
            await new FrameAccurateExportService().ExportAsync(
                new FrameAccurateExportRequest(output, Segments(late), NormalizeTimestamps: true));
            Assert.Equal(0, new FileInfo(output).Length % 192);
            Assert.Equal((0x1011, audioPid, 0x0100), Pids(output));
            Assert.Equal(expected, FrameAccurateExportTests.Decode(output, out errors).Select(frame => frame.Number));
            Assert.Equal(0, errors);
        }
        finally
        {
            File.Delete(source); File.Delete(late); File.Delete(output); File.Delete(reference);
        }

        static (int Video, int Audio, int Pmt) Pids(string path)
        {
            using var input = FormatContext.OpenInputUrl(path);
            input.LoadStreamInfo();
            return (input.GetVideoStream().Id, input.GetAudioStream().Id, input.Programs.Single().PmtPid);
        }
    }

    /// <summary>每个 PES 的 DTS（没有时取 PTS）领先此前最近一个 PCR 的最小量（90 kHz）。</summary>
    internal static long MinimumPesLead(string path)
    {
        var size = TsPacketLayout.Detect(path).PacketSize;
        var data = File.ReadAllBytes(path);
        long lastPcr = -1;
        var leads = new List<long>();
        for (var offset = 0; offset + size <= data.Length; offset += size)
        {
            var packet = data.AsSpan(offset + size - 188, 188);
            if (TsTimestampFieldCodec.TryReadPcr(packet, out var pcr, out _, out _))
                lastPcr = pcr;
            var pid = (packet[1] & 0x1F) << 8 | packet[2];
            if (pid >= 0x20 && lastPcr >= 0 && TsTimestampFieldCodec.TryLocatePesTimestamps(packet, out var pts, out var dts))
                leads.Add(TsTimestampFieldCodec.ReadPesTimestamp(packet.Slice(dts >= 0 ? dts : pts, 5)) - lastPcr);
        }
        Assert.NotEmpty(leads);
        return leads.Min();
    }

    internal static unsafe void WriteLateDtsSource(string from, string to, long dtsOffset = 45_000)
    {
        using var input = FormatContext.OpenInputUrl(from);
        input.LoadStreamInfo();
        var video = input.GetVideoStream();
        var tables = new[] { 0, 0x11 }.Concat(input.Programs.Select(program => program.PmtPid));
        using var writer = new FrameAccurateTsOutput(from, to, TsPacketLayout.Detect(from), video.Id,
            [video.Id], tables, false, true, null);
        writer.BeginSegment(0, null, 0);
        foreach (var packet in input.ReadPackets())
        {
            if (packet.StreamIndex != video.Index)
                continue;
            AVPacket* raw = packet;
            writer.Demuxed(video.Id, raw->pos);
            // 写成显式 DTS，模拟整条视频解码时钟偏晚；压缩画面不变。
            writer.Video(TsVideoPiece.Encoded, raw->pos, new ReadOnlySpan<byte>(raw->data, raw->size),
                raw->pts, raw->dts + dtsOffset, (raw->flags & 1) != 0);
        }
        writer.EndSegment();
        writer.Complete();
    }

    private static Task Export(string source, string output, long start, long end, FrameAccurateExportService? service = null) =>
        (service ?? new FrameAccurateExportService()).ExportAsync(new FrameAccurateExportRequest(output,
            [new FrameAccurateExportSegment(source, start, end, FrameAccurateExportTests.Settings(source))]));

    /// <summary>检测事件的可比较摘要：类型、PID 与关键参数（CC 缺失包数、跳变量取 0.1 秒）。</summary>
    private static List<string> Signature(TsCheckResult result) => result.Events
        .Select(item => $"{item.Type}/{item.Pid}/" + item.Type switch
        {
            TsCheckEventType.ContinuityGap => item.MessageArguments[^1].ToString(),
            TsCheckEventType.PcrJump or TsCheckEventType.PtsJump =>
                Math.Round(Convert.ToDouble(item.MessageArguments[0]), 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => ""
        })
        .Order(StringComparer.Ordinal)
        .ToList();

    /// <summary>
    /// 复制素材并在视频 PID 上注入异常：约 45% 处置 TEI，约 52% 处的包重复一次，约 60% 处的包删去（CC 跳号）。
    /// 另外每隔 40 个视频包插入一个只有适配字段的填充包（不带负载、CC 不变，合规；广播素材中常见），
    /// 覆盖复制、改写、重编码与删去的各段。
    /// </summary>
    private static void Inject(string from, string to)
    {
        var data = File.ReadAllBytes(from);
        var packets = Enumerable.Range(0, data.Length / 188).Select(i => data.AsSpan(i * 188, 188).ToArray()).ToList();
        var videoPackets = 0;
        for (var i = 0; i < packets.Count; i++)
        {
            var p = packets[i];
            if ((((p[1] & 0x1F) << 8) | p[2]) != 256 || (p[3] & 0x10) == 0 || ++videoPackets % 40 != 0)
                continue;
            var stuffing = new byte[188];
            stuffing.AsSpan().Fill(0xFF);
            stuffing[0] = 0x47;
            stuffing[1] = 0x01;
            stuffing[2] = 0x00;
            stuffing[3] = (byte)(0x20 | (p[3] & 0x0F));
            stuffing[4] = 183;
            stuffing[5] = 0x00;
            packets.Insert(++i, stuffing);
        }
        int Find(double fraction)
        {
            for (var i = (int)(packets.Count * fraction); i < packets.Count; i++)
            {
                var p = packets[i];
                if ((((p[1] & 0x1F) << 8) | p[2]) == 256 && (p[1] & 0x40) == 0 && (p[3] & 0x30) == 0x10)
                    return i;
            }
            throw new InvalidOperationException("no video packet");
        }
        var error = Find(0.45);
        packets[error][1] |= 0x80;
        var duplicate = Find(0.52);
        packets.Insert(duplicate + 1, (byte[])packets[duplicate].Clone());
        packets.RemoveAt(Find(0.60));
        File.WriteAllBytes(to, packets.SelectMany(packet => packet).ToArray());
    }
}
