using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Classic.CommonControls.Dialogs;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.TransportStream.Processing;
using TSCutter.GUI.Utils;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels.Editing;

namespace TSCutter.GUI.ViewModels;

// 删除模式：片段表示要从视频中删除的范围 [起点, 终点)——终点是恢复播放的画面，本身保留。
// 导出时把选中的删除范围取反为保留段，交给现有的合并导出（TS 按字节、MP4/MKV 重新封装、智能剪辑）输出一个文件。
public partial class MainWindowViewModel
{
    [ObservableProperty]
    public partial ClipListMode ClipMode { get; set; }

    public bool IsRemoveMode
    {
        get => ClipMode == ClipListMode.Remove;
        set
        {
            if (IsEditingJoinerEntry)
                return;
            var mode = value ? ClipListMode.Remove : ClipListMode.Keep;
            if (mode == ClipMode)
                return;
            ClipMode = mode;
            // 用户切换开关时记住选择，下次启动沿用；按工程恢复的模式不改动这一偏好。
            _configService.CurrentConfig.ClipListMode = mode;
            _configService.Save();
        }
    }

    /// <summary>工具栏删除模式开关的提示：写明开关状态与删除范围的含义。</summary>
    public string RemoveModeToolTip => IsRemoveMode
        ? LocalizationManager.Instance.String_RemoveMode_On + Environment.NewLine + LocalizationManager.Instance.String_RemoveMode_Tip
        : LocalizationManager.Instance.String_RemoveMode_Off;

    partial void OnClipModeChanged(ClipListMode value)
    {
        foreach (var clip in Clips)
            clip.IsRemoval = value == ClipListMode.Remove;
        OnPropertyChanged(nameof(IsRemoveMode));
        OnPropertyChanged(nameof(RemoveModeToolTip));
        OnPropertyChanged(nameof(ClipOutputCommand));
        OnPropertyChanged(nameof(ClipOutputText));
        OnPropertyChanged(nameof(ClipOutputToolTip));
        OnPropertyChanged(nameof(SelectedClipRanges));
        OnPropertyChanged(nameof(KeyFrameStripRanges));
        OnPropertyChanged(nameof(SelectedClipsSummaryStr));
        OnPropertyChanged(nameof(SelectedClipEstimatedSizeStr));
        OnPropertyChanged(nameof(HasUnsavedProjectChanges));
        NotifyRemoveModeCommands();
    }

    private void NotifyRemoveModeCommands()
    {
        ExportRemovingSelectedRangesCommand.NotifyCanExecuteChanged();
        SaveVideoClickCommand.NotifyCanExecuteChanged();
        AddToQueueCommand.NotifyCanExecuteChanged();
        AddToJoinerCommand.NotifyCanExecuteChanged();
        ExportAllCommand.NotifyCanExecuteChanged();
        ExportByNameCommand.NotifyCanExecuteChanged();
        MergeSelectedClipsCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// 把删除范围取反为按时间排列的保留段（见 <see cref="ClipRangePlanner.Complement"/>）。开头的保留段从首个关键帧开始
    /// （光盘标题的首帧可能略晚于时间轴原点）。
    /// </summary>
    private List<KeptRange> CreateKeptRanges(IEnumerable<PickedClip> removed)
    {
        var video = _videoInstance!;
        return ClipRangePlanner.Complement(removed.Select(clip => new RemovedRange(clip.StartTime, clip.StartPts,
                clip.StartPosition, clip.StartSignature, clip.EndTime, clip.EndPts, clip.EndFramePosition, clip.EndSignature,
                clip.EndPosition < 0)),
            new KeptBoundary(video.FirstKeyFrameSeconds, video.FirstFramePts, 0), DurationMax);
    }

    /// <summary>删除模式的选中汇总：删除的范围数与导出后保留的总时长。</summary>
    private string RemoveModeSummaryStr
    {
        get
        {
            var removed = Clips.Where(clip => clip.IsSelected).ToArray();
            if (removed.Length == 0 || _videoInstance is null)
                return string.Empty;
            var kept = CreateKeptRanges(removed).Sum(range => (range.End?.Time ?? DurationMax) - range.Start.Time);
            return string.Format(LocalizationManager.Instance.String_RemoveMode_Summary, removed.Length,
                CommonUtil.FormatSeconds(Math.Max(0, kept)));
        }
    }

    /// <summary>
    /// 删除模式的预估大小：TS 关键帧剪辑按保留段的源字节范围合计；需要重新封装、按节目过滤或重新编码的输出导出后才能确定。
    /// </summary>
    private string RemoveModeSizeStr
    {
        get
        {
            var removed = Clips.Where(clip => clip.IsSelected).ToArray();
            if (removed.Length == 0)
                return string.Empty;
            // 已按当前选中的范围导出过：显示输出文件的实际大小。
            if (GetSelectedMergedOutputSize(removed: true) is { } actual)
                return actual;
            if (_videoInstance is null)
                return string.Empty;
            if (IsProgramExportFiltered || IsRemuxExport || UsesFrameAccurateCut && !CanEstimateFrameAccurateSize)
                return FilteredClipSizeStr;
            var kept = CreateKeptRanges(removed);
            if (kept.Any(range => range.Start.Position < 0))
                return FilteredClipSizeStr;
            var length = removed[0].InFileInfo.Length;
            var bytes = kept.Sum(range => Math.Max(0, (range.End?.Position ?? length) - range.Start.Position));
            return LocalizationManager.Instance.String_SizePrefix + string.Format(
                RawSizeIsUpperBound && !UsesFrameAccurateCut
                    ? LocalizationManager.Instance.String_SizeUpperBound
                    : LocalizationManager.Instance.String_SizeApproximate, CommonUtil.FormatFileSize(bytes));
        }
    }

    private bool CanExportRemovingSelectedRanges => IsRemoveMode && CanEditVideo &&
        SelectedClipCount >= 1 && Clips.Where(clip => clip.IsSelected).All(clip => clip.EndTime > clip.StartTime);

    /// <summary>删除选中的范围，其余部分合并为一个文件。</summary>
    [RelayCommand(CanExecute = nameof(CanExportRemovingSelectedRanges))]
    private async Task ExportRemovingSelectedRangesAsync()
    {
        var removed = Clips.Where(clip => clip.IsSelected).OrderBy(clip => clip.StartTime).ToArray();
        if (removed.Length == 0 || _videoInstance is null)
            return;
        var kept = CreateKeptRanges(removed);
        if (kept.Count == 0)
        {
            await ShowMessageAsync(LocalizationManager.Instance.String_RemoveMode_NothingLeft,
                LocalizationManager.Instance.String_RemoveMode_Title, MessageBoxIcon.Information);
            return;
        }
        // TS 关键帧剪辑从删除终点画面所在的包开始保留；旧工程中未记录该位置时需要重新标记终点。
        var frameAccurate = UsesFrameAccurateCut;
        if (!frameAccurate && !IsRemuxExport && kept.Any(range => range.Start.Position < 0))
        {
            await ShowMessageAsync(LocalizationManager.Instance.String_RemoveMode_RemarkEnd,
                LocalizationManager.Instance.String_RemoveMode_Title, MessageBoxIcon.Warning);
            return;
        }

        var snapshot = CaptureRemoveExportSnapshot(removed, kept, frameAccurate);
        var boundaries = removed.Select(ClipStateSnapshot.Create).ToArray();
        bool IsCurrent() => IsRemoveMode && ReferenceEquals(_videoInstance, snapshot.Video) &&
                            _exportSettingsRevision == snapshot.SettingsRevision &&
                            Clips.Where(clip => clip.IsSelected).OrderBy(clip => clip.StartTime)
                                .Select(ClipStateSnapshot.Create).SequenceEqual(boundaries);

        var output = _dialogService.CreateViewModel<OutputWindowViewModel>();
        output.AudioRebuild = CurrentAudioRebuildPlan;
        output.ExcludedPids = CurrentExcludedPids;
        output.RemuxContainer = TsExportContainer;
        ConfigureMergeExportTask(output, snapshot, string.Empty);
        if (!await ConfirmGradualRefreshExportAsync()) return;
        if (!await PrepareProgramTableExportAsync(output, removed.Select(GetProgramTableClipLabel).ToArray(), IsCurrent))
            return;
        if (!await PrepareTimestampNormalizationAsync(output, IsCurrent))
            return;
        var outputPath = await ChooseMergedOutputPathAsync(snapshot, IsCurrent, "_cut");
        if (outputPath is null) return;
        ConfigureMergeExportTask(output, snapshot, outputPath);
        if (!await ConfirmExportSpaceAsync(output, IsCurrent)) return;
        await _dialogService.ShowDialogAsync(this, output);
        await ForgetMissingClipOutputsAsync([outputPath]);
        if (output.Exception is null && output.DialogResult == true)
        {
            // 删除的范围共享这次的输出文件：主界面汇总显示实际大小，修改范围后记录随之失效。
            if (File.Exists(outputPath))
            {
                var group = new MergedClipOutput(Guid.NewGuid().ToString("N"), removed.Length, Removed: true);
                var check = BuildClipExportCheck(outputPath, output.Outcomes);
                foreach (var clip in removed)
                {
                    clip.MergedOutput = group;
                    clip.OutputFileInfo = new FileInfo(outputPath);
                    clip.ExportStatus = ClipExportStatus.Done;
                    clip.ExportCheck = check;
                }
                OnPropertyChanged(nameof(SelectedClipEstimatedSizeStr));
            }
        }
        var keptSeconds = kept.Sum(range => (range.End?.Time ?? DurationMax) - range.Start.Time);
        await ShowExportResultAsync(output, outputPath, string.Format(LocalizationManager.Instance.String_ExportResult_Removed,
            removed.Length, CommonUtil.FormatSeconds(Math.Max(0, keptSeconds))), LocalizationManager.Instance.String_ExportResult_RemoveTag);
    }

    private MergeExportSnapshot CaptureRemoveExportSnapshot(PickedClip[] removed, List<KeptRange> kept, bool frameAccurate)
    {
        var video = _videoInstance!;
        var sourcePath = removed[0].InFileInfo.FullName;
        var programId = SelectedOutputProgramId;
        var streamPids = video.GetMergeStreamPids(programId is not null);
        var request = new TsClipMergeRequest
        {
            SourcePath = sourcePath,
            OutputPath = string.Empty,
            ProgramId = programId,
            VideoPid = streamPids.VideoPid,
            AudioPids = streamPids.AudioPids,
            AudioOffset90k = AudioDelay.To90k(EffectiveAudioDelayMs), AudioDelayProgramId = AudioDelayProgramId,
            // 保留段止于删除起点所在包之前：该关键帧及之后的数据属于删除范围。
            Ranges = kept.Select(range => ClipExportSegments.Transport(range, DurationMax)).ToArray()
        };
        IReadOnlyList<FrameAccurateExportSegment>? frameAccurateSegments = null;
        IReadOnlyList<RemuxExportSegment>? remuxSegments = null;
        if (frameAccurate)
        {
            var settings = CreateFrameAccurateExportSettings(video);
            frameAccurateSegments = kept.Select(range =>
                ClipExportSegments.FrameAccurate(sourcePath, range, settings, endExclusive: true)).ToArray();
        }
        else if (IsRemuxExport)
            remuxSegments = kept.Select(range =>
                ClipExportSegments.Remux(sourcePath, range, CurrentRemuxSettings!, endExclusive: true)).ToArray();
        return new MergeExportSnapshot(removed, video, _exportSettingsRevision, ClipExtension, ExportFileFilterName,
            request, remuxSegments, frameAccurateSegments);
    }
}
