using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.ViewModels.Editing;
using TSCutter.GUI.ViewModels.Editing.Export;

namespace TSCutter.GUI.ViewModels.Preview;

/// <summary>预览区所在的主窗口：提供片段与导出设置，并在预览状态变化后更新其余界面。</summary>
internal interface IPreviewHost : IEditorContext
{
    ExportSettingsViewModel ExportSettings { get; }
    ClipTaskBuilder ClipTasks { get; }
    ClipExportViewModel ClipExport { get; }

    /// <summary>光盘来源的标题信息，其他来源为 null。</summary>
    DiscTitleInfo? DiscTitle { get; }

    /// <summary>正在扫描片段终点在文件中的位置。</summary>
    bool IsResolvingClipEnd { get; }

    void CancelClipEndScan();

    /// <summary>设为当前编辑的片段。</summary>
    void SelectClip(PickedClip clip);

    /// <summary>视频、加载或解码状态有变化，各命令的可用性重新取值。</summary>
    void NotifyVideoCapabilityChanged();

    /// <summary>显示的画面有变化，标记命令的可用性重新取值。</summary>
    void NotifyMarkCommandsChanged();

    void NotifyPreviewTrackChoicesChanged();
    void NotifyHistoryChanged();
}
