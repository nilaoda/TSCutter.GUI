using System.Collections.Generic;
using System.Linq;
using TSCutter.Core.Editing;
using TSCutter.Core.Media;

namespace TSCutter.FFmpeg.Editing.Export;

/// <summary>
/// 由导出队列中的合并项生成导出请求，桌面端与命令行共用，结果与在桌面端直接合并（或删除范围后导出）相同。
/// 重叠或相接的段合并为一段；删除范围之外的各段互不相接，保持原样。
/// </summary>
internal static class QueueMergeRequests
{
    public static FrameAccurateExportRequest FrameAccurate(QueueMerge merge, string source, string output,
        FrameAccurateExportSettings settings)
    {
        var segments = merge.Ranges.Select(range => ClipExportSegments.FrameAccurate(source, range, settings, merge.EndExclusive));
        return new(output, merge.EndExclusive ? segments.ToArray() : ClipSegmentMerger.Merge(segments));
    }

    public static RemuxExportRequest Remux(QueueMerge merge, string source, string output, RemuxExportSettings settings)
    {
        var segments = merge.Ranges.Select(range => ClipExportSegments.Remux(source, range, settings, merge.EndExclusive));
        return new(output, merge.EndExclusive ? segments.ToArray() : ClipSegmentMerger.Merge(segments));
    }

    /// <summary>按字节位置合并；重叠或相接的段在写出时合并。到文件结尾的段没有记录结尾的时间，终点时间为正无穷。</summary>
    public static TsClipMergeRequest Transport(QueueMerge merge, string source, string output, int? programId,
        int audioDelayMs, int? audioDelayProgramId) => new()
    {
        SourcePath = source, OutputPath = output, ProgramId = programId, VideoPid = merge.VideoPid!.Value,
        AudioPids = merge.AudioPids ?? [], AudioOffset90k = AudioDelay.To90k(audioDelayMs), AudioDelayProgramId = audioDelayProgramId,
        Ranges = merge.Ranges.Select(range => ClipExportSegments.Transport(range, double.PositiveInfinity)).ToArray()
    };
}
