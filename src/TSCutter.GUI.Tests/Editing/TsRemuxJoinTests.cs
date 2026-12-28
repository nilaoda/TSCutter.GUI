using System.Security.Cryptography;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.Media;
using TSCutter.FFmpeg.Editing.AudioRebuild;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;

namespace TSCutter.GUI.Tests.Editing;

/// <summary>
/// 同一 TS 的多段合并后封装为 MP4、MKV：接缝处的画面首尾相接，间隔与别处相同；后一段的声音随画面一起提前，
/// 与前一段重叠的部分不写出。开放 GOP 的前导画面缺少参考帧，都能丢弃时不写出。
/// </summary>
public sealed class TsRemuxJoinTests
{
    private static string Fixture(string name) => Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), name);

    [NativeMediaTheory("frameaccurate")]
    [InlineData("open-gop-flat.ts", "mp4", 0)]
    [InlineData("open-gop-flat.ts", "mkv", 0)]
    [InlineData("hevc-cra.ts", "mp4", 0)]
    [InlineData("hevc-cra.ts", "mkv", 0)]
    [InlineData("mpeg2.ts", "mp4", 0)]
    [InlineData("h264.ts", "mp4", 0)]
    [InlineData("open-gop.ts", "mp4", 3)]
    public async Task PicturesFollowEachOtherAcrossTheJoin(string name, string container, int undecodable)
    {
        var source = Fixture(name);
        var frames = RemuxExportServiceTests.DecodeVideoFrames(source);
        var keys = KeyPackets(source);
        // 去掉第二个关键帧到第四个关键帧之间的内容；第二段从第四个关键帧开始。
        var (removed, resumed) = (keys[1], keys[3]);
        var directory = Directory.CreateTempSubdirectory("tscutter-join-");
        try
        {
            var output = Path.Combine(directory.FullName, "output." + container);
            var request = new TsClipMergeRequest
            {
                SourcePath = source, OutputPath = ClipExportTask.TemporaryCutPath(output, "ts"),
                Ranges = [new(0, removed.Position, 0, removed.Time), new(resumed.Position, -1, resumed.Time, resumed.Time + 60)]
            };
            await ClipExportTask.TsMerge("cut", request, null, null).ThenRemux(output, container)
                .Run(new AudioRebuildSideFiles(output), null, CancellationToken.None);

            var written = RemuxExportServiceTests.DecodeVideoFrames(output);
            var after = frames.Where(frame => frame.Time >= resumed.Time - 0.001).ToArray();
            var before = written.Count - after.Length - undecodable;
            Assert.InRange(before, 1, frames.Count(frame => frame.Time < removed.Time - 0.001));
            Assert.Equal(frames.Take(before).Select(frame => frame.Hash), written.Take(before).Select(frame => frame.Hash));
            Assert.Equal(after.Select(frame => frame.Hash), written.Skip(before + undecodable).Select(frame => frame.Hash));
            var interval = frames[1].Time - frames[0].Time;
            Assert.All(written.Zip(written.Skip(1)), pair => Assert.InRange(pair.Second.Time - pair.First.Time, interval - 0.0015, interval + 0.0015));

            // 声音与所在片段的画面平移相同的时间，同一轨道内不重叠。
            var sound = Audio(source).ToLookup(packet => packet.Hash, packet => packet.Time);
            var join = written[before + undecodable].Time;
            double[] shifts = [frames[0].Time - written[0].Time, after[0].Time - join];
            foreach (var (time, _, hash) in Audio(output))
                Assert.Contains(sound[hash], from => shifts.Any(shift => Math.Abs(from - shift - time) < 0.002));
            foreach (var track in Audio(output).GroupBy(packet => packet.Track))
                Assert.All(track.Zip(track.Skip(1)), pair => Assert.True(pair.Second.Time - pair.First.Time > 0.015));
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>合并三条立体声得到的 FLAC 放在输出文件中，接缝处与同时生成的 AC-3 和画面一起提前。</summary>
    [NativeMediaTheory("remux")]
    [InlineData("mkv")]
    [InlineData("mp4")]
    public async Task RebuiltFlacMovesWithThePictures(string container)
    {
        var source = Path.Combine(NativeTestEnvironment.FixtureDirectory("remux"), "channel-merge.ts");
        var keys = KeyPackets(source);
        var (removed, resumed) = (keys[1], keys[2]);
        var rebuild = AudioRebuildPlan.Create([],
        [
            new ChannelMergeSettings
            {
                ProgramId = 1, Merge = true, Sources = [new() { Pid = 0x101 }, new() { Pid = 0x102 }, new() { Pid = 0x103 }],
                Outputs = [new AudioOutput { Codec = AudioOutputCodec.Ac3 }, new AudioOutput { Codec = AudioOutputCodec.Flac }]
            }
        ]);
        var directory = Directory.CreateTempSubdirectory("tscutter-join-");
        try
        {
            var output = Path.Combine(directory.FullName, "output." + container);
            var request = new TsClipMergeRequest
            {
                SourcePath = source, OutputPath = ClipExportTask.TemporaryCutPath(output, "ts"),
                Ranges = [new(0, removed.Position, 0, removed.Time), new(resumed.Position, -1, resumed.Time, resumed.Time + 60)]
            };
            await ClipExportTask.TsMerge("cut", request, rebuild, null).ThenRemux(output, container)
                .Run(new AudioRebuildSideFiles(output), null, CancellationToken.None);

            Assert.Equal([output], Directory.GetFileSystemEntries(directory.FullName));
            var frames = RemuxExportServiceTests.DecodeVideoFrames(output);
            Assert.InRange(frames.Zip(frames.Skip(1), (first, second) => second.Time - first.Time).Max(), 0.03, 0.045);
            var tracks = Audio(output).GroupBy(packet => packet.Track).OrderBy(track => track.Key)
                .Select(track => track.Select(packet => packet.Time).ToArray()).ToArray();
            Assert.Equal(2, tracks.Length);
            var (ac3, flac) = (tracks[0], tracks[1]);
            Assert.InRange(flac[0] - ac3[0], -0.01, 0.01);
            // 两条音轨的帧长不同，结尾相差不到一帧。
            Assert.InRange(flac[^1] + 0.024 - (ac3[^1] + 0.032), -0.033, 0.033);
            Assert.All(flac.Zip(flac.Skip(1)), pair => Assert.InRange(pair.Second - pair.First, 0.023, 0.049));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static List<(long Position, double Time)> KeyPackets(string path)
    {
        var keys = new List<(long, double)>();
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        var video = input.GetVideoStream();
        foreach (var packet in input.ReadPackets())
            unsafe
            {
                AVPacket* raw = packet;
                if (raw->stream_index == video.Index && (raw->flags & 1) != 0)
                    keys.Add((raw->pos, raw->pts * (double)video.TimeBase.num / video.TimeBase.den));
            }
        return keys;
    }

    private static List<(double Time, int Track, string Hash)> Audio(string path)
    {
        var packets = new List<(double, int, string)>();
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        foreach (var packet in input.ReadPackets())
            unsafe
            {
                AVPacket* raw = packet;
                var stream = input.Streams[raw->stream_index];
                if (stream.Codecpar!.CodecType != AVMediaType.AVMEDIA_TYPE_AUDIO)
                    continue;
                // TS 中的 AAC 带 7 字节的 ADTS 帧头，MP4 中没有。
                var data = new ReadOnlySpan<byte>(raw->data, raw->size);
                if (stream.Codecpar.CodecId == AVCodecID.AV_CODEC_ID_AAC && data[0] == 0xFF && (data[1] & 0xF6) == 0xF0)
                    data = data[7..];
                packets.Add((raw->pts * (double)stream.TimeBase.num / stream.TimeBase.den, raw->stream_index,
                    Convert.ToHexString(SHA256.HashData(data))));
            }
        return packets;
    }
}
