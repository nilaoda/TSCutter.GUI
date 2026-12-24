using System.Threading.Tasks;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels.Editing.Export;
using TSCutter.GUI.ViewModels.Preview;

namespace TSCutter.GUI.ViewModels;

// 预览区与主窗口的衔接：提供片段和导出设置，画面变化后更新状态栏与标记命令。
public partial class MainWindowViewModel : IPreviewHost, IPickerOwner
{
    /// <summary>预览区的画面；播放、成片预览、导航条、字幕和节目带是它的组成部分。</summary>
    public VideoPreviewViewModel Preview { get; }

    public PlaybackViewModel Playback => Preview.Playback;
    public ResultPreviewViewModel ResultPreview => Preview.ResultPreview;
    public NavigationStripViewModel Strip => Preview.Strip;
    public SubtitlePreviewViewModel Subtitles => Preview.Subtitles;
    public TimelineSegmentsViewModel Segments => Preview.Segments;

    /// <summary>录像时长明显不对时的提示。</summary>
    public DurationNoticeViewModel DurationNotice { get; } = new();

    internal bool IsLoadingMedia => Preview.IsLoading;

    ClipTaskBuilder IPreviewHost.ClipTasks => ClipTasks;
    DiscTitleInfo? IPreviewHost.DiscTitle => _discTitleInfo;
    bool IPreviewHost.IsResolvingClipEnd => _isResolvingClipEnd;
    void IPreviewHost.CancelClipEndScan() => CancelClipEndScan();
    void IPreviewHost.SelectClip(PickedClip clip) => SelectClip(clip);
    void IPreviewHost.NotifyVideoCapabilityChanged() => NotifyVideoCapabilityChanged();
    void IPreviewHost.NotifyPreviewTrackChoicesChanged() => NotifyPreviewTrackChoicesChanged();
    void IPreviewHost.NotifyHistoryChanged() => NotifyHistoryChanged();

    void IPreviewHost.NotifyMarkCommandsChanged()
    {
        AddClipCommand.NotifyCanExecuteChanged();
        MarkClipStartCommand.NotifyCanExecuteChanged();
        MarkClipEndCommand.NotifyCanExecuteChanged();
        MarkClipStartShortcutCommand.NotifyCanExecuteChanged();
        MarkClipEndShortcutCommand.NotifyCanExecuteChanged();
    }

    public Task PrepareForPickerAsync() => Playback.ReleaseForPickerAsync();

    private void WatchPreview()
    {
        Preview.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(VideoPreviewViewModel.DecodeCost):
                    OnPropertyChanged(nameof(StatusInfoText));
                    break;
                case nameof(VideoPreviewViewModel.DurationMax):
                    AddClipCommand.NotifyCanExecuteChanged();
                    break;
                case nameof(VideoPreviewViewModel.DecodedBitmap):
                    SaveFrameClickCommand.NotifyCanExecuteChanged();
                    ShowMediaInfoClickCommand.NotifyCanExecuteChanged();
                    break;
            }
        };
        Playback.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PlaybackViewModel.HasAudioTracks))
                OnPropertyChanged(nameof(ShowPreviewTrackSelector));
        };
        Subtitles.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SubtitlePreviewViewModel.HasTracks))
                OnPropertyChanged(nameof(ShowPreviewTrackSelector));
        };
    }
}
