using System;
using System.Collections.Generic;
using System.Linq;
using TSCutter.FFmpeg.Media;

namespace TSCutter.FFmpeg.Muxing;

/// <summary>整文件重封装的默认轨道设置，与桌面端混流窗口加入文件时的默认值相同。</summary>
public static class MediaMuxDefaults
{
    /// <summary>
    /// 来源的全部轨道，按原顺序：保留标题与强制标记，每种类型只保留第一个默认标记，时间不偏移。
    /// 语言取三个小写字母的代码；两个字母的代码按 <see cref="LanguageCodes"/> 换成三个字母，不依赖 ICU，换不了时不写语言。
    /// </summary>
    public static IReadOnlyList<MediaMuxTrack> WholeFile(MediaMuxSource source) => BuildTracks(source, source.Streams);

    /// <summary>
    /// TS 来源的全部轨道，但不含源 PID 在 <paramref name="excludedPids"/> 中的轨道：结果与先从 TS 中删去这些 PID 再整文件选轨相同，
    /// 默认标记在其余轨道中确定。按 <see cref="MediaMuxStream.Pid"/> 判断，与 FFmpeg 流索引无关。
    /// </summary>
    public static IReadOnlyList<MediaMuxTrack> WholeFile(MediaMuxSource source, IReadOnlyCollection<int> excludedPids) =>
        BuildTracks(source, source.Streams.Where(stream => !IsExcluded(stream, excludedPids)).ToArray());

    /// <summary>流的源 TS PID 在排除列表中。</summary>
    public static bool IsExcluded(MediaMuxStream stream, IReadOnlyCollection<int> excludedPids) =>
        stream.Pid is { } pid && excludedPids.Contains(pid);

    /// <summary>按原始 FFmpeg 流索引及请求顺序选轨，不重新编号；只检查被选择的轨道。</summary>
    public static IReadOnlyList<MediaMuxTrack> Select(MediaMuxSource source, IReadOnlyList<int> indices) =>
        Select(indices.Select(index => (source, index)).ToArray());

    /// <summary>
    /// 从一个或多个来源按请求顺序选轨（来源与原始 FFmpeg 流索引），不重新编号；只检查被选择的轨道。
    /// 默认值与整文件相同，默认标记在所选轨道中每种类型只保留第一个，与桌面端混流窗口加入多个文件时相同。
    /// 出错时 <see cref="MediaMuxSelectionException.Position"/> 是出问题的选择在请求中的位置。
    /// </summary>
    public static IReadOnlyList<MediaMuxTrack> Select(IReadOnlyList<(MediaMuxSource Source, int Index)> selection)
    {
        var seen = new HashSet<(MediaMuxSource, int)>();
        var streams = new List<(MediaMuxSource, MediaMuxStream)>(selection.Count);
        for (var position = 0; position < selection.Count; position++)
        {
            var (source, index) = selection[position];
            if (!seen.Add((source, index)))
                throw new MediaMuxSelectionException(MediaMuxSelectionError.DuplicateIndex, index, position);
            var stream = source.AllStreams.FirstOrDefault(stream => stream.Index == index);
            if (stream is null || !stream.IsSelectable)
                throw new MediaMuxSelectionException(MediaMuxSelectionError.UnavailableIndex, index, position);
            streams.Add((source, stream));
        }
        return BuildTracks(streams);
    }

    private static IReadOnlyList<MediaMuxTrack> BuildTracks(MediaMuxSource source, IReadOnlyList<MediaMuxStream> streams) =>
        BuildTracks(streams.Select(stream => (source, stream)).ToArray());

    private static IReadOnlyList<MediaMuxTrack> BuildTracks(IReadOnlyList<(MediaMuxSource Source, MediaMuxStream Stream)> streams)
    {
        var tracks = new List<MediaMuxTrack>(streams.Count);
        foreach (var (source, stream) in streams)
        {
            var isDefault = (stream.Disposition & 1) != 0 &&
                !tracks.Any(track => MediaMuxTrackSettings.SharesDefault(track.Stream, stream) && track.Default);
            tracks.Add(new MediaMuxTrack(source, stream, NormalizeLanguage(stream.Language), stream.Title.Trim(), 0,
                isDefault, (stream.Disposition & 64) != 0));
        }
        return tracks;
    }

    /// <summary>
    /// 返回三个小写字母的语言代码，无法确定时返回空串。已有的三字母代码原样保留；两字母代码按 ISO 639 固定映射换算
    /// （如 ja → jpn）；BCP 47 标签（如 ja-JP、zh_Hant）取主语言子标签。结果与区域数据和线程文化无关。
    /// </summary>
    public static string NormalizeLanguage(string language)
    {
        language = language.Trim().ToLowerInvariant();
        var separator = language.IndexOfAny(['-', '_']);
        if (separator > 0)
            language = language[..separator];
        if (language.Length == 2)
            return LanguageCodes.TryGetThreeLetter(language, out var threeLetter) ? threeLetter : "";
        return language.Length == 3 && language.All(c => c is >= 'a' and <= 'z') ? language : "";
    }
}
