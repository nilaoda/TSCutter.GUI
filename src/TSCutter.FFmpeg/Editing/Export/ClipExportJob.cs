using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TSCutter.FFmpeg.Editing.Export;

/// <summary>剪辑起点附近缺少完整节目表（PAT/PMT）时的处理：取消（默认）、原样导出、补充节目表、仅导出当前节目。</summary>
internal enum ProgramTablesChoice { Cancel, Keep, Supplement, CurrentProgram }

/// <summary>
/// 写出一个文件的导出项：导出请求、规划时使用的设置，以及处理缺少的节目表时使用的、切点附近找到的节目表。
/// 桌面端与命令行都由导出项规划和执行，改变节目表处理或时间戳归一化时由原请求重新规划。
/// </summary>
internal sealed class ClipExportJob
{
    private readonly TsClipMergeRequest? _transport;
    private readonly RemuxExportRequest? _remux;
    private readonly FrameAccurateExportRequest? _frameAccurate;

    private ClipExportJob(TsClipMergeRequest? transport, RemuxExportRequest? remux,
        FrameAccurateExportRequest? frameAccurate, ClipExportOptions options, TsProgramTableRecovery? tables)
    {
        _transport = transport;
        _remux = remux;
        _frameAccurate = frameAccurate;
        Options = options;
        Tables = tables;
        Plan = transport is not null ? ClipExportPlanner.Plan(transport, options)
            : remux is not null ? ClipExportPlanner.Plan(remux, options)
            : ClipExportPlanner.Plan(frameAccurate!, options);
    }

    public static ClipExportJob Create(TsClipMergeRequest request, ClipExportOptions options) =>
        new(request, null, null, options, null);

    public static ClipExportJob Create(RemuxExportRequest request, ClipExportOptions options) =>
        new(null, request, null, options, null);

    public static ClipExportJob Create(FrameAccurateExportRequest request, ClipExportOptions options) =>
        new(null, null, request, options, null);

    public ClipExportPlan Plan { get; }

    public ClipExportOptions Options { get; }

    /// <summary>补充节目表或仅导出当前节目时使用的、切点附近找到的节目表；原样导出时为 null。</summary>
    public TsProgramTableRecovery? Tables { get; }

    /// <summary>
    /// 剪辑视频所在的节目，查找缺少的节目表时作为当前节目；TS 剪辑请求已记录音频延迟所在的节目时以请求为准。
    /// </summary>
    public int? CurrentProgramId { get; init; }

    public string OutputPath => Plan.OutputPath;

    public IReadOnlyList<string> SourcePaths =>
        _frameAccurate?.Segments.Select(segment => segment.SourcePath).Distinct(MediaFileUtil.PathComparer).ToArray() ??
        _remux?.Segments.Select(segment => segment.SourcePath).Distinct(MediaFileUtil.PathComparer).ToArray() ??
        [Plan.SourcePath];

    /// <summary>帧精确剪辑、重新封装、换成其他容器与重建音轨需要 FFmpeg；其他 TS 剪辑只读写字节。</summary>
    public bool NeedsFFmpeg => Plan.Route is ClipExportRoute.FrameAccurate or ClipExportRoute.Remux ||
                               Plan.RemuxContainer is not null || Plan.AudioRebuild is { HasWork: true };

    /// <summary>
    /// 剪辑起点附近缺少节目表时需要检查的导出：写出 TS 或 M2TS 的帧精确剪辑，以及不按节目导出的 TS 剪辑。
    /// TS 原始流截取原样复制所选字节，不检查。
    /// </summary>
    internal bool ChecksProgramTables => Plan.ProducesTs && DependsOnSourceTables;

    /// <summary>剪出的 TS 使用所选范围内的节目表，起点附近缺少时开头的轨道没有说明；按节目导出时会重建节目表。</summary>
    internal bool DependsOnSourceTables => Plan.Route switch
    {
        ClipExportRoute.FrameAccurate => true,
        ClipExportRoute.Copy or ClipExportRoute.Merge => Plan.Transport is { ProgramId: null },
        _ => false
    };

    /// <summary>
    /// 按 <paramref name="choice"/> 处理缺少的节目表后的导出项（<paramref name="recovery"/> 是切点附近找到的节目表）；
    /// 原样导出时完全沿用来源的节目表，所选方式不可用时抛出异常。
    /// </summary>
    public ClipExportJob WithProgramTables(ProgramTablesChoice choice, TsProgramTableRecovery? recovery)
    {
        switch (choice)
        {
            case ProgramTablesChoice.Keep:
                return Replan(Options with { KeepsSourceTables = true }, null);
            case ProgramTablesChoice.Supplement when recovery is { CanSupplement: true }:
                return Replan(Options with { AddProgramTables = true }, recovery);
            case ProgramTablesChoice.CurrentProgram when recovery is { CanExportCurrentProgram: true }:
                return Replan(Options with { RecoveredProgramId = recovery.CurrentProgramId }, recovery);
            default:
                throw new TsClipMergeException(TsClipMergeErrorCode.ProgramTablesUnavailable);
        }
    }

    /// <summary>
    /// 剪出的 TS 要封装为其他容器时使用的导出项：起点附近缺少节目表、但能在切点附近找到时补上，否则返回本项。
    /// 封装器只能猜测没有节目表的轨道，会漏掉字幕等无法从内容识别的轨道；封装后的文件不含节目表，不需要用户选择。
    /// </summary>
    public async Task<ClipExportJob> WithTablesForRemuxAsync(CancellationToken token)
    {
        if (Tables is not null || !DependsOnSourceTables)
            return this;
        var recovery = await new ClipExportPreflight().RecoverTablesAsync(this, token).ConfigureAwait(false);
        return recovery is { CanSupplement: true } ? WithProgramTables(ProgramTablesChoice.Supplement, recovery) : this;
    }

    /// <summary>
    /// 写出 TS 时使用的导出项，处理在起点之后较远才出现的节目表；不需要处理时返回本项。
    /// 单段复制的切点前面紧挨着节目表时改从那里开始，不论是否要求原样导出，因为输出仍是来源中连续的一段。
    /// 其余在切点附近能找到时补在开头；逐字节复制的单段导出不补，要求原样导出时也不补。
    /// 帧精确剪辑在写出时检查，见 <see cref="FrameAccurateExportService.SupplementsLateTables"/>。
    /// </summary>
    private async Task<ClipExportJob> WithEarlyTablesAsync(CancellationToken token)
    {
        if (Tables is not null || !ChecksProgramTables || Plan.Route == ClipExportRoute.FrameAccurate)
            return this;
        var preflight = new ClipExportPreflight();
        var distance = Plan.CopiesSourceBytes ? TsExportProgramTableProbe.MaximumProbeBytes : TsExportProgramTableProbe.LateTableBytes;
        if (await preflight.FindTablesBeforeCutAsync(this, token, distance).ConfigureAwait(false) is { } start)
            return WithStart(start);
        if (Options.KeepsSourceTables || Plan.CopiesSourceBytes)
            return this;
        var recovery = await preflight.RecoverTablesAsync(this, token, distance).ConfigureAwait(false);
        return recovery is { CanSupplement: true } ? WithProgramTables(ProgramTablesChoice.Supplement, recovery) : this;
    }

    /// <summary>帧精确剪辑按归一化的时间戳写出；其他导出返回本项。</summary>
    public ClipExportJob WithNormalizedTimestamps() => _frameAccurate is { NormalizeTimestamps: false } request
        ? new(null, null, request with { NormalizeTimestamps = true }, Options, Tables) { CurrentProgramId = CurrentProgramId }
        : this;

    /// <summary>指定剪辑视频所在的节目（见 <see cref="CurrentProgramId"/>）。</summary>
    public ClipExportJob WithCurrentProgram(int? programId) =>
        new(_transport, _remux, _frameAccurate, Options, Tables) { CurrentProgramId = programId };

    /// <summary>换成新的目标路径（同一导出写到另一个位置）。</summary>
    public ClipExportJob WithOutputPath(string outputPath) =>
        new(_transport is { } transport ? CopyWithOutput(transport, outputPath) : null,
            _remux is { } remux ? remux with { OutputPath = outputPath } : null,
            _frameAccurate is { } frameAccurate ? frameAccurate with { OutputPath = outputPath } : null,
            Options, Tables) { CurrentProgramId = CurrentProgramId };

    private ClipExportJob Replan(ClipExportOptions options, TsProgramTableRecovery? tables) =>
        new(_transport, _remux, _frameAccurate, options, tables) { CurrentProgramId = CurrentProgramId };

    /// <summary>单段复制改从 <paramref name="start"/> 开始，终点不变。</summary>
    private ClipExportJob WithStart(long start) =>
        new(CopyWithOutput(_transport!, OutputPath, [_transport!.Ranges[0] with { StartPosition = start }]), null, null,
            Options, Tables) { CurrentProgramId = CurrentProgramId };

    private static TsClipMergeRequest CopyWithOutput(TsClipMergeRequest request, string outputPath,
        IReadOnlyList<TsClipMergeRange>? ranges = null) => new()
    {
        SourcePath = request.SourcePath, OutputPath = outputPath, Ranges = ranges ?? request.Ranges, ProgramId = request.ProgramId,
        VideoPid = request.VideoPid, AudioPids = request.AudioPids, AudioOffset90k = request.AudioOffset90k,
        AudioDelayProgramId = request.AudioDelayProgramId
    };

    /// <summary>写出到 <see cref="OutputPath"/>，返回导出服务与音轨重建报告的导出标记。</summary>
    public async Task<ExportModifiers> ExecuteAsync(ClipExportProgress progress, CancellationToken token,
        ExportTsCheckSession? check = null, AudioRebuildSideFiles? sideFiles = null)
    {
        var job = Plan.RemuxContainer is null ? await WithEarlyTablesAsync(token).ConfigureAwait(false)
            : await WithTablesForRemuxAsync(token).ConfigureAwait(false);
        var modifiers = await ClipExportExecutor.ExecuteAsync(job.Plan, progress, token, check, job.Tables, sideFiles)
            .ConfigureAwait(false);
        return Tables is null && job.Tables is not null && Plan.RemuxContainer is null
            ? modifiers | ExportModifiers.TablesSupplemented : modifiers;
    }

    /// <summary>不经文件，把剪辑 TS 顺序写入 <paramref name="transport"/>；只用于 <see cref="ClipExportPlan.CanWriteTransport"/> 的导出。</summary>
    public Task<ExportModifiers> WriteTransportAsync(Stream transport, AudioRebuildSideFiles sideFiles,
        ClipExportProgress progress, CancellationToken token, PgsClipSubtitles? subtitles = null) =>
        ClipExportExecutor.WriteTransportAsync(Plan, transport, sideFiles, progress, token, Tables, subtitles: subtitles);
}
