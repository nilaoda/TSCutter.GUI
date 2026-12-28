using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HanumanInstitute.MvvmDialogs;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels.Media;

namespace TSCutter.GUI.ViewModels.Editing.Export;

/// <summary>
/// 多轨合并：按节目记录是否把三条立体声音轨合并为一条 5.1。与杜比 E 设置一样只随工程文件和导出任务保存，
/// 新打开的文件默认不合并；重新打开同一文件（切换预览轨道）时保留设置。修改后把已导出的片段标为待导出。
/// </summary>
public sealed partial class ChannelMergeSettingsViewModel : ObservableObject
{
    private readonly ExportSettingsViewModel export;
    private readonly IDialogService dialogs;
    private Dictionary<int, ChannelMergeSettings> settingsByProgram = [];
    // 当前设置所属的文件。
    private string? sourcePath;

    internal ChannelMergeSettingsViewModel(ExportSettingsViewModel export, IDialogService dialogs)
    {
        this.export = export;
        this.dialogs = dialogs;
    }

    /// <summary>预览节目的合并设置可能有变化，试听音轨需要更新。</summary>
    internal event Action? PreviewChanged;

    /// <summary>预览节目当前生效的合并设置；不合并时为 null。</summary>
    internal ChannelMergeSettings? CurrentSettings => CurrentProgram is { } program &&
        settingsByProgram.TryGetValue(program.ProgramId, out var settings) && Active.Contains(settings) ? settings : null;

    private IReadOnlyList<ChannelMergeProgramInfo> Programs => export.Context.Video?.ChannelMergePrograms ?? [];

    /// <summary>当前预览的节目可以合并（有三条以上采样率相同的立体声音轨）。</summary>
    private ChannelMergeProgramInfo? CurrentProgram
    {
        get
        {
            var programs = Programs;
            if (programs.Count == 0)
                return null;
            var selected = export.Context.Video?.StreamSelection?.ProgramId;
            return programs.FirstOrDefault(program => program.ProgramId == selected) ?? (selected is null ? programs[0] : null);
        }
    }

    public bool HasCandidates => export.Context.Video is { Inited: true } && CurrentProgram is not null;
    public bool IsConfigured => Active.Any();

    /// <summary>当前文件中仍然有效、需要合并的设置。</summary>
    internal IEnumerable<ChannelMergeSettings> Active => settingsByProgram.Values
        .Where(settings => settings.HasWork && Programs.Any(program => program.ProgramId == settings.ProgramId &&
            settings.SourcePids.All(pid => program.Tracks.Any(track => track.Pid == pid))));

    public string ButtonTip
    {
        get
        {
            var strings = LocalizationManager.Instance;
            var lines = Active.Select(settings =>
            {
                var outputs = string.Join(", ", settings.Outputs.Where(output => output.Enabled)
                    .Select(output => AudioOutputCodecInfo.Name(output.Codec)));
                return string.Format(settings.KeepOriginal ? strings.String_ChannelMerge_SummaryKeep
                    : strings.String_ChannelMerge_SummaryReplace, outputs);
            }).ToArray();
            return lines.Length == 0 ? strings.String_ChannelMerge_ButtonTip
                : strings.String_ChannelMerge_ButtonTip + "\n" + string.Join("\n", lines);
        }
    }

    private bool CanConfigure => export.Context.CanEditVideo && HasCandidates;

    /// <summary>打开文件后：换了文件时按新文件重建（默认不合并），重新打开同一文件时保留设置。</summary>
    internal void Reset()
    {
        var path = Programs.Count > 0 ? export.Context.VideoPath : null;
        var changed = path != sourcePath && settingsByProgram.Values.Any(settings => settings.HasWork);
        if (path != sourcePath)
            settingsByProgram = [];
        sourcePath = path;
        foreach (var program in Programs.Where(program => !settingsByProgram.ContainsKey(program.ProgramId)))
            settingsByProgram[program.ProgramId] = ChannelMergeDefaults.Create(program);
        NotifyChanged(changed);
        PreviewChanged?.Invoke();
    }

    /// <summary>从工程恢复：只恢复当前文件中仍存在的节目，来源音轨都还在时才恢复映射。</summary>
    internal void Restore(IEnumerable<ChannelMergeSettings>? saved)
    {
        foreach (var settings in saved ?? [])
        {
            var program = Programs.FirstOrDefault(item => item.ProgramId == settings.ProgramId);
            if (program is null || !settings.IsValid ||
                !settings.SourcePids.All(pid => program.Tracks.Any(track => track.Pid == pid)))
                continue;
            settingsByProgram[settings.ProgramId] = settings.Snapshot();
        }
        sourcePath = Programs.Count > 0 ? export.Context.VideoPath : null;
        NotifyChanged();
        PreviewChanged?.Invoke();
    }

    internal List<ChannelMergeSettings>? Capture()
    {
        var saved = settingsByProgram.Values.Where(settings => settings.Merge)
            .OrderBy(settings => settings.ProgramId).Select(settings => settings.Snapshot()).ToList();
        return saved.Count > 0 ? saved : null;
    }

    private void NotifyChanged(bool projectChanged = true)
    {
        OnPropertyChanged(nameof(HasCandidates));
        OnPropertyChanged(nameof(IsConfigured));
        OnPropertyChanged(nameof(ButtonTip));
        if (projectChanged)
            export.Context.NotifyProjectChanged();
        ConfigureCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanConfigure))]
    private async Task ConfigureAsync()
    {
        var video = export.Context.Video;
        if (CurrentProgram is not { } program)
            return;
        var path = export.Context.VideoPath;
        var disc = video?.Disc;
        var syncOffset = video?.TsSyncOffset ?? -1;
        var dialog = dialogs.CreateViewModel<ChannelMergeWindowViewModel>();
        var current = settingsByProgram.TryGetValue(program.ProgramId, out var settings)
            ? settings.Snapshot() : ChannelMergeDefaults.Create(program);
        dialog.Initialize(program, current, (pids, selected, progress, token) => Task.Run(() =>
            ChannelMergeAnalyzer.Analyze(path, disc, syncOffset, pids, selected, progress, token), token));
        await dialogs.ShowDialogAsync(export.Context, dialog);
        if (dialog.DialogResult != true || !ReferenceEquals(video, export.Context.Video))
            return;
        var before = export.AudioRebuild;
        settingsByProgram[program.ProgramId] = dialog.Result;
        // 导出结果取决于重建计划；计划有变化时已导出的片段需要重新导出。
        if (AudioRebuildPlan.Signature(before) != AudioRebuildPlan.Signature(export.AudioRebuild))
            export.Invalidate();
        NotifyChanged();
        PreviewChanged?.Invoke();
    }

    internal void Refresh() => ConfigureCommand.NotifyCanExecuteChanged();

    internal void RefreshLocalizedText() => OnPropertyChanged(nameof(ButtonTip));
}
