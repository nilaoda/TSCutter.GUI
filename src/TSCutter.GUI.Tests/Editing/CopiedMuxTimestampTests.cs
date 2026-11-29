using FFmpeg.AutoGen.Abstractions;
using TSCutter.GUI.FFmpeg;
using TSCutter.GUI.Utils.Media;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;
using FF = TSCutter.GUI.FFmpeg.NativeMethods;

namespace TSCutter.GUI.Tests.Editing;

public sealed class CopiedMuxTimestampTests
{
    [Theory]
    [InlineData(120, 110, 100, true, 120, 110, false)]
    [InlineData(90, 90, 100, true, 101, 101, true)]
    [InlineData(120, 90, 100, true, 120, 101, true)]
    [InlineData(100, 100, 100, false, 100, 100, false)]
    [InlineData(90, 90, 100, false, 100, 100, true)]
    [InlineData(100, 100, 100, true, 101, 101, true)]
    [InlineData(90, 110, 100, true, 101, 101, true)]
    public unsafe void CorrectsOnlyTheTimestampsNeededByTheMuxer(long pts, long dts, long previous, bool strict,
        long expectedPts, long expectedDts, bool changed)
    {
        var packet = new AVPacket { pts = pts, dts = dts };
        Assert.Equal(changed, MuxTimestampCorrection.Correct(&packet, previous, strict));
        Assert.Equal(expectedPts, packet.pts);
        Assert.Equal(expectedDts, packet.dts);
    }

    [Fact]
    public unsafe void DoesNotInventMissingDtsOrWrapOverflow()
    {
        var packet = new AVPacket { pts = 120, dts = FF.AV_NOPTS_VALUE };
        Assert.False(MuxTimestampCorrection.Correct(&packet, 100, true));
        Assert.Equal(FF.AV_NOPTS_VALUE, packet.dts);
        packet.dts = 100;
        Assert.False(MuxTimestampCorrection.Correct(&packet, long.MaxValue, true));
        Assert.Equal(100, packet.dts);
    }

    // 只在内存中复用，不创建输出文件；同时验证修正后的时间戳能被真实 FFmpeg 复用器接受。
    [NativeMediaTheory("frameaccurate")]
    [InlineData(0)]
    [InlineData(1)]
    public unsafe void MuxesCopiedVideoAndAudioWithRegressionsInMemory(int streamIndex)
    {
        using var input = FormatContext.OpenInputUrl(Path.Combine(NativeTestEnvironment.FixtureDirectory("frameaccurate"), "h264.ts"));
        input.LoadStreamInfo();
        AVFormatContext* source = input;
        AVFormatContext* output = null;
        byte* bytes = null;
        try
        {
            FFmpegException.Check(FF.avformat_alloc_output_context2(&output, null, "mpegts", null!));
            var stream = FF.avformat_new_stream(output, null);
            Assert.True(stream != null);
            FFmpegException.Check(FF.avcodec_parameters_copy(stream->codecpar, source->streams[streamIndex]->codecpar));
            stream->time_base = source->streams[streamIndex]->time_base;
            FFmpegException.Check(FF.avio_open_dyn_buf(&output->pb));
            FFmpegException.Check(FF.avformat_write_header(output, null));
            Assert.Equal(source->streams[streamIndex]->time_base.num, stream->time_base.num);
            Assert.Equal(source->streams[streamIndex]->time_base.den, stream->time_base.den);
            long previous = FF.AV_NOPTS_VALUE;
            var count = 0;
            var corrections = 0;
            foreach (var item in input.ReadPackets())
            {
                AVPacket* packet = item;
                if (packet->stream_index != streamIndex)
                    continue;
                if (count == 20)
                {
                    packet->dts = previous - 900;
                    if (streamIndex == 1)
                        packet->pts = packet->dts;
                }
                if (MuxTimestampCorrection.Correct(packet, previous, strict: true))
                    corrections++;
                Assert.True(previous == FF.AV_NOPTS_VALUE || packet->dts > previous);
                Assert.True(packet->pts >= packet->dts);
                previous = packet->dts;
                packet->stream_index = 0;
                packet->pos = -1;
                FFmpegException.Check(FF.av_interleaved_write_frame(output, packet));
                if (++count == 48)
                    break;
            }
            Assert.Equal(48, count);
            Assert.Equal(1, corrections);
            FFmpegException.Check(FF.av_write_trailer(output));
            var length = FF.avio_close_dyn_buf(output->pb, &bytes);
            output->pb = null;
            Assert.True(length > 0);
        }
        finally
        {
            if (output != null)
            {
                if (output->pb != null)
                {
                    FF.avio_close_dyn_buf(output->pb, &bytes);
                    output->pb = null;
                }
                FF.avformat_free_context(output);
            }
            if (bytes != null)
                FF.av_free(bytes);
        }
    }
}
