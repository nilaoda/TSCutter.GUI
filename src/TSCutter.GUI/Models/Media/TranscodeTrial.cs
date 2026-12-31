using System;
using System.Collections.Generic;
using System.IO;
using TSCutter.GUI.Utils.Files;

namespace TSCutter.GUI.Models.Media;

/// <summary>试转的结果：可以播放的一小段，以及由它推算的完整输出。换了设置或轨道后不再适用，随即删除。</summary>
/// <param name="EstimatedBytes">完整输出的估算大小；不知道来源时长时为空。</param>
/// <param name="EstimatedTime">完整转码的估算用时；不知道来源时长时为空。</param>
/// <param name="HardwareFailure">自动选择的显卡编码失败、改用软件编码时的原因。</param>
public sealed record TranscodeTrial(string Path, long? EstimatedBytes, TimeSpan? EstimatedTime, string? HardwareFailure)
{
    public const double Seconds = 10;

    // 试转写在系统的临时文件夹中，每个进程一个；播放器还占用着的文件留到以后清理。
    private static readonly string Root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "TSCutter.GUI", "Trials");
    private static readonly string Folder = System.IO.Path.Combine(Root, $"{Environment.ProcessId}-{Guid.NewGuid():N}");

    /// <summary>新的试转文件，名称与正式输出对应，便于在播放器中辨认；网页端只能写在账号的导出文件夹中，得到估算后随即删除。</summary>
    public static string CreatePath(string name, string container)
    {
        if (MediaFileAccess.Current.DefaultOutputDirectory is { } output)
            return System.IO.Path.Combine(output, $".tscutter-trial-{Guid.NewGuid():N}.{container}");
        if (!Directory.Exists(Folder))
        {
            DeleteAbandoned();
            Directory.CreateDirectory(Folder);
        }
        return ClipOutputNaming.UniquePath(Folder, $"{name}_trial.{container}", new HashSet<string>());
    }

    public void Delete() => TryDelete(() => File.Delete(Path));

    /// <summary>退出程序时删除本次的全部试转文件。</summary>
    public static void DeleteAll() => TryDelete(() => Directory.Delete(Folder, recursive: true));

    // 上次没能删除的，隔一天再清理，不影响同时运行的另一个窗口。
    private static void DeleteAbandoned() => TryDelete(() =>
    {
        foreach (var folder in new DirectoryInfo(Root).GetDirectories())
            if (folder.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1))
                TryDelete(() => folder.Delete(recursive: true));
    });

    private static void TryDelete(Action delete)
    {
        try
        {
            delete();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
