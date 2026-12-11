using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Processing;
using System.Text.Json.Nodes;

namespace TSCutter.CLI;

internal static partial class Commands
{
    internal static async Task<int> ConcatAsync(CLIText text, IReadOnlyList<string> sourcePaths, string outputPath,
        TsBinaryMergeMode mode, bool appendUnmatched, JsonObject? json, CancellationToken token,
        IMediaFileAccess? fileAccess = null, bool joinContinuityCounters = false, bool overwrite = false)
    {
        var sources = sourcePaths.Select(Path.GetFullPath).ToArray();
        outputPath = Path.GetFullPath(outputPath);
        if (RejectOutput(text, outputPath, sources, overwrite) is { } rejected)
            return rejected;

        var previousAccess = MediaFileAccessHost.Current;
        MediaFileAccessHost.Current = fileAccess ?? OutputAccess(overwrite);
        var status = new ProgressLine(text);
        var progress = status.Enabled ? new ImmediateProgress<TsBinaryMergeProgress>(value =>
            status.Report("concat", text.String_Concat_Progress, value.Percent)) : null;
        try
        {
            var service = new TsBinaryMergeService();
            TsBinaryMergeAnalysis? analysis = null;
            if (mode != TsBinaryMergeMode.Direct)
            {
                analysis = await service.AnalyzeOverlapsAsync(sources, progress: progress,
                    cancellationToken: token, mode: mode).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (analysis.HasUnmatchedJoins && !appendUnmatched)
                {
                    status.End();
                    foreach (var join in analysis.Joins.Where(join => !join.HasReliableOverlap))
                        CLIConsole.Error(text.String_Concat_UnmatchedJoin(
                            sources[join.PreviousSourceIndex], sources[join.SourceIndex]));
                    return ExitCodes.InvalidInput;
                }
            }

            var result = await service.MergeAsync(new TsBinaryMergeRequest(sources, outputPath, analysis, appendUnmatched, joinContinuityCounters),
                progress, token).ConfigureAwait(false);
            status.End();
            var modeName = mode switch
            {
                TsBinaryMergeMode.ExactOverlap => "exact",
                TsBinaryMergeMode.ContentOverlap => "content",
                _ => "direct"
            };
            if (json is not null)
            {
                json["mode"] = modeName;
                json["sources"] = result.SourceCount;
                json["joins"] = JsonRows(result.Joins.Select((join, index) => (join, index)), entry => new JsonObject
                {
                    ["join"] = entry.index + 1,
                    ["reference"] = sources[entry.join.PreviousSourceIndex],
                    ["current"] = sources[entry.join.SourceIndex],
                    ["skipped_bytes"] = entry.join.BytesSkipped
                });
                json["removed_overlap_bytes"] = result.RemovedOverlapBytes;
                json["unmatched_joins"] = result.UnmatchedJoinCount;
                json["output_bytes"] = result.OutputBytes;
                json["output"] = result.OutputPath;
                return ExitCodes.Success;
            }

            var modeText = mode switch
            {
                TsBinaryMergeMode.ExactOverlap => text.String_Concat_ModeExact,
                TsBinaryMergeMode.ContentOverlap => text.String_Concat_ModeContent,
                _ => text.String_Concat_ModeDirect
            };
            WriteTextField(text.String_Concat_Mode, modeText);
            WriteTextField(text.String_Concat_Sources, Invariant(result.SourceCount));
            for (var index = 0; index < result.Joins.Count; index++)
            {
                var join = result.Joins[index];
                CLIConsole.Heading(text.String_Concat_JoinHeading(index + 1));
                WriteTextField("  " + text.String_Concat_Reference, sources[join.PreviousSourceIndex]);
                WriteTextField("  " + text.String_Concat_Current, sources[join.SourceIndex]);
                WriteTextField("  " + text.String_Concat_SkippedBytes, Invariant(join.BytesSkipped));
            }
            WriteTextField(text.String_Concat_RemovedOverlapBytes, Invariant(result.RemovedOverlapBytes));
            WriteTextField(text.String_Concat_UnmatchedJoins, Invariant(result.UnmatchedJoinCount));
            WriteTextField(text.String_Merge_OutputBytes, Invariant(result.OutputBytes));
            WriteTextField(text.String_Merge_Output, result.OutputPath);
            return ExitCodes.Success;
        }
        catch (MediaOutputConflictException conflict)
        {
            status.End();
            CLIConsole.Error(ConflictMessage(text, conflict.Path, conflict.SameAsSource));
            return ExitCodes.FileError;
        }
        finally
        {
            status.End();
            MediaFileAccessHost.Current = previousAccess;
        }
    }
}
