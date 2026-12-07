using System;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using TSCutter.GUI.Utils;

namespace TSCutter.GUI.Models.TransportStream.Repair;

public sealed partial class TsRepairSourceItem(string filePath) : ObservableObject
{
    public string FilePath { get; } = filePath;
    public string FileName => Path.GetFileName(FilePath);
    public string FileSizeText => File.Exists(FilePath)
        ? CommonUtil.FormatFileSize(new FileInfo(FilePath).Length)
        : "-";

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private int _errorCount;
}

public sealed partial class TsRepairTrackItem : ObservableObject
{
    public required TsRepairTrackAnalysis Analysis { get; init; }
    public required string PidText { get; init; }
    public required string ProgramText { get; init; }
    [ObservableProperty]
    private string _streamText = string.Empty;

    [ObservableProperty]
    private string _repairSourcesText = string.Empty;
    public int GapCount => Analysis.IssueCount;
    public int RepairableGapCount => Analysis.RepairableIssueCount;
    public bool IsFullyRepairable => GapCount > 0 && RepairableGapCount == GapCount;
    public bool IsPartiallyRepairable => RepairableGapCount > 0 && RepairableGapCount < GapCount;
    public bool IsNotRepairable => GapCount > 0 && RepairableGapCount == 0;
}

public enum TsRepairLargeGapViewStatus
{
    Pending,
    Full,
    Partial,
    None
}

public sealed partial class TsRepairLargeGapItem : ObservableObject
{
    public required TsRepairLargeGap Analysis { get; init; }
    public required string TimeText { get; init; }
    public required string DurationText { get; init; }
    public required string TracksText { get; init; }

    [ObservableProperty]
    private string _sourceText = string.Empty;

    [ObservableProperty]
    private string _resultText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPending), nameof(IsFull), nameof(IsPartial), nameof(IsNone),
        nameof(IsWarning), nameof(CanSelect))]
    private TsRepairLargeGapViewStatus _status;

    [ObservableProperty]
    private bool _isSelected;

    public bool IsPending => Status == TsRepairLargeGapViewStatus.Pending;
    public bool IsFull => Status == TsRepairLargeGapViewStatus.Full;
    public bool IsPartial => Status == TsRepairLargeGapViewStatus.Partial;
    public bool IsNone => Status == TsRepairLargeGapViewStatus.None;
    public bool IsWarning => IsPending || IsPartial;
    public bool CanSelect => IsFull || IsPartial;

    public event Action? SelectionChanged;

    partial void OnIsSelectedChanged(bool value) => SelectionChanged?.Invoke();
}

public sealed class TsRepairCoverageItem
{
    public required string SourceText { get; init; }
    public required string RangeText { get; init; }
    public required string RoleText { get; init; }
}
