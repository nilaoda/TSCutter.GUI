using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.IO;

namespace TSCutter.Core.TransportStream.Analysis;

/// <summary>按文件路径扫描传输流。</summary>
public static class TsStreamAnalyzerExtensions
{
    extension(TsStreamAnalyzer analyzer)
    {
        /// <summary>经 <see cref="MediaFileUtil.OpenRead"/> 打开文件后扫描，远程工作区的访问限制同样适用。</summary>
        public async Task<TsCheckResult> AnalyzeAsync(
            string filePath,
            IProgress<TsCheckProgress>? progress = null,
            CancellationToken cancellationToken = default,
            TsStreamAnalyzeOptions? options = null)
        {
            await using var stream = MediaFileUtil.OpenRead(
                filePath,
                TsStreamAnalyzer.ReadBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return await analyzer.AnalyzeAsync(stream, filePath, progress, cancellationToken, options)
                .ConfigureAwait(false);
        }
    }
}
