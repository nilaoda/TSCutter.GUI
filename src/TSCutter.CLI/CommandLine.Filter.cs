using System.CommandLine;
using System.Linq;

namespace TSCutter.CLI;

internal sealed partial class CLICommands
{
    private Command AddFilterCommand(CLIText text)
    {
        var filter = AddCommand("filter", text.String_Filter_Description);
        var filterInput = AddArgument(filter, "input", text.String_Filter_Input);
        var filterOutput = AddOutput(filter, text.String_Parameters_Output);
        var filterOverwrite = AddOverwrite(filter);
        var filterProgram = AddValueOption(filter, "--program", text.String_Filter_ProgramOption, "N",
            value => TryParseProgram(value, out _) ? null : text.String_Merge_InvalidProgram(value));
        var filterPids = new Option<string[]>("--keep-pid")
        {
            Description = text.String_Filter_PidOption,
            HelpName = "PID",
            Arity = ArgumentArity.ZeroOrMore
        };
        filter.Options.Add(filterPids);
        _checks.Add(filterPids, (value => TryParsePid(value, out _) ? null : text.String_Filter_InvalidPid(value), false, true));
        var noServiceInfo = new Option<bool>("--no-service-info")
        {
            Description = text.String_Filter_NoServiceInfoOption,
            Arity = ArgumentArity.Zero
        };
        filter.Options.Add(noServiceInfo);
        _commandChecks.Add(filter, result =>
        {
            if (OutputRequiredFor(result, filterOutput, filterProgram, filterPids, noServiceInfo, filterOverwrite) is { } missing)
                return missing;
            if (!Given(result, filterOutput))
                return null;
            var byPid = Given(result, filterPids);
            if (byPid == Given(result, filterProgram))
                return text.String_Filter_Mode;
            // 节目模式按节目重写服务信息，--no-service-info 只用于 PID 模式。
            return result.GetValue(noServiceInfo) && !byPid ? text.String_Filter_NoServiceInfoNeedsPid : null;
        });
        filter.SetAction((result, token) => Given(result, filterOutput)
            ? Commands.FilterAsync(text, result.GetValue(filterInput)!, result.GetValue(filterOutput)!,
                result.GetValue(filterProgram) is { } number && TryParseProgram(number, out var filterProgramId) ? filterProgramId : null,
                (result.GetValue(filterPids) ?? []).Select(value => TryParsePid(value, out var pid) ? pid : -1).ToArray(),
                result.GetValue(noServiceInfo), JsonResult, token, result.GetValue(filterOverwrite))
            : Commands.DescribeInputAsync(text, result.GetValue(filterInput)!, InputView.ProgramStreams, null,
                JsonResult, token));
        return filter;
    }
}
