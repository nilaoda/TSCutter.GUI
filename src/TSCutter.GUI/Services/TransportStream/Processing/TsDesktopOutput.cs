using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.GUI.Utils.Files;
using TSCutter.GUI.Utils.TransportStream.Packets;

namespace TSCutter.GUI.Services.TransportStream.Processing;

/// <summary>
/// 桌面端为共用库的过滤与修复写出提供输出：在共用库完成输入检查后，按当前进程的 <see cref="MediaFileAccess"/>
/// （远程工作区限制、覆盖确认）创建目标；写出失败、取消或复检没有改善时删除本次创建的目标，是唯一的清理方。
/// 共用库抛出的包布局异常改用界面语言说明。
/// </summary>
internal static class TsDesktopOutput
{
    private const int BufferSize = TsPacket.Size * 32_768;

    public static async Task<T> WriteAsync<T>(
        string outputPath,
        IEnumerable<string> sources,
        Func<Func<Stream>, Task<T>> write)
    {
        var opened = false;
        try
        {
            return await write(() =>
            {
                var stream = MediaFileAccess.Current.OpenOutput(
                    outputPath, FileMode.Create, FileAccess.Write, FileShare.None,
                    BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan, sources);
                opened = true;
                return stream;
            }).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (opened)
                TryDelete(outputPath);
            if (TsPacketLayoutErrors.TryGet(exception, out var error))
                throw TsPacketLayoutExtensions.Localize(error);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // 清理失败不覆盖原始的写出、验证或取消异常。
        }
    }
}

/// <summary>桌面端按路径过滤写出（保留原调用方式）。</summary>
internal static class TsStreamFilterDesktopExtensions
{
    extension(TsStreamFilterService service)
    {
        public Task<TsFilterResult> FilterAsync(
            string sourcePath,
            string outputPath,
            TsCheckResult catalog,
            TsFilterPlan plan,
            IProgress<TsFilterProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            TsStreamFilterService.ValidateOutputPath(sourcePath, outputPath);
            return TsDesktopOutput.WriteAsync(outputPath, [sourcePath], openOutput =>
                service.FilterAsync(sourcePath, outputPath, openOutput, catalog, plan, progress, cancellationToken));
        }
    }
}
