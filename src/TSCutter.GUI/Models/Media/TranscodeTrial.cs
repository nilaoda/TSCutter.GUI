using System;
using System.Collections.Generic;
using System.IO;
using TSCutter.Core.IO;

namespace TSCutter.GUI.Models.Media;

/// <summary>
/// 试转的结果：可以播放的一小段，以及由它推算的完整输出。文件与正式输出在同一个文件夹，换了设置或轨道后不再适用，随即删除；
/// 播放器还占用着的到退出程序时再删，仍然不行或程序没有正常退出的，由下次启动清理。
/// </summary>
public sealed class TranscodeTrial
{
    public const double Seconds = 10;

    // 还没有删除的试转文件，只在界面线程访问。
    private static readonly List<TranscodeTrial> Existing = [];
    private readonly IDisposable? record;
    private readonly string[] version;

    /// <param name="path">已经写完的试转文件。</param>
    public TranscodeTrial(string path)
    {
        Path = path;
        version = TemporaryOutputLog.ReadVersion(path);
        record = TemporaryOutputLog.Record(path, isNamed: true);
        Existing.Add(this);
    }

    public string Path { get; }

    /// <summary>完整输出的估算大小；不知道来源时长时为空。</summary>
    public long? EstimatedBytes { get; init; }

    /// <summary>完整转码的估算用时；不知道来源时长时为空。</summary>
    public TimeSpan? EstimatedTime { get; init; }

    /// <summary>自动选择的显卡编码失败、改用软件编码时的原因。</summary>
    public string? HardwareFailure { get; init; }

    public void Delete()
    {
        try
        {
            // 用户可能已经把试转改名留下，原来的名称又有了别的文件。
            if (File.Exists(Path) && TemporaryOutputLog.IsUnchanged(Path, version))
                File.Delete(Path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return;
        }
        Existing.Remove(this);
        record?.Dispose();
    }

    /// <summary>退出程序时删除本次还留着的试转文件。</summary>
    public static void DeleteAll()
    {
        foreach (var trial in Existing.ToArray())
            trial.Delete();
    }
}
