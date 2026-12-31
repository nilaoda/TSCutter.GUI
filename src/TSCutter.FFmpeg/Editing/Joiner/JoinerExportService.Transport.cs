using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Editing.Export;
using static TSCutter.FFmpeg.Editing.Joiner.JoinerExportFailure;

namespace TSCutter.FFmpeg.Editing.Joiner;

internal static partial class JoinerExportService
{
    private static TsJoinSpan TransportSpan(SourceTracks tracks, MediaClipIndex index, long start, long end, ClipFrame? last)
    {
        var frameDuration = last is { } frame ? index.Pts90k(index.DisplayDuration(frame)) : 0;
        return new(index.SourcePath, start, end, tracks.ProgramId!.Value, tracks.Video.Id,
            tracks.Tracks.Select(stream => stream.Id).ToArray(), MatchTracksByOrder: true,
            VideoLastFrameDuration90k: frameDuration > 0 ? frameDuration : null) { IgnoreTrackLanguage = tracks.ChosenByUser };
    }

    private static int CheckTransportJoin(MediaClipIndex index, ClipFrame first, ref string? transportConfig,
        (ClipFrame? End, bool AllowVerification)? previous = null)
    {
        var decision = MediaClipIndex.AssessTransportJoin(first, ref transportConfig, previous);
        if (decision.Refusal is { } refusal)
            throw WithJoinerError(new NotSupportedException($"{index.SourcePath}: {refusal.Diagnostic}"), refusal.Code, index.SourcePath);
        return decision.ContextPictures;
    }

    private static void AddTransportCopy(Plan plan, SourceTracks tracks, MediaClipIndex index, ClipFrame first,
        ClipFrame? end, ClipFrame? last, ref string? transportConfig)
    {
        (ClipFrame? End, bool AllowVerification)? previous = plan.Transport.Count == 0
            ? null : (plan.Transport[^1].Video?.End, plan.AllowsVideoVerification);
        var contextPictures = CheckTransportJoin(index, first, ref transportConfig, previous);
        if (contextPictures > 0)
            plan.VideoVerificationSeams.Add(new(plan.Transport.Count, contextPictures));
        var finalFrame = end is { } exclusive ? index.FrameAtOrBefore(exclusive.Pts - 1) : last;
        var span = TransportSpan(tracks, index, first.TransportPosition, end?.TransportPosition ?? -1, finalFrame);
        // 音频修补时所有片段按同一条输出时间轴移交完整 AU，避免每段音频越过出点的余量累积。
        if (plan.AudioTargets.Count > 0 || first.TransportGop is { Rewrite: true } || end?.RecoveredHevcPesPosition is not null)
        {
            // 按字节截取无法单独去掉关键包之后的前导画面。这里允许改写压缩包，但不允许回退到重编码。
            var settings = new FrameAccurateExportSettings
            {
                Container = "ts", VideoIndex = index.VideoIndex, StreamIndices = tracks.Tracks.Select(track => track.Index).ToList()
            };
            var segment = ClipExportSegments.FrameAccurate(index.SourcePath, ToKeptRange(index, first, finalFrame), settings, false);
            plan.Transport.Add(new(span, segment, first.Pts, end?.Pts, CopyOnly: true));
            return;
        }
        var audio = tracks.Tracks.Where(track => track.Codecpar?.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO).ToArray();
        var alignAudio = audio.Length != 0 && audio.All(track => track.Codecpar?.CodecId is
            AVCodecID.AV_CODEC_ID_AC3 or AVCodecID.AV_CODEC_ID_EAC3 or AVCodecID.AV_CODEC_ID_MP2 or
            AVCodecID.AV_CODEC_ID_AAC or AVCodecID.AV_CODEC_ID_AAC_LATM);
        if (alignAudio)
        {
            span = span with { AudioWindowPids = audio.Select(track => track.Id).ToArray() };
            long? endPts = end?.Pts;
            if (endPts is null && (finalFrame ?? index.FrameAtOrBefore(index.ToPts(index.Duration + 1))) is { } tail)
            {
                var duration = index.DisplayDuration(tail);
                if (duration > 0)
                    endPts = tail.Pts + duration;
            }
            if (endPts is { } endTime && endTime > first.Pts)
                span = span with { VideoPresentationWindow = (index.Pts90k(first.Pts), index.Pts90k(endTime)) };
        }
        var video = new VideoProbeCut(new(index.VideoIndex, tracks.Video.Id, tracks.ProgramId), tracks.Video.Codecpar!.CodecId, first, end);
        plan.Transport.Add(new(span, Video: video));
    }

    private static void AddExactTransport(Plan plan, FormatContext input, MediaClipIndex index, SourceTracks tracks,
        FrameAccurateExportSettings settings, ClipFrame first, ClipFrame? last, ref string? transportConfig)
    {
        var copyStart = FindKey(index, first.Pts, forward: true, forStart: true);
        var afterLast = last is { } end ? index.FrameAtOrAfter(end.Pts + 1) : null;
        var copyEnd = afterLast is { } next ? FindKey(index, next.Pts, forward: false, forStart: false) : null;
        if (copyStart is not { } start || last is { } selected && start.Pts > selected.Pts ||
            afterLast is not null && (copyEnd is not { } finish || finish.Pts <= start.Pts || finish.TransportPosition <= start.TransportPosition))
        {
            DescribeTransportEdge(plan, index, tracks, first, last);
            AddNativeRange(null, null);
            return;
        }

        var head = start.Pts > first.Pts;
        var tail = copyEnd is { } boundary && last is { } final && boundary.Pts <= final.Pts;
        if (!head && !tail)
        {
            AddTransportCopy(plan, tracks, index, start, copyEnd, last, ref transportConfig);
            return;
        }
        CheckTransportJoin(index, start, ref transportConfig);
        if (head)
        {
            var lastInHead = index.FrameAtOrBefore(start.Pts - 1) ??
                throw WithJoinerError(new InvalidDataException(index.SourcePath), JoinerExportError.FrameUnavailable, index.SourcePath);
            DescribeTransportEdge(plan, index, tracks, first, lastInHead);
        }
        if (tail)
            DescribeTransportEdge(plan, index, tracks, copyEnd!.Value, last);
        AddNativeRange(start.Pts, copyEnd?.Pts);

        void AddNativeRange(long? copyStartPts, long? copyEndPts)
        {
            var support = FrameAccurateExportService.CheckSupport(input, index.VideoIndex, settings.StreamIndices, settings.Container);
            if (support != FrameAccurateSupport.Supported)
                throw new FrameAccurateExportException(FrameAccurateExportError.Unsupported, index.SourcePath, support);
            var segment = ClipExportSegments.FrameAccurate(index.SourcePath, ToKeptRange(index, first, last), settings, false);
            var finalFrame = last ?? index.FrameAtOrBefore(index.ToPts(index.Duration + 1));
            // 音频按整个保留区间选取一次，不随视频的片头重编码、直接复制和片尾重编码分段。
            var position = first.TransportPosition >= 0 ? first.TransportPosition : Math.Max(0, index.KeyFrameAtOrBefore(first.Pts).TransportPosition);
            plan.Transport.Add(new(TransportSpan(tracks, index, position, -1, finalFrame), segment, copyStartPts, copyEndPts));
        }
    }

    private static void DescribeTransportEdge(Plan plan, MediaClipIndex index, SourceTracks tracks, ClipFrame first, ClipFrame? last)
    {
        var start = index.Seconds(first.Pts);
        var end = last is { } frame ? index.Seconds(frame.Pts) : index.Duration;
        if (!double.IsFinite(end) || end - start > FrameAccurateExportService.MaxReencodeSeconds)
            throw new FrameAccurateExportException(FrameAccurateExportError.ReencodeTooLong, index.SourcePath);
        plan.Notices.Add(new JoinerTransportBoundaryNotice(index.SourcePath, start, end, tracks.Video.Id));
    }

    private static async Task PrepareNativeTransportAsync(Plan plan, CancellationToken token)
    {
        var join = new TsJoinService(MediaFileAccessHost.Current);
        if (plan.VideoTarget is { } target)
        {
            var donor = plan.Transport.First(part => part.PatchTarget is null && part.Span.SourcePath == target.SourcePath).Span;
            var tables = await TsExportProgramTableProbe.InspectNearCutAsync(target.SourcePath, donor.StartPosition,
                donor.ProgramId, token).ConfigureAwait(false);
            var catalog = tables.GetProgramCatalog(target.SourcePath, tables.CutPosition, donor.ProgramId, token);
            var streamType = target.Codec switch
            {
                AVCodecID.AV_CODEC_ID_H264 => TsStreamTypes.H264,
                AVCodecID.AV_CODEC_ID_HEVC => TsStreamTypes.Hevc,
                _ => TsStreamTypes.Mpeg2Video
            };
            if (!catalog.Programs.TryGetValue(donor.ProgramId, out var program) ||
                !program.StreamDefinitions.TryGetValue(donor.VideoPid, out var definition) || definition.StreamType != streamType)
                throw new TsClipMergeException(TsClipMergeErrorCode.ProgramTablesUnavailable);
            for (var i = 0; i < plan.Transport.Count; i++)
            {
                var part = plan.Transport[i];
                if (part.PatchTarget is not null)
                    plan.Transport[i] = part with { Span = part.Span with { EncodedVideo = definition } };
            }
        }
        foreach (var audio in plan.AudioTargets)
        {
            var donorIndex = plan.Cuts.FindIndex(cut => cut.EntryIndex == audio.DonorEntry);
            var donor = plan.Transport[donorIndex].Span;
            var tables = await TsExportProgramTableProbe.InspectNearCutAsync(donor.SourcePath, donor.StartPosition,
                donor.ProgramId, token).ConfigureAwait(false);
            var catalog = tables.GetProgramCatalog(donor.SourcePath, tables.CutPosition, donor.ProgramId, token);
            var expected = audio.Format.Codec switch
            {
                AVCodecID.AV_CODEC_ID_AC3 => TsJoinAudioFormat.Ac3,
                AVCodecID.AV_CODEC_ID_EAC3 => TsJoinAudioFormat.Eac3,
                AVCodecID.AV_CODEC_ID_MP2 => TsJoinAudioFormat.Mp2,
                AVCodecID.AV_CODEC_ID_AAC => TsJoinAudioFormat.Adts,
                _ => throw new TsClipMergeException(TsClipMergeErrorCode.ProgramTablesUnavailable)
            };
            if (!catalog.Programs.TryGetValue(donor.ProgramId, out var program) ||
                !program.StreamDefinitions.TryGetValue(donor.TrackPids[audio.Slot], out var definition) ||
                TsJoinService.AudioFormat(definition) != expected)
                throw new TsClipMergeException(TsClipMergeErrorCode.ProgramTablesUnavailable);
            for (var i = 0; i < plan.Transport.Count; i++)
            {
                var part = plan.Transport[i];
                if (part.Native?.AudioPatches.Contains(audio) != true)
                    continue;
                var replacements = part.Span.EncodedAudio?.ToDictionary() ?? new Dictionary<int, TsStreamDefinition>();
                replacements.Add(part.Span.TrackPids[audio.Slot], definition);
                plan.Transport[i] = part with { Span = part.Span with { EncodedAudio = replacements } };
            }
        }
        foreach (var part in plan.Transport)
        {
            token.ThrowIfCancellationRequested();
            if (part.Native is not { } segment)
            {
                // 同一次拼接中，直接复制的片段也要在音频格式支持时按完整音频帧剪切。
                part.PreparedCopy = await join.PrepareAsync([part.Span], token,
                    alignAudio: part.Span.AudioWindowPids is not null, allowReinterleave: plan.Reinterleave).ConfigureAwait(false);
                continue;
            }
            var request = part.NativeRequest(".tscutter-join.ts");
            var preparation = await new FrameAccurateExportService().PrepareAsync(request, token).ConfigureAwait(false);
            if (preparation.NeedsTimestampNormalization)
                throw WithJoinerError(new NotSupportedException($"{segment.SourcePath}: the TS range needs timestamp reconstruction."),
                    JoinerExportError.TransportTimestamps, segment.SourcePath);
            var position = preparation.MissingProgramTablePosition ?? part.Span.StartPosition;
            part.Tables = await TsExportProgramTableProbe.InspectNearCutAsync(segment.SourcePath, position,
                part.Span.ProgramId, token).ConfigureAwait(false);
            if (!part.Tables.CanExportCurrentProgram)
                throw new TsClipMergeException(TsClipMergeErrorCode.ProgramTablesUnavailable);
        }
    }

    private static async Task ExportTransportAsync(string outputPath, IReadOnlyList<JoinerEntry> entries,
        IReadOnlyList<JoinerSourceStamp> sources, Plan plan, IProgress<double>? progress, CancellationToken token)
    {
        var access = MediaFileAccessHost.Current;
        var directory = Path.GetDirectoryName(Path.GetFullPath(outputPath))!;
        var temporary = Path.Combine(directory, $".tscutter-{Guid.NewGuid():N}.tmp");
        using var record = TemporaryOutputLog.Record(temporary);
        var owned = false;
        var scratchPath = temporary + ".range";
        using var scratchRecord = plan.Reinterleave ? TemporaryOutputLog.Record(scratchPath) : null;
        var scratchOwned = false;
        try
        {
            access.BeginMediaOutput(outputPath, entries.Select(entry => entry.SourcePath));
            await using (var output = access.OpenOutput(temporary, FileMode.CreateNew, FileAccess.ReadWrite,
                             bufferSize: 64 * 1024, options: FileOptions.Asynchronous))
            {
                owned = true;
                if (plan.PreparedTransport is { } transport)
                {
                    using var replay = plan.VideoPacketWindows is { } windows
                        ? new JoinerVideoVerification.PacketReplay(windows, plan.Transport[0].Span.VideoPid, requireMatch: true) : null;
                    await transport.WriteAsync(output, progress, token,
                        observeVideo: replay is null ? null : replay.ObserveVideoPacket).ConfigureAwait(false);
                    replay?.Complete();
                }
                else
                {
                    await using var scratch = plan.Reinterleave ? access.OpenOutput(scratchPath, FileMode.CreateNew,
                        FileAccess.ReadWrite, bufferSize: 64 * 1024, options: FileOptions.Asynchronous) : null;
                    scratchOwned = scratch is not null;
                    using var writer = new TsNativeJoinWriter(scratch ?? output, scratch is null ? null : output);
                    for (var index = 0; index < plan.Transport.Count; index++)
                    {
                        token.ThrowIfCancellationRequested();
                        EnsureSourcesUnchanged(sources, entries);
                        var part = plan.Transport[index];
                        var rangeBase = 100.0 * index;
                        void ReportWrite(double percent) => progress?.Report((rangeBase + 0.75 * percent) / plan.Transport.Count);

                        using var range = writer.BeginRange(part.Span, token,
                            part.Native is null ? null : (part.CopyStartPts, part.CopyEndPts));
                        if (part.Native is { } segment)
                        {
                            var request = part.NativeRequest(outputPath) with
                            {
                                KeepNativeAudio = (pid, pts, duration) => range.KeepAudio(pid, pts, duration, segment.StartPts)
                            };
                            // 从关键帧开始的文件逐包复制，不补写字幕；同一次拼接中的其他文件与之一致。
                            var service = new FrameAccurateExportService { RestoresDvbSubtitle = _ => false };
                            var report = progress is null ? null :
                                new InlineProgress<FrameAccurateExportProgress>(value => ReportWrite(value.Percent));
                            await service.ExportAsync(request, report, cancellationToken: token, preparedTables: part.Tables,
                                currentProgramOnly: true, transport: range).ConfigureAwait(false);
                        }
                        else
                        {
                            var copy = part.PreparedCopy!;
                            foreach (var pid in part.Span.TrackPids)
                                if (copy.SingleRangeAudioEnd(pid) is { } end)
                                    range.ObserveAudioEnd(pid, end);
                            var report = progress is null ? null : new InlineProgress<double>(ReportWrite);
                            await copy.WriteAsync(range, report, token).ConfigureAwait(false);
                        }
                        var scanProgress = progress is null ? null : new InlineProgress<double>(percent =>
                            progress.Report((rangeBase + 75 + 0.25 * percent) / plan.Transport.Count));
                        await writer.CompleteRangeAsync(range, scanProgress, token).ConfigureAwait(false);
                    }
                    writer.Complete();
                    await output.FlushAsync(token).ConfigureAwait(false);
                }
            }
            token.ThrowIfCancellationRequested();
            access.PublishOutput(temporary, outputPath, overwrite: false);
            owned = false;
        }
        finally
        {
            try
            {
                if (scratchOwned)
                    access.DiscardOutput(scratchPath);
            }
            finally
            {
                if (owned)
                    access.DiscardOutput(temporary);
            }
        }
    }
}
