using System;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.GUI.Services.TransportStream.Processing;

namespace TSCutter.GUI.Services.TransportStream.Repair;

/// <summary>
/// 桌面端按路径写出多源修复与时间轴修复的结果（保留原调用方式）：先由共用库核对目标不是输入，
/// 再经 <see cref="TsDesktopOutput"/> 按工作区规则创建输出并负责失败清理。
/// </summary>
internal static class TsRepairDesktopExtensions
{
    extension(TsMultiSourceRepairService service)
    {
        public Task<TsRepairOutputResult> OutputAsync(
            TsRepairOutputPlan plan,
            string outputPath,
            IProgress<TsFilterProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            TsMultiSourceRepairService.ValidateOutputPath(plan.Analysis, outputPath);
            return TsDesktopOutput.WriteAsync(outputPath, TsMultiSourceRepairService.GetInputPaths(plan.Analysis),
                openOutput => service.OutputAsync(plan, outputPath, openOutput, progress, cancellationToken));
        }
    }

    extension(TsTimelineRepairService service)
    {
        public Task<TsTimelineRepairResult> RepairAsync(
            TsTimelineRepairAnalysis analysis,
            string outputPath,
            bool synchronizePtsDts,
            IProgress<TsTimelineRepairProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            TsTimelineRepairService.ValidateOutputPath(analysis, outputPath);
            return TsDesktopOutput.WriteAsync(outputPath, [analysis.FilePath],
                openOutput => service.RepairAsync(analysis, outputPath, openOutput, synchronizePtsDts, progress,
                    cancellationToken));
        }
    }
}
