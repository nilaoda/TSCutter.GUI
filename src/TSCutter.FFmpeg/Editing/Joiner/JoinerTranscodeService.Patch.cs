using System;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Editing.Joiner;

internal sealed partial class JoinerTranscodeService
{
    internal static unsafe bool SupportsAudioPatch(JoinerAudioTarget target, CancellationToken token)
    {
        var format = target.Format;
        if (format.Rate is not (32000 or 44100 or 48000) ||
            format.Codec is not (AVCodecID.AV_CODEC_ID_AC3 or AVCodecID.AV_CODEC_ID_EAC3 or
                AVCodecID.AV_CODEC_ID_MP2 or AVCodecID.AV_CODEC_ID_AAC) ||
            format.Mask is not (4 or 3 or 0x3f or 0x60f) ||
            format.Codec == AVCodecID.AV_CODEC_ID_AAC && (format.Profile != 1 || format.Mask == 0x60f))
            return false;
        using var probe = new AudioTrack(target.Slot, token, target);
        try
        {
            probe.OpenEncoder(null, null);
            return true;
        }
        catch (Exception error) when (error is FFmpegException or RemuxExportException)
        {
            return false;
        }
    }

    // 每个补片独立排空编解码器。输出时间以补片起点为零，只交付完整的目标音频帧。
    internal sealed unsafe class AudioPatch : IDisposable
    {
        private readonly AudioTrack track;
        private readonly long length;
        private readonly long samples;
        private readonly EncodedPacketHandler write;
        private long delivered;
        private bool finished;

        public AudioPatch(JoinerAudioTarget target, AVStream* source, double start, double end,
            EncodedPacketHandler write, CancellationToken token)
        {
            this.write = write;
            track = new AudioTrack(target.Slot, token, target) { PatchOutput = Emit };
            try
            {
                track.OpenEncoder(source, null);
                track.BeginSegment(source, new SegmentWindow(start, end, 0, false, false));
                samples = (long)Math.Round((end - start) * target.Format.Rate);
                length = (samples + track.FrameSize - 1) / track.FrameSize * track.FrameSize;
                if (samples < track.FrameSize)
                    throw Unsupported(target.Slot, "Audio patch shorter than one access unit.");
            }
            catch
            {
                track.Dispose();
                throw;
            }
        }

        public void Decode(AVPacket* packet)
        {
            if ((packet->flags & ffmpeg.AV_PKT_FLAG_CORRUPT) != 0)
                throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, "damaged audio patch");
            track.Decode(packet, null);
        }

        public void Finish()
        {
            if (finished)
                return;
            finished = true;
            track.EndSegment(null);
            if (track.Queued <= 0 || samples - track.Queued > track.FrameSize)
                throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, "incomplete audio patch");
            // 编码器延迟可能小于一帧。补足最后一次输入，截掉负时间戳的预滚和超出范围的尾帧。
            track.FillSilence(length + track.Delay, null);
            track.Finish(null);
            if (delivered != length)
                throw new FrameAccurateExportException(FrameAccurateExportError.EncodeFailed, "missing audio patch packets");
        }

        private void Emit(AVPacket* packet)
        {
            if (packet->pts < 0 || packet->pts >= length)
                return;
            if (packet->pts != delivered || packet->dts != packet->pts)
                throw new FrameAccurateExportException(FrameAccurateExportError.NonMonotonicTimestamp, "audio patch");
            packet->duration = track.FrameSize;
            delivered += track.FrameSize;
            FF.av_packet_side_data_free(&packet->side_data, &packet->side_data_elems);
            write(packet);
        }

        public void Dispose() => track.Dispose();
    }
}
