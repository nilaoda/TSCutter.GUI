using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Muxing;
using FF = TSCutter.FFmpeg.NativeMethods;
using static TSCutter.FFmpeg.Editing.Joiner.JoinerExportFailure;

namespace TSCutter.FFmpeg.Editing.Joiner;

internal static partial class JoinerExportService
{
    private sealed record AudioCandidate(int Entry, int Index, JoinerAudioFormat Format, long BitRate, long Duration90k)
    {
        public static unsafe AudioCandidate From(MediaStream stream, int entry, long duration)
        {
            AVStream* raw = stream;
            var p = raw->codecpar;
            var layout = p->ch_layout;
            if (layout.order == AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC && layout.nb_channels is 1 or 2)
                FF.av_channel_layout_default(&layout, layout.nb_channels);
            var mask = layout.order == AVChannelOrder.AV_CHANNEL_ORDER_NATIVE ? layout.u.mask : 0;
            var config = Convert.ToHexString(new ReadOnlySpan<byte>(p->extradata, p->extradata_size));
            var format = new JoinerAudioFormat(p->codec_id, p->sample_rate, layout.nb_channels, mask, p->profile,
                p->frame_size, config);
            return new(entry, stream.Index, format, p->bit_rate, duration);
        }
    }

    private static bool NeedsAudioRepair(SourceTracks reference, SourceTracks tracks, string container)
    {
        for (var slot = 1; slot < tracks.Tracks.Length; slot++)
        {
            var stream = tracks.Tracks[slot];
            if (stream.Codecpar is { CodecType: AVMediaType.AVMEDIA_TYPE_AUDIO } parameters &&
                (Mismatch(reference.Tracks[slot], stream) is not null ||
                    !tracks.Transport && !MediaMuxService.SupportsCodec(container, parameters.CodecId)))
                return true;
        }
        return false;
    }

    private static unsafe IReadOnlyList<JoinerAudioTarget> SelectAudioTargets(Dictionary<int, List<AudioCandidate>> audio,
        IReadOnlyList<JoinerEntry> entries, string container, CancellationToken token)
    {
        var targets = new List<JoinerAudioTarget>();
        foreach (var (slot, sources) in audio)
        {
            var groups = sources.GroupBy(source => source.Format)
                .OrderByDescending(group => group.Sum(source => source.Duration90k)).ToArray();
            if (groups.Length < 2)
                continue;
            var donor = groups[0].First();
            var format = donor.Format;
            var target = new JoinerAudioTarget(slot, donor.Entry, donor.Index, format, donor.BitRate);
            var encoderAvailable = JoinerTranscodeService.SupportsAudioPatch(target, token);
            foreach (var source in sources.Where(source => source.Format != format))
            {
                token.ThrowIfCancellationRequested();
                var other = source.Format;
                var path = entries[source.Entry].SourcePath;
                if (FF.avcodec_find_decoder(other.Codec) == null)
                    throw WithJoinerError(new NotSupportedException($"{path}: audio decoder unavailable."),
                        JoinerExportError.DecoderUnavailable, path, slot + 1, other.Codec);
                if (MediaMuxService.SupportsCodec(container, format.Codec) && encoderAvailable &&
                    other.Mask != 0 && other.Rate > 0 && other.Codec is AVCodecID.AV_CODEC_ID_AAC or
                        AVCodecID.AV_CODEC_ID_MP2 or AVCodecID.AV_CODEC_ID_MP3 or AVCodecID.AV_CODEC_ID_AC3 or AVCodecID.AV_CODEC_ID_EAC3)
                    continue;
                RemuxStreamMismatch mismatch = format.Codec == other.Codec
                    ? new RemuxStreamMismatch.AudioFormat(format.Rate, format.Channels, other.Rate, other.Channels)
                    : new RemuxStreamMismatch.Codec(format.Codec, other.Codec);
                throw WithJoinerError(new NotSupportedException($"{path}: unsupported audio patch on slot {slot + 1}."),
                    JoinerExportError.NoSafeConversion, path, source.Index, mismatch);
            }
            targets.Add(target);
        }
        return targets;
    }
}
