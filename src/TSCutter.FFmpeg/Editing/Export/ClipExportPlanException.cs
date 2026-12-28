using System;
using System.Collections.Generic;

namespace TSCutter.FFmpeg.Editing.Export;

/// <summary>剪辑或工程导出在写出前无法执行的原因；说明文字由调用方按 <see cref="ClipExportPlanException.Arguments"/> 给出。</summary>
internal enum ClipExportPlanError
{
    /// <summary>工程没有时间线（只有导出队列）。</summary>
    NoTimeline,

    /// <summary>工程没有任何片段。</summary>
    NoClips,

    /// <summary>工程中没有选中的片段。</summary>
    NoSelection,

    /// <summary>片段序号写法不对。参数：原文。</summary>
    InvalidClipNumbers,

    /// <summary>片段序号超出范围。参数：序号、片段数。</summary>
    ClipNotFound,

    /// <summary>没有这个名称的片段。参数：名称、已有名称（逗号分隔，没有任何名称时为空）。</summary>
    ClipNameNotFound,

    /// <summary>每个片段或每个名称各写一个文件只用于保留模式。</summary>
    FilesNeedKeepMode,

    /// <summary>输出格式与工程不符。参数：输出扩展名、可用的扩展名（逗号分隔）。</summary>
    ContainerMismatch,

    /// <summary>TS 输出处理不适用于该输出。参数：第一个不适用的 <see cref="TsOutputProcessing"/>、输出容器。</summary>
    OutputProcessingNotApplicable,

    /// <summary>要求写出 TS，但输出不是 TS 或 M2TS（或队列中没有写出 TS 的项目）。</summary>
    TsOutputRequired,

    /// <summary>删除模式去掉了全部内容。</summary>
    NothingLeft,

    /// <summary>旧工程中没有记录删除终点的位置，需要在桌面端重新标记终点。</summary>
    RemarkEnd,

    /// <summary>
    /// 重建的 PCM 音轨无法写入目标容器。参数：是否有合并输出为 PCM、是否有杜比 E 输出为 PCM、目标容器、来源 TS 格式。
    /// </summary>
    PcmContainer,

    /// <summary>文件没有视频轨。封面图片不算视频。</summary>
    NoVideo,

    /// <summary>所剪视频无法读取。参数：原因。</summary>
    VideoUnavailable,

    /// <summary>不能帧精确剪辑。参数：<see cref="FrameAccurateSupport"/>。</summary>
    FrameAccurateUnsupported,

    /// <summary>剪辑结果中有目标容器不能原样复制的轨道。参数：容器、轨道列表。</summary>
    UnsupportedTracks,

    /// <summary>导出队列是空的。</summary>
    QueueEmpty,

    /// <summary>没有队列项目适用这项 TS 输出处理。参数：<see cref="TsOutputProcessing"/>。</summary>
    QueueProcessingUnused,

    /// <summary>两个任务写到同一个文件。参数：路径。</summary>
    DuplicateOutput,

    /// <summary>剪辑不能写出这种格式。参数：输出扩展名。</summary>
    UnsupportedContainer,

    /// <summary>TS 或 M2TS 输出需要包长相同的 TS 来源。参数：来源的 TS 格式，来源不是 TS 时为空。</summary>
    TsOutputNeedsTsSource,

    /// <summary>剪辑点来自另一个文件（大小或内容不同）。</summary>
    PointsOtherSource,

    /// <summary>剪辑点保存时的时间轴起点或时间基与这个文件不同。</summary>
    PointsOtherTimeline,

    /// <summary>剪辑点按时间来源保存，没有可用的字节位置。</summary>
    PointsTimeBased,

    /// <summary>剪辑点保存的视频轨不在输入中（或不在所选节目中）。参数：PID（0x 开头的十六进制）。</summary>
    PointsTrackMissing,

    /// <summary>输入中没有这个节目，或节目没有列出任何轨道。参数：节目号。</summary>
    ProgramNotFound
}

/// <summary>剪辑或工程导出在写出前无法执行；由调用方把 <see cref="Code"/> 与 <see cref="Arguments"/> 转为说明。</summary>
internal sealed class ClipExportPlanException(ClipExportPlanError code, params object[] arguments)
    : Exception($"{code}: {string.Join(", ", arguments)}".TrimEnd(' ', ':'))
{
    public ClipExportPlanError Code { get; } = code;

    public IReadOnlyList<object> Arguments { get; } = arguments;
}
