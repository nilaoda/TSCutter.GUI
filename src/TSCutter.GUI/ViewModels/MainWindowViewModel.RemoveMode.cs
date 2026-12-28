using System;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using TSCutter.GUI.Utils;
using TSCutter.GUI.Utils.Application;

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
        OnPropertyChanged(nameof(ClipRanges));
        OnPropertyChanged(nameof(KeyFrameStripRanges));
        OnPropertyChanged(nameof(SelectedClipsSummaryStr));
        OnPropertyChanged(nameof(SelectedClipEstimatedSizeStr));
        Project.NotifyChanged();
        NotifyRemoveModeCommands();
    }

    private void NotifyRemoveModeCommands()
    {
        ExportQueue.Refresh();
        AddToJoinerCommand.NotifyCanExecuteChanged();
        NotifyClipOutputChanged();
    }

    /// <summary>删除模式的选中汇总：删除的范围数与导出后保留的总时长。</summary>
    private string RemoveModeSummaryStr
    {
        get
        {
            var removed = Clips.Where(clip => clip.IsSelected).ToArray();
            if (removed.Length == 0 || Preview.Video is null)
                return string.Empty;
            var kept = ClipTasks.CreateKeptRanges(removed).Sum(range => (range.End?.Time ?? Preview.DurationMax) - range.Start.Time);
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
            if (Preview.Video is null)
                return string.Empty;
            if (IsProgramExportFiltered || Format.IsRemux || CutMode.UsesFrameAccurate && !CutMode.CanEstimateSize)
                return FilteredClipSizeStr;
            var kept = ClipTasks.CreateKeptRanges(removed);
            if (kept.Any(range => range.Start.Position < 0))
                return FilteredClipSizeStr;
            var length = removed[0].InFileInfo.Length;
            var bytes = kept.Sum(range => Math.Max(0, (range.End?.Position ?? length) - range.Start.Position));
            return LocalizationManager.Instance.String_SizePrefix + string.Format(
                Format.SizeIsUpperBound && !CutMode.UsesFrameAccurate
                    ? LocalizationManager.Instance.String_SizeUpperBound
                    : LocalizationManager.Instance.String_SizeApproximate, CommonUtil.FormatFileSize(bytes));
        }
    }
}
