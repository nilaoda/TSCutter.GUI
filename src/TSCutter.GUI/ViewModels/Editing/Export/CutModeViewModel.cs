using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using Classic.CommonControls.Dialogs;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.ViewModels.Editing.Export;

/// <summary>
/// 剪辑模式：关键帧剪辑（默认）与帧精确剪辑。模式影响选点和导出方式，随工程保存；导出任务创建时固定为快照。
/// </summary>
public sealed partial class CutModeViewModel : ObservableObject
{
    private readonly ExportSettingsViewModel export;
    private readonly IConfigurationService configService;
    private ClipCutMode? mode;

    internal CutModeViewModel(ExportSettingsViewModel export, IConfigurationService configService)
    {
        this.export = export;
        this.configService = configService;
    }

    /// <summary>实际使用的剪辑模式可能有变化，依赖它的状态需要更新。</summary>
    internal event Action? Changed;

    internal ClipCutMode Mode => mode ??= configService.CurrentConfig.ClipCutMode;

    private FrameAccurateSupport Support => export.Context.Video is { Inited: true } video
        ? video.FrameAccurateSupport : FrameAccurateSupport.Supported;

    /// <summary>未打开视频时保留偏好；当前素材不支持时禁用帧精确选项。</summary>
    public bool CanSelectFrameAccurate => !export.Context.IsLoadingVideo && Support == FrameAccurateSupport.Supported;

    /// <summary>当前素材实际使用帧精确剪辑。</summary>
    public bool UsesFrameAccurate => Mode == ClipCutMode.FrameAccurate && export.Context.Video is { Inited: true } &&
        Support == FrameAccurateSupport.Supported;

    public bool IsFrameAccurateMode
    {
        get => Mode == ClipCutMode.FrameAccurate && Support == FrameAccurateSupport.Supported;
        set
        {
            if (value != IsFrameAccurateMode)
                _ = ChangeAsync(value ? ClipCutMode.FrameAccurate : ClipCutMode.KeyFrame);
        }
    }

    public bool IsKeyFrameMode
    {
        get => !IsFrameAccurateMode;
        set => IsFrameAccurateMode = !value;
    }

    /// <summary>编辑合并队列条目、导入导出剪辑点或素材不支持智能剪辑时，禁用开关。</summary>
    private bool CanToggle => !export.Context.IsEditingJoinerEntry && !export.Context.IsTransferringClipPoints && !IsUnavailable;

    /// <summary>已开启智能剪辑但当前素材不支持：开关旁显示警告图标，说明原因并提示改用关键帧剪辑。</summary>
    public bool ShowsWarning => Mode == ClipCutMode.FrameAccurate && IsUnavailable;

    public string WarningToolTip => ShowsWarning
        ? UnavailableText + Environment.NewLine + LocalizationManager.Instance.String_CutMode_FallbackKeyFrame
        : "";

    /// <summary>
    /// 工具栏的帧精确开关：开启为帧精确剪辑，关闭为默认的关键帧剪辑。按钮被点击时已自行翻转，
    /// 无论切换成功还是被拦截，都通知界面按实际模式重新显示。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanToggle))]
    private async Task ToggleAsync()
    {
        var target = IsFrameAccurateMode ? ClipCutMode.KeyFrame : ClipCutMode.FrameAccurate;
        RestoreToggles();
        await ChangeAsync(target);
    }

    /// <summary>
    /// 帧精确开关的提示：开启时写明状态与智能剪辑的规则；关闭时说明当前的关键帧剪辑规则及开启后的效果，
    /// 不再附上开启状态的规则（否则与“已关闭”矛盾）。不可用时说明原因。
    /// </summary>
    public string ToolTip => IsUnavailable
        ? UnavailableText
        : IsFrameAccurateMode
            ? LocalizationManager.Instance.String_CutMode_FrameAccurateOn + Environment.NewLine
              + LocalizationManager.Instance.String_CutMode_FrameAccurateTip
              + (export.Context.Video is { Inited: true, UsesGradualRefresh: true }
                  ? Environment.NewLine + LocalizationManager.Instance.String_CutMode_GradualRefreshNote : "")
            : LocalizationManager.Instance.String_CutMode_FrameAccurateOff;

    // 开关在点击时已自行翻转；延后通知，让界面在点击处理结束后按实际模式恢复显示。
    private void RestoreToggles() => Dispatcher.UIThread.Post(() =>
    {
        OnPropertyChanged(nameof(IsKeyFrameMode));
        OnPropertyChanged(nameof(IsFrameAccurateMode));
    });

    public string UnavailableText => Support == FrameAccurateSupport.Supported ? ""
        : string.Format(LocalizationManager.Instance.String_CutMode_Unavailable, ExportErrorText.Format(Support));

    public bool IsUnavailable => Support != FrameAccurateSupport.Supported;

    /// <summary>
    /// 帧精确导出能否按源字节范围预估大小：单节目 TS 只在首尾重新编码，其余原样复制；
    /// 多节目 TS 只输出预览所在节目，MP4/MKV 等需要重新封装，都只能导出后确定。
    /// </summary>
    internal bool CanEstimateSize => export.Context.Video is { Inited: true, CanBinaryClip: true, ProgramCount: <= 1 };

    internal async Task ChangeAsync(ClipCutMode value)
    {
        if (export.Context.IsEditingJoinerEntry)
        {
            RestoreToggles();
            return;
        }
        if (value == ClipCutMode.FrameAccurate && !CanSelectFrameAccurate)
        {
            Refresh();
            RestoreToggles();
            // 当前素材不支持时，说明原因（加载过程中的点击直接忽略）。
            if (!export.Context.IsLoadingVideo && IsUnavailable)
                await MainWindowMessages.ShowAsync(UnavailableText, LocalizationManager.Instance.String_CutMode_FrameAccurate,
                    MessageBoxIcon.Information);
            return;
        }
        // 帧精确片段的起止点可能不是关键帧，也没有关键帧模式所需的字节边界，不能静默对齐。
        var blocked = export.Context.Clips.Where(clip => clip.RequiresFrameAccurate).ToArray();
        if (value == ClipCutMode.KeyFrame && blocked.Length > 0)
        {
            Refresh();
            RestoreToggles();
            await MainWindowMessages.ShowAsync(string.Format(LocalizationManager.Instance.String_CutMode_SwitchBlocked,
                    string.Join(", ", blocked.Select(clip => $"#{clip.DisplayNumber}"))),
                LocalizationManager.Instance.String_CutMode_KeyFrame, MessageBoxIcon.Warning);
            return;
        }
        mode = value;
        configService.CurrentConfig.ClipCutMode = value;
        configService.Save();
        // 片段边界不变，已导出文件仍有效；递增版本，避免切换前开始的导出把结果写回新模式。
        export.AdvanceRevision();
        Refresh();
    }

    internal void Apply(ClipCutMode value)
    {
        mode = value;
        Refresh();
    }

    internal void Refresh()
    {
        foreach (var clip in export.Context.Clips)
            clip.UsesFrameAccurateExport = UsesFrameAccurate;
        OnPropertyChanged(nameof(IsFrameAccurateMode));
        OnPropertyChanged(nameof(IsKeyFrameMode));
        OnPropertyChanged(nameof(UsesFrameAccurate));
        OnPropertyChanged(nameof(CanSelectFrameAccurate));
        OnPropertyChanged(nameof(UnavailableText));
        OnPropertyChanged(nameof(ToolTip));
        OnPropertyChanged(nameof(IsUnavailable));
        OnPropertyChanged(nameof(ShowsWarning));
        OnPropertyChanged(nameof(WarningToolTip));
        ToggleCommand.NotifyCanExecuteChanged();
        Changed?.Invoke();
        export.Context.NotifyProjectChanged();
    }

    /// <summary>
    /// 恢复用户保存的模式。旧视频即将释放，只更新开关，不触发 <see cref="Changed"/>；其余状态随加载或关闭完成后的通知更新。
    /// </summary>
    internal void RestorePreference()
    {
        mode = configService.CurrentConfig.ClipCutMode;
        OnPropertyChanged(nameof(IsFrameAccurateMode));
        OnPropertyChanged(nameof(IsKeyFrameMode));
    }

    internal void RefreshLocalizedText()
    {
        OnPropertyChanged(nameof(UnavailableText));
        OnPropertyChanged(nameof(ToolTip));
    }
}
