using System;
using System.Collections.Generic;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Media.Colors;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Editing.Joiner;

internal sealed partial class JoinerTranscodeService
{
    private static unsafe bool IsSupportedVideo(AVStream* stream)
    {
        if (stream == null || (stream->disposition & (1 << 10)) != 0)
            return false;
        var codec = stream->codecpar;
        // 不缩放画面、不转换色彩空间，也不去隔行；带显示矩阵、杜比视界等配置的视频不支持此转码方式。
        return codec->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO &&
            codec->codec_id is AVCodecID.AV_CODEC_ID_H264 or AVCodecID.AV_CODEC_ID_HEVC &&
            codec->format == (int)AVPixelFormat.AV_PIX_FMT_YUV420P &&
            codec->width > 0 && codec->height > 0 && (codec->width & 1) == 0 && (codec->height & 1) == 0 &&
            codec->field_order is AVFieldOrder.AV_FIELD_PROGRESSIVE or AVFieldOrder.AV_FIELD_UNKNOWN &&
            IsSdr(codec->color_trc) && codec->nb_coded_side_data == 0 && FF.avcodec_find_decoder(codec->codec_id) != null;
    }

    private static bool IsSdr(AVColorTransferCharacteristic transfer) =>
        transfer is not (AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084 or AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67);

    internal readonly unsafe record struct VideoFormat(int Width, int Height, AVRational Aspect, AVColorRange Range,
        AVColorPrimaries Primaries, AVColorTransferCharacteristic Transfer, AVColorSpace Space, AVChromaLocation Chroma)
    {
        public static VideoFormat From(AVStream* input)
        {
            var codec = input->codecpar;
            var aspect = ValidAspect(input->sample_aspect_ratio) ? input->sample_aspect_ratio : codec->sample_aspect_ratio;
            return new(codec->width, codec->height, ValidAspect(aspect) ? aspect : new AVRational { num = 1, den = 1 },
                LimitedIfUnspecified(codec->color_range), codec->color_primaries, codec->color_trc, codec->color_space, codec->chroma_location);
        }

        public bool Matches(VideoFormat other) => Width == other.Width && Height == other.Height && SameAspect(Aspect, other.Aspect) &&
            Range == other.Range && Primaries == other.Primaries && Transfer == other.Transfer && Space == other.Space && Chroma == other.Chroma;

        public bool Matches(AVFrame* frame) => Width == frame->width && Height == frame->height &&
            (!ValidAspect(frame->sample_aspect_ratio) || SameAspect(Aspect, frame->sample_aspect_ratio)) &&
            Range == LimitedIfUnspecified(frame->color_range) && Primaries == frame->color_primaries &&
            Transfer == frame->color_trc && Space == frame->colorspace && Chroma == frame->chroma_location;

        private static bool ValidAspect(AVRational value) => value.num > 0 && value.den > 0;
        private static bool SameAspect(AVRational a, AVRational b) => (long)a.num * b.den == (long)b.num * a.den;
        // yuv420p 未标明色彩范围时，按有限范围处理。
        private static AVColorRange LimitedIfUnspecified(AVColorRange value) => value == AVColorRange.AVCOL_RANGE_UNSPECIFIED
            ? AVColorRange.AVCOL_RANGE_MPEG : value;
    }

    private sealed unsafe class VideoTrack(int slot, CancellationToken token) : NormalizedTrack(slot, token)
    {
        private readonly Frame pending = new();
        private readonly Dictionary<long, long> durations = [];
        private VideoFormat format;
        private double? pendingTime;
        private double sourceEnd;
        private double defaultDuration;
        private long startPts;
        private long? endPts;
        private bool firstFrame;

        public override double SourceEnd => sourceEnd;

        public override void OpenEncoder(AVStream* source, AVStream* destination)
        {
            var codec = FF.avcodec_find_encoder_by_name("libx264");
            if (codec == null)
                throw Unsupported(Slot, "H.264 encoder unavailable (libx264).");
            Encoder = FF.avcodec_alloc_context3(codec);
            if (Encoder == null)
                throw new OutOfMemoryException();
            format = VideoFormat.From(source);
            Encoder->width = format.Width;
            Encoder->height = format.Height;
            Encoder->sample_aspect_ratio = format.Aspect;
            Encoder->color_range = format.Range;
            Encoder->color_primaries = format.Primaries;
            Encoder->color_trc = format.Transfer;
            Encoder->colorspace = format.Space;
            Encoder->chroma_sample_location = format.Chroma;
            Encoder->field_order = AVFieldOrder.AV_FIELD_PROGRESSIVE;
            Encoder->pix_fmt = AVPixelFormat.AV_PIX_FMT_YUV420P;
            Encoder->time_base = new AVRational { num = 1, den = 90_000 };
            Encoder->framerate = FrameAccurateVideoEncoder.FrameRate(source);
            Encoder->gop_size = (int)Math.Clamp(Math.Round(2.0 * Encoder->framerate.num / Encoder->framerate.den), 1, 600);
            Encoder->max_b_frames = 0;
            Encoder->flags |= FF.AV_CODEC_FLAG_GLOBAL_HEADER;
            FFmpegException.Check(FF.av_opt_set(Encoder->priv_data, "preset", "fast", 0));
            FFmpegException.Check(FF.av_opt_set(Encoder->priv_data, "crf", "18", 0));
            FFmpegException.Check(FF.av_opt_set(Encoder->priv_data, "tune", "zerolatency", 0));
            FFmpegException.Check(FF.av_opt_set(Encoder->priv_data, "x264-params", "force-cfr=0:open-gop=0", 0));
            FFmpegException.Check(FF.av_opt_set(Encoder->priv_data, "forced-idr", "1", 0));
            OpenEncoder(codec, destination);
            destination->sample_aspect_ratio = format.Aspect;
            destination->avg_frame_rate = default; // 按源帧的显示时间保留实际帧间隔，支持可变帧率。
        }

        protected override void ValidateSource(AVStream* source)
        {
            if (!IsSupportedVideo(source) || !format.Matches(VideoFormat.From(source)))
                throw Unsupported(Slot, "Normalized video must have matching dimensions, display aspect ratio and SDR color parameters.");
            var rate = FrameAccurateVideoEncoder.FrameRate(source);
            defaultDuration = rate.den / (double)rate.num;
        }

        protected override void StartSegment()
        {
            firstFrame = true;
            sourceEnd = Window.Start;
            startPts = ToTicks(Window.Start, SourceTimeBase);
            endPts = Window.End is { } end ? ToTicks(end, SourceTimeBase) : null;
        }

        protected override void ProcessFrame(AVFrame* frame, long pts, AVFormatContext* output)
        {
            var time = Seconds(pts, SourceTimeBase);
            // 帧精确模式下按整数 PTS 判断边界，避免把相对时间换算为源时间时引入浮点误差。
            if (Window.ExactVideo ? pts < startPts : time < Window.Start)
                return;
            if (pendingTime is not null)
                SendPending(time, output);
            if (Window.ExactVideo ? endPts is { } endTick && pts >= endTick : Window.End is { } end && time >= end)
            {
                // 明确选中视频末帧时应解码至文件末尾。若截止时间之后仍有画面，说明末帧判断有误，停止导出以免漏帧。
                if (Window.EndAtVideoEof)
                    throw new RemuxExportException(RemuxExportError.InvalidBoundary, $"#{Slot + 1}");
                SegmentFinished = true;
                return;
            }
            // 不能用后续画面代替缺失的首帧。帧精确模式要求首帧 PTS 完全匹配，其他模式允许最多 2 ms 的取整误差。
            if (firstFrame && (Window.ExactVideo ? pts != startPts : time - Window.Start > 0.002))
                throw new RemuxExportException(RemuxExportError.InvalidBoundary, $"#{Slot + 1}");
            if ((frame->flags & ffmpeg.AV_FRAME_FLAG_CORRUPT) != 0 || frame->decode_error_flags != 0)
                throw Unsupported(Slot, "The decoder marked a retained video frame as corrupt.");
            if (frame->format != (int)AVPixelFormat.AV_PIX_FMT_YUV420P || !format.Matches(frame) ||
                (frame->flags & FF.AV_FRAME_FLAG_INTERLACED) != 0 || frame->repeat_pict != 0 || HdrFrameMetadata.HasDolbyVision(frame) ||
                FF.av_frame_get_side_data(frame, AVFrameSideDataType.AV_FRAME_DATA_MASTERING_DISPLAY_METADATA) != null ||
                FF.av_frame_get_side_data(frame, AVFrameSideDataType.AV_FRAME_DATA_CONTENT_LIGHT_LEVEL) != null ||
                FF.av_frame_get_side_data(frame, AVFrameSideDataType.AV_FRAME_DATA_DYNAMIC_HDR_PLUS) != null ||
                FF.av_frame_get_side_data(frame, AVFrameSideDataType.AV_FRAME_DATA_DYNAMIC_HDR_VIVID) != null ||
                FF.av_frame_get_side_data(frame, AVFrameSideDataType.AV_FRAME_DATA_DISPLAYMATRIX) != null)
                throw Unsupported(Slot, "Unsupported decoded video parameters.");
            FFmpegException.Check(FF.av_frame_ref(pending, frame));
            pendingTime = time;
        }

        protected override void FlushSegment(AVFormatContext* output)
        {
            if (pendingTime is { } time)
            {
                AVFrame* frame = pending;
                var end = Window.EndAtVideoEof && Window.End is { } explicitEnd
                    ? explicitEnd : time + (frame->duration > 0 ? Seconds(frame->duration, SourceTimeBase) : defaultDuration);
                SendPending(end, output);
            }
            if (firstFrame)
                throw new RemuxExportException(RemuxExportError.NoPackets, $"#{Slot + 1}");
        }

        private void SendPending(double end, AVFormatContext* output)
        {
            var time = pendingTime!.Value;
            end = Math.Min(end, Window.End ?? double.PositiveInfinity);
            AVFrame* frame = pending;
            frame->pts = ToTicks(Window.Offset + (time - Window.Start), Encoder->time_base);
            frame->duration = ToTicks(Window.Offset + (end - Window.Start), Encoder->time_base) - frame->pts;
            if (frame->duration <= 0 || !durations.TryAdd(frame->pts, frame->duration))
                throw new RemuxExportException(RemuxExportError.NonMonotonicTimestamp, $"#{Slot + 1}");
            frame->pict_type = firstFrame ? AVPictureType.AV_PICTURE_TYPE_I : AVPictureType.AV_PICTURE_TYPE_NONE;
            frame->flags &= ~FF.AV_FRAME_FLAG_KEY;
            frame->time_base = Encoder->time_base;
            Encode(frame, output);
            firstFrame = false;
            sourceEnd = end;
            pending.Unref();
            pendingTime = null;
        }

        protected override void PrepareEncodedPacket(AVPacket* packet)
        {
            if (!durations.Remove(packet->pts, out var duration))
                throw new RemuxExportException(RemuxExportError.MissingTimestamp, $"#{Slot + 1}");
            packet->duration = duration;
        }

        public override void Dispose()
        {
            pending.Dispose();
            base.Dispose();
        }
    }
}
