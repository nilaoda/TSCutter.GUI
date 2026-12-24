using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FFmpeg.AutoGen.Abstractions;
using HanumanInstitute.MvvmDialogs;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.TransportStream.Packets;
using TSCutter.GUI.ViewModels.Editing;

namespace TSCutter.GUI.ViewModels;

// TS 导出的封装与轨道选择：默认保持来源格式，也可以换成 MP4 或 MKV；轨道按 PID 记录取消勾选的轨道，默认全部保留（输出与原来相同）。选择随工程、导出任务和合并队列条目保存，
// 打开另一个文件时恢复为全部保留；修改后把已导出的片段标为待导出。预览视频所在的 PID 始终输出。
public partial class MainWindowViewModel
{
    private HashSet<int> _excludedTsPids = [];
    // 换成的封装（mp4 或 mkv）；保持来源格式时为 null。与轨道选择一样随文件恢复默认。
    private string? _tsExportContainer;
    // 当前选择所属的文件；切换预览轨道会重新打开同一文件，此时保留选择。
    private string? _tsTrackSelectionPath;

    private IReadOnlyList<TsExportTrack> TsExportTracks => _videoInstance?.TsExportTracks ?? [];

    /// <summary>当前文件按 TS 原包导出（不是重封装），可以选择输出的轨道。</summary>
    public bool IsTsTrackExport => _videoInstance is { Inited: true, CanRemuxClip: false, CanBinaryClip: true } &&
                                   TsExportTracks.Count > 0;

    /// <summary>预览视频不转码即可换成的封装。</summary>
    private IReadOnlyList<string> TsRemuxContainers => TsExportTracks
        .FirstOrDefault(track => track.Pid == _videoInstance!.VideoPid)?.CopyContainers ?? [];

    /// <summary>当前 TS 导出换成的封装；保持来源格式、来源不是 TS 或所选封装放不下预览视频时为 null。</summary>
    private string? TsExportContainer => IsTsTrackExport && !IsEditingJoinerEntry && _tsExportContainer is { } container &&
                                         TsRemuxContainers.Contains(container) ? container : null;

    /// <summary>“导出设置”入口：选择封装与轨道。</summary>
    public bool ShowsExportSettings => !IsEditingJoinerEntry && (IsRemuxExport || IsTsTrackExport);

    /// <summary>导出范围内的轨道：勾选“仅导出当前节目”时只有该节目的轨道。</summary>
    private IEnumerable<TsExportTrack> TsTracksInScope => SelectedOutputProgramId is { } program
        ? TsExportTracks.Where(track => track.Programs.Contains(program))
        : TsExportTracks;

    /// <summary>导出任务使用的快照：范围内不输出的 PID（不含预览视频），包括所选封装无法保留的轨道；全部保留时为 null。</summary>
    private IReadOnlyList<int>? CurrentExcludedPids => ExcludedPidsInScope(TsExportContainer);

    /// <summary>用户取消勾选的 PID，不含因封装无法保留而排除的轨道。</summary>
    private IReadOnlyList<int>? SelectedExcludedPids => ExcludedPidsInScope(null);

    private IReadOnlyList<int>? ExcludedPidsInScope(string? container)
    {
        if (!IsTsTrackExport)
            return null;
        var videoPid = _videoInstance!.VideoPid;
        var tracks = TsTracksInScope.Where(track => track.Pid != videoPid).ToArray();
        IReadOnlyList<int> unsupported = container is null ? []
            : ClipCutPlanning.UnsupportedPids(tracks.Select(track => (track.Pid, track.CopyContainers.Contains(container))),
                CurrentAudioRebuildPlan);
        var excluded = tracks.Select(track => track.Pid)
            .Where(pid => _excludedTsPids.Contains(pid) || unsupported.Contains(pid)).ToArray();
        return excluded.Length > 0 ? excluded : null;
    }

    public bool HasTsTrackSelection => CurrentExcludedPids is not null;
    /// <summary>换了封装或排除了轨道，按钮上显示圆点。</summary>
    public bool HasCustomTsExport => HasTsTrackSelection || TsExportContainer is not null;

    private static TsOutputProcessing ConfiguredTsOutputProcessing => OutputWindowViewModel.ResolveOutputProcessing();

    private bool IsStandardTsSource => _videoInstance is { Disc: null } video &&
                                       video.PacketLayout.PacketSize == TsUtil.TsPacketSize;

    /// <summary>按输出格式列出启用的处理，顺序与导出记录一致。</summary>
    private static IReadOnlyList<string> GetTsOutputProcessingNames(bool standardTs)
    {
        var strings = LocalizationManager.Instance;
        var processing = ConfiguredTsOutputProcessing;
        var names = new List<string>();
        if (processing.HasFlag(TsOutputProcessing.ZeroStartTime))
            names.Add(strings.String_Export_Tag_StartTimeZeroed);
        if (processing.HasFlag(TsOutputProcessing.RemoveNullPackets))
            names.Add(strings.String_Export_Tag_NullPacketsRemoved);
        if (standardTs && processing.HasFlag(TsOutputProcessing.RemoveStuffingPackets))
            names.Add(strings.String_Export_Tag_StuffingPacketsRemoved);
        return names;
    }

    public string TsTrackSummary
    {
        get
        {
            var total = TsTracksInScope.Count();
            var excluded = CurrentExcludedPids?.Count ?? 0;
            if (TsExportContainer is { } container)
                return string.Format(LocalizationManager.Instance.String_TsTracks_SummaryRemux, container.ToUpperInvariant(),
                    total - excluded, total);
            var summary = excluded == 0
                ? string.Format(LocalizationManager.Instance.String_TsTracks_SummaryAll, total)
                : string.Format(LocalizationManager.Instance.String_TsTracks_Summary, total - excluded, total);
            return string.Join(" · ", GetTsOutputProcessingNames(IsStandardTsSource).Prepend(summary));
        }
    }

    /// <summary>打开文件后：换了文件时恢复为全部保留，重新打开同一文件（切换预览轨道）时保留选择。</summary>
    private void ResetTsTrackSelection()
    {
        var path = IsTsTrackExport ? VideoPath : null;
        var cleared = path != _tsTrackSelectionPath && (_excludedTsPids.Count > 0 || _tsExportContainer is not null);
        if (path != _tsTrackSelectionPath)
        {
            _excludedTsPids = [];
            _tsExportContainer = null;
        }
        _tsTrackSelectionPath = path;
        // 选择没有变化时不通知工程变更，避免每次刷新预览音轨都重新序列化工程。
        NotifyTsTracksChanged(cleared);
    }

    /// <summary>从工程恢复：只恢复当前文件中仍存在的轨道。</summary>
    private void RestoreTsTrackSelection(IEnumerable<int>? saved, string? container)
    {
        var pids = TsExportTracks.Select(track => track.Pid).ToHashSet();
        _excludedTsPids = (saved ?? []).Where(pids.Contains).ToHashSet();
        _tsExportContainer = container;
        _tsTrackSelectionPath = IsTsTrackExport ? VideoPath : null;
        NotifyTsTracksChanged();
    }

    private List<int>? CaptureTsTrackSelection() => IsTsTrackExport && _excludedTsPids.Count > 0
        ? _excludedTsPids.Order().ToList()
        : null;

    private string? CaptureTsExportContainer() => IsTsTrackExport ? _tsExportContainer : null;

    /// <summary>按字节剪辑且启用删包或换封装时，导出前显示大小上限（MP4、MKV 的封装开销小于 TS）。</summary>
    private bool RawSizeIsUpperBound => IsTsTrackExport &&
        (TsExportContainer is not null || RemovesTsPackets(ConfiguredTsOutputProcessing, IsStandardTsSource));

    private static bool QueueSizeIsUpperBound(ExportQueueItem item, TsOutputProcessing processing) =>
        item.TsExportContainer is not null || item.IsTsSource && RemovesTsPackets(processing, item.IsStandardTsSource);

    private static bool RemovesTsPackets(TsOutputProcessing processing, bool standardTs) =>
        processing.HasFlag(TsOutputProcessing.RemoveNullPackets) ||
        standardTs && processing.HasFlag(TsOutputProcessing.RemoveStuffingPackets);

    private void SyncSizeUpperBound()
    {
        var upperBound = RawSizeIsUpperBound;
        foreach (var clip in Clips)
            clip.SizeIsUpperBound = upperBound;
        var processing = ConfiguredTsOutputProcessing;
        foreach (var item in ExportQueue)
            item.SizeIsUpperBound = QueueSizeIsUpperBound(item, processing);
        OnPropertyChanged(nameof(SelectedClipEstimatedSizeStr));
    }

    private void NotifyTsTracksChanged(bool selectionChanged = true)
    {
        SyncSizeUpperBound();
        OnPropertyChanged(nameof(IsTsTrackExport));
        OnPropertyChanged(nameof(ShowsExportSettings));
        OnPropertyChanged(nameof(HasTsTrackSelection));
        OnPropertyChanged(nameof(HasCustomTsExport));
        OnPropertyChanged(nameof(TsTrackSummary));
        OnPropertyChanged(nameof(ShowRawClipSizeEstimate));
        if (selectionChanged)
            OnPropertyChanged(nameof(HasUnsavedProjectChanges));
        RemuxExportOptionsCommand.NotifyCanExecuteChanged();
    }

    private async Task ConfigureTsTracksAsync()
    {
        var video = _videoInstance!;
        var plan = CurrentAudioRebuildPlan;
        var dolbyE = plan?.Tracks.Select(track => track.Pid).ToHashSet() ?? [];
        // 多轨合并：新音轨跟随前置来源输出（取消勾选它就不合并）；替换来源时其他来源已并入新音轨，不能单独勾选。
        // 同一 PID 可能属于多个节目、各有合并设置：标注取第一个。
        var mergeAnchors = new Dictionary<int, ChannelMergeSettings>();
        var mergedSources = new Dictionary<int, ChannelMergeSettings>();
        foreach (var merge in plan?.Merges ?? [])
        {
            mergeAnchors.TryAdd(merge.AnchorPid, merge);
            if (!merge.KeepOriginal)
                foreach (var pid in merge.SourcePids.Skip(1))
                    mergedSources.TryAdd(pid, merge);
        }
        var tracks = TsTracksInScope.ToArray();
        // 重建的音轨由重建设置决定输出编码，不按原编码判断封装能否保留。
        var rebuilt = dolbyE.Concat(plan?.Merges.SelectMany(merge => merge.SourcePids) ?? []).ToHashSet();
        // 多个节目时按节目分组；同一 PID 只列在它所属的第一个节目下。
        var grouped = tracks.GroupBy(track => track.Programs.Count > 0 ? track.Programs[0] : (int?)null)
            .OrderBy(group => group.Key is null).ThenBy(group => group.Key).ToArray();
        var choices = new List<RemuxExportTrackChoice>();
        foreach (var group in grouped)
        {
            var header = grouped.Length > 1 ? ProgramTitle(group.Key) : "";
            foreach (var track in group)
            {
                var strings = LocalizationManager.Instance;
                var tag = dolbyE.Contains(track.Pid) ? " · " + strings.String_Export_Tag_DolbyE
                    : mergeAnchors.TryGetValue(track.Pid, out var anchor)
                        ? " · " + string.Format(anchor.KeepOriginal ? strings.String_ChannelMerge_TrackTagAnchorKeep
                            : strings.String_ChannelMerge_TrackTagAnchor, string.Join(" + ", anchor.SourcePids.Select(pid => $"0x{pid:X4}")))
                        : mergedSources.TryGetValue(track.Pid, out var merged)
                            ? " · " + string.Format(strings.String_ChannelMerge_TrackTagSource, $"0x{merged.AnchorPid:X4}")
                            : "";
                var mergedAway = mergedSources.ContainsKey(track.Pid);
                choices.Add(new RemuxExportTrackChoice
                {
                    Index = track.Pid,
                    Description = track.Description + tag,
                    CanChange = track.Pid != video.VideoPid && !mergedAway,
                    GroupHeader = header,
                    IsSelected = track.Pid == video.VideoPid || mergedAway || !_excludedTsPids.Contains(track.Pid),
                    CopyContainers = track.Pid == video.VideoPid || rebuilt.Contains(track.Pid) ? null : track.CopyContainers,
                    AudioStreamIndex = track.Track.Type == AVMediaType.AVMEDIA_TYPE_AUDIO ? track.Track.Index : -1
                });
                header = "";
            }
        }
        var dialog = _dialogService.CreateViewModel<RemuxExportOptionsViewModel>();
        var processing = GetTsOutputProcessingNames(IsStandardTsSource);
        dialog.InitializeTs(video.ClipExtension, choices, UsesFrameAccurateCut, processing.Count == 0 ? ""
            : string.Format(LocalizationManager.Instance.String_TsTracks_ProcessingNotice, string.Join(" · ", processing)),
            TsRemuxContainers, TsExportContainer);
        dialog.EnableSilenceDetection(AnalyzeAudioTracks(video, VideoPath));
        await _dialogService.ShowDialogAsync(this, dialog);
        if (dialog.DialogResult != true || !ReferenceEquals(video, _videoInstance))
            return;
        var before = CurrentExcludedPids ?? [];
        var containerBefore = TsExportContainer;
        _tsExportContainer = dialog.TsExportContainer;
        // 范围之外（其他节目）的选择保持不变。
        var scope = tracks.Select(track => track.Pid).ToHashSet();
        _excludedTsPids.RemoveWhere(scope.Contains);
        _excludedTsPids.UnionWith(dialog.Tracks.Where(track => !track.IsWanted && !mergedSources.ContainsKey(track.Index))
            .Select(track => track.Index));
        if (containerBefore != TsExportContainer || !before.SequenceEqual(CurrentExcludedPids ?? []))
            InvalidateClipExports();
        NotifyTsTracksChanged();
    }

    private string ProgramTitle(int? program) => program is { } id
        ? PreviewPrograms.FirstOrDefault(option => option.Id == id)?.DisplayText ??
          string.Format(LocalizationManager.Instance.String_PreviewTrack_ProgramFallback, id)
        : LocalizationManager.Instance.String_PreviewTrack_AllStreams;
}
