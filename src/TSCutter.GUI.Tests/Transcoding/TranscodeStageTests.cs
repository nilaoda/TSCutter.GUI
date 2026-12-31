using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Media.Colors;
using TSCutter.FFmpeg.Transcoding;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.GUI.Tests.Transcoding;

/// <summary>转码各环节的规则：时间跳变、恒定帧率、输出规格、帧率判断与画面处理。</summary>
public sealed unsafe class TranscodeStageTests
{
    private static readonly AVRational Clock = new() { num = 1, den = 90_000 };
    private const long Second = 90_000;

    private static bool NoReturn(int stream, long time) => false;

    private static long Align(TimelineJumpAligner aligner, int stream, long time, long duration, bool subtitle = false)
    {
        AVPacket packet = default;
        packet.stream_index = stream;
        packet.pts = time + 3600;
        packet.dts = time;
        packet.duration = duration;
        aligner.Align(&packet, subtitle);
        Assert.Equal(3600, packet.pts - packet.dts);
        return packet.dts;
    }

    [Theory]
    [InlineData(5000)]
    [InlineData(-5000)]
    [InlineData(-3)]
    public void TracksKeepTheirRelationAcrossATimeJump(int jumpSeconds)
    {
        var aligner = new TimelineJumpAligner(Clock, NoReturn);
        const long start = 6000 * Second;
        var jump = jumpSeconds * Second;
        for (var i = 0; i < 100; i++)
        {
            Assert.Equal(start + i * 3600, Align(aligner, 0, start + i * 3600, 3600));
            Assert.Equal(start + 500 + i * 3600, Align(aligner, 1, start + 500 + i * 3600, 3600));
        }
        // 音频先遇到跳变，视频还有几帧属于跳变之前的内容。
        var resumed = start + 500 + 100 * 3600;
        Assert.Equal(resumed, Align(aligner, 1, resumed + jump, 3600));
        Assert.Equal(start + 100 * 3600, Align(aligner, 0, start + 100 * 3600, 3600));
        Assert.Equal(start + 101 * 3600, Align(aligner, 0, start + 101 * 3600 + jump, 3600));
        Assert.Equal(resumed + 3600, Align(aligner, 1, resumed + 3600 + jump, 3600));
        // 字幕没有自己的连续时间，跟随音视频。
        Assert.Equal(resumed + Second, Align(aligner, 2, resumed + Second + jump, 0, subtitle: true));
    }

    [Fact]
    public void LostDataKeepsItsLengthAndADamagedTimestampOnlyAffectsItsPacket()
    {
        var aligner = new TimelineJumpAligner(Clock, NoReturn);
        Assert.Equal(0, Align(aligner, 0, 0, 3600));
        Assert.Equal(8 * Second, Align(aligner, 0, 8 * Second, 3600));
        Assert.Equal(8 * Second + 3600, Align(aligner, 0, 900 * Second, 3600));
        Assert.Equal(8 * Second + 7200, Align(aligner, 0, 8 * Second + 7200, 3600));
        // 只有一条轨道缺少数据时，另一条轨道说明时间没有跳变。
        for (var time = 9 * Second; time <= 40 * Second; time += Second)
            Assert.Equal(time, Align(aligner, 1, time, Second));
        Assert.Equal(40 * Second, Align(aligner, 0, 40 * Second, 3600));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(-8)]
    [InlineData(9)]
    [InlineData(-3)]
    [InlineData(40_000)]
    public void OneDamagedTimestampDoesNotSeparateTheTracks(int seconds)
    {
        var aligner = new TimelineJumpAligner(Clock, (_, time) => time > 114 * Second);
        for (var i = 0; i < 500; i++)
        {
            var time = 100 * Second + i * 3600;
            var video = Align(aligner, 0, i == 200 ? time + seconds * Second : time, 3600);
            Assert.Equal(time + 30_000, Align(aligner, 1, time + 30_000, 3600));
            if (i != 200)
                Assert.Equal(time, video);
        }

        AVPacket packet = default;
        packet.dts = 200 * Second;
        packet.pts = 40_000 * Second;
        new TimelineJumpAligner(Clock, NoReturn).Align(&packet, subtitle: false);
        Assert.Equal(packet.dts, packet.pts);
    }

    [Fact]
    public void ManyJumpsStayContinuousOnBothTracks()
    {
        var aligner = new TimelineJumpAligner(Clock, NoReturn);
        for (var i = 0; i < 4000; i++)
        {
            // 每 20 帧跳到新的位置，间隔各不相同。
            var part = i / 20;
            var jump = part * (part % 2 == 0 ? 500L : -300L) * Second;
            Assert.Equal(i * 3600L, Align(aligner, 0, i * 3600L + jump, 3600));
            Assert.Equal(i * 3600L + 1800, Align(aligner, 1, i * 3600L + 1800 + jump, 3600));
        }
    }

    [NativeRuntimeFact]
    public void PicturesFillEveryPositionOnce()
    {
        var output = new List<(int Picture, long Index)>();
        using var stage = new ConstantFrameRateStage(new AVRational { num = 25, den = 1 },
            (frame, index) => output.Add((((AVFrame*)frame)->width, index)));
        using var frame = Frame.CreateVideo(2, 2, AVPixelFormat.AV_PIX_FMT_YUV420P);
        // 第 2 帧偏早，第 3 帧与它落在同一位置并且更接近，之后缺少两帧。
        foreach (var (picture, time) in ((int, long)[])[(1, 9000), (2, 9000 + 3000), (3, 9000 + 3700), (4, 9000 + 14_400), (5, 9000 + 18_500)])
        {
            frame.Width = picture;
            stage.Push(frame, time, Clock);
        }
        stage.Complete();
        Assert.Equal([(1, 0), (3, 1), (3, 2), (3, 3), (4, 4), (5, 5)], output);
        Assert.Equal(9000, stage.Origin!.Value.Time);
    }

    [Theory]
    [InlineData(1920, 1080, 1, 1, null, 1920, 1080)]
    [InlineData(3840, 2160, 1, 1, 1080, 1920, 1080)]
    [InlineData(1280, 720, 1, 1, 1080, 1280, 720)]
    [InlineData(2160, 3840, 1, 1, 1080, 1080, 1920)]
    [InlineData(1440, 1080, 4, 3, 720, 960, 720)]
    [InlineData(3840, 1600, 1, 1, 1080, 1920, 800)]
    [InlineData(641, 361, 0, 1, null, 640, 360)]
    public void OutputSizeOnlyShrinksAndKeepsTheAspect(int width, int height, int num, int den, int? maximum, int expectedWidth, int expectedHeight)
    {
        var format = TranscodePictureFormat.Create(width, height, new AVRational { num = num, den = den }, maximum,
            AVPixelFormat.AV_PIX_FMT_YUV420P);
        Assert.Equal((expectedWidth, expectedHeight), (format.Width, format.Height));
        Assert.Equal((expectedWidth, expectedHeight), format.Fit(width, height, new AVRational { num = num, den = den }));
    }

    [Fact]
    public void MeasuresTheRateFromPictureTimes()
    {
        // 软下拉：间隔为 3 场、2 场交替，每秒 23.976 帧。
        var pulldown = new List<long>();
        var time = 0L;
        for (var i = 0; i < 100; i++, time += i % 2 == 0 ? 3003 : 4505)
            pulldown.Add(time);
        Check(24000, 1001, pulldown, false);
        Check(25, 1, Enumerable.Range(0, 100).Where(i => i is < 40 or > 70).Select(i => i * 3600L), false);
        Check(30000, 1001, Enumerable.Range(0, 100).Select(i => i * 3003L), true);
        // 可变帧率：多数画面间隔 1/30 秒，其间有停顿。
        Check(30, 1, Enumerable.Range(0, 100).Select(i => i * 3000L + i / 5 * 5000L), false);
        // 画面太少时使用声明的帧率。
        Check(50, 1, [0, 3600], false);

        void Check(int numerator, int denominator, IEnumerable<long> times, bool interlaced)
        {
            var rate = VideoTranscodeProbe.MeasureRate(times.ToArray(), Clock, interlaced, new AVRational { num = 50, den = 1 });
            Assert.Equal((numerator, denominator), (rate.num, rate.den));
        }
    }

    [NativeRuntimeFact]
    public void PicturesOfAnotherSizeKeepTheirAspectInsideTheOutput()
    {
        var target = TranscodePictureFormat.Create(320, 180, new AVRational { num = 1, den = 1 }, null, AVPixelFormat.AV_PIX_FMT_YUV420P);
        var rows = new List<(long Time, byte Left, byte Center)>();
        using var filter = new VideoTranscodeFilter(target, deinterlace: false, Clock, (frame, time, _) =>
        {
            AVFrame* raw = frame;
            Assert.Equal((320, 180), (raw->width, raw->height));
            var row = raw->data[0] + 90 * raw->linesize[0];
            rows.Add((time, row[4], row[160]));
        });
        foreach (var (width, height, time) in ((int, int, long)[])[(320, 180, 0), (160, 120, 3600), (640, 360, 7200)])
        {
            using var frame = Frame.CreateVideo(width, height, AVPixelFormat.AV_PIX_FMT_YUV420P);
            AVFrame* raw = frame;
            for (uint plane = 0; plane < 3; plane++)
                new Span<byte>(raw->data[plane], raw->linesize[plane] * (plane == 0 ? height : height / 2)).Fill(plane == 0 ? (byte)200 : (byte)128);
            filter.Push(frame, time);
        }
        filter.Complete();
        Assert.Equal([0L, 3600, 7200], rows.Select(row => row.Time));
        Assert.All(rows, row => Assert.InRange(row.Center, 198, 202));
        Assert.InRange(rows[0].Left, 198, 202);
        Assert.InRange(rows[1].Left, 0, 20);
        Assert.InRange(rows[2].Left, 198, 202);
    }

    [NativeMediaTheory]
    [InlineData(320, 180, false)]
    [InlineData(160, 90, false)]
    [InlineData(160, 90, true)]
    public void YuvPicturesKeepTheirMatrixWhileScaling(int width, int height, bool deinterlace)
    {
        // 其中有缩放不支持换算的矩阵；中途改变时，每个画面仍带着自己的矩阵。
        AVColorSpace[] matrices =
        [
            AVColorSpace.AVCOL_SPC_UNSPECIFIED, AVColorSpace.AVCOL_SPC_IPT_C2, AVColorSpace.AVCOL_SPC_IPT_C2,
            AVColorSpace.AVCOL_SPC_BT709, AVColorSpace.AVCOL_SPC_YCGCO, AVColorSpace.AVCOL_SPC_BT2020_CL, AVColorSpace.AVCOL_SPC_ICTCP
        ];
        var target = TranscodePictureFormat.Create(width, height, default, null, AVPixelFormat.AV_PIX_FMT_YUV420P10LE);
        var output = new List<AVColorSpace>();
        using var filter = new VideoTranscodeFilter(target, deinterlace, Clock, (frame, _, _) =>
        {
            AVFrame* raw = frame;
            Assert.Equal((width, height, AVColorRange.AVCOL_RANGE_JPEG), (raw->width, raw->height, raw->color_range));
            Assert.InRange(((ushort*)raw->data[0])[raw->linesize[0] / 2 * 20 + 20], 599, 601);
            Assert.InRange(((ushort*)raw->data[1])[raw->linesize[1] / 2 * 20 + 20], 299, 301);
            output.Add(raw->colorspace);
        });
        for (var i = 0; i < matrices.Length; i++)
        {
            using var frame = Frame.CreateVideo(320, 180, AVPixelFormat.AV_PIX_FMT_YUV420P10LE);
            AVFrame* raw = frame;
            (raw->colorspace, raw->color_range) = (matrices[i], AVColorRange.AVCOL_RANGE_JPEG);
            if (deinterlace)
                raw->flags |= ffmpeg.AV_FRAME_FLAG_INTERLACED | ffmpeg.AV_FRAME_FLAG_TOP_FIELD_FIRST;
            for (uint plane = 0; plane < 3; plane++)
                new Span<ushort>(raw->data[plane], raw->linesize[plane] / 2 * (plane == 0 ? 180 : 90)).Fill(plane == 0 ? (ushort)600 : (ushort)300);
            filter.Push(frame, i * 3600);
            Assert.Equal(matrices[i], raw->colorspace);
        }
        filter.Complete();
        // 去隔行后画面数加倍，只核对矩阵出现的次序。
        Assert.Equal(deinterlace ? Order(matrices) : matrices, deinterlace ? Order(output) : output);

        static IEnumerable<AVColorSpace> Order(IReadOnlyList<AVColorSpace> items) =>
            items.Where((item, index) => index == 0 || item != items[index - 1]);
    }

    [NativeMediaFact]
    public void PalettePicturesCarryTheMatrixTheyWereConvertedWith()
    {
        var target = TranscodePictureFormat.Create(1280, 720, default, null, AVPixelFormat.AV_PIX_FMT_YUV420P);
        var frames = 0;
        using var filter = new VideoTranscodeFilter(target, deinterlace: false, Clock, (frame, _, _) =>
        {
            AVFrame* raw = frame;
            Assert.Equal((AVColorSpace.AVCOL_SPC_BT709, AVColorRange.AVCOL_RANGE_MPEG), (raw->colorspace, raw->color_range));
            Assert.InRange(raw->data[0][raw->linesize[0] * 20 + 20], 62, 64);
            frames++;
        });
        using var frame = Frame.CreateVideo(1280, 720, AVPixelFormat.AV_PIX_FMT_PAL8);
        AVFrame* source = frame;
        new Span<byte>(source->data[0], source->linesize[0] * 720).Clear();
        ((uint*)source->data[1])[0] = 0xFFFF0000;
        filter.Push(frame, 0);
        filter.Complete();
        Assert.Equal(1, frames);
    }

    [NativeMediaTheory]
    [InlineData(1280, 720, AVColorSpace.AVCOL_SPC_BT709, 63)]
    [InlineData(640, 360, AVColorSpace.AVCOL_SPC_BT470BG, 81)]
    public void RgbPicturesCarryTheMatrixTheyWereConvertedWith(int width, int height, AVColorSpace matrix, int red)
    {
        var target = TranscodePictureFormat.Create(width, height, default, null, AVPixelFormat.AV_PIX_FMT_YUV420P);
        var frames = 0;
        using var filter = new VideoTranscodeFilter(target, deinterlace: false, Clock, (frame, _, _) =>
        {
            AVFrame* raw = frame;
            Assert.Equal((matrix, AVColorRange.AVCOL_RANGE_MPEG), (raw->colorspace, raw->color_range));
            Assert.InRange(raw->data[0][raw->linesize[0] * 20 + 20], red - 1, red + 1);
            frames++;
        });
        using var frame = Frame.CreateVideo(width, height, AVPixelFormat.AV_PIX_FMT_GBRP);
        AVFrame* source = frame;
        source->colorspace = AVColorSpace.AVCOL_SPC_RGB;
        source->color_range = AVColorRange.AVCOL_RANGE_JPEG;
        // 平面依次为绿、蓝、红。
        for (uint plane = 0; plane < 3; plane++)
            new Span<byte>(source->data[plane], source->linesize[plane] * height).Fill(plane == 2 ? (byte)255 : (byte)0);
        filter.Push(frame, 0);
        filter.Complete();
        Assert.Equal(1, frames);
    }

    [NativeRuntimeFact]
    public void DolbyVisionActiveAreaFollowsTheScaledPicture()
    {
        // 与 FFmpeg 的元数据布局相同：三个偏移之后是扩展块的起始偏移、大小与数量。
        const int blocks = 64, size = 40;
        using var frame = new Frame();
        AVFrame* raw = frame;
        var buffer = FF.av_buffer_alloc(blocks + 2 * size);
        new Span<byte>(buffer->data, (int)buffer->size).Clear();
        var header = (nuint*)buffer->data;
        (header[3], header[4], *(int*)(header + 5)) = (blocks, size, 2);
        buffer->data[blocks] = 1;
        ((ushort*)(buffer->data + blocks + 4))[0] = 100;
        buffer->data[blocks + size] = 5;
        ReadOnlySpan<ushort> area = [100, 200, 276, 280];
        area.CopyTo(new Span<ushort>(buffer->data + blocks + size + 4, 4));
        var side = new AVFrameSideData
        {
            type = AVFrameSideDataType.AV_FRAME_DATA_DOVI_METADATA, data = buffer->data, size = buffer->size, buf = buffer
        };
        FFmpegException.Check(FF.av_frame_side_data_clone(&raw->side_data, &raw->nb_side_data, &side, 0));
        DolbyVisionMetadata.ScaleActiveArea(raw, 0.5, 0.25);
        var data = FF.av_frame_get_side_data(raw, AVFrameSideDataType.AV_FRAME_DATA_DOVI_METADATA)->data;
        Assert.Equal(100, ((ushort*)(data + blocks + 4))[0]);
        Assert.Equal([50, 100, 69, 70], new ReadOnlySpan<ushort>(data + blocks + size + 4, 4).ToArray());
        FF.av_buffer_unref(&buffer);
    }
}
