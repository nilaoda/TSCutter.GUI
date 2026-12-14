using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Editing;

internal sealed unsafe partial class FrameAccurateExportService
{
    private static readonly AVRational JoinedTimelineTimeBase = new() { num = 1, den = 1_000_000_000 };
    private static readonly AVRational JoinedVideoTimeBase = new() { num = 1, den = 1_000_000 };

    private sealed record JoinedSpliceSource(FormatContext Input, FileInfo Stamp, long Length, DateTime Modified)
    {
        public void EnsureUnchanged()
        {
            Stamp.Refresh();
            if (!Stamp.Exists || Stamp.Length != Length || Stamp.LastWriteTimeUtc != Modified)
                throw new FrameAccurateExportException(FrameAccurateExportError.SourceChanged, Stamp.FullName);
        }
    }

    internal string[] InspectJoinedEncoding(FrameAccurateExportRequest request, CancellationToken token)
    {
        if (!ValidateRequest(request))
            throw new FrameAccurateExportException(FrameAccurateExportError.InvalidRequest);
        token.ThrowIfCancellationRequested();
        var first = request.Segments[0];
        var settings = first.Settings;
        using var input = OpenInput(first.SourcePath, null, token, null);
        input.LoadStreamInfo();
        ValidateJoinedInput(input, settings, first.SourcePath, request.VideoTarget is not null || request.Segments.Any(segment => segment.AudioPatches.Count > 0));
        AudioStreamParameters.Recover(input, settings.StreamIndices, token);
        var configurationRecovered = RecoverAv3a(input, settings, token);
        var reference = CreateSpliceContext(input, input.Streams[settings.VideoIndex]);
        var sources = new List<JoinedSpliceSource>();
        try
        {
            var prepared = PrepareJoined(request, reference, sources, ref configurationRecovered, token);
            return request.Segments.Where((_, index) => prepared[index].Context.PatchTarget is null && prepared[index].Plan.HasEncoding)
                .Select(segment => segment.SourcePath).Distinct(StringComparer.Ordinal).ToArray();
        }
        finally
        {
            foreach (var source in sources)
                source.Input.Dispose();
        }
    }

    private PreparedSpliceSegment[] PrepareJoined(FrameAccurateExportRequest request, SpliceContext reference,
        List<JoinedSpliceSource> sources, ref bool configurationRecovered, CancellationToken token)
    {
        var referenceSettings = request.Segments[0].Settings;
        var prepared = new PreparedSpliceSegment[request.Segments.Count];
        var audioSlots = request.Segments.SelectMany(segment => segment.AudioPatches).Select(target => target.Slot).ToHashSet();
        var groups = request.Segments.Select((segment, index) => (Segment: segment, Index: index))
            .GroupBy(item => Path.GetFullPath(item.Segment.SourcePath), StringComparer.Ordinal);
        foreach (var group in groups)
        {
            token.ThrowIfCancellationRequested();
            var items = group.ToArray();
            var first = items[0].Segment;
            var settings = first.Settings;
            var context = reference;
            if (items[0].Index != 0)
            {
                var stamp = new FileInfo(first.SourcePath);
                var length = stamp.Length;
                var modified = stamp.LastWriteTimeUtc;
                var input = OpenInput(first.SourcePath, null, token, null);
                sources.Add(new JoinedSpliceSource(input, stamp, length, modified));
                input.LoadStreamInfo();
                ValidateJoinedInput(input, settings, first.SourcePath, request.VideoTarget is not null || audioSlots.Count > 0);
                AudioStreamParameters.Recover(input, settings.StreamIndices, token);
                configurationRecovered |= RecoverAv3a(input, settings, token);
                ValidateJoinedSlots(reference.Input, referenceSettings, input, settings, first.SourcePath, request.VideoTarget is not null, audioSlots);
                AVStream* video = input.Streams[settings.VideoIndex];
                context = CreateSpliceContext(input, video);
            }
            else
                ValidateJoinedInput(reference.Input, settings, first.SourcePath, request.VideoTarget is not null || audioSlots.Count > 0);

            context.AudioPatches = first.AudioPatches;
            var segments = items.Select(item => item.Segment).ToArray();
            ValidateJoinedSubtitleCuts(context, segments, first.SourcePath);
            if (context.Nal)
                ReadJoinedParameterSets(context, first.SourcePath, first.StartPts, token);
            context.Joined = true;
            using var decoder = OpenDecoder(context);
            InitializePlanner(context, decoder, segments, token);
            if (context.GradualRefresh)
                throw new FrameAccurateExportException(FrameAccurateExportError.Unsupported, first.SourcePath,
                    FrameAccurateSupport.GradualRefresh);
            var plans = PlanSegments(context, segments, token);
            context.Decoder = null;
            (long LastPts, long EndExclusive)? eof = plans.Any(plan => plan.EndPts is null)
                ? ReadJoinedVideoEnd(context, plans.Max(plan => plan.StartPts), token) : null;
            // 保留到文件末尾时，以最后一帧视频显示结束的时刻为拼接点，音频和字幕也在此截止。
            for (var i = 0; i < items.Length; i++)
            {
                var (segment, index) = items[i];
                var plan = plans[i];
                if (plan.EndPts is null && eof is { } end)
                    plan = plan with { EndPts = end.LastPts, EndExclusive = end.EndExclusive };
                if (segment.EncodeVideoPatch)
                    plan = EncodeEntirePatch(plan);
                prepared[index] = new PreparedSpliceSegment(context, plan, segment.Settings, 0);
            }
        }

        // 音频主体可以与视频主体来自不同的文件，按输出槽位单独取得封装头参数。
        foreach (var slot in audioSlots)
        {
            var copies = prepared.Where(item => item.Context.AudioPatches.All(target => target.Slot != slot))
                .DistinctBy(item => item.Context).ToArray();
            var donor = copies[0].Context.Input.Streams[copies[0].Settings.StreamIndices[slot]];
            foreach (var copy in copies.Skip(1))
            {
                var stream = copy.Context.Input.Streams[copy.Settings.StreamIndices[slot]];
                if (RemuxExportService.StreamMismatch(donor, stream, compareMetadata: false) is { } reason)
                    throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, reason);
            }
            reference.AudioDonors.Add(referenceSettings.StreamIndices[slot], donor);
        }

        // 各源按各自的时基探测，但共用输出样本描述，因此要统一编码码率上限，并在写文件头前核对参数集。
        var hasEncoding = prepared.Any(item => item.Plan.HasEncoding);
        var originals = prepared.Where((_, index) => !request.Segments[index].EncodeVideoPatch).ToArray();
        var outputContext = originals[0].Context;
        if (outputContext.Hevc && originals.Any(item => !outputContext.OriginalParameterSets.SequenceEqual(
                item.Context.OriginalParameterSets, ByteArrayComparer.Instance)))
            throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, "HEVC parameter sets");
        var bitrate = originals.Max(item => item.Context.SourceBitrate);
        foreach (var (item, index) in prepared.Select((item, index) => (item, index)).DistinctBy(pair => pair.item.Context))
        {
            token.ThrowIfCancellationRequested();
            var context = item.Context;
            if (request.Segments[index].EncodeVideoPatch)
            {
                context.PatchTarget = outputContext;
                context.ExpectedStaticHdr = request.VideoTarget?.StaticHdr;
                continue;
            }
            context.SourceBitrate = bitrate;
            using var decoder = OpenDecoder(context);
            ConfigureEncoder(context, decoder, item.Plan.DecodeStartPts, false, referenceSettings.Container, hasEncoding, token);
            var path = request.Segments[index].SourcePath;
            if (context.FieldOrder != AVFieldOrder.AV_FIELD_PROGRESSIVE)
                throw new FrameAccurateExportException(FrameAccurateExportError.Unsupported, path, FrameAccurateSupport.Interlaced);
            if (hasEncoding && !outputContext.EncodedParameterSets.SequenceEqual(context.EncodedParameterSets, ByteArrayComparer.Instance))
                throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, $"{path}: encoder parameter sets");
        }
        return prepared;
    }

    internal static bool SupportsJoinedInput(FormatContext input, FrameAccurateExportSettings settings, string path)
    {
        try
        {
            ValidateJoinedInput(input, settings, path);
            return true;
        }
        catch (FrameAccurateExportException)
        {
            return false;
        }
    }

    private static void ValidateJoinedInput(FormatContext input, FrameAccurateExportSettings settings, string path,
        bool repair = false)
    {
        if (input.InputFormat?.Name is not ("mov,mp4,m4a,3gp,3g2,mj2" or "matroska,webm"))
            throw new FrameAccurateExportException(FrameAccurateExportError.Unsupported, path, FrameAccurateSupport.Container);
        if (settings.StreamIndices.Any(index => index >= input.Streams.Count))
            throw new FrameAccurateExportException(FrameAccurateExportError.InvalidRequest, $"{path}: stream index");
        var support = CheckSupport(input, settings.VideoIndex, settings.StreamIndices, settings.Container);
        if (support != FrameAccurateSupport.Supported)
            throw new FrameAccurateExportException(FrameAccurateExportError.Unsupported, $"{path}: {support}", support);
        AVStream* video = input.Streams[settings.VideoIndex];
        var supportedCodec = video->codecpar->codec_id is AVCodecID.AV_CODEC_ID_H264 or AVCodecID.AV_CODEC_ID_HEVC ||
            repair && video->codecpar->codec_id == AVCodecID.AV_CODEC_ID_MPEG2VIDEO;
        if ((video->disposition & 1024) != 0 || !supportedCodec)
            throw new FrameAccurateExportException(FrameAccurateExportError.Unsupported, $"{path}: joined video codec",
                FrameAccurateSupport.Codec);
        foreach (var index in settings.StreamIndices)
        {
            AVStream* stream = input.Streams[index];
            if (stream->codecpar->codec_type is (AVMediaType.AVMEDIA_TYPE_VIDEO or AVMediaType.AVMEDIA_TYPE_AUDIO or
                AVMediaType.AVMEDIA_TYPE_SUBTITLE) && (stream->time_base.num <= 0 || stream->time_base.den <= 0))
                throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, $"{path}: #{index} time base");
        }
    }

    private static void ValidateJoinedSubtitleCuts(SpliceContext context, IReadOnlyList<FrameAccurateExportSegment> segments,
        string path)
    {
        if (context.Input.InputFormat?.Name != "matroska,webm")
            return;
        var videoStart = context.Video->start_time;
        foreach (var index in segments[0].Settings.StreamIndices)
        {
            AVStream* track = context.Input.Streams[index];
            if (track->codecpar->codec_type != AVMediaType.AVMEDIA_TYPE_SUBTITLE || !IsTextSubtitle(track->codecpar->codec_id))
                continue;
            // 按视频定位可能漏读跨越切点的 Matroska 长字幕。无法保证完整复制时拒绝导出。
            if (videoStart == FF.AV_NOPTS_VALUE || track->start_time == FF.AV_NOPTS_VALUE ||
                segments.Any(segment => segment.StartPts != videoStart) ||
                CompareTime(track->start_time, track->time_base, videoStart, context.Video->time_base) < 0)
                throw new FrameAccurateExportException(FrameAccurateExportError.UnsupportedTrack,
                    $"{path}: #{index}: seek can skip a Matroska text subtitle spanning the video cut");
        }
    }

    private static void ValidateJoinedSlots(FormatContext reference, FrameAccurateExportSettings referenceSettings,
        FormatContext input, FrameAccurateExportSettings settings, string path, bool videoPlanned, HashSet<int> audioSlots)
    {
        // 按 StreamIndices 中的排列顺序匹配输出轨道。流索引只在各自的源文件内有效，不能跨文件按编号配对。
        if (referenceSettings.StreamIndices.Count != settings.StreamIndices.Count ||
            referenceSettings.StreamIndices.IndexOf(referenceSettings.VideoIndex) != settings.StreamIndices.IndexOf(settings.VideoIndex))
            throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, $"{path}: track slots");
        for (var slot = 0; slot < settings.StreamIndices.Count; slot++)
        {
            var referenceIndex = referenceSettings.StreamIndices[slot];
            var index = settings.StreamIndices[slot];
            if (videoPlanned && index == settings.VideoIndex || audioSlots.Contains(slot))
                continue;
            if (RemuxExportService.StreamMismatch(reference.Streams[referenceIndex], input.Streams[index], compareMetadata: false) is { } mismatch)
                throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream,
                    $"{path}: #{referenceIndex} / #{index}: {mismatch}");
        }
    }

    private static StreamMap CreateJoinedMap(PreparedSpliceSegment source, FrameAccurateExportSettings referenceSettings,
        StreamMap reference)
    {
        var map = Enumerable.Repeat(-1, source.Context.Input.Streams.Count).ToArray();
        for (var slot = 0; slot < source.Settings.StreamIndices.Count; slot++)
            map[source.Settings.StreamIndices[slot]] = reference.Output[referenceSettings.StreamIndices[slot]];
        return new StreamMap(map, reference.VideoOutput);
    }

    private void ReadJoinedParameterSets(SpliceContext context, string path, long start, CancellationToken token)
    {
        var parameters = context.Video->codecpar;
        VideoBitstream.ReadParameterSets(new ReadOnlySpan<byte>(parameters->extradata, parameters->extradata_size),
            context.Hevc, context.OriginalParameterSets);
        // 部分 dvhe/hev1 文件的 hvcC 只声明长度字段，参数集随随机访问画面传输。
        // 用智能剪辑的切点扫描恢复，后续仍逐包拒绝参数集变化。
        if (context.Hevc && context.LengthSize > 0 && context.OriginalParameterSets.Count == 0)
            ScanAround(context, start, start, token);
        var ids = new HashSet<(int Type, int Id)>();
        foreach (var set in context.OriginalParameterSets)
        {
            var type = VideoBitstream.NalType(set, context.Hevc);
            if (VideoBitstream.ParameterSetId(set, context.Hevc) is not { } id || !ids.Add((type, id)))
                throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, $"{path}: ambiguous parameter sets");
        }
        int[] required = context.Hevc ? [32, 33, 34] : [7, 8];
        if (context.LengthSize == 0 || required.Any(type => !ids.Any(set => set.Type == type)))
            throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream, $"{path}: missing decoder configuration");
    }

    private static bool JoinedAudioEndsBy(AVPacket* packet, AVStream* track, long videoEnd, AVRational videoTimeBase)
    {
        // 音频按整包复制。仅缩短包的标记时长无法去掉切点之后的音频样本。
        var duration = packet->duration;
        var timeBase = track->time_base;
        var parameters = track->codecpar;
        if (parameters->codec_id == AVCodecID.AV_CODEC_ID_AAC && parameters->frame_size > 0 && parameters->sample_rate > 0)
        {
            // 容器记录的 AAC 帧时长可能因时基取整或末帧填充而偏短，至少要按完整帧的样本数计算。
            var numerator = (long)parameters->frame_size * timeBase.den;
            var denominator = (long)parameters->sample_rate * timeBase.num;
            duration = Math.Max(duration, (numerator + denominator - 1) / denominator);
        }
        if (duration <= 0)
            throw new FrameAccurateExportException(FrameAccurateExportError.UnsupportedTrack,
                $"#{track->index}: unknown audio packet duration at {packet->pts}");
        return ((Int128)packet->pts + duration) * timeBase.num * videoTimeBase.den <=
            (Int128)videoEnd * videoTimeBase.num * timeBase.den;
    }

    private static void ValidateJoinedPacket(AVPacket* packet)
    {
        for (var i = 0; i < packet->side_data_elems; i++)
            if (packet->side_data[i].type is AVPacketSideDataType.AV_PKT_DATA_NEW_EXTRADATA or AVPacketSideDataType.AV_PKT_DATA_PARAM_CHANGE)
                throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream,
                    $"#{packet->stream_index}: codec configuration changed at {packet->pts}");
    }

    private static void ValidateJoinedVideoPacket(SpliceContext context, AVPacket* packet)
    {
        ValidateJoinedPacket(packet);
        if (context.Mpeg2)
            return;
        var data = new ReadOnlySpan<byte>(packet->data, packet->size);
        foreach (var range in VideoBitstream.EnumerateNals(data, context.LengthSize))
        {
            var nal = data[range];
            if (VideoBitstream.ParameterSetOrder(VideoBitstream.NalType(nal, context.Hevc), context.Hevc) < 0)
                continue;
            var known = false;
            foreach (var parameterSet in context.OriginalParameterSets)
                if (nal.SequenceEqual(parameterSet))
                {
                    known = true;
                    break;
                }
            if (!known)
                throw new FrameAccurateExportException(FrameAccurateExportError.IncompatibleStream,
                    $"#{packet->stream_index}: video parameter sets changed at {packet->pts}");
        }
    }

    private static (long LastPts, long EndExclusive) ReadJoinedVideoEnd(SpliceContext context, long lastKnownPts,
        CancellationToken token)
    {
        var input = context.Input;
        AVFormatContext* raw = input;
        var video = context.Video;
        var duration = video->duration > 0 ? video->duration
            : raw->duration > 0 ? Rescale(raw->duration, new AVRational { num = 1, den = FF.AV_TIME_BASE }, video->time_base) : 0;
        var origin = video->start_time == FF.AV_NOPTS_VALUE ? 0 : video->start_time;
        var target = Math.Max(lastKnownPts, origin + duration - context.Ticks(ScanMarginSeconds));
        var discards = new AVDiscard[raw->nb_streams];
        for (var i = 0; i < discards.Length; i++)
        {
            discards[i] = raw->streams[i]->discard;
            if (i != video->index)
                raw->streams[i]->discard = AVDiscard.AVDISCARD_ALL;
        }
        try
        {
            if (target != lastKnownPts)
            {
                try { input.SeekFrame(target, video->index); }
                catch (FFmpegException) when (!token.IsCancellationRequested) { target = lastKnownPts; }
            }
            if (target == lastKnownPts)
                input.SeekFrame(lastKnownPts, video->index);
            else if (ReadEnd() is { } end)
                return end;
            else
                input.SeekFrame(lastKnownPts, video->index);
            return ReadEnd() ?? throw new FrameAccurateExportException(FrameAccurateExportError.FrameNotFound, "video EOF");
        }
        finally
        {
            for (var i = 0; i < discards.Length; i++)
                raw->streams[i]->discard = discards[i];
        }

        (long LastPts, long EndExclusive)? ReadEnd()
        {
            var pts = long.MinValue;
            long packetDuration = 0;
            foreach (var packet in input.ReadPackets())
            {
                token.ThrowIfCancellationRequested();
                AVPacket* data = packet;
                if (data->stream_index != video->index || data->pts <= pts)
                    continue;
                pts = data->pts;
                packetDuration = data->duration;
            }
            return pts < lastKnownPts ? null : (pts, packetDuration > 0 ? pts + packetDuration : EstimateEnd(context, [], pts));
        }
    }
}
