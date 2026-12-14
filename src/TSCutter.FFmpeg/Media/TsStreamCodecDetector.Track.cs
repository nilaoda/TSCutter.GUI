using System;
using System.Collections.Generic;
using System.Linq;

namespace TSCutter.FFmpeg.Media;

public static partial class TsStreamCodecDetector
{
    private sealed class Track(int sampleSize)
    {
        private byte[]? sample;
        private int lastProbeLength;
        private readonly byte[] header = new byte[9];
        private readonly byte[] previousPacket = new byte[TsPacket.Size];
        private readonly HashSet<(TsRemuxStreamCodec Codec, TsMpegAudioLayer? Layer)> codecs = [];
        private int sampleLength;
        private int lastCounter = -1;
        private bool hasPes;
        private int headerLength;
        private int optionalRemaining;
        private int bodyRemaining;
        private int privatePesStart = -1;
        private TsRemuxSubtitlePage? subtitlePage;
        private bool multiplePages;
        private bool scrambled;
        private bool hasPayload;

        public void Process(ReadOnlySpan<byte> packet, TsPacketInfo info)
        {
            if (scrambled)
                return;
            if (info.IsValid && !info.TransportError && info.HasPayload &&
                lastCounter == info.ContinuityCounter && packet.SequenceEqual(previousPacket))
                return;
            if (!info.IsValid || info.TransportError || info.Discontinuity)
            {
                BreakContinuity();
                if (!info.IsValid || info.TransportError)
                    return;
            }
            if (!info.HasPayload)
                return;
            hasPayload = true;
            if (info.ScramblingControl != 0)
            {
                scrambled = true;
                BreakContinuity();
                return;
            }
            if (lastCounter >= 0 && info.ContinuityCounter != ((lastCounter + 1) & 15))
                BreakContinuity();
            lastCounter = info.ContinuityCounter;
            packet.CopyTo(previousPacket);

            if (info.PayloadStart)
            {
                if (hasPes && (headerLength < 9 || optionalRemaining != 0 || bodyRemaining > 0))
                    FlushSample();
                privatePesStart = sampleLength;
                hasPes = true;
                headerLength = 0;
                optionalRemaining = 0;
                bodyRemaining = 0;
            }
            if (!hasPes)
                return;
            var payload = packet[info.PayloadOffset..];
            if (headerLength < header.Length)
            {
                var copied = Math.Min(header.Length - headerLength, payload.Length);
                payload[..copied].CopyTo(header.AsSpan(headerLength));
                headerLength += copied;
                payload = payload[copied..];
                if (headerLength < header.Length)
                    return;
                if (!header.AsSpan(0, 3).SequenceEqual((ReadOnlySpan<byte>)[0, 0, 1]) ||
                    header[3] is not (>= 0xC0 and <= 0xEF or 0xBD or 0xFD) ||
                    (header[6] & 0xC0) != 0x80)
                {
                    BreakContinuity();
                    return;
                }
                if ((header[6] & 0x30) != 0)
                {
                    scrambled = true;
                    BreakContinuity();
                    return;
                }
                optionalRemaining = header[8];
                var length = (header[4] << 8) | header[5];
                bodyRemaining = length == 0 ? -1 : length - 3 - optionalRemaining;
                if (length != 0 && bodyRemaining < 0)
                {
                    BreakContinuity();
                    return;
                }
            }
            var skipped = Math.Min(optionalRemaining, payload.Length);
            optionalRemaining -= skipped;
            payload = payload[skipped..];
            if (optionalRemaining > 0)
                return;
            if (bodyRemaining >= 0)
            {
                payload = payload[..Math.Min(bodyRemaining, payload.Length)];
                bodyRemaining -= payload.Length;
            }
            if (payload.IsEmpty)
                return;
            sample ??= new byte[sampleSize + ProbePadding];
            while (!payload.IsEmpty)
            {
                var copied = Math.Min(sampleSize - sampleLength, payload.Length);
                payload[..copied].CopyTo(sample.AsSpan(sampleLength));
                sampleLength += copied;
                payload = payload[copied..];
                if (sampleLength == sampleSize)
                {
                    if (bodyRemaining == 0 && payload.IsEmpty)
                        CheckPrivatePes();
                    if (sampleLength < sampleSize)
                        return;
                    privatePesStart = -1;
                    ObserveSample();
                    // 保留窗口尾部，参数集或音频帧跨过采样边界时仍能完整参与下一次探测。
                    var overlap = Math.Min(32 * 1024, sampleSize / 4);
                    sample.AsSpan(sampleLength - overlap, overlap).CopyTo(sample);
                    sampleLength = overlap;
                    lastProbeLength = overlap;
                }
            }
            if (bodyRemaining == 0)
                CheckPrivatePes();
        }

        private void CheckPrivatePes()
        {
            if (header[3] != 0xBD || privatePesStart < 0 || sample is null)
                return;
            var body = sample.AsSpan(privatePesStart, sampleLength - privatePesStart);
            if (ReadSubtitlePes(body, out var page, out var ambiguous) is not { } codec)
                return;
            codecs.Add((codec, null));
            multiplePages |= ambiguous || (page.HasValue && subtitlePage.HasValue && page != subtitlePage);
            subtitlePage ??= page;
            // 完整字幕 PES 已单独验证，避免把位图、填充字节等当作音视频帧再次探测。
            sampleLength = privatePesStart;
            lastProbeLength = 0;
        }

        public bool CheckSample()
        {
            // 低码率音频无需等到缓存写满。证据不足时按倍数增加样本，避免反复探测同一段数据。
            if (codecs.Count == 0 && sampleLength >= Math.Max(4096, lastProbeLength * 2))
                ObserveSample();
            // 图文电视的普通行可能先于字幕页头出现，继续等待页号，仍受总读取上限约束。
            if (scrambled || codecs.Count > 1)
                return true;
            return codecs.Count == 1 && (subtitlePage.HasValue || !codecs.Contains((TsRemuxStreamCodec.DvbTeletext, null)));
        }

        public TsCodecDetectionResult Complete()
        {
            FlushSample();
            if (scrambled)
                return new(TsCodecDetectionStatus.Scrambled, null);
            if (codecs.Count > 1)
                return new(TsCodecDetectionStatus.ConflictingCodecs, null);
            if (codecs.Count == 1)
            {
                var (codec, layer) = codecs.Single();
                return new(TsCodecDetectionStatus.Detected, codec, layer, multiplePages ? null : subtitlePage);
            }
            return new(hasPayload ? TsCodecDetectionStatus.Unknown : TsCodecDetectionStatus.NoPayload, null);
        }

        private void BreakContinuity()
        {
            FlushSample();
            hasPes = false;
            lastCounter = -1;
        }

        private void FlushSample()
        {
            ObserveSample();
            sampleLength = 0;
            lastProbeLength = 0;
        }

        private void ObserveSample()
        {
            if (sample is null || sampleLength < 32 || sampleLength == lastProbeLength || scrambled || codecs.Count > 1)
                return;
            lastProbeLength = sampleLength;
            var detected = Probe(sample, sampleLength);
            if (detected is { } codec)
                codecs.Add((codec, null));
            if (detected is null || TsStreamTypes.IsAudio((byte)detected.Value))
                ObserveAudioFrames(sample.AsSpan(0, sampleLength), codecs);
        }
    }
}
