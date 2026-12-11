using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Media;
using Xunit;

namespace TSCutter.CLI.Tests;

/// <summary>
/// 按需定位剪辑点：每次只读取目标附近的包，结果须与顺序读完整个文件得到的帧列表一致。
/// 素材由 tools/prepare-test-media.py 生成，覆盖 TS、MP4、MKV、开放 GOP、隔行场对与 B 帧。
/// </summary>
public sealed class ClipLocatorTests
{
    private static readonly string[] Extensions = [".ts", ".m2ts", ".mp4", ".mkv", ".mov"];

    [FFmpegMediaFact]
    public void OnDemandLookupsMatchAFullRead()
    {
        LoadFFmpeg();
        var folders = new[] { "frameaccurate", "keyframes" }
            .Select(name => Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(FFmpegMediaFactAttribute.Sample)!)!, name))
            .Where(Directory.Exists);
        var checkedSamples = 0;
        foreach (var path in folders.SelectMany(Directory.EnumerateFiles)
                     .Where(file => Extensions.Contains(Path.GetExtension(file).ToLowerInvariant())).Order())
        {
            if (FullRead.TryCreate(path) is not { } reference)
                continue;
            checkedSamples++;
            var second = Math.Max(1, reference.TimeBase.den / Math.Max(1, reference.TimeBase.num));
            using (var index = MediaClipIndex.Open(path))
                Compare(path, reference, index);
            // 很小的余量让每次定位都先落在目标之后，检验加倍余量后重读；中等余量检验落在 GOP 中间的情况。
            foreach (var margin in new[] { 1L, second * 3 / 10 })
            {
                using var index = MediaClipIndex.Open(path, margin);
                Compare(path, reference, index);
            }
        }
        Assert.True(checkedSamples >= 10, $"Only {checkedSamples} samples were checked.");
    }

    private static void Compare(string path, FullRead reference, MediaClipIndex index)
    {
        var name = Path.GetFileName(path);
        Assert.Equal(reference.Origin, index.OriginPts);
        var targets = reference.Frames.SelectMany(frame => new[] { frame.Pts - 1, frame.Pts, frame.Pts + 1 })
            .Concat([reference.Origin - 10_000, reference.Frames[^1].Pts + 10_000])
            .Distinct().ToArray();
        new Random(1).Shuffle(targets);
        foreach (var target in targets)
        {
            Assert.True(reference.KeyFrameAtOrBefore(target) == index.KeyFrameAtOrBefore(target), $"{name}: key ≤ {target}");
            Assert.True(reference.KeyFrameAfter(target) == index.KeyFrameAfter(target), $"{name}: key > {target}");
            Assert.True(reference.FrameAtOrAfter(target) == index.FrameAtOrAfter(target), $"{name}: frame ≥ {target}");
            Assert.True(reference.FrameAtOrBefore(target) == index.FrameAtOrBefore(target), $"{name}: frame ≤ {target}");
            Assert.True(reference.ResolveFramePts(target) == index.ResolveFramePts(target), $"{name}: field {target}");
        }
    }

    private static void LoadFFmpeg()
    {
        FFmpegNativeBootstrapper.Configure(null, exclusive: false);
        try
        {
            FFmpegNativeBootstrapper.Initialize();
        }
        catch (FFmpegRuntimeException)
        {
        }
        Assert.Null(FFmpegNativeBootstrapper.Failure);
    }

    /// <summary>顺序读完整个文件得到的帧列表，作为对照。</summary>
    private sealed class FullRead
    {
        private ClipFrame[] frames = [];
        private ClipFrame[] keyFrames = [];
        private (long First, long Second)[] fieldPairs = [];

        public long Origin { get; private set; }
        public AVRational TimeBase { get; private set; }
        public IReadOnlyList<ClipFrame> Frames => frames;

        public static unsafe FullRead? TryCreate(string path)
        {
            using var input = MediaInputFile.Open(path, () => false);
            input.LoadStreamInfo();
            MediaStream video;
            try
            {
                video = MediaClipIndex.ResolveVideo(input, null);
            }
            catch (Exception exception) when (exception is InvalidOperationException or InvalidDataException)
            {
                return null;
            }
            var list = new List<ClipFrame>();
            var fields = new List<(long, long)>();
            H264Splice.ParameterSets? sets = null;
            List<H264Splice.Mmco> scratch = [];
            H264Splice.PictureInfo? firstField = null;
            long firstFieldPts = 0;
            var lengthSize = 0;
            if (video.Codecpar is { CodecId: AVCodecID.AV_CODEC_ID_H264 } parameters)
            {
                AVCodecParameters* codec = parameters;
                sets = new H264Splice.ParameterSets();
                var nals = new List<byte[]>();
                lengthSize = VideoBitstream.ReadParameterSets(new ReadOnlySpan<byte>(codec->extradata, codec->extradata_size),
                    hevc: false, nals);
                sets.AddAll(nals);
            }
            long origin = -1;
            foreach (var packet in input.ReadPackets())
            {
                if (packet.StreamIndex != video.Index || packet.Pts < 0)
                    continue;
                var secondField = false;
                if (sets is not null)
                {
                    AVPacket* raw = packet;
                    if (H264Splice.ReadPicture(new ReadOnlySpan<byte>(raw->data, raw->size), lengthSize, sets, scratch) is { } picture)
                    {
                        secondField = H264Splice.IsSecondField(picture, ref firstField);
                        if (secondField)
                        {
                            if (packet.Pts > firstFieldPts)
                                fields.Add((firstFieldPts, packet.Pts));
                        }
                        else if (firstField is not null)
                            firstFieldPts = packet.Pts;
                    }
                }
                if (secondField)
                    continue;
                var key = (packet.Flags & 1) != 0;
                if (key && origin < 0)
                    origin = packet.Pts;
                list.Add(new ClipFrame(packet.Pts, packet.Position, key, key ? packet.EndSignature : default));
            }
            if (origin < 0)
                return null;
            var ordered = list.OrderBy(frame => frame.Pts).ToArray();
            return new FullRead
            {
                frames = ordered, keyFrames = ordered.Where(frame => frame.KeyFrame).ToArray(),
                fieldPairs = fields.OrderBy(pair => pair.Item1).ToArray(), Origin = origin, TimeBase = video.TimeBase
            };
        }

        public ClipFrame KeyFrameAtOrBefore(long pts) =>
            keyFrames.LastOrDefault(frame => frame.Pts <= pts, keyFrames[0]);

        public ClipFrame? KeyFrameAfter(long pts) =>
            keyFrames.Where(frame => frame.Pts > pts).Select(frame => (ClipFrame?)frame).FirstOrDefault();

        public ClipFrame? FrameAtOrAfter(long pts) =>
            frames.Where(frame => frame.Pts >= pts).Select(frame => (ClipFrame?)frame).FirstOrDefault();

        public ClipFrame? FrameAtOrBefore(long pts) =>
            frames.Where(frame => frame.Pts <= pts).Select(frame => (ClipFrame?)frame).LastOrDefault();

        public long ResolveFramePts(long pts)
        {
            var candidates = fieldPairs.Where(pair => pair.First <= pts).ToArray();
            if (candidates.Length == 0)
                return pts;
            var pair = candidates[^1];
            if (pts - pair.Second > pair.Second - pair.First)
                return pts;
            var next = frames.FirstOrDefault(frame => frame.Pts > pair.First);
            return next == default || next.Pts > pts ? pair.First : pts;
        }
    }
}
