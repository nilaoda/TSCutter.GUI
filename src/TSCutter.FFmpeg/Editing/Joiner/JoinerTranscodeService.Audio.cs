using System;
using System.Buffers.Binary;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Editing.Joiner;

internal sealed partial class JoinerTranscodeService
{
    private sealed unsafe class AudioTrack(int slot, CancellationToken token, JoinerAudioTarget? target = null)
        : NormalizedTrack(slot, token)
    {
        private int Rate => target?.Format.Rate ?? AudioOutputChain.OutputRate;
        private int Channels => target?.Format.Channels ?? 2;
        private AVRational SampleTimeBase => new() { num = 1, den = Rate };
        private bool Packed => target?.Format.Codec == AVCodecID.AV_CODEC_ID_MP2;
        private AVSampleFormat OutputFormat => Packed ? AVSampleFormat.AV_SAMPLE_FMT_S16 : AVSampleFormat.AV_SAMPLE_FMT_FLTP;
        public int FrameSize => frameSize;
        public long Queued => queued;
        public int Delay => Encoder->initial_padding;
        private readonly Frame encoderFrame = new();
        private SwrContext* resampler;
        private AVChannelLayout sourceLayout;
        private AVSampleFormat sourceFormat;
        private int sourceRate;
        private long resamplerStart;
        private long resamplerInput;
        private long resamplerOutput;
        private float[] converted = [];
        private int frameSize;
        private int pending;
        private long queued;
        private long cutStart;
        private long cutEnd;

        public double LastPrerollTime { get; set; }
        public override double SourceEnd => Window.Start + (queued - cutStart) / (double)Rate;

        public override void OpenEncoder(AVStream* source, AVStream* destination)
        {
            var name = target?.Format.Codec switch
            {
                AVCodecID.AV_CODEC_ID_MP2 => "mp2",
                AVCodecID.AV_CODEC_ID_AC3 => "ac3",
                AVCodecID.AV_CODEC_ID_EAC3 => "eac3",
                _ => "aac"
            };
            var codec = FF.avcodec_find_encoder_by_name(name);
            if (codec == null)
                throw Unsupported(Slot, $"Audio encoder unavailable: {name}.");
            Encoder = FF.avcodec_alloc_context3(codec);
            if (Encoder == null)
                throw new OutOfMemoryException();
            Encoder->flags |= FF.AV_CODEC_FLAG_GLOBAL_HEADER;
            if (name == "aac")
                Encoder->profile = 1; // AAC LC（低复杂度档次）
            Encoder->time_base = SampleTimeBase;
            Encoder->sample_rate = Rate;
            Encoder->sample_fmt = OutputFormat;
            Encoder->bit_rate = target?.BitRate ?? 192_000;
            if (target is null)
                FF.av_channel_layout_default(&Encoder->ch_layout, Channels);
            else
            {
                Encoder->ch_layout.order = AVChannelOrder.AV_CHANNEL_ORDER_NATIVE;
                Encoder->ch_layout.nb_channels = Channels;
                Encoder->ch_layout.u.mask = target.Format.Mask;
            }
            OpenEncoder(codec, destination);
            frameSize = Encoder->frame_size;
            if (frameSize <= 0 || target is not null && (Delay < 0 || Delay > frameSize ||
                Encoder->ch_layout.u.mask != target.Format.Mask || Encoder->sample_rate != Rate ||
                target.Format.FrameSize > 0 && target.Format.FrameSize != frameSize))
                throw Unsupported(Slot, "Incompatible audio encoder configuration.");
            AVFrame* frame = encoderFrame;
            frame->format = (int)OutputFormat;
            frame->sample_rate = Rate;
            frame->nb_samples = frameSize;
            FFmpegException.Check(FF.av_channel_layout_copy(&frame->ch_layout, &Encoder->ch_layout));
            FFmpegException.Check(FF.av_frame_get_buffer(frame, 0));
        }

        private int expectedRate;
        private ulong expectedMask;

        protected override void ValidateSource(AVStream* source)
        {
            var layout = source->codecpar->ch_layout;
            if (layout.order == AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC && layout.nb_channels is 1 or 2)
                FF.av_channel_layout_default(&layout, layout.nb_channels);
            expectedMask = layout.u.mask;
            expectedRate = source->codecpar->sample_rate;
        }

        protected override void StartSegment()
        {
            LastPrerollTime = double.NegativeInfinity;
            // 补片独立启动编码器。将固有延迟对齐到完整访问单元，首个负时间戳包由补片写出端丢弃。
            if (target is not null && Delay > 0)
                queued = Delay - frameSize;
            cutStart = Samples(Window.Offset);
            cutEnd = Window.End is { } end ? Samples(Window.Offset + (end - Window.Start)) : long.MaxValue;
        }

        protected override void ProcessFrame(AVFrame* frame, long pts, AVFormatContext* output)
        {
            var time = Seconds(pts, SourceTimeBase);
            if (Window.End is { } end && time >= end)
            {
                SegmentFinished = true;
                return;
            }
            if (frame->nb_samples <= 0)
                return;
            if (frame->sample_rate <= 0 || frame->ch_layout.nb_channels <= 0 || frame->extended_data == null)
                throw Unsupported(Slot, "Invalid decoded audio parameters.");

            var position = Samples(Window.Offset + (time - Window.Start));
            var layout = frame->ch_layout;
            if (layout.order == AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC)
                FF.av_channel_layout_default(&layout, layout.nb_channels);
            if (target is not null && (frame->sample_rate != expectedRate || layout.order != AVChannelOrder.AV_CHANNEL_ORDER_NATIVE ||
                layout.u.mask != expectedMask))
                throw Unsupported(Slot, "Audio layout or sample rate changed within the patch.");
            var format = (AVSampleFormat)frame->format;
            fixed (AVChannelLayout* previous = &sourceLayout)
            {
                // MKV 的毫秒时基可能让连续音频帧的时间戳出现约一个刻度的舍入误差。按样本数计算重采样位置，
                // 只有时间戳偏差超出容差或音频参数变化时，才排空重采样器并重设起点。
                var tolerance = Math.Max(1, (long)Math.Ceiling(Seconds(1, SourceTimeBase) * Rate));
                var expected = resamplerStart + (sourceRate == 0 ? 0 : Samples(resamplerInput / (double)sourceRate));
                if (resampler == null || frame->sample_rate != sourceRate || format != sourceFormat ||
                    FF.av_channel_layout_compare(previous, &layout) != 0 || Math.Abs(position - expected) > tolerance)
                {
                    FlushSegment(output);
                    var context = resampler;
                    FFmpegException.Check(FF.swr_alloc_set_opts2(&context, &Encoder->ch_layout, OutputFormat, Rate,
                        &layout, format, frame->sample_rate, 0, null));
                    resampler = context;
                    FFmpegException.Check(FF.swr_init(resampler));
                    FFmpegException.Check(FF.av_channel_layout_copy(previous, &layout));
                    sourceFormat = format;
                    sourceRate = frame->sample_rate;
                    resamplerStart = position;
                    resamplerInput = resamplerOutput = 0;
                }
            }
            // MP4 可用末包时长标明 AAC 尾帧的有效样本数，解码仍可能返回完整帧。
            // 仅当时间戳的一个刻度对应一个样本时才按帧时长裁剪，避免因 MKV 的毫秒精度截短普通帧。
            var samples = frame->nb_samples;
            if ((long)SourceTimeBase.num * sourceRate == SourceTimeBase.den && frame->duration > 0 && frame->duration < samples)
                samples = (int)frame->duration;
            Convert(frame->extended_data, samples, output);
            resamplerInput += samples;
        }

        private void Convert(byte** data, int samples, AVFormatContext* output)
        {
            var capacity = checked((int)(FF.swr_get_delay(resampler, Rate) + (long)samples * Rate / sourceRate + 64));
            if (converted.Length < checked(capacity * Channels))
                converted = new float[capacity * Channels];
            var planes = stackalloc byte*[Channels];
            int produced;
            fixed (float* buffer = converted)
            {
                for (var channel = 0; channel < (Packed ? 1 : Channels); channel++)
                    planes[channel] = (byte*)(buffer + channel * capacity);
                produced = FFmpegException.Check(FF.swr_convert(resampler, planes, capacity, data, samples));
            }
            var position = resamplerStart + resamplerOutput;
            resamplerOutput += produced;
            var start = Math.Max(Math.Max(position, cutStart), queued);
            var end = Math.Min(position + produced, cutEnd);
            if (end <= start)
                return;

            FillSilence(start, output);
            AppendSamples((int)(start - position), (int)(end - start), capacity, output);
        }

        protected override void FlushSegment(AVFormatContext* output)
        {
            if (resampler == null)
                return;
            Convert(null, 0, output);
            FreeResampler();
        }

        public override void CompleteSegment(AVFormatContext* output, double actualEnd) =>
            FillSilence(Samples(Window.Offset + (actualEnd - Window.Start)), output);

        public void FillSilence(long end, AVFormatContext* output)
        {
            if (end - queued > (target is null ? 600L * Rate : 2L * frameSize))
                throw new RemuxExportException(RemuxExportError.NonMonotonicTimestamp, $"#{Slot + 1}: audio gap");
            while (queued < end)
                AppendSamples(0, (int)Math.Min(end - queued, frameSize), 0, output);
        }

        // 整轨转换时跨片段累积样本；局部修补时每段单独处理编码延迟和尾帧。
        // stride 为 0 表示补静音；MP2 使用交错的 16 位样本，其余编码器使用平面浮点样本。
        private void AppendSamples(int first, int count, int stride, AVFormatContext* output)
        {
            AVFrame* frame = encoderFrame;
            while (count > 0)
            {
                Token.ThrowIfCancellationRequested();
                if (pending == 0)
                    FFmpegException.Check(FF.av_frame_make_writable(frame));
                var size = Math.Min(frameSize - pending, count);
                var bytesPerSample = Packed ? Channels * sizeof(short) : sizeof(float);
                for (var channel = 0; channel < (Packed ? 1 : Channels); channel++)
                {
                    var destination = new Span<byte>(frame->extended_data[channel] + pending * bytesPerSample, size * bytesPerSample);
                    if (stride == 0)
                        destination.Clear();
                    else
                        System.Runtime.InteropServices.MemoryMarshal.AsBytes(converted.AsSpan())
                            .Slice((channel * stride + first) * bytesPerSample, destination.Length).CopyTo(destination);
                }
                queued += size;
                pending += size;
                if (pending == frameSize)
                    SendPending(output);
                first += size;
                count -= size;
            }
        }

        private void SendPending(AVFormatContext* output)
        {
            AVFrame* frame = encoderFrame;
            frame->nb_samples = pending;
            frame->duration = pending;
            frame->pts = queued - pending;
            Encode(frame, output);
            pending = 0;
        }

        public override void Finish(AVFormatContext* output)
        {
            if (pending != 0 && target is null)
                SendPending(output);
            base.Finish(output);
        }

        protected override void PrepareEncodedPacket(AVPacket* packet)
        {
            // MP4 用样本时长记录末帧的有效长度；Matroska 还需用 DiscardPadding 标明要丢弃的填充。
            if (packet->pts < 0 || packet->duration <= 0 || packet->duration >= frameSize || packet->pts + packet->duration != queued)
                return;
            var sideData = FF.av_packet_new_side_data(packet, AVPacketSideDataType.AV_PKT_DATA_SKIP_SAMPLES, 10);
            if (sideData == null)
                throw new OutOfMemoryException();
            var skipSamples = new Span<byte>(sideData, 10);
            skipSamples.Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(skipSamples[4..], (uint)(frameSize - packet->duration));
        }

        private void FreeResampler()
        {
            var context = resampler;
            FF.swr_free(&context);
            resampler = null;
            fixed (AVChannelLayout* layout = &sourceLayout)
                FF.av_channel_layout_uninit(layout);
        }

        private long Samples(double duration) => ToTicks(duration, SampleTimeBase);

        public override void Dispose()
        {
            FreeResampler();
            encoderFrame.Dispose();
            base.Dispose();
        }
    }
}
