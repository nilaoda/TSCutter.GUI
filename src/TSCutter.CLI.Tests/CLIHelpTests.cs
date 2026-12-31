using System.Text.RegularExpressions;
using Xunit;

namespace TSCutter.CLI.Tests;

[Collection(nameof(ConsoleCollection))]
public sealed class CLIHelpTests
{
    [Theory]
    [InlineData("en-US", "View and inspect:", "Cut and export:", "TS filtering, extraction and ranges:", "Repair:", "Examples:", "start-byte:end-byte:start-seconds:end-seconds")]
    [InlineData("zh-CN", "查看与检查：", "剪辑与导出：", "TS 筛选、提取与区间操作：", "修复：", "示例：", "起始字节:结束字节:起始秒:结束秒")]
    [InlineData("zh-TW", "檢視與檢查：", "剪輯與匯出：", "TS 篩選、擷取與區間操作：", "修復：", "範例：", "起始位元組:結束位元組:起始秒:結束秒")]
    public async Task RootIsAnIndexAndBothChildHelpEntrypointsRemainComplete(string language,
        string inspect, string edit, string transport, string repair, string examples, string segment)
    {
        string[] names = ["probe", "mediainfo", "audio", "check", "snapshot", "cut", "export", "project", "concat", "remux", "transcode", "mcp",
            "filter", "extract", "copy-range", "merge", "edit", "repair", "timeline"];
        var root = await RunAsync(0, "--help", "--lang", language);
        var previous = -1;
        foreach (var group in new[] { inspect, edit, transport, repair })
        {
            var position = root.IndexOf("  " + group, StringComparison.Ordinal);
            Assert.True(position > previous, group);
            previous = position;
        }
        var rows = Regex.Matches(root, @"^    ([a-z-]+)\s+(.+)$", RegexOptions.Multiline);
        Assert.Equal(names, rows.Select(row => row.Groups[1].Value));
        Assert.All(rows, row => Assert.False(string.IsNullOrWhiteSpace(row.Groups[2].Value)));
        Assert.DoesNotContain(examples, root);
        Assert.DoesNotContain("<input>", root);
        Assert.DoesNotContain("[<output>]", root);
        Assert.Contains("--lang", root);
        Assert.Contains("--format", root);
        Assert.Contains("130", root);
        Assert.Contains("tscutter help <", root);

        foreach (var name in new[] { "cut", "extract", "merge", "edit" })
        {
            var help = await RunAsync(0, "help", name, "--lang", language);
            Assert.Equal(help, await RunAsync(0, name, "--help", "--lang", language));
            Assert.Contains(examples, help);
            Assert.Contains("<input>", help);
            Assert.Contains("tscutter " + name + " recording.", help);
            if (name == "extract")
                Assert.Contains("--pid <PID=path>", help);
            else if (name == "merge")
                Assert.Contains("--segment <" + segment + ">", help);
            else
            {
                Assert.Contains("-o, --output", help);
                Assert.Contains(name == "edit" ? "--map-pid <PID=PID>" : "--range <start:end>", help);
            }
        }
        var export = await RunAsync(0, "export", "--help", "--lang", language);
        Assert.DoesNotContain("--frame-accurate", export);
        var missing = await RunAsync(1, "merge", "missing.ts", "--segment", "0:188:0:1", "--lang", language);
        Assert.Contains("-o/--output", missing.Split('\n')[0]);
        var invalid = await RunAsync(1, "merge", "missing.ts", "-o", "out.ts", "--range", "10:20", "--lang", language);
        Assert.Contains("--range", invalid.Split('\n')[0]);
        Assert.Contains("--segment", (await RunAsync(1, "merge", "missing.ts", "-o", "out.ts", "--lang", language)).Split('\n')[0]);
    }

    [Theory]
    [InlineData("en-US", "such as MP4 or MKV\n", "Source TS file with 188-byte packets\n", "PID filtering requires 188-byte TS\n")]
    [InlineData("zh-CN", "例如 MP4 或 MKV\n", "源 TS 文件，包长须为 188 字节\n", "按 PID 筛选时须使用 188 字节 TS\n")]
    [InlineData("zh-TW", "例如 MP4 或 MKV\n", "來源 TS 檔案，封包長度須為 188 位元組\n", "按 PID 篩選時須使用 188 位元組 TS\n")]
    public async Task InputHelpDescribesTheSupportedSources(string language, string cut, string edit, string filter)
    {
        Assert.Contains(cut, (await RunAsync(0, "cut", "--help", "--lang", language)).ReplaceLineEndings("\n"));
        Assert.Contains(edit, (await RunAsync(0, "edit", "--help", "--lang", language)).ReplaceLineEndings("\n"));
        var filterHelp = (await RunAsync(0, "filter", "--help", "--lang", language)).ReplaceLineEndings("\n");
        Assert.Contains(filter, filterHelp);
        Assert.Contains("--keep-pid <PID>", filterHelp);
        Assert.DoesNotContain("--pid", filterHelp);
        Assert.Contains("-o, --output", filterHelp);
    }

    [Theory]
    [InlineData("en-US", "Output:|Ranges:|Programs and tracks:|Audio delay:|Dolby E:|Stereo merge:|TS output processing:|General:")]
    [InlineData("zh-CN", "输出：|范围：|节目与轨道：|音频延迟：|杜比 E：|合并立体声：|TS 输出处理：|通用：")]
    [InlineData("zh-TW", "輸出：|範圍：|節目與軌道：|音訊延遲：|杜比 E：|合併立體聲：|TS 輸出處理：|通用：")]
    public async Task CutGroupsOptionsAndCheckKeepsItsFlatList(string language, string headings)
    {
        var cut = (await RunAsync(0, "cut", "--help", "--lang", language)).ReplaceLineEndings("\n");
        var expected = headings.Split('|');
        var section = cut[cut.IndexOf("\n  " + expected[0] + "\n", StringComparison.Ordinal)..];
        Assert.Equal(expected, section.Split('\n').Where(line => line.StartsWith("  ") && !line.StartsWith("   "))
            .Select(line => line.Trim()));
        var general = section[section.LastIndexOf("\n  " + expected[^1], StringComparison.Ordinal)..];
        foreach (var option in new[] { "--ffmpeg-root", "--lang", "--format", "--color", "-?, -h, /?, /h, --help" })
        {
            Assert.Contains(option, general);
            Assert.DoesNotContain(option, section[..^general.Length]);
        }

        var check = (await RunAsync(0, "check", "--help", "--lang", language)).ReplaceLineEndings("\n");
        Assert.DoesNotContain("\n  " + expected[^1], check);
        Assert.Equal(new[] { "--lang", "--format", "--color", "-?, -h, /?, /h, --help" }, Regex.Matches(check, @"^  (--lang|--format|--color|-\?, -h, /\?, /h, --help)\b",
            RegexOptions.Multiline).Select(row => row.Groups[1].Value));
    }

    [Theory]
    [InlineData("en-US", "Options:", "General:")]
    [InlineData("zh-CN", "选项：", "通用：")]
    [InlineData("zh-TW", "選項：", "通用：")]
    public async Task AllSectionedCommandsListEveryOptionOnceUnderAHeading(string language, string optionsHeading, string general)
    {
        var commands = new CLICommands(CLIText.For(CLILanguage.English));
        var commonOptions = commands.Root.Options.Where(option => option.Recursive).Append(commands.Help);
        foreach (var name in new[] { "cut", "remux", "transcode", "export", "edit", "merge", "repair" })
        {
            var help = await RunAsync(0, name, "--help", "--lang", language);
            var lines = help.ReplaceLineEndings("\n").Split('\n');
            var optionsStart = Array.IndexOf(lines, optionsHeading);
            Assert.True(optionsStart >= 0, $"{name} ({language}): {optionsHeading}");

            var optionSections = new Dictionary<string, string>(StringComparer.Ordinal);
            string? heading = null;
            foreach (var line in lines.Skip(optionsStart + 1).Where(line => !string.IsNullOrWhiteSpace(line)))
            {
                if (line.StartsWith("    ", StringComparison.Ordinal))
                {
                    Assert.NotNull(heading);
                    var label = line[4..].Split("  ", 2)[0].Split(" <", 2)[0];
                    foreach (var option in label.Split(", "))
                        Assert.True(optionSections.TryAdd(option, heading), $"{name} ({language}): {option}");
                }
                else
                {
                    Assert.StartsWith("  ", line);
                    heading = line[2..];
                    Assert.True(heading.EndsWith(':') || heading.EndsWith('：'), line);
                }
            }

            var command = commands.Root.Subcommands.Single(command => command.Name == name);
            var expected = command.Options.Concat(commonOptions).Distinct()
                .SelectMany(option => option.Aliases.Prepend(option.Name)).Order(StringComparer.Ordinal);
            Assert.Equal(expected, optionSections.Keys.Order(StringComparer.Ordinal));
            Assert.Equal(general, heading);
            foreach (var option in new[] { "--lang", "--format", "--color", "-h", "--help" })
                Assert.Equal(general, optionSections[option]);
        }
    }

    [Fact]
    public async Task SegmentMissingValueAndUnknownPointsAreReportedBeforeReading()
    {
        const string option = "--segment";
        var missing = await RunAsync(1, "merge", "missing.ts", "-o", "out.ts", option, "--lang", "en-US");
        Assert.Contains("--segment", missing.Split('\n')[0]);
        var conflict = await RunAsync(1, "merge", "missing.ts", "-o", "out.ts", option, "0:188:0:1",
            "--points", "missing.tscutpoints", "--lang", "en-US");
        Assert.Contains("Unrecognized command or argument: --points", conflict.Split('\n')[0]);
        Assert.Contains("Run tscutter merge --help", conflict);
        Assert.DoesNotContain("Usage:", conflict);
    }

    [Theory]
    [InlineData("en-US", new[] { "cut", "in.ts", "-o", "out.ts", "--rang", "1:2" }, "--rang. Did you mean --range?", "Run tscutter cut --help")]
    [InlineData("en-US", new[] { "cut", "in.ts", "-o", "out.ts", "--frmae-accurate" }, "Did you mean --frame-accurate?", "Run tscutter cut --help")]
    [InlineData("zh-CN", new[] { "cutt", "in.ts" }, "cutt。是否要用 cut？", "运行 tscutter --help")]
    [InlineData("en-US", new[] { "probe", "in.ts", "--bogus" }, "Unrecognized command or argument: --bogus", "Run tscutter probe --help")]
    public async Task ArgumentErrorsSuggestCloseNamesAndPointToHelp(string language, string[] args, string error, string hint)
    {
        var lines = (await RunAsync(1, [.. args, "--lang", language])).ReplaceLineEndings("\n").TrimEnd().Split('\n');
        // 只有诊断和一行帮助提示，拼错的选项不会再引出缺少 --range 之类的后续诊断。
        Assert.Equal(2, lines.Length);
        Assert.EndsWith(error, lines[0]);
        Assert.StartsWith(hint, lines[1]);
        if (!error.Contains("Did you mean") && !error.Contains("是否要用"))
            Assert.DoesNotContain("?", lines[0]);
    }

    [Fact]
    public async Task VersionPrintsTheReleaseVersion()
    {
        var version = typeof(CLICommands).Assembly.GetName().Version!.ToString(3);
        Assert.Equal($"tscutter {version}", (await RunAsync(0, "--version")).Trim());
        Assert.Contains("--version", await RunAsync(0, "--help"));
        Assert.DoesNotContain("--version", await RunAsync(0, "cut", "--help"));
    }

    [Fact]
    public async Task MissingOutputFolderIsReportedBeforeReading()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"tscutter-missing-{Guid.NewGuid():N}");
        var error = await RunAsync(2, "copy-range", "missing.ts", "--start-byte", "0", "--end-byte", "188",
            "-o", Path.Combine(folder, "out.ts"), "--lang", "en-US");
        Assert.Equal($"The output folder does not exist: {folder}", error.Trim());
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("zh-CN")]
    public void HelpWrapsToTheTerminalWidth(string language)
    {
        const int width = 80;
        var commands = new CLICommands(CLIText.For(CLILanguages.FromOption(language)!.Value));
        var cut = commands.Root.Subcommands.Single(command => command.Name == "cut");
        using var wrapped = new StringWriter();
        commands.WriteHelp(wrapped, cut, width);
        var lines = wrapped.ToString().ReplaceLineEndings("\n").TrimEnd().Split('\n');
        // 中日韩字符占两列；超宽的只能是无法再拆分的单个词。
        static int Columns(string line) => line.Sum(c => c is >= '⺀' and <= '鿿' or >= '＀' and <= '｠' ? 2 : 1);
        Assert.All(lines, line => Assert.True(Columns(line) <= width || !line.Trim().Contains(' '), line));
        // 过长的选项名单独一行，说明从下一行的说明列开始。
        var label = lines.Single(line => line.Trim().StartsWith("--dolby-e-output <", StringComparison.Ordinal));
        Assert.Equal("--dolby-e-output <PID[:group]=codec[,layout][,kbps][,lang]>", label.Trim());
        Assert.StartsWith(new string(' ', 8), lines[Array.IndexOf(lines, label) + 1]);

        using var plain = new StringWriter();
        commands.WriteHelp(plain, cut, null);
        Assert.True(plain.ToString().Split('\n').Length < lines.Length);
    }

    [Theory]
    [InlineData("en-US", "for syntax, options and examples.")]
    [InlineData("zh-CN", "查看完整语法、参数和示例。")]
    [InlineData("zh-TW", "檢視完整語法、參數與範例。")]
    public async Task RowDescriptionsHaveNoFinalPeriodButSentencesKeepIt(string language, string closing)
    {
        var root = await RunAsync(0, "--help", "--lang", language);
        Assert.EndsWith(closing, root.TrimEnd());
        var commands = new CLICommands(CLIText.For(CLILanguage.English));
        foreach (var name in commands.Root.Subcommands.Select(command => command.Name).Prepend(""))
        {
            var help = name.Length == 0 ? root : await RunAsync(0, name, "--help", "--lang", language);
            var rows = Regex.Matches(help, @"^ {2,4}(?:-|<|[a-z])\S*(?: \S+)*? {2,}(\S.*)$", RegexOptions.Multiline);
            Assert.NotEmpty(rows);
            Assert.All(rows, row => Assert.False(row.Groups[1].Value.TrimEnd().EndsWith('。')
                || row.Groups[1].Value.TrimEnd().EndsWith('.'), $"{name}: {row.Value}"));
        }
    }

    [Theory]
    [InlineData(80)]
    [InlineData(100)]
    public void ChineseHelpWrapsOnlyAtSpacesAndPunctuation(int width)
    {
        var commands = new CLICommands(CLIText.For(CLILanguage.SimplifiedChinese));
        foreach (var command in commands.Root.Subcommands.Prepend(commands.Root))
        {
            using var output = new StringWriter();
            commands.WriteHelp(output, command, width);
            using var unwrapped = new StringWriter();
            commands.WriteHelp(unwrapped, command, null);
            var whole = unwrapped.ToString();
            var lines = output.ToString().ReplaceLineEndings("\n").Split('\n');
            foreach (var (previous, next) in lines.Zip(lines.Skip(1)))
            {
                Assert.True(CLICommands.DisplayWidth(previous) <= width, previous);
                var tail = previous.TrimEnd();
                var head = next.TrimStart();
                // 两个汉字之间换行时，原文在这里必须本来就有空白。
                if (tail.Length > 0 && head.Length > 0 && IsHan(tail[^1]) && IsHan(head[0]) && !head.EndsWith('：'))
                    Assert.True(whole.Contains(tail[^1] + " " + head[..Math.Min(4, head.Length)], StringComparison.Ordinal),
                        $"{command.Name}: {previous} | {next}");
            }
        }

        static bool IsHan(char c) => c is >= '一' and <= '鿿';
    }

    private static async Task<string> RunAsync(int expected, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var previous = (Console.Out, Console.Error);
        try
        {
            Console.SetOut(output);
            Console.SetError(error);
            var code = await CommandLine.RunAsync(args, CancellationToken.None);
            Assert.True(code == expected, $"exit {code}: {output}{error}");
            return expected == 0 ? output.ToString() : error.ToString();
        }
        finally
        {
            Console.SetOut(previous.Out);
            Console.SetError(previous.Error);
        }
    }
}
