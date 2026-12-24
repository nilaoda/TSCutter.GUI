using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.ViewModels;

/// <summary>主窗口的导出按钮与片段列表的勾选：导出所有勾选的片段，与当前编辑哪个片段无关。</summary>
public partial class MainWindowViewModel
{
    /// <summary>
    /// 导出按钮、“导出”菜单第一项与 Ctrl+S 执行的操作：编辑合并队列条目时应用草稿，删除模式下删除勾选的范围；
    /// 其他情况下只勾选一个片段时保存该片段，勾选多个时按 <see cref="OutputMode"/> 导出。
    /// </summary>
    public IRelayCommand ClipOutputCommand => IsEditingJoinerEntry ? ApplyJoinerEditCommand
        : IsRemoveMode ? ExportRemovingSelectedRangesCommand
        : SelectedClipCount <= 1 ? SaveIncludedClipCommand
        : OutputMode switch
        {
            ClipOutputMode.Separate => ExportAllCommand,
            ClipOutputMode.ByName => ExportByNameCommand,
            _ => MergeSelectedClipsCommand
        };

    public string ClipOutputText
    {
        get
        {
            var strings = LocalizationManager.Instance;
            var count = SelectedClipCount;
            if (IsEditingJoinerEntry)
                return strings.String_Joiner_ApplyEdit;
            // 列表中有多个片段而只勾选一个时写明编号，它不一定是当前编辑的片段。
            var number = count == 1 && Clips.Count > 1 ? Clips.First(clip => clip.IsSelected).DisplayNumber : 0;
            if (IsRemoveMode)
                return count == 0 ? strings.String_RemoveMode_Export
                    : number > 0 ? string.Format(strings.String_RemoveMode_ExportNumber, number)
                    : string.Format(strings.String_RemoveMode_ExportCount, count);
            if (count <= 1)
                return number > 0 ? string.Format(strings.String_SaveClipNumber, number) : strings.String_SaveClip;
            return string.Format(OutputMode switch
            {
                ClipOutputMode.Separate => strings.String_ClipOutput_Separate,
                ClipOutputMode.ByName => strings.String_ClipOutput_ByName,
                _ => strings.String_ClipOutput_Merge
            }, count);
        }
    }

    /// <summary>“导出”菜单第一项的文字，与导出按钮相同；应用草稿不打开其他窗口，不加省略号。</summary>
    public string ClipOutputMenuText => IsEditingJoinerEntry ? ClipOutputText
        : string.Format(LocalizationManager.Instance.String_Menu_ClipOutput, ClipOutputText);

    /// <summary>“导出”菜单中单独导出当前片段的文字，有当前片段时写明编号。</summary>
    public string ExportCurrentClipMenuText => string.Format(LocalizationManager.Instance.String_Menu_ExportCurrentClip,
        SelectedClip is { } clip ? $" #{clip.DisplayNumber}" : "");

    public string ClipOutputToolTip
    {
        get
        {
            var strings = LocalizationManager.Instance;
            var count = SelectedClipCount;
            if (IsEditingJoinerEntry)
                return strings.String_Joiner_ApplyEditTip;
            if (count == 0)
                return Clips.Count == 0 ? strings.String_SaveClipTip : strings.String_ClipOutput_NoneTip;
            if (IsRemoveMode)
                return string.Format(strings.String_RemoveMode_ExportTip, count);
            if (count == 1)
                return string.Format(strings.String_ClipOutput_SingleTip, Clips.First(clip => clip.IsSelected).DisplayName);
            return string.Format(OutputMode switch
            {
                ClipOutputMode.Separate => strings.String_ClipOutput_SeparateTip,
                ClipOutputMode.ByName => strings.String_ClipOutput_ByNameTip,
                _ => strings.String_MergeClips_ButtonTip
            }, count);
        }
    }

    /// <summary>勾选多个片段时的导出方式，下次启动时沿用。</summary>
    public ClipOutputMode OutputMode
    {
        get => _configService.CurrentConfig.ClipOutputMode;
        set
        {
            if (value != OutputMode)
            {
                _configService.CurrentConfig.ClipOutputMode = value;
                _configService.Save();
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsMergeOutput));
            OnPropertyChanged(nameof(IsSeparateOutput));
            OnPropertyChanged(nameof(IsByNameOutput));
            NotifyClipOutputChanged();
        }
    }

    // 菜单中的单选项只在选中时写入，取消选中由另一项的选中带来。
    public bool IsMergeOutput
    {
        get => !IsSeparateOutput && !IsByNameOutput;
        set { if (value) OutputMode = ClipOutputMode.Merge; }
    }

    public bool IsSeparateOutput
    {
        get => OutputMode == ClipOutputMode.Separate;
        set { if (value) OutputMode = ClipOutputMode.Separate; }
    }

    public bool IsByNameOutput
    {
        get => OutputMode == ClipOutputMode.ByName;
        set { if (value) OutputMode = ClipOutputMode.ByName; }
    }

    /// <summary>只勾选一个片段或删除模式下没有可选的导出方式。</summary>
    public bool CanChooseOutputMode => !IsEditingJoinerEntry && !IsRemoveMode && SelectedClipCount > 1;

    private void NotifyClipOutputChanged()
    {
        OnPropertyChanged(nameof(ClipOutputCommand));
        OnPropertyChanged(nameof(CanChooseOutputMode));
        NotifyClipOutputTextChanged();
        ExportOnlyClipCommand.NotifyCanExecuteChanged();
        ExportCurrentClipCommand.NotifyCanExecuteChanged();
        SelectAllClipsCommand.NotifyCanExecuteChanged();
        SelectNoClipsCommand.NotifyCanExecuteChanged();
        SaveIncludedClipCommand.NotifyCanExecuteChanged();
        MergeSelectedClipsCommand.NotifyCanExecuteChanged();
        ExportAllCommand.NotifyCanExecuteChanged();
        ExportByNameCommand.NotifyCanExecuteChanged();
        ExportRemovingSelectedRangesCommand.NotifyCanExecuteChanged();
        NotifyResultPreviewAvailability();
    }

    /// <summary>文字中带有片段编号，增删或移动片段后编号会变，也需刷新。</summary>
    private void NotifyClipOutputTextChanged()
    {
        OnPropertyChanged(nameof(ClipOutputText));
        OnPropertyChanged(nameof(ClipOutputMenuText));
        OnPropertyChanged(nameof(ClipOutputToolTip));
        OnPropertyChanged(nameof(ExportCurrentClipMenuText));
    }

    private bool CanSaveIncludedClip => !IsEditingJoinerEntry && !IsRemoveMode && CanEditVideo && SelectedClipCount == 1;

    /// <summary>保存唯一勾选的片段，它不一定是当前编辑的片段。</summary>
    [RelayCommand(CanExecute = nameof(CanSaveIncludedClip))]
    private Task SaveIncludedClipAsync() => SaveVideoAsync(Clips.First(clip => clip.IsSelected));

    /// <summary>片段能否单独保存；删除模式的片段是要删除的范围。</summary>
    public bool CanExportOnlyClip => !IsEditingJoinerEntry && !IsRemoveMode && CanEditVideo;

    private bool CanExportClip(PickedClip? clip) => CanExportOnlyClip;

    /// <summary>只保存指定的片段，不改变勾选。</summary>
    [RelayCommand(CanExecute = nameof(CanExportClip))]
    private async Task ExportOnlyClipAsync(PickedClip? clip)
    {
        if (clip is not null && CanExportOnlyClip && Clips.Contains(clip))
            await SaveVideoAsync(clip);
    }

    private bool CanExportCurrentClip => CanExportOnlyClip && HasSelectedClip;

    /// <summary>只保存当前编辑的片段，不论它是否勾选，也不改变勾选。</summary>
    [RelayCommand(CanExecute = nameof(CanExportCurrentClip))]
    private Task ExportCurrentClipAsync() => ExportOnlyClipAsync(SelectedClip);

    private bool CanSelectAllClips => !IsEditingJoinerEntry && Clips.Any(clip => !clip.IsSelected);

    private bool CanSelectNoClips => !IsEditingJoinerEntry && Clips.Any(clip => clip.IsSelected);

    /// <summary>勾选全部片段，不改变当前编辑的片段。</summary>
    [RelayCommand(CanExecute = nameof(CanSelectAllClips))]
    private void SelectAllClips() => SetAllClipsSelected(true);

    /// <summary>取消勾选全部片段，不改变当前编辑的片段。</summary>
    [RelayCommand(CanExecute = nameof(CanSelectNoClips))]
    private void SelectNoClips() => SetAllClipsSelected(false);

    private void SetAllClipsSelected(bool selected)
    {
        foreach (var clip in Clips)
            clip.IsSelected = selected;
        NotifyClipSelectionChanged();
    }
}
