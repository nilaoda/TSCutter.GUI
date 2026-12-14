using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using ModelContextProtocol.Protocol;
using TSCutter.Core.Editing;
using TSCutter.FFmpeg.Media;

namespace TSCutter.CLI;

/// <summary>
/// MCP 的黑场扫描：逐帧解码一段时间，列出连续的黑场，以及每段黑场之前最后一帧和之后第一帧有内容的画面。
/// 节目与插播常在黑场处交界，大模型据此不看图片就能找到候选边界，再用 frames_around 逐个确认。
/// 每次最多扫描 <see cref="MaximumBlackScanSeconds"/> 秒。电影和老剧里常有大量一两帧的闪黑，可以只列不短于给定帧数的黑场；
/// 插播交界处的黑场也常常只有几帧，所以默认全部列出。
/// </summary>
internal static partial class Commands
{
    private const double MaximumBlackScanSeconds = 1800;
    private const int MaximumListedBlackStretches = 60;

    /// <summary>连续的黑场：首尾两帧，以及前后紧挨着的有内容画面（范围边缘之外没有扫描时为 null）。</summary>
    internal readonly record struct BlackStretch(long FirstPts, long LastPts, int Frames, long? BeforePts, long? AfterPts);

    /// <summary>把按 PTS 排列的扫描结果合并成连续的黑场。</summary>
    internal static IReadOnlyList<BlackStretch> BlackStretches(IReadOnlyList<ScannedFrame> frames)
    {
        var stretches = new List<BlackStretch>();
        for (var i = 0; i < frames.Count; i++)
        {
            if (!frames[i].Black)
                continue;
            var first = i;
            while (i + 1 < frames.Count && frames[i + 1].Black)
                i++;
            stretches.Add(new BlackStretch(frames[first].Pts, frames[i].Pts, i - first + 1,
                first > 0 ? frames[first - 1].Pts : null, i + 1 < frames.Count ? frames[i + 1].Pts : null));
        }
        return stretches;
    }

    private static CallToolResult McpBlackFrames(McpArguments args, CancellationToken token)
    {
        var path = args.ExistingFile("path");
        var minimumFrames = args.Integer("min_frames", 1, 1, 250);
        using var index = OpenMcpIndex(path, token);
        var start = args.Time("start") ?? 0;
        var end = args.Time("end") ?? Math.Min(index.Duration, start + MaximumBlackScanSeconds);
        if (start < 0 || end > index.Duration + ClipRangePlanner.BoundaryTolerance || !(end > start))
            throw new McpToolException(
                $"The range {McpClock(start)}-{McpClock(end)} is outside the video (0 to {McpClock(index.Duration)}) or empty.");
        if (end - start > MaximumBlackScanSeconds + 1e-6)
            throw new McpToolException(string.Create(CultureInfo.InvariantCulture,
                $"At most {MaximumBlackScanSeconds} seconds can be scanned per call; split the range into several calls."));

        // 范围比一帧还短、落在两帧之间时没有画面可扫，与解码失败分开说明。
        if (index.FrameAtOrAfter(index.ToPts(start)) is not { } firstFrame || firstFrame.Pts > index.ToPts(end))
            throw new McpToolException(
                $"No frame is shown from {McpClock(start)} to {McpClock(end)}; the range is shorter than one frame. Use a longer range.");

        var status = new ProgressLine(CLIText.For(CLILanguage.English));
        IReadOnlyList<ScannedFrame> frames;
        try
        {
            frames = BlackFrameScanner.Scan(index, index.ToPts(start), index.ToPts(end),
                share => status.Report("frames", "Scanning frames", share * 100), token);
        }
        finally
        {
            status.End();
        }
        if (frames.Count == 0)
            throw new McpToolException(
                $"No frame from {McpClock(start)} to {McpClock(end)} could be decoded; the recording may be damaged there.");

        var all = BlackStretches(frames);
        var stretches = all.Where(stretch => stretch.Frames >= minimumFrames).ToArray();
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture,
            $"Scanned {frames.Count} frames from {McpClock(start)} to {McpClock(end)}: {stretches.Length} stretch(es) of ");
        text.AppendLine(minimumFrames > 1
            ? string.Create(CultureInfo.InvariantCulture,
                $"at least {minimumFrames} black frames ({all.Count - stretches.Length} shorter one(s) left out).")
            : "black frames (frames that are almost entirely black; a small logo on black still counts).");
        if (stretches.Length > 0)
            text.AppendLine("Programmes and breaks usually meet next to black frames, but not every black stretch is a boundary " +
                            "and not every boundary has one. A scene that is almost entirely black, such as a night shot lit by a single small lamp, " +
                            "also counts as black, so a long stretch may belong to the programme itself and the boundary may be at either end of it; " +
                            "a dark scene that still shows more of the picture is not listed. " +
                            "Check both ends of each candidate with frames_around (pass a listed pts).");
        foreach (var (stretch, i) in stretches.Take(MaximumListedBlackStretches).Select((stretch, i) => (stretch, i)))
        {
            var before = stretch.BeforePts is { } beforePts ? $"last frame before {McpTime(index.Seconds(beforePts), beforePts)}"
                : "starts at the beginning of the range";
            var after = stretch.AfterPts is { } afterPts ? $"first frame after {McpTime(index.Seconds(afterPts), afterPts)}"
                : "runs to the end of the range";
            text.AppendLine(CultureInfo.InvariantCulture,
                $"{i + 1}. {McpTime(index.Seconds(stretch.FirstPts), stretch.FirstPts)} - " +
                $"{McpTime(index.Seconds(stretch.LastPts), stretch.LastPts)}, {stretch.Frames} frame(s); {before}; {after}");
        }
        if (stretches.Length > MaximumListedBlackStretches)
            text.AppendLine(CultureInfo.InvariantCulture,
                $"{stretches.Length - MaximumListedBlackStretches} more stretch(es) are not listed; scan a shorter range to see them, " +
                $"or raise min_frames to leave out short flashes (black frames where programmes and breaks meet can be only a few frames long).");
        return McpText(text.ToString());
    }
}
