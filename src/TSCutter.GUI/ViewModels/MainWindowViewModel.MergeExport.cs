using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Classic.CommonControls.Dialogs;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.FileSystem;
using HanumanInstitute.MvvmDialogs.FrameworkDialogs;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Models.TransportStream.Processing;
using TSCutter.GUI.Services.Editing;
using TSCutter.GUI.Utils;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels.Editing;

namespace TSCutter.GUI.ViewModels;

public partial class MainWindowViewModel
{
    // 固定本次任务的边界和设置，后续检查、选择路径及导出均使用同一份快照。
    private sealed record MergeExportSnapshot(
        PickedClip[] Clips, VideoInstance Video, long SettingsRevision,
        string Extension, string FileFilterName, TsClipMergeRequest TsRequest,
        IReadOnlyList<RemuxExportSegment>? RemuxSegments, IReadOnlyList<FrameAccurateExportSegment>? FrameAccurateSegments);

    private MergeExportSnapshot? CaptureMergeExportSnapshot()
    {
        var selected = Clips.Where(clip => clip.IsSelected).OrderBy(clip => clip.StartPosition).ToArray();
        if (selected.Length < 2 || _videoInstance is not { } video) return null;
        return CreateMergeExportSnapshot(selected, video);
    }

    /// <summary>按当前导出设置为按起点排好序的片段生成合并导出的快照。</summary>
    private MergeExportSnapshot CreateMergeExportSnapshot(PickedClip[] selected, VideoInstance video)
    {
        var programId = SelectedOutputProgramId;
        var streamPids = video.GetMergeStreamPids(programId is not null);
        var request = new TsClipMergeRequest
        {
            SourcePath = selected[0].InFileInfo.FullName,
            OutputPath = string.Empty,
            ProgramId = programId,
            VideoPid = streamPids.VideoPid,
            AudioPids = streamPids.AudioPids,
            AudioOffset90k = AudioDelay.To90k(EffectiveAudioDelayMs), AudioDelayProgramId = AudioDelayProgramId,
            Ranges = selected.Select(clip => new TsClipMergeRange(
                clip.StartPosition, clip.EndPosition, clip.StartTime,
                clip.EndTime < 0 ? DurationMax : clip.EndTime)).ToArray()
        };
        var frameAccurate = UsesFrameAccurateCut ? CreateFrameAccurateSegments(selected) : null;
        return new(selected, video, _exportSettingsRevision, ClipExtension, ExportFileFilterName,
            request, IsRemuxExport && frameAccurate is null ? CreateMergedRemuxSegments(selected) : null, frameAccurate);
    }

    private bool IsMergeExportCurrent(MergeExportSnapshot snapshot)
    {
        if (_exportSettingsRevision != snapshot.SettingsRevision ||
            !ReferenceEquals(_videoInstance, snapshot.Video) || SelectedClipCount != snapshot.Clips.Length)
            return false;

        // 同时核对片段身份和边界，避免删除后重新添加、或改变切点时沿用旧任务。
        var currentClips = Clips.ToHashSet();
        for (var index = 0; index < snapshot.Clips.Length; index++)
        {
            var clip = snapshot.Clips[index];
            var range = snapshot.TsRequest.Ranges[index];
            if (!clip.IsSelected || !currentClips.Contains(clip) ||
                clip.StartPosition != range.StartPosition || clip.EndPosition != range.EndPosition ||
                clip.StartTime != range.StartTimeSeconds ||
                (clip.EndTime < 0 ? DurationMax : clip.EndTime) != range.EndTimeSeconds)
                return false;
        }
        return true;
    }

    private static void ConfigureMergeExportTask(OutputWindowViewModel output, MergeExportSnapshot snapshot, string path)
    {
        // 选好路径后只替换目标位置，保留准备阶段已确认的节目表处理方式。
        var merge = CreateBatchMerge(snapshot, path);
        output.MergeSizeSegments = merge.SizeSegments;
        if (merge.FrameAccurate is { } frameAccurate)
            output.SetFrameAccurateTask(frameAccurate, merge.RangeSummary);
        else if (merge.Remux is { } remux)
            output.SetRemuxTask(remux);
        else
            output.SetMergeTask(merge.Ts!);
    }

    /// <summary>把快照写到 <paramref name="path"/> 的合并导出内容。</summary>
    private static BatchMerge CreateBatchMerge(MergeExportSnapshot snapshot, string path)
    {
        var sizes = snapshot.TsRequest.Ranges.Select(range => new ExportSizeSegment(range.StartPosition,
            range.EndPosition, range.StartTimeSeconds, range.EndTimeSeconds)).ToArray();
        if (snapshot.FrameAccurateSegments is { } frameAccurate)
            return new(null, null, new FrameAccurateExportRequest(path, frameAccurate), sizes, string.Join("; ",
                snapshot.Clips.OrderBy(clip => clip.StartPts).Take(6).Select(clip => $"{clip.StartBoundaryTimeStr} – {clip.EndBoundaryTimeStr}")));
        if (snapshot.RemuxSegments is { } segments)
            return new(null, new RemuxExportRequest(path, segments), null, sizes, "");
        var request = snapshot.TsRequest;
        return new(new TsClipMergeRequest
        {
            SourcePath = request.SourcePath, OutputPath = path, ProgramId = request.ProgramId,
            VideoPid = request.VideoPid, AudioPids = request.AudioPids, Ranges = request.Ranges,
            AudioOffset90k = request.AudioOffset90k, AudioDelayProgramId = request.AudioDelayProgramId
        }, null, null, sizes, "");
    }

    private async Task<string?> ChooseMergedOutputPathAsync(MergeExportSnapshot snapshot, Func<bool>? isCurrent = null,
        string suffix = "_merged")
    {
        var sourcePath = snapshot.TsRequest.SourcePath;
        var settings = new SaveFileDialogSettings
        {
            Title = IsRemoveMode ? LocalizationManager.Instance.String_RemoveMode_Export
                : LocalizationManager.Instance.String_MergeClips_Title,
            SuggestedFileName = Path.GetFileNameWithoutExtension(sourcePath) + suffix + "." + snapshot.Extension,
            Filters =
            [
                new(snapshot.FileFilterName, [snapshot.Extension]),
                new(LocalizationManager.Instance.String_AllFiles, "*")
            ],
            DefaultExtension = snapshot.Extension
        };
        var result = await _dialogService.ShowSaveFileAtExportFolderAsync(this, settings, Path.GetDirectoryName(sourcePath));
        if (result?.Path is null || !(isCurrent?.Invoke() ?? IsMergeExportCurrent(snapshot))) return null;

        var path = result.Path.LocalPath;
        if (!PathsEqual(sourcePath, path)) return path;
        await ShowMessageAsync(LocalizationManager.Instance.String_MergeClips_OutputMatchesSource,
            LocalizationManager.Instance.String_Error, MessageBoxIcon.Error);
        return null;
    }

    private async Task CompleteMergedExportAsync(PickedClip[] clips, string outputPath, OutputWindowViewModel output)
    {
        if (output.Exception is null && output.DialogResult == true && File.Exists(outputPath))
        {
            MarkMergedOutput(clips, outputPath, output.Outcomes);
            OnPropertyChanged(nameof(SelectedClipEstimatedSizeStr));
        }
        await ShowExportResultAsync(output, outputPath, string.Format(LocalizationManager.Instance.String_ExportResult_Merged,
            clips.Length, CommonUtil.FormatSeconds(ClipsDuration(clips))));
    }

    /// <summary>所有片段指向同一合并结果，用于显示总大小和恢复项目状态。</summary>
    private static void MarkMergedOutput(PickedClip[] clips, string outputPath, IReadOnlyList<ExportTaskOutcome> outcomes)
    {
        var group = new MergedClipOutput(Guid.NewGuid().ToString("N"), clips.Length);
        var check = BuildClipExportCheck(outputPath, outcomes);
        foreach (var clip in clips)
        {
            clip.MergedOutput = group;
            clip.OutputFileInfo = new FileInfo(outputPath);
            clip.ExportStatus = ClipExportStatus.Done;
            clip.ExportCheck = check;
        }
    }
}
