using Xunit;

namespace TSCutter.CLI.Tests;

public sealed class CLILanguageTests
{
    [Theory]
    [InlineData("zh_TW.UTF-8", nameof(CLILanguage.TraditionalChinese))]
    [InlineData("zh_HK", nameof(CLILanguage.TraditionalChinese))]
    [InlineData("zh-MO", nameof(CLILanguage.TraditionalChinese))]
    [InlineData("zh-CN", nameof(CLILanguage.SimplifiedChinese))]
    [InlineData("zh_SG.GB18030@pinyin", nameof(CLILanguage.SimplifiedChinese))]
    [InlineData("zh", nameof(CLILanguage.SimplifiedChinese))]
    [InlineData("zh_US", nameof(CLILanguage.SimplifiedChinese))]
    // 显式脚本优先于地区。
    [InlineData("zh-Hant-CN", nameof(CLILanguage.TraditionalChinese))]
    [InlineData("zh-Hans-TW", nameof(CLILanguage.SimplifiedChinese))]
    [InlineData("ZH_hant", nameof(CLILanguage.TraditionalChinese))]
    [InlineData("C", nameof(CLILanguage.English))]
    [InlineData("C.UTF-8", nameof(CLILanguage.English))]
    [InlineData("POSIX", nameof(CLILanguage.English))]
    [InlineData("en_US.UTF-8", nameof(CLILanguage.English))]
    [InlineData("ja-JP", nameof(CLILanguage.English))]
    [InlineData("", nameof(CLILanguage.English))]
    [InlineData(null, nameof(CLILanguage.English))]
    public void TagsMapToSupportedLanguages(string? tag, string expected) =>
        Assert.Equal(Enum.Parse<CLILanguage>(expected), CLILanguages.FromTag(tag));

    [Fact]
    public void EnvironmentUsesFirstNonEmptyLocaleVariable()
    {
        var variables = new Dictionary<string, string?> { ["LC_ALL"] = "", ["LC_MESSAGES"] = "zh_TW.UTF-8", ["LANG"] = "zh_CN.UTF-8" };
        Assert.Equal("zh_TW.UTF-8", CLILanguages.FromEnvironment(name => variables.GetValueOrDefault(name)));

        variables["LC_ALL"] = "C";
        Assert.Equal("C", CLILanguages.FromEnvironment(name => variables.GetValueOrDefault(name)));
        Assert.Null(CLILanguages.FromEnvironment(_ => null));
    }

    [Fact]
    public void ExplicitLanguageWinsAndInvalidValuesUseTheSystemLanguage()
    {
        var systemReads = 0;
        string? System()
        {
            systemReads++;
            return "zh_TW.UTF-8";
        }

        Assert.Equal(CLILanguage.SimplifiedChinese, CLILanguages.Resolve("ZH-cn", System));
        Assert.Equal(CLILanguage.English, CLILanguages.Resolve("en-US", System));
        Assert.Equal(0, systemReads);
        Assert.Equal(CLILanguage.TraditionalChinese, CLILanguages.Resolve("fr-FR", System));
        Assert.Equal(CLILanguage.TraditionalChinese, CLILanguages.Resolve(null, System));
        Assert.Equal(CLILanguage.English, CLILanguages.Resolve(null, () => null));
    }
}
