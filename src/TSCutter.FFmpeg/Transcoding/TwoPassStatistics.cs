using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace TSCutter.FFmpeg.Transcoding;

/// <summary>
/// 软件编码第一遍得到的统计，供第二遍分配码率。x264 与 x265 写在文件中，长视频可达数百兆字节，因此放在输出文件夹的临时目录里；
/// SVT-AV1 的统计较小，保存在内存中。
/// </summary>
internal sealed class TwoPassStatistics : IDisposable
{
    private const string Prefix = ".tscutter-";
    private const string UnfinishedExtension = ".temp";
    private readonly string? directory;
    private readonly IDisposable? record;

    public TwoPassStatistics(string outputDirectory, TranscodeVideoCodec codec)
    {
        if (codec == TranscodeVideoCodec.Av1)
            return;
        directory = Path.Combine(outputDirectory, $"{Prefix}pass-{Guid.NewGuid():N}");
        record = TemporaryOutputLog.Record(directory);
        try
        {
            PrivateOutputDirectory.Create(directory);
        }
        catch
        {
            record?.Dispose();
            throw;
        }
    }

    /// <summary>编码器写出和读取统计的文件；编码器会在同一目录中另建文件，名称以它开头。</summary>
    public string FilePath => Path.Combine(directory!, Prefix + "statistics");

    /// <summary>
    /// 第一遍的编码器关闭后调用。x264 与 x265 先写带 .temp 的文件，关闭时改名，只尝试一次；
    /// 文件恰好被安全软件等程序打开时改名失败，第二遍就找不到统计，由这里补上。
    /// </summary>
    public void Publish()
    {
        if (directory is null)
            return;
        foreach (var file in Directory.GetFiles(directory, "*" + UnfinishedExtension))
            Retry(() => File.Move(file, file[..^UnfinishedExtension.Length], overwrite: true));
    }

    // 其他程序打开文件通常只有一瞬间。
    private static void Retry(Action action)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException && attempt < 20)
            {
                Thread.Sleep(100);
            }
        }
    }

    /// <summary>SVT-AV1 的统计。</summary>
    public string? Text { get; set; }

    public void Dispose()
    {
        if (directory is not null)
        {
            try
            {
                foreach (var file in Directory.GetFiles(directory).Where(file => Path.GetFileName(file).StartsWith(Prefix, StringComparison.Ordinal)))
                    Retry(() => File.Delete(file));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // 留在记录中，下次启动时再清理。
            }
            PrivateOutputDirectory.TryRemoveEmpty(directory);
        }
        record?.Dispose();
    }
}

/// <summary>两遍编码中的一遍。</summary>
internal sealed record VideoTranscodePass(TwoPassStatistics Statistics, bool IsFirst);
