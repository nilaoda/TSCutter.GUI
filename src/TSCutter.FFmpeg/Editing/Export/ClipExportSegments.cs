using System;

namespace TSCutter.FFmpeg.Editing.Export;

/// <summary>将已定位的保留范围换算为各导出服务的边界。</summary>
internal static class ClipExportSegments
{
    public static TsClipMergeRange Transport(KeptRange range, double endOfFile) => new(range.Start.Position,
        range.End?.Position ?? -1, range.Start.Time, range.End?.Time ?? endOfFile);

    public static RemuxExportSegment Remux(string source, KeptRange range, RemuxExportSettings settings, bool endExclusive) =>
        new(source, range.Start.Time, range.End?.Time, settings.Snapshot(), endExclusive && range.End is not null,
            range.Start.Signature, range.End?.Signature);

    public static FrameAccurateExportSegment FrameAccurate(string source, KeptRange range, FrameAccurateExportSettings settings,
        bool endExclusive, long origin = long.MinValue)
    {
        var start = Math.Max(range.Start.Pts, origin);
        return new(source, start, range.End?.Pts, settings.Snapshot(), endExclusive && range.End is not null,
            start == range.Start.Pts ? range.Start.Signature : null, range.End?.Signature);
    }

    public static KeptRange FromClip(ProjectClip clip) => new(
        new(clip.StartTime, clip.StartPts, clip.StartPosition, clip.StartSignature),
        clip.EndPosition < 0 ? null : new(clip.EndTime, clip.EndPts, clip.EndPosition, clip.EndSignature));
}
