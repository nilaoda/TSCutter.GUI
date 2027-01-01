using System.Security.Cryptography;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

public sealed class JoinerExportServiceTests
{
    [NativeMediaTheory("frameaccurate", requiredFiles: new[] { "h264.ts", "joiner-mpeg2.ts" })]
    [InlineData("h264.ts", 30, "joiner-mpeg2.ts", 28, false)]
    [InlineData("joiner-mpeg2.ts", 28, "h264.ts", 30, true)]
    public async Task RepairOnlyEncodesTheShortVideoRange(string mainFile, int mainGop, string patchFile, int patchGop,
        bool patchFirst)
    {
        var source = Fixture(mainFile);
        var patch = Fixture(patchFile);
        var output = Temporary("ts");
        using var mainIndex = MediaClipIndex.Open(source);
        using var patchIndex = MediaClipIndex.Open(patch);
        var frames = FrameAccurateExportTests.Decode(source, out _);
        var insert = FrameAccurateExportTests.Decode(patch, out _);
        var first = new JoinerEntry(source, [Range(mainIndex, frames, mainGop, 3 * mainGop - 1)]);
        var second = new JoinerEntry(source, [Range(mainIndex, frames, 4 * mainGop, 6 * mainGop - 1)]);
        var repair = new JoinerEntry(patch, [Range(patchIndex, insert, 2 * patchGop, 3 * patchGop - 1)]);
        JoinerEntry[] entries = patchFirst ? [repair, first, second] : [first, repair, second];
        var inspection = await JoinerExportService.InspectAsync(entries, JoinerPrecision.KeyFrame, "ts");
        var notice = Assert.IsType<JoinerVideoPatchNotice>(Assert.Single(inspection.Notices));
        Assert.Equal(patchFirst ? 0 : 1, notice.EntryIndex);
        Assert.Equal(patchGop * 3003 / 90000.0, notice.DurationSeconds, 6);
        Assert.True(inspection.RequiresTranscode);
        try
        {
            await JoinerExportService.ExportAsync(output, entries, JoinerPrecision.KeyFrame, allowTranscode: true,
                approvedInspection: inspection);
            var numbers = Enumerable.Range(mainGop, 2 * mainGop).Concat(Enumerable.Range(4 * mainGop, 2 * mainGop)).ToList();
            var offset = patchFirst ? 0 : 2 * mainGop;
            numbers.InsertRange(offset, Enumerable.Range(2 * patchGop, patchGop));
            var decoded = FrameAccurateExportTests.Decode(output, out var errors);
            Assert.Equal(0, errors);
            Assert.Equal(numbers, decoded.Select(frame => frame.Number));
            Assert.All(decoded.Zip(decoded.Skip(1)), pair => Assert.Equal(3003, pair.Second.Pts - pair.First.Pts));

            using var original = FormatContext.OpenInputUrl(source);
            using var result = FormatContext.OpenInputUrl(output);
            original.LoadStreamInfo();
            result.LoadStreamInfo();
            Assert.Equal(original.GetVideoStream().Codecpar!.CodecId, notice.TargetCodec);
            Assert.Equal(notice.TargetCodec, result.GetVideoStream().Codecpar!.CodecId);
            var packets = ReadTransportPackets(original)[original.GetVideoStream().Id].ToArray();
            var actual = ReadTransportPackets(result);
            var video = actual[result.GetVideoStream().Id].ToList();
            Assert.All(video.Zip(video.Skip(1)), pair => Assert.True(pair.First.Dts < pair.Second.Dts));
            video.RemoveRange(offset, patchGop);
            var kept = packets.Skip(mainGop).Take(2 * mainGop).Concat(packets.Skip(4 * mainGop).Take(2 * mainGop));
            Assert.Equal(kept.Select(packet => packet.Payload), video.Select(packet => packet.Payload));
            using var patchInput = FormatContext.OpenInputUrl(patch);
            patchInput.LoadStreamInfo();
            var audio = actual[result.GetAudioStream().Id].ToArray();
            var sourceAudio = ReadTransportPackets(patchInput)[patchInput.GetAudioStream().Id];
            Assert.NotEmpty(audio);
            Assert.Contains(sourceAudio.First(packet => packet.Pts >= insert[2 * patchGop + 1].Pts).Payload,
                audio.Select(packet => packet.Payload));
            AssertPcrDoesNotGoBackwards(output, result.GetVideoStream().Id);
        }
        finally
        {
            File.Delete(output);
        }
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task JoinsFieldPairsSharingOnePesAtKeyframesWithoutEncoding(bool keyFrame)
    {
        // 一帧两个场同在一个 PES 的 TS：在 GOP 边界拼接时与两个场各占一个 PES 一样直接复制，不需要重新编码。
        var precision = keyFrame ? JoinerPrecision.KeyFrame : JoinerPrecision.FrameAccurate;
        var source = Fixture("field-pair-pes.ts");
        var output = Temporary("ts");
        using var index = MediaClipIndex.Open(source);
        var frames = FrameAccurateExportTests.Decode(source, out _);
        JoinerEntry[] entries = [new(source, [Range(index, frames, 25, 49)]), new(source, [Range(index, frames, 0, 24)])];
        try
        {
            var inspection = await JoinerExportService.InspectAsync(entries, precision, "ts");
            Assert.False(inspection.RequiresTranscode);
            Assert.Empty(inspection.Notices);
            await JoinerExportService.ExportAsync(output, entries, precision, allowTranscode: false, approvedInspection: inspection);
            Assert.Equal(Enumerable.Range(25, 25).Concat(Enumerable.Range(0, 25)), FrameAccurateExportTests.DecodeNumbers(output));
            FrameAccurateExportTests.Decode(output, out var errors);
            Assert.Equal(0, errors);
        }
        finally
        {
            File.Delete(output);
        }
    }

    /// <summary>每个音频 PES 的连续计数都从别的值重新开始的录像，拼接结果与计数连续的同一录像相同。</summary>
    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts", true)]
    [InlineData("h264.ts", false)]
    [InlineData("hevc-cra.ts", true)]
    [InlineData("hevc-cra.ts", false)]
    [InlineData("mpeg2.ts", true)]
    [InlineData("joiner-main.ts", true)]
    [InlineData("joiner-main.ts", false)]
    public async Task CounterRestartsDoNotChangeTheJoinedContent(string name, bool keyFrame)
    {
        var precision = keyFrame ? JoinerPrecision.KeyFrame : JoinerPrecision.FrameAccurate;
        var source = Fixture(name);
        var restarted = Temporary("ts");
        try
        {
            using (var input = FormatContext.OpenInputUrl(source))
            {
                input.LoadStreamInfo();
                RestartCounters(source, restarted, input.Streams
                    .Where(stream => stream.Codecpar!.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO).Select(stream => stream.Id).ToArray());
            }
            var expected = await JoinAsync(source);
            var actual = await JoinAsync(restarted);
            Assert.Equal(expected.Keys.Order(), actual.Keys.Order());
            foreach (var (pid, packets) in expected)
            {
                Assert.NotEmpty(packets);
                Assert.Equal(packets, actual[pid]);
            }
        }
        finally
        {
            File.Delete(restarted);
        }

        async Task<Dictionary<int, (long Pts, string Payload)[]>> JoinAsync(string path)
        {
            using var index = MediaClipIndex.Open(path);
            var frames = FrameAccurateExportTests.Decode(path, out _);
            var whole = new JoinerEntry(path, [new KeptRange(new KeptBoundary(0, long.MinValue, -1), null)]);
            JoinerEntry[] entries = [whole, new(path, [Range(index, frames, 30, 89)]), whole];
            var output = Temporary("ts");
            try
            {
                var inspection = await JoinerExportService.InspectAsync(entries, precision, "ts");
                await JoinerExportService.ExportAsync(output, entries, precision, allowTranscode: !keyFrame, approvedInspection: inspection);
                using var result = FormatContext.OpenInputUrl(output);
                result.LoadStreamInfo();
                return ReadTransportPackets(result).ToDictionary(item => item.Key,
                    item => item.Select(packet => (packet.Pts, packet.Payload)).ToArray());
            }
            finally
            {
                File.Delete(output);
            }
        }

        static void RestartCounters(string input, string output, int[] pids)
        {
            var bytes = File.ReadAllBytes(input);
            var counters = new Dictionary<int, int>();
            for (var offset = 0; offset + TsPacket.Size <= bytes.Length; offset += TsPacket.Size)
            {
                var info = TsPacketParser.Parse(bytes.AsSpan(offset, TsPacket.Size));
                if (!pids.Contains(info.Pid) || !info.HasPayload)
                    continue;
                var counter = counters[info.Pid] = (counters.GetValueOrDefault(info.Pid) + (info.PayloadStart ? 5 : 1)) & 15;
                bytes[offset + 3] = (byte)(bytes[offset + 3] & 0xF0 | counter);
            }
            File.WriteAllBytes(output, bytes);
        }
    }

    [NativeMediaFact("frameaccurate", requiredFiles: new[] { "h264.ts", "joiner-mpeg2.ts" })]
    public async Task VideoRepairUsesKeptDurationAndRequiresApproval()
    {
        var source = Fixture("h264.ts");
        var patch = Fixture("joiner-mpeg2.ts");
        using var mainIndex = MediaClipIndex.Open(source);
        using var patchIndex = MediaClipIndex.Open(patch);
        var frames = FrameAccurateExportTests.Decode(source, out _);
        var insert = FrameAccurateExportTests.Decode(patch, out _);
        var shortEntry = new JoinerEntry(patch, [Range(patchIndex, insert, 28, 55)]);
        var main = new JoinerEntry(source, [Range(mainIndex, frames, 30, 149)]);
        JoinerEntry[] entries = [shortEntry, main, shortEntry];
        var inspection = await JoinerExportService.InspectAsync(entries, JoinerPrecision.KeyFrame, "ts");
        var patches = inspection.Notices.OfType<JoinerVideoPatchNotice>().ToArray();
        Assert.Equal(new[] { 0, 2 }, patches.Select(item => item.EntryIndex));
        Assert.All(patches, item => Assert.Equal(AVCodecID.AV_CODEC_ID_H264, item.TargetCodec));
        var output = Temporary("ts");
        var denied = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            JoinerExportService.ExportAsync(output, entries, JoinerPrecision.KeyFrame, allowTranscode: false,
                approvedInspection: inspection));
        Assert.Equal(JoinerExportError.TranscodeRequired, JoinerExportFailure.From(denied)?.Code);
        Assert.False(File.Exists(output));
    }

    [NativeMediaTheory("frameaccurate", requiredFiles: new[]
    {
        "joiner-main.ts", "joiner-patch.ts", "joiner-main.mkv", "joiner-patch.mkv", "joiner-main.mp4", "joiner-patch.mp4"
    })]
    [InlineData("mp4", "main", "patch", AVCodecID.AV_CODEC_ID_AC3, 6)]
    [InlineData("ts", "main", "patch", AVCodecID.AV_CODEC_ID_AC3, 6)]
    [InlineData("mkv", "patch", "main", AVCodecID.AV_CODEC_ID_AAC, 2)]
    public async Task RepairsOnlyTheIncompatibleAudioSlot(string container, string main, string patch,
        AVCodecID codec, int channels)
    {
        var source = Fixture($"joiner-{main}.{container}");
        var insert = Fixture($"joiner-{patch}.{container}");
        var output = Temporary(container);
        using var index = MediaClipIndex.Open(source);
        using var patchIndex = MediaClipIndex.Open(insert);
        var frames = FrameAccurateExportTests.Decode(source, out _);
        var patchFrames = FrameAccurateExportTests.Decode(insert, out _);
        JoinerEntry[] entries =
        [
            new(insert, [Range(patchIndex, patchFrames, 30, 59)]),
            new(source, [Range(index, frames, 60, 179)])
        ];
        var inspection = await JoinerExportService.InspectAsync(entries, JoinerPrecision.KeyFrame, container);
        var notice = Assert.IsType<JoinerAudioPatchNotice>(Assert.Single(inspection.Notices));
        Assert.Equal((0, 2, codec), (notice.EntryIndex, notice.Target.Slot, notice.Target.Format.Codec));
        try
        {
            await JoinerExportService.ExportAsync(output, entries, JoinerPrecision.KeyFrame, allowTranscode: true,
                approvedInspection: inspection);
            using var original = FormatContext.OpenInputUrl(source);
            using var supplement = FormatContext.OpenInputUrl(insert);
            using var result = FormatContext.OpenInputUrl(output);
            original.LoadStreamInfo();
            supplement.LoadStreamInfo();
            result.LoadStreamInfo();
            Assert.Equal(codec, result.Streams[2].Codecpar!.CodecId);
            Assert.Equal(channels, result.Streams[2].Codecpar!.ChLayout.nb_channels);
            var copied = ReadTransportPackets(original, byIndex: true);
            var added = ReadTransportPackets(supplement, byIndex: true);
            var joined = ReadTransportPackets(result, byIndex: true);
            Assert.Equal(added[0].Skip(30).Take(30).Concat(copied[0].Skip(60).Take(120)).Select(p => p.Payload),
                joined[0].Select(p => p.Payload));
            Assert.Contains(added[1].ElementAt(55).Payload, joined[1].Select(p => p.Payload));
            Assert.Contains(copied[2].ElementAt(120).Payload, joined[2].Select(p => p.Payload));
            Assert.All(joined[2].Zip(joined[2].Skip(1)), pair => Assert.True(pair.First.Dts < pair.Second.Dts));
        }
        finally
        {
            File.Delete(output);
        }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task HevcKeyframeJoinEndsBeforeTheNextGroupsLeadingPictures()
    {
        var path = Fixture("hevc-hdr10.mp4");
        using var index = MediaClipIndex.Open(path);
        var frames = FrameAccurateExportTests.Decode(path, out _);
        var entry = new JoinerEntry(path, [Range(index, frames, 0, 74)], StreamIndices: [0]);
        JoinerEntry[] entries = [entry, entry];
        var inspection = await JoinerExportService.InspectAsync(entries, JoinerPrecision.KeyFrame, "mp4");
        Assert.False(inspection.RequiresTranscode);
        var output = Temporary("mp4");
        try
        {
            await JoinerExportService.ExportAsync(output, entries, JoinerPrecision.KeyFrame, false, approvedInspection: inspection);
            // 第 73、74 帧在第 75 帧之后才解码，随排他的关键包一起排除。
            var expected = Enumerable.Range(0, 73);
            Assert.Equal(expected.Concat(expected), FrameAccurateExportTests.DecodeNumbers(output));
            FrameAccurateExportTests.AssertFirstFrameHdr(output, AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084, true);
        }
        finally { File.Delete(output); }
    }

    /// <summary>
    /// 关键帧拼接中重新编码的片段，保留出点关键帧之后、显示更早的前导画面，但不超过选定的出点；复制的片段仍在它们之前结束。
    /// 素材的关键帧在第 25、50、75 帧。
    /// </summary>
    [NativeMediaTheory("frameaccurate", requiredFiles: new[] { "joiner-hdr10-header.mp4" })]
    [InlineData("open-gop-flat.ts", "open-gop.ts", 75, 74, 72)]
    [InlineData("open-gop-flat.ts", "open-gop.ts", 73, 73, 72)]
    [InlineData("open-gop-flat.ts", "open-gop.ts", 72, 72, 72)]
    [InlineData("joiner-hdr10-header.mp4", "hevc-hdr10.mp4", 75, 74, 72)]
    [InlineData("joiner-hdr10-header.mp4", "hevc-hdr10.mp4", 73, 73, 72)]
    [InlineData("joiner-hdr10-header.mp4", "hevc-hdr10.mp4", 72, 72, 72)]
    public async Task RepairedKeyframeRangesKeepTheLeadingPicturesAtTheirEnd(string main, string patch, int end, int last, int copiedLast)
    {
        var container = Path.GetExtension(main)[1..];
        JoinerEntry Entry(string name, int from, int to)
        {
            using var index = MediaClipIndex.Open(Fixture(name));
            return new(Fixture(name), [Range(index, FrameAccurateExportTests.Decode(Fixture(name), out _), from, to)],
                StreamIndices: container == "ts" ? null : [0]);
        }
        async Task<List<int>> Join(params JoinerEntry[] entries)
        {
            var output = Temporary(container);
            try
            {
                var inspection = await JoinerExportService.InspectAsync(entries, JoinerPrecision.KeyFrame, container);
                Assert.Equal(entries[0].SourcePath != entries[1].SourcePath, inspection.RequiresTranscode);
                await JoinerExportService.ExportAsync(output, entries, JoinerPrecision.KeyFrame, true, approvedInspection: inspection);
                return FrameAccurateExportTests.DecodeNumbers(output).ToList();
            }
            finally { File.Delete(output); }
        }
        var repaired = await Join(Entry(main, 0, 74), Entry(patch, 25, end));
        Assert.Equal(Enumerable.Range(25, last - 24), repaired.TakeLast(last - 24));
        Assert.True(repaired.Count >= last - 24 + 70);
        var copied = await Join(Entry(patch, 0, end), Entry(patch, 25, end));
        Assert.Equal(copiedLast, copied[^1]);
    }

    [NativeMediaFact("frameaccurate", requiredFiles: new[] { "joiner-hdr10-header.mp4" })]
    public async Task Hdr10RepairPreservesConfigurationSeiOnCopiedFrames()
    {
        var main = Fixture("joiner-hdr10-header.mp4");
        var patch = Fixture("hevc-hdr10.mp4");
        using var mainIndex = MediaClipIndex.Open(main);
        using var patchIndex = MediaClipIndex.Open(patch);
        JoinerEntry[] entries =
        [
            new(main, [Range(mainIndex, FrameAccurateExportTests.Decode(main, out _), 0, 74)], StreamIndices: [0]),
            new(patch, [Range(patchIndex, FrameAccurateExportTests.Decode(patch, out _), 8, 18)], StreamIndices: [0])
        ];
        var inspection = await JoinerExportService.InspectAsync(entries, JoinerPrecision.FrameAccurate, "mp4");
        Assert.Equal(1, Assert.IsType<JoinerVideoPatchNotice>(Assert.Single(inspection.Notices)).EntryIndex);
        var output = Temporary("mp4");
        try
        {
            await JoinerExportService.ExportAsync(output, entries, JoinerPrecision.FrameAccurate, true, approvedInspection: inspection);
            Assert.Equal(Enumerable.Range(0, 75).Concat(Enumerable.Range(8, 11)), FrameAccurateExportTests.DecodeNumbers(output));
            FrameAccurateExportTests.AssertFirstFrameHdr(output, AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084, true);
        }
        finally { File.Delete(output); }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task VideoRepairRejectsDifferentPictureFormatsBeforeWriting()
    {
        var range = new KeptRange(new(0, long.MinValue, -1), null);
        JoinerEntry[] entries = [new(Fixture("h264.ts"), [range]), new(Fixture("mpeg2.ts"), [range])];
        var output = Temporary("ts");
        var error = await Assert.ThrowsAsync<NotSupportedException>(() =>
            JoinerExportService.ExportAsync(output, entries, JoinerPrecision.FrameAccurate, allowTranscode: true));
        Assert.Equal(JoinerExportError.NoSafeConversion, JoinerExportFailure.From(error)?.Code);
        Assert.False(File.Exists(output));
    }

    /// <summary>MPEG-2 软下拉 TS 拼接：切点附近重新编码的画面与复制区都保留重复标记和场序，混编来源的隔行画面也不变。</summary>
    [NativeMediaFact("frameaccurate")]
    public async Task NativeTransportJoinKeepsMpeg2SoftPulldown()
    {
        const int firstStart = 41, firstEnd = 122, secondStart = 67, secondEnd = 190;
        var first = Fixture("mpeg2-pulldown.ts");
        var second = Fixture("mpeg2-pulldown-mixed.ts");
        var output = Temporary("ts");
        using var firstIndex = MediaClipIndex.Open(first);
        using var secondIndex = MediaClipIndex.Open(second);
        JoinerEntry[] entries =
        [
            new(first, [Range(firstIndex, FrameAccurateExportTests.Decode(first, out _), firstStart, firstEnd)]),
            new(second, [Range(secondIndex, FrameAccurateExportTests.Decode(second, out _), secondStart, secondEnd)])
        ];
        try
        {
            var inspection = await JoinerExportService.InspectAsync(entries, JoinerPrecision.FrameAccurate, "ts");
            await JoinerExportService.ExportAsync(output, entries, JoinerPrecision.FrameAccurate, allowTranscode: true,
                approvedInspection: inspection);
            const int firstCount = firstEnd - firstStart + 1, secondCount = secondEnd - secondStart + 1;
            Assert.Equal(Enumerable.Range(firstStart, firstCount).Concat(Enumerable.Range(secondStart, secondCount)),
                FrameAccurateExportTests.DecodeNumbers(output));
            Assert.Equal(FrameAccurateExportTests.Repeats(first).GetRange(firstStart, firstCount)
                    .Concat(FrameAccurateExportTests.Repeats(second).GetRange(secondStart, secondCount)).Select(frame => frame.Flags),
                FrameAccurateExportTests.Repeats(output).Select(frame => frame.Flags));
        }
        finally { File.Delete(output); }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task NativeTransportJoinsExactBoundariesAndCopySpans()
    {
        const int firstStart = 40, firstEnd = 175, secondStart = 235, secondEnd = 317;
        const int firstCount = firstEnd - firstStart + 1;
        const long videoFrameTicks = 3_003, audioFrameTicks = 1_920;
        var source = Fixture("h264.ts");
        var second = Temporary("ts");
        var output = Temporary("ts");
        try
        {
            await WriteRemappedSourceAsync(source, second);
            var frames = FrameAccurateExportTests.Decode(source, out _);
            var secondFrames = FrameAccurateExportTests.Decode(second, out _);
            Assert.NotEqual(frames[0].Pts, secondFrames[0].Pts);
            using var firstIndex = MediaClipIndex.Open(source);
            using var secondIndex = MediaClipIndex.Open(second);
            JoinerEntry[] entries =
            [
                new(source, [Range(firstIndex, frames, firstStart, firstEnd)]),
                new(second, [Range(secondIndex, secondFrames, secondStart, secondEnd)])
            ];
            var inspection = await JoinerExportService.InspectAsync(entries, JoinerPrecision.FrameAccurate, "ts");
            Assert.True(inspection.RequiresTranscode);
            Assert.NotEmpty(inspection.Notices);
            Assert.All(inspection.Notices, notice => Assert.IsType<JoinerTransportBoundaryNotice>(notice));
            var denied = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                JoinerExportService.ExportAsync(output, entries, JoinerPrecision.FrameAccurate, allowTranscode: false,
                    approvedInspection: inspection));
            Assert.Equal(JoinerExportError.TranscodeRequired, JoinerExportFailure.From(denied)?.Code);
            Assert.False(File.Exists(output));
            await JoinerExportService.ExportAsync(output, entries, JoinerPrecision.FrameAccurate, allowTranscode: true,
                approvedInspection: inspection);

            var decoded = FrameAccurateExportTests.Decode(output, out var errors);
            Assert.Equal(0, errors);
            var expected = frames.Skip(firstStart).Take(firstCount).Concat(frames.Skip(secondStart).Take(secondEnd - secondStart + 1));
            Assert.Equal(expected.Select(frame => frame.Number), decoded.Select(frame => frame.Number));
            for (var i = 1; i < decoded.Count; i++)
            {
                var interval = decoded[i].Pts - decoded[i - 1].Pts;
                // 为避免音频重叠，只有跨源接缝处的视频帧间隔可以延长，最多延长一个 AAC 访问单元（AU）的时长。
                if (i == firstCount)
                    Assert.InRange(interval, videoFrameTicks, videoFrameTicks + audioFrameTicks);
                else
                    Assert.Equal(videoFrameTicks, interval);
            }

            using var original = FormatContext.OpenInputUrl(source);
            original.LoadStreamInfo();
            using var result = FormatContext.OpenInputUrl(output);
            result.LoadStreamInfo();
            var originalProgram = Assert.Single(original.Programs);
            var resultProgram = Assert.Single(result.Programs);
            Assert.Equal((originalProgram.Id, originalProgram.PmtPid, original.GetVideoStream().Id, original.GetAudioStream().Id),
                (resultProgram.Id, resultProgram.PmtPid, result.GetVideoStream().Id, result.GetAudioStream().Id));

            var resultPackets = ReadTransportPackets(result);
            var videoDts = resultPackets[result.GetVideoStream().Id].Select(packet => packet.Dts).ToArray();
            var audio = resultPackets[result.GetAudioStream().Id].ToArray();
            Assert.Equal(decoded.Count, videoDts.Length);
            Assert.DoesNotContain(long.MinValue, videoDts);
            Assert.All(videoDts.Zip(videoDts.Skip(1)), pair => Assert.True(pair.First < pair.Second));

            // 原生裁切只按起始 PTS 筛选一次音频 AU。即使末尾的 AU 跨过出点，也要完整保留，段内不能出现音频断档或重叠。
            var sourceAudio = ReadTransportPackets(original)[original.GetAudioStream().Id];
            var firstAudio = sourceAudio.Where(packet => packet.Pts >= frames[firstStart].Pts && packet.Pts < frames[firstEnd + 1].Pts).ToArray();
            var secondAudio = sourceAudio.Where(packet => packet.Pts >= frames[secondStart].Pts && packet.Pts < frames[secondEnd + 1].Pts);
            Assert.Equal(firstAudio.Concat(secondAudio).Select(packet => packet.Payload), audio.Select(packet => packet.Payload));
            Assert.All(audio, packet => Assert.Equal(audioFrameTicks, packet.Duration));
            for (var i = 1; i < audio.Length; i++)
            {
                var gap = audio[i].Pts - (audio[i - 1].Pts + audio[i - 1].Duration);
                if (i == firstAudio.Length)
                    Assert.InRange(gap, 0L, audioFrameTicks);
                else
                    Assert.Equal(0L, gap);
            }
            AssertPcrDoesNotGoBackwards(output, result.GetVideoStream().Id);
        }
        finally
        {
            File.Delete(second);
            File.Delete(output);
        }
    }

    [NativeMediaFact("frameaccurate", requiredFiles: new[] { "joiner-dvb-a.ts", "joiner-dvb-b.ts" })]
    public async Task NativeKeyframeTransportHandsOffDvbAc3AndAac()
    {
        const int firstVideoPid = 0x100, secondVideoPid = 0x300, framesPerGop = 40;
        const long videoFrameTicks = 3_600;
        var firstPath = Fixture("joiner-dvb-a.ts");
        var secondPath = Fixture("joiner-dvb-b.ts");
        var output = Temporary("ts");
        var first = MiddleGop(firstPath, program: 1, videoPid: firstVideoPid);
        var second = MiddleGop(secondPath, program: 7, videoPid: secondVideoPid);
        JoinerEntry[] entries = [first.Entry, second.Entry];
        try
        {
            var inspection = await JoinerExportService.InspectAsync(entries, JoinerPrecision.KeyFrame, "ts");
            Assert.False(inspection.RequiresTranscode);
            Assert.Empty(inspection.Notices);
            await JoinerExportService.ExportAsync(output, entries, JoinerPrecision.KeyFrame, allowTranscode: false,
                approvedInspection: inspection);

            using var firstInput = FormatContext.OpenInputUrl(firstPath);
            firstInput.LoadStreamInfo();
            using var secondInput = FormatContext.OpenInputUrl(secondPath);
            secondInput.LoadStreamInfo();
            using var joined = FormatContext.OpenInputUrl(output);
            joined.LoadStreamInfo();
            var program = Assert.Single(joined.Programs);
            Assert.Equal((1, 0x1000), (program.Id, program.PmtPid));
            var tracks = new[]
            {
                (OutputPid: firstVideoPid, SecondPid: secondVideoPid, Codec: AVCodecID.AV_CODEC_ID_H264, Count: framesPerGop),
                (OutputPid: 0x101, SecondPid: 0x301, Codec: AVCodecID.AV_CODEC_ID_AC3, Count: 50),
                (OutputPid: 0x102, SecondPid: 0x302, Codec: AVCodecID.AV_CODEC_ID_AAC, Count: 75)
            };
            Assert.Equal(tracks.Select(track => (track.OutputPid, (AVCodecID?)track.Codec)),
                joined.Streams.OrderBy(stream => stream.Id).Select(stream => (stream.Id, stream.Codecpar?.CodecId)));

            var firstPackets = ReadTransportPackets(firstInput);
            var secondPackets = ReadTransportPackets(secondInput);
            var joinedPackets = ReadTransportPackets(joined);
            var video = joinedPackets[firstVideoPid].ToArray();
            Assert.Equal(2 * framesPerGop, video.Length);
            var firstShift = video[0].Pts - first.StartPts;
            var secondShift = video[framesPerGop].Pts - second.StartPts;
            Assert.NotEqual(firstShift, secondShift);
            var secondKeyframe = secondPackets[secondVideoPid].Single(packet => packet.Pts == second.StartPts);
            var receiver = File.ReadAllBytes(secondPath);
            var result = File.ReadAllBytes(output);
            foreach (var track in tracks)
            {
                var left = firstPackets[track.OutputPid].Where(packet => packet.Pts >= first.StartPts && packet.Pts < first.EndPts).ToArray();
                var right = secondPackets[track.SecondPid].Where(packet => packet.Pts >= second.StartPts && packet.Pts < second.EndPts).ToArray();
                var actual = joinedPackets[track.OutputPid].ToArray();
                Assert.Equal(track.Count, left.Length);
                Assert.Equal(track.Count, right.Length);
                // 按完整 AU（含有效载荷、时长）比对；同一来源的画面与两轨音频必须使用同一个时钟偏移。
                Assert.Equal(left.Select(packet => (packet.Pts + firstShift, packet.Dts + firstShift, packet.Duration, packet.Payload))
                        .Concat(right.Select(packet => (packet.Pts + secondShift, packet.Dts + secondShift, packet.Duration, packet.Payload))),
                    actual.Select(packet => (packet.Pts, packet.Dts, packet.Duration, packet.Payload)));
                if (track.OutputPid != firstVideoPid)
                    AssertAudioInReceivingNullSlots(receiver, result, secondKeyframe.Position, video[framesPerGop].Position,
                        track.SecondPid, track.OutputPid, actual[left.Length].Position);
            }

            var frames = FrameAccurateExportTests.Decode(output, out var errors);
            Assert.Equal(0, errors);
            Assert.Equal(Enumerable.Range(0, 2 * framesPerGop).Select(i => video[0].Pts + i * videoFrameTicks),
                frames.Select(frame => frame.Pts));
            AssertPcrDoesNotGoBackwards(output, firstVideoPid);
        }
        finally { File.Delete(output); }

        static (JoinerEntry Entry, long StartPts, long EndPts) MiddleGop(string path, int program, int videoPid)
        {
            using var index = MediaClipIndex.OpenForJoiner(path, new(0, videoPid, program), default);
            var initial = index.KeyFrameAtOrBefore(index.OriginPts);
            var start = index.KeyFrameAfter(initial.Pts)!.Value;
            var end = index.KeyFrameAfter(start.Pts)!.Value;
            var last = index.FrameAtOrBefore(end.Pts - 1)!.Value;
            var entry = new JoinerEntry(path,
                [new(new(index.Seconds(start.Pts), start.Pts, start.Position), new(index.Seconds(last.Pts), last.Pts, last.Position))],
                ProgramId: program, VideoPid: videoPid);
            return (entry, index.Pts90k(start.Pts), index.Pts90k(end.Pts));
        }
    }

    [NativeMediaFact("frameaccurate", requiredFiles: new[] { "h264.ts" })]
    public async Task KeyframeJoinReinterleavesAacWhenVideoCarriesTheOnlyPcr()
    {
        var source = Fixture("h264.ts");
        var output = Temporary("ts");
        var frames = FrameAccurateExportTests.Decode(source, out _);
        using var index = MediaClipIndex.Open(source);
        JoinerEntry[] entries =
        [
            new(source, [Range(index, frames, 36, 159)]),
            new(source, [Range(index, frames, 183, 309)])
        ];
        var inspection = await JoinerExportService.InspectAsync(entries, JoinerPrecision.KeyFrame, "ts");
        Assert.True(inspection.Reinterleave);
        Assert.False(inspection.RequiresTranscode);
        try
        {
            using var stop = new CancellationTokenSource();
            var cancel = new ExportProgress(percent =>
            {
                Assert.True(percent < 100);
                stop.Cancel();
            });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => JoinerExportService.ExportAsync(output,
                entries, JoinerPrecision.KeyFrame, allowTranscode: false, cancel, stop.Token, approvedInspection: inspection));
            Assert.False(File.Exists(output));

            var previous = 0.0;
            var progress = new ExportProgress(percent =>
            {
                Assert.True(percent > previous);
                Assert.Equal(percent == 100, File.Exists(output));
                previous = percent;
            });
            await JoinerExportService.ExportAsync(output, entries, JoinerPrecision.KeyFrame, allowTranscode: false,
                progress, approvedInspection: inspection);
            Assert.Equal(100, previous);
            var decoded = FrameAccurateExportTests.Decode(output, out var errors);
            Assert.Equal(0, errors);
            var expected = frames.Skip(60).Take(90).Concat(frames.Skip(210).Take(90));
            Assert.Equal(expected.Select(frame => frame.Number), decoded.Select(frame => frame.Number));
            using var result = FormatContext.OpenInputUrl(output);
            result.LoadStreamInfo();
            var audio = ReadTransportPackets(result)[result.GetAudioStream().Id].ToArray();
            Assert.NotEmpty(audio);
            Assert.All(audio.Zip(audio.Skip(1)), pair =>
                Assert.InRange(pair.Second.Pts - pair.First.Pts, pair.First.Duration, pair.First.Duration * 2));
            AssertPcrDoesNotGoBackwards(output, result.GetVideoStream().Id);
        }
        finally { File.Delete(output); }
    }

    [NativeMediaFact("frameaccurate", requiredFiles: new[] { "h264.m2ts" })]
    public async Task SmartTransportInspectionRejectsNonstandardPackets()
    {
        var source = Fixture("h264.m2ts");
        var frames = FrameAccurateExportTests.Decode(source, out _);
        using var index = MediaClipIndex.Open(source);
        JoinerEntry[] entries =
        [
            new(source, [Range(index, frames, 40, 175)]),
            new(source, [Range(index, frames, 235, 317)])
        ];

        var error = await Assert.ThrowsAsync<NotSupportedException>(() =>
            JoinerExportService.InspectAsync(entries, JoinerPrecision.FrameAccurate, "ts"));
        Assert.True(TsPacketLayoutErrors.TryGet(error, out var layout));
        Assert.Equal(new TsPacketLayoutError(TsPacketLayoutSupport.StandardOnly, 192), layout);
    }

    [NativeMediaFact("frameaccurate")]
    public async Task UnsafeTransportClockDoesNotReplaceApprovedOutput()
    {
        var source = Fixture("h264.ts");
        var second = Temporary("ts");
        var output = Temporary("ts");
        byte[] previousOutput = [0x54, 0x53];
        try
        {
            await WriteRemappedSourceAsync(source, second, extraPcrShift: -2 * 90_000);
            await File.WriteAllBytesAsync(output, previousOutput);
            var frames = FrameAccurateExportTests.Decode(source, out _);
            var secondFrames = FrameAccurateExportTests.Decode(second, out _);
            using var firstIndex = MediaClipIndex.Open(source);
            using var secondIndex = MediaClipIndex.Open(second);
            JoinerEntry[] entries =
            [
                new(source, [Range(firstIndex, frames, 40, 175)]),
                new(second, [Range(secondIndex, secondFrames, 235, 317)])
            ];

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => JoinerExportService.ExportAsync(output,
                entries, JoinerPrecision.FrameAccurate, allowTranscode: true, overwriteApproved: true));
            var failure = Assert.IsType<TsJoinFailure>(TsJoinFailure.From(error));
            Assert.Equal(TsJoinError.PcrPhase, failure.Code);
            Assert.Equal(second, failure.SourcePath);
            Assert.Equal(previousOutput, await File.ReadAllBytesAsync(output));
        }
        finally
        {
            File.Delete(second);
            File.Delete(output);
        }
    }

    [NativeMediaTheory("frameaccurate", requiredFiles: new[] { "h264.ts", "hevc-idr.ts" })]
    [InlineData("h264.ts", AVCodecID.AV_CODEC_ID_H264)]
    [InlineData("hevc-idr.ts", AVCodecID.AV_CODEC_ID_HEVC)]
    public async Task SharedVideoProofComparesActualRewrittenSeams(string fixture, AVCodecID codec)
    {
        var source = Fixture(fixture);
        using var input = FormatContext.OpenInputUrl(source);
        input.LoadStreamInfo();
        var program = Assert.Single(input.Programs);
        var video = input.GetVideoStream();
        var audioPids = input.Streams.Where(stream => stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO)
            .Select(stream => stream.Id).ToArray();
        using var index = MediaClipIndex.OpenForJoiner(source, new(video.Index, video.Id, program.Id), default);
        var initial = index.KeyFrameAtOrBefore(index.OriginPts);
        var first = index.KeyFrameAfter(initial.Pts)!.Value;
        var second = index.KeyFrameAfter(first.Pts)!.Value;
        var end = index.KeyFrameAfter(second.Pts)!.Value;
        // 交换相邻两个 GOP 的顺序，使第二段必须校正时间戳。
        // 逐段解码源文件作对照时，从前一个 GOP 开始，并核实该位置生效的 PAT 和 PMT。
        JoinerVideoSlice[] slices = [Slice(0, second, end, first), Slice(1, first, second, initial)];
        var proof = new JoinerVideoVerification([new(codec, slices)], program.Id, video.Id);
        var prepared = await new TsJoinService(MediaFileAccessHost.Current).PrepareAsync(
            slices.Select(slice => slice.Span).ToArray(), default, observeVideo: proof.ObserveVideoPacket);
        Assert.NotEmpty(Assert.Single(await proof.VerifyAsync(prepared, default)));

        // 接缝两侧的 GOP 都能独立解码，无需兼容处理。
        var entries = slices.Select(slice => new JoinerEntry(source,
            [new(new(index.Seconds(slice.StartPts90k), slice.StartPts90k, slice.StartPosition),
                new(index.Seconds(slice.ExpectedPts90k[^1]), slice.ExpectedPts90k[^1], -1))],
            ProgramId: program.Id, ExcludedStreamPids: audioPids, VideoPid: video.Id)).ToArray();
        var inspection = await JoinerExportService.InspectAsync(entries, JoinerPrecision.KeyFrame, "ts");
        Assert.Empty(inspection.Notices);
        Assert.False(inspection.RequiresTranscode);

        JoinerVideoSlice Slice(int ordinal, ClipFrame start, ClipFrame exclusiveEnd, ClipFrame referenceStart)
        {
            Assert.True(index.IsTransportJoinBoundary(start, forward: true));
            Assert.True(index.IsTransportJoinBoundary(exclusiveEnd, forward: false));
            var expected = new List<long>();
            for (ClipFrame? current = start; current is { } frame && frame.Pts < exclusiveEnd.Pts;
                current = index.FrameAtOrAfter(frame.Pts + 1))
                expected.Add(index.Pts90k(frame.Pts));
            var endPts = index.Pts90k(exclusiveEnd.Pts);
            var span = new TsJoinSpan(source, start.Position, exclusiveEnd.Position, program.Id, video.Id, [video.Id],
                VideoLastFrameDuration90k: endPts - expected[^1]);
            return new(ordinal, span, start.Position, exclusiveEnd.Position, index.Pts90k(start.Pts), endPts,
                referenceStart.Position, exclusiveEnd.Position, expected);
        }
    }

    [Fact]
    public void TransportJoinDecisionKeepsTheFirstConfigurationAndRequiresAClosedSeam()
    {
        var continuity = new TransportJoinContinuity(default, CanEndPreviousRange: true,
            VerificationPictures: 64, Signature: (17, "cleanup"));
        var gop = new TransportGopBoundary("first sequence", 90_000, Continuity: continuity);
        var first = new ClipFrame(gop.FirstDisplayPts, TsPacket.Size, true, default) { TransportGop = gop };
        string? configuration = null;
        Assert.Equal(default, MediaClipIndex.AssessTransportJoin(first, ref configuration));
        Assert.Equal(gop.Configuration, configuration);

        var other = first with { TransportGop = gop with { Configuration = "different sequence" } };
        // 即使接缝两侧的配置相同，也必须与首段直接复制时的配置一致。
        Assert.Equal(JoinerExportError.TransportConfiguration,
            MediaClipIndex.AssessTransportJoin(other, ref configuration, (other, true)).Refusal?.Code);
        Assert.Equal(JoinerExportError.UnsafeAvs2Splice,
            MediaClipIndex.AssessTransportJoin(first, ref configuration, (null, true)).Refusal?.Code);
        var openEnd = WithContinuity(continuity with { CanEndPreviousRange = false });
        Assert.Equal(JoinerExportError.UnsafeAvs2Splice,
            MediaClipIndex.AssessTransportJoin(first, ref configuration, (openEnd, true)).Refusal?.Code);

        Assert.Equal(default, MediaClipIndex.AssessTransportJoin(first, ref configuration, (first, false)));
        var differentOrder = WithContinuity(continuity with { Signature = (18, "cleanup") });
        Assert.Equal(new TransportJoinDecision(64), MediaClipIndex.AssessTransportJoin(differentOrder, ref configuration, (first, true)));
        Assert.Equal(JoinerExportError.UnsafeAvs2Splice,
            MediaClipIndex.AssessTransportJoin(differentOrder, ref configuration, (first, false)).Refusal?.Code);

        // 两侧的签名都缺失时，不能认定 GOP 匹配，仍需解码后比较画面。
        var verify = WithContinuity(continuity with { Signature = null, VerificationPictures = 1 });
        Assert.Equal(new TransportJoinDecision(1), MediaClipIndex.AssessTransportJoin(verify, ref configuration, (verify, true)));
        Assert.Equal(JoinerExportError.VideoVerificationUnavailable,
            MediaClipIndex.AssessTransportJoin(verify, ref configuration, (verify, false)).Refusal?.Code);

        ClipFrame WithContinuity(TransportJoinContinuity value) => first with { TransportGop = gop with { Continuity = value } };
    }

    [NativeMediaFact("frameaccurate", requiredFiles: new[] { "joiner-dvb-a.ts", "joiner-split-ac3.ts" })]
    public async Task SmartJoinKeepsWholeAc3FramesAcrossPesBoundaries()
    {
        const int ac3Pid = 0x101;
        const long audioFrameTicks = 2_880; // 48 kHz，每帧 1536 个采样。
        var split = Fixture("joiner-split-ac3.ts");
        var output = Temporary("ts");
        // 25 fps，每段保留 20 帧视频和 25 帧音频，两段首个 AC-3 帧都跨 PES。
        JoinerEntry[] entries = [Entry(0.80, 1.56), Entry(2.72, 3.48)];
        try
        {
            await JoinerExportService.ExportAsync(output, entries, JoinerPrecision.FrameAccurate, allowTranscode: true);

            using var input = FormatContext.OpenInputUrl(Fixture("joiner-dvb-a.ts"));
            input.LoadStreamInfo();
            var source = ReadTransportPackets(input);
            var origin = source[input.GetVideoStream().Id].Min(packet => packet.Pts);
            var expected = entries.SelectMany(entry =>
            {
                var start = origin + (long)Math.Round(entry.Ranges[0].Start.Time * 90_000);
                return source[ac3Pid].Where(packet => packet.Pts >= start).Take(25);
            });
            using var joined = FormatContext.OpenInputUrl(output);
            joined.LoadStreamInfo();
            var actual = ReadTransportPackets(joined)[ac3Pid].ToArray();
            Assert.Equal(50, actual.Length);
            Assert.Equal(expected.Select(packet => packet.Payload), actual.Select(packet => packet.Payload));
            Assert.All(actual.Zip(actual.Skip(1)), pair => Assert.Equal(audioFrameTicks, pair.Second.Pts - pair.First.Pts));
        }
        finally { File.Delete(output); }

        JoinerEntry Entry(double start, double end) => new(split,
            [new(new(start, long.MinValue, -1), new(end, long.MinValue, -1))]);
    }

    [Fact]
    public async Task OverwriteApprovalDoesNotApplyToAReplacementFile()
    {
        var output = Temporary("ts");
        var original = Temporary("ts");
        try
        {
            await File.WriteAllBytesAsync(output, [1]);
            using var approved = JoinerExportService.CaptureApprovedTarget(output, overwriteApproved: true);
            Assert.NotNull(approved);
            File.Move(output, original);
            await File.WriteAllBytesAsync(output, [2]);

            var error = await Assert.ThrowsAsync<IOException>(() => JoinerExportService.ExportAsync(output, [],
                JoinerPrecision.KeyFrame, allowTranscode: false, approvedTarget: approved));
            Assert.Equal(JoinerExportError.OutputChanged, JoinerExportFailure.From(error)?.Code);
            Assert.Equal(new byte[] { 2 }, await File.ReadAllBytesAsync(output));
        }
        finally
        {
            File.Delete(output);
            File.Delete(original);
        }
    }

    [Fact]
    public async Task OverwriteApprovalExpiresAfterInPlaceEditOfSameLength()
    {
        var output = Temporary("ts");
        try
        {
            await File.WriteAllBytesAsync(output, [1]);
            File.SetLastWriteTimeUtc(output, DateTime.UtcNow.AddMinutes(-5));
            using var approved = JoinerExportService.CaptureApprovedTarget(output, overwriteApproved: true);
            Assert.NotNull(approved);
            Assert.True(approved.Matches(output));
            await File.WriteAllBytesAsync(output, [2]);

            var error = await Assert.ThrowsAsync<IOException>(() => JoinerExportService.ExportAsync(output, [],
                JoinerPrecision.KeyFrame, allowTranscode: false, approvedTarget: approved));
            Assert.Equal(JoinerExportError.OutputChanged, JoinerExportFailure.From(error)?.Code);
            Assert.Equal(new byte[] { 2 }, await File.ReadAllBytesAsync(output));
        }
        finally { File.Delete(output); }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task NativeTransportHonorsExcludedAudioPid()
    {
        var source = Fixture("h264.ts");
        var output = Temporary("ts");
        using var input = FormatContext.OpenInputUrl(source);
        input.LoadStreamInfo();
        var entry = new JoinerEntry(source, [new(new KeptBoundary(0, long.MinValue, -1), null)],
            ExcludedStreamPids: [input.GetAudioStream().Id], VideoPid: input.GetVideoStream().Id);
        try
        {
            await JoinerExportService.ExportAsync(output, [entry], JoinerPrecision.KeyFrame, allowTranscode: false);
            using var result = FormatContext.OpenInputUrl(output);
            result.LoadStreamInfo();
            Assert.Equal(entry.VideoPid, Assert.Single(result.Streams).Id);
        }
        finally { File.Delete(output); }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task PreparedInspectionBindsTracksAndRejectsReplacementWithSameSizeAndTime()
    {
        var source = Temporary("mp4");
        var original = Temporary("mp4");
        var output = Temporary("mp4");
        try
        {
            File.Copy(Fixture("h264.mp4"), source);
            var modified = File.GetLastWriteTimeUtc(source);
            int[] tracks = [0];
            var entry = new JoinerEntry(source, [new(new(0, long.MinValue, -1), null)], StreamIndices: tracks);
            const JoinerPrecision precision = JoinerPrecision.KeyFrame;
            var preview = await JoinerExportService.InspectAsync([entry], precision, "mp4", previewOnly: true);
            Assert.False(JoinerExportService.CanReuseInspection(preview, [entry], precision, "mp4"));
            var inspection = await JoinerExportService.InspectAsync([entry], precision, "mp4");
            Assert.True(JoinerExportService.CanReuseInspection(inspection, [entry], precision, "mp4"));
            Assert.False(JoinerExportService.CanReuseInspection(inspection, [entry], precision, "mkv"));
            tracks[0] = 1;
            var changed = await Assert.ThrowsAsync<InvalidOperationException>(() => JoinerExportService.ExportAsync(
                output, [entry], precision, allowTranscode: false, approvedInspection: inspection));
            Assert.Equal(JoinerExportError.PlanChanged, JoinerExportFailure.From(changed)?.Code);

            tracks[0] = 0;
            File.Move(source, original);
            File.Copy(original, source);
            File.SetLastWriteTimeUtc(source, modified);
            Assert.False(JoinerExportService.CanReuseInspection(inspection, [entry], precision, "mp4"));
            var replaced = await Assert.ThrowsAsync<IOException>(() => JoinerExportService.ExportAsync(
                output, [entry], precision, allowTranscode: false, approvedInspection: inspection));
            Assert.Equal(JoinerExportError.SourceChanged, JoinerExportFailure.From(replaced)?.Code);
            Assert.False(File.Exists(output));
        }
        finally
        {
            File.Delete(source);
            File.Delete(original);
            File.Delete(output);
        }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task OrdinaryExactJoinRequiresApprovalOnlyForEncodedEdges()
    {
        var source = Fixture("h264.mp4");
        var frames = FrameAccurateExportTests.Decode(source, out _);
        using var index = MediaClipIndex.Open(source);
        var entry = new JoinerEntry(source, [Range(index, frames, 30, 89)], StreamIndices: [0]);
        var copy = await JoinerExportService.InspectAsync([entry], JoinerPrecision.FrameAccurate, "mp4");
        Assert.False(copy.RequiresTranscode);

        entry = entry with { Ranges = [Range(index, frames, 35, 89)] };
        var inspection = await JoinerExportService.InspectAsync([entry], JoinerPrecision.FrameAccurate, "mp4");
        Assert.True(inspection.RequiresTranscode);
        Assert.Equal(new JoinerVideoBoundaryNotice(source), Assert.Single(inspection.Notices));
        var output = Temporary("mp4");
        try
        {
            var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => JoinerExportService.ExportAsync(
                output, [entry], JoinerPrecision.FrameAccurate, allowTranscode: false, approvedInspection: inspection));
            Assert.Equal(JoinerExportError.TranscodeRequired, JoinerExportFailure.From(refusal)?.Code);
            Assert.False(File.Exists(output));
            await JoinerExportService.ExportAsync(output, [entry], JoinerPrecision.FrameAccurate, allowTranscode: true,
                approvedInspection: inspection);
            var actual = FrameAccurateExportTests.Decode(output, out var errors);
            Assert.Equal(0, errors);
            Assert.Equal(frames.Skip(35).Take(55).Select(frame => frame.Number), actual.Select(frame => frame.Number));
        }
        finally { File.Delete(output); }
    }

    [NativeMediaFact("frameaccurate")]
    public async Task KeyframeExportKeepsQueueOrderAndSkipsTheGapsInAnEntry()
    {
        var mp4 = Fixture("h264.mp4");
        var mkv = Fixture("h264.mkv");
        var output = Temporary("mkv");
        var firstFrames = FrameAccurateExportTests.Decode(mp4, out _);
        var secondFrames = FrameAccurateExportTests.Decode(mkv, out _);
        using var firstIndex = MediaClipIndex.Open(mp4);
        using var secondIndex = MediaClipIndex.Open(mkv);
        JoinerEntry[] entries =
        [
            new(mp4, [Range(firstIndex, firstFrames, 125, 190), Range(firstIndex, firstFrames, 40, 95)], StreamIndices: [0]),
            new(mkv, [Range(secondIndex, secondFrames, 5, 75)], StreamIndices: [0])
        ];
        try
        {
            var inspection = await JoinerExportService.InspectAsync(entries, JoinerPrecision.KeyFrame, "mkv");
            Assert.False(inspection.RequiresTranscode);
            Assert.Equal(3, inspection.Cuts.Count);
            await JoinerExportService.ExportAsync(output, entries, JoinerPrecision.KeyFrame, allowTranscode: false);
            var actual = FrameAccurateExportTests.Decode(output, out var errors);
            Assert.Equal(0, errors);
            var expected = firstFrames.Skip(60).Take(30).Concat(firstFrames.Skip(150).Take(30))
                .Concat(secondFrames.Skip(30).Take(30));
            Assert.Equal(expected.Select(frame => frame.Number), actual.Select(frame => frame.Number));
        }
        finally { File.Delete(output); }
    }

    [NativeMediaFact("remux")]
    public async Task ExplicitLastVideoFrameDoesNotJoinTheLongerAudioTail()
    {
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "long-audio.mp4");
        var output = Temporary("mp4");
        using var index = MediaClipIndex.Open(source);
        var last = index.FrameAtOrBefore(index.ToPts(index.Duration + 1))!.Value;
        var start = new KeptBoundary(0, index.OriginPts, -1);
        try
        {
            await JoinerExportService.ExportAsync(output,
            [
                new(source, [new(start, new KeptBoundary(index.Seconds(last.Pts), last.Pts, -1))]),
                new(source, [new(start, null)])
            ], JoinerPrecision.KeyFrame, allowTranscode: false);

            using var result = FormatContext.OpenInputUrl(output);
            result.LoadStreamInfo();
            var video = result.GetVideoStream();
            var pts = result.ReadPackets().Where(packet => packet.StreamIndex == video.Index)
                .Select(packet => packet.Pts).Order().ToArray();
            Assert.Equal(400, pts.Length);
            Assert.Equal(8, (pts[200] - pts[0]) * video.TimeBase.num / (double)video.TimeBase.den, 3);
        }
        finally { File.Delete(output); }
    }

    [NativeMediaTheory("remux")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IndistinguishableTransportTracksArePairedByPid(bool smart)
    {
        var precision = smart ? JoinerPrecision.FrameAccurate : JoinerPrecision.KeyFrame;
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "channel-merge.ts");
        var copy = Temporary("ts");
        var output = Temporary("ts");
        KeptRange[] ranges = [new(new KeptBoundary(0, long.MinValue, -1), null)];
        try
        {
            // 三条音轨都没有标语言，格式也相同；复制成另一个文件，不能按同源的流索引区分。
            File.Copy(source, copy);
            await JoinerExportService.ExportAsync(output, [new(source, ranges), new(copy, ranges)], precision,
                allowTranscode: false);
            var original = AudioByPid(source);
            var joined = AudioByPid(output);
            Assert.Equal(3, original.Count);
            Assert.Equal(original.Keys.Order(), joined.Keys.Order());
            Assert.Equal(3, original.Values.Select(frames => string.Concat(frames)).Distinct().Count());
            foreach (var (pid, frames) in joined)
            {
                // 接缝可能去掉重叠的帧，其余每一帧都来自同一 PID，首尾两个文件都有内容。
                Assert.Empty(frames.Except(original[pid]));
                Assert.InRange(frames.Count, original[pid].Count * 2 - 4, original[pid].Count * 2);
            }

            // PID 没有一一对应时不猜测。
            var mismatch = await Assert.ThrowsAsync<InvalidDataException>(() => JoinerExportService.InspectAsync(
                [new(source, ranges, ExcludedStreamPids: [0x103]), new(copy, ranges, ExcludedStreamPids: [0x101])],
                precision, "ts"));
            Assert.Equal(JoinerExportError.TrackMatch, JoinerExportFailure.From(mismatch)?.Code);
        }
        finally
        {
            File.Delete(copy);
            File.Delete(output);
        }

        static Dictionary<int, List<string>> AudioByPid(string path)
        {
            using var input = FormatContext.OpenInputUrl(path);
            input.LoadStreamInfo();
            var pids = input.Streams.Where(stream => stream.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO)
                .ToDictionary(stream => stream.Index, stream => stream.Id);
            var frames = pids.Values.ToDictionary(pid => pid, _ => new List<string>());
            foreach (var packet in input.ReadPackets())
            {
                if (pids.TryGetValue(packet.StreamIndex, out var pid))
                    frames[pid].Add(PacketHash(packet));
            }
            return frames;
        }

        static unsafe string PacketHash(Packet packet)
        {
            AVPacket* raw = packet;
            return Convert.ToHexString(SHA256.HashData(new ReadOnlySpan<byte>(raw->data, raw->size)));
        }
    }

    [NativeMediaFact("remux")]
    public async Task PreflightRejectsDifferentKnownAudioLanguagesAndMissingSelectedTracks()
    {
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "multi.mp4");
        KeptRange[] ranges = [new(new KeptBoundary(0, long.MinValue, -1), null)];
        var first = new JoinerEntry(source, ranges, StreamIndices: [0, 1]);
        var other = first with { StreamIndices = [0, 2] };
        var mismatch = await Assert.ThrowsAsync<InvalidDataException>(() =>
            JoinerExportService.InspectAsync([first, other], JoinerPrecision.KeyFrame, "mp4"));
        var mismatchFailure = Assert.IsType<JoinerExportFailure>(JoinerExportFailure.From(mismatch));
        Assert.Equal(JoinerExportError.TrackMatch, mismatchFailure.Code);
        Assert.Equal(new object[] { 2, "eng" }, mismatchFailure.Arguments);

        var untagged = first with { SourcePath = Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "waveform.mp4") };
        var laterMismatch = await Assert.ThrowsAsync<InvalidDataException>(() =>
            JoinerExportService.InspectAsync([untagged, first, other], JoinerPrecision.KeyFrame, "mp4"));
        Assert.Equal(JoinerExportError.TrackMatch, JoinerExportFailure.From(laterMismatch)?.Code);

        var missing = await Assert.ThrowsAsync<NotSupportedException>(() =>
            JoinerExportService.InspectAsync([first with { StreamIndices = [0, 1, 99] }], JoinerPrecision.KeyFrame, "mp4"));
        var missingFailure = Assert.IsType<JoinerExportFailure>(JoinerExportFailure.From(missing));
        Assert.Equal(JoinerExportError.TrackUnavailable, missingFailure.Code);
        Assert.Equal(new[] { 99 }, Assert.IsType<int[]>(Assert.Single(missingFailure.Arguments)));
    }

    private static async Task WriteRemappedSourceAsync(string source, string destination, long extraPcrShift = 0)
    {
        const int programNumber = 7, pmtPid = 0x1007, videoPid = 0x300, audioPid = 0x301;
        const long clockShift = -60 * 60 * 90_000L;
        using var analyzer = new TsStreamAnalyzer();
        var catalog = await analyzer.AnalyzeAsync(source,
            options: new TsStreamAnalyzeOptions { InventoryOnly = true, Features = TsStreamAnalyzeFeatures.None });
        var program = Assert.Single(catalog.Programs).Value;
        var sourceVideo = Assert.Single(program.GetVideoPids());
        var sourceAudio = Assert.Single(program.GetAudioPids());
        Assert.Equal(sourceVideo, program.PcrPid);
        var pat = TsPsiSectionBuilder.BuildPat(catalog.TransportStreamId, catalog.PatVersion, [new(programNumber, pmtPid)]);
        var pmt = TsPsiSectionBuilder.BuildPmt(programNumber, program.PmtVersion, videoPid, program.ProgramDescriptors,
            [new(videoPid, program.StreamDefinitions[sourceVideo]), new(audioPid, program.StreamDefinitions[sourceAudio])]);

        // 合成素材的 PAT 和 PMT 各占一个 TS 包。重写两张表、音视频 PID 和时间戳，保留原始音视频数据及包的相对顺序。
        var bytes = File.ReadAllBytes(source);
        using var output = File.Create(destination);
        for (var offset = 0; offset < bytes.Length; offset += TsPacket.Size)
        {
            var packet = bytes.AsSpan(offset, TsPacket.Size);
            var info = TsPacketParser.Parse(packet);
            if (info.Pid == 0)
                output.Write(TableProbeData.Section(0, pat, info.ContinuityCounter));
            else if (info.Pid == program.PmtPid)
                output.Write(TableProbeData.Section(pmtPid, pmt, info.ContinuityCounter));
            else if (info.Pid == sourceVideo || info.Pid == sourceAudio)
            {
                var pid = info.Pid == sourceVideo ? videoPid : audioPid;
                packet[1] = (byte)((packet[1] & 0xE0) | (pid >> 8));
                packet[2] = (byte)pid;
                TsTimestampFieldCodec.RewritePesTimestamps(packet, clockShift);
                if (TsTimestampFieldCodec.TryReadPcr(packet, out var pcr, out var pcrOffset, out _))
                {
                    TsTimestampFieldCodec.WritePcrBase(packet.Slice(pcrOffset, 5), pcr + clockShift + extraPcrShift);
                    packet[pcrOffset + 4] &= 0xFE;
                    packet[pcrOffset + 5] = 17; // 将第二个源文件的 PCR 扩展值（27 MHz 时基）设为非零。
                }
                output.Write(packet);
            }
        }
    }

    private readonly record struct TransportPacket(long Pts, long Dts, long Duration, long Position, string Payload);

    private static unsafe ILookup<int, TransportPacket> ReadTransportPackets(FormatContext input, bool byIndex = false)
    {
        var pidByIndex = input.Streams.ToDictionary(stream => stream.Index, stream => byIndex ? stream.Index : stream.Id);
        return input.ReadPackets().Select(packet =>
        {
            AVPacket* raw = packet;
            var hash = Convert.ToHexString(SHA256.HashData(new ReadOnlySpan<byte>(raw->data, raw->size)));
            return (Pid: pidByIndex[packet.StreamIndex], Packet: new TransportPacket(packet.Pts, raw->dts, raw->duration, packet.Position, hash));
        }).ToLookup(item => item.Pid, item => item.Packet);
    }

    private static void AssertAudioInReceivingNullSlots(byte[] source, byte[] output, long sourceVideoStart,
        long outputVideoStart, int sourcePid, int outputPid, long incomingAudioStart)
    {
        // 按第二段的首个视频包对齐源文件和输出文件，确认该段首个保留的音频 PES 与视频包的间距不变。
        Assert.True(sourceVideoStart >= 0 && outputVideoStart >= 0 && incomingAudioStart > outputVideoStart);
        Assert.Equal(0L, (incomingAudioStart - outputVideoStart) % TsPacket.Size);
        var shift = sourceVideoStart - outputVideoStart;
        var incoming = TsPacketParser.Parse(output.AsSpan((int)incomingAudioStart, TsPacket.Size));
        var native = TsPacketParser.Parse(source.AsSpan((int)(incomingAudioStart + shift), TsPacket.Size));
        Assert.Equal((outputPid, true), (incoming.Pid, incoming.PayloadStart));
        Assert.Equal((sourcePid, true), (native.Pid, native.PayloadStart));

        var movedPes = false;
        for (var position = outputVideoStart; position < incomingAudioStart; position += TsPacket.Size)
        {
            var packet = TsPacketParser.Parse(output.AsSpan((int)position, TsPacket.Size));
            if (packet.Pid != outputPid || !packet.HasPayload)
                continue;
            Assert.Equal(0x1FFF, TsPacketParser.Parse(source.AsSpan((int)(position + shift), TsPacket.Size)).Pid);
            movedPes |= packet.PayloadStart;
        }
        Assert.True(movedPes, $"No outgoing PES on PID 0x{outputPid:X} started in an original receiving null slot.");
    }

    private static void AssertPcrDoesNotGoBackwards(string path, int pid)
    {
        var bytes = File.ReadAllBytes(path);
        var count = 0;
        long last = long.MinValue, lastRaw = long.MinValue, wrapOffset = 0;
        for (var offset = 0; offset < bytes.Length; offset += TsPacket.Size)
        {
            var packet = bytes.AsSpan(offset, TsPacket.Size);
            if (TsPacketParser.Parse(packet).Pid != pid || !TsTimestampFieldCodec.TryReadPcr(packet, out var pcr, out var pcrOffset, out _))
                continue;
            var extension = ((packet[pcrOffset + 4] & 1) << 8) | packet[pcrOffset + 5];
            var clock = TsTimestampFieldCodec.UnwrapTimestamp(pcr, ref lastRaw, ref wrapOffset) * 300 + extension;
            Assert.True(clock >= last, $"PCR moved backwards at byte {offset}: {last} → {clock} (27 MHz).");
            last = clock;
            count++;
        }
        Assert.True(count >= 2);
    }

    private static KeptRange Range(MediaClipIndex index, IReadOnlyList<(int Number, long Pts)> frames, int first, int last) =>
        new(new(index.Seconds(frames[first].Pts), frames[first].Pts, -1), new KeptBoundary(index.Seconds(frames[last].Pts), frames[last].Pts, -1));

    private static string Fixture(string name) => Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name);

    private sealed class ExportProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    private static string Temporary(string extension) => Path.Combine(Path.GetTempPath(), $"tscutter-joiner-{Guid.NewGuid():N}.{extension}");
}
