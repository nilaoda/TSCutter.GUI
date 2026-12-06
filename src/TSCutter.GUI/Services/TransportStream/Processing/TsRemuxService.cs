using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Processing;
using TSCutter.GUI.Utils.Files;

namespace TSCutter.GUI.Services.TransportStream.Processing;

public sealed class TsRemuxService
{
    /// <summary>
    /// 先写入输出目录中的临时文件，成功后才替换目标：写出失败、取消或中途发现节目表变化时，已有的同名文件保持不变。
    /// </summary>
    public async Task<TsRemuxResult> RemuxAsync(
        string sourcePath,
        string outputPath,
        TsCheckResult catalog,
        TsRemuxConfiguration configuration,
        IProgress<TsRemuxProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        outputPath = Path.GetFullPath(outputPath);
        if (MediaFileUtil.ConflictsWithSource(outputPath, Path.GetFullPath(sourcePath)))
            throw new TsRemuxException(TsRemuxErrorCode.SameFile);
        var access = MediaFileAccess.Current;
        access.DemandOutput(outputPath);
        if (Path.Exists(outputPath) && !access.CanOverwrite(outputPath))
            throw access.OutputConflict(outputPath, new IOException("The output file already exists."));
        var sourceLayout = await Task.Run(() => TsPacketLayout.Detect(sourcePath, cancellationToken, Math.Max(0, catalog.SyncOffset)), cancellationToken)
            .ConfigureAwait(false);
        sourceLayout.EnsureSupported(standardOnly: true);
        var plan = new TsRemuxEngine().BuildPlan(catalog, configuration);

        var temporaryPath = Path.Combine(Path.GetDirectoryName(outputPath)!, $".ts-remux-{Guid.NewGuid():N}.tmp");
        var result = await TsRemuxEngine.WriteAsync(sourcePath, temporaryPath, plan, access, progress, cancellationToken,
            TsHevcTransferEditor.Create(plan)).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            access.PublishOutput(temporaryPath, outputPath, overwrite: !access.IsRestricted);
            return result;
        }
        catch
        {
            TsRemuxEngine.DiscardFailedOutput(access, temporaryPath);
            throw;
        }
    }
}
