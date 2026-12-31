using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Classic.CommonControls.Dialogs;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Transcoding;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.ViewModels.Editing.Export;

/// <summary>
/// 把主窗口的片段加入转码台，每项输出一个文件：单个片段，勾选的片段合并，或删除勾选范围后的视频。
/// 起止都精确到画面，与主窗口的剪辑方式无关；保存位置和编码设置在转码台中选择。
/// </summary>
public sealed partial class ClipTranscodeViewModel : ObservableObject
{
    private readonly IEditorContext context;
    private readonly ExportSettingsViewModel export;
    private readonly ClipTaskBuilder taskBuilder;
    private readonly Action<string, IReadOnlyList<TranscodeClip>> add;

    /// <param name="add">把来源与片段交给转码台。</param>
    internal ClipTranscodeViewModel(IEditorContext context, ExportSettingsViewModel export, ClipTaskBuilder taskBuilder,
        Action<string, IReadOnlyList<TranscodeClip>> add)
    {
        this.context = context;
        this.export = export;
        this.taskBuilder = taskBuilder;
        this.add = add;
    }

    /// <summary>子菜单的文字，写明勾选的片段数；删除模式下最后一项加入的是删除后的视频。</summary>
    public string AddSeparatelyText => string.Format(LocalizationManager.Instance.String_ExportQueue_AddSeparately, IncludedClips.Length);

    public string AddMergedText => string.Format(context.IsRemoveMode ? LocalizationManager.Instance.String_ClipTranscode_AddRemaining
        : LocalizationManager.Instance.String_ClipTranscode_AddMerged, IncludedClips.Length);

    private PickedClip[] IncludedClips => context.Clips.Where(clip => clip.IsSelected).ToArray();

    /// <summary>当前片段、勾选的片段、剪辑模式或视频状态变化后，更新各项。</summary>
    internal void Refresh()
    {
        AddCurrentCommand.NotifyCanExecuteChanged();
        AddSeparatelyCommand.NotifyCanExecuteChanged();
        AddMergedCommand.NotifyCanExecuteChanged();
        RefreshLocalizedText();
    }

    internal void RefreshLocalizedText()
    {
        OnPropertyChanged(nameof(AddSeparatelyText));
        OnPropertyChanged(nameof(AddMergedText));
    }

    private bool CanAddClips => !context.IsEditingJoinerEntry && context.CanEditVideo;

    // 删除模式的片段是要删除的范围，不能单独加入，只能加入删除后的视频。
    private bool CanAddCurrent => CanAddClips && !context.IsRemoveMode && context.SelectedClip is { } clip && HasLength(clip);

    private bool CanAddSeparately => CanAddClips && !context.IsRemoveMode && IncludedClips is { Length: > 0 } clips && clips.All(HasLength);

    private bool CanAddMerged => CanAddClips && IncludedClips is var clips && clips.Length > (context.IsRemoveMode ? 0 : 1) && clips.All(HasLength);

    // 起止是同一画面时保留这一帧；删除模式下终点画面属于保留的部分，此时没有要删除的内容。
    private bool HasLength(PickedClip clip) => clip.EndTime < 0 || clip.EndTime > clip.StartTime || clip.EndTime == clip.StartTime && !context.IsRemoveMode;

    /// <summary>加入当前编辑的片段，不论它是否勾选。</summary>
    [RelayCommand(CanExecute = nameof(CanAddCurrent))]
    private Task AddCurrentAsync() => AddAsync([context.SelectedClip!]);

    [RelayCommand(CanExecute = nameof(CanAddSeparately))]
    private Task AddSeparatelyAsync() => AddAsync(IncludedClips);

    private async Task AddAsync(PickedClip[] clips)
    {
        if (await CanReadSourceAsync())
            add(clips[0].InFileInfo.FullName, clips.Select(clip =>
                CreateClip(Path.GetFileNameWithoutExtension(taskBuilder.CreateOutputName(clip)), taskBuilder.CreatePreciseRanges([clip]), endExclusive: false)).ToArray());
    }

    [RelayCommand(CanExecute = nameof(CanAddMerged))]
    private async Task AddMergedAsync()
    {
        if (!await CanReadSourceAsync())
            return;
        var remove = context.IsRemoveMode;
        var clips = IncludedClips;
        IReadOnlyList<KeptRange> ranges = remove ? taskBuilder.CreateKeptRanges(clips) : taskBuilder.CreatePreciseRanges(clips);
        if (ranges.Count == 0)
        {
            await ClipExportViewModel.ShowRemovalProblemAsync(LocalizationManager.Instance.String_RemoveMode_NothingLeft, ranges);
            return;
        }
        var source = clips[0].InFileInfo.FullName;
        add(source, [CreateClip(Path.GetFileNameWithoutExtension(source) + (remove ? "_cut" : "_merged"), ranges, remove)]);
    }

    private TranscodeClip CreateClip(string outputName, IReadOnlyList<KeptRange> ranges, bool endExclusive)
    {
        // 轨道与智能剪辑相同，但不受主窗口所选封装能否保留的限制。
        var settings = context.Video!.CreateFrameAccurateSettings(export.Format.Remux, export.Format.UncheckedPids);
        var languagesByPid = export.Format.CaptureAudioLanguages();
        return new(outputName, ranges, endExclusive,
            ranges.Sum(range => Math.Max(0, (range.End?.Time ?? context.DurationMax) - range.Start.Time)), settings.VideoIndex, settings.StreamIndices)
        {
            AudioDelayMs = export.AudioDelay.EffectiveMs,
            AudioLanguages = languagesByPid ?? settings.AudioLanguages,
            UsesPidLanguages = languagesByPid is not null
        };
    }

    private async Task<bool> CanReadSourceAsync()
    {
        if (context.Video?.Disc is null)
            return true;
        await MainWindowMessages.ShowAsync(LocalizationManager.Instance.String_ClipTranscode_Disc,
            LocalizationManager.Instance.String_Transcoder_Title, MessageBoxIcon.Information);
        return false;
    }
}
