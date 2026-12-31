using HanumanInstitute.MvvmDialogs;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Services.Application;

namespace TSCutter.GUI.ViewModels.Editing.Export;

/// <summary>当前视频的全部导出设置：剪辑模式、输出格式与轨道、音频延迟、杜比 E 和多轨合并。</summary>
public sealed class ExportSettingsViewModel
{
    internal ExportSettingsViewModel(IEditorContext context, IDialogService dialogs, IConfigurationService configService)
    {
        Context = context;
        CutMode = new CutModeViewModel(this, configService);
        Format = new ExportFormatViewModel(this, dialogs);
        AudioDelay = new AudioDelayViewModel();
        DolbyE = new DolbyESettingsViewModel(this, dialogs);
        ChannelMerge = new ChannelMergeSettingsViewModel(this, dialogs);
        AudioDelay.Changed += context.NotifyProjectChanged;
        AudioDelay.EffectiveChanged += () =>
        {
            Format.ApplyAudioDelay(AudioDelay.EffectiveMs);
            // 已导出的片段是按旧延迟生成的，与更换容器、音轨一样重新标为待导出；进行中的导出完成后也不再标为已导出。
            if (!AudioDelay.IsRestoring)
                Invalidate();
        };
    }

    internal IEditorContext Context { get; }

    public CutModeViewModel CutMode { get; }
    public ExportFormatViewModel Format { get; }
    public AudioDelayViewModel AudioDelay { get; }
    public DolbyESettingsViewModel DolbyE { get; }
    public ChannelMergeSettingsViewModel ChannelMerge { get; }

    /// <summary>影响导出结果的设置每次变化时递增；导出期间版本有变化，就不把结果写回片段。</summary>
    internal long Revision { get; private set; }

    internal void AdvanceRevision() => Revision++;

    /// <summary>导出结果会随设置变化：把已导出的片段标为待导出。</summary>
    internal void Invalidate()
    {
        Revision++;
        foreach (var clip in Context.Clips)
            clip.InvalidateExport();
    }

    /// <summary>导出任务使用的音轨重建计划快照（杜比 E 转码与多轨合并）；都不处理时为 null。</summary>
    internal AudioRebuildPlan? AudioRebuild => AudioRebuildPlan.Create(DolbyE.Active, ChannelMerge.Active);

    /// <summary>延迟作用的节目：所编辑（预览）的节目，它的全部音轨一起平移；没有节目信息时为全部音轨。</summary>
    internal int? AudioDelayProgramId => Context.PreviewProgramId;

    internal RemuxExportSettings CreateRemuxSettings(VideoInstance video)
    {
        var settings = video.CreateExportSettings();
        settings.AudioDelayMs = AudioDelay.EffectiveMs;
        return settings;
    }

    internal FrameAccurateExportSettings CreateFrameAccurateSettings(VideoInstance video)
    {
        var settings = video.CreateFrameAccurateSettings(Format.Remux, Format.ExcludedPids);
        settings.AudioDelayMs = AudioDelay.EffectiveMs;
        return settings;
    }

    /// <summary>打开视频、切换预览轨道或关闭视频后，按新视频的轨道重建设置。</summary>
    internal void ResetTracks()
    {
        DolbyE.Reset();
        ChannelMerge.Reset();
        Format.ResetTracks();
    }

    /// <summary>视频的打开状态或可编辑状态有变化，更新各设置入口。</summary>
    internal void Refresh()
    {
        DolbyE.Refresh();
        ChannelMerge.Refresh();
        Format.Refresh();
    }

    internal void RefreshLocalizedText()
    {
        DolbyE.RefreshLocalizedText();
        ChannelMerge.RefreshLocalizedText();
        CutMode.RefreshLocalizedText();
        Format.RefreshLocalizedText();
    }
}
