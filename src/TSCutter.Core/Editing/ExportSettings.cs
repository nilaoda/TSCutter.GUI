using System.Collections.Generic;
using System.Text.Json.Serialization;
using TSCutter.Core.Discs;

namespace TSCutter.Core.Editing;

public enum ClipCutMode
{
    KeyFrame,
    FrameAccurate
}

// 时间均相对于预览视频轨道的首个显示时间戳。
public sealed class RemuxExportSettings
{
    public string Container { get; set; } = "";
    public int ReferenceVideoIndex { get; set; }
    public double TimelineOriginSeconds { get; set; }
    public List<int> StreamIndices { get; set; } = [];
    public bool FastSubtitleSeek { get; set; } = true;
    /// <summary>音频相对视频的延迟（毫秒，正数推后），见 <see cref="AudioDelay"/>。</summary>
    public int AudioDelayMs { get; set; }
    /// <summary>指定了语言的轨道（流序号），见 <see cref="AudioTrackLanguages"/>；都保持来源的语言时为 null。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<int, string>? AudioLanguages { get; set; }
    // 光盘标题随导出任务快照保留；工程中保存在来源上，读取后由 CutterProject.AttachDiscs 填回。
    [JsonIgnore]
    public DiscInput? Disc { get; set; }

    public RemuxExportSettings Snapshot() => new()
    {
        Container = Container, ReferenceVideoIndex = ReferenceVideoIndex,
        TimelineOriginSeconds = TimelineOriginSeconds, StreamIndices = [.. StreamIndices],
        FastSubtitleSeek = FastSubtitleSeek, AudioDelayMs = AudioDelayMs, Disc = Disc,
        AudioLanguages = AudioTrackLanguages.Snapshot(AudioLanguages)
    };

    [JsonIgnore]
    public bool IsValid => (RemuxContainers.IsValid(Container) || Disc is null && Container == "ts" ||
        Disc is { Kind: DiscKind.Dvd } && Container == "vob" ||
        Disc is { Kind: DiscKind.BluRay } && Container == "m2ts") && ReferenceVideoIndex >= 0 &&
        double.IsFinite(TimelineOriginSeconds) && AudioTrackLanguages.IsValid(AudioLanguages) && StreamIndices is { Count: > 0 and <= 256 } &&
        StreamIndices.TrueForAll(index => index >= 0) &&
        new HashSet<int>(StreamIndices).Count == StreamIndices.Count && StreamIndices.Contains(ReferenceVideoIndex);
}

/// <summary>帧精确导出的轨道与容器设置；加入任务时复制快照，之后不再读取界面状态。</summary>
public sealed class FrameAccurateExportSettings
{
    public string Container { get; set; } = "";
    public int VideoIndex { get; set; }
    public List<int> StreamIndices { get; set; } = [];
    /// <summary>音频相对视频的延迟（毫秒，正数推后），见 <see cref="AudioDelay"/>。</summary>
    public int AudioDelayMs { get; set; }
    /// <summary>
    /// 指定了语言的轨道（流序号），见 <see cref="AudioTrackLanguages"/>；都保持来源的语言时为 null。
    /// TS 来源按 PID 指定，不使用这一项。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<int, string>? AudioLanguages { get; set; }
    /// <summary>光盘标题：导出时经光盘读取层打开输入；与封装导出相同，随任务快照保留，工程中保存在来源上。</summary>
    [JsonIgnore]
    public DiscInput? Disc { get; set; }

    public FrameAccurateExportSettings Snapshot() => new()
    {
        Container = Container, VideoIndex = VideoIndex, StreamIndices = [.. StreamIndices], AudioDelayMs = AudioDelayMs,
        Disc = Disc, AudioLanguages = AudioTrackLanguages.Snapshot(AudioLanguages)
    };

    [JsonIgnore]
    public bool IsValid => (Container is "ts" or "m2ts" || RemuxContainers.IsValid(Container) || Disc is { Kind: DiscKind.Dvd } && Container == "vob") &&
        VideoIndex >= 0 && AudioTrackLanguages.IsValid(AudioLanguages) &&
        StreamIndices is { Count: > 0 and <= 256 } && StreamIndices.Contains(VideoIndex) &&
        StreamIndices.TrueForAll(index => index >= 0) && new HashSet<int>(StreamIndices).Count == StreamIndices.Count;
}
