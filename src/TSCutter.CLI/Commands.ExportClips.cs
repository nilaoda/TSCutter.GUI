using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Editing;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Editing.Export;

namespace TSCutter.CLI;

internal static partial class Commands
{
    /// <summary>
    /// 每个片段或每个名称各写一个文件到 <paramref name="outputDirectory"/>，命名见
    /// <see cref="ProjectExportPlanner.TimelineFileOutputs"/>；目标已存在时与其他导出一样须给 --overwrite。
    /// </summary>
    private static async Task<int> ExportTimelineFilesAsync(CLIText text, string projectPath, CutterProject project,
        string outputDirectory, ExportClipSelection selection, TsOutputProcessing processing, string? ffmpegRoot,
        JsonObject? json, CancellationToken token, bool overwrite, MissingTablesMode missingTables)
    {
        var ffmpeg = new FFmpegLoader(text, ffmpegRoot);
        return await ExportTimelineAsync(text, projectPath, project,
            ProjectExportPlanner.TimelineFileOutputs(project, outputDirectory, selection, ffmpeg.Ensure, token), batch: true,
            processing, ffmpegRoot, json, token, overwrite, missingTables, ffmpeg);
    }
}
