using System.Collections.Generic;
using System.Linq;

namespace TSCutter.FFmpeg.Editing.Export;

internal enum ClipExportRoute { Copy, RawCopy, Program, Merge, Remux, FrameAccurate }

/// <summary>一次输出的共同设置。逐项导出时，每个目标分别规划。</summary>
internal sealed record ClipExportOptions(IReadOnlyList<int> ExcludedPids)
{
    public ClipListMode ClipMode { get; init; }
    public bool CombineSegments { get; init; }
    public bool IsRawByteRange { get; init; }
    public bool AddProgramTables { get; init; }
    /// <summary>用户要求原样导出：节目表来得较晚时也不在开头补上。</summary>
    public bool KeepsSourceTables { get; init; }
    public int? RecoveredProgramId { get; init; }
    public AudioRebuildPlan? AudioRebuild { get; init; }
    public TsOutputProcessing OutputProcessing { get; init; }
    /// <summary>TS 来源中指定了语言的轨道（PID），见 <see cref="AudioTrackLanguages"/>；重新封装的请求在其设置中指定。</summary>
    public IReadOnlyDictionary<int, string>? AudioLanguages { get; init; }
    /// <summary>剪出的 TS 直接封装成的容器（mkv 或 mp4）；为 null 时写出 TS。只用于写出 TS 的剪辑请求。</summary>
    public string? RemuxContainer { get; init; }
}

internal sealed record ClipExportPlan(ClipExportRoute Route, string SourcePath, string OutputPath, bool ProducesTs)
{
    public TsClipMergeRequest? Transport { get; init; }
    public RemuxExportRequest? Remux { get; init; }
    public FrameAccurateExportRequest? FrameAccurate { get; init; }
    public int? ProgramId { get; init; }
    public bool AddProgramTables { get; init; }
    public bool KeepsSourceTables { get; init; }
    public bool UseRecoveredProgram { get; init; }
    public AudioRebuildPlan? AudioRebuild { get; init; }
    public IReadOnlyList<int> ExcludedPids { get; init; } = [];
    /// <summary>指定了语言的来源轨道（PID），不含由新音轨取代的来源；没有时为 null。</summary>
    public IReadOnlyDictionary<int, string>? AudioLanguages { get; init; }
    public TsOutputProcessing OutputProcessing { get; init; }
    /// <summary>剪出的 TS 不写入文件，直接封装成的容器；为 null 时按 <see cref="Route"/> 写出文件。</summary>
    public string? RemuxContainer { get; init; }

    /// <summary>重新封装与其他来源的帧精确剪辑中，指定了语言且会输出的轨道（流序号）；没有时为 null。VOB 文件不记录语言。</summary>
    public IReadOnlyDictionary<int, string>? StreamLanguages
    {
        get
        {
            var (container, languages, streams) = Remux?.Segments[0].Settings is { } remux
                ? (remux.Container, remux.AudioLanguages, remux.StreamIndices)
                : FrameAccurate?.Segments[0].Settings is { } smart ? (smart.Container, smart.AudioLanguages, smart.StreamIndices)
                : ("", null, []);
            var written = container == "vob" ? null : languages?.Where(entry => streams.Contains(entry.Key)).ToDictionary();
            return written is { Count: > 0 } ? written : null;
        }
    }

    /// <summary>指定了轨道语言时的导出标记。</summary>
    public ExportModifiers LanguageModifier => AudioLanguages is { Count: > 0 } || StreamLanguages is not null
        ? ExportModifiers.AudioLanguageSet : ExportModifiers.None;

    /// <summary>单段导出没有任何附加处理，逐字节复制所选范围。</summary>
    public bool CopiesSourceBytes => Route is ClipExportRoute.Copy or ClipExportRoute.RawCopy && RemuxContainer is null &&
        AudioRebuild is not { HasWork: true } && ExcludedPids.Count == 0 && AudioLanguages is not { Count: > 0 } &&
        OutputProcessing == TsOutputProcessing.None;

    public bool CanWriteTransport => (ProducesTs || RemuxContainer is not null) && Route is not (ClipExportRoute.RawCopy or ClipExportRoute.Remux);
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

        var remux = options.IsRawByteRange ? null : options.RemuxContainer;
        return new(route, request.SourcePath, request.OutputPath, !options.IsRawByteRange && remux is null)
        {
            RemuxContainer = remux,
            Transport = request, ProgramId = program,
            AddProgramTables = options.AddProgramTables, KeepsSourceTables = options.KeepsSourceTables,
            UseRecoveredProgram = options.RecoveredProgramId is not null,
            AudioRebuild = options.IsRawByteRange ? null : options.AudioRebuild,
            ExcludedPids = options.IsRawByteRange ? [] : options.ExcludedPids,
            AudioLanguages = options.IsRawByteRange ? null : SourceLanguages(options),
            OutputProcessing = options.IsRawByteRange || remux is not null ? TsOutputProcessing.None : options.OutputProcessing
        };
    }

    public static ClipExportPlan Plan(RemuxExportRequest request, ClipExportOptions options)
    {
        var first = request.Segments[0];
        var container = first.Settings.Container;
        var ts = RemuxContainers.IsTransportStream(container);
        var processing = ts ? options.OutputProcessing : TsOutputProcessing.None;
        if (container == "m2ts")
            processing &= ~TsOutputProcessing.RemoveStuffingPackets;
        return new(ClipExportRoute.Remux, first.SourcePath, request.OutputPath, ts)
        {
            Remux = request,
            OutputProcessing = processing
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
        var languages = rebuild ? SourceLanguages(options) : null;
        if (languages is not null)
            request = request with { AudioLanguages = languages };

        var remux = rebuild ? options.RemuxContainer : null;
        var processing = rebuild && remux is null ? options.OutputProcessing : TsOutputProcessing.None;
        if (container == "m2ts" || first.Settings.Disc is not null)
            processing &= ~TsOutputProcessing.RemoveStuffingPackets;
        return new(ClipExportRoute.FrameAccurate, first.SourcePath, request.OutputPath, ts && remux is null)
        {
            RemuxContainer = remux,
            FrameAccurate = request, AudioRebuild = rebuild ? options.AudioRebuild : null, ExcludedPids = excluded,
            AudioLanguages = languages, OutputProcessing = processing, AddProgramTables = options.AddProgramTables,
            KeepsSourceTables = options.KeepsSourceTables, UseRecoveredProgram = options.RecoveredProgramId is not null
        };
    }

    // 被取代的来源不再输出，新音轨可能沿用它的 PID，语言以重建设置为准。
    private static IReadOnlyDictionary<int, string>? SourceLanguages(ClipExportOptions options)
    {
        if (options.AudioLanguages is not { Count: > 0 } languages || options.AudioRebuild?.ReplacedPids is not { Count: > 0 } replaced)
            return options.AudioLanguages is { Count: > 0 } ? options.AudioLanguages : null;
        var kept = languages.Where(entry => !replaced.Contains(entry.Key)).ToDictionary();
        return kept.Count > 0 ? kept : null;
    }
}
