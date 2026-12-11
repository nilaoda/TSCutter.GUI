using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg;
using FF = TSCutter.FFmpeg.NativeMethods;

namespace TSCutter.FFmpeg.Media;

public static partial class MediaInfoBuilder
{
    internal static string BuildDisc(FormatContext fc, DiscInput disc, DiscTitleInfo? title) =>
        MediaInfoText.Render(ReadDisc(fc, disc, title));

    /// <summary>光盘标题：轨道使用标题时长；镜像包含整张光盘，不用它估算轨道大小。</summary>
    internal static MediaInfo ReadDisc(FormatContext fc, DiscInput disc, DiscTitleInfo? title)
    {
        var chapters = ReadDiscChapters(fc, disc, title);
        var folder = Directory.Exists(disc.SourcePath);
        var info = new MediaInfoDisc(
            disc.Kind,
            folder,
            !folder && File.Exists(disc.SourcePath) ? new FileInfo(disc.SourcePath).Length : null,
            disc.TitleNumber,
            disc.Kind == DiscKind.BluRay ? disc.Angle + 1 : disc.Angle,
            title is { AngleCount: > 0 } ? title.AngleCount : null,
            Math.Round(disc.Duration.TotalSeconds * FF.AV_TIME_BASE) / FF.AV_TIME_BASE,
            title?.ChapterCount ?? chapters.Count,
            disc.Kind == DiscKind.BluRay ? disc.Segments.Count : null,
            chapters);
        var streams = ReadStreams(fc, fileSize: null, ts: null, titleDuration: disc.Duration);
        return new MediaInfo(new MediaInfoGeneral { Path = disc.SourcePath }, streams, [], info);
    }

    private static unsafe IReadOnlyList<DiscChapter> ReadDiscChapters(FormatContext fc, DiscInput disc, DiscTitleInfo? title)
    {
        if (title?.Chapters is { Count: > 0 } chapters)
            return chapters;
        // dvdvideo 已从 IFO 建立标题相对章节时间；保持默认 preindex=0，避免两遍扫描整片。
        var result = new List<DiscChapter>();
        AVFormatContext* raw = fc;
        for (var i = 0; i < raw->nb_chapters; i++)
        {
            var chapter = raw->chapters[i];
            if (chapter == null || chapter->start == FF.AV_NOPTS_VALUE ||
                chapter->time_base.num <= 0 || chapter->time_base.den <= 0)
                continue;
            var seconds = chapter->start * chapter->time_base.ToDouble();
            if (!double.IsFinite(seconds) || seconds < 0 || seconds >= disc.Duration.TotalSeconds)
                continue;
            var metadata = new NativeMetadata(chapter->metadata);
            metadata.TryGetValue("title", out var name);
            result.Add(new(TimeSpan.FromSeconds(seconds), name));
        }
        // dvdvideo 对只有一个章节的标题省略章节表，其起点仍然是标题零点。
        if (result.Count == 0 && title?.ChapterCount == 1)
            result.Add(new(TimeSpan.Zero));
        return result;
    }
}
