using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.Preview;

namespace TSCutter.GUI.ViewModels.Editing;

/// <summary>主窗口各组成部分共用的编辑状态。实现者同时是各对话框的所属窗口。</summary>
internal interface IEditorContext : INotifyPropertyChanged
{
    VideoInstance? Video { get; }
    string VideoPath { get; }
    bool IsLoadingVideo { get; }
    double DurationMax { get; }
    bool CanEditVideo { get; }
    bool IsEditingJoinerEntry { get; }

    /// <summary>正在导入或导出剪辑点，期间不能修改片段和剪辑模式。</summary>
    bool IsTransferringClipPoints { get; }

    /// <summary>片段表示要从视频中删除的范围。</summary>
    bool IsRemoveMode { get; }

    ObservableCollection<PickedClip> Clips { get; }

    /// <summary>当前编辑的片段；是否参与导出由片段自身的勾选决定。</summary>
    PickedClip? SelectedClip { get; }

    IReadOnlyList<PreviewProgramOption> PreviewPrograms { get; }

    /// <summary>预览所在的节目；没有节目信息时为 null。</summary>
    int? PreviewProgramId { get; }

    /// <summary>勾选“仅导出当前节目”时要导出的节目，否则为 null。</summary>
    int? OutputProgramId { get; }

    /// <summary>正在试听的杜比 E 音轨的 PID。</summary>
    int? PreviewDolbyEPid { get; }

    /// <summary>工程内容有变化，更新“未保存”状态。</summary>
    void NotifyProjectChanged();

    /// <summary>片段的导出文件有变化，更新合计大小。</summary>
    void NotifyClipSizesChanged();
}
