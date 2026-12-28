using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Media;
using static TSCutter.FFmpeg.Editing.Joiner.JoinerExportFailure;

namespace TSCutter.FFmpeg.Editing.Joiner;

internal static partial class JoinerExportService
{
    private const int MaxProbeParts = 32;
    private const long MaxContextBytes = 8L * 1024 * 1024;
    private const double MaxContextSeconds = 3;

    private sealed record VideoProbeCut(PreviewStreamSelection Video, AVCodecID Codec, ClipFrame First, ClipFrame? End);
    private readonly record struct VideoVerificationSeam(int RightPart, int ContextPictures);
    private readonly record struct ProbePoint(int Part, long Pts, long Position);
    private sealed record ProbeInterval(ProbePoint Start, ProbePoint End, List<int> Seams);
    private sealed record PlannedVideoGroup(JoinerVideoGroup Video, IReadOnlyList<int> Seams);

    private static async Task PrepareTransportAsync(Plan plan, CancellationToken token,
        IProgress<JoinerInspectionProgress>? progress)
    {
        var verifyEntry = plan.Transport[0].Video?.First.TransportGop?.Continuity?.VerifyEntry == true;
        List<PlannedVideoGroup> groups = verifyEntry || plan.VideoVerificationSeams.Count > 0
            ? await Task.Run(() => BuildVideoGroups(plan, token), token).ConfigureAwait(false) : [];
        var output = plan.Transport[0].Span;
        var verification = groups.Count == 0 ? null : new JoinerVideoVerification(groups.Select(group => group.Video).ToArray(),
            output.ProgramId, output.VideoPid);
        using var packets = verification?.RecordPackets();
        var prepared = await new TsJoinService(MediaFileAccessHost.Current)
            .PrepareAsync(plan.Transport.Select(part => part.Span).ToArray(), token,
                alignAudio: plan.Transport.All(part => part.Span.AudioWindowPids is not null),
                observeVideo: verification is null ? null : CaptureVideo, allowReinterleave: true).ConfigureAwait(false);
        plan.PreparedTransport = prepared;
        plan.Reinterleave = prepared.Reinterleave;
        if (verification is null)
            return;

        var identities = await verification.VerifyAsync(prepared, token, progress).ConfigureAwait(false);
        plan.VideoPacketWindows = packets!.Complete();
        for (var group = 0; group < groups.Count; group++)
        foreach (var seam in groups[group].Seams)
        {
            var leftCut = plan.Cuts[seam - 1];
            var rightCut = plan.Cuts[seam];
            var left = plan.Transport[seam - 1].Span.SourcePath;
            var right = plan.Transport[seam].Span.SourcePath;
            plan.Notices.Add(new JoinerVideoSeamVerifiedNotice(right, left, leftCut.EndSeconds!.Value,
                rightCut.StartSeconds, groups[group].Video.Codec, identities[group]));
        }

        void CaptureVideo(int spanIndex, long sourcePosition, long correction90k, ReadOnlySpan<byte> packet)
        {
            verification!.ObserveVideoPacket(spanIndex, sourcePosition, correction90k, packet);
            packets!.ObserveVideoPacket(spanIndex, sourcePosition, correction90k, packet);
        }
    }

    private static List<PlannedVideoGroup> BuildVideoGroups(Plan plan, CancellationToken token)
    {
        var parts = new Dictionary<int, (MediaClipIndex Index, VideoProbeCut Cut, ProbePoint End)>();
        try
        {
            var intervals = new List<ProbeInterval>();
            // 首段的第一个 GOP 可能不在接缝验证窗口内。需要验证独立起播时，单独纳入该 GOP。
            if (plan.Transport[0].Video?.First is { TransportGop.Continuity.VerifyEntry: true } entry)
                intervals.Add(new(Point(0, entry), WalkForwardFromSeam(0, 1), []));
            foreach (var seam in plan.VideoVerificationSeams)
            {
                var start = WalkBackFromSeam(seam.RightPart - 1, seam.ContextPictures);
                var end = WalkForwardFromSeam(seam.RightPart, seam.ContextPictures);
                intervals.Add(new(start, end, [seam.RightPart]));
            }

            // 合并重叠的验证窗口，让同一解码器连续解码多个接缝，避免重置解码器后漏掉跨段依赖。
            var merged = new List<ProbeInterval>();
            foreach (var interval in intervals.OrderBy(item => item.Start.Part).ThenBy(item => item.Start.Position))
            {
                if (merged.Count == 0 || After(interval.Start, merged[^1].End))
                {
                    merged.Add(interval);
                    continue;
                }
                var previous = merged[^1];
                previous.Seams.AddRange(interval.Seams);
                if (After(interval.End, previous.End))
                    merged[^1] = previous with { End = interval.End };
            }

            var groups = new List<PlannedVideoGroup>(merged.Count);
            var remainingFrames = JoinerVideoVerification.MaxRetainedFrames;
            long remainingBytes = JoinerVideoVerification.MaxComparisonBytes;
            foreach (var interval in merged)
            {
                var slices = new List<JoinerVideoSlice>();
                var codec = GetPart(interval.Start.Part).Cut.Codec;
                for (var part = interval.Start.Part; part <= interval.End.Part; part++)
                {
                    token.ThrowIfCancellationRequested();
                    var (index, cut, partEnd) = GetPart(part);
                    if (cut.Codec != codec)
                        throw InvalidProofWindow(index.SourcePath, "The neighboring video ranges have different codecs.");
                    var first = part == interval.Start.Part ? interval.Start : Point(part, cut.First);
                    var end = part == interval.End.Part ? interval.End : partEnd;
                    if (end.Position <= first.Position || end.Pts <= first.Pts)
                        throw InvalidProofWindow(index.SourcePath, "The retained video probe window is empty.");
                    var (referenceStart, referenceEnd) = ReferenceWindow(index, first, end);
                    remainingBytes -= referenceEnd - referenceStart;
                    if (remainingBytes < 0)
                        throw InvalidProofWindow(index.SourcePath, "The video seam probe exceeds its byte budget.");

                    var expected = new List<long>();
                    var current = index.FrameAtOrAfter(first.Pts);
                    if (current?.Pts != first.Pts)
                        throw InvalidProofWindow(index.SourcePath, "The video probe cannot identify its first retained picture.");
                    while (current is { } frame && frame.Pts < end.Pts)
                    {
                        token.ThrowIfCancellationRequested();
                        if (--remainingFrames < 0)
                            throw InvalidProofWindow(index.SourcePath, "The video seam probe exceeds its picture budget.");
                        expected.Add(index.Pts90k(frame.Pts));
                        current = index.FrameAtOrAfter(frame.Pts + 1);
                    }
                    slices.Add(new(part, plan.Transport[part].Span, first.Position, end.Position,
                        index.Pts90k(first.Pts), index.Pts90k(end.Pts), referenceStart, referenceEnd, expected,
                        VerifyEntry: cut.First.TransportGop?.Continuity?.VerifyEntry == true));
                }
                groups.Add(new(new(codec, slices), interval.Seams));
            }
            return groups;
        }
        finally
        {
            foreach (var part in parts.Values)
                part.Index.Dispose();
        }

        ProbePoint WalkBackFromSeam(int part, int remaining)
        {
            for (;; part--)
            {
                var (index, cut, end) = GetPart(part);
                var pts = end.Pts;
                while (remaining > 0 && pts > cut.First.Pts)
                {
                    token.ThrowIfCancellationRequested();
                    var frame = index.FrameAtOrBefore(pts - 1);
                    if (frame is not { } previous || previous.Pts < cut.First.Pts)
                        throw InvalidProofWindow(index.SourcePath, "The previous retained pictures cannot be located.");
                    pts = previous.Pts;
                    remaining--;
                }
                if (remaining == 0)
                {
                    var anchor = index.KeyFrameAtOrBefore(pts);
                    return anchor.Pts > cut.First.Pts && index.IsTransportJoinBoundary(anchor, forward: true)
                        ? Point(part, anchor) : Point(part, cut.First);
                }
                if (part == 0)
                    return Point(part, cut.First);
            }
        }

        ProbePoint WalkForwardFromSeam(int part, int remaining)
        {
            for (;; part++)
            {
                var (index, cut, end) = GetPart(part);
                ClipFrame? current = cut.First;
                while (current is { } frame && frame.Pts < end.Pts)
                {
                    token.ThrowIfCancellationRequested();
                    if (--remaining == 0)
                        return FindProbeEnd(index, frame.Pts + 1, end);
                    current = index.FrameAtOrAfter(frame.Pts + 1);
                }
                if (part == plan.Transport.Count - 1)
                    return end;
            }
        }

        (MediaClipIndex Index, VideoProbeCut Cut, ProbePoint End) GetPart(int part)
        {
            token.ThrowIfCancellationRequested();
            if (parts.TryGetValue(part, out var opened))
                return opened;
            var transport = plan.Transport[part];
            var path = transport.Span.SourcePath;
            var cut = transport.Video ?? throw InvalidProofWindow(path, "The neighboring TS range has no verified video entry point.");
            if (parts.Count >= MaxProbeParts)
                throw InvalidProofWindow(path, "Too many neighboring video ranges are needed to verify this seam.");
            var index = OpenIndex(path, cut.Video, token);
            try
            {
                var end = cut.End is { } finite ? Point(part, finite) : EndOfSource(index, part, token);
                parts.Add(part, opened = (index, cut, end));
                return opened;
            }
            catch
            {
                index.Dispose();
                throw;
            }
        }
    }

    private static ProbePoint FindProbeEnd(MediaClipIndex index, long pts, ProbePoint end)
    {
        if (pts >= end.Pts)
            return end;
        var before = index.KeyFrameAtOrBefore(pts);
        ClipFrame? candidate = before.Pts >= pts ? before : index.KeyFrameAfter(before.Pts);
        for (var attempt = 0; attempt < 16 && candidate is { } frame && frame.Pts < end.Pts; attempt++)
        {
            if (index.IsTransportJoinBoundary(frame, forward: false))
                return Point(end.Part, frame);
            candidate = index.KeyFrameAfter(frame.Pts);
        }
        return end;
    }

    private static (long Start, long End) ReferenceWindow(MediaClipIndex index, ProbePoint first, ProbePoint end)
    {
        var startPosition = first.Position;
        var endPosition = end.Position;
        // 在时间和字节数允许的范围内，尽量把原片前后相邻的 GOP 纳入参考窗口。
        var previous = index.KeyFrameAtOrBefore(first.Pts - 1);
        if (previous.Pts < first.Pts && previous.Position < first.Position &&
            first.Position - previous.Position <= MaxContextBytes &&
            index.Seconds(first.Pts) - index.Seconds(previous.Pts) <= MaxContextSeconds &&
            index.IsTransportJoinBoundary(previous, forward: true))
            startPosition = previous.Position;
        if (index.KeyFrameAfter(end.Pts) is { } next && next.Position > end.Position &&
            next.Position - end.Position <= MaxContextBytes &&
            index.Seconds(next.Pts) - index.Seconds(end.Pts) <= MaxContextSeconds &&
            index.IsTransportJoinBoundary(next, forward: false))
            endPosition = next.Position;
        return (startPosition, endPosition);
    }

    private static ProbePoint EndOfSource(MediaClipIndex index, int part, CancellationToken token)
    {
        if (index.FrameAtOrBefore(index.ToPts(index.Duration + 1)) is not { } last ||
            index.FrameAtOrAfter(last.Pts + 1) is not null)
            throw InvalidProofWindow(index.SourcePath, "The last video picture cannot be verified.");
        var duration = index.DisplayDuration(last);
        if (duration <= 0)
            throw InvalidProofWindow(index.SourcePath, "The last video presentation time cannot be verified.");
        using var source = TsJoinService.OpenSource(MediaFileAccessHost.Current, index.SourcePath);
        var layout = TsPacketLayout.Detect(source, token);
        layout.EnsureSupported(standardOnly: true);
        return new(part, last.Pts + duration, TsPacketRecovery.CompleteEnd(source, layout, source.Length));
    }

    private static ProbePoint Point(int part, ClipFrame frame) => new(part, frame.Pts, frame.Position);

    private static bool After(ProbePoint point, ProbePoint other) =>
        point.Part > other.Part || point.Part == other.Part && point.Position > other.Position;

    private static InvalidDataException InvalidProofWindow(string path, string diagnostic) =>
        WithJoinerError(new InvalidDataException($"{path}: {diagnostic}"), JoinerExportError.VideoVerificationUnavailable, path);
}
