using System;
using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Invocation;
using System.CommandLine.Parsing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.Editing;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Processing;

namespace TSCutter.CLI;

/// <summary>
/// 一种语言下的命令树。解析和命令分派由 System.CommandLine 完成；帮助和参数诊断按符号结构生成，
/// 使用本次调用选定的语言，不依赖库文案所需的线程文化。
/// </summary>
internal sealed partial class CLICommands
{
    private readonly CLIText _text;
    // 取值选项的检查：返回诊断文本，取值有效时返回 null。必填由这里判断，不交给库，避免库生成诊断文本。
    // 可重复的选项每次出现带一个取值，逐个检查。
    private readonly Dictionary<Option, (Func<string, string?> Check, bool Required, bool Repeatable)> _checks = [];
    // 涉及多个选项的命令级检查。
    private readonly Dictionary<Command, Func<ParseResult, string?>> _commandChecks = [];
    private readonly (string Heading, (Command Command, string Summary)[] Commands)[] _helpGroups;

    internal CLICommands(CLIText text)
    {
        _text = text;
        Root = new RootCommand(text.String_App_Description + Environment.NewLine + text.String_App_ExitCodes)
        {
            TreatUnmatchedTokensAsErrors = false
        };
        Help = Root.Options.OfType<HelpOption>().Single();
        Help.Description = text.String_Help_Description;
        Help.Action = new LocalizedHelpAction(this);
        // 库自带的版本选项输出程序集的信息版本（含提交号），换成只输出发布版本号的本地化选项。
        Root.Options.Remove(Root.Options.OfType<VersionOption>().Single());
        Version = new Option<bool>("--version")
        {
            Description = text.String_Help_Version,
            Arity = ArgumentArity.Zero,
            Action = new VersionAction()
        };
        Language = AddValueOption(Root, "--lang", text.String_Parameters_Lang, string.Join('|', CLILanguages.OptionValues),
            value => CLILanguages.FromOption(value) is null
                ? text.String_Arguments_InvalidValue(value, "--lang", string.Join(", ", CLILanguages.OptionValues))
                : null);
        Language.Recursive = true;
        Format = AddValueOption(Root, "--format", text.String_Parameters_Format, "text|json",
            value => value is "text" or "json" ? null : text.String_Arguments_InvalidValue(value, "--format", "text, json"));
        Format.Recursive = true;
        Color = AddValueOption(Root, "--color", text.String_Parameters_Color, "auto|always|never",
            value => value is "auto" or "always" or "never"
                ? null
                : text.String_Arguments_InvalidValue(value, "--color", "auto, always, never"));
        Color.Recursive = true;
        Progress = AddValueOption(Root, "--progress", text.String_Parameters_Progress, "auto|plain|json|never",
            value => CLIProgress.Parse(value) is null
                ? text.String_Arguments_InvalidValue(value, "--progress", "auto, plain, json, never")
                : null);
        Progress.Recursive = true;
        ProgressOutput = AddValueOption(Root, "--progress-output", text.String_Parameters_ProgressOutput, "file", _ => null);
        ProgressOutput.Recursive = true;
        Root.Options.Add(Version);
        GroupOptions(OptionGroup.General, Language, Format, Color, Progress, ProgressOutput, Version, Help);
        // 未指定命令时显示帮助并按参数错误退出。
        Root.SetAction(result => ShowUsageError(result, []));

        var (probe, audio, info, extract, check) = AddInspectCommands(text);
        var (copy, concat, merge) = AddBytesCommands(text);
        var remux = AddRemuxCommand(text);
        var (repair, timeline) = AddRepairCommands(text);
        var filter = AddFilterCommand(text);
        var (cut, export, project) = AddCutCommands(text);
        var transcode = AddTranscodeCommand(text);
        var edit = AddEditCommand();
        var snapshot = AddSnapshotCommand(text);
        var mcp = AddMcpCommand(text);

        _helpGroups =
        [
            (text.String_Help_GroupInspect, [(probe, text.String_Probe_Summary), (info, text.String_MediaInfo_Summary),
                (audio, text.String_Audio_Summary), (check, text.String_Check_Summary),
                (snapshot, text.String_Snapshot_Summary)]),
            (text.String_Help_GroupEdit, [(cut, text.String_Cut_Summary), (export, text.String_Export_Summary),
                (project, text.String_Project_Summary),                 (concat, text.String_Concat_Summary), (remux, text.String_Remux_Summary),
                (transcode, text.String_Transcode_Summary), (mcp, text.String_Mcp_Summary)]),
            (text.String_Help_GroupTransport, [(filter, text.String_Filter_Summary), (extract, text.String_Extract_Summary),
                (copy, text.String_CopyRange_Summary), (merge, text.String_Merge_Summary), (edit, text.String_Edit_Summary)]),
            (text.String_Help_GroupRepair, [(repair, text.String_Repair_Summary), (timeline, text.String_Timeline_Summary)])
        ];

        // 内置 FFmpeg 或不含 FFmpeg 的构建不查找运行库目录：--ffmpeg-root 只在开发构建的帮助中出现，传入时照常解析。
        if (TSCutter.FFmpeg.FFmpegNativeBootstrapper.IsStaticallyLinked || TSCutter.FFmpeg.FFmpegNativeBootstrapper.IsExcluded)
            foreach (var option in Root.Subcommands.SelectMany(command => command.Options).Where(option => option.Name == "--ffmpeg-root"))
                option.Hidden = true;
    }

    internal RootCommand Root { get; }
    internal HelpOption Help { get; }
    internal Option<bool> Version { get; }
    internal Option<string> Language { get; }
    internal Option<string> Format { get; }
    internal Option<string> Color { get; }
    internal Option<string> Progress { get; }
    internal Option<string> ProgressOutput { get; }

    /// <summary>
    /// 进度的输出方式：--progress 优先，其次是环境变量 TSCUTTER_PROGRESS（无法识别的取值不予理会），都没有时为 auto。
    /// 指定了 --progress-output 时，auto 按 json 处理；环境变量的 never 也按 json 处理，命令行上写明的 --progress-output 优先。
    /// </summary>
    internal ProgressMode ReadProgressMode(ParseResult result)
    {
        var toFile = ReadProgressOutput(result) is not null;
        if ((result.GetResult(Progress)?.Tokens is [var token] ? CLIProgress.Parse(token.Value) : null) is { } chosen)
            return chosen == ProgressMode.Auto && toFile ? ProgressMode.Json : chosen;
        var environment = CLIProgress.Parse(Environment.GetEnvironmentVariable(CLIProgress.EnvironmentVariable));
        if (toFile)
            return environment == ProgressMode.Plain ? ProgressMode.Plain : ProgressMode.Json;
        return environment ?? ProgressMode.Auto;
    }

    internal string? ReadProgressOutput(ParseResult result) =>
        result.GetResult(ProgressOutput)?.Tokens is [var token] ? token.Value : null;

    /// <summary>
    /// 命令行上的其他取值中与进度输出是同一文件的那个，例如误把输入视频或 -o 的目标写成了 --progress-output；没有时为 null。
    /// 进度输出会先清空，因此不能是命令读写的文件。
    /// </summary>
    internal string? ProgressOutputConflict(ParseResult result, string progressPath)
    {
        // Windows 的命名管道等设备路径不是命令读写的文件；查询它的属性会占用管道实例，使随后的打开失败，因此不检查。
        if (OperatingSystem.IsWindows() && IsWindowsDevicePath(progressPath))
            return null;
        var own = result.GetResult(ProgressOutput)?.Tokens is [var mine] ? mine : null;
        foreach (var token in result.Tokens)
        {
            if (token.Type != TokenType.Argument || ReferenceEquals(token, own) || token.Value.Length == 0)
                continue;
            try
            {
                if (MediaFileUtil.PathsEqual(Path.GetFullPath(progressPath), Path.GetFullPath(token.Value)))
                    return token.Value;
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException
                                                  or UnauthorizedAccessException)
            {
                // 不是路径的取值（例如时间范围）不可能与进度输出相同。
            }
        }
        return null;
    }

    /// <summary>\\.\ 开头的设备路径（例如 \\.\pipe\名称），或 \\?\pipe\ 形式的命名管道。</summary>
    private static bool IsWindowsDevicePath(string path)
    {
        var normalized = path.Replace('/', '\\');
        return normalized.StartsWith(@"\\.\", StringComparison.Ordinal) ||
               normalized.StartsWith(@"\\?\pipe\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>--color 的取值；未给出或取值无效时按 auto 处理，无效取值另由参数检查报告。</summary>
    internal ColorMode ReadColorMode(ParseResult result) => result.GetResult(Color)?.Tokens is [var token]
        ? token.Value switch
        {
            "always" => ColorMode.Always,
            "never" => ColorMode.Never,
            _ => ColorMode.Auto
        }
        : ColorMode.Auto;

    private System.Text.Json.Nodes.JsonObject? JsonResult => JsonOutput?.Result;

    internal void PrepareJson(ParseResult result)
    {
        var command = result.CommandResult.Command;
        if (command != Root && result.Action?.ClearsParseErrors != true && result.GetValue(Format) == "json")
            JsonOutput = new CLIJsonOutput(command.Name);
    }

    internal CLIJsonOutput? JsonOutput { get; private set; }

    private Command AddCommand(string name, string description)
    {
        var command = new Command(name, description) { TreatUnmatchedTokensAsErrors = false };
        Root.Subcommands.Add(command);
        return command;
    }

    /// <summary>位置参数允许缺省，缺少时由 <see cref="Validate"/> 报告。</summary>
    private Argument<string> AddArgument(Command command, string name, string description)
    {
        var argument = new Argument<string>(name) { Description = description, Arity = ArgumentArity.ZeroOrOne };
        command.Arguments.Add(argument);
        return argument;
    }

    /// <summary>单文件输出：-o/--output。不给时命令只显示输入的信息，给了作业参数却缺少输出时由命令检查报告。</summary>
    private Option<string> AddOutput(Command command, string description)
    {
        var output = AddValueOption(command, "--output", description, "file", _ => null);
        output.Aliases.Add("-o");
        _outputs.Add(output);
        return output;
    }

    private readonly HashSet<Option> _outputs = [];

    /// <summary>--overwrite：输出已存在时替换，规则与桌面端确认替换后相同（见 <see cref="Commands.OutputAccess"/>）。</summary>
    private Option<bool> AddOverwrite(Command command)
    {
        var overwrite = new Option<bool>("--overwrite") { Description = _text.String_Common_OverwriteOption, Arity = ArgumentArity.Zero };
        command.Options.Add(overwrite);
        return overwrite;
    }

    /// <summary>当前命令的 -o 所在目录不存在时返回该目录，供执行前报告；否则返回 null。</summary>
    internal string? MissingOutputDirectory(ParseResult result)
    {
        foreach (var option in result.CommandResult.Command.Options.Where(_outputs.Contains))
        {
            if (result.GetResult(option) is not { Implicit: false, Tokens: [var token] } || token.Value.Length == 0)
                continue;
            var directory = Path.GetDirectoryName(Path.GetFullPath(token.Value));
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                return directory;
        }
        return null;
    }

    /// <summary>选项是否在命令行上出现。</summary>
    private static bool Given(ParseResult result, Option option) => result.GetResult(option) is { Implicit: false };

    /// <summary>
    /// 没有 -o 却给了作业参数：返回列出这些参数的诊断，在执行前按参数错误报告；给了 -o 或没有作业参数时返回 null。
    /// </summary>
    private string? OutputRequiredFor(ParseResult result, Option output, params Option[] jobOptions)
    {
        if (Given(result, output))
            return null;
        var given = jobOptions.Where(option => Given(result, option)).Select(option => option.Name).ToArray();
        return given.Length == 0 ? null : _text.String_Arguments_OutputRequiredFor(string.Join(", ", given));
    }

    /// <summary>取值选项允许缺少取值，库只收集令牌，取值和必填检查由 <see cref="Validate"/> 完成。</summary>
    private Option<string> AddValueOption(Command command, string name, string description, string helpName,
        Func<string, string?> check, bool required = false)
    {
        var option = new Option<string>(name)
        {
            Description = description,
            HelpName = helpName,
            Arity = ArgumentArity.ZeroOrOne
        };
        command.Options.Add(option);
        _checks.Add(option, (check, required, false));
        return option;
    }

    private Option<string> AddByteOption(Command command, string name, string description) =>
        AddValueOption(command, name, description, "N",
            value => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _)
                ? null
                : _text.String_Arguments_NonNegative(name));

    /// <summary>按解析结果的符号结构检查参数，返回选定语言的诊断。</summary>
    internal List<string> Validate(ParseResult result)
    {
        var errors = new List<string>();
        var command = result.CommandResult.Command;
        // remux 的每个输入都用 -i：多出的裸路径给出专门的提示。未知选项之后的非选项令牌视为它的取值，不再单独报告；
        // 顶层的未知命令之后的令牌属于该命令，同样不报告。
        var previousUnknownOption = false;
        foreach (var token in result.UnmatchedTokens)
        {
            var isOption = token is ['-', ..];
            if (!isOption && previousUnknownOption)
            {
                previousUnknownOption = false;
                continue;
            }
            previousUnknownOption = isOption;
            if (command.Name == "remux" && !isOption)
                errors.Add(_text.String_Remux_BareInput(token));
            else
            {
                errors.Add(UnknownToken(command, token));
                if (command == Root && !isOption)
                    break;
            }
        }
        var unknownTokens = errors.Count > 0;
        foreach (var argument in command.Arguments)
        {
            var tokens = result.GetResult(argument)?.Tokens;
            if (tokens is not { Count: > 0 })
                errors.Add(_text.String_Arguments_MissingArgument($"<{argument.Name}>"));
            // 未定义的选项会按位置落入参数；以 - 开头的取值按未知选项报告，这类文件名可写成 ./-name。
            else
                errors.AddRange(tokens.Select(token => token.Value).Where(value => value is ['-', _, ..])
                    .Select(value => UnknownToken(command, value)));
        }
        foreach (var (option, (check, required, repeatable)) in _checks)
        {
            if (!option.Recursive && !command.Options.Contains(option))
                continue;
            var found = result.GetResult(option) is { Implicit: false } value ? value : null;
            if (found is null)
            {
                if (required)
                    errors.Add(_text.String_Arguments_MissingOption(option.Name));
            }
            else if (found.Tokens.Count < found.IdentifierTokenCount)
                errors.Add(_text.String_Arguments_MissingValue(option.Name));
            else if (!repeatable && (found.IdentifierTokenCount > 1 || found.Tokens.Count > 1))
                errors.Add(_text.String_Arguments_SingleValue(option.Name));
            else
                errors.AddRange(found.Tokens.Select(token => check(token.Value)).OfType<string>());
        }
        // 有拼错的选项时，命令级检查（例如缺少 --range）多半由它引起，只报告拼错的选项。
        if (!unknownTokens && _commandChecks.TryGetValue(command, out var commandCheck) && commandCheck(result) is { } commandError)
            errors.Add(commandError);
        // 以上检查覆盖当前命令树会出现的解析错误；库仍报告其他错误时原样输出，避免当作有效参数执行。
        if (errors.Count == 0)
            errors.AddRange(result.Errors.Select(error => error.Message));
        return errors;
    }

    /// <summary>
    /// 把诊断写到标准错误，并提示查看帮助的命令，返回参数错误退出码。没有诊断时（例如只输入 tscutter）写出当前命令的帮助。
    /// </summary>
    internal int ShowUsageError(ParseResult result, IReadOnlyList<string> errors)
    {
        var output = Console.Error;
        var command = result.CommandResult.Command;
        var hint = _text.String_Help_UsageHint(command == Root ? "tscutter --help" : $"tscutter {command.Name} --help");
        // json 进度写到标准错误时，标准错误只写 JSON 行：不显示帮助，用法提示作为说明。
        if (CLIProgress.JsonDiagnostics)
        {
            if (errors.Count == 0)
                CLIConsole.Error(hint);
            foreach (var error in errors)
                CLIConsole.Error(error);
            if (errors.Count > 0)
                CLIConsole.Notice(hint);
            return ExitCodes.InvalidArguments;
        }
        if (errors.Count == 0)
        {
            WriteHelp(output, command, HelpWidth(Console.IsErrorRedirected), CLIStyle.Enabled(error: true));
            return ExitCodes.InvalidArguments;
        }
        foreach (var error in errors)
            CLIConsole.Error(error);
        output.WriteLine(CLIStyle.Paint(hint, Tone.Muted, error: true));
        return ExitCodes.InvalidArguments;
    }

    /// <summary>未知的选项或命令；与已有名称只差一两处输入错误时附上建议。</summary>
    private string UnknownToken(Command command, string token)
    {
        var isOption = token is ['-', ..];
        var typed = isOption ? token.Split('=', 2)[0] : token;
        IEnumerable<string> candidates = isOption
            ? command.Options.Concat(command == Root ? [] : Root.Options.Where(option => option.Recursive))
                .Where(option => !option.Hidden).SelectMany(option => option.Aliases.Prepend(option.Name)).Where(name => name.StartsWith("--", StringComparison.Ordinal))
            : command == Root ? Root.Subcommands.Select(subcommand => subcommand.Name) : [];
        var core = typed.TrimStart('-').Length;
        var best = candidates.Distinct()
            .Select(name => (Name: name, Distance: EditDistance(typed, name)))
            .Where(candidate => candidate.Distance > 0 && candidate.Distance <= Math.Min(2, Math.Max(1, core / 3)))
            .OrderBy(candidate => candidate.Distance).FirstOrDefault();
        return best.Name is { } suggestion
            ? _text.String_Arguments_UnknownTokenSuggestion(token, suggestion)
            : _text.String_Arguments_UnknownToken(token);
    }

    /// <summary>不区分大小写的编辑距离，相邻两个字符互换计为一处。</summary>
    private static int EditDistance(string a, string b)
    {
        a = a.ToLowerInvariant();
        b = b.ToLowerInvariant();
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++)
            d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++)
            d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
        for (var j = 1; j <= b.Length; j++)
        {
            var cost = a[i - 1] == b[j - 1] ? 0 : 1;
            d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
            if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
        }
        return d[a.Length, b.Length];
    }

}

internal static class CommandLine
{
    internal static async Task<int> RunAsync(string[] args, CancellationToken token)
    {
        // help <command> 是 --help 的位置参数别名。
        if (args is ["help", ..])
            args = [.. args[1..], "--help"];
        var parser = new ParserConfiguration { ResponseFileTokenReplacer = null };

        // --lang 可以写在子命令前后：先用英文命令树取出它的值，再按选定语言构建帮助和诊断文本。
        var english = new CLICommands(CLIText.For(CLILanguage.English));
        var requested = english.Root.Parse(args, parser).GetResult(english.Language)?.Tokens is [var token0]
            ? token0.Value
            : null;
        var text = CLIText.For(CLILanguages.Resolve(requested, CLILanguages.ReadSystemTag));
        var commands = new CLICommands(text);
        var parsed = commands.Root.Parse(args, parser);
        CLIStyle.Configure(commands.ReadColorMode(parsed));
        // 进度写到标准错误且为 json 时，从参数检查起诊断就写成 JSON 行；--progress-output 的文件在检查通过后打开。
        var progressMode = commands.ReadProgressMode(parsed);
        var progressPath = commands.ReadProgressOutput(parsed);
        var jsonDiagnostics = progressMode == ProgressMode.Json && progressPath is null;
        CLIProgress.Configure(progressMode, null, jsonDiagnostics);
        var settings = new InvocationConfiguration { EnableDefaultExceptionHandler = false, ProcessTerminationTimeout = null };
        TextWriter? progressOutput = null;
        try
        {
            if (parsed.Action?.ClearsParseErrors != true)
            {
                var errors = commands.Validate(parsed);
                if (errors.Count > 0)
                    return commands.ShowUsageError(parsed, errors);
                if (commands.MissingOutputDirectory(parsed) is { } missing)
                {
                    CLIConsole.Error(text.String_Common_OutputDirectoryMissing(missing));
                    return ExitCodes.FileError;
                }
                if (progressPath is not null)
                {
                    if (progressMode == ProgressMode.Never)
                        return commands.ShowUsageError(parsed, [text.String_Progress_OutputNeedsProgress]);
                    if (commands.ProgressOutputConflict(parsed, progressPath) is { } conflict)
                        return commands.ShowUsageError(parsed, [text.String_Progress_OutputIsCommandFile(conflict)]);
                    if (OpenProgressOutput(progressPath, text) is not { } opened)
                        return ExitCodes.FileError;
                    progressOutput = opened;
                    CLIProgress.Configure(progressMode, progressOutput, jsonDiagnostics);
                }
            }
            commands.PrepareJson(parsed);
            return await parsed.InvokeAsync(settings, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            CLIConsole.Warning(text.String_Common_Cancelled);
            return ExitCodes.Cancelled;
        }
        catch (EndOfStreamException)
        {
            CLIConsole.Error(text.String_Common_SourceShortened);
            return ExitCodes.FileError;
        }
        catch (TsClipMergeException exception)
        {
            // 源文件在合并途中变化归为文件错误，其余为输入或区间无效。
            CLIConsole.Error(exception.Code switch
            {
                TsClipMergeErrorCode.SourceChanged => text.String_Merge_SourceChanged,
                TsClipMergeErrorCode.NoSync => text.String_Transport_Layout_NoSync,
                TsClipMergeErrorCode.AudioDelayTracksUnavailable => exception.Arguments is [int target]
                    ? text.String_Merge_AudioDelayTracksUnavailable(target)
                    : text.String_Merge_AudioDelayTracksUnknown,
                _ => text.String_Merge_InvalidRange
            });
            return exception.Code == TsClipMergeErrorCode.SourceChanged ? ExitCodes.FileError : ExitCodes.InvalidInput;
        }
        catch (TsBinaryMergeException exception)
        {
            var path = exception.Arguments.FirstOrDefault()?.ToString() ?? "";
            CLIConsole.Error(exception.Code switch
            {
                TsBinaryMergeErrorCode.TooFewSources => text.String_Concat_TooFewSources,
                TsBinaryMergeErrorCode.SourceMissing => text.String_Concat_SourceMissing(path),
                TsBinaryMergeErrorCode.SourceChanged => text.String_Concat_SourceChanged(path),
                TsBinaryMergeErrorCode.InvalidPacketStructure => text.String_Concat_InvalidStructure(path),
                TsBinaryMergeErrorCode.OutputMatchesSource => text.String_Common_SameFile,
                TsBinaryMergeErrorCode.AnalysisSourceMismatch => text.String_Concat_AnalysisMismatch,
                TsBinaryMergeErrorCode.AnalysisRequired => text.String_Concat_AnalysisRequired,
                TsBinaryMergeErrorCode.InvalidAnalysis => text.String_Concat_InvalidAnalysis,
                _ => text.String_Concat_Unmatched
            });
            return exception.Code switch
            {
                TsBinaryMergeErrorCode.TooFewSources => ExitCodes.InvalidArguments,
                TsBinaryMergeErrorCode.SourceMissing or TsBinaryMergeErrorCode.SourceChanged or
                    TsBinaryMergeErrorCode.OutputMatchesSource or TsBinaryMergeErrorCode.AnalysisSourceMismatch => ExitCodes.FileError,
                _ => ExitCodes.InvalidInput
            };
        }
        catch (TsEsExtractionException exception)
        {
            var detail = exception.Arguments.FirstOrDefault()?.ToString() ?? "";
            CLIConsole.Error(exception.Code switch
            {
                TsEsExtractionErrorCode.NoOutputs => text.String_Arguments_MissingOption("--pid"),
                TsEsExtractionErrorCode.DuplicatePid => text.String_Extract_DuplicatePid(detail),
                TsEsExtractionErrorCode.DuplicateOutputPath => text.String_Export_DuplicateOutput(detail),
                TsEsExtractionErrorCode.SameAsSource => text.String_Common_SameFile,
                TsEsExtractionErrorCode.OutputExists => Commands.ConflictMessage(text, detail, sameAsSource: false),
                _ => text.String_Extract_InvalidOutputPath(detail)
            });
            return exception.Code is TsEsExtractionErrorCode.NoOutputs or TsEsExtractionErrorCode.DuplicatePid or
                TsEsExtractionErrorCode.DuplicateOutputPath ? ExitCodes.InvalidArguments : ExitCodes.FileError;
        }
        catch (TsFilterException exception)
        {
            // 节目筛选途中失去同步说明源文件已变化；节目表超出容量或节目缺失属于输入问题。
            CLIConsole.Error(exception.Code switch
            {
                TsFilterErrorCode.SyncLost => text.String_Merge_SourceChanged,
                TsFilterErrorCode.MissingProgram when exception.Arguments is [int missing] => text.String_Merge_ProgramNotFound(missing),
                _ => text.String_Merge_ProgramTablesTooLarge
            });
            return exception.Code == TsFilterErrorCode.SyncLost ? ExitCodes.FileError : ExitCodes.InvalidInput;
        }
        catch (Exception exception) when (TsPacketLayoutErrors.TryGet(exception, out var error))
        {
            CLIConsole.Error(text.LayoutError(error));
            return ExitCodes.InvalidInput;
        }
        catch (Exception exception) when (exception is InvalidDataException or NotSupportedException)
        {
            CLIConsole.Error(exception.Message);
            return ExitCodes.InvalidInput;
        }
        catch (OutputDirectoryNotFoundException exception)
        {
            CLIConsole.Error(text.String_Common_OutputDirectoryMissing(exception.OutputDirectory));
            return ExitCodes.FileError;
        }
        catch (MediaOutputConflictException conflict)
        {
            CLIConsole.Error(Commands.ConflictMessage(text, conflict.Path, conflict.SameAsSource));
            return ExitCodes.FileError;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            CLIConsole.Error(text.String_Common_FileError(exception.Message));
            return ExitCodes.FileError;
        }
        finally
        {
            commands.JsonOutput?.Write();
            progressOutput?.Dispose();
        }
    }

    /// <summary>
    /// 打开 --progress-output 指定的文件或管道：普通文件清空后写入，命名管道等不能定位的目标直接写入；
    /// 其他程序可以同时读取。打不开时报告原因并返回 null。
    /// </summary>
    private static TextWriter? OpenProgressOutput(string path, CLIText text)
    {
        try
        {
            var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            if (stream.CanSeek)
                stream.SetLength(0);
            return TextWriter.Synchronized(new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException)
        {
            CLIConsole.Error(text.String_Progress_OutputFailed(path, exception.Message));
            return null;
        }
    }
}
