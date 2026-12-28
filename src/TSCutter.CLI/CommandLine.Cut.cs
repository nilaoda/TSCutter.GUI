using System;
using System.Collections.Generic;
using System.CommandLine;
using System.Linq;
using TSCutter.Core.Media;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Editing.Export;

namespace TSCutter.CLI;

internal sealed partial class CLICommands
{
    private (Command Cut, Command Export, Command Project) AddCutCommands(CLIText text)
    {
        var cut = AddCommand("cut", text.String_Cut_Description);
        var cutInput = AddArgument(cut, "input", text.String_Cut_Input);
        var cutOutput = AddOutput(cut, text.String_Parameters_Output);
        var cutOverwrite = AddOverwrite(cut);
        var cutRanges = new Option<string[]>("--range")
        {
            Description = text.String_Cut_RangeOption,
            HelpName = "start:end",
            Arity = ArgumentArity.ZeroOrMore
        };
        cut.Options.Add(cutRanges);
        _checks.Add(cutRanges, (value => TryParseCutRange(value, out _) ? null : text.String_Cut_InvalidRange(value), false, true));
        var cutRemove = new Option<bool>("--remove") { Description = text.String_Cut_RemoveOption, Arity = ArgumentArity.Zero };
        cut.Options.Add(cutRemove);
        var cutPoints = AddValueOption(cut, "--points", text.String_Cut_PointsOption, "file", _ => null);
        var cutFrameAccurate = new Option<bool>("--frame-accurate")
        {
            Description = text.String_Cut_FrameAccurateOption,
            Arity = ArgumentArity.Zero
        };
        cut.Options.Add(cutFrameAccurate);
        var cutProgram = AddValueOption(cut, "--program", text.String_Merge_ProgramOption, "N",
            value => TryParseProgram(value, out _) ? null : text.String_Merge_InvalidProgram(value));
        var cutVideoPid = AddValueOption(cut, "--video-pid", text.String_Merge_VideoPidOption, "PID",
            value => TryParsePid(value, out _) ? null : text.String_Merge_InvalidPid(value));
        var cutExcludedPids = new Option<string[]>("--exclude-pid")
        {
            Description = text.String_Cut_ExcludePidOption,
            HelpName = "PID",
            Arity = ArgumentArity.ZeroOrMore
        };
        cut.Options.Add(cutExcludedPids);
        _checks.Add(cutExcludedPids, (value => TryParsePid(value, out _) ? null : text.String_Cut_InvalidExcludePid(value), false, true));
        var cutAudioLanguages = new Option<string[]>("--audio-language")
        {
            Description = text.String_Cut_AudioLanguageOption,
            HelpName = "track=code",
            Arity = ArgumentArity.ZeroOrMore
        };
        cut.Options.Add(cutAudioLanguages);
        var cutSubtitleLanguages = new Option<string[]>("--subtitle-language")
        {
            Description = text.String_Cut_SubtitleLanguageOption,
            HelpName = "track=code",
            Arity = ArgumentArity.ZeroOrMore
        };
        cut.Options.Add(cutSubtitleLanguages);
        foreach (var option in new[] { cutAudioLanguages, cutSubtitleLanguages })
            _checks.Add(option, (value => TryParseTrackLanguage(value, out _) ? null
                : text.String_Cut_InvalidTrackLanguage(option.Name, value), false, true));
        var cutAudioDelay = AddValueOption(cut, "--audio-delay-ms", text.String_Cut_AudioDelayOption, "ms",
            value => TryParseAudioDelay(value, out _) ? null
                : text.String_Merge_InvalidAudioDelay(value, -MaximumAudioDelayMs, MaximumAudioDelayMs));
        var cutDolbyE = new Option<string[]>("--dolby-e")
        {
            Description = text.String_Cut_DolbyEOption,
            HelpName = "PID",
            Arity = ArgumentArity.ZeroOrMore
        };
        cut.Options.Add(cutDolbyE);
        _checks.Add(cutDolbyE, (value => TryParsePid(value, out _) ? null : text.String_Cut_InvalidDolbyE(value), false, true));
        var cutDolbyEOutput = new Option<string[]>("--dolby-e-output")
        {
            Description = text.String_Cut_DolbyEOutputOption,
            HelpName = "PID[:group]=codec[,layout][,kbps][,lang]",
            Arity = ArgumentArity.ZeroOrMore
        };
        cut.Options.Add(cutDolbyEOutput);
        _checks.Add(cutDolbyEOutput, (value => DolbyEOutputRequest.TryParse(value, out _) ? null
            : text.String_Cut_InvalidAudioOutput("--dolby-e-output", value), false, true));
        var cutDolbyEKeep = new Option<string[]>("--dolby-e-keep")
        {
            Description = text.String_Cut_DolbyEKeepOption,
            HelpName = "PID",
            Arity = ArgumentArity.ZeroOrMore
        };
        cut.Options.Add(cutDolbyEKeep);
        _checks.Add(cutDolbyEKeep, (value => TryParsePid(value, out _) ? null : text.String_Cut_InvalidDolbyE(value), false, true));
        var cutMerge = AddValueOption(cut, "--merge-stereo", text.String_Cut_MergeStereoOption, "auto|front,center,surround",
            value => value == "auto" || TryParseMergeMapping(value, out _) ? null : text.String_Cut_InvalidMergeStereo(value));
        var cutMergeUnverified = new Option<bool>("--merge-unverified")
        {
            Description = text.String_Cut_MergeUnverifiedOption,
            Arity = ArgumentArity.Zero
        };
        cut.Options.Add(cutMergeUnverified);
        var cutMergeOutput = new Option<string[]>("--merge-output")
        {
            Description = text.String_Cut_MergeOutputOption,
            HelpName = "codec[,layout][,kbps][,lang]",
            Arity = ArgumentArity.ZeroOrMore
        };
        cut.Options.Add(cutMergeOutput);
        _checks.Add(cutMergeOutput, (value => AudioOutputSpec.TryParse(value, out _) ? null
            : text.String_Cut_InvalidAudioOutput("--merge-output", value), false, true));
        var cutMergeKeep = new Option<bool>("--merge-keep")
        {
            Description = text.String_Cut_MergeKeepOption,
            Arity = ArgumentArity.Zero
        };
        cut.Options.Add(cutMergeKeep);
        var cutProcessing = AddProcessingOptions(cut, text);
        var cutMissingTables = AddMissingTablesOption(cut, text);
        _sectionedHelp.Add(cut);
        GroupOptions(OptionGroup.Output, cutOutput, cutOverwrite);
        GroupOptions(OptionGroup.Range, cutRanges, cutRemove, cutPoints, cutFrameAccurate);
        GroupOptions(OptionGroup.Tracks, cutProgram, cutVideoPid, cutExcludedPids, cutAudioLanguages, cutSubtitleLanguages);
        GroupOptions(OptionGroup.AudioDelay, cutAudioDelay);
        GroupOptions(OptionGroup.DolbyE, cutDolbyE, cutDolbyEOutput, cutDolbyEKeep);
        GroupOptions(OptionGroup.StereoMerge, cutMerge, cutMergeUnverified, cutMergeOutput, cutMergeKeep);
        GroupOptions(OptionGroup.Processing, [.. cutProcessing, cutMissingTables]);
        var cutFFmpegRoot = AddValueOption(cut, "--ffmpeg-root", text.String_Remux_FFmpegRootOption, "dir", _ => null);
        GroupOptions(OptionGroup.General, cutFFmpegRoot);
        _commandChecks.Add(cut, result =>
        {
            if (OutputRequiredFor(result, cutOutput, [cutRanges, cutPoints, cutRemove, cutFrameAccurate, cutProgram, cutVideoPid,
                    cutExcludedPids, cutAudioLanguages, cutSubtitleLanguages, cutAudioDelay, cutDolbyE, cutDolbyEOutput, cutDolbyEKeep, cutMerge, cutMergeUnverified,
                    cutMergeOutput, cutMergeKeep, ..cutProcessing, cutMissingTables, cutOverwrite]) is { } missing)
                return missing;
            if (!Given(result, cutOutput))
                return null;
            // 同一轨道只能有一种语言；写法不同（十进制、十六进制）而结果相同时只算一次。
            foreach (var option in new[] { cutAudioLanguages, cutSubtitleLanguages })
                if (ReadLanguages(result, option).GroupBy(entry => entry.Track).FirstOrDefault(track => track.Distinct().Count() > 1) is { } repeated)
                    return text.String_Cut_TrackLanguageRepeated(option.Name, string.Join(", ", repeated.Distinct().Select(entry => entry.Code)));
            // 强制合并只用于明确给出的映射：auto 本身就以分析结论为准。
            if (result.GetValue(cutMergeUnverified) && result.GetValue(cutMerge) is null or "auto")
                return text.String_Cut_MergeUnverifiedNeedsMapping;
            // 合并输出与保留原轨只用于合并；保留杜比 E 原轨只用于要转码的轨道。
            if (result.GetValue(cutMerge) is null && (Given(result, cutMergeOutput) || result.GetValue(cutMergeKeep)))
                return text.String_Cut_MergeOptionNeedsMerge(Given(result, cutMergeOutput) ? "--merge-output" : "--merge-keep");
            var dolbyE = ReadDolbyE(result);
            foreach (var pid in dolbyE.Keep)
                if (!dolbyE.TranscodedPids.Contains(pid))
                    return text.String_Cut_DolbyEKeepNeedsTranscode(FormattableString.Invariant($"0x{pid:X4}"));
            var hasRanges = Given(result, cutRanges);
            if (hasRanges == Given(result, cutPoints))
                return text.String_Cut_RangeSource;
            // 剪辑点文件已保存保留或删除模式与剪辑精度，这两个开关只用于手输的 --range。
            if (result.GetValue(cutRemove) && !hasRanges)
                return text.String_Cut_RemoveNeedsRange;
            return result.GetValue(cutFrameAccurate) && !hasRanges ? text.String_Cut_FrameAccurateNeedsRange : null;
        });
        cut.SetAction((result, token) => Given(result, cutOutput)
            ? Commands.CutAsync(text, result.GetValue(cutInput)!, result.GetValue(cutOutput)!,
                (result.GetValue(cutRanges) ?? []).Select(value => TryParseCutRange(value, out var range) ? range : default).ToArray(),
                result.GetValue(cutRemove), result.GetValue(cutPoints), result.GetValue(cutFrameAccurate),
                result.GetValue(cutProgram) is { } number && TryParseProgram(number, out var programNumber) ? programNumber : null,
                result.GetValue(cutVideoPid) is { } pidText && TryParsePid(pidText, out var pid) ? pid : null,
                (result.GetValue(cutExcludedPids) ?? []).Select(value => TryParsePid(value, out var excluded) ? excluded : -1).ToArray(),
                result.GetValue(cutAudioDelay) is { } delay && TryParseAudioDelay(delay, out var delayMs) ? delayMs : 0,
                ReadDolbyE(result),
                result.GetValue(cutMerge) switch
                {
                    null => null,
                    var given => new MergeRequest(
                        given != "auto" && TryParseMergeMapping(given, out var mapping) ? mapping : null,
                        given != "auto" && result.GetValue(cutMergeUnverified),
                        (result.GetValue(cutMergeOutput) ?? [])
                            .Select(value => AudioOutputSpec.TryParse(value, out var spec) ? spec! : null!).ToArray(),
                        result.GetValue(cutMergeKeep))
                },
                ReadProcessing(result, cutProcessing), result.GetValue(cutFFmpegRoot), JsonResult, token,
                result.GetValue(cutOverwrite), ReadMissingTables(result, cutMissingTables),
                LanguagesByTrack(result, cutAudioLanguages), LanguagesByTrack(result, cutSubtitleLanguages))
            : Commands.DescribeInputAsync(text, result.GetValue(cutInput)!, InputView.Material, result.GetValue(cutFFmpegRoot),
                JsonResult, token));

        static (int Track, string Code)[] ReadLanguages(ParseResult result, Option<string[]> option) => (result.GetValue(option) ?? [])
            .Select(value => TryParseTrackLanguage(value, out var entry) ? entry : default).ToArray();

        static Dictionary<int, string> LanguagesByTrack(ParseResult result, Option<string[]> option) =>
            ReadLanguages(result, option).Distinct().ToDictionary(entry => entry.Track, entry => entry.Code);

        DolbyERequest ReadDolbyE(ParseResult result) => new(
            (result.GetValue(cutDolbyE) ?? []).Select(value => TryParsePid(value, out var pid) ? pid : -1).ToArray(),
            (result.GetValue(cutDolbyEOutput) ?? [])
                .Select(value => DolbyEOutputRequest.TryParse(value, out var request) ? request! : null!).ToArray(),
            (result.GetValue(cutDolbyEKeep) ?? []).Select(value => TryParsePid(value, out var pid) ? pid : -1).Distinct().ToArray());

        var export = AddCommand("export", text.String_Export_Description);
        var exportProject = AddArgument(export, "project", text.String_Export_ProjectArgument);
        var exportOutput = AddOutput(export, text.String_Export_OutputOption);
        var exportQueue = new Option<bool>("--queue") { Description = text.String_Export_QueueOption, Arity = ArgumentArity.Zero };
        export.Options.Add(exportQueue);
        var exportDirectory = AddValueOption(export, "--output-dir", text.String_Export_OutputDirOption, "dir", _ => null);
        var exportSeparate = new Option<bool>("--separate") { Description = text.String_Export_SeparateOption, Arity = ArgumentArity.Zero };
        export.Options.Add(exportSeparate);
        var exportByName = new Option<bool>("--by-name") { Description = text.String_Export_ByNameOption, Arity = ArgumentArity.Zero };
        export.Options.Add(exportByName);
        var exportClips = new Option<string[]>("--clip")
        {
            Description = text.String_Export_ClipOption,
            HelpName = "N[-M][,...]|all",
            Arity = ArgumentArity.ZeroOrMore
        };
        export.Options.Add(exportClips);
        _checks.Add(exportClips, (value => ProjectExportPlanner.IsValidClipChoice(value) ? null : text.String_Export_InvalidClip(value),
            false, true));
        var exportNames = new Option<string[]>("--name")
        {
            Description = text.String_Export_NameOption,
            HelpName = "name",
            Arity = ArgumentArity.ZeroOrMore
        };
        export.Options.Add(exportNames);
        _checks.Add(exportNames, (value => string.IsNullOrWhiteSpace(value) ? text.String_Export_EmptyName : null,
            false, true));
        var exportOverwrite = AddOverwrite(export);
        var exportProcessing = AddProcessingOptions(export, text);
        var exportMissingTables = AddMissingTablesOption(export, text);
        _sectionedHelp.Add(export);
        GroupOptions(OptionGroup.Output, exportOutput, exportSeparate, exportByName, exportQueue, exportDirectory, exportOverwrite);
        GroupOptions(OptionGroup.Range, exportClips, exportNames);
        GroupOptions(OptionGroup.Processing, [.. exportProcessing, exportMissingTables]);
        var exportFFmpegRoot = AddValueOption(export, "--ffmpeg-root", text.String_Remux_FFmpegRootOption, "dir", _ => null);
        GroupOptions(OptionGroup.General, exportFFmpegRoot);
        _commandChecks.Add(export, result =>
        {
            var queue = result.GetValue(exportQueue);
            var files = result.GetValue(exportSeparate) || result.GetValue(exportByName);
            if (new[] { queue, Given(result, exportOutput), result.GetValue(exportSeparate), result.GetValue(exportByName) }
                    .Count(given => given) > 1)
                return text.String_Export_Mode;
            // 只给工程时显示工程摘要；导出用的参数须配合 -o、--queue、--separate 或 --by-name。
            if (!queue && !files && !Given(result, exportOutput) && new Option[] { exportDirectory, exportClips, exportNames }
                    .Concat(exportProcessing).Append(exportMissingTables).Append(exportOverwrite).FirstOrDefault(option => Given(result, option)) is { } exportOption)
                return text.String_Export_ModeRequiredFor(exportOption.Name);
            if (queue && (Given(result, exportClips) || Given(result, exportNames)))
                return text.String_Export_SelectionWithQueue;
            if (files && !Given(result, exportDirectory))
                return text.String_Export_OutputDirRequired;
            return !queue && !files && Given(result, exportDirectory) ? text.String_Export_OutputDirNeedsQueue : null;
        });
        export.SetAction((result, token) =>
            result.GetValue(exportQueue) || Given(result, exportOutput) || result.GetValue(exportSeparate) || result.GetValue(exportByName)
                ? Commands.ExportAsync(text, result.GetValue(exportProject)!, result.GetValue(exportOutput),
                    result.GetValue(exportQueue), result.GetValue(exportDirectory),
                    ReadProcessing(result, exportProcessing), result.GetValue(exportFFmpegRoot), JsonResult, token,
                    result.GetValue(exportOverwrite), ReadMissingTables(result, exportMissingTables),
                    new ExportClipSelection(result.GetValue(exportClips) ?? [], result.GetValue(exportNames) ?? [],
                        result.GetValue(exportByName) ? TimelineExportMode.ByName
                        : result.GetValue(exportSeparate) ? TimelineExportMode.Separate : TimelineExportMode.Merge))
                : Commands.DescribeProjectAsync(text, result.GetValue(exportProject)!, JsonResult, token));

        // 查看工程：与 export 只给工程时相同，也是 MCP read_project 工具的内容。
        var project = AddCommand("project", text.String_Project_Description);
        var projectFile = AddArgument(project, "project", text.String_Export_ProjectArgument);
        project.SetAction((result, token) => Commands.DescribeProjectAsync(text, result.GetValue(projectFile)!, JsonResult, token));
        return (cut, export, project);
    }

    /// <summary>缺少节目表时的处理方式在命令行中的写法，与 <see cref="MissingTablesMode"/> 一一对应。</summary>
    private static readonly (string Name, MissingTablesMode Mode)[] MissingTablesModes =
    [
        ("auto", MissingTablesMode.Auto), ("keep", MissingTablesMode.Keep), ("supplement", MissingTablesMode.Supplement),
        ("current-program", MissingTablesMode.CurrentProgram), ("stop", MissingTablesMode.Stop)
    ];

    /// <summary>添加 --missing-tables：TS 剪辑起点附近缺少节目表时的处理，对应桌面端导出前的选择。</summary>
    private Option<string> AddMissingTablesOption(Command command, CLIText text)
    {
        var names = string.Join(", ", MissingTablesModes.Select(entry => entry.Name));
        return AddValueOption(command, "--missing-tables", text.String_Cut_MissingTablesOption,
            string.Join('|', MissingTablesModes.Select(entry => entry.Name)),
            value => MissingTablesModes.Any(entry => entry.Name == value) ? null
                : text.String_Arguments_InvalidValue(value, "--missing-tables", names));
    }

    private static MissingTablesMode ReadMissingTables(ParseResult result, Option<string> option) =>
        MissingTablesModes.FirstOrDefault(entry => entry.Name == result.GetValue(option), MissingTablesModes[0]).Mode;

    /// <summary>添加 TS 输出处理的开关，顺序与 <see cref="Commands.ProcessingOptions"/> 相同。</summary>
    private static Option<bool>[] AddProcessingOptions(Command command, CLIText text) =>
        Commands.ProcessingOptions.Select(entry =>
        {
            var option = new Option<bool>(entry.Option)
            {
                Description = entry.Flag switch
                {
                    TsOutputProcessing.ZeroStartTime => text.String_Cut_ZeroStartTimeOption,
                    TsOutputProcessing.RemoveNullPackets => text.String_Cut_RemoveNullPacketsOption,
                    _ => text.String_Cut_RemoveStuffingPacketsOption
                },
                Arity = ArgumentArity.Zero
            };
            command.Options.Add(option);
            return option;
        }).ToArray();

    private static TsOutputProcessing ReadProcessing(ParseResult result, Option<bool>[] options) =>
        options.Zip(Commands.ProcessingOptions).Where(pair => result.GetValue(pair.First))
            .Aggregate(TsOutputProcessing.None, (processing, pair) => processing | pair.Second.Flag);
}
