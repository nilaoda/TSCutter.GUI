namespace TSCutter.Core.Editing;

/// <summary>MP4、MKV 及其同类文件的输出容器，以扩展名（不带点）表示。</summary>
public static class RemuxContainers
{
    /// <summary>MP4 与同结构的 MOV、M4V：样本描述、编辑列表和 HEVC 标记的处理相同。</summary>
    public static bool IsMp4Family(string? container) => container is "mp4" or "mov" or "m4v";

    /// <summary>MKV 与其子集 WebM。</summary>
    public static bool IsMatroskaFamily(string? container) => container is "mkv" or "webm";

    public static bool IsValid(string? container) => IsMp4Family(container) || IsMatroskaFamily(container);

    /// <summary>写成 TS 传输包的容器：188 字节包的 TS 与 192 字节包的 M2TS。</summary>
    public static bool IsTransportStream(string? container) => container is "ts" or "m2ts";

    /// <summary>只作为同格式来源的输出提供的容器；TS 与光盘来源不能换成这些格式。</summary>
    public static bool NeedsMatchingSource(string? container) => container is "mov" or "m4v" or "webm";

    /// <summary>能否保存封面图片；MOV 与 WebM 没有可写入的位置。</summary>
    public static bool HoldsCover(string? container) => container is "mp4" or "m4v" or "mkv";
}
