using System.Collections.Generic;
using System.IO;
using TSCutter.GUI.Services.Editing;

namespace TSCutter.GUI.Models.Editing;

/// <summary>一条撤销记录：片段列表、当前片段与选择锚点；整批操作还记录剪辑模式。</summary>
internal sealed record EditorStateSnapshot(
    IReadOnlyList<ClipStateSnapshot> Clips,
    long? SelectedClipId,
    long? SelectionAnchorId,
    long ExportSettingsRevision,
    ClipCutMode? CutMode = null,
    ClipListMode? ClipMode = null)
{
    /// <summary>整批操作移出列表的片段对象，保留到撤销或重做时连同缩略图恢复；记录被丢弃时释放。</summary>
    public List<PickedClip>? DetachedClips { get; set; }
}

/// <summary>撤销记录中一个片段的边界、名称和导出状态。</summary>
internal sealed record ClipStateSnapshot(
    long ClipId,
    string FilePath,
    double StartTime,
    long StartPts,
    long StartPosition,
    double EndTime,
    long EndPts,
    long EndPosition,
    bool IsSelected,
    bool HasStartThumbnail,
    bool HasEndThumbnail,
    string? OutputFilePath,
    MergedClipOutput? MergedOutput,
    ClipExportStatus ExportStatus,
    double ExportPercent,
    string Name,
    string Notes,
    string Color,
    bool RequiresFrameAccurate,
    long EndFramePosition,
    string? StartSignature,
    string? EndSignature,
    bool NeedsBoundaryReview)
{
    public static ClipStateSnapshot Create(PickedClip clip) => new(
        clip.ClipID,
        clip.InFileInfo.FullName,
        clip.StartTime,
        clip.StartPts,
        clip.StartPosition,
        clip.EndTime,
        clip.EndPts,
        clip.EndPosition,
        clip.IsSelected,
        clip.HasStartThumbnail,
        clip.HasEndThumbnail,
        clip.OutputFileInfo?.FullName,
        clip.MergedOutput,
        clip.ExportStatus,
        clip.ExportPercent,
        clip.Name,
        clip.Notes,
        clip.Color,
        clip.RequiresFrameAccurate,
        clip.EndFramePosition,
        clip.StartSignature,
        clip.EndSignature,
        clip.NeedsBoundaryReview);

    /// <summary>把记录的内容写回片段；缩略图对应的画面有变化时从撤销记录中取回。</summary>
    public void ApplyTo(PickedClip clip, EditorHistory history)
    {
        var startChanged = clip.StartTime != StartTime
                           || clip.StartPts != StartPts
                           || clip.StartPosition != StartPosition
                           || clip.StartSignature != StartSignature;
        var endChanged = clip.EndTime != EndTime
                         || clip.EndPts != EndPts
                         || clip.EndPosition != EndPosition
                         || clip.EndFramePosition != EndFramePosition
                         || clip.EndSignature != EndSignature;

        clip.Name = Name;
        clip.Notes = Notes;
        clip.Color = Color;
        clip.StartTime = StartTime;
        clip.StartPts = StartPts;
        clip.StartPosition = StartPosition;
        clip.EndTime = EndTime;
        clip.EndPts = EndPts;
        clip.EndPosition = EndPosition;
        clip.EndFramePosition = EndFramePosition;
        clip.StartSignature = StartSignature;
        clip.EndSignature = EndSignature;
        clip.NeedsBoundaryReview = NeedsBoundaryReview;
        clip.MergedOutput = MergedOutput;
        clip.OutputFileInfo = OutputFilePath is null ? null : new FileInfo(OutputFilePath);
        clip.ExportStatus = ExportStatus;
        clip.ExportPercent = ExportPercent;
        clip.RequiresFrameAccurate = RequiresFrameAccurate;

        if (startChanged || clip.HasStartThumbnail != HasStartThumbnail)
        {
            clip.ReplaceStartThumbnail(null);
            if (HasStartThumbnail)
                clip.ReplaceStartThumbnail(history.GetThumbnail(this, isStart: true));
        }
        if (endChanged || clip.HasEndThumbnail != HasEndThumbnail)
        {
            clip.ReplaceEndThumbnail(null);
            if (HasEndThumbnail)
                clip.ReplaceEndThumbnail(history.GetThumbnail(this, isStart: false));
        }
    }
}
