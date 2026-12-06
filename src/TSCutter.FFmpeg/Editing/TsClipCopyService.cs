using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Editing;

namespace TSCutter.FFmpeg.Editing;

internal static class TsClipCopyService
{
    public static async Task CopyToAsync(string sourcePath, Stream output, long start, long end,
        Action<double, long>? progress, CancellationToken token)
    {
        await using var source = MediaFileUtil.OpenRead(sourcePath);
        var layout = TsPacketLayout.Detect(source, token, Math.Max(0, start));
        layout.RequireSupported();
        (start, end) = TsClipRange.Resolve(layout, source.Length, start, end)
            ?? throw new TsClipMergeException(TsClipMergeErrorCode.InvalidRange);
        try
        {
            (start, end) = ByteRangeCopy.ResolveRange(source.Length, start, end);
            await ByteRangeCopy.CopyAsync(source, output, start, end, progress, token).ConfigureAwait(false);
        }
        catch (EndOfStreamException)
        {
            throw new TsClipMergeException(TsClipMergeErrorCode.SourceChanged);
        }
    }

    public static async Task CopyAsync(string sourcePath, string outputPath, long start, long end,
        Action<double, long>? progress, CancellationToken token, ExportTsCheckSession? checkSession = null)
    {
        var layout = await Task.Run(() => TsPacketLayout.Detect(sourcePath, token, Math.Max(0, start)), token).ConfigureAwait(false);
        layout.RequireSupported();
        (start, end) = TsClipRange.Resolve(layout, new FileInfo(sourcePath).Length, start, end)
            ?? throw new TsClipMergeException(TsClipMergeErrorCode.InvalidRange);
        try
        {
            await CopyRangeAsync(sourcePath, outputPath, start, end, progress, token, checkSession)
                .ConfigureAwait(false);
        }
        catch (EndOfStreamException)
        {
            throw new TsClipMergeException(TsClipMergeErrorCode.SourceChanged);
        }
    }

    /// <summary>
    /// 把源文件 [start, end) 的原始字节复制到新输出（end 为 -1 时到文件结尾）。范围不合法时在创建输出之前失败；
    /// 提供检测会话时，写出的字节同时交给检测器。取消或磁盘写满时只删除本次打开的半成品。
    /// </summary>
    public static Task CopyRangeAsync(string sourcePath, string outputPath, long start = 0, long end = -1,
        Action<double, long>? progress = null, CancellationToken cancellationToken = default,
        ExportTsCheckSession? checkSession = null) =>
        Task.Run(() => CopyRangeCoreAsync(sourcePath, outputPath, start, end, progress, cancellationToken, checkSession),
            cancellationToken);

    private static async Task CopyRangeCoreAsync(string sourcePath, string outputPath, long start, long end,
        Action<double, long>? progress, CancellationToken cancellationToken, ExportTsCheckSession? checkSession)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var outputOpened = false;

        try
        {
            await using var sourceStream = MediaFileUtil.OpenRead(sourcePath);
            cancellationToken.ThrowIfCancellationRequested();
            // 范围不合法时在创建输出之前失败，不截断已有文件。
            (start, end) = ByteRangeCopy.ResolveRange(sourceStream.Length, start, end);
            // 提供检测会话时，成功写出的字节交给检测器，不在导出后重读输出文件。
            await using Stream destinationStream = checkSession is null
                ? TsOutputFile.Create(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read, 4096, FileOptions.None, sources: [sourcePath])
                : new TsDetectingWriteStream(
                    TsOutputFile.Create(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read, 4096, FileOptions.None, sources: [sourcePath]), checkSession);

            outputOpened = true;
            await ByteRangeCopy.CopyAsync(sourceStream, destinationStream, start, end, progress, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (outputOpened &&
            (exception is OperationCanceledException || DiskFullErrors.IsDiskFull(exception)))
        {
            // 取消或写满时只清理由本次复制打开的半成品；宿主接管清理时交给宿主。
            try
            {
                MediaFileAccessHost.Current.DiscardOutput(outputPath);
            }
            catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Partial output was not removed: {cleanupError.Message}");
            }
            throw;
        }
    }
}
