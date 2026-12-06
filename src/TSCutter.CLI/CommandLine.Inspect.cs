using System.CommandLine;
using System.Linq;

namespace TSCutter.CLI;

internal sealed partial class CLICommands
{
    private (Command Probe, Command Audio, Command Info, Command Extract, Command Check) AddInspectCommands(CLIText text)
    {
        var probe = AddCommand("probe", text.String_Probe_Description);
        var probeInput = AddArgument(probe, "input", text.String_Probe_Input);
        var probeRoot = AddValueOption(probe, "--ffmpeg-root", text.String_Remux_FFmpegRootOption, "dir", _ => null);
        var programs = new Option<bool>("--programs") { Description = text.String_Probe_ProgramsOption, Arity = ArgumentArity.Zero };
        probe.Options.Add(programs);
        probe.SetAction((result, token) => Commands.ProbeAsync(text, result.GetValue(probeInput)!,
            result.GetValue(programs), JsonResult, token, result.GetValue(probeRoot)));

        var audio = AddCommand("audio", text.String_Audio_Description);
        var audioInput = AddArgument(audio, "input", text.String_Probe_Input);
        var audioMerge = AddValueOption(audio, "--merge", text.String_Audio_MergeOption, "front,center,surround",
            value => TryParseMergeMapping(value, out _) ? null : text.String_Audio_InvalidMerge(value));
        var audioRoot = AddValueOption(audio, "--ffmpeg-root", text.String_Remux_FFmpegRootOption, "dir", _ => null);
        audio.SetAction((result, token) => Commands.AudioAsync(text, result.GetValue(audioInput)!,
            result.GetValue(audioMerge) is { } mergeText && TryParseMergeMapping(mergeText, out var mapping) ? mapping : null,
            result.GetValue(audioRoot), JsonResult, token));

        var info = AddCommand("mediainfo", text.String_MediaInfo_Description);
        var infoInput = AddArgument(info, "input", text.String_Probe_Input);
        var infoRoot = AddValueOption(info, "--ffmpeg-root", text.String_Remux_FFmpegRootOption, "dir", _ => null);
        info.SetAction((result, token) => Commands.MediaInfoAsync(text, result.GetValue(infoInput)!, result.GetValue(infoRoot), JsonResult, token));

        var extract = AddCommand("extract", text.String_Extract_Description);
        var extractInput = AddArgument(extract, "input", text.String_Parameters_Input);
        var tracks = new Option<string[]>("--pid")
        {
            Description = text.String_Extract_TrackOption,
            HelpName = "PID=path",
            Arity = ArgumentArity.ZeroOrMore
        };
        extract.Options.Add(tracks);
        _checks.Add(tracks, (value => TryParseExtractionTrack(value, out _) ? null
            : text.String_Extract_InvalidTrack(value), false, true));
        var extractOverwrite = AddOverwrite(extract);
        _commandChecks.Add(extract, result => result.GetValue(extractOverwrite) && !Given(result, tracks)
            ? text.String_Extract_OverwriteNeedsPid : null);
        // --pid PID=路径 本身就指定了输出；只给输入时列出节目与 PID。
        extract.SetAction((result, token) => Given(result, tracks)
            ? Commands.ExtractAsync(text, result.GetValue(extractInput)!,
                (result.GetValue(tracks) ?? []).Select(value =>
                {
                    TryParseExtractionTrack(value, out var track);
                    return track!;
                }).ToArray(), JsonResult, token, overwrite: result.GetValue(extractOverwrite))
            : Commands.DescribeInputAsync(text, result.GetValue(extractInput)!, InputView.ProgramStreams, null,
                JsonResult, token));

        var check = AddCommand("check", text.String_Check_Description);
        var checkInput = AddArgument(check, "input", text.String_Parameters_Input);
        check.SetAction((result, token) =>
            Commands.CheckAsync(text, result.GetValue(checkInput)!, JsonResult, token));
        return (probe, audio, info, extract, check);
    }
}
