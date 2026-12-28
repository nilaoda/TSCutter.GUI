using System.Collections.Generic;
using System.Linq;
using FFmpeg.AutoGen.Abstractions;

namespace TSCutter.FFmpeg.Editing;

/// <summary>剪辑导出（封装与帧精确）所用的轨道与容器设置，桌面端预览与命令行按同一规则生成。</summary>
public static class ClipExportSettings
{
    /// <summary>
    /// 封装导出：以所选视频为时间参照，输出全部视频、音频、字幕与附件轨道；时间轴原点为首个关键包的时间。
    /// </summary>
    public static RemuxExportSettings CreateRemux(FormatContext input, int videoIndex, long originPts, AVRational timeBase,
        string container, DiscInput? disc = null) => new()
    {
        Container = container, ReferenceVideoIndex = videoIndex,
        TimelineOriginSeconds = originPts * timeBase.num / (double)timeBase.den,
        Disc = disc,
        StreamIndices = input.Streams.Where(stream => stream.Codecpar?.CodecType is
            AVMediaType.AVMEDIA_TYPE_VIDEO or AVMediaType.AVMEDIA_TYPE_AUDIO or
            AVMediaType.AVMEDIA_TYPE_SUBTITLE or AVMediaType.AVMEDIA_TYPE_ATTACHMENT).Select(stream => stream.Index).ToList()
    };

    /// <summary>
    /// 帧精确导出：容器取封装设置的容器，没有封装设置时取 <paramref name="defaultContainer"/>（源 TS 的 ts 或 m2ts）。
    /// 轨道取封装设置的轨道，否则取所选视频所属节目的轨道；数据轨道和容器无法表达的字幕、封面不输出，
    /// TS 输出时 <paramref name="excludedPids"/> 中的轨道不输出。
    /// </summary>
    public static FrameAccurateExportSettings CreateFrameAccurate(FormatContext input, int videoIndex,
        RemuxExportSettings? remux, string defaultContainer, DiscInput? disc = null, IReadOnlyCollection<int>? excludedPids = null)
    {
        var container = remux?.Container ?? defaultContainer;
        var owner = input.Programs.Where(program => program.ContainsStream(videoIndex)).Take(1).ToArray();
        IEnumerable<MediaStream> candidates = remux is not null
            ? remux.StreamIndices.Where(index => index < input.Streams.Count).Select(index => input.Streams[index])
            : owner.Length > 0 ? input.Streams.Where(stream => owner[0].ContainsStream(stream.Index)) : input.Streams;
        var ts = container is "ts" or "m2ts";
        // 数据轨道（如 SCTE-35）和容器无法表达的字幕不输出。
        var indices = candidates.Where(stream => stream.Codecpar?.CodecType switch
        {
            AVMediaType.AVMEDIA_TYPE_VIDEO => stream.Index == videoIndex ||
                stream.IsAttachedPicture && CoverArt.Supports(container, stream.Codecpar.CodecId),
            AVMediaType.AVMEDIA_TYPE_AUDIO => remux is null || container != "ts" || RemuxExportService.CanCopyTrack(container, stream),
            // MP4、MKV 等来源只有 DVB 字幕与图文电视能写入 TS。
            AVMediaType.AVMEDIA_TYPE_SUBTITLE when remux is not null && disc is null && ts =>
                container == "ts" && RemuxExportService.CanCopyTrack(container, stream),
            AVMediaType.AVMEDIA_TYPE_SUBTITLE => FrameAccurateExportService.IsTextSubtitle(stream.Codecpar.CodecId) && !ts ||
                ts && stream.Codecpar.CodecId is AVCodecID.AV_CODEC_ID_DVB_SUBTITLE or AVCodecID.AV_CODEC_ID_DVB_TELETEXT ||
                FrameAccurateExportService.IsBitmapSubtitle(disc, container, stream.Codecpar.CodecId),
            AVMediaType.AVMEDIA_TYPE_ATTACHMENT => container == "mkv",
            _ => false
        } && (remux is not null || excludedPids?.Contains(stream.Id) != true)).Select(stream => stream.Index).ToList();
        if (!indices.Contains(videoIndex))
            indices.Insert(0, videoIndex);
        return new FrameAccurateExportSettings
        {
            Container = container, VideoIndex = videoIndex, StreamIndices = indices, Disc = disc,
            AudioLanguages = AudioTrackLanguages.Snapshot(remux?.AudioLanguages)
        };
    }
}
