using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using TSCutter.GUI.Utils;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Files;

namespace TSCutter.GUI.Models.Editing;

/// <summary>导出队列中的一项，导出为一个文件：单个片段，或同一来源的几个片段合并（<see cref="Merge"/>）。</summary>
public partial class ExportQueueItem : ObservableObject
{
    public string Name { get; init; } = "";
    public string Notes { get; init; } = "";
    public string Color { get; init; } = "";
    public bool HasNotes => !string.IsNullOrWhiteSpace(Notes);
    public bool HasColor => !string.IsNullOrEmpty(Color);
    public Avalonia.Media.IBrush LabelBrush => ClipLabelBrushes.Brush(Color);
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? SourceDisplayName : $"{Name} · {SourceDisplayName}";

    public long QueueItemId { get; init; }

    public int ClipIndex { get; init; } = 1;

    public string GeneratedFileName { get; init; } = "";

    public RemuxExportSettings? RemuxSettings { get; init; }
    // 帧精确任务按视频原始 PTS 定位，加入队列时固定设置快照。
    public FrameAccurateExportSettings? FrameAccurate { get; init; }
    public long StartPts { get; init; }
    /// <summary>DVD 起止画面的定位签名；智能剪辑另含相对关键帧的偏移，其他来源为 null。</summary>
    public string? StartSignature { get; init; }
    public string? EndSignature { get; init; }
    public long? EndPts { get; init; }
    public int? ProgramId { get; init; }
    /// <summary>关键帧模式 TS 任务的音频延迟（毫秒）；封装与帧精确任务的延迟在各自设置中。</summary>
    public int AudioDelayMs { get; init; }
    /// <summary>音频延迟作用的节目号（所编辑的节目）；null 表示全部音轨。</summary>
    public int? AudioDelayProgramId { get; init; }
    /// <summary>音轨重建计划（杜比 E 转码、多轨合并；加入队列时的快照）；都不处理时为 null。</summary>
    public AudioRebuildPlan? AudioRebuild { get; init; }
    /// <summary>TS 导出时不输出的轨道（PID，加入队列时的快照）；全部保留时为 null。</summary>
    public IReadOnlyList<int>? ExcludedPids { get; init; }

    /// <summary>TS 来源中指定了语言的音轨（PID，加入队列时的快照）；都保持来源的语言时为 null。</summary>
    public IReadOnlyDictionary<int, string>? AudioLanguages { get; init; }

    /// <summary>TS 导出换成的封装（mp4 或 mkv，加入队列时的快照）；保持来源格式时为 null。</summary>
    public string? TsExportContainer { get; init; }

    public string SourceFilePath { get; init; } = "";

    /// <summary>保存位置，加入后可以在队列窗口中更改。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OutputFileName))]
    private string _outputFilePath = "";

    internal OverwriteApproval? OverwriteApproval { get; set; }

    public long StartPosition { get; init; }

    public long EndPosition { get; init; }

    public string SourceFileName { get; init; } = "";

    public double StartTimeSeconds { get; init; }

    public double EndTimeSeconds { get; init; }

    /// <summary>
    /// 合并为一个文件的各段；单个片段为 null。合并项的 <see cref="StartTimeSeconds"/> 等起止只是整体范围，用于显示。
    /// </summary>
    public QueueMerge? Merge { get; init; }

    public long EstimatedBytes { get; init; }

    /// <summary>帧精确任务按单节目 TS 的源字节范围预估大小，显示时带“~”。</summary>
    public bool SizeIsApproximate { get; init; }

    /// <summary>来源是按字节剪辑的 TS 或 M2TS。</summary>
    public bool IsTsSource { get; init; }
    internal bool IsStandardTsSource { get; init; }

    /// <summary>启用删包时显示为“≤”大小上限。由主窗口按设置同步。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EstimatedSizeStr))]
    private bool _sizeIsUpperBound;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private ClipExportStatus _status = ClipExportStatus.Pending;

    /// <summary>上次导出失败的原因，没有失败时为空。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string _errorText = "";

    public bool HasError => ErrorText.Length > 0;

    public string StatusText => Status switch
    {
        ClipExportStatus.Exporting => LocalizationManager.Instance.String_ExportQueue_Exporting,
        ClipExportStatus.Done => LocalizationManager.Instance.String_Clips_Done,
        ClipExportStatus.Failed => LocalizationManager.Instance.String_Clips_Failed,
        _ => LocalizationManager.Instance.String_Transcoder_Status_Waiting
    };

    public string OutputFileName => Path.GetFileName(OutputFilePath);
    public string SourceDisplayName => ProgramId is { } programId
        ? $"{SourceFileName} · {string.Format(LocalizationManager.Instance.String_PreviewTrack_ProgramFallback, programId)}"
        : SourceFileName;

    // 段数很多时只列出前面的一部分。
    private const int MaximumListedSegments = 20;

    /// <summary>片段的起止；合并项写明段数并依次列出各段。</summary>
    public string RangeText => Merge is { Ranges.Count: > 1 } merge
        ? string.Format(LocalizationManager.Instance.String_ExportQueue_Segments, merge.Ranges.Count, string.Join("; ", ListSegments(merge)))
        : FormatRange(StartTimeSeconds, EndPosition < 0 ? null : EndTimeSeconds);

    /// <summary>提示中的起止，合并项每段一行。</summary>
    public string RangeDetails => Merge is { Ranges.Count: > 1 } merge
        ? string.Join(Environment.NewLine, ListSegments(merge).Select((segment, index) => index < MaximumListedSegments ? $"{index + 1}. {segment}" : segment))
        : RangeText;

    private static IEnumerable<string> ListSegments(QueueMerge merge)
    {
        var segments = merge.Ranges.Take(MaximumListedSegments).Select(range => FormatRange(range.Start.Time, range.End?.Time));
        return merge.Ranges.Count > MaximumListedSegments ? segments.Append("…") : segments;
    }

    private static string FormatRange(double start, double? end) => $"{CommonUtil.FormatSeconds(start)} – " +
        (end is { } time ? CommonUtil.FormatSeconds(time) : LocalizationManager.Instance.String_Project_FileEnd);

    public string EstimatedSizeStr => LocalizationManager.Instance.String_SizePrefix
        + (ProgramId is null && RemuxSettings is null && FrameAccurate is null
            ? SizeIsUpperBound
                ? string.Format(LocalizationManager.Instance.String_SizeUpperBound, CommonUtil.FormatFileSize(Math.Max(0, EstimatedBytes)))
                : CommonUtil.FormatFileSize(Math.Max(0, EstimatedBytes))
            : FrameAccurate is not null && SizeIsApproximate
                ? string.Format(LocalizationManager.Instance.String_SizeApproximate, CommonUtil.FormatFileSize(Math.Max(0, EstimatedBytes)))
                : LocalizationManager.Instance.String_PreviewTrack_SizeAfterExport);

    public void RefreshLocalizedText()
    {
        OnPropertyChanged(nameof(SourceDisplayName));
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(EstimatedSizeStr));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(RangeText));
        OnPropertyChanged(nameof(RangeDetails));
    }
}
