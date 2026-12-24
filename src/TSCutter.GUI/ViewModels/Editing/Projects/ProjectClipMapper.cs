using System.IO;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Utils.Media;
using TSCutter.GUI.ViewModels.Editing.Export;

namespace TSCutter.GUI.ViewModels.Editing.Projects;

/// <summary>编辑器片段与工程文件中片段的互相转换。</summary>
internal static class ProjectClipMapper
{
    /// <summary>转换为工程中的片段，不含缩略图。</summary>
    public static ProjectClip ToProject(PickedClip clip) => new()
    {
        Name = clip.Name, Notes = clip.Notes, Color = clip.Color,
        StartTime = clip.StartTime,
        EndTime = clip.EndTime,
        StartPts = clip.StartPts,
        EndPts = clip.EndPts,
        StartPosition = clip.StartPosition,
        EndPosition = clip.EndPosition,
        EndFramePosition = clip.EndFramePosition,
        StartSignature = clip.StartSignature,
        EndSignature = clip.EndSignature,
        IsSelected = clip.IsSelected,
        FrameAccurate = clip.RequiresFrameAccurate,
        NeedsBoundaryReview = clip.NeedsBoundaryReview,
        OutputFilePath = clip.OutputFileInfo?.FullName,
        MergedOutput = clip.MergedOutput,
        WasExported = clip.ExportStatus == ClipExportStatus.Done &&
                      clip.OutputFileInfo?.Exists == true
    };

    /// <summary>还原工程中的片段；导出文件不存在或源文件已变长时，不保留导出结果。</summary>
    public static PickedClip FromProject(ProjectClip saved, ProjectSource source, long currentSourceLength, double duration,
        bool requiresRemux, CutModeViewModel cutMode)
    {
        var outputIsCurrent = CutterProjectService.IsSavedExportCurrent(saved, source.Length, currentSourceLength)
            && saved.OutputFilePath is not null && File.Exists(saved.OutputFilePath);
        var clip = new PickedClip
        {
            InFileInfo = new FileInfo(source.Path),
            RequiresRemux = requiresRemux,
            RequiresFrameAccurate = saved.FrameAccurate,
            UsesFrameAccurateExport = cutMode.UsesFrameAccurate,
            CanEstimateFrameAccurateSize = cutMode.CanEstimateSize,
            Name = saved.Name, Notes = saved.Notes, Color = saved.Color,
            StartTime = saved.StartTime,
            EndTime = saved.EndPosition < 0 ? duration : saved.EndTime,
            StartPts = saved.StartPts,
            EndPts = saved.EndPts,
            StartPosition = saved.StartPosition,
            EndPosition = saved.EndPosition,
            EndFramePosition = saved.EndFramePosition,
            StartSignature = saved.StartSignature,
            EndSignature = saved.EndSignature,
            NeedsBoundaryReview = saved.NeedsBoundaryReview,
            IsSelected = saved.IsSelected,
            MergedOutput = outputIsCurrent ? saved.MergedOutput : null,
            OutputFileInfo = outputIsCurrent ? new FileInfo(saved.OutputFilePath!) : null,
            ExportStatus = outputIsCurrent ? ClipExportStatus.Done : ClipExportStatus.Pending
        };
        clip.ReplaceStartThumbnail(ProjectThumbnail.Decode(saved.StartThumbnailJpeg));
        clip.ReplaceEndThumbnail(ProjectThumbnail.Decode(saved.EndThumbnailJpeg));
        return clip;
    }
}
