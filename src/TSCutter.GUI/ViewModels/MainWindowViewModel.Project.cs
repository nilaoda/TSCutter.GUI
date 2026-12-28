using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Classic.CommonControls.Dialogs;
using TSCutter.Core.Discs;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Services.Discs;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels.Application;
using TSCutter.GUI.ViewModels.Editing;
using TSCutter.GUI.ViewModels.Editing.Export;
using TSCutter.GUI.ViewModels.Editing.Projects;
using TSCutter.GUI.Web;

namespace TSCutter.GUI.ViewModels;

// 工程与主窗口的衔接：采集当前的视频、片段与导出设置，打开工程时恢复它们。
public partial class MainWindowViewModel : IProjectWorkspace
{
    public ProjectViewModel Project { get; }
    public RecentItemsViewModel RecentItems { get; }

    // 未打开文件时在黑色预览区显示打开提示，打开或加载中隐藏。
    public bool ShowRecentStartPage => !HasCurrentFile && !Preview.IsLoading;

    JoinerQueue IProjectWorkspace.JoinerEntries => _joinerEntries;
    bool IProjectWorkspace.IsJoinerBusy => _joinerWindow is { IsBusy: true };
    IReadOnlyList<PickedClip> IProjectWorkspace.ProjectClips => _joinerEdit is { } draft ? draft.Clips : Clips;

    private void WatchProject()
    {
        Project.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ProjectViewModel.FilePath) or nameof(ProjectViewModel.IsRecovered))
                OnPropertyChanged(nameof(WindowTitle));
        };
        RecentItems.OpenRequested = item => item.Kind switch
        {
            RecentItemKind.Project => Project.OpenPathAsync(item.Path),
            RecentItemKind.Disc => OpenDiscAsync(item.Path, item),
            _ => OpenVideoPathAsync(item.Path)
        };
    }

    async Task<bool> IProjectWorkspace.DiscardJoinerEditAsync()
    {
        if (!await ConfirmDiscardJoinerEditAsync())
            return false;
        // 取消草稿后，等编辑命令在 finally 中解锁队列，再替换工程。
        var editing = _joinerWindow?.EditRangesCommand.ExecutionTask;
        CancelJoinerDraft();
        if (editing is not null)
            await editing;
        return true;
    }

    // 编辑合并队列条目时，界面只显示草稿。判断工程是否改动和生成恢复快照时，仍使用原片段列表及其模式。
    CutterProject IProjectWorkspace.CaptureProject(bool includeNavigation) => _joinerEdit is { } draft
        ? BuildProject(includeNavigation, draft.Clips, draft.Selected, draft.CutMode, draft.ListMode)
        : BuildProject(includeNavigation, Clips, SelectedClip, CutMode.Mode, ClipMode);

    private CutterProject BuildProject(bool includeNavigation, IList<PickedClip> clips, PickedClip? selected,
        ClipCutMode cutMode, ClipListMode listMode) => new()
    {
        // 旧版程序不认识换封装设置，会按来源格式写出，使用版本 8。
        // 含帧精确内容的工程使用新版本号，旧版程序不会把它们误当作关键帧片段。
        // 删除模式的片段表示要删除的范围，旧版程序会误当作保留片段，至少使用版本 6；含删除模式导出记录时同样如此。
        Version = Format.CaptureTsContainer() is not null || ExportQueue.Items.Any(item => item.TsExportContainer is not null) ? 8
            : listMode == ClipListMode.Remove || clips.Any(clip => clip.MergedOutput?.Removed == true) ? 6
            : cutMode == ClipCutMode.FrameAccurate || clips.Any(clip => clip.RequiresFrameAccurate) ||
              ExportQueue.Items.Any(item => item.FrameAccurate is not null) ? 5 : 4,
        CutMode = cutMode,
        ClipMode = listMode,
        Source = IsVideoInitialized ? new ProjectSource { Path = VideoPath, Disc = CaptureDisc() } : null,
        PreviewSelection = IsVideoInitialized ? Preview.StreamSelection : null,
        ExportCurrentProgramOnly = ExportCurrentProgramOnly,
        RemuxSettings = Format.Remux?.Snapshot(),
        AudioDelayMs = ExportSettings.AudioDelay.Milliseconds,
        AudioDelayEnabled = ExportSettings.AudioDelay.IsEnabled,
        DolbyE = ExportSettings.DolbyE.Capture(),
        ChannelMerge = ExportSettings.ChannelMerge.Capture(),
        ExcludedTsPids = Format.CaptureExcludedPids(),
        TsExportContainer = Format.CaptureTsContainer(),
        TsAudioLanguages = Format.CaptureAudioLanguages(),
        Clips = clips.Select(ProjectClipMapper.ToProject).ToList(),
        Queue = ExportQueue.Capture(),
        SelectedClipIndex = selected is null ? -1 : clips.IndexOf(selected),
        CurrentTime = includeNavigation ? Preview.CurrentTime : 0,
        TimelineZoomLevel = includeNavigation ? Preview.TimelineViewport.ZoomLevel : 0,
        TimelineViewStart = includeNavigation ? Preview.TimelineViewport.ViewStart : 0
    };

    private ProjectDisc? CaptureDisc() => _discInput is { } disc && Preview.Video is { } video
        ? ProjectDisc.From(disc, video.FirstKeyFrameSeconds, video.FirstFramePts) : null;

    async Task<bool> IProjectWorkspace.InstallProjectAsync(CutterProject project, string openFailed)
    {
        if (WebUiSession.Current is not null && CutterProjectFile.HasDiscSources(project))
        {
            await MainWindowMessages.ShowAsync(LocalizationManager.Instance.String_WebUi_DiscUnavailable,
                LocalizationManager.Instance.String_Error, MessageBoxIcon.Error);
            return false;
        }
        if (project.Source is not null)
        {
            VideoInstance? prepared = null;
            (DiscInput Input, DiscTitleInfo Title)? disc = null;
            Preview.IsLoading = true;
            NotifyVideoCapabilityChanged();
            try
            {
                if (project.Source.Disc is { } saved)
                {
                    disc = await FindDiscTitleAsync(project.Source.Path, saved);
                    // 导出任务与预览共用这次扫描得到的标题。
                    project.Source.Path = disc.Value.Input.SourcePath;
                    project.AttachDiscs(disc.Value.Input);
                }
                prepared = Preview.CreateVideo(project.Source.Path, project.PreviewSelection, disc?.Input,
                    preferHardware: _configService.CurrentConfig.PreferHardwareDecoding);
                await prepared.InitVideoAsync();
                if (project.Clips.Count > 0 && !prepared.CanClip)
                    throw new InvalidDataException("Clips require a supported TS, M2TS, MP4 or MKV source file.");
            }
            catch (OperationCanceledException)
            {
                prepared?.Dispose();
                return false;
            }
            catch (Exception exception)
            {
                prepared?.Dispose();
                await MainWindowMessages.ShowAsync(string.Format(openFailed, ProjectViewModel.FormatError(exception)),
                    LocalizationManager.Instance.String_Error, MessageBoxIcon.Error);
                return false;
            }
            finally
            {
                Preview.IsLoading = false;
                NotifyVideoCapabilityChanged();
            }
            _discInput = disc?.Input;
            _discTitleInfo = disc?.Title;
            VideoPath = project.Source.Path;
            if (!await LoadVideoAsync(prepared))
                return false;
        }
        else
        {
            await Preview.Scrub.CompleteAsync();
            Close();
            ClearVars();
        }

        await RestoreProjectAsync(project);
        return true;
    }

    /// <summary>重新扫描光盘，取得工程保存的标题及其章节。光盘内容已按指纹核对，正常情况下总能找到。</summary>
    private async Task<(DiscInput Input, DiscTitleInfo Title)> FindDiscTitleAsync(string path, ProjectDisc saved)
    {
        var scan = await ExportPreparation.RunAsync((_, token) => DiscScanService.ScanAsync(path, token),
            caption: LocalizationManager.Instance.String_Disc_Scanning);
        for (var index = 0; index < scan.Inputs.Length; index++)
        {
            var input = scan.Inputs[index];
            if (input.Kind == saved.Kind && input.TitleNumber == saved.Title && input.Angle == saved.Angle)
                return (input, scan.Titles[index]);
        }
        throw new InvalidDataException("The saved title was not found on the disc.");
    }

    internal async Task RestoreProjectAsync(CutterProject project)
    {
        ApplyExportCurrentProgramOnly(project.ExportCurrentProgramOnly);
        CutMode.Apply(project.CutMode);
        ClipMode = project.ClipMode;
        var currentSourceLength = project.Source is null ? 0
            : project.Source.Disc is not null ? project.Source.Length : new FileInfo(project.Source.Path).Length;
        foreach (var saved in project.Clips)
        {
            Clips.Add(ProjectClipMapper.FromProject(saved, project.Source!, currentSourceLength, Preview.DurationMax,
                Format.IsRemux, CutMode));
        }

        SelectedClip = project.SelectedClipIndex >= 0 ? Clips[project.SelectedClipIndex] : null;
        _clipSelectionAnchor = SelectedClip;
        NotifyClipSelectionChanged();

        Format.SetRemux(ExportQueueViewModel.WithAudioDelay(project.RemuxSettings?.Snapshot(),
            project.AudioDelayEnabled ? AudioDelay.Clamp(project.AudioDelayMs) : 0));
        ExportSettings.AudioDelay.Restore(AudioDelay.Clamp(project.AudioDelayMs), project.AudioDelayEnabled);
        ExportSettings.DolbyE.Restore(project.DolbyE);
        ExportSettings.ChannelMerge.Restore(project.ChannelMerge);
        Format.RestoreTracks(project.ExcludedTsPids, project.TsExportContainer, project.TsAudioLanguages);
        ExportQueue.Restore(project.Queue);

        if (IsVideoInitialized)
        {
            // The saved time is a navigation hint. Decode to a real keyframe before
            // the user edits a boundary, so byte offsets and PTS stay in sync.
            await Preview.SeekToTimeAndDrawFrameAsync(TimeSpan.FromSeconds(
                Math.Clamp(project.CurrentTime, 0, Preview.DurationMax)));
            Preview.TimelineViewport.SetZoomLevel(project.TimelineZoomLevel, Preview.CurrentTime);
            Preview.TimelineViewport.ViewStart = project.TimelineViewStart;
        }
        _joinerEntries.Restore(project.Joiner);
    }
}
