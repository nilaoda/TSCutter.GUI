using System.Collections.Generic;
using System.Threading.Tasks;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.ViewModels.Editing.Export;

namespace TSCutter.GUI.ViewModels.Editing.Projects;

/// <summary>工程所描述的编辑内容：采集当前内容，或用工程中的内容替换。</summary>
internal interface IProjectWorkspace : IEditorContext
{
    bool IsVideoInitialized { get; }

    /// <summary>当前视频来自光盘，标题选择不能写入工程。</summary>
    bool IsDiscVideo { get; }

    ExportQueueViewModel ExportQueue { get; }
    JoinerQueue JoinerEntries { get; }

    /// <summary>拼接窗口正在导入或导出，期间不能替换合并队列。</summary>
    bool IsJoinerBusy { get; }

    /// <summary>工程中的片段；编辑合并队列条目时是暂存的原片段，不是界面上的草稿。</summary>
    IReadOnlyList<PickedClip> ProjectClips { get; }

    /// <summary>采集视频、片段、导出设置与导出队列，不含合并队列和缩略图。</summary>
    /// <param name="includeNavigation">是否记录当前时间与时间轴缩放；比较内容是否改动时不记录。</param>
    CutterProject CaptureProject(bool includeNavigation);

    /// <summary>打开工程中的视频并恢复全部内容；失败时提示用户并返回 false。</summary>
    Task<bool> InstallProjectAsync(CutterProject project, string openFailed);

    /// <summary>确认并放弃合并队列条目的编辑草稿；用户选择继续编辑时返回 false。</summary>
    Task<bool> DiscardJoinerEditAsync();
}
