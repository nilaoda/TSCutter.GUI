using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.GUI.Generators;
using Xunit;

namespace TSCutter.CLI.Tests;

public sealed class CLIResourceGeneratorTests
{
    private const string Stub = "namespace Demo { internal sealed partial class CLIText { } }";

    [Fact]
    public void GeneratedMembersSelectTheInstanceLanguageAndFormatInvariantly()
    {
        var english = Resx(
            ("String.Demo.Quote", "Say \"hi\" to C:\\temp\nnext line"),
            ("String.Demo.Braces", "{{literal}}"),
            ("String.Demo.Progress", "Copied {0,5:0.0}% of {1}"),
            ("String.Demo.Escaped", "{{{0}}}"));
        var chinese = Resx(
            ("String.Demo.Quote", "说“你好”\t"),
            ("String.Demo.Braces", "{{字面}}"),
            ("String.Demo.Progress", "{1} 已复制 {0,5:0.0}%"),
            ("String.Demo.Escaped", "【{0}】"));

        var (source, diagnostics) = Run(("Messages.resx", english), ("Messages.zh-Hans.resx", chinese));
        Assert.Empty(diagnostics);
        var assembly = Compile(source!);
        var type = assembly.GetType("Demo.CLIText")!;
        object Create(string culture) => Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic,
            null, [culture], null)!;
        string Get(object text, string name) => (string)type.GetProperty(name)!.GetValue(text)!;
        string Call(object text, string name, params object?[] args) => (string)type.GetMethod(name)!.Invoke(text, args)!;

        var en = Create("");
        var zh = Create("zh-Hans");
        Assert.Equal("Say \"hi\" to C:\\temp\nnext line", Get(en, "String_Demo_Quote"));
        Assert.Equal("说“你好”\t", Get(zh, "String_Demo_Quote"));
        Assert.Equal("{literal}", Get(en, "String_Demo_Braces"));
        Assert.Equal("Copied  12.3% of a.ts", Call(en, "String_Demo_Progress", 12.34, "a.ts"));
        Assert.Equal("a.ts 已复制  12.3%", Call(zh, "String_Demo_Progress", 12.34, "a.ts"));
        Assert.Equal("{7}", Call(en, "String_Demo_Escaped", 7));
        // 参数个数固定：漏传或多传参数的调用无法通过编译。
        Assert.Equal(2, type.GetMethod("String_Demo_Progress")!.GetParameters().Length);
        Assert.Throws<TargetInvocationException>(() => Create("fr"));
    }

    [Fact]
    public void MissingAndExtraTranslationsAreReportedAtTheTranslationFile()
    {
        var (source, diagnostics) = Run(
            ("Messages.resx", Resx(("String.Demo.A", "A"), ("String.Demo.B", "B"))),
            ("Messages.zh-Hant.resx", Resx(("String.Demo.A", "甲"), ("String.Demo.C", "丙"))));

        Assert.Null(source);
        var missing = Assert.Single(diagnostics, d => d.Id == "CLIRES004");
        Assert.Contains("String.Demo.B", missing.GetMessage());
        Assert.EndsWith("Messages.zh-Hant.resx", missing.Location.GetLineSpan().Path);
        var extra = Assert.Single(diagnostics, d => d.Id == "CLIRES005");
        Assert.Contains("String.Demo.C", extra.GetMessage());
        // 第 4 行：XML 声明、<root>、String.Demo.A 之后。
        Assert.Equal(4, extra.Location.GetLineSpan().StartLinePosition.Line + 1);
    }

    [Fact]
    public void PlaceholderMismatchAndInvalidFormatsStopGeneration()
    {
        var (source, diagnostics) = Run(
            ("Messages.resx", Resx(("String.Demo.Count", "{0} of {1}"), ("String.Demo.Broken", "Done {0"))),
            ("Messages.zh-Hans.resx", Resx(("String.Demo.Count", "共 {1} 个"), ("String.Demo.Broken", "完成 {0}"))));

        Assert.Null(source);
        var mismatch = Assert.Single(diagnostics, d => d.Id == "CLIRES008");
        Assert.Contains("String.Demo.Count", mismatch.GetMessage());
        Assert.EndsWith("Messages.zh-Hans.resx", mismatch.Location.GetLineSpan().Path);
        var invalid = Assert.Single(diagnostics, d => d.Id == "CLIRES007");
        Assert.Contains("String.Demo.Broken", invalid.GetMessage());
        Assert.EndsWith("Messages.resx", invalid.Location.GetLineSpan().Path);
    }

    [Fact]
    public void KeysThatProduceTheSameMemberOrRepeatAreRejected()
    {
        var (source, diagnostics) = Run(("Messages.resx",
            Resx(("String.Demo.Sub.Item", "A"), ("String.Demo.Sub_Item", "B"),
                ("String.Demo.Sub.Item", "C"), ("String.Flat", "D"))));

        Assert.Null(source);
        Assert.Contains(diagnostics, d => d.Id == "CLIRES006" && d.GetMessage().Contains("String_Demo_Sub_Item"));
        Assert.Contains(diagnostics, d => d.Id == "CLIRES003" && d.GetMessage().Contains("String.Demo.Sub.Item"));
        Assert.Contains(diagnostics, d => d.Id == "CLIRES002" && d.GetMessage().Contains("String.Flat"));
    }

    [Fact]
    public void InvalidXmlIsReportedWithItsPosition()
    {
        var (source, diagnostics) = Run(("Messages.resx", "<root>\n  <data name=\"String.A\"><value>x</value>\n</root>"));

        Assert.Null(source);
        var error = Assert.Single(diagnostics);
        Assert.Equal("CLIRES001", error.Id);
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.True(error.Location.GetLineSpan().StartLinePosition.Line > 0);
    }

    [Theory]
    [InlineData(nameof(CLILanguage.English), "Analyzing source 1/3", "Unsupported 204-byte TS packets. Only 188-byte TS and 192-byte M2TS are supported.")]
    [InlineData(nameof(CLILanguage.SimplifiedChinese), "正在分析来源 1/3", "不支持 204 字节 TS 包；目前仅支持 188 字节 TS 和 192 字节 M2TS。")]
    [InlineData(nameof(CLILanguage.TraditionalChinese), "正在分析來源 1/3", "不支援 204 位元組 TS 封包；目前僅支援 188 位元組 TS 和 192 位元組 M2TS。")]
    public void CLITextFormatsProgressAndCoreErrorsInEachLanguage(string language, string progress, string layout)
    {
        var text = CLIText.For(Enum.Parse<CLILanguage>(language));
        Assert.Equal(progress, text.String_Repair_Progress_Analyze(1, 3));
        Assert.Equal(layout, text.LayoutError(new TsPacketLayoutError(TsPacketLayoutSupport.Unsupported, 204)));
    }

    private static string Resx(params (string Key, string Value)[] entries) =>
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<root>\n" + string.Concat(entries.Select(entry =>
            $"  <data name=\"{entry.Key}\" xml:space=\"preserve\"><value>{System.Security.SecurityElement.Escape(entry.Value)}</value></data>\n")) +
        "</root>\n";

    private static (string? Source, ImmutableArray<Diagnostic> Diagnostics) Run(params (string Name, string Content)[] files)
    {
        var compilation = CSharpCompilation.Create("Demo", [CSharpSyntaxTree.ParseText(Stub)], References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var driver = CSharpGeneratorDriver.Create([new CLIResourceGenerator().AsSourceGenerator()],
            files.Select(file => (AdditionalText)new InMemoryText(Path.Combine("Resources", file.Name), file.Content)),
            new CSharpParseOptions(LanguageVersion.Latest), new OptionsProvider("Demo"));
        var result = driver.RunGenerators(compilation).GetRunResult();
        var source = result.GeneratedTrees.SingleOrDefault()?.ToString();
        return (source, result.Diagnostics);
    }

    private static Assembly Compile(string source)
    {
        var compilation = CSharpCompilation.Create("Demo" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText(Stub), CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest))],
            References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var emitted = compilation.Emit(stream);
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        stream.Position = 0;
        return new AssemblyLoadContext(null, isCollectible: true).LoadFromStream(stream);
    }

    private static readonly MetadataReference[] References =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
        .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToArray();

    private sealed class InMemoryText(string path, string content) : AdditionalText
    {
        public override string Path { get; } = path;
        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(content);
    }

    private sealed class OptionsProvider(string rootNamespace) : Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptionsProvider
    {
        public override Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions GlobalOptions { get; } = new Options(rootNamespace);
        public override Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions GetOptions(SyntaxTree tree) => new Options(null);
        public override Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions GetOptions(AdditionalText textFile) => new Options(null);
    }

    private sealed class Options(string? rootNamespace) : Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value)
        {
            value = key == "build_property.RootNamespace" ? rootNamespace : null;
            return value is not null;
        }
    }
}
