using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using TSCutter.Core.TransportStream.Processing;
using TSCutter.FFmpeg.Media;
using TSCutter.GUI.Models.TransportStream.Analysis;

namespace TSCutter.GUI.Models.TransportStream.Processing;

public sealed record TsRemuxLanguageOption(string Code, string DisplayName);

public sealed record TsRemuxTransferOption(TsRemuxTransferCharacteristic? Value, string DisplayName);

public sealed record TsRemuxCodecOption(TsRemuxStreamCodec? Value, string DisplayName);

public readonly record struct TsRemuxChangeSummary(
    int SelectedServices,
    int SelectedTracks,
    int ChangedIdentifiers,
    int ChangedMetadata,
    int ChangedLanguages,
    int ChangedCodecs,
    int ReorderedTracks);

public sealed record TsRemuxServiceTypeOption(byte? Value, string DisplayName);

public sealed partial class TsRemuxServiceItem : ObservableObject
{
    public required int SourceServiceId { get; init; }
    public required string SourceServiceIdText { get; init; }
    public required string OriginalServiceName { get; init; }
    public required string OriginalProviderName { get; init; }
    public required string SourcePmtPidText { get; init; }
    public required bool IsEncrypted { get; init; }
    public required TsServiceSummary? SourceService { get; init; }
    public required ObservableCollection<TsRemuxTrackItem> Tracks { get; init; }

    [ObservableProperty]
    private bool _isSelected = true;

    [ObservableProperty]
    private string _outputServiceIdText = string.Empty;

    [ObservableProperty]
    private string _outputPmtPidText = string.Empty;

    [ObservableProperty]
    private TsRemuxServiceTypeOption? _selectedServiceType;

    [ObservableProperty]
    private bool _writeServiceName;

    [ObservableProperty]
    private string _serviceName = string.Empty;

    [ObservableProperty]
    private bool _writeProviderName;

    [ObservableProperty]
    private string _providerName = string.Empty;

    [ObservableProperty]
    private string _trackSummary = string.Empty;

    public event Action? SelectionChanged;

    partial void OnIsSelectedChanged(bool value) => SelectionChanged?.Invoke();
    partial void OnOutputServiceIdTextChanged(string value) => SelectionChanged?.Invoke();
    partial void OnOutputPmtPidTextChanged(string value) => SelectionChanged?.Invoke();
    partial void OnSelectedServiceTypeChanged(TsRemuxServiceTypeOption? value) => SelectionChanged?.Invoke();
    partial void OnWriteServiceNameChanged(bool value) => SelectionChanged?.Invoke();
    partial void OnServiceNameChanged(string value) => SelectionChanged?.Invoke();
    partial void OnWriteProviderNameChanged(bool value) => SelectionChanged?.Invoke();
    partial void OnProviderNameChanged(string value) => SelectionChanged?.Invoke();
}

public sealed partial class TsRemuxTrackItem : ObservableObject
{
    public required int SourcePid { get; init; }
    public required string SourcePidText { get; init; }
    public required string OriginalLanguageCode { get; init; }
    public required bool IsPcrSource { get; init; }
    public required bool IsPcrOnly { get; init; }
    public required TsStreamDefinition? Definition { get; init; }
    public required int OriginalOrder { get; init; }
    public required IReadOnlyList<TsRemuxLanguageOption> LanguageOptions { get; init; }
    public IReadOnlyList<TsRemuxCodecOption> CodecOptions { get; init; } = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCodecMismatch))]
    private TsCodecDetectionResult? _codecDetection;

    public bool HasCodecMismatch => CodecDetection is { Status: TsCodecDetectionStatus.Detected, Codec: { } codec } &&
        Definition is not null && !TsStreamCodecDetector.MatchesDeclaration(Definition, codec);

    public bool CanEditCodec => IsSelected && !IsPcrOnly;
    public bool CanEditTransferCharacteristic => SelectedOutputCodec?.Value is { } codec
        ? codec == TsRemuxStreamCodec.Hevc : Definition?.StreamType == TsStreamTypes.Hevc;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditCodec))]
    private bool _isSelected = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditTransferCharacteristic))]
    private TsRemuxCodecOption? _selectedOutputCodec;

    [ObservableProperty]
    private string _detectedCodecText = "-";

    [ObservableProperty]
    private string _outputPidText = string.Empty;

    [ObservableProperty]
    private string _streamText = string.Empty;

    [ObservableProperty]
    private string _typeText = string.Empty;

    [ObservableProperty]
    private string _roleText = string.Empty;

    [ObservableProperty]
    private string _bitrateText = "-";

    [ObservableProperty]
    private TsRemuxLanguageOption? _selectedLanguage;

    [ObservableProperty]
    private TsRemuxTransferOption? _selectedTransferCharacteristic;

    public event Action? SelectionChanged;

    partial void OnIsSelectedChanged(bool value) => SelectionChanged?.Invoke();
    partial void OnOutputPidTextChanged(string value) => SelectionChanged?.Invoke();
    partial void OnSelectedLanguageChanged(TsRemuxLanguageOption? value) => SelectionChanged?.Invoke();

    partial void OnSelectedOutputCodecChanged(TsRemuxCodecOption? value) => SelectionChanged?.Invoke();
    partial void OnSelectedTransferCharacteristicChanged(TsRemuxTransferOption? value) => SelectionChanged?.Invoke();
}
