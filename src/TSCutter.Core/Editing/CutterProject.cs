using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using TSCutter.Core.Discs;
using TSCutter.Core.Media;

namespace TSCutter.Core.Editing;

public sealed class CutterProject : IJsonOnSerializing, IJsonOnDeserialized
{
    public int Version { get; set; } = 4;
    public ProjectSource? Source { get; set; }
    public PreviewStreamSelection? PreviewSelection { get; set; }
    public bool ExportCurrentProgramOnly { get; set; }
    public RemuxExportSettings? RemuxSettings { get; set; }
    public ClipCutMode CutMode { get; set; }
    public ClipListMode ClipMode { get; set; }
    /// <summary>音频相对视频的延迟（毫秒），见 <see cref="AudioDelay"/>。</summary>
    public int AudioDelayMs { get; set; }
    /// <summary>是否在导出时应用设定的音频延迟。</summary>
    public bool AudioDelayEnabled { get; set; }
    /// <summary>各杜比 E 轨（按 PID）的导出处理方式；没有杜比 E 轨时为 null。</summary>
    public List<DolbyETrackSettings>? DolbyE { get; set; }
    /// <summary>各节目的多轨合并设置；没有设置合并时为 null。</summary>
    public List<ChannelMergeSettings>? ChannelMerge { get; set; }
    /// <summary>TS 导出时不输出的轨道（PID）；全部保留时为 null。</summary>
    public List<int>? ExcludedTsPids { get; set; }
    /// <summary>
    /// TS 来源换成的输出容器，见 <see cref="TsExportContainers"/>；按来源格式输出 TS 时为 null。从工程版本 8 开始保存。
    /// 来源扩展名是 TP、TRP 而选择输出 .ts 文件时为 ts。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TsExportContainer { get; set; }
    /// <summary>TS 来源中指定了语言的轨道（PID），见 <see cref="AudioTrackLanguages"/>；都保持来源的语言时为 null。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<int, string>? TsAudioLanguages { get; set; }
    public List<ProjectClip> Clips { get; set; } = [];
    /// <summary>
    /// 片段的 <see cref="ProjectClip.IsSelected"/> 是否表示参与导出，保存时总为 true。没有这一项的工程中，
    /// 点击或新增片段会取消其他片段的选中，见 <see cref="IJsonOnDeserialized.OnDeserialized"/>。
    /// </summary>
    public bool SelectionMeansExport { get; set; }
    public List<ProjectQueueItem> Queue { get; set; } = [];
    /// <summary>片段拼接中的条目，独立于导出队列；从工程版本 7 开始保存。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProjectJoiner? Joiner { get; set; }
    public int SelectedClipIndex { get; set; } = -1;
    public double CurrentTime { get; set; }
    public double TimelineZoomLevel { get; set; }
    public double TimelineViewStart { get; set; }

    void IJsonOnSerializing.OnSerializing() => SelectionMeansExport = true;

    /// <summary>
    /// 选中状态不表示参与导出的工程：选中不超过一个时只反映当时在编辑哪一段，改为全部参与导出；
    /// 选中多个是用户挑选的结果，保持不变。
    /// </summary>
    void IJsonOnDeserialized.OnDeserialized()
    {
        AttachDiscs();
        if (SelectionMeansExport || Clips is null || Clips.Count(clip => clip is { IsSelected: true }) > 1)
            return;
        foreach (var clip in Clips)
            if (clip is not null)
                clip.IsSelected = true;
    }

    /// <summary>
    /// 按各来源保存的光盘标题填写导出设置的 <see cref="RemuxExportSettings.Disc"/>；来源路径变化后须重新调用。
    /// 同一标题共用一个 <see cref="DiscInput"/>，<paramref name="opened"/> 为已打开的标题，与它相同的来源直接使用它。
    /// </summary>
    public void AttachDiscs(DiscInput? opened = null)
    {
        var inputs = new Dictionary<(string Path, DiscKind Kind, int Title, int Angle), DiscInput>();
        if (opened is not null)
            inputs[(opened.SourcePath, opened.Kind, opened.TitleNumber, opened.Angle)] = opened;
        if (RemuxSettings is not null)
            RemuxSettings.Disc = Resolve(Source);
        foreach (var item in Queue ?? [])
        {
            if (item?.RemuxSettings is { } remux)
                remux.Disc = Resolve(item.Source);
            if (item?.FrameAccurate is { } frameAccurate)
                frameAccurate.Disc = Resolve(item.Source);
        }

        DiscInput? Resolve(ProjectSource? source)
        {
            if (source is not { Path: { } path, Disc: { IsValid: true } disc })
                return null;
            var key = (path, disc.Kind, disc.Title, disc.Angle);
            if (!inputs.TryGetValue(key, out var input))
                inputs[key] = input = disc.ToInput(path);
            return input;
        }
    }
}

public sealed class ProjectSource
{
    public string Path { get; set; } = string.Empty;
    public long Length { get; set; }
    public List<long> AnchorOffsets { get; set; } = [];
    public string PrefixFingerprint { get; set; } = string.Empty;
    /// <summary>来源为 DVD 或蓝光时所选的标题；普通文件为 null。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProjectDisc? Disc { get; set; }
}

public sealed class ProjectClip
{
    public string Name { get; set; } = "";
    public string Notes { get; set; } = "";
    public string Color { get; set; } = "";
    public double StartTime { get; set; }
    public double EndTime { get; set; }
    public long StartPts { get; set; }
    public long EndPts { get; set; }
    public long StartPosition { get; set; }
    public long EndPosition { get; set; }
    /// <summary>终点画面所在包的字节位置（删除模式下 TS 关键帧剪辑从这里恢复）；旧工程为 -1。</summary>
    public long EndFramePosition { get; set; } = -1;
    /// <summary>起点、终点关键帧压缩包的签名（DVD 导出按画面定位切点）；没有时为 null。</summary>
    public string? StartSignature { get; set; }
    public string? EndSignature { get; set; }
    /// <summary>是否参与导出：合并、分别导出、按名称导出或删除时使用。</summary>
    public bool IsSelected { get; set; }
    public bool FrameAccurate { get; set; }
    /// <summary>按时间自动生成的起止尚未核对。</summary>
    public bool NeedsBoundaryReview { get; set; }
    public byte[]? StartThumbnailJpeg { get; set; }
    public byte[]? EndThumbnailJpeg { get; set; }
    public string? OutputFilePath { get; set; }
    public MergedClipOutput? MergedOutput { get; set; }
    public bool WasExported { get; set; }
}

public sealed class ProjectQueueItem
{
    public int ClipIndex { get; set; } = 1;
    public string GeneratedFileName { get; set; } = "";
    public string Name { get; set; } = "";
    public string Notes { get; set; } = "";
    public string Color { get; set; } = "";
    public ProjectSource Source { get; set; } = new();
    public RemuxExportSettings? RemuxSettings { get; set; }
    public FrameAccurateExportSettings? FrameAccurate { get; set; }
    public long StartPts { get; set; }
    public long? EndPts { get; set; }
    public int? ProgramId { get; set; }
    /// <summary>关键帧模式 TS 任务的音频延迟（毫秒）；封装与帧精确任务的延迟在各自设置中。</summary>
    public int AudioDelayMs { get; set; }
    /// <summary>音频延迟作用的节目号（所编辑的节目）；null 表示全部音轨。</summary>
    public int? AudioDelayProgramId { get; set; }
    /// <summary>音轨重建计划（杜比 E 转码、多轨合并）；都不处理时为 null。</summary>
    public AudioRebuildPlan? AudioRebuild { get; set; }
    /// <summary>TS 导出时不输出的轨道（PID）；全部保留时为 null。</summary>
    public List<int>? ExcludedPids { get; set; }
    /// <summary>TS 来源换成的输出容器，见 <see cref="TsExportContainers"/>；输出 TS 时为 null。从工程版本 8 开始保存。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TsExportContainer { get; set; }
    /// <summary>TS 来源中指定了语言的轨道（PID），见 <see cref="AudioTrackLanguages"/>；都保持来源的语言时为 null。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<int, string>? AudioLanguages { get; set; }
    public string OutputFilePath { get; set; } = string.Empty;
    public double StartTime { get; set; }
    public double EndTime { get; set; }
    public long StartPosition { get; set; }
    public long EndPosition { get; set; }
    public string? StartSignature { get; set; }
    public string? EndSignature { get; set; }
    /// <summary>
    /// 不为 null 时本项把其中的各段合并为一个文件，上面的起止是首段起点与最晚的终点，不用于导出。从工程版本 10 开始保存。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QueueMerge? Merge { get; set; }
}

/// <summary>TS 剪辑可以换成的输出容器；剪出的 TS 直接重新封装，不重新编码。</summary>
public static class TsExportContainers
{
    public static IReadOnlyList<string> All { get; } = ["mp4", "mkv"];

    /// <summary>可以换成的容器或 null（按来源格式输出 TS）。</summary>
    public static bool IsValid(string? container) => container is null or "mp4" or "mkv";
}

public sealed class ProjectJoiner
{
    public ClipCutMode CutMode { get; set; }
    /// <summary>用户手动选择的 MP4 或 MKV；null 表示按来源决定。</summary>
    public string? PreferredContainer { get; set; }
    [JsonRequired]
    public List<ProjectJoinerItem> Entries { get; set; } = [];
}

public sealed class ProjectJoinerItem
{
    public ProjectSource Source { get; set; } = new();
    /// <summary>保留原始标记，不合并重叠范围。终点是最后保留的画面，null 表示到文件结尾。</summary>
    public List<KeptRange> Ranges { get; set; } = [];
    public int? ProgramId { get; set; }
    public int? VideoStreamIndex { get; set; }
    public int? VideoPid { get; set; }
    public List<int>? StreamIndices { get; set; }
    public List<int>? ExcludedStreamPids { get; set; }
    /// <summary>用户指定的、与首个条目各轨道的对应关系；自动配对时为 null。</summary>
    public List<JoinerTrackPair>? TrackPairs { get; set; }
    public PreviewStreamSelection? PreviewSelection { get; set; }
}

/// <summary>拼接时首个条目的一条轨道与另一条目的对应轨道。TS 用 PID，其他格式用流序号。</summary>
public readonly record struct JoinerTrackPair(int Output, int Source);

/// <summary>多个片段共享的一个导出文件；Removed 表示删除模式导出（文件是删除这些范围后的视频）。</summary>
public sealed record MergedClipOutput(string GroupId, int ClipCount, bool Removed = false);
