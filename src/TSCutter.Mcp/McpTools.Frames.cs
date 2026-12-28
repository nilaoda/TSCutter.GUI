using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using ModelContextProtocol.Protocol;
using TSCutter.Core.Editing;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Media;
using static TSCutter.FFmpeg.Editing.Export.ClipCutPlanning;

namespace TSCutter.Mcp;

/// <summary>contact_sheet 与 frames_around：把画面拼成网格图返回，供大模型认出内容、选定边界。</summary>
internal static partial class McpTools
{
    private const int MaximumSheetTiles = 60;
    private const int MaximumSheetColumns = 10;
    private const int MinimumTileWidth = 96;
    private const int MaximumTileWidth = 960;

    /// <summary>
    /// 网格图的像素预算：长边不超过 1568 像素，按 28×28 像素块计不超过 1568 块（约 123 万像素）。这是 Claude 标准档不缩小图片的上限，
    /// 也低于一次请求中图片超过 20 张时对单张尺寸更严的限制；超出的部分会被模型端缩小，只多占传输与上下文，格子反而更难看清。
    /// </summary>
    private const int MaximumSheetEdge = 1568;
    private const int MaximumSheetPatches = 1568;
    private const int SheetPatchSize = 28;
    private const int MaximumAroundFrames = 24;
    private const int SheetQuality = 75;

    /// <summary>两个工具共用：格子的最大宽度。</summary>
    private static readonly McpIntegerParameter TileWidth = new("tile_width", MinimumTileWidth, MaximumTileWidth,
        "Largest tile width in pixels. Default 320; use up to 960 with a few frames to read small text. Tiles are made smaller when needed so that the image stays within 1568x1568 pixels and about 1.2 megapixels.");

    private static readonly McpTimeParameter SheetEnd = new("end", "End time in seconds or HH:MM:SS.mmm. Default: end of the video.");
    private static readonly McpIntegerParameter SheetCount = new("count", 1, MaximumSheetTiles,
        "Number of frames. Default 24. Give either count or interval.");
    private static readonly McpTimeParameter SheetInterval = new("interval",
        "Seconds between samples, in seconds or HH:MM:SS.mmm, instead of count: frames are taken at start, start + interval and so on up to and including end, at most 60 of them, so end can be at most 59 intervals after start.");
    private static readonly McpIntegerParameter SheetColumns = new("columns", 1, MaximumSheetColumns,
        "Tiles per row. Default: chosen to make the tiles as large as possible.");
    private static readonly McpBooleanParameter SheetKeyFramesOnly = new("keyframes_only",
        "Show the keyframe at or before each sample time instead of the frame at the time. Default false.");

    /// <summary>contact_sheet：在一段时间内均匀取画面，拼成一张网格图。</summary>
    private static McpToolDefinition ContactSheetTool => McpTool("contact_sheet", "TSCutter contact sheet",
        "TSCutter: evenly samples frames between start and end and returns them as one grid image (JPEG), with the time of each tile listed in text. Tiles that are almost entirely black are marked and drawn brightened, so that a dark scene can be told from a black break.",
        [SourcePath, RangeStart, SheetEnd, SheetCount, SheetInterval, SheetColumns, TileWidth, SheetKeyFramesOnly],
        readOnly: true, McpContactSheet);

    private static readonly McpTimeParameter AroundTime = new("time", "Center time in seconds or HH:MM:SS.mmm. Give either time or pts.");
    private static readonly McpPtsParameter AroundPts = new("pts",
        "pts of a frame listed by another call, to center exactly on that frame. Give either time or pts.");
    private static readonly McpIntegerParameter AroundBefore = new("before", 0, MaximumAroundFrames,
        "Frames before the center. Default 4.");
    private static readonly McpIntegerParameter AroundAfter = new("after", 0, MaximumAroundFrames,
        "Frames after the center. Default 5.");
    private static readonly McpBooleanParameter AroundKeyFramesOnly = new("keyframes_only",
        "Step through keyframes instead of frames. Default: true when the file only allows keyframe cuts.");

    /// <summary>frames_around：一个时刻前后连续的画面或关键帧，用来选定准确的边界。</summary>
    private static McpToolDefinition FramesAroundTool => McpTool("frames_around", "TSCutter frames around a time",
        "TSCutter: consecutive frames (or keyframes) before and after a time as one grid image (JPEG), for choosing an exact cut point. Black frames are marked and drawn brightened as in contact_sheet.",
        [SourcePath, AroundTime, AroundPts, AroundBefore, AroundAfter, TileWidth, AroundKeyFramesOnly],
        readOnly: true, McpFramesAround);

    private static CallToolResult McpContactSheet(McpArguments args, CancellationToken token)
    {
        var path = args.ExistingFile(SourcePath);
        var requestedCount = args.Get(SheetCount);
        var interval = args.Get(SheetInterval);
        if (requestedCount is not null && interval is not null)
            throw new McpToolException("Give either count or interval, not both.");
        if (interval is <= 0)
            throw new McpToolException("interval must be greater than 0.");
        var columns = args.Get(SheetColumns);
        var tileWidth = args.Get(TileWidth) ?? 320;
        var keyFramesOnly = args.Get(SheetKeyFramesOnly) ?? false;
        using var index = OpenMcpIndex(path, token);
        var start = args.Get(RangeStart) ?? 0;
        var end = args.Get(SheetEnd) ?? index.Duration;
        if (start < 0 || end > index.Duration + ClipRangePlanner.BoundaryTolerance || end < start)
            throw new McpToolException(
                $"The range {McpClock(start)}-{McpClock(end)} is outside the video (0 to {McpClock(index.Duration)}).");
        var count = requestedCount ?? 24;
        if (interval is { } step)
        {
            // 留出极小的余量，使 0–60 秒每 1 秒取样这类整除的区间包含终点。
            var samples = (long)Math.Floor((end - start) / step + 1e-9) + 1;
            if (samples > MaximumSheetTiles)
                throw new McpToolException(string.Create(CultureInfo.InvariantCulture,
                    $"An interval of {McpSeconds(step)} s gives {samples} frames from {McpClock(start)} to {McpClock(end)}; " +
                    $"at most {MaximumSheetTiles} fit in one image. Use a longer interval or split the range into several calls."));
            count = (int)samples;
        }
        var frames = Enumerable.Range(0, count)
            .Select(i => interval is { } spacing ? start + spacing * i
                : count == 1 ? start : start + (end - start) * i / (count - 1))
            .Select(seconds => FrameAt(index, seconds, keyFramesOnly))
            .DistinctBy(frame => frame.Pts).OrderBy(frame => frame.Pts).ToArray();
        return McpSheet(index, frames, columns, tileWidth, null, token);
    }

    private static CallToolResult McpFramesAround(McpArguments args, CancellationToken token)
    {
        var path = args.ExistingFile(SourcePath);
        var before = args.Get(AroundBefore) ?? 4;
        var after = args.Get(AroundAfter) ?? 5;
        var tileWidth = args.Get(TileWidth) ?? 320;
        using var index = OpenMcpIndex(path, token);
        var givenPts = args.Get(AroundPts);
        var givenTime = args.Get(AroundTime);
        if (givenPts is not null && givenTime is not null)
            throw new McpToolException("Give either time or pts, not both.");
        var time = givenPts is { } exact ? index.Seconds(exact)
            : givenTime ?? throw new McpToolException("time or pts is required.");
        if (time < 0 || time > index.Duration + ClipRangePlanner.BoundaryTolerance)
            throw new McpToolException($"{(givenPts is { } outside ? $"pts {outside}" : McpClock(time))} is outside the video " +
                                       $"(0 to {McpClock(index.Duration)}).");
        var keyFramesOnly = args.Get(AroundKeyFramesOnly) ??
                            FrameAccurateSupportOf(path, index, ClipSourceOf(path, index, token), token) != FrameAccurateSupport.Supported;

        var center = givenPts is not { } pts ? FrameAt(index, time, keyFramesOnly)
            : keyFramesOnly ? index.KeyFrameAtOrBefore(pts)
            : index.FrameAtOrAfter(pts) ?? index.FrameAtOrBefore(pts) ?? index.KeyFrameAtOrBefore(pts);
        var frames = new List<ClipFrame> { center };
        for (var i = 0; i < before; i++)
        {
            var previous = keyFramesOnly ? index.KeyFrameAtOrBefore(frames[0].Pts - 1) : index.FrameAtOrBefore(frames[0].Pts - 1);
            if (previous is not { } frame || frame.Pts >= frames[0].Pts)
                break;
            frames.Insert(0, frame);
        }
        for (var i = 0; i < after; i++)
        {
            var next = keyFramesOnly ? index.KeyFrameAfter(frames[^1].Pts) : index.FrameAtOrAfter(frames[^1].Pts + 1);
            if (next is not { } frame)
                break;
            frames.Add(frame);
        }
        var note = keyFramesOnly ? "Showing keyframes only; cuts can be made at these frames." : "Showing consecutive frames.";
        return McpSheet(index, frames, null, tileWidth, (center.Pts, note), token);
    }

    /// <summary>网格的列数与每格尺寸（像素）。</summary>
    internal readonly record struct SheetLayout(int Columns, int TileWidth, int TileHeight);

    /// <summary>
    /// 在网格图的像素预算内为 <paramref name="count"/> 个画面选择列数与格子尺寸。画面按方形像素为
    /// <paramref name="frameWidth"/>×<paramref name="frameHeight"/>，格宽不超过 <paramref name="preferredWidth"/>，也不放大画面；
    /// 未指定列数时选格子最大的列数，格子一样大时取列数多的，按时间顺序横向阅读。最大的格子仍窄于 96 像素（画面本身更窄时以画面宽为准）时返回 null。
    /// </summary>
    internal static SheetLayout? PlanSheet(int count, int? columns, int preferredWidth, int frameWidth, int frameHeight)
    {
        var aspect = frameHeight / (double)frameWidth;
        var widest = Math.Min(preferredWidth, frameWidth);
        SheetLayout? best = null;
        var candidates = columns is { } chosen ? [Math.Min(chosen, count)] : Enumerable.Range(1, Math.Min(count, MaximumSheetColumns));
        foreach (var candidate in candidates)
        {
            for (var width = widest; width >= (best?.TileWidth ?? 1); width--)
            {
                var height = Math.Max(1, (int)Math.Round(width * aspect));
                var (sheetWidth, sheetHeight) = ContactSheet.Size(count, candidate, width, height);
                if (sheetWidth > MaximumSheetEdge || sheetHeight > MaximumSheetEdge ||
                    Patches(sheetWidth) * Patches(sheetHeight) > MaximumSheetPatches)
                    continue;
                best = new SheetLayout(candidate, width, height);
                break;
            }
        }
        return best is { } layout && layout.TileWidth >= Math.Min(MinimumTileWidth, widest) ? layout : null;

        static int Patches(int pixels) => (pixels + SheetPatchSize - 1) / SheetPatchSize;
    }

    /// <summary>
    /// 把画面拼成网格图返回：按第一个画面的比例确定列数与格子尺寸（见 <see cref="PlanSheet"/>），各画面按比例放进格子，
    /// 左上角标出序号与时间，避免大模型数错行列。文字按从左到右、从上到下的顺序列出每一格的时间与 PTS，
    /// <paramref name="center"/> 标出所请求时刻对应的画面，几乎全黑的画面标为黑场。解码不了的画面画成打叉的格子并在文字中注明，全部解码不了时报错。
    /// </summary>
    private static CallToolResult McpSheet(MediaClipIndex index, IReadOnlyList<ClipFrame> frames, int? columns, int tileWidth,
        (long Pts, string Note)? center, CancellationToken token)
    {
        // 解码不了的画面（例如录像末尾不完整的一帧）记为 null，画成打叉的格子，其余画面照常返回。
        var tiles = new List<Frame?>(frames.Count);
        string[] black;
        using var status = McpProgress.Open();
        SheetLayout? planned = null;
        byte[] jpeg;
        try
        {
            using var reader = new FrameSnapshotReader(index, token);
            foreach (var frame in frames)
            {
                token.ThrowIfCancellationRequested();
                // 格子尺寸按第一个解码成功的画面确定。
                tiles.Add(TryCapture(() => planned is { } known
                    ? reader.CaptureFitted(frame, known.TileWidth, known.TileHeight)
                    : reader.CaptureScaled(frame, (width, height) =>
                    {
                        var plan = PlanSheet(frames.Count, columns, tileWidth, width, height) ?? throw new McpToolException(
                            $"{frames.Count} frames do not fit legibly in one image" +
                            (columns is null ? "" : $" with {columns} per row") +
                            "; request fewer frames or split the time range into several calls.");
                        planned = plan;
                        return FrameSnapshotReader.FitSize(width, height, plan.TileWidth, plan.TileHeight);
                    })));
                status.Report("frames", "Decoding frames", tiles.Count * 100.0 / frames.Count);
            }
            if (planned is null)
                throw new McpToolException(frames.Count == 1
                    ? IsLastFrame(index, frames[0])
                        ? $"The last frame of the recording, at {McpTime(index.Seconds(frames[0].Pts), frames[0].Pts)}, is incomplete and cannot be decoded. Recordings often end this way; use an earlier frame."
                        : $"The frame at {McpTime(index.Seconds(frames[0].Pts), frames[0].Pts)} could not be decoded; the recording may be damaged there."
                    : $"None of the {frames.Count} frames from {McpClock(index.Seconds(frames[0].Pts))} to " +
                      $"{McpClock(index.Seconds(frames[^1].Pts))} could be decoded; the recording may be damaged there.");
            var layout = planned.Value;
            black = tiles.Select(BrightenIfBlack).ToArray();
            jpeg = ContactSheet.Compose(tiles, layout.Columns, layout.TileWidth, layout.TileHeight, SheetQuality,
                labels: frames.Select((frame, i) => $"{i + 1} {McpClock(index.Seconds(frame.Pts))}").ToArray());
        }
        finally
        {
            status.End();
            foreach (var tile in tiles)
                tile?.Dispose();
        }

        var sheet = planned.Value;
        var failed = frames.Where((_, i) => tiles[i] is null).ToArray();
        var text = new StringBuilder();
        if (center is { Note: var note })
            text.AppendLine(note);
        if (failed.Length > 0)
            text.AppendLine(UndecodableNote(failed.Length, failed.Length == 1 && IsLastFrame(index, failed[0])));
        text.AppendLine(CultureInfo.InvariantCulture,
            $"{frames.Count} tile(s) of {sheet.TileWidth}x{sheet.TileHeight} px, {sheet.Columns} per row, numbered left to right, top to bottom; each tile shows its number and time in its top-left corner:");
        for (var i = 0; i < frames.Count; i++)
        {
            var seconds = index.Seconds(frames[i].Pts);
            var marks = (frames[i].KeyFrame ? ", keyframe" : "") + (center?.Pts == frames[i].Pts ? ", requested time" : "") +
                        black[i] +
                        (tiles[i] is not null ? "" : IsLastFrame(index, frames[i])
                            ? ", could not be decoded: incomplete last frame of the recording" : ", could not be decoded");
            text.AppendLine(CultureInfo.InvariantCulture,
                $"{i + 1}. {McpClock(seconds)} ({McpSeconds(seconds)} s, pts {frames[i].Pts}{marks})");
        }
        if (black.Any(mark => mark.Length > 0))
            text.AppendLine(BlackTileNote);
        return new CallToolResult
        {
            Content = [ImageContentBlock.FromBytes(jpeg, "image/jpeg"), new TextContentBlock { Text = text.ToString() }]
        };
    }

    /// <summary>
    /// 网格图中有画面解码不了时的说明。录像常以不完整的一帧结束，只有文件最后一帧解码不了时（<paramref name="onlyLastFrame"/>）
    /// 说明这一点，以免大模型以为录像损坏；其他位置解码不了时说明那里可能损坏。
    /// </summary>
    internal static string UndecodableNote(int failed, bool onlyLastFrame) => onlyLastFrame
        ? "The last frame of the recording could not be decoded and is drawn as a crossed-out tile. Recordings often end with an " +
          "incomplete frame; this does not mean the recording is damaged. End a clip on an earlier frame."
        : string.Create(CultureInfo.InvariantCulture,
            $"{failed} frame(s) could not be decoded and are drawn as crossed-out tiles; the recording may be damaged there. Do not place a boundary on them.");

    /// <summary>
    /// 几乎全黑的格子就地提亮，让暗画面看得出来，并返回写在该格文字中的标记：黑场，或隐约有画面；其他格子不变，返回空文本。
    /// </summary>
    private static string BrightenIfBlack(Frame? tile)
    {
        if (tile is null || !ContactSheet.IsBlack(tile))
            return "";
        var faint = ContactSheet.HasFaintPicture(tile);
        ContactSheet.Brighten(tile);
        return faint ? ", black with a faint picture" : ", black";
    }

    /// <summary>有格子标为黑场时附在文字中的说明。</summary>
    private const string BlackTileNote =
        "Tiles marked black are almost entirely black and are drawn brightened: a real black break still shows nothing but perhaps a logo, " +
        "while a dark scene of the programme shows its picture. Do not cut a dark scene off as if it were a black break.";

    private static bool IsLastFrame(MediaClipIndex index, ClipFrame frame) => index.FrameAtOrAfter(frame.Pts + 1) is null;

    /// <summary>截取一个画面；画面解码不了（数据损坏或录像在此截断）时返回 null。</summary>
    internal static Frame? TryCapture(Func<Frame> capture)
    {
        try
        {
            return capture();
        }
        catch (Exception exception) when (exception is InvalidDataException or FFmpegException)
        {
            return null;
        }
    }
}
