using System.CommandLine;
using System.IO;
using System.Linq;
using TSCutter.Core.IO;

namespace TSCutter.CLI;

internal sealed partial class CLICommands
{
    private (Command Repair, Command Timeline) AddRepairCommands(CLIText text)
    {
        var repair = AddCommand("repair", text.String_Repair_Description);
        var reference = AddArgument(repair, "reference", text.String_Repair_Reference);
        var donors = new Option<string[]>("--donor")
        {
            Description = text.String_Repair_Donor,
            HelpName = "file",
            Arity = ArgumentArity.ZeroOrMore
        };
        repair.Options.Add(donors);
        _checks.Add(donors, (_ => null, false, true));
        var analyzeOnly = new Option<bool>("--analyze-only") { Description = text.String_Repair_AnalyzeOnlyOption, Arity = ArgumentArity.Zero };
        repair.Options.Add(analyzeOnly);
        var repairOutput = AddOutput(repair, text.String_Repair_OutputOption);
        var repairOverwrite = AddOverwrite(repair);
        var matchLargeGaps = new Option<bool>("--match-large-gaps")
        {
            Description = text.String_Repair_MatchLargeGapsOption,
            Arity = ArgumentArity.Zero
        };
        repair.Options.Add(matchLargeGaps);
        var extend = new Option<bool>("--extend")
        {
            Description = text.String_Repair_ExtendOption,
            Arity = ArgumentArity.Zero
        };
        repair.Options.Add(extend);
        _sectionedHelp.Add(repair);
        GroupOptions(OptionGroup.Input, donors);
        GroupOptions(OptionGroup.Output, repairOutput, repairOverwrite);
        GroupOptions(OptionGroup.Analysis, analyzeOnly, matchLargeGaps, extend);
        _commandChecks.Add(repair, result =>
        {
            var runs = result.GetValue(analyzeOnly) || Given(result, repairOutput);
            if (result.GetValue(analyzeOnly) && Given(result, repairOutput))
                return text.String_Repair_Mode;
            if (result.GetValue(repairOverwrite) && !Given(result, repairOutput))
                return text.String_Common_OverwriteNeedsOutput;
            // 只给参考源与辅助源时列出各自的角色；--match-large-gaps 只用于分析或写出。
            if (!runs && result.GetValue(matchLargeGaps))
                return text.String_Repair_ModeRequiredFor(matchLargeGaps.Name);
            if (!runs && result.GetValue(extend))
                return text.String_Repair_ModeRequiredFor(extend.Name);
            // 分析与修复至少需要一个辅助源。
            if (runs && (result.GetValue(donors) ?? []).Length == 0)
                return text.String_Arguments_MissingOption(donors.Name);
            // 参考源和辅助源须是不同文件；路径按平台规则比较（Windows、macOS 不区分大小写）。
            var inputs = (result.GetValue(donors) ?? []).Prepend(result.GetValue(reference)).OfType<string>()
                .Select(Path.GetFullPath).ToArray();
            for (var index = 1; index < inputs.Length; index++)
            {
                if (inputs.Take(index).Any(previous => MediaFileUtil.PathsEqual(previous, inputs[index])))
                    return text.String_Repair_DuplicateSource(inputs[index]);
            }
            return null;
        });
        repair.SetAction((result, token) => result.GetValue(analyzeOnly) || Given(result, repairOutput)
            ? Commands.RepairAsync(text, result.GetValue(reference)!, result.GetValue(donors) ?? [], result.GetValue(repairOutput),
                result.GetValue(matchLargeGaps), JsonResult, token, result.GetValue(repairOverwrite), result.GetValue(extend))
            : Commands.DescribeFilesAsync(text, (result.GetValue(donors) ?? []).Select(path => (InputRole.Donor, path))
                .Prepend((InputRole.Reference, result.GetValue(reference)!)).ToArray(), JsonResult, token));

        var timeline = AddCommand("timeline", text.String_Timeline_Description);
        var timelineInput = AddArgument(timeline, "input", text.String_Timeline_Input);
        var timelineAnalyzeOnly = new Option<bool>("--analyze-only")
        {
            Description = text.String_Timeline_AnalyzeOnlyOption,
            Arity = ArgumentArity.Zero
        };
        timeline.Options.Add(timelineAnalyzeOnly);
        var timelineOutput = AddOutput(timeline, text.String_Timeline_OutputOption);
        var timelineOverwrite = AddOverwrite(timeline);
        var pcrOnly = new Option<bool>("--pcr-only") { Description = text.String_Timeline_PcrOnlyOption, Arity = ArgumentArity.Zero };
        timeline.Options.Add(pcrOnly);
        _commandChecks.Add(timeline, result =>
        {
            var writes = Given(result, timelineOutput);
            if (result.GetValue(timelineAnalyzeOnly) && writes)
                return text.String_Timeline_Mode;
            if (result.GetValue(timelineOverwrite) && !writes)
                return text.String_Common_OverwriteNeedsOutput;
            // --pcr-only 只决定写出时是否同时修正 PTS/DTS，只分析或只查看时没有意义。
            return result.GetValue(pcrOnly) && !writes ? text.String_Timeline_PcrOnlyNeedsOutput : null;
        });
        timeline.SetAction((result, token) => result.GetValue(timelineAnalyzeOnly) || Given(result, timelineOutput)
            ? Commands.TimelineAsync(text, result.GetValue(timelineInput)!, result.GetValue(timelineOutput),
                result.GetValue(pcrOnly), JsonResult, token, result.GetValue(timelineOverwrite))
            : Commands.DescribeInputAsync(text, result.GetValue(timelineInput)!, InputView.Programs, null,
                JsonResult, token));
        return (repair, timeline);
    }
}
