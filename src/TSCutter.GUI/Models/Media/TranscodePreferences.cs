using System.Collections.Generic;
using System.Linq;
using TSCutter.FFmpeg.Transcoding;

namespace TSCutter.GUI.Models.Media;

/// <summary>用户保存的预设。</summary>
public sealed record TranscodePreset(string Name, TranscodeTaskSettings Settings);

/// <summary>转码台记住的内容：上次使用的设置、自己存的预设和输出文件夹。</summary>
public sealed record TranscodePreferences
{
    public const int MaximumPresets = 50;
    public const int MaximumPresetNameLength = 60;

    public TranscodeTaskSettings LastSettings { get; init; } = new();
    public IReadOnlyList<TranscodePreset> Presets { get; init; } = [];
    /// <summary>输出文件夹；为空时与来源文件相同。</summary>
    public string? OutputFolder { get; init; }

    public TranscodePreferences Normalize() => this with
    {
        LastSettings = (LastSettings ?? new()).Normalize(),
        Presets = (Presets ?? []).Where(preset => preset?.Settings is not null && !string.IsNullOrWhiteSpace(preset.Name))
            .DistinctBy(preset => preset.Name).Take(MaximumPresets)
            .Select(preset => preset with { Settings = preset.Settings.Normalize() }).ToArray(),
        OutputFolder = string.IsNullOrWhiteSpace(OutputFolder) ? null : OutputFolder
    };
}
