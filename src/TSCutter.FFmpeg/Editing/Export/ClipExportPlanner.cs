using System.Collections.Generic;

namespace TSCutter.FFmpeg.Editing.Export;

internal enum ClipExportRoute { Copy, RawCopy, Program, Merge, Remux, FrameAccurate }

/// <summary>一次输出的共同设置。逐项导出时，每个目标分别规划。</summary>
internal sealed record ClipExportOptions(IReadOnlyList<int> ExcludedPids)
{
    public ClipListMode ClipMode { get; init; }
    public bool CombineSegments { get; init; }
    public bool IsRawByteRange { get; init; }
    public bool AddProgramTables { get; init; }
    public int? RecoveredProgramId { get; init; }
    public AudioRebuildPlan? AudioRebuild { get; init; }
    public TsOutputProcessing OutputProcessing { get; init; }
}

internal sealed record ClipExportPlan(ClipExportRoute Route, string SourcePath, string OutputPath, bool ProducesTs)
{
    public TsClipMergeRequest? Transport { get; init; }
    public RemuxExportRequest? Remux { get; init; }
    public FrameAccurateExportRequest? FrameAccurate { get; init; }
    public int? ProgramId { get; init; }
    public bool AddProgramTables { get; init; }
    public bool UseRecoveredProgram { get; init; }
    public AudioRebuildPlan? AudioRebuild { get; init; }
    public IReadOnlyList<int> ExcludedPids { get; init; } = [];
    public TsOutputProcessing OutputProcessing { get; init; }

    public bool CanWriteTransport => ProducesTs && Route is not (ClipExportRoute.RawCopy or ClipExportRoute.Remux);
    public IReadOnlyList<int>? MuxExcludedPids => CanWriteTransport && ExcludedPids.Count > 0 &&
        AudioRebuild is not { HasWork: true } ? ExcludedPids : null;
}

/// <summary>使用已解析的剪辑边界和调用方提供的媒体设置规划导出，无需打开文件。</summary>
internal static class ClipExportPlanner
{
    public static ClipExportPlan Plan(TsClipMergeRequest request, ClipExportOptions options)
    {
        var program = options.RecoveredProgramId ?? request.ProgramId;
        var joined = options.CombineSegments || options.ClipMode == ClipListMode.Remove || request.Ranges.Count > 1;
        var merge = joined || options.AddProgramTables || options.RecoveredProgramId is not null ||
                    request.AudioOffset90k != 0 && !options.IsRawByteRange;
        var route = merge ? ClipExportRoute.Merge
            : program is not null ? ClipExportRoute.Program
            : options.IsRawByteRange ? ClipExportRoute.RawCopy : ClipExportRoute.Copy;

        if (merge && (!joined || program != request.ProgramId))
        {
            request = new TsClipMergeRequest
            {
                SourcePath = request.SourcePath, OutputPath = request.OutputPath,
                Ranges = joined ? request.Ranges : [request.Ranges[0] with { StartTimeSeconds = 0, EndTimeSeconds = 1 }],
                ProgramId = program, VideoPid = joined ? request.VideoPid : -1,
                AudioPids = joined ? request.AudioPids : [],
                AudioOffset90k = request.AudioOffset90k, AudioDelayProgramId = request.AudioDelayProgramId
            };
        }

        return new(route, request.SourcePath, request.OutputPath, !options.IsRawByteRange)
        {
            Transport = request, ProgramId = program,
            AddProgramTables = options.AddProgramTables, UseRecoveredProgram = options.RecoveredProgramId is not null,
            AudioRebuild = options.IsRawByteRange ? null : options.AudioRebuild,
            ExcludedPids = options.IsRawByteRange ? [] : options.ExcludedPids,
            OutputProcessing = options.IsRawByteRange ? TsOutputProcessing.None : options.OutputProcessing
        };
    }

    public static ClipExportPlan Plan(RemuxExportRequest request, ClipExportOptions options)
    {
        var first = request.Segments[0];
        var m2ts = first.Settings.Container == "m2ts";
        return new(ClipExportRoute.Remux, first.SourcePath, request.OutputPath, m2ts)
        {
            Remux = request,
            OutputProcessing = m2ts ? options.OutputProcessing & ~TsOutputProcessing.RemoveStuffingPackets : TsOutputProcessing.None
        };
    }

    public static ClipExportPlan Plan(FrameAccurateExportRequest request, ClipExportOptions options)
    {
        var first = request.Segments[0];
        var container = first.Settings.Container;
        var ts = container is "ts" or "m2ts";
        var rebuild = ts && !options.IsRawByteRange;
        var excluded = rebuild ? options.ExcludedPids : [];
        if (excluded.Count > 0)
            request = request with { ExcludedSourcePids = excluded };

        var processing = rebuild ? options.OutputProcessing : TsOutputProcessing.None;
        if (container == "m2ts" || first.Settings.Disc is not null)
            processing &= ~TsOutputProcessing.RemoveStuffingPackets;
        return new(ClipExportRoute.FrameAccurate, first.SourcePath, request.OutputPath, ts)
        {
            FrameAccurate = request, AudioRebuild = rebuild ? options.AudioRebuild : null, ExcludedPids = excluded,
            OutputProcessing = processing, AddProgramTables = options.AddProgramTables,
            UseRecoveredProgram = options.RecoveredProgramId is not null
        };
    }
}
