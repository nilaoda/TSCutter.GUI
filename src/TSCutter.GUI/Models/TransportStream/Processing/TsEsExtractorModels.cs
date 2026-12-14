using System;
using CommunityToolkit.Mvvm.ComponentModel;
using TSCutter.GUI.Models.TransportStream.Analysis;

namespace TSCutter.GUI.Models.TransportStream.Processing;

public sealed partial class TsEsExtractorTrackItem : ObservableObject
{
    public required int Pid { get; init; }
    public required string PidText { get; init; }
    public required string ProgramText { get; init; }
    public required string LanguageText { get; init; }
    public required string BitrateText { get; init; }
    public required byte StreamType { get; init; }
    public TsMpegAudioLayer? MpegAudioLayer { get; init; }
    public TsSupplementaryStreamType? SupplementaryStreamType { get; init; }

    [ObservableProperty]
    private string _streamText = string.Empty;

    [ObservableProperty]
    private bool _isSelected = true;

    [ObservableProperty]
    private string _outputFileName = string.Empty;

    public event Action? SelectionChanged;

    partial void OnIsSelectedChanged(bool value) => SelectionChanged?.Invoke();
    partial void OnOutputFileNameChanged(string value) => SelectionChanged?.Invoke();
}
