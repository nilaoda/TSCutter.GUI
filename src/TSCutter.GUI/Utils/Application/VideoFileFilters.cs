using HanumanInstitute.MvvmDialogs.FrameworkDialogs;

namespace TSCutter.GUI.Utils.Application;

/// <summary>打开视频对话框的文件类型。</summary>
internal static class VideoFileFilters
{
    public static readonly string[] Extensions =
        ["ts", "m2ts", "mts", "mp4", "mkv", "mov", "avi", "webm", "m4v", "mpg", "mpeg", "vob", "wmv", "flv", "3gp", "iso"];

    public static FileFilter[] Open =>
    [
        new(LocalizationManager.Instance.String_VideoFiles, Extensions),
        new(LocalizationManager.Instance.String_AllFiles, "*")
    ];
}
