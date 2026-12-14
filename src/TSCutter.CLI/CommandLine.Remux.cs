using System.Collections.Generic;
using System.CommandLine;
using System.Linq;

namespace TSCutter.CLI;

internal sealed partial class CLICommands
{
    private Command AddRemuxCommand(CLIText text)
    {
        var remux = AddCommand("remux", text.String_Remux_Description);
        var remuxInputs = new Option<string[]>("--input")
        {
            Description = text.String_Remux_InputOption,
            HelpName = "file",
            Arity = ArgumentArity.ZeroOrMore
        };
        remuxInputs.Aliases.Add("-i");
        remux.Options.Add(remuxInputs);
        _checks.Add(remuxInputs, (_ => null, true, true));
        var remuxOutput = AddOutput(remux, text.String_Remux_Output);
        var remuxOverwrite = AddOverwrite(remux);
        var ffmpegRoot = AddValueOption(remux, "--ffmpeg-root", text.String_Remux_FFmpegRootOption, "dir", _ => null);
        var remuxTracks = new Option<string[]>("--track")
        {
            Description = text.String_Remux_TrackOption,
            HelpName = "source:stream",
            Arity = ArgumentArity.ZeroOrMore
        };
        remux.Options.Add(remuxTracks);
        _checks.Add(remuxTracks, (value => TryParseTrackReference(value, out _) ? null
            : text.String_Remux_InvalidTrack(value), false, true));
        var remuxSettings = new List<(Option<string[]> Option, TrackProperty Property)>();
        foreach (var (name, property, description, helpName) in new[]
                 {
                     ("--track-language", TrackProperty.Language, text.String_Remux_TrackLanguageOption, "track=code"),
                     ("--track-title", TrackProperty.Title, text.String_Remux_TrackTitleOption, "track=title"),
                     ("--track-delay-ms", TrackProperty.Delay, text.String_Remux_TrackDelayOption, "track=ms"),
                     ("--track-default", TrackProperty.Default, text.String_Remux_TrackDefaultOption, "track=yes|no"),
                     ("--track-forced", TrackProperty.Forced, text.String_Remux_TrackForcedOption, "track=yes|no")
                 })
        {
            var option = new Option<string[]>(name) { Description = description, HelpName = helpName, Arity = ArgumentArity.ZeroOrMore };
            remux.Options.Add(option);
            GroupOptions(property == TrackProperty.Delay ? OptionGroup.AudioDelay : OptionGroup.Tracks, option);
            _checks.Add(option, (value => TryParseTrackSetting(value, property, out _, out _) ? null
                : text.String_Remux_InvalidSetting(name, value, SettingFormat(text, property)), false, true));
            remuxSettings.Add((option, property));
        }
        var remuxConvertSubtitles = new Option<bool>("--convert-subtitles")
        {
            Description = text.String_Remux_ConvertSubtitlesOption,
            Arity = ArgumentArity.Zero
        };
        remux.Options.Add(remuxConvertSubtitles);
        _sectionedHelp.Add(remux);
        GroupOptions(OptionGroup.Input, remuxInputs);
        GroupOptions(OptionGroup.Output, remuxOutput, remuxOverwrite, remuxConvertSubtitles);
        GroupOptions(OptionGroup.Tracks, remuxTracks);
        GroupOptions(OptionGroup.General, ffmpegRoot);
        RemuxSelection? Selection(ParseResult result, out string? error) => RemuxSelection.Create(text,
            (result.GetValue(remuxInputs) ?? []).Length, Given(result, remuxTracks) ? result.GetValue(remuxTracks) ?? [] : null,
            remuxSettings.SelectMany(entry => (result.GetValue(entry.Option) ?? [])
                .Select(value => (entry.Option.Name, entry.Property, value))).ToArray(), out error);
        _commandChecks.Add(remux, result => (result.GetValue(remuxInputs) ?? []).Length == 0 ? null
            : result.GetValue(remuxOverwrite) && !Given(result, remuxOutput) ? text.String_Common_OverwriteNeedsOutput
            : Selection(result, out var error) is null ? error : null);
        remux.SetAction((result, token) => Commands.RemuxAsync(text, result.GetValue(remuxInputs)!, result.GetValue(remuxOutput),
            result.GetValue(ffmpegRoot), result.GetValue(remuxConvertSubtitles), Selection(result, out _)!, JsonResult,
            token, result.GetValue(remuxOverwrite)));
        return remux;
    }
}
