using HanumanInstitute.MvvmDialogs.FrameworkDialogs;

namespace TSCutter.GUI.Utils.Application;

/// <summary>打开视频对话框的文件类型。</summary>
internal static class VideoFileFilters
{
    /// <summary>TS 工具可以打开的文件。</summary>
    public static readonly string[] TransportStreams = ["ts", "m2ts", "mts", "m2t", "mpegts", "tp", "trp"];

    public static readonly string[] Extensions =
        ["ts", "m2ts", "mts", "tp", "trp", "mp4", "mkv", "mov", "avi", "webm", "m4v", "mpg", "mpeg", "vob", "wmv", "flv", "3gp", "iso"];

    public static FileFilter[] Open =>
    [
        new(LocalizationManager.Instance.String_VideoFiles, Extensions),
        new(LocalizationManager.Instance.String_AllFiles, "*")
    ];
}
