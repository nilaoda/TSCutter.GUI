using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FFmpeg.AutoGen.Abstractions;
using HanumanInstitute.MvvmDialogs;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.ViewModels.Editing.Export;

/// <summary>
/// 导出的封装与轨道选择：默认保持来源格式。TS 来源也可以换成其他封装，轨道按 PID 记录取消勾选的轨道，默认全部保留（输出与原来相同）；
/// 其他来源使用封装导出设置。选择随工程、导出任务和拼接条目保存，打开另一个文件时恢复默认；修改后把已导出的片段标为待导出。
/// 预览视频所在的轨道始终输出。
/// </summary>
public sealed partial class ExportFormatViewModel : ObservableObject
{
    private readonly ExportSettingsViewModel export;
    private readonly IDialogService dialogs;
    // 其他来源的封装设置；首次使用时按视频的默认轨道创建。
    private RemuxExportSettings? remux;
    // TS 来源中取消勾选的轨道。
    private HashSet<int> uncheckedPids = [];
    // TS 来源中指定了语言的音轨。
    private Dictionary<int, string> tsLanguages = [];
    // TS 换成的封装；保持来源格式时为 null，来源是 TP、TRP 而输出 .ts 文件时为 ts。与轨道选择一样随文件恢复默认。
    private string? tsContainer;
    // 当前轨道选择所属的文件；切换预览轨道会重新打开同一文件，此时保留选择。
    private string? tracksSourcePath;

    internal ExportFormatViewModel(ExportSettingsViewModel export, IDialogService dialogs)
    {
        this.export = export;
        this.dialogs = dialogs;
    }

    /// <summary>TS 的封装、轨道或导出范围可能有变化，依赖它们的大小估计需要更新。</summary>
    internal event Action? TracksChanged;

    /// <summary>当前视频按封装导出，不是 TS 原包。</summary>
    public bool IsRemux => export.Context.Video is { Inited: true, CanRemuxClip: true };

    /// <summary>当前的封装导出设置；TS 来源为 null。</summary>
    internal RemuxExportSettings? Remux => IsRemux
        ? remux ??= export.CreateRemuxSettings(export.Context.Video!) : null;

    private IReadOnlyList<TsExportTrack> TsTracks => export.Context.Video?.TsExportTracks ?? [];

    /// <summary>当前文件按 TS 原包导出（不是重封装），可以选择输出的轨道。</summary>
    public bool IsTsTrackExport => export.Context.Video is { Inited: true, CanRemuxClip: false, CanBinaryClip: true } &&
                                   TsTracks.Count > 0;

    /// <summary>预览视频不转码即可换成的封装。</summary>
    private IReadOnlyList<string> TsRemuxContainers => TsTracks
        .FirstOrDefault(track => track.Pid == export.Context.Video!.VideoPid)?.CopyContainers ?? [];

    /// <summary>当前 TS 导出换成的封装；保持来源格式、来源不是 TS 或所选封装放不下预览视频时为 null。</summary>
    internal string? TsContainer => IsTsTrackExport && !export.Context.IsEditingJoinerEntry && tsContainer is { } container &&
                                         TsRemuxContainers.Contains(container) ? container : null;

    /// <summary>来源格式的扩展名；TP、TRP 与 TS 内容相同，默认保持来源的扩展名。</summary>
    private string SourceExtension => RemuxContainers.FileExtension(export.Context.Video?.ClipExtension ?? "ts", export.Context.VideoPath);

    /// <summary>来源是 TP、TRP，选择输出 .ts 文件；内容与保持来源格式相同。</summary>
    private bool UsesTsExtension => IsTsTrackExport && !export.Context.IsEditingJoinerEntry && tsContainer == "ts" &&
                                    SourceExtension is "tp" or "trp";

    /// <summary>“导出设置”入口：选择封装与轨道。</summary>
    public bool IsAvailable => !export.Context.IsEditingJoinerEntry && (IsRemux || IsTsTrackExport);

    /// <summary>导出范围内的轨道：勾选“仅导出当前节目”时只有该节目的轨道。</summary>
    private IEnumerable<TsExportTrack> TracksInScope => export.Context.OutputProgramId is { } program
        ? TsTracks.Where(track => track.Programs.Contains(program))
        : TsTracks;

    /// <summary>导出任务使用的快照：范围内不输出的 PID（不含预览视频），包括所选封装无法保留的轨道；全部保留时为 null。</summary>
    internal IReadOnlyList<int>? ExcludedPids => ExcludedPidsInScope(TsContainer);

    /// <summary>用户取消勾选的 PID，不含因封装无法保留而排除的轨道。</summary>
    internal IReadOnlyList<int>? UncheckedPids => ExcludedPidsInScope(null);

    private IReadOnlyList<int>? ExcludedPidsInScope(string? container)
    {
        if (!IsTsTrackExport)
            return null;
        var videoPid = export.Context.Video!.VideoPid;
        var tracks = TracksInScope.Where(track => track.Pid != videoPid).ToArray();
        IReadOnlyList<int> unsupported = container is null ? []
            : ClipCutPlanning.UnsupportedPids(tracks.Select(track => (track.Pid, track.CopyContainers.Contains(container))),
                export.AudioRebuild);
        var excluded = tracks.Select(track => track.Pid)
            .Where(pid => uncheckedPids.Contains(pid) || unsupported.Contains(pid)).ToArray();
        return excluded.Length > 0 ? excluded : null;
    }

    /// <summary>
    /// 导出任务使用的快照：TS 来源中指定了语言的轨道（PID），只含范围内会输出、且没有由新音轨取代的轨道；都保持来源的语言时为 null。
    /// 其他来源的语言在封装设置中。
    /// </summary>
    internal IReadOnlyDictionary<int, string>? AudioLanguages
    {
        get
        {
            if (!IsTsTrackExport || tsLanguages.Count == 0)
                return null;
            var unavailable = (ExcludedPids ?? []).Concat(export.AudioRebuild?.ReplacedPids ?? []).ToHashSet();
            return AudioTrackLanguages.Snapshot(TracksInScope.Select(track => track.Pid)
                .Where(pid => tsLanguages.ContainsKey(pid) && !unavailable.Contains(pid))
                .ToDictionary(pid => pid, pid => tsLanguages[pid]));
        }
    }

    public bool HasTrackSelection => ExcludedPids is not null;
    /// <summary>换了封装、排除了轨道或指定了轨道语言，按钮上显示圆点。</summary>
    public bool HasCustomTs => HasTrackSelection || TsContainer is not null || UsesTsExtension || AudioLanguages is not null;

    internal static TsOutputProcessing ConfiguredProcessing => OutputWindowViewModel.ResolveOutputProcessing();

    internal bool IsStandardTs => export.Context.Video is { Disc: null } video &&
                                       video.PacketLayout.PacketSize == TsUtil.TsPacketSize;

    /// <summary>按输出格式列出启用的处理，顺序与导出记录一致。</summary>
    private static IReadOnlyList<string> GetTsOutputProcessingNames(bool standardTs)
    {
        var strings = LocalizationManager.Instance;
        var processing = ConfiguredProcessing;
        var names = new List<string>();
        if (processing.HasFlag(TsOutputProcessing.ZeroStartTime))
            names.Add(strings.String_Export_Tag_StartTimeZeroed);
        if (processing.HasFlag(TsOutputProcessing.RemoveNullPackets))
            names.Add(strings.String_Export_Tag_NullPacketsRemoved);
        if (standardTs && processing.HasFlag(TsOutputProcessing.RemoveStuffingPackets))
            names.Add(strings.String_Export_Tag_StuffingPacketsRemoved);
        return names;
    }

    public string TrackSummary
    {
        get
        {
            var total = TracksInScope.Count();
            var excluded = ExcludedPids?.Count ?? 0;
            string[] languages = AudioLanguages is { Count: var changed }
                ? [string.Format(LocalizationManager.Instance.String_TsTracks_SummaryLanguages, changed)] : [];
            if (TsContainer is { } container)
                return string.Join(" · ", languages.Prepend(string.Format(LocalizationManager.Instance.String_TsTracks_SummaryRemux,
                    container.ToUpperInvariant(), total - excluded, total)));
            var summary = excluded == 0
                ? string.Format(LocalizationManager.Instance.String_TsTracks_SummaryAll, total)
                : string.Format(LocalizationManager.Instance.String_TsTracks_Summary, total - excluded, total);
            string[] extension = UsesTsExtension ? ["TS"] : [];
            return string.Join(" · ", [.. extension, summary, .. languages, .. GetTsOutputProcessingNames(IsStandardTs)]);
        }
    }

    /// <summary>打开文件后：换了文件时恢复为全部保留，重新打开同一文件（切换预览轨道）时保留选择。</summary>
    internal void ResetTracks()
    {
        var path = IsTsTrackExport ? export.Context.VideoPath : null;
        var cleared = path != tracksSourcePath && (uncheckedPids.Count > 0 || tsLanguages.Count > 0 || tsContainer is not null);
        if (path != tracksSourcePath)
        {
            uncheckedPids = [];
            tsLanguages = [];
            tsContainer = null;
        }
        tracksSourcePath = path;
        // 选择没有变化时不通知工程变更，避免每次刷新预览音轨都重新序列化工程。
        NotifyTracksChanged(cleared);
    }

    /// <summary>从工程恢复：只恢复当前文件中仍存在的轨道。</summary>
    internal void RestoreTracks(IEnumerable<int>? saved, string? container,
        IReadOnlyDictionary<int, string>? languages = null)
    {
        var pids = TsTracks.Select(track => track.Pid).ToHashSet();
        uncheckedPids = (saved ?? []).Where(pids.Contains).ToHashSet();
        tsLanguages = languages?.Where(entry => pids.Contains(entry.Key)).ToDictionary() ?? [];
        tsContainer = container;
        tracksSourcePath = IsTsTrackExport ? export.Context.VideoPath : null;
        NotifyTracksChanged();
    }

    internal List<int>? CaptureExcludedPids() => IsTsTrackExport && uncheckedPids.Count > 0
        ? uncheckedPids.Order().ToList()
        : null;

    internal Dictionary<int, string>? CaptureAudioLanguages() => IsTsTrackExport ? AudioTrackLanguages.Snapshot(tsLanguages) : null;

    internal string? CaptureTsContainer() => IsTsTrackExport ? tsContainer : null;

    /// <summary>按字节剪辑且启用删包或换封装时，导出前显示大小上限（MP4、MKV 的封装开销小于 TS）。</summary>
    internal bool SizeIsUpperBound => IsTsTrackExport &&
        (TsContainer is not null || RemovesTsPackets(ConfiguredProcessing, IsStandardTs));

    private static bool RemovesTsPackets(TsOutputProcessing processing, bool standardTs) =>
        processing.HasFlag(TsOutputProcessing.RemoveNullPackets) ||
        standardTs && processing.HasFlag(TsOutputProcessing.RemoveStuffingPackets);

    internal void NotifyTracksChanged(bool selectionChanged = true)
    {
        OnPropertyChanged(nameof(IsTsTrackExport));
        OnPropertyChanged(nameof(IsAvailable));
        OnPropertyChanged(nameof(HasTrackSelection));
        OnPropertyChanged(nameof(HasCustomTs));
        OnPropertyChanged(nameof(TrackSummary));
        ConfigureCommand.NotifyCanExecuteChanged();
        TracksChanged?.Invoke();
        if (selectionChanged)
            export.Context.NotifyProjectChanged();
    }

    private async Task ConfigureTsAsync()
    {
        var video = export.Context.Video!;
        var plan = export.AudioRebuild;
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
        var tracks = TracksInScope.ToArray();
        // 重建的音轨由重建设置决定输出编码，不按原编码判断封装能否保留。
        var rebuilt = dolbyE.Concat(plan?.Merges.SelectMany(merge => merge.SourcePids) ?? []).ToHashSet();
        // 多个节目时按节目分组；同一 PID 只列在它所属的第一个节目下。
        var grouped = tracks.GroupBy(track => track.Programs.Count > 0 ? track.Programs[0] : (int?)null)
            .OrderBy(group => group.Key is null).ThenBy(group => group.Key).ToArray();
        var replaced = plan?.ReplacedPids ?? [];
        var languages = KnownLanguages(tracks.Select(track => track.Track), tsLanguages.Values);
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
                var choice = new RemuxExportTrackChoice
                {
                    Index = track.Pid,
                    Description = track.Description + tag,
                    CanChange = track.Pid != video.VideoPid && !mergedAway,
                    GroupHeader = header,
                    IsSelected = track.Pid == video.VideoPid || mergedAway || !uncheckedPids.Contains(track.Pid),
                    CopyContainers = track.Pid == video.VideoPid || rebuilt.Contains(track.Pid) ? null : track.CopyContainers,
                    AudioStreamIndex = track.Track.Type == AVMediaType.AVMEDIA_TYPE_AUDIO ? track.Track.Index : -1
                };
                // 由新音轨取代的来源，语言在杜比 E 或多轨合并的设置中。
                if (track.Track.CanSetLanguage && !replaced.Contains(track.Pid))
                    choice.EnableLanguage(languages, tsLanguages.GetValueOrDefault(track.Pid));
                choices.Add(choice);
                header = "";
            }
        }
        var dialog = dialogs.CreateViewModel<RemuxExportOptionsViewModel>();
        var processing = GetTsOutputProcessingNames(IsStandardTs);
        dialog.InitializeTs(SourceExtension, choices, export.CutMode.UsesFrameAccurate, processing.Count == 0 ? ""
            : string.Format(LocalizationManager.Instance.String_TsTracks_ProcessingNotice, string.Join(" · ", processing)),
            TsRemuxContainers, UsesTsExtension ? "ts" : TsContainer);
        dialog.EnableSilenceDetection(AnalyzeAudioTracks(video, export.Context.VideoPath));
        await dialogs.ShowDialogAsync(export.Context, dialog);
        if (dialog.DialogResult != true || !ReferenceEquals(video, export.Context.Video))
            return;
        var before = ExcludedPids ?? [];
        var extensionBefore = Extension;
        var languagesBefore = AudioLanguages;
        tsContainer = dialog.IsSourceFormat ? null : dialog.Container;
        // 范围之外（其他节目）的选择保持不变。
        var scope = tracks.Select(track => track.Pid).ToHashSet();
        uncheckedPids.RemoveWhere(scope.Contains);
        uncheckedPids.UnionWith(dialog.Tracks.Where(track => !track.IsWanted && !mergedSources.ContainsKey(track.Index))
            .Select(track => track.Index));
        foreach (var track in dialog.Tracks.Where(track => track.HasLanguage))
            tsLanguages.Remove(track.Index);
        foreach (var (pid, language) in dialog.SelectedLanguages())
            tsLanguages[pid] = language;
        if (extensionBefore != Extension || !before.SequenceEqual(ExcludedPids ?? []) ||
            !SameLanguages(languagesBefore, AudioLanguages))
            export.Invalidate();
        NotifyTracksChanged();
    }

    /// <summary>语言框中可直接选用的语言：来源各轨道的，以及已经指定的。</summary>
    private static string[] KnownLanguages(IEnumerable<RemuxExportTrack> tracks, IEnumerable<string> chosen) =>
        tracks.Select(track => track.Language).Where(AudioTrackLanguages.IsCode).Concat(chosen).Distinct().ToArray();

    private static bool SameLanguages(IReadOnlyDictionary<int, string>? first, IReadOnlyDictionary<int, string>? second) =>
        (AudioTrackLanguages.Snapshot(first) ?? []).SequenceEqual(AudioTrackLanguages.Snapshot(second) ?? []);

    private string ProgramTitle(int? program) => program is { } id
        ? export.Context.PreviewPrograms.FirstOrDefault(option => option.Id == id)?.DisplayText ??
          string.Format(LocalizationManager.Instance.String_PreviewTrack_ProgramFallback, id)
        : LocalizationManager.Instance.String_PreviewTrack_AllStreams;

    internal string FileFilterName => Remux?.Container is "vob" or "m2ts"
        ? LocalizationManager.Instance.String_Disc_ExportFiles
        : (Remux?.Container ?? TsContainer) is { } container
            ? string.Format(LocalizationManager.Instance.String_RemuxExport_Files, container.ToUpperInvariant())
            : LocalizationManager.Instance.String_TsFiles;

    private bool CanConfigure => export.Context.CanEditVideo && !export.Context.IsEditingJoinerEntry && (IsRemux || IsTsTrackExport);

    [RelayCommand(CanExecute = nameof(CanConfigure))]
    private async Task ConfigureAsync()
    {
        // TS 来源按 PID 选择轨道，默认保持来源格式。
        if (!IsRemux)
        {
            await ConfigureTsAsync();
            return;
        }
        var video = export.Context.Video;
        var settings = Remux!.Snapshot();
        var dialog = dialogs.CreateViewModel<RemuxExportOptionsViewModel>();
        // 光盘只写 M2TS，文件只写普通 TS。
        var processing = GetTsOutputProcessingNames(standardTs: settings.Disc is null);
        var tracks = video!.ExportTracks.Where(track => !track.IsVideoTimecode).ToArray();
        var languages = KnownLanguages(tracks, settings.AudioLanguages?.Values ?? Enumerable.Empty<string>());
        dialog.Initialize(settings, tracks.Select(track =>
        {
            var choice = new RemuxExportTrackChoice
            {
                Index = track.Index, Description = track.Description,
                CanChange = track.Index != settings.ReferenceVideoIndex,
                UsesSubtitleSeek = track.UsesSubtitleSeek,
                IsDiscSubtitle = settings.Disc is not null && track.Type == AVMediaType.AVMEDIA_TYPE_SUBTITLE,
                IsSelected = settings.StreamIndices.Contains(track.Index),
                CopyContainers = track.CopyContainers,
                AudioStreamIndex = track.Type == AVMediaType.AVMEDIA_TYPE_AUDIO ? track.Index : -1
            };
            if (track.CanSetLanguage)
                choice.EnableLanguage(languages, settings.AudioLanguages?.GetValueOrDefault(track.Index));
            return choice;
        }), video.ClipExtension, video.ClipExtensionMatchesSource, processing.Count == 0 ? ""
            : string.Format(LocalizationManager.Instance.String_RemuxExport_ProcessingNotice, string.Join(" · ", processing)));
        dialog.EnableSilenceDetection(AnalyzeAudioTracks(video, export.Context.VideoPath));
        await dialogs.ShowDialogAsync(export.Context, dialog);
        if (dialog.DialogResult != true || !ReferenceEquals(video, export.Context.Video)) return;
        var updated = dialog.Apply(settings);
        if (updated.Container != settings.Container || updated.FastSubtitleSeek != settings.FastSubtitleSeek ||
            !updated.StreamIndices.SequenceEqual(settings.StreamIndices) ||
            !SameLanguages(updated.AudioLanguages, settings.AudioLanguages))
            export.Invalidate();
        remux = updated;
        export.Context.NotifyProjectChanged();
    }

    /// <summary>静音检测：与预览相同地打开当前视频（文件或光盘），在后台抽样解码所选音轨。</summary>
    private static Func<IReadOnlyCollection<int>, IProgress<double>, CancellationToken, Task<IReadOnlyList<AudioTrackLevel>>>
        AnalyzeAudioTracks(VideoInstance video, string path) => (indices, progress, token) => Task.Run(() =>
            SilentTrackDetector.Analyze(path, video.Disc, video.TsSyncOffset, indices, progress, token), token);

    /// <summary>输出文件的扩展名，不含点。</summary>
    internal string Extension => Remux?.Container ?? TsContainer ?? (UsesTsExtension ? "ts" : SourceExtension);

    /// <summary>更换视频后恢复默认的封装设置，或采用工程中保存的设置。</summary>
    internal void SetRemux(RemuxExportSettings? settings) => remux = settings;

    // 封装导出的设置随工程与导出任务快照保存，延迟随设置一起带入任务。
    internal void ApplyAudioDelay(int milliseconds)
    {
        if (remux is not null)
            remux.AudioDelayMs = milliseconds;
    }

    internal static bool IsUpperBound(ExportQueueItem item, TsOutputProcessing processing) =>
        item.TsExportContainer is not null || item.IsTsSource && RemovesTsPackets(processing, item.IsStandardTsSource);

    internal void Refresh()
    {
        ConfigureCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsRemux));
        OnPropertyChanged(nameof(IsTsTrackExport));
        OnPropertyChanged(nameof(IsAvailable));
    }

    /// <summary>导出范围随“仅导出当前节目”与所选节目变化，轨道摘要随之更新。</summary>
    internal void RefreshScope()
    {
        OnPropertyChanged(nameof(HasTrackSelection));
        OnPropertyChanged(nameof(HasCustomTs));
        OnPropertyChanged(nameof(TrackSummary));
    }

    internal void RefreshLocalizedText() => OnPropertyChanged(nameof(TrackSummary));
}
