using System;
using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.Invocation;
using System.IO;
using System.Linq;

namespace TSCutter.CLI;

internal sealed partial class CLICommands
{
    private enum OptionGroup
    {
        Input, Output, Range, Frames, Image, Video, Audio, Tracks, Metadata, AudioDelay, DolbyE, StereoMerge, Processing, Analysis, General
    }

    private readonly HashSet<Command> _sectionedHelp = [];
    private readonly Dictionary<Option, OptionGroup> _optionGroups = [];

    private void GroupOptions(OptionGroup group, params Option[] options)
    {
        foreach (var option in options)
            _optionGroups.Add(option, group);
    }

    private string OptionGroupHeading(OptionGroup group) => group switch
    {
        OptionGroup.Input => _text.String_Help_OptionsInput,
        OptionGroup.Output => _text.String_Help_OptionsOutput,
        OptionGroup.Range => _text.String_Help_OptionsRange,
        OptionGroup.Frames => _text.String_Help_OptionsFrames,
        OptionGroup.Image => _text.String_Help_OptionsImage,
        OptionGroup.Video => _text.String_Help_OptionsVideo,
        OptionGroup.Audio => _text.String_Help_OptionsAudio,
        OptionGroup.Tracks => _text.String_Help_OptionsTracks,
        OptionGroup.Metadata => _text.String_Help_OptionsMetadata,
        OptionGroup.AudioDelay => _text.String_Help_OptionsAudioDelay,
        OptionGroup.DolbyE => _text.String_Help_OptionsDolbyE,
        OptionGroup.StereoMerge => _text.String_Help_OptionsStereoMerge,
        OptionGroup.Processing => _text.String_Help_OptionsProcessing,
        OptionGroup.Analysis => _text.String_Help_OptionsAnalysis,
        OptionGroup.General => _text.String_Help_OptionsGeneral,
        _ => throw new ArgumentOutOfRangeException(nameof(group))
    };

    /// <summary>
    /// 写出命令帮助。<paramref name="width"/> 为终端的列数时按它折行（中日韩字符按两列计），续行与所在列对齐；
    /// 为 null（输出被重定向）时每段写成一行。
    /// </summary>
    internal void WriteHelp(TextWriter output, Command command, int? width, bool color = false)
    {
        var isRoot = command == Root;
        string Heading(string text) => color ? $"\e[1;36m{text}\e[0m" : text;
        string Group(string text) => color ? $"\e[1m{text}\e[0m" : text;
        Func<string, string>? name = color ? text => $"\e[36m{text}\e[0m" : null;
        output.WriteLine(Heading(_text.String_Help_About));
        foreach (var line in (command.Description ?? "").Split('\n'))
        {
            var text = line.TrimEnd('\r');
            var body = text.TrimStart(' ');
            var indent = "  " + text[..(text.Length - body.Length)];
            // 示例等缩进的行续行时再缩进两格，正文续行与首行对齐。
            WriteWrapped(output, body, indent, body.Length < text.Length ? indent + "  " : indent, width);
        }
        output.WriteLine();

        output.WriteLine(Heading(_text.String_Help_Usage));
        output.WriteLine(isRoot
            ? $"  {Root.Name} {_text.String_Help_UsageCommand} {_text.String_Help_UsageOptions}"
            : $"  {Root.Name} {command.Name}{ArgumentLabels(command)} {_text.String_Help_UsageOptions}");

        if (command.Arguments.Count > 0)
        {
            output.WriteLine();
            output.WriteLine(Heading(_text.String_Help_Arguments));
            WriteRows(output, command.Arguments.Select(argument => (ArgumentLabel(argument), argument.Description ?? "")),
                width, style: name);
        }

        output.WriteLine();
        output.WriteLine(Heading(_text.String_Help_Options));
        var inherited = isRoot ? [] : Root.Options.Where(option => option.Recursive && option != Help);
        var options = command.Options.Where(option => option != Help && !option.Hidden).Concat(inherited).Append(Help);
        if (_sectionedHelp.Contains(command))
        {
            var rows = options.Select(option => (Group: _optionGroups[option], Label: OptionLabel(option),
                Description: OptionDescription(option))).ToArray();
            var labelWidth = rows.Max(row => row.Label.Length) + 2;
            foreach (var group in rows.GroupBy(row => row.Group).OrderBy(group => group.Key))
            {
                output.WriteLine("  " + Group(OptionGroupHeading(group.Key)));
                WriteRows(output, group.Select(row => (row.Label, row.Description)), width, indent: 4, labelWidth: labelWidth,
                    style: name);
            }
        }
        else
            WriteRows(output, options.Select(option => (OptionLabel(option), OptionDescription(option))), width, style: name);

        if (isRoot)
        {
            output.WriteLine();
            output.WriteLine(Heading(_text.String_Help_Commands));
            foreach (var group in _helpGroups)
            {
                output.WriteLine("  " + Group(group.Heading));
                WriteRows(output, group.Commands.Select(row => (row.Command.Name, row.Summary)), width, indent: 4, style: name);
                output.WriteLine();
            }
            WriteWrapped(output, _text.String_Help_CommandHelp, "", "", width);
        }
    }

    private static string ArgumentLabels(Command command) =>
        string.Concat(command.Arguments.Select(argument => " " + ArgumentLabel(argument)));

    /// <summary>可取多个值的位置参数在名称后加省略号。</summary>
    private static string ArgumentLabel(Argument argument) =>
        argument.Arity.MaximumNumberOfValues > 1 ? $"<{argument.Name}>..." : $"<{argument.Name}>";

    private static string OptionLabel(Option option)
    {
        var aliases = option.Aliases.OrderBy(alias => alias.Length).ThenBy(alias => alias[0] == '/')
            .ThenBy(alias => alias, StringComparer.Ordinal);
        var label = string.Join(", ", aliases.Where(alias => alias.Length <= 2).Append(option.Name)
            .Concat(aliases.Where(alias => alias.Length > 2)));
        return option.HelpName is { } value ? $"{label} <{value}>" : label;
    }

    private string OptionDescription(Option option) =>
        _checks.TryGetValue(option, out var entry) && entry.Required
            ? WithoutFinalPeriod(option.Description ?? "") + _text.String_Help_Required
            : option.Description ?? "";

    /// <summary>
    /// 写出“名称 说明”两列，说明去掉句末句号。折行时名称列最多占可用宽度的四成，更长的名称单独一行，说明从下一行的说明列开始。
    /// <paramref name="style"/> 给名称着色，列宽按未着色的文字计算。
    /// </summary>
    private static void WriteRows(TextWriter output, IEnumerable<(string Label, string Description)> rows, int? width,
        int indent = 2, int? labelWidth = null, Func<string, string>? style = null)
    {
        var list = rows.ToList();
        var column = labelWidth ?? list.Max(row => row.Label.Length) + 2;
        var prefix = new string(' ', indent);
        if (width is { } total)
            column = Math.Min(column, Math.Max(20, (total - indent) * 2 / 5));
        var continuation = prefix + new string(' ', column);
        foreach (var (label, text) in list)
        {
            var description = WithoutFinalPeriod(text);
            var shown = style is null ? label : style(label);
            if (label.Length + 2 > column && width is not null)
            {
                output.WriteLine(prefix + shown);
                WriteWrapped(output, description, continuation, continuation, width);
            }
            else
                WriteWrapped(output, description, prefix + label.PadRight(column), continuation, width,
                    style is null ? null : prefix + shown + new string(' ', Math.Max(0, column - label.Length)));
        }
    }

    /// <summary>当前终端可用于帮助的列数；输出被重定向或取不到窗口宽度时返回 null，不折行。</summary>
    private static int? HelpWidth(bool redirected)
    {
        if (redirected)
            return null;
        try
        {
            // 留出最后一列，避免恰好写满一行时终端自动换行多出空行。
            return Console.WindowWidth is var columns and > 40 ? columns - 1 : null;
        }
        catch (Exception error) when (error is IOException or PlatformNotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// 写出一段文字：首行以 <paramref name="first"/> 开头，续行以 <paramref name="rest"/> 开头。按空白处或中日韩字符之间折行，
    /// 不在闭标点之前或开标点之后断开；单个词超出宽度时独占一行。<paramref name="width"/> 为 null 时整段写成一行。
    /// </summary>
    private static void WriteWrapped(TextWriter output, string text, string first, string rest, int? width,
        string? styledFirst = null)
    {
        if (width is not { } total || text.Length == 0)
        {
            output.WriteLine((styledFirst ?? first) + text);
            return;
        }
        var line = new System.Text.StringBuilder(styledFirst ?? first);
        var used = DisplayWidth(first);
        var empty = true;
        var capacity = Math.Max(1, total - DisplayWidth(rest));
        foreach (var (unit, spaceBefore) in BreakUnits(text).SelectMany(item => Fit(item.Unit, item.SpaceBefore, capacity)))
        {
            var size = DisplayWidth(unit);
            var gap = !empty && spaceBefore ? 1 : 0;
            if (!empty && used + gap + size > total)
            {
                output.WriteLine(line.ToString());
                line.Clear().Append(rest);
                used = DisplayWidth(rest);
                gap = 0;
            }
            if (gap > 0)
                line.Append(' ');
            line.Append(unit);
            used += gap + size;
            empty = false;
        }
        output.WriteLine(line.ToString());
    }

    /// <summary>比整行还宽的单元只能逐字拆开；其余单元原样保留。</summary>
    private static IEnumerable<(string Unit, bool SpaceBefore)> Fit(string unit, bool spaceBefore, int capacity)
    {
        if (DisplayWidth(unit) <= capacity)
        {
            yield return (unit, spaceBefore);
            yield break;
        }
        for (var index = 0; index < unit.Length; index++)
        {
            var size = char.IsHighSurrogate(unit[index]) && index + 1 < unit.Length ? 2 : 1;
            yield return (unit.Substring(index, size), index == 0 && spaceBefore);
            index += size - 1;
        }
    }

    /// <summary>
    /// 把文字切成不可再分的单元，只在空白处、中文句读之后和中文开括号之前断开，
    /// 使西文词和两个标点之间的中文短语保持在同一行。返回每个单元及其前面是否有空白。
    /// </summary>
    private static List<(string Unit, bool SpaceBefore)> BreakUnits(string text)
    {
        var pieces = new List<(string Text, bool SpaceBefore)>();
        var word = new System.Text.StringBuilder();
        var wordSpace = false;
        var pendingSpace = false;
        void FlushWord()
        {
            if (word.Length == 0)
                return;
            pieces.Add((word.ToString(), wordSpace));
            word.Clear();
        }
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                FlushWord();
                pendingSpace = true;
            }
            else
            {
                if (WideOpening(c))
                    FlushWord();
                if (word.Length == 0)
                {
                    wordSpace = pendingSpace;
                    pendingSpace = false;
                }
                word.Append(c);
                if (WideClosing(c))
                    FlushWord();
            }
        }
        FlushWord();

        var units = new List<(string Unit, bool SpaceBefore)>();
        foreach (var (piece, spaceBefore) in pieces)
        {
            if (units.Count > 0 && !spaceBefore && (NoBreakBefore(piece[0]) || NoBreakAfter(units[^1].Unit[^1])))
                units[^1] = (units[^1].Unit + piece, units[^1].SpaceBefore);
            else
                units.Add((piece, spaceBefore));
        }
        return units;
    }

    private static bool NoBreakBefore(char c) => "，。、；：？！）》」』】〕’”…,.;:?!)]}".Contains(c);

    private static bool NoBreakAfter(char c) => "（《「『【〔‘“([{".Contains(c);

    /// <summary>中文句读和闭括号，之后可以换行。</summary>
    private static bool WideClosing(char c) => "，。、；：？！）》」』】〕’”…".Contains(c);

    /// <summary>中文开括号，之前可以换行。</summary>
    private static bool WideOpening(char c) => "（《「『【〔‘“".Contains(c);

    /// <summary>帮助中的单行说明（选项、参数和命令摘要）不带句末句号。</summary>
    private static string WithoutFinalPeriod(string text) =>
        text.EndsWith('。') || text.EndsWith('.') && !text.EndsWith("...", StringComparison.Ordinal) ? text[..^1] : text;

    internal static int DisplayWidth(string text) => text.Sum(c => IsWide(c) ? 2 : 1);

    /// <summary>终端中占两列的东亚宽字符与全角字符。</summary>
    private static bool IsWide(char c) => c is >= 'ᄀ' and <= 'ᅟ' or >= '⺀' and <= '〾'
        or >= 'ぁ' and <= '㏿' or >= '㐀' and <= '䶿' or >= '一' and <= '鿿'
        or >= 'ꀀ' and <= '꓏' or >= '가' and <= '힣' or >= '豈' and <= '﫿'
        or >= '︰' and <= '﹏' or >= '＀' and <= '｠' or >= '￠' and <= '￦';

    /// <summary>替换库的帮助输出，改用本次调用选定的语言。</summary>
    private sealed class LocalizedHelpAction(CLICommands owner) : SynchronousCommandLineAction
    {
        public override bool ClearsParseErrors => true;

        public override int Invoke(ParseResult parseResult)
        {
            var output = parseResult.InvocationConfiguration.Output;
            // 只有直接写到未重定向的控制台时才按窗口宽度折行。
            var console = ReferenceEquals(output, Console.Out);
            owner.WriteHelp(output, parseResult.CommandResult.Command,
                console ? HelpWidth(Console.IsOutputRedirected) : null, console && CLIStyle.Enabled(error: false));
            return ExitCodes.Success;
        }
    }

    /// <summary>输出 tscutter 的发布版本号。</summary>
    private sealed class VersionAction : SynchronousCommandLineAction
    {
        public override bool ClearsParseErrors => true;

        public override int Invoke(ParseResult parseResult)
        {
            var version = typeof(VersionAction).Assembly.GetName().Version;
            parseResult.InvocationConfiguration.Output.WriteLine(
                $"tscutter {(version is null ? "0.0.0" : version.ToString(3))}");
            return ExitCodes.Success;
        }
    }
}
