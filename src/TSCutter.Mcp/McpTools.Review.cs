using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using ModelContextProtocol.Protocol;
using TSCutter.Core.Editing;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Media;

namespace TSCutter.Mcp;

/// <summary>
/// 写出片段后的边界核对图：每个边界一行，片段外两帧、片段内两帧，保留的画面画绿框、剪掉的画红框。
/// 大模型选定边界时常只看了黑场或过渡的一端；写出结果直接附上每个边界两侧的画面，不必靠它记得再去查看。
/// 每张图最多 <see cref="ReviewRowsPerImage"/> 行，片段更多时分成几张。
/// </summary>
internal static partial class McpTools
{
    private const int ReviewRowsPerImage = 8;
    private const int ReviewFramesPerSide = 2;
    private const int ReviewTileWidth = 320;

    /// <summary>核对图中的一行：第几个片段（从 1 起）、起点还是终点，以及四格的画面（没有画面处为 null）和边框。</summary>
    internal sealed record BoundaryRow(int Clip, bool Start, ClipFrame?[] Frames, TileBorder[] Borders);

    /// <summary>按字节剪辑的片段在源文件中的范围：从起点画面所在的包起，到终点处的字节位置为止（-1 表示到文件结尾）。</summary>
    internal readonly record struct ByteRange(long Start, long End);

    /// <summary>按关键帧剪辑 TS 时各片段的字节范围；其他剪法按显示时间剪辑，返回 null。</summary>
    private static IReadOnlyList<ByteRange>? ByteCut(ClipPointFile file) =>
        file.CutMode == ClipCutMode.KeyFrame && !file.TimeBasedSource
            ? file.Clips.Select(clip => new ByteRange(clip.StartPosition, clip.EndPosition)).ToArray()
            : null;

    /// <summary>
    /// 每个片段的起点一行（起点帧前两帧、起点帧和下一帧）和终点一行（上一帧、终点帧和后两帧）；到文件结尾的片段没有终点行。
    /// 文件开头或结尾之外没有画面的格子留空。按显示时间剪辑时，起点之前和终点之后的画面剪掉，其余保留。
    /// 给出 <paramref name="byteCut"/>（按关键帧剪辑 TS）时，成品是源文件中的一段字节，画面按它的包是否落在这段字节内判断：
    /// 显示顺序与解码顺序不同，关键帧附近的画面可能不按显示顺序保留或剪掉。
    /// </summary>
    internal static IReadOnlyList<BoundaryRow> BoundaryRows(MediaClipIndex index, IReadOnlyList<ClipPointResult> results,
        IReadOnlyList<ByteRange>? byteCut = null)
    {
        var rows = new List<BoundaryRow>();
        for (var i = 0; i < results.Count; i++)
        {
            var range = byteCut?[i];
            var start = index.FrameAtOrAfter(results[i].StartPts) ?? index.FrameAtOrBefore(results[i].StartPts);
            if (start is { } first)
            {
                ClipFrame?[] frames = [.. Before(first, ReviewFramesPerSide), first, .. After(first, ReviewFramesPerSide - 1)];
                rows.Add(new BoundaryRow(i + 1, true, frames,
                    Borders(frames, [TileBorder.Removed, TileBorder.Removed, TileBorder.Kept, TileBorder.Kept], range)));
            }
            if (results[i].EndPts is { } endPts && (index.FrameAtOrBefore(endPts) ?? index.FrameAtOrAfter(endPts)) is { } last)
            {
                ClipFrame?[] frames = [.. Before(last, ReviewFramesPerSide - 1), last, .. After(last, ReviewFramesPerSide)];
                rows.Add(new BoundaryRow(i + 1, false, frames,
                    Borders(frames, [TileBorder.Kept, TileBorder.Kept, TileBorder.Removed, TileBorder.Removed], range)));
            }
        }
        return rows;

        // 按字节剪辑时以画面的包位置判断；位置未知的画面按显示顺序。
        static TileBorder[] Borders(ClipFrame?[] frames, TileBorder[] byDisplay, ByteRange? range) =>
            frames.Select((frame, i) => range is { } bytes && frame is { Position: >= 0 } known
                ? known.Position >= bytes.Start && (bytes.End < 0 || known.Position < bytes.End) ? TileBorder.Kept : TileBorder.Removed
                : byDisplay[i]).ToArray();

        // 按时间顺序取紧挨着的画面，不够时在外侧补 null。
        ClipFrame?[] Before(ClipFrame frame, int count)
        {
            var frames = new ClipFrame?[count];
            var current = frame;
            for (var i = count - 1; i >= 0 && index.FrameAtOrBefore(current.Pts - 1) is { } previous; i--)
                frames[i] = current = previous;
            return frames;
        }

        ClipFrame?[] After(ClipFrame frame, int count)
        {
            var frames = new ClipFrame?[count];
            var current = frame;
            for (var i = 0; i < count && index.FrameAtOrAfter(current.Pts + 1) is { } next; i++)
                frames[i] = current = next;
            return frames;
        }
    }

    /// <summary>
    /// 生成边界核对图与说明文字。解码不了的画面画成打叉的格子；全部解码不了时不返回图片，只在文字中说明。
    /// </summary>
    private static (IReadOnlyList<ContentBlock> Images, string Text) McpBoundaryReview(MediaClipIndex index,
        IReadOnlyList<BoundaryRow> rows, IReadOnlyList<string> names, bool byteCut, CancellationToken token)
    {
        var text = new StringBuilder();
        var images = new List<ContentBlock>();
        if (rows.Count == 0)
            return (images, "");
        text.AppendLine(CultureInfo.InvariantCulture,
            $"Boundary check: {rows.Count} row(s), one per boundary, with two frames on each side, in " +
            $"{(rows.Count + ReviewRowsPerImage - 1) / ReviewRowsPerImage} image(s) of up to {ReviewRowsPerImage} rows. " +
            $"Tiles with a green border are kept in the clip and tiles with a red border are cut away; an empty cell means there is no frame there. " +
            $"Look at every row before finishing: the green tiles must be the programme and the red ones must not. If the programme carries on into a red tile " +
            $"(the same shot, or a dark scene that goes on), or a green tile is channel content, move that boundary (check it with frames_around) and write the clips again with overwrite true.");
        if (byteCut)
            text.AppendLine("With keyframe precision this file is cut as a run of bytes, so frames next to a keyframe are kept or cut " +
                            "by where they are stored, which can differ from the order they are shown in; the borders follow the bytes.");

        using var status = McpProgress.Open();
        try
        {
            using var reader = new FrameSnapshotReader(index, token);
            var decoded = 0;
            var blackNoted = false;
            var total = rows.Sum(row => row.Frames.Count(frame => frame is not null));
            for (var offset = 0; offset < rows.Count; offset += ReviewRowsPerImage)
            {
                var group = rows.Skip(offset).Take(ReviewRowsPerImage).ToArray();
                var frames = group.SelectMany(row => row.Frames).ToArray();
                var borders = group.SelectMany(row => row.Borders.Select((border, i) => row.Frames[i] is null ? TileBorder.Empty : border))
                    .ToArray();
                var tiles = new List<Frame?>(frames.Length);
                var failed = new bool[frames.Length];
                var black = new string[frames.Length];
                SheetLayout? planned = null;
                try
                {
                    foreach (var frame in frames)
                    {
                        token.ThrowIfCancellationRequested();
                        if (frame is not { } known)
                        {
                            tiles.Add(null);
                            continue;
                        }
                        tiles.Add(TryCapture(() => planned is { } layout
                            ? reader.CaptureFitted(known, layout.TileWidth, layout.TileHeight)
                            : reader.CaptureScaled(known, (width, height) =>
                            {
                                var plan = PlanSheet(frames.Length, 4, ReviewTileWidth, width, height) ??
                                           throw new McpToolException("The boundary check does not fit in one image.");
                                planned = plan;
                                return FrameSnapshotReader.FitSize(width, height, plan.TileWidth, plan.TileHeight);
                            })));
                        status.Report("frames", "Decoding boundary frames", ++decoded * 100.0 / total);
                    }
                    for (var i = 0; i < frames.Length; i++)
                    {
                        failed[i] = frames[i] is not null && tiles[i] is null;
                        black[i] = BrightenIfBlack(tiles[i]);
                    }
                    if (planned is { } sheet)
                        images.Add(ImageContentBlock.FromBytes(ContactSheet.Compose(tiles, 4, sheet.TileWidth, sheet.TileHeight,
                            SheetQuality, labels: frames.Select(frame => frame is { } known ? McpClock(index.Seconds(known.Pts)) : "").ToArray(),
                            borders: borders), "image/jpeg"));
                }
                finally
                {
                    foreach (var tile in tiles)
                        tile?.Dispose();
                }

                text.AppendLine(images.Count == offset / ReviewRowsPerImage + 1
                    ? $"Image {offset / ReviewRowsPerImage + 1}:"
                    : $"Image {offset / ReviewRowsPerImage + 1} is missing: none of its frames could be decoded.");
                if (!blackNoted && black.Any(mark => mark.Length > 0))
                {
                    text.AppendLine(BlackTileNote);
                    blackNoted = true;
                }
                for (var r = 0; r < group.Length; r++)
                {
                    var row = group[r];
                    var name = names[row.Clip - 1].Length > 0 ? $" ({names[row.Clip - 1]})" : "";
                    var cells = row.Frames.Select((frame, i) => frame is { } known
                        ? string.Create(CultureInfo.InvariantCulture,
                            $"{McpClock(index.Seconds(known.Pts))} pts {known.Pts} {(row.Borders[i] == TileBorder.Kept ? "kept" : "cut")}" +
                            $"{black[r * 4 + i]}{(failed[r * 4 + i] ? ", could not be decoded" : "")}")
                        : "none");
                    text.AppendLine(CultureInfo.InvariantCulture,
                        $"Row {offset + r + 1}: clip {row.Clip}{name} {(row.Start ? "start" : "end")}: {string.Join("; ", cells)}");
                }
            }
        }
        finally
        {
            status.End();
        }
        return (images, text.ToString());
    }
}
