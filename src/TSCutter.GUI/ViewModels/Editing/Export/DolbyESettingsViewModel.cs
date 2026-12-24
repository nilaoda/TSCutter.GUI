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
/// 杜比 E：按 PID 记录每条杜比 E 轨的导出处理方式。不同文件的配置通常不同，只随工程文件和导出任务保存，打开文件时默认不处理；
/// 修改后与音频延迟一样把已导出的片段标为待导出。
/// </summary>
public sealed partial class DolbyESettingsViewModel : ObservableObject
{
    private readonly ExportSettingsViewModel export;
    private readonly IDialogService dialogs;
    private Dictionary<int, DolbyETrackSettings> settingsByPid = [];

    internal DolbyESettingsViewModel(ExportSettingsViewModel export, IDialogService dialogs)
    {
        this.export = export;
        this.dialogs = dialogs;
    }

    private IReadOnlyDictionary<int, DolbyETrackInfo> Tracks =>
        export.Context.Video?.DolbyETracks ?? new Dictionary<int, DolbyETrackInfo>();

    public bool HasTracks => export.Context.Video is { Inited: true } && Tracks.Count > 0;
    public bool IsConfigured => settingsByPid.Values.Any(settings => settings.HasWork);

    public string ButtonTip
    {
        get
        {
            var tip = LocalizationManager.Instance.String_DolbyE_ButtonTip;
            var lines = settingsByPid.Values.Where(settings => settings.HasWork).Select(settings =>
            {
                var outputs = string.Join(", ", settings.Outputs.Where(output => output.Enabled).Select(output =>
                    string.Format(LocalizationManager.Instance.String_DolbyE_ProgramItem, output.Program,
                        AudioOutputCodecInfo.Name(output.Codec))));
                var text = string.Format(settings.KeepOriginal
                    ? LocalizationManager.Instance.String_DolbyE_SummaryKeep
                    : LocalizationManager.Instance.String_DolbyE_SummaryReplace, outputs);
                return Tracks.Count > 1 ? $"PID 0x{settings.Pid:X4}: {text}" : text;
            }).ToArray();
            return lines.Length == 0 ? tip : tip + "\n" + string.Join("\n", lines);
        }
    }

    /// <summary>当前文件中仍然存在的杜比 E 轨的设置；导出计划见 <see cref="ExportSettingsViewModel.AudioRebuild"/>。</summary>
    internal IEnumerable<DolbyETrackSettings> Active => HasTracks
        ? settingsByPid.Values.Where(settings => Tracks.ContainsKey(settings.Pid))
        : [];

    private bool CanConfigure => export.Context.CanEditVideo && HasTracks;

    /// <summary>打开或更换文件后按新文件的杜比 E 轨重建设置。</summary>
    internal void Reset()
    {
        settingsByPid = Tracks.Values.ToDictionary(info => info.Pid, DolbyEOutputDefaults.CreateSettings);
        NotifyChanged();
    }

    /// <summary>从工程恢复：只恢复当前文件中仍存在的杜比 E 轨，声道组超出范围的输出行去掉。</summary>
    internal void Restore(IEnumerable<DolbyETrackSettings>? saved)
    {
        if (saved is null)
            return;
        foreach (var settings in saved)
        {
            if (!Tracks.TryGetValue(settings.Pid, out var info))
                continue;
            var copy = settings.Snapshot();
            copy.ProgramConfig = info.Header.ProgramConfig;
            copy.Outputs = copy.Outputs.Where(output => output.Program >= 1 && output.Program <= info.Programs.Count).ToList();
            settingsByPid[settings.Pid] = copy;
        }
        NotifyChanged();
    }

    internal List<DolbyETrackSettings>? Capture() => HasTracks
        ? settingsByPid.Values.OrderBy(settings => settings.Pid).Select(settings => settings.Snapshot()).ToList()
        : null;

    private void NotifyChanged()
    {
        OnPropertyChanged(nameof(HasTracks));
        OnPropertyChanged(nameof(IsConfigured));
        OnPropertyChanged(nameof(ButtonTip));
        export.Context.NotifyProjectChanged();
        ConfigureCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanConfigure))]
    private async Task ConfigureAsync()
    {
        var video = export.Context.Video;
        var dialog = dialogs.CreateViewModel<DolbyEOutputWindowViewModel>();
        dialog.Initialize(Tracks.Values.OrderBy(info => info.Pid), settingsByPid,
            export.Context.PreviewDolbyEPid);
        await dialogs.ShowDialogAsync(export.Context, dialog);
        if (dialog.DialogResult != true || !ReferenceEquals(video, export.Context.Video))
            return;
        var updated = dialog.Result.ToDictionary(settings => settings.Pid);
        var before = AudioRebuildPlan.Create(settingsByPid.Values);
        var after = AudioRebuildPlan.Create(updated.Values);
        settingsByPid = updated;
        // 导出结果取决于转码计划；计划有变化时已导出的片段需要重新导出。
        if (!PlansEqual(before, after))
            export.Invalidate();
        NotifyChanged();
    }

    private static bool PlansEqual(AudioRebuildPlan? left, AudioRebuildPlan? right) =>
        AudioRebuildPlan.Signature(left) == AudioRebuildPlan.Signature(right);

    internal void Refresh() => ConfigureCommand.NotifyCanExecuteChanged();

    internal void RefreshLocalizedText() => OnPropertyChanged(nameof(ButtonTip));
}
