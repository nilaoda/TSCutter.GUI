using System;
using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;

namespace TSCutter.GUI.Models.TransportStream.Processing;

public sealed partial class TsFilterPidItem : ObservableObject
{
    public required int Pid { get; init; }
    public required string PidText { get; init; }
    public required string StreamText { get; init; }
    public required string ProgramText { get; init; }
    public required string SamplePacketCountText { get; init; }
    public required string BitrateText { get; init; }
    public required long SamplePacketCount { get; init; }
    public bool IsProgramStream { get; init; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WillOutput))]
    private bool _isSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WillOutput))]
    private bool _isAutoIncluded;

    [ObservableProperty]
    private string _outputReason = string.Empty;

    public bool WillOutput => IsSelected || IsAutoIncluded;
    public event Action? SelectionChanged;

    partial void OnIsSelectedChanged(bool value) => SelectionChanged?.Invoke();
}

public sealed partial class TsServiceFilterItem : ObservableObject
{
    public required int ServiceId { get; init; }
    public required string ServiceIdText { get; init; }
    public required string ServiceName { get; init; }
    public required string ProviderName { get; init; }
    public required string ServiceTypeText { get; init; }
    public required string PmtPidText { get; init; }
    public required string TrackSummary { get; init; }
    public required bool CanExtract { get; init; }

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private string _outputFileName = string.Empty;

    public event Action? SelectionChanged;

    partial void OnIsSelectedChanged(bool value) => SelectionChanged?.Invoke();
}
