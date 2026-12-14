using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using TSCutter.Core.TransportStream.Processing;
using TSCutter.FFmpeg.Media;
using TSCutter.GUI.Models.TransportStream.Processing;
using TSCutter.GUI.Services.Application.SystemProgress;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.ViewModels.TransportStream.Processing;

public partial class TsRemuxWindowViewModel
{
    public bool CanDetectCodecs => CanEdit && Services.Any(service => service.Tracks.Any(track => !track.IsPcrOnly));

    public bool CanApplyDetectedCodecs => !IsBusy && Services.Where(service => service.IsSelected)
        .SelectMany(service => service.Tracks).Any(CanApplyDetectedCodec);

    private static bool NeedsSubtitlePage(TsRemuxTrackItem track) =>
        track.CodecDetection is { Codec: TsRemuxStreamCodec.DvbSubtitle or TsRemuxStreamCodec.DvbTeletext,
            SubtitlePage: null } && !TsRemuxEngine.HasSubtitlePages(track.Definition!, track.CodecDetection.Codec.Value);

    private static bool CanApplyDetectedCodec(TsRemuxTrackItem track) => track.CanEditCodec &&
        track.HasCodecMismatch && !NeedsSubtitlePage(track) && track.SelectedOutputCodec?.Value != track.CodecDetection?.Codec;

    [RelayCommand(CanExecute = nameof(CanDetectCodecs))]
    private async Task DetectCodecsAsync()
    {
        if (!CanDetectCodecs)
            return;
        var layout = _catalog!.PacketLayout;
        var tracks = Services.SelectMany(service => service.Tracks).Where(track => !track.IsPcrOnly).ToArray();
        var cancellationTokenSource = new CancellationTokenSource();
        _cancellationTokenSource = cancellationTokenSource;
        var generation = ++_generation;
        IsBusy = true;
        ShowOutputProgress = false;
        Percent = 0;
        StatusText = LocalizationManager.Instance.String_TsRemux_Codec_Detecting;
        using var systemProgress = SystemProgressService.Begin(this);
        _systemProgress = systemProgress;
        try
        {
            var progress = new Progress<double>(value =>
            {
                if (!_isClosing && generation == _generation && IsBusy)
                    Percent = value;
            });
            var results = await Task.Run(() => TsStreamCodecDetector.DetectAsync(
                FilePath, tracks.Select(track => track.SourcePid), progress, cancellationTokenSource.Token, layout));
            if (_isClosing || generation != _generation)
                return;
            cancellationTokenSource.Token.ThrowIfCancellationRequested();
            foreach (var track in tracks)
            {
                track.CodecDetection = results[track.SourcePid];
                UpdateDetectedCodecText(track);
            }
            Percent = 100;
            var mismatches = tracks.Where(track => track.HasCodecMismatch)
                .Select(track => track.SourcePid).Distinct().Count();
            var detected = results.Values.Count(result => result.Status == TsCodecDetectionStatus.Detected);
            StatusText = string.Format(LocalizationManager.Instance.String_TsRemux_Codec_DetectionCompleted,
                detected, mismatches, results.Count - detected);
        }
        catch (OperationCanceledException)
        {
            if (!_isClosing)
                StatusText = LocalizationManager.Instance.String_TsRemux_Codec_DetectionCancelled;
        }
        catch (Exception exception)
        {
            systemProgress.Fail(exception);
            if (!_isClosing)
                StatusText = string.Format(LocalizationManager.Instance.String_TsRemux_Status_Failed, exception.Message);
        }
        finally
        {
            if (ReferenceEquals(_cancellationTokenSource, cancellationTokenSource))
                _cancellationTokenSource = null;
            cancellationTokenSource.Dispose();
            IsBusy = false;
            NotifyCommandStates();
        }
    }

    [RelayCommand(CanExecute = nameof(CanApplyDetectedCodecs))]
    private void ApplyDetectedCodecs()
    {
        if (!CanApplyDetectedCodecs)
            return;
        var selected = Services.Where(service => service.IsSelected)
            .SelectMany(service => service.Tracks).Where(track => track.CanEditCodec).ToArray();
        var choices = selected.Where(CanApplyDetectedCodec).Select(track => track.SourcePid).ToHashSet();
        // 仅同步选中节目的保留轨道，避免改写已排除轨道的手动设置。
        _updatingSelection = true;
        try
        {
            foreach (var track in selected)
            {
                if (choices.Contains(track.SourcePid))
                    track.SelectedOutputCodec = CodecOptions.First(option => option.Value == track.CodecDetection!.Codec);
            }
        }
        finally
        {
            _updatingSelection = false;
        }
        StatusText = string.Format(LocalizationManager.Instance.String_TsRemux_Codec_Applied, choices.Count);
        NotifySelectionState();
    }

    private void UpdateDetectedCodecText(TsRemuxTrackItem track)
    {
        var strings = LocalizationManager.Instance;
        if (track.CodecDetection is { Status: TsCodecDetectionStatus.Detected, Codec: { } codec })
        {
            var name = track.CodecDetection.MpegAudioLayer is { } layer
                ? FormatMpegAudio(layer, codec == TsRemuxStreamCodec.Mpeg1Audio)
                : CodecOptions.First(option => option.Value == codec).DisplayName;
            if (NeedsSubtitlePage(track))
            {
                track.DetectedCodecText = string.Format(strings.String_TsRemux_Codec_PageUnknown, name);
                return;
            }
            track.DetectedCodecText = track.HasCodecMismatch
                ? string.Format(strings.String_TsRemux_Codec_Mismatch, name)
                : name;
            return;
        }
        track.DetectedCodecText = track.CodecDetection switch
        {
            { Status: TsCodecDetectionStatus.Scrambled } => strings.String_TsRemux_Codec_Scrambled,
            { Status: TsCodecDetectionStatus.ConflictingCodecs } => strings.String_TsRemux_Codec_Conflicting,
            { Status: TsCodecDetectionStatus.NoPayload or TsCodecDetectionStatus.Unknown }
                when track.Definition?.SupplementaryStreamType == TsSupplementaryStreamType.DvbSubtitle =>
                strings.String_TsRemux_Codec_NoSubtitle,
            { Status: TsCodecDetectionStatus.NoPayload or TsCodecDetectionStatus.Unknown }
                when track.Definition?.SupplementaryStreamType == TsSupplementaryStreamType.DvbTeletext =>
                strings.String_TsRemux_Codec_NoTeletext,
            { Status: TsCodecDetectionStatus.NoPayload } => strings.String_TsRemux_Codec_NoPayload,
            { Status: TsCodecDetectionStatus.Unknown } => strings.String_TsRemux_Codec_Unknown,
            _ => "-"
        };
    }
}
