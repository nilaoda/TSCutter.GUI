using System;
using System.Collections.Generic;

namespace TSCutter.FFmpeg.Editing;

internal sealed class TsClipMergeRequest
{
    public required string SourcePath { get; init; }
    public required string OutputPath { get; init; }
    public required IReadOnlyList<TsClipMergeRange> Ranges { get; init; }
    public int VideoPid { get; init; } = -1;
    public int? ProgramId { get; init; }
    public IReadOnlyList<int> AudioPids { get; init; } = [];
    /// <summary>
    /// 音频相对视频的延迟（90 kHz，正数推后）：原地改写音轨 PES 的 PTS/DTS，包、CC、PCR 与其他 PID 不变。
    /// </summary>
    public long AudioOffset90k { get; init; }
    /// <summary>音频延迟作用的节目号（所编辑的节目）：只改写这个节目的音轨；null 表示文件中的全部音轨。</summary>
    public int? AudioDelayProgramId { get; init; }
}

internal sealed class TsClipMergeResult
{
    public required string OutputPath { get; init; }
    public required long OutputBytes { get; init; }
    public required int SegmentCount { get; init; }
    public required long RewrittenPcrCount { get; init; }
    public required long RewrittenTimestampCount { get; init; }
    public required long RewrittenContinuityCount { get; init; }
    /// <summary>为接续画面编号而改写的视频切片头个数，见 <see cref="TsVideoSeams"/>。</summary>
    public long RewrittenVideoHeaders { get; init; }
    public required TimeSpan Elapsed { get; init; }
}
