using System;
using System.Collections.Generic;
using TSCutter.Core.IO;
using TSCutter.Core.Media;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Processing;
using TSCutter.Core.TransportStream.Psi;

namespace TSCutter.Core.Editing;

/// <summary>导出的基本类型；在此之上的改动（只输出当前节目、音频延迟等）见 <see cref="ExportModifiers"/>。</summary>
public enum ExportKind
{
    /// <summary>输出就是源文件中的一段原始字节，没有任何改动。</summary>
    TsCopy,
    /// <summary>单段 TS 按包处理后写出：媒体数据仍是原包，但节目表、时间戳或轨道有改动。</summary>
    TsPacket,
    TsMerge,
    M2tsRemux,
    Mp4Remux,
    MkvRemux,
    VobRemux,
    FrameAccurate,
    MovRemux,
    M4vRemux,
    WebmRemux,
    TsRemux
}

/// <summary>导出时在基本类型之外做过的改动，在导出记录与结果中作为附加标签或详情显示。</summary>
[Flags]
public enum ExportModifiers
{
    None = 0,
    /// <summary>只输出当前节目，节目表按该节目重建。</summary>
    ProgramOnly = 1,
    /// <summary>在输出开头补入了节目表。</summary>
    TablesSupplemented = 2,
    /// <summary>按音频延迟改写了音轨时间戳。</summary>
    AudioDelay = 4,
    /// <summary>删去了未选的轨道，节目表随之改写。</summary>
    TracksSelected = 8,
    /// <summary>转码了杜比 E 音轨。</summary>
    DolbyETranscoded = 16,
    /// <summary>把多条立体声音轨合并成了一条 5.1。</summary>
    ChannelsMerged = 32,
    /// <summary>整体平移了 PCR/PTS/DTS，输出从 0 开始。</summary>
    StartTimeZeroed = 64,
    /// <summary>删去了空包（PID 0x1FFF）。</summary>
    NullPacketsRemoved = 128,
    /// <summary>从音频帧头补齐了 AV3A 封装配置，在导出详情中记录。</summary>
    Av3aConfigurationRecovered = 256,
    /// <summary>删去了不承载数据或标志的纯填充包。</summary>
    StuffingPacketsRemoved = 512,
    /// <summary>为完成复用器写出，校正了源包中的异常时间戳。</summary>
    TimestampsCorrected = 1024,
    /// <summary>为音轨或字幕轨写入了指定的语言。</summary>
    AudioLanguageSet = 2048,
    /// <summary>合并时改写了后续片段的视频帧头，使画面编号接续；画面数据没有重新编码。</summary>
    VideoOrderContinued = 4096,
    /// <summary>从开放 GOP 的关键帧开始剪辑时改写了起点及其后的视频帧头，使它可以独立解码；画面数据没有重新编码。</summary>
    StartKeyframeRewritten = 8192
}

public enum TsExportCheckState
{
    /// <summary>尚未开始喂入（例如导出开始前就被取消）。</summary>
    NotStarted,
    /// <summary>正在随写出过程增量检测。</summary>
    Running,
    /// <summary>全部输出字节检测完成。</summary>
    Completed,
    /// <summary>导出取消或提前结束，检测随之中止，不构成完整结论。</summary>
    Aborted,
    /// <summary>检测器自身异常或输出出现回写，已停止本文件后续检测；原因保留在 FailureKind/FailureDetail。</summary>
    Failed
}

public enum TsExportCheckFailure
{
    None,
    /// <summary>检测器内部异常。</summary>
    Exception,
    /// <summary>输出出现 seek/回写，无法按顺序追加的方式继续检测。</summary>
    SeekDetected
}

/// <summary>
/// 一次导出任务的结果索引；RecordId 为空表示本次导出未成功或未登记。Elapsed 为该任务的导出用时，Kind 为导出类型，
/// Modifiers 为类型之外的改动，AudioDelayMs 为改写音轨时间戳所用的延迟。
/// </summary>
public sealed record ExportTaskOutcome(long? RecordId, string OutputPath, bool Success, TimeSpan Elapsed = default,
    ExportKind? Kind = null, ExportModifiers Modifiers = ExportModifiers.None, int AudioDelayMs = 0);

/// <summary>按检测类型保存的有界分类统计。</summary>
public sealed record ExportCheckCategory(TsCheckEventType Type, long Count);

/// <summary>
/// 一次成功导出的轻量摘要。完整 TsCheckResult 只在最近几条记录上保留，
/// 其余记录的详细结果被释放后由 HasRetainedResult 明确说明，不会无提示地重读大文件。
/// </summary>
public sealed class ExportRecord
{
    public long Id { get; internal set; }
    public DateTime Timestamp { get; init; }
    public string OutputPath { get; init; } = "";
    public ExportKind Kind { get; init; }
    /// <summary>导出类型之外的改动。</summary>
    public ExportModifiers Modifiers { get; init; }
    /// <summary>改写音轨时间戳所用的音频延迟（毫秒）；没有 <see cref="ExportModifiers.AudioDelay"/> 时为 0。</summary>
    public int AudioDelayMs { get; init; }
    public long FileSize { get; init; }
    public TimeSpan Elapsed { get; init; }
    /// <summary>本次导出包含的片段数量；合并导出为片段数，单段导出为 1。</summary>
    public int ClipCount { get; init; }
    /// <summary>已知的剪辑范围描述（各片段起止时间的拼接，过长时截断）。</summary>
    public string ClipRangeSummary { get; init; } = "";
    public bool CheckEnabled { get; init; }
    /// <summary>该输出是否适用 TS 检测（来源不是 TS 的 MP4/MKV 与 VOB 不适用）。</summary>
    public bool CheckApplicable { get; init; }
    /// <summary>TS 换封装：检测的是封装前的数据，结果中的位置不对应输出文件。</summary>
    public bool CheckedBeforeRemux { get; init; }
    public TsExportCheckState CheckState { get; init; } = TsExportCheckState.NotStarted;
    public TsCheckVerdict? CheckVerdict { get; init; }
    public int ErrorCount { get; init; }
    public int WarningCount { get; init; }
    /// <summary>有界事件列表的分类摘要，完整结果释放后仍保留；不替代累计错误/警告总数。</summary>
    public IReadOnlyList<ExportCheckCategory> CheckCategories { get; internal set; } = [];
    public TsExportCheckFailure FailureKind { get; init; } = TsExportCheckFailure.None;
    public string? FailureDetail { get; init; }

    /// <summary>登记时输出文件的磁盘状态，用于在打开详情前判断记录是否过期。</summary>
    public long FileLengthAtExport { get; init; }
    public DateTime FileModifiedAtExport { get; init; }

    /// <summary>完整检测结果；超过保留数量后释放为 null，摘要字段仍然可用。</summary>
    public TsCheckResult? RetainedResult { get; internal set; }
    public bool HasRetainedResult => RetainedResult is not null;

    public string FileName => System.IO.Path.GetFileName(OutputPath);
}
