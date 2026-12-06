using System.CommandLine;
using System.Linq;
using TSCutter.Core.TransportStream.Processing;

namespace TSCutter.CLI;

internal sealed partial class CLICommands
{
    private (Command Copy, Command Concat, Command Merge) AddBytesCommands(CLIText text)
    {
        var copy = AddCommand("copy-range", text.String_CopyRange_Description);
        var copyInput = AddArgument(copy, "input", text.String_Parameters_Input);
        var copyOutput = AddOutput(copy, text.String_Parameters_Output);
        var copyOverwrite = AddOverwrite(copy);
        var start = AddByteOption(copy, "--start-byte", text.String_CopyRange_StartByte);
        var end = AddByteOption(copy, "--end-byte", text.String_CopyRange_EndByte);
        _commandChecks.Add(copy, result => OutputRequiredFor(result, copyOutput, start, end, copyOverwrite) ??
            (!Given(result, copyOutput) ? null
                : !Given(result, start) ? text.String_Arguments_MissingOption(start.Name)
                : !Given(result, end) ? text.String_Arguments_MissingOption(end.Name) : null));
        copy.SetAction((result, token) => Given(result, copyOutput)
            ? Commands.CopyRangeAsync(text, result.GetValue(copyInput)!, result.GetValue(copyOutput)!,
                ParseByteOffset(result.GetValue(start)!), ParseByteOffset(result.GetValue(end)!), JsonResult, token,
                result.GetValue(copyOverwrite))
            : Commands.DescribeInputAsync(text, result.GetValue(copyInput)!, InputView.Bytes, null, JsonResult,
                token));

        var concat = AddCommand("concat", text.String_Concat_Description);
        var concatInputs = new Argument<string[]>("input")
        {
            Description = text.String_Concat_Inputs,
            Arity = ArgumentArity.ZeroOrMore
        };
        concat.Arguments.Add(concatInputs);
        var concatOutput = AddOutput(concat, text.String_Parameters_Output);
        var concatOverwrite = AddOverwrite(concat);
        var overlap = AddValueOption(concat, "--overlap", text.String_Concat_OverlapOption, "exact|content",
            value => value is "exact" or "content" ? null
                : text.String_Arguments_InvalidValue(value, "--overlap", "exact, content"));
        var appendUnmatched = new Option<bool>("--append-unmatched")
        {
            Description = text.String_Concat_AppendUnmatchedOption,
            Arity = ArgumentArity.Zero
        };
        concat.Options.Add(appendUnmatched);
        var joinCc = new Option<bool>("--join-cc")
        {
            Description = text.String_Concat_JoinCcOption,
            Arity = ArgumentArity.Zero
        };
        concat.Options.Add(joinCc);
        _commandChecks.Add(concat, result => OutputRequiredFor(result, concatOutput, overlap, appendUnmatched, joinCc, concatOverwrite) ??
            (Given(result, concatOutput) && (result.GetValue(concatInputs) ?? []).Length < 2 ? text.String_Concat_TooFewSources
                : result.GetValue(appendUnmatched) && !Given(result, overlap) ? text.String_Concat_AppendNeedsOverlap : null));
        concat.SetAction((result, token) => Given(result, concatOutput)
            ? Commands.ConcatAsync(text, result.GetValue(concatInputs)!, result.GetValue(concatOutput)!,
                result.GetValue(overlap) switch
                {
                    "exact" => TsBinaryMergeMode.ExactOverlap,
                    "content" => TsBinaryMergeMode.ContentOverlap,
                    _ => TsBinaryMergeMode.Direct
                }, result.GetValue(appendUnmatched), JsonResult, token,
                joinContinuityCounters: result.GetValue(joinCc), overwrite: result.GetValue(concatOverwrite))
            : Commands.DescribeFilesAsync(text, (result.GetValue(concatInputs) ?? [])
                .Select(path => (InputRole.Part, path)).ToArray(), JsonResult, token));

        var merge = AddCommand("merge", text.String_Merge_Description);
        var mergeInput = AddArgument(merge, "input", text.String_Parameters_Input);
        var mergeOutput = AddOutput(merge, text.String_Parameters_Output);
        var mergeOverwrite = AddOverwrite(merge);
        var ranges = new Option<string[]>("--segment")
        {
            Description = text.String_Merge_Range,
            HelpName = text.String_Merge_SegmentPlaceholder,
            Arity = ArgumentArity.ZeroOrMore
        };
        merge.Options.Add(ranges);
        _checks.Add(ranges, (value => TryParseRange(value, out _) ? null : text.String_Merge_InvalidRangeArgument(value),
            false, true));
        var videoPid = AddValueOption(merge, "--video-pid", text.String_Merge_VideoPidOption, "PID",
            value => TryParsePid(value, out _) ? null : text.String_Merge_InvalidPid(value));
        var program = AddValueOption(merge, "--program", text.String_Merge_ProgramOption, "N",
            value => TryParseProgram(value, out _) ? null : text.String_Merge_InvalidProgram(value));
        var audioDelay = AddValueOption(merge, "--audio-delay-ms", text.String_Merge_AudioDelayOption, "ms",
            value => TryParseAudioDelay(value, out _) ? null
                : text.String_Merge_InvalidAudioDelay(value, -MaximumAudioDelayMs, MaximumAudioDelayMs));
        _sectionedHelp.Add(merge);
        GroupOptions(OptionGroup.Output, mergeOutput, mergeOverwrite);
        GroupOptions(OptionGroup.Range, ranges);
        GroupOptions(OptionGroup.Tracks, videoPid, program);
        GroupOptions(OptionGroup.AudioDelay, audioDelay);
        _commandChecks.Add(merge, result => OutputRequiredFor(result, mergeOutput, ranges, videoPid, program, audioDelay, mergeOverwrite) ??
            (Given(result, mergeOutput) && !Given(result, ranges) ? text.String_Arguments_MissingOption(ranges.Name) : null));
        merge.SetAction((result, token) => Given(result, mergeOutput)
            ? Commands.MergeAsync(text, result.GetValue(mergeInput)!, result.GetValue(mergeOutput)!,
                (result.GetValue(ranges) ?? []).Select(value => TryParseRange(value, out var range) ? range : default).ToArray(),
                result.GetValue(videoPid) is { } pid && TryParsePid(pid, out var parsed) ? parsed : null,
                result.GetValue(program) is { } number && TryParseProgram(number, out var programNumber) ? programNumber : null,
                result.GetValue(audioDelay) is { } delay && TryParseAudioDelay(delay, out var delayMs) ? delayMs : 0,
                JsonResult, token, result.GetValue(mergeOverwrite))
            : Commands.DescribeInputAsync(text, result.GetValue(mergeInput)!, InputView.Programs, null, JsonResult,
                token));
        return (copy, concat, merge);
    }
}
