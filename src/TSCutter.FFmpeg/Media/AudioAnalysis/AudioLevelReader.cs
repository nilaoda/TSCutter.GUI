using System;
using System.IO;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Media.DolbyE;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

/// <summary>
/// 一段时间内一条音轨的峰值：从视频时间轴上的 <see cref="Start"/> 秒起，每格 <see cref="BucketSeconds"/> 秒，
/// 每格为该时段内各声道采样绝对值的最大值（满刻度为 1）；没有音频采样的格为 NaN。
/// <see cref="DolbyE"/> 为真时音轨承载杜比 E，峰值取所有声道组。
/// </summary>
internal sealed record AudioLevels(double Start, double BucketSeconds, float[] Peaks, bool DolbyE);

/// <summary>
/// 读取视频时间轴上一段时间的音频峰值，读法与桌面端导航条波形相同：按视频流定位到范围之前，只解码所选音轨，
/// 视频包只用来判断读到了哪里，读取量不超过所请求的范围前后各多读的一点。承载杜比 E 的 302M 音轨按杜比 E 解码。
/// </summary>
internal static class AudioLevelReader
{
    // 复用时音频与同一时刻的视频在文件中的位置可能错开约一秒，范围前后各多读一些。
    private const double MarginSeconds = 1.5;
    private const int MaxInvalidPackets = 16;

    /// <summary>运行库能否解码这条音轨：能打开它的解码器，或它承载杜比 E 且杜比 E 解码器可用。</summary>
    public static bool CanDecode(MediaStream stream)
    {
        using var decoder = AudioDecoder.TryOpen(stream);
        if (decoder is not null)
            return true;
        using var dolbyE = DolbyEDecoder.TryCreate(stream, headersOnly: true);
        return dolbyE is not null;
    }

    /// <summary>
    /// 读取第 <paramref name="audioIndex"/> 条流在 [start, end) 秒（视频时间轴）的峰值，分成 <paramref name="buckets"/> 格。
    /// 运行库打不开该音轨的解码器时抛出 <see cref="InvalidDataException"/>。
    /// </summary>
    public static AudioLevels Read(MediaClipIndex index, int audioIndex, double start, double end, int buckets,
        CancellationToken token)
    {
        if (!(end > start) || buckets <= 0)
            throw new ArgumentOutOfRangeException(nameof(end));
        using var input = MediaInputFile.Open(index.SourcePath, () => token.IsCancellationRequested);
        input.LoadStreamInfo();
        var video = input.Streams[index.VideoIndex];
        var audio = input.Streams[audioIndex];
        using var decoder = AudioDecoder.TryOpen(audio);
        using var dolbyE = DolbyEDecoder.TryCreate(audio);
        if (decoder is null && dolbyE is null)
            throw new InvalidDataException(
                $"No decoder for the {audio.Codecpar?.CodecName ?? "unknown"} audio track is available.");

        var origin = index.OriginPts * index.TimeBase.num / (double)index.TimeBase.den;
        var bucketSeconds = (end - start) / buckets;
        var peaks = new float[buckets];
        Array.Fill(peaks, float.NaN);
        var carriesDolbyE = false;
        double? next = null;

        double Seconds(long pts, AVRational timeBase) => pts * timeBase.num / (double)timeBase.den - origin;

        // 认出杜比 E 之前按 PCM 解出的是杜比 E 数据，不是声音：丢弃，此后只按杜比 E 记录。
        void UseDolbyE()
        {
            if (carriesDolbyE)
                return;
            carriesDolbyE = true;
            Array.Fill(peaks, float.NaN);
        }

        unsafe void Accumulate(Frame decoded)
        {
            AVFrame* frame = decoded;
            var pts = frame->best_effort_timestamp != FF.AV_NOPTS_VALUE ? frame->best_effort_timestamp : frame->pts;
            var rate = frame->sample_rate;
            var samples = frame->nb_samples;
            if (rate <= 0 || samples <= 0)
                return;
            // 一个包含多帧时（例如探测时没有读到音轨参数，整个 PES 作为一个包）只有第一帧带时间戳，其余接在上一帧之后。
            double first;
            if (pts != FF.AV_NOPTS_VALUE)
                first = Seconds(pts, audio.TimeBase);
            else if (next is { } following)
                first = following;
            else
                return;
            next = first + samples / (double)rate;
            var bucket = Math.Max(0, (int)Math.Floor((first - start) / bucketSeconds));
            for (; bucket < buckets; bucket++)
            {
                var from = (int)Math.Ceiling((start + bucket * bucketSeconds - first) * rate);
                var to = (int)Math.Ceiling((start + (bucket + 1) * bucketSeconds - first) * rate);
                if (from >= samples)
                    break;
                from = Math.Max(0, from);
                if (to <= from)
                    continue;
                var peak = (float)AudioSamplePeak.Of(decoded, from, to - from);
                ref var slot = ref peaks[bucket];
                if (float.IsNaN(slot) || peak > slot)
                    slot = peak;
            }
        }

        var videoBase = video.TimeBase;
        input.SeekFrame((long)Math.Floor((start - MarginSeconds + origin) * videoBase.den / videoBase.num), video.Index);
        var stopAt = end + MarginSeconds;
        var invalid = 0;
        using var frame = new Frame();
        foreach (var packet in input.ReadPackets())
        {
            token.ThrowIfCancellationRequested();
            if (packet.StreamIndex == video.Index)
            {
                if (packet.Pts != FF.AV_NOPTS_VALUE && Seconds(packet.Pts, videoBase) > stopAt)
                    break;
                continue;
            }
            if (packet.StreamIndex != audio.Index)
                continue;
            if (packet.Pts != FF.AV_NOPTS_VALUE && Seconds(packet.Pts, audio.TimeBase) > stopAt)
                break;
            dolbyE?.Decode(packet, (decoded, _) =>
            {
                UseDolbyE();
                Accumulate(decoded);
            });
            if (dolbyE is { HeaderCount: > 0 })
                UseDolbyE();
            if (decoder is null || carriesDolbyE)
                continue;
            try
            {
                foreach (var decoded in decoder.DecodePacket(packet, frame, preserveRemainingOutput: true))
                    Accumulate(decoded);
                invalid = 0;
            }
            catch (FFmpegException exception) when (exception.ErrorCode == FF.AVERROR_INVALIDDATA
                                                    && ++invalid < MaxInvalidPackets)
            {
                // 定位可能落在音频 PES 中间；丢弃无法解码的残包，后续完整包仍可恢复。
            }
        }
        token.ThrowIfCancellationRequested();
        return new AudioLevels(start, bucketSeconds, peaks, carriesDolbyE);
    }
}
