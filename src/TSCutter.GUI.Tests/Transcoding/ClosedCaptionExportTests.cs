using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Media;
using TSCutter.FFmpeg.Transcoding;
using TSCutter.GUI.Tests.Editing;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;
using static TSCutter.GUI.Tests.Transcoding.MediaMuxTranscodeTests;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.GUI.Tests.Transcoding;

/// <summary>重编码的画面保留隐藏字幕：每段字幕只出现一次，并留在原来的画面上。</summary>
public sealed class ClosedCaptionExportTests
{
    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts", TranscodeVideoCodec.H264, "mp4")]
    [InlineData("h264.ts", TranscodeVideoCodec.Hevc, "ts")]
    [InlineData("h264.ts", TranscodeVideoCodec.Av1, "mkv")]
    [InlineData("interlaced.ts", TranscodeVideoCodec.H264, "ts")]
    [InlineData("interlaced.ts", TranscodeVideoCodec.Hevc, "mp4")]
    [InlineData("interlaced.ts", TranscodeVideoCodec.Av1, "mp4")]
    [InlineData("av1.mkv", TranscodeVideoCodec.Hevc, "mkv")]
    public Task TranscodingKeepsEachCaptionOnce(string name, TranscodeVideoCodec codec, string container) =>
        CheckTranscodeAsync(name, TranscodeVideoEncoder.Software, codec, container);

    [NativeMediaTheory("frameaccurate")]
    [HardwareInlineData(TranscodeVideoEncoder.Nvidia, TranscodeVideoCodec.H264, "interlaced.ts", "mp4")]
    [HardwareInlineData(TranscodeVideoEncoder.Nvidia, TranscodeVideoCodec.Hevc, "h264.ts", "ts")]
    [HardwareInlineData(TranscodeVideoEncoder.Nvidia, TranscodeVideoCodec.Av1, "h264.ts", "mkv")]
    [HardwareInlineData(TranscodeVideoEncoder.Intel, TranscodeVideoCodec.H264, "h264.ts", "mkv")]
    [HardwareInlineData(TranscodeVideoEncoder.Intel, TranscodeVideoCodec.Hevc, "interlaced.ts", "mp4")]
    [HardwareInlineData(TranscodeVideoEncoder.Amd, TranscodeVideoCodec.H264, "interlaced.ts", "mp4")]
    [HardwareInlineData(TranscodeVideoEncoder.Amd, TranscodeVideoCodec.Hevc, "h264.ts", "ts")]
    [HardwareInlineData(TranscodeVideoEncoder.Amd, TranscodeVideoCodec.Av1, "h264.ts", "mkv")]
    [HardwareInlineData(TranscodeVideoEncoder.Apple, TranscodeVideoCodec.H264, "h264.ts", "mkv")]
    [HardwareInlineData(TranscodeVideoEncoder.Apple, TranscodeVideoCodec.Hevc, "interlaced.ts", "mp4")]
    public Task HardwareTranscodingKeepsEachCaptionOnce(TranscodeVideoEncoder encoder, TranscodeVideoCodec codec, string name, string container) =>
        CheckTranscodeAsync(name, encoder, codec, container);

    private static async Task CheckTranscodeAsync(string name, TranscodeVideoEncoder encoder, TranscodeVideoCodec codec, string container)
    {
        using var directory = new TemporaryDirectory();
        var source = WriteCaptioned(name, directory.Path);
        var expected = ReadCaptions(source);
        Assert.True(expected.Captions.Count > 90);
        var output = ReadCaptions(await TranscodeAsync(source, Path.Combine(directory.Path, "out." + container), Video(codec) with { Encoder = encoder }));
        // 去隔行时每场输出一帧，字幕只在第一场的画面上。
        var fields = name == "interlaced.ts" ? 2 : 1;
        Assert.Equal(expected.Frames * fields, output.Frames);
        Assert.Equal(expected.Captions.Select(caption => (caption.Frame * fields, caption.Number)), output.Captions);
    }

    [NativeMediaTheory("frameaccurate")]
    [InlineData("h264.ts", "ts")]
    [InlineData("hevc-cra.ts", "ts")]
    [InlineData("av1.mkv", "mkv")]
    public async Task SmartCutsKeepTheCaptionsOfReencodedPictures(string name, string container)
    {
        using var directory = new TemporaryDirectory();
        var source = WriteCaptioned(name, directory.Path);
        var points = FrameAccurateExportTests.DecodeFrames(source).Order().ToList();
        var settings = FrameAccurateExportTests.Settings(source);
        settings.Container = container;
        var service = new FrameAccurateExportService();
        var output = Path.Combine(directory.Path, "cut." + container);
        await service.ExportAsync(new FrameAccurateExportRequest(output, [new FrameAccurateExportSegment(source, points[15], points[100], settings)]));
        var report = Assert.Single(service.Reports);
        Assert.True(report.EncodedFrames > 0 && report.CopiedPackets > 0);
        var expected = ReadCaptions(source).Captions.Where(caption => caption.Frame is >= 15 and <= 100);
        Assert.Equal(expected.Select(caption => (caption.Frame - 15, caption.Number)), ReadCaptions(output).Captions);
    }

    /// <summary>给素材的每个画面附上不同的字幕，字幕内容为显示顺序的编号。</summary>
    private static unsafe string WriteCaptioned(string name, string directory)
    {
        var path = Fixture(name);
        var target = Path.Combine(directory, "captioned" + Path.GetExtension(name));
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* video = input.GetVideoStream();
        var order = FrameAccurateExportTests.DecodeFrames(path).Order().ToList();
        AVFormatContext* output = null;
        FFmpegException.Check(FF.avformat_alloc_output_context2(&output, null, name.EndsWith(".ts", StringComparison.Ordinal) ? "mpegts" : "matroska", target));
        try
        {
            var stream = FF.avformat_new_stream(output, null);
            FFmpegException.Check(FF.avcodec_parameters_copy(stream->codecpar, video->codecpar));
            stream->codecpar->codec_tag = 0;
            stream->time_base = video->time_base;
            stream->avg_frame_rate = video->avg_frame_rate;
            FFmpegException.Check(FF.avio_open2(&output->pb, target, 2, null, null));
            FFmpegException.Check(FF.avformat_write_header(output, null));
            foreach (var packet in input.ReadPackets())
            {
                AVPacket* raw = packet;
                if (raw->stream_index != video->index)
                    continue;
                if (order.BinarySearch(raw->pts) is >= 0 and var number)
                    ClosedCaptionMetadata.Insert(raw, ClosedCaptionMetadata.Create([0xfe, (byte)(number >> 8), (byte)number], video->codecpar->codec_id),
                        video->codecpar->codec_id);
                raw->stream_index = 0;
                raw->pos = -1;
                raw->pts = MediaTime.Rescale(raw->pts, video->time_base, stream->time_base);
                raw->dts = MediaTime.Rescale(raw->dts, video->time_base, stream->time_base);
                raw->duration = MediaTime.Rescale(raw->duration, video->time_base, stream->time_base);
                FFmpegException.Check(FF.av_interleaved_write_frame(output, raw));
            }
            FFmpegException.Check(FF.av_write_trailer(output));
        }
        finally
        {
            FF.avio_closep(&output->pb);
            FF.avformat_free_context(output);
        }
        return target;
    }

    /// <summary>解码全部画面，返回画面数，以及带字幕的画面序号和字幕编号。</summary>
    private static unsafe (int Frames, List<(int Frame, int Number)> Captions) ReadCaptions(string path)
    {
        using var input = FormatContext.OpenInputUrl(path);
        input.LoadStreamInfo();
        AVStream* video = input.GetVideoStream();
        using var decoder = VideoTranscoder.OpenDecoder(video);
        using var frame = new Frame();
        var captions = new List<(int, int)>();
        var frames = 0;
        foreach (var packet in input.ReadPackets())
        {
            if (packet.StreamIndex != video->index)
                continue;
            FF.avcodec_send_packet(decoder, packet);
            Receive();
        }
        FF.avcodec_send_packet(decoder, null);
        Receive();
        return (frames, captions);

        void Receive()
        {
            while (FF.avcodec_receive_frame(decoder, frame) >= 0)
            {
                var data = ClosedCaptionMetadata.Read(frame);
                for (var offset = 0; offset < data.Length; offset += 3)
                    captions.Add((frames, data[offset + 1] << 8 | data[offset + 2]));
                frames++;
                frame.Unref();
            }
        }
    }
}
