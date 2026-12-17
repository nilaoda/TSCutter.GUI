using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Muxing;
using FF = TSCutter.FFmpeg.NativeMethods;
using static TSCutter.FFmpeg.Editing.Joiner.JoinerExportFailure;

namespace TSCutter.FFmpeg.Editing.Joiner;

internal static partial class JoinerExportService
{
    private readonly record struct VideoKey(AVCodecID Codec, int Profile, int Level, string Configuration)
    {
        public static unsafe VideoKey From(MediaStream video)
        {
            AVStream* stream = video;
            var p = stream->codecpar;
            return new(p->codec_id, p->profile, p->level,
                Convert.ToHexString(new ReadOnlySpan<byte>(p->extradata, p->extradata_size)));
        }
    }

    private static bool IsPatchPair(MediaStream first, MediaStream other)
    {
        static bool CanPatch(AVCodecID? codec) =>
            codec is AVCodecID.AV_CODEC_ID_H264 or AVCodecID.AV_CODEC_ID_HEVC or AVCodecID.AV_CODEC_ID_MPEG2VIDEO;

        return CanPatch(first.Codecpar?.CodecId) && CanPatch(other.Codecpar?.CodecId) &&
            VideoKey.From(first) != VideoKey.From(other);
    }

    private static ClipFrame LastVideoFrame(MediaClipIndex index, ClipFrame? last) =>
        last ?? index.FrameAtOrBefore(index.ToPts(index.Duration + 1)) ??
            throw WithJoinerError(new InvalidDataException(index.SourcePath), JoinerExportError.FinalFrameDuration, index.SourcePath);

    private static long RetainedTicks(MediaClipIndex index, ClipFrame first, ClipFrame last, ClipFrame? exclusive)
    {
        var end = exclusive?.Pts ?? last.Pts + index.DisplayDuration(last);
        if (end <= last.Pts || end <= first.Pts)
            throw WithJoinerError(new InvalidDataException(index.SourcePath), JoinerExportError.FinalFrameDuration, index.SourcePath);
        return index.Pts90k(end - first.Pts);
    }

    private sealed record RepairPlan(JoinerVideoTarget? Target, int EntryIndex, List<LocatedRange[]> Ranges,
        long TotalTicks90k, IReadOnlyList<JoinerAudioTarget> Audio, AVFieldOrder[] FieldOrders);

    private static RepairPlan SelectTargets(IReadOnlyList<JoinerEntry> entries, FormatContext firstInput, SourceTracks reference,
        JoinerPrecision precision, string container, CancellationToken token)
    {
        // 相同编码的主体候选还要逐项核对参数集和封装规格，不能把不相容的主体偷偷送进编码器。
        var candidates = new Dictionary<VideoKey, (int EntryIndex, int StreamIndex, long Copy, long Total)>();
        var located = new List<LocatedRange[]>(entries.Count);
        var fieldOrders = new AVFieldOrder[entries.Count];
        var staticHdr = new JoinerStaticHdr?[entries.Count];
        var audio = new Dictionary<int, List<AudioCandidate>>();
        var languages = reference.Tracks.Select(track => TrackRole(track).Language).ToArray();
        for (var entryIndex = 0; entryIndex < entries.Count; entryIndex++)
        {
            token.ThrowIfCancellationRequested();
            var entry = entries[entryIndex];
            using var input = entryIndex == 0 ? null : Open(entry, token);
            var tracks = entryIndex == 0 ? reference : MatchTracks(reference, SelectTracks(input!, entry, container), entry,
                languages, Path.GetFullPath(entries[0].SourcePath) == Path.GetFullPath(entry.SourcePath));
            var entryTicks = 0L;
            var codec = VideoKey.From(tracks.Video);
            using var index = OpenIndex(entry.SourcePath, new(tracks.Video.Index, tracks.Video.Id, tracks.ProgramId), token);
            var ranges = NormalizeEntry(entry.Ranges);
            var cuts = new LocatedRange[ranges.Count];
            located.Add(cuts);
            if (!candidates.TryGetValue(codec, out var candidate))
                candidate = (entryIndex, index.VideoIndex, 0, 0);
            for (var i = 0; i < ranges.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                cuts[i] = LocateRange(index, ranges[i], precision);
                var (first, last, exclusive) = cuts[i];
                var final = LastVideoFrame(index, last);
                var duration = RetainedTicks(index, first, final, exclusive);
                var copy = duration;
                if (precision == JoinerPrecision.FrameAccurate)
                {
                    var start = FindKey(index, first.Pts, forward: true, forStart: true);
                    var next = index.FrameAtOrAfter(final.Pts + 1);
                    var end = next is { } after ? FindKey(index, after.Pts, forward: false, forStart: false)?.Pts
                        : final.Pts + index.DisplayDuration(final);
                    copy = start is { } key && end > key.Pts ? index.Pts90k(end.Value - key.Pts) : 0;
                }
                candidate.Copy += copy;
                candidate.Total += duration;
                entryTicks += duration;
            }
            if (codec.Codec is AVCodecID.AV_CODEC_ID_HEVC or AVCodecID.AV_CODEC_ID_H264 or AVCodecID.AV_CODEC_ID_MPEG2VIDEO)
            {
                (fieldOrders[entryIndex], staticHdr[entryIndex]) = new FrameAccurateExportService()
                    .InspectJoinVideo(input ?? firstInput, index.VideoIndex, cuts[0].First.Pts, token);
            }
            candidates[codec] = candidate;
            for (var slot = 1; slot < tracks.Tracks.Length; slot++)
            {
                var track = tracks.Tracks[slot];
                if (track.Codecpar?.CodecType != AVMediaType.AVMEDIA_TYPE_AUDIO)
                    continue;
                if (!audio.TryGetValue(slot, out var sources))
                    audio.Add(slot, sources = []);
                sources.Add(AudioCandidate.From(track, entryIndex, entryTicks));
            }
        }
        var best = candidates.OrderByDescending(pair => pair.Value.Copy).ThenByDescending(pair => pair.Value.Total)
            .ThenBy(pair => pair.Value.EntryIndex).First();
        var donor = best.Value;
        var target = candidates.Count == 1 ? null : new JoinerVideoTarget(entries[donor.EntryIndex].SourcePath,
            donor.StreamIndex, best.Key.Codec, fieldOrders[donor.EntryIndex], located[donor.EntryIndex][0].First.Pts,
            staticHdr[donor.EntryIndex]);
        // 不能让没有静态元数据的补片继承主体文件头或上一个 GOP 的母版、亮度信息。
        if (target?.StaticHdr is { } hdr)
        {
            var incompatible = Array.FindIndex(staticHdr, item => item != hdr);
            if (incompatible >= 0)
                throw WithJoinerError(new NotSupportedException("Incompatible HDR metadata."),
                    JoinerExportError.HdrMismatch, entries[incompatible].SourcePath);
        }
        return new RepairPlan(target, donor.EntryIndex, located, candidates.Values.Sum(item => item.Total),
            SelectAudioTargets(audio, entries, container, token), fieldOrders);
    }

    private static unsafe bool ValidateVideoTarget(MediaStream target, MediaStream input, JoinerEntry entry, string container,
        AVFieldOrder targetOrder, AVFieldOrder sourceOrder)
    {
        AVStream* source = input, destination = target;
        var codec = destination->codecpar->codec_id;
        var patch = IsPatchPair(target, input);
        var mismatch = patch ? null : Mismatch(target, input);
        if (container != "ts" && !MediaMuxService.SupportsCodec(container, codec))
            mismatch = new RemuxStreamMismatch.ContainerCodec(target.Codecpar!.CodecName, container);
        else if (source->codecpar->width != destination->codecpar->width || source->codecpar->height != destination->codecpar->height)
            mismatch = new RemuxStreamMismatch.Dimensions(destination->codecpar->width, destination->codecpar->height,
                source->codecpar->width, source->codecpar->height);
        else if (!patch && mismatch is null && SameFrameRate(source, destination))
            return false;
        else if (patch && CompatibleEncoding(source->codecpar, destination->codecpar) && SameFrameRate(source, destination) &&
            targetOrder == sourceOrder && targetOrder is AVFieldOrder.AV_FIELD_PROGRESSIVE or AVFieldOrder.AV_FIELD_TT or AVFieldOrder.AV_FIELD_BB &&
            source->codecpar->format == destination->codecpar->format &&
            JoinerTranscodeService.VideoFormat.From(source).Matches(JoinerTranscodeService.VideoFormat.From(destination)) &&
            FF.avcodec_find_decoder(source->codecpar->codec_id) != null &&
            FrameAccurateVideoEncoder.SupportsPixelFormat(codec, (AVPixelFormat)destination->codecpar->format))
            return true;
        mismatch ??= new RemuxStreamMismatch.CodecParameters();
        throw WithJoinerError(new NotSupportedException($"{entry.SourcePath}: incompatible video repair format."),
            JoinerExportError.NoSafeConversion, entry.SourcePath, input.Index, mismatch);

        static bool CompatibleEncoding(AVCodecParameters* source, AVCodecParameters* target)
        {
            // 画面规格和传递函数由 VideoFormat 另行逐项核对。10 位补片只在 HEVC 内部转换。
            var hevc = source->codec_id == AVCodecID.AV_CODEC_ID_HEVC && target->codec_id == AVCodecID.AV_CODEC_ID_HEVC;
            if (hevc && (AVPixelFormat)source->format is AVPixelFormat.AV_PIX_FMT_YUV420P10LE or AVPixelFormat.AV_PIX_FMT_YUV422P10LE)
            {
                if (FrameAccurateVideoEncoder.DolbyVisionConfiguration(source) != FrameAccurateVideoEncoder.DolbyVisionConfiguration(target))
                    return false;
                return HasMatchingMetadata(source, target) && HasMatchingMetadata(target, source);
            }
            return (AVPixelFormat)source->format is AVPixelFormat.AV_PIX_FMT_YUV420P or AVPixelFormat.AV_PIX_FMT_YUV422P &&
                source->color_trc is not (AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084 or AVColorTransferCharacteristic.AVCOL_TRC_ARIB_STD_B67) &&
                HasMatchingMetadata(source, null) && HasMatchingMetadata(target, null);
        }

        static bool HasMatchingMetadata(AVCodecParameters* source, AVCodecParameters* target)
        {
            for (var i = 0; i < source->nb_coded_side_data; i++)
            {
                var side = source->coded_side_data[i];
                if (side.type == AVPacketSideDataType.AV_PKT_DATA_CPB_PROPERTIES)
                    continue;
                if (target == null || side.type is not (AVPacketSideDataType.AV_PKT_DATA_MASTERING_DISPLAY_METADATA or
                    AVPacketSideDataType.AV_PKT_DATA_CONTENT_LIGHT_LEVEL or AVPacketSideDataType.AV_PKT_DATA_DOVI_CONF))
                    return false;
                var found = false;
                for (var j = 0; j < target->nb_coded_side_data; j++)
                {
                    var other = target->coded_side_data[j];
                    if (other.type == side.type && other.size == side.size && new ReadOnlySpan<byte>(side.data, checked((int)side.size))
                        .SequenceEqual(new ReadOnlySpan<byte>(other.data, checked((int)other.size))))
                    {
                        found = true;
                        break;
                    }
                }
                if (!found)
                    return false;
            }
            return true;
        }

        static bool SameFrameRate(AVStream* left, AVStream* right)
        {
            if (left->r_frame_rate.num <= 0 || right->r_frame_rate.num <= 0)
                return false;
            var a = FrameAccurateVideoEncoder.FrameRate(left);
            var b = FrameAccurateVideoEncoder.FrameRate(right);
            return a.num > 0 && a.den > 0 && b.num > 0 && b.den > 0 && (long)a.num * b.den == (long)b.num * a.den;
        }
    }

    private static unsafe JoinerVideoPatchNotice PatchNotice(MediaStream input, MediaStream target, string path,
        int entryIndex, int rangeIndex, long duration, long totalTicks90k, AVFieldOrder order)
    {
        AVStream* stream = target;
        var codec = stream->codecpar;
        var rate = FrameAccurateVideoEncoder.FrameRate(stream);
        return new(path, entryIndex, rangeIndex, input.Codecpar!.CodecId, codec->codec_id, duration / 90000.0,
            codec->width, codec->height, rate.num / (double)rate.den, order, totalTicks90k, Profile(input), Profile(stream));

        static string? Profile(AVStream* video) => Marshal.PtrToStringUTF8(
            (IntPtr)FF.avcodec_profile_name(video->codecpar->codec_id, video->codecpar->profile));
    }
}
