using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Media;
using static TSCutter.FFmpeg.Editing.Joiner.JoinerExportFailure;

namespace TSCutter.FFmpeg.Editing.Joiner;

internal static partial class JoinerExportService
{
    // 解码部分 AVS3 码流时，libuavs3d 只输出 I 帧，FFmpeg 却不报错。因此要从实际入点抽查，不能只看编码档次或首帧。
    private static unsafe void VerifyAvs3Decoding(string path, int videoIndex, long firstPts, CancellationToken token)
    {
        const int samplePictures = 32;
        const int maxVideoPackets = 256; // 包含从前一个关键帧开始的预读。
        const int maxPackets = 4096;
        token.ThrowIfCancellationRequested();
        try
        {
            using var input = MediaInputFile.Open(path, () => token.IsCancellationRequested);
            input.LoadStreamInfo();
            if ((uint)videoIndex >= input.Streams.Count || !TimelinePts.IsUsable(firstPts, transportStream: false))
                throw InvalidProofWindow(path, "The selected AVS3 video or its start time is unavailable.");
            var video = input.Streams[videoIndex];
            if (video.Codecpar is not { CodecId: AVCodecID.AV_CODEC_ID_AVS3 } parameters)
                throw InvalidProofWindow(path, "The selected AVS3 video track is unavailable.");
            if (firstPts != video.StartTime)
                input.SeekFrame(firstPts, videoIndex);

            using var decoder = new CodecContext(Codec.FindDecoderById(parameters.CodecId));
            decoder.FillParameters(parameters);
            decoder.PacketTimeBase = video.TimeBase;
            decoder.ThreadCount = 1;
            decoder.Open();
            using var frame = new Frame();
            var pending = new Dictionary<long, bool>();
            var packets = 0;
            var videoPackets = 0;
            var expected = 0;
            var decoded = 0;
            var lastDecodedPts = TimelinePts.None;
            long bytes = 0;
            foreach (var packet in input.ReadPackets())
            {
                token.ThrowIfCancellationRequested();
                AVPacket* raw = packet;
                bytes += raw->size;
                if (++packets > maxPackets || bytes > JoinerVideoVerification.MaxComparisonBytes)
                    throw InvalidProofWindow(path, "The AVS3 probe exceeds its packet or byte budget.");
                if (packet.StreamIndex != videoIndex)
                    continue;
                if (++videoPackets > maxVideoPackets || packet.Pts == TimelinePts.None ||
                    (packet.Flags & ffmpeg.AV_PKT_FLAG_CORRUPT) != 0)
                    throw InvalidProofWindow(path, "The AVS3 probe cannot establish a reliable video packet window.");

                // MP4/MKV 按包建立画面索引。解码顺序可能与显示顺序不同，按 PTS 逐帧核对关键帧标志。
                if (packet.Pts >= firstPts)
                {
                    if (!pending.TryAdd(packet.Pts, (packet.Flags & ffmpeg.AV_PKT_FLAG_KEY) != 0))
                        throw InvalidProofWindow(path, "The AVS3 probe contains duplicate video timestamps.");
                    expected++;
                }
                Receive(packet);
                if (expected == samplePictures)
                    break;
            }

            // 即使短片只有一个 I 帧，也要排空解码器；全 I 帧素材不要求解出非关键帧。
            token.ThrowIfCancellationRequested();
            Receive(null);
            token.ThrowIfCancellationRequested();
            if (lastDecodedPts == TimelinePts.None || pending.Count != 0)
                throw InvalidProofWindow(path, "The AVS3 decoder did not return all expected sample pictures.");

            void Receive(Packet? packet)
            {
                foreach (var picture in decoder.DecodePacket(packet, frame, preserveRemainingOutput: true))
                {
                    token.ThrowIfCancellationRequested();
                    AVFrame* raw = picture;
                    var pts = picture.Pts != TimelinePts.None ? picture.Pts : picture.BestEffortTimestamp;
                    if (++decoded > maxVideoPackets || pts == TimelinePts.None || raw->decode_error_flags != 0 ||
                        (picture.Flags & ffmpeg.AV_FRAME_FLAG_CORRUPT) != 0 || picture.Width <= 0 || picture.Height <= 0)
                        throw InvalidProofWindow(path, "The AVS3 decoder returned an unverifiable picture.");
                    if (pts < firstPts)
                        continue;
                    if (lastDecodedPts == TimelinePts.None ? pts != firstPts : pts <= lastDecodedPts)
                        throw InvalidProofWindow(path, "The decoded AVS3 sample does not follow the selected presentation timeline.");
                    if (!pending.Remove(pts, out var key) || key != ((picture.Flags & ffmpeg.AV_FRAME_FLAG_KEY) != 0))
                        throw InvalidProofWindow(path, "The decoded AVS3 picture does not match the expected timestamp and frame type.");
                    lastDecodedPts = pts;
                }
            }
        }
        catch (Exception error) when (error is FFmpegException or DecoderUnavailableException or IOException or
            UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            token.ThrowIfCancellationRequested();
            throw WithJoinerError(new InvalidDataException($"{path}: AVS3 decoding could not be verified.", error),
                JoinerExportError.VideoVerificationUnavailable, path);
        }
    }
}
