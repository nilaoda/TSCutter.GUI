using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Markup.Xaml;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

/// <summary>同一个功能在菜单、工具栏下拉和窗口标题中使用同一个名称，每种语言都一致。</summary>
[Collection("Avalonia UI")]
public sealed partial class ToolNameTests
{
    private const string DropDownPrefix = "String.FileTools.";

    // 菜单项与它打开的窗口。
    private static readonly (string Menu, string Title)[] Windows =
    [
        ("String.Menu.TsCheck", "String.TsCheck.Title"),
        ("String.Menu.TsPacketViewer", "String.TsPacketViewer.Title"),
        ("String.Menu.PlaybackBenchmark", "String.PlaybackBenchmark.Title"),
        ("String.Menu.RawCutter", "String.RawCutter.Title"),
        ("String.Menu.TsFilterPid", "String.TsFilter.Title"),
        ("String.Menu.TsFilterService", "String.TsServiceFilter.Title"),
        ("String.Menu.TsEsExtractor", "String.TsEsExtractor.Title"),
        ("String.Menu.TsRemux", "String.TsRemux.Title"),
        ("String.Menu.TsTimelineRepair", "String.TsTimelineRepair.Title"),
        ("String.Menu.TsMultiSourceRepair", "String.TsRepair.Title"),
        ("String.Menu.MediaMux", "String.MediaMux.Title"),
        ("String.Menu.Transcoder", "String.Transcoder.Title"),
        ("String.Menu.TsBinaryMerge", "String.TsBinaryMerge.Title"),
        ("String.Menu.KeyFrameOverview", "String.KeyFrameOverview.Title"),
        ("String.Menu.ThumbnailSheet", "String.ThumbnailSheet.Title"),
        ("String.FrameSearch.Menu", "String.FrameSearch.SearchTitle"),
        ("String.Menu.ExportRecords", "String.ExportRecords.Title"),
        ("String.WebUi.Menu", "String.WebUi.Title"),
        ("String.Mcp.LocalService", "String.Mcp.ServiceTitle"),
        ("String.Mcp.OwnTokens", "String.Mcp.OwnTokensTitle"),
        ("String.Menu.Settings", "String.Settings.Title")
    ];

    [Fact]
    public async Task ToolsUseOneNameInMenusAndWindows()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            foreach (var code in new[] { "en-US", "zh-CN", "zh-TW" })
            {
                var texts = (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri($"avares://TSCutterGUI/Lang/{code}.axaml"));
                // 下拉项与菜单项的资源键只有前缀不同，新增的下拉项也会检查。
                var dropDown = texts.Keys.OfType<string>().Where(key => key.StartsWith(DropDownPrefix, StringComparison.Ordinal)).ToList();
                Assert.NotEmpty(dropDown);
                foreach (var key in dropDown)
                    AssertSameName(texts, code, "String.Menu." + key[DropDownPrefix.Length..], key);
                foreach (var (menu, title) in Windows)
                    AssertSameName(texts, code, menu, title);
            }
        }, CancellationToken.None);
    }

    private static void AssertSameName(ResourceDictionary texts, string code, string menu, string other)
    {
        Assert.DoesNotContain("…", (string)texts[other]!);
        var expected = Name(Assert.IsType<string>(texts[menu]));
        var actual = Name(Assert.IsType<string>(texts[other]));
        Assert.True(expected == actual, $"{code}: {menu} \"{expected}\", {other} \"{actual}\"");
    }

    // 去掉访问键标记、表示会打开窗口的省略号，以及标题中附加的对象名称。
    private static string Name(string text) => Decoration().Replace(text, "");

    [GeneratedRegex(@"\(_\w\)|_|\.\.\.$|…$| — \{0\}$")]
    private static partial Regex Decoration();
}
