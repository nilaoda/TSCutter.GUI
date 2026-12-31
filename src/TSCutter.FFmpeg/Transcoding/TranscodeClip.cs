using System.Collections.Generic;
using System.Linq;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Muxing;

namespace TSCutter.FFmpeg.Transcoding;

/// <summary>
/// 从主窗口加入转码台的内容：来源中的一段，或首尾相接的几段。加入时记下起止、轨道选择与音频延迟，
/// 之后主窗口的改动不影响它。
/// </summary>
/// <param name="OutputName">默认的输出文件名，不含扩展名。</param>
/// <param name="Ranges">依次输出的各段，起止精确到画面。</param>
/// <param name="EndExclusive">各段是删除范围之外的部分，终点画面不输出。</param>
/// <param name="Seconds">各段合计的时长。</param>
/// <param name="VideoIndex">转码的视频轨，即主窗口预览的一条。</param>
/// <param name="StreamIndices">默认输出的轨道，加入后可以在转码台中修改。</param>
public sealed record TranscodeClip(string OutputName, IReadOnlyList<KeptRange> Ranges, bool EndExclusive, double Seconds,
    int VideoIndex, IReadOnlyCollection<int> StreamIndices)
{
    /// <summary>音频相对视频的延迟（毫秒，正数推后）。</summary>
    public int AudioDelayMs { get; init; }
    /// <summary>另外指定了语言的音轨，以流序号为键；<see cref="UsesPidLanguages"/> 时以 PID 为键。</summary>
    public IReadOnlyDictionary<int, string>? AudioLanguages { get; init; }
    public bool UsesPidLanguages { get; init; }

    public string? Language(MediaMuxStream stream) => AudioLanguages?.GetValueOrDefault(UsesPidLanguages ? stream.Pid ?? -1 : stream.Index);

    internal MediaMuxRange[] CreateRanges() => Ranges.Select(range => new MediaMuxRange(range.Start.Pts, range.End?.Pts,
        EndExclusive && range.End is not null, range.Start.Position > 0 ? range.Start.Position : -1)).ToArray();
}
