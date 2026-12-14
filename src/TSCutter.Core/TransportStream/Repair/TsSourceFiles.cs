using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;

namespace TSCutter.Core.TransportStream.Repair;

/// <summary>
/// 按路径读取修复与过滤的输入：经 <see cref="MediaFileUtil.OpenRead"/> 打开，宿主的读取规则（如远程工作区限制）与共享标志同样适用。
/// 只在确实需要按路径重开时使用；包布局不可用时抛出带 <see cref="TsPacketLayoutErrors"/> 标识的异常，由宿主本地化。
/// </summary>
internal static class TsSourceFiles
{
    public static TsPacketLayout DetectLayout(string path, CancellationToken token = default, long startPosition = 0)
    {
        using var input = MediaFileUtil.OpenRead(path);
        return TsPacketLayout.Detect(input, token, startPosition);
    }

    public static async Task<TsCheckResult> AnalyzeAsync(
        TsStreamAnalyzer analyzer,
        string path,
        IProgress<TsCheckProgress>? progress = null,
        CancellationToken cancellationToken = default,
        TsStreamAnalyzeOptions? options = null)
    {
        await using var stream = MediaFileUtil.OpenRead(
            path, TsStreamAnalyzer.ReadBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await analyzer.AnalyzeAsync(stream, path, progress, cancellationToken, options).ConfigureAwait(false);
    }
}
