using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using HanumanInstitute.MvvmDialogs;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels.Editing;

namespace TSCutter.GUI.ViewModels;

public partial class MainWindowViewModel
{
    private RemuxExportSettings? _remuxExportSettings;
    private long _exportSettingsRevision;

    private void InvalidateClipExports()
    {
        _exportSettingsRevision++;
        foreach (var clip in Clips) clip.InvalidateExport();
    }
    public bool IsRemuxExport => _videoInstance is { Inited: true, CanRemuxClip: true };
    private RemuxExportSettings? CurrentRemuxSettings => IsRemuxExport
        ? _remuxExportSettings ??= CreateRemuxExportSettings(_videoInstance!) : null;
    private string ExportFileFilterName => CurrentRemuxSettings?.Container is "vob" or "m2ts"
        ? LocalizationManager.Instance.String_Disc_ExportFiles
        : (CurrentRemuxSettings?.Container ?? TsExportContainer) is { } container
            ? string.Format(LocalizationManager.Instance.String_RemuxExport_Files, container.ToUpperInvariant())
            : LocalizationManager.Instance.String_TsFiles;
    private bool CanConfigureRemuxExport => CanEditVideo && !IsEditingJoinerEntry && (IsRemuxExport || IsTsTrackExport);

    [RelayCommand(CanExecute = nameof(CanConfigureRemuxExport))]
    private async Task RemuxExportOptionsAsync()
    {
        // TS 来源按 PID 选择轨道，默认保持来源格式。
        if (!IsRemuxExport)
        {
            await ConfigureTsTracksAsync();
            return;
        }
        var video = _videoInstance;
        var settings = CurrentRemuxSettings!.Snapshot();
        var dialog = _dialogService.CreateViewModel<RemuxExportOptionsViewModel>();
        // 光盘只写 M2TS，文件只写普通 TS。
        var processing = GetTsOutputProcessingNames(standardTs: settings.Disc is null);
        dialog.Initialize(settings, video!.ExportTracks.Where(track => !track.IsVideoTimecode).Select(track => new RemuxExportTrackChoice
        {
            Index = track.Index, Description = track.Description,
            CanChange = track.Index != settings.ReferenceVideoIndex,
            IsTextSubtitle = track.Type == AVMediaType.AVMEDIA_TYPE_SUBTITLE &&
                track.Codec is not ("hdmv_pgs_subtitle" or "dvd_subtitle"),
            IsSelected = settings.StreamIndices.Contains(track.Index),
            CopyContainers = track.CopyContainers,
            AudioStreamIndex = track.Type == AVMediaType.AVMEDIA_TYPE_AUDIO ? track.Index : -1
        }), video.ClipExtension, video.ClipExtensionMatchesSource, processing.Count == 0 ? ""
            : string.Format(LocalizationManager.Instance.String_RemuxExport_ProcessingNotice, string.Join(" · ", processing)));
        dialog.EnableSilenceDetection(AnalyzeAudioTracks(video, VideoPath));
        await _dialogService.ShowDialogAsync(this, dialog);
        if (dialog.DialogResult != true || !ReferenceEquals(video, _videoInstance)) return;
        var updated = dialog.Apply(settings);
        if (updated.Container != settings.Container || updated.FastSubtitleSeek != settings.FastSubtitleSeek ||
            !updated.StreamIndices.SequenceEqual(settings.StreamIndices))
            InvalidateClipExports();
        _remuxExportSettings = updated;
        OnPropertyChanged(nameof(HasUnsavedProjectChanges));
    }

    // 按开始时间排序，重叠或相接的片段合并；终点取较晚者，签名随之取对应片段的终点（与命令行共用同一规则）。
    private IReadOnlyList<RemuxExportSegment> CreateMergedRemuxSegments(IEnumerable<PickedClip> clips) =>
        ClipSegmentMerger.Merge(clips.Select(clip => ClipExportSegments.Remux(clip.InFileInfo.FullName,
            ExportRange(clip), CurrentRemuxSettings!, endExclusive: false)));

    private static KeptRange ExportRange(PickedClip clip) => new(
        new(clip.StartTime, clip.StartPts, clip.StartPosition, clip.StartSignature),
        clip.EndPosition < 0 ? null : new(clip.EndTime, clip.EndPts, clip.EndPosition, clip.EndSignature));

    /// <summary>静音检测：与预览相同地打开当前视频（文件或光盘），在后台抽样解码所选音轨。</summary>
    private static Func<IReadOnlyCollection<int>, IProgress<double>, CancellationToken, Task<IReadOnlyList<AudioTrackLevel>>>
        AnalyzeAudioTracks(VideoInstance video, string path) => (indices, progress, token) => Task.Run(() =>
            SilentTrackDetector.Analyze(path, video.Disc, video.TsSyncOffset, indices, progress, token), token);

    public bool HasRemuxQueue => ExportQueue.Any(item => item.RemuxSettings is not null);

    private static string FormatRemuxExportError(RemuxExportException exception)
    {
        var strings = LocalizationManager.Instance;
        var message = exception.Code switch
        {
            RemuxExportError.SameFile => strings.String_MergeClips_OutputMatchesSource,
            RemuxExportError.UnsupportedContainer => strings.String_RemuxExport_Error_Container,
            RemuxExportError.UnsupportedTrack => strings.String_RemuxExport_Error_Track,
            RemuxExportError.IncompatibleStreams => strings.String_RemuxExport_Error_Compatibility,
            RemuxExportError.InvalidBoundary => strings.String_RemuxExport_Error_Boundary,
            RemuxExportError.UnsafeGop => strings.String_RemuxExport_Error_Gop,
            RemuxExportError.UnsafeDiscBoundary => strings.String_Disc_ExportBoundary,
            RemuxExportError.SubtitleTiming => strings.String_RemuxExport_Error_SubtitleTiming,
            RemuxExportError.SourceChanged => strings.String_MergeClips_SourceChanged,
            _ => strings.String_RemuxExport_Error_Timestamp
        };
        if (exception.UsableStarts.Count > 0)
            message += "\n" + string.Format(strings.String_RemuxExport_Error_GopNearby,
                string.Join(" / ", exception.UsableStarts.Select(seconds => Utils.CommonUtil.FormatSeconds(seconds))));
        return string.IsNullOrWhiteSpace(exception.Message) ? message : message + "\n\n" + exception.Message;
    }
}
