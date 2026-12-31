using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.ViewModels.Editing;
using TSCutter.GUI.ViewModels.Editing.Export;

namespace TSCutter.GUI.ViewModels;

// 导出与主窗口的衔接：提供共用的编辑状态，导出设置或队列变化后更新预览、导航条、片段大小与工程命令。
public partial class MainWindowViewModel : IEditorContext
{
    internal ClipTaskBuilder ClipTasks { get; }

    public ExportSettingsViewModel ExportSettings { get; }
    public ClipExportViewModel ClipExport { get; }
    public ExportQueueViewModel ExportQueue { get; }
    public ClipTranscodeViewModel ClipTranscode { get; }
    public ExportPreparationViewModel ExportPreparation { get; }
    public ExportResultsViewModel ExportResults { get; }

    private CutModeViewModel CutMode => ExportSettings.CutMode;
    private ExportFormatViewModel Format => ExportSettings.Format;

    VideoInstance? IEditorContext.Video => Preview.Video;
    bool IEditorContext.IsLoadingVideo => Preview.IsLoading;
    double IEditorContext.DurationMax => Preview.DurationMax;
    bool IEditorContext.CanEditVideo => CanEditVideo;
    bool IEditorContext.IsTransferringClipPoints => clipPointTransferActive;
    int? IEditorContext.PreviewProgramId => Preview.StreamSelection?.ProgramId;
    int? IEditorContext.OutputProgramId => SelectedOutputProgramId;
    int? IEditorContext.PreviewDolbyEPid => Playback.SelectedAudioTrack is { DolbyEProgram: not null } track
        ? track.Selection.StreamId : null;
    void IEditorContext.NotifyProjectChanged() => Project.NotifyChanged();

    void IEditorContext.NotifyClipSizesChanged() => OnPropertyChanged(nameof(SelectedClipEstimatedSizeStr));

    private void WatchExports()
    {
        ExportSettings.AudioDelay.EffectiveChanged += Playback.ApplyAudioDelay;
        ExportSettings.ChannelMerge.PreviewChanged += Playback.UpdateChannelMergeTrack;
        Format.TracksChanged += () =>
        {
            SyncSizeUpperBound();
            OnPropertyChanged(nameof(ShowRawClipSizeEstimate));
        };
        CutMode.Changed += OnCutModeChanged;
        ClipExport.ModeChanged += ResultPreview.RefreshAvailability;
        ExportQueue.Changed += () =>
        {
            Project.RefreshCommands();
            Project.NotifyChanged();
        };
        ExportPreparation.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ExportPreparationViewModel.IsCheckingTimestamps))
                OnPropertyChanged(nameof(StatusInfoText));
        };
    }

    private void OnCutModeChanged()
    {
        Strip.RefreshCutMode();
        OnPropertyChanged(nameof(SelectedClipEstimatedSizeStr));
        Preview.PreviousFrameCommand.NotifyCanExecuteChanged();
        Preview.NextFrameCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// 关闭视频或打开其他视频时，恢复用户保存的剪辑模式、删除模式和“仅导出当前节目”；
    /// 工程中的这些选项只在工程打开期间生效。切换预览轨道仍属于同一工程，不恢复。
    /// </summary>
    private void ResetProjectPreferences()
    {
        var config = _configService.CurrentConfig;
        CutMode.RestorePreference();
        ClipMode = config.ClipListMode;
        ApplyExportCurrentProgramOnly(config.ExportCurrentProgramOnly);
    }

    private void SyncSizeUpperBound()
    {
        var upperBound = Format.SizeIsUpperBound;
        foreach (var clip in Clips)
            clip.SizeIsUpperBound = upperBound;
        ExportQueue.RefreshSizeUpperBound();
        OnPropertyChanged(nameof(SelectedClipEstimatedSizeStr));
    }
}
