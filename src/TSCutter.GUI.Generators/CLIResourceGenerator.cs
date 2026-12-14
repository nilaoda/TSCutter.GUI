using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using System.Threading;
using System.Xml;
using System.Xml.Linq;

namespace TSCutter.GUI.Generators
{
    /// <summary>
    /// 把命令行程序的 .resx 文案生成为 CLIText 的强类型成员。英文默认资源定义成员集合，
    /// 其他语言的同名资源必须逐键对应；无占位符的条目生成属性，含占位符的条目生成固定参数个数的方法。
    /// 资源通过 AdditionalFiles 传入，生成的代码按实例所属语言直接返回字符串常量，运行时不读取资源。
    /// </summary>
    [Generator]
    public sealed class CLIResourceGenerator : IIncrementalGenerator
    {
        private const string ClassName = "CLIText";
        private const string Category = "CLIResources";

        internal static readonly DiagnosticDescriptor InvalidXml = Error("CLIRES001", "资源文件不是有效的 XML",
            "资源文件 '{0}' 无法解析：{1}");
        internal static readonly DiagnosticDescriptor InvalidEntry = Error("CLIRES002", "资源条目无效",
            "资源 '{0}' 无效：{1}");
        internal static readonly DiagnosticDescriptor DuplicateKey = Error("CLIRES003", "资源键重复",
            "资源文件 '{0}' 中的键 '{1}' 重复");
        internal static readonly DiagnosticDescriptor MissingTranslation = Error("CLIRES004", "缺少译文",
            "资源文件 '{0}' 缺少英文资源中的键 '{1}'");
        internal static readonly DiagnosticDescriptor ExtraTranslation = Error("CLIRES005", "译文多出键",
            "资源文件 '{0}' 中的键 '{1}' 不在英文资源中");
        internal static readonly DiagnosticDescriptor MemberCollision = Error("CLIRES006", "成员名冲突",
            "键 '{0}' 与 '{1}' 都生成成员 '{2}'");
        internal static readonly DiagnosticDescriptor InvalidFormat = Error("CLIRES007", "格式串无效",
            "资源文件 '{0}' 中键 '{1}' 的格式串无效：{2}");
        internal static readonly DiagnosticDescriptor PlaceholderMismatch = Error("CLIRES008", "占位参数与英文不一致",
            "资源文件 '{0}' 中键 '{1}' 使用参数 {2}，英文资源使用 {3}");
        internal static readonly DiagnosticDescriptor ResourceSet = Error("CLIRES009", "资源文件组织无效",
            "{0}");

        private static DiagnosticDescriptor Error(string id, string title, string message) =>
            new DiagnosticDescriptor(id, title, message, Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            var files = context.AdditionalTextsProvider
                .Where(file => file.Path.EndsWith(".resx", StringComparison.OrdinalIgnoreCase))
                .Select((file, token) => ParseFile(file.Path, file.GetText(token), token))
                .Collect();
            var rootNamespace = context.AnalyzerConfigOptionsProvider.Select((options, _) =>
                options.GlobalOptions.TryGetValue("build_property.RootNamespace", out var value) && value.Length > 0
                    ? value
                    : "TSCutter.CLI");
            context.RegisterSourceOutput(files.Combine(rootNamespace), (output, input) =>
            {
                var result = Generate(input.Left, input.Right);
                foreach (var diagnostic in result.Diagnostics)
                    output.ReportDiagnostic(diagnostic);
                if (result.Source != null)
                    output.AddSource(ClassName + ".g.cs", SourceText.From(result.Source, Encoding.UTF8));
            });
        }

        /// <summary>生成结果：有任何诊断时不输出代码。</summary>
        internal sealed class GenerationResult
        {
            public GenerationResult(string source, ImmutableArray<Diagnostic> diagnostics)
            {
                Source = source;
                Diagnostics = diagnostics;
            }

            public string Source { get; }
            public ImmutableArray<Diagnostic> Diagnostics { get; }
        }

        internal sealed class ResourceEntry
        {
            public ResourceEntry(string key, string value, Location location)
            {
                Key = key;
                Value = value;
                Location = location;
            }

            public string Key { get; }
            public string Value { get; }
            public Location Location { get; }
        }

        internal sealed class ResourceFile : IEquatable<ResourceFile>
        {
            public ResourceFile(string path, string baseName, string culture, ImmutableArray<ResourceEntry> entries,
                ImmutableArray<Diagnostic> diagnostics, string text)
            {
                Path = path;
                BaseName = baseName;
                Culture = culture;
                Entries = entries;
                Diagnostics = diagnostics;
                Text = text;
            }

            public string Path { get; }
            public string BaseName { get; }
            /// <summary>文件名中的语言后缀；英文默认资源为空字符串。</summary>
            public string Culture { get; }
            public ImmutableArray<ResourceEntry> Entries { get; }
            public ImmutableArray<Diagnostic> Diagnostics { get; }
            public string FileName => System.IO.Path.GetFileName(Path);
            // 内容相同则视为同一输入，增量管线可跳过重复生成。
            private string Text { get; }

            public bool Equals(ResourceFile other) => other != null && Path == other.Path && Text == other.Text;
            public override bool Equals(object obj) => Equals(obj as ResourceFile);
            public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Path) ^ StringComparer.Ordinal.GetHashCode(Text);
        }

        internal static ResourceFile ParseFile(string path, SourceText text, CancellationToken token)
        {
            var fileName = Path.GetFileNameWithoutExtension(path);
            var dot = fileName.IndexOf('.');
            var baseName = dot < 0 ? fileName : fileName.Substring(0, dot);
            var culture = dot < 0 ? "" : fileName.Substring(dot + 1);
            var content = text?.ToString() ?? "";
            var entries = ImmutableArray.CreateBuilder<ResourceEntry>();
            var diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();
            try
            {
                var document = XDocument.Parse(content, LoadOptions.SetLineInfo);
                foreach (var data in document.Root?.Elements("data") ?? Enumerable.Empty<XElement>())
                {
                    token.ThrowIfCancellationRequested();
                    var location = LocationOf(path, text, data);
                    var key = (string)data.Attribute("name");
                    var value = data.Element("value");
                    if (string.IsNullOrEmpty(key))
                        diagnostics.Add(Diagnostic.Create(InvalidEntry, location, Path.GetFileName(path), "缺少 name 属性"));
                    else if (data.Attribute("type") != null || data.Attribute("mimetype") != null)
                        diagnostics.Add(Diagnostic.Create(InvalidEntry, location, key, "只支持字符串资源"));
                    else if (value == null)
                        diagnostics.Add(Diagnostic.Create(InvalidEntry, location, key, "缺少 value 元素"));
                    else
                        entries.Add(new ResourceEntry(key, value.Value, location));
                }
            }
            catch (XmlException exception)
            {
                var location = text == null || exception.LineNumber <= 0
                    ? Location.None
                    : LocationAt(path, text, exception.LineNumber, exception.LinePosition);
                diagnostics.Add(Diagnostic.Create(InvalidXml, location, Path.GetFileName(path), exception.Message));
            }
            return new ResourceFile(path, baseName, culture, entries.ToImmutable(), diagnostics.ToImmutable(), content);
        }

        private static Location LocationOf(string path, SourceText text, XElement element)
        {
            var info = (IXmlLineInfo)element;
            return info.HasLineInfo() && text != null
                ? LocationAt(path, text, info.LineNumber, info.LinePosition)
                : Location.Create(path, default, default);
        }

        private static Location LocationAt(string path, SourceText text, int line, int column)
        {
            var lineIndex = Math.Min(Math.Max(line - 1, 0), text.Lines.Count - 1);
            var textLine = text.Lines[lineIndex];
            var start = Math.Min(textLine.Start + Math.Max(column - 1, 0), textLine.End);
            var span = TextSpan.FromBounds(start, textLine.End);
            return Location.Create(path, span, text.Lines.GetLinePositionSpan(span));
        }

        internal static GenerationResult Generate(ImmutableArray<ResourceFile> files, string rootNamespace)
        {
            var diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();
            if (files.IsDefaultOrEmpty)
                return new GenerationResult(null, diagnostics.ToImmutable());
            foreach (var file in files)
                diagnostics.AddRange(file.Diagnostics);

            var ordered = files.OrderBy(file => file.Culture, StringComparer.Ordinal).ToList();
            var baseNames = ordered.Select(file => file.BaseName).Distinct(StringComparer.Ordinal).ToList();
            if (baseNames.Count > 1)
                diagnostics.Add(Diagnostic.Create(ResourceSet, Location.None,
                    "只能有一组文案资源，实际为：" + string.Join("、", baseNames)));
            var neutral = ordered.FirstOrDefault(file => file.Culture.Length == 0);
            if (neutral == null)
            {
                diagnostics.Add(Diagnostic.Create(ResourceSet, Location.None, "缺少不带语言后缀的英文默认资源"));
                return new GenerationResult(null, diagnostics.ToImmutable());
            }
            foreach (var group in ordered.GroupBy(file => file.Culture).Where(group => group.Count() > 1))
                diagnostics.Add(Diagnostic.Create(ResourceSet, Location.None, "语言 '" + group.Key + "' 有多份资源"));

            // 每种语言：键到条目的映射，并报告重复键。
            var tables = new List<KeyValuePair<ResourceFile, Dictionary<string, ResourceEntry>>>();
            foreach (var file in ordered)
            {
                var table = new Dictionary<string, ResourceEntry>(StringComparer.Ordinal);
                foreach (var entry in file.Entries)
                {
                    if (table.ContainsKey(entry.Key))
                        diagnostics.Add(Diagnostic.Create(DuplicateKey, entry.Location, file.FileName, entry.Key));
                    else
                        table.Add(entry.Key, entry);
                }
                tables.Add(new KeyValuePair<ResourceFile, Dictionary<string, ResourceEntry>>(file, table));
            }
            var english = tables.First(pair => pair.Key == neutral).Value;
            var keys = neutral.Entries.Select(entry => entry.Key).Distinct(StringComparer.Ordinal).ToList();

            // 键名与生成成员名。
            var members = new Dictionary<string, string>(StringComparer.Ordinal);
            var owners = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var key in keys)
            {
                var entry = english[key];
                var parts = key.Split('.');
                if (parts.Length < 3 || parts[0] != "String" || parts.Any(string.IsNullOrWhiteSpace))
                {
                    diagnostics.Add(Diagnostic.Create(InvalidEntry, entry.Location, key, "键名须为 String.<领域>.<名称>"));
                    continue;
                }
                var member = ToIdentifier(key);
                if (owners.TryGetValue(member, out var other))
                    diagnostics.Add(Diagnostic.Create(MemberCollision, entry.Location, key, other, member));
                else
                {
                    owners.Add(member, key);
                    members.Add(key, member);
                }
            }

            // 英文格式串决定参数个数，译文须使用同一组参数编号。
            var arities = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var key in keys)
            {
                var entry = english[key];
                if (!TryGetPlaceholders(entry.Value, out var indexes, out var error))
                {
                    diagnostics.Add(Diagnostic.Create(InvalidFormat, entry.Location, neutral.FileName, key, error));
                    continue;
                }
                var arity = indexes.Count == 0 ? 0 : indexes.Max() + 1;
                if (indexes.Count != arity)
                {
                    diagnostics.Add(Diagnostic.Create(InvalidFormat, entry.Location, neutral.FileName, key,
                        "参数编号须从 {0} 起连续"));
                    continue;
                }
                arities.Add(key, arity);
            }

            foreach (var pair in tables)
            {
                var file = pair.Key;
                if (file == neutral)
                    continue;
                foreach (var entry in file.Entries.Where(entry => !english.ContainsKey(entry.Key)))
                    diagnostics.Add(Diagnostic.Create(ExtraTranslation, entry.Location, file.FileName, entry.Key));
                foreach (var key in keys)
                {
                    if (!pair.Value.TryGetValue(key, out var entry))
                    {
                        diagnostics.Add(Diagnostic.Create(MissingTranslation,
                            Location.Create(file.Path, default, default), file.FileName, key));
                        continue;
                    }
                    if (!TryGetPlaceholders(entry.Value, out var indexes, out var error))
                    {
                        diagnostics.Add(Diagnostic.Create(InvalidFormat, entry.Location, file.FileName, key, error));
                        continue;
                    }
                    if (arities.TryGetValue(key, out var arity) && !indexes.SetEquals(Enumerable.Range(0, arity)))
                        diagnostics.Add(Diagnostic.Create(PlaceholderMismatch, entry.Location, file.FileName, key,
                            Describe(indexes), Describe(Enumerable.Range(0, arity))));
                }
            }

            if (diagnostics.Count > 0)
                return new GenerationResult(null, diagnostics.ToImmutable());
            var cultures = tables.Select(pair => pair.Key.Culture).ToList();
            return new GenerationResult(WriteSource(rootNamespace, cultures, keys, members, arities, tables),
                diagnostics.ToImmutable());
        }

        private static string Describe(IEnumerable<int> indexes)
        {
            var list = indexes.OrderBy(index => index).Select(index => "{" + index + "}").ToList();
            return list.Count == 0 ? "（无）" : string.Join(" ", list);
        }

        private static string WriteSource(string rootNamespace, List<string> cultures, List<string> keys,
            Dictionary<string, string> members, Dictionary<string, int> arities,
            List<KeyValuePair<ResourceFile, Dictionary<string, ResourceEntry>>> tables)
        {
            var builder = new StringBuilder();
            builder.AppendLine("// <auto-generated/>");
            builder.AppendLine("#nullable enable");
            builder.AppendLine();
            builder.Append("namespace ").Append(rootNamespace).AppendLine();
            builder.AppendLine("{");
            builder.Append("    partial class ").Append(ClassName).AppendLine();
            builder.AppendLine("    {");
            // 语言序号由构造函数里的常量映射得出，不依赖静态字段的初始化顺序。
            builder.AppendLine("        private readonly int _culture;");
            builder.AppendLine();
            builder.AppendLine("        /// <param name=\"culture\">资源文件名中的语言后缀；英文默认资源为空字符串。</param>");
            builder.Append("        private ").Append(ClassName).AppendLine("(string culture)");
            builder.AppendLine("        {");
            builder.AppendLine("            _culture = culture switch");
            builder.AppendLine("            {");
            for (var index = 0; index < cultures.Count; index++)
                builder.Append("                ").Append(Literal(cultures[index])).Append(" => ").Append(index).AppendLine(",");
            builder.AppendLine("                _ => throw new global::System.ArgumentOutOfRangeException(nameof(culture), culture, null)");
            builder.AppendLine("            };");
            builder.AppendLine("        }");

            foreach (var key in keys)
            {
                var arity = arities[key];
                var values = tables.Select(pair => pair.Value[key].Value).ToList();
                builder.AppendLine();
                builder.Append("        /// <summary>").Append(Preview(values[0])).AppendLine("</summary>");
                if (arity == 0)
                {
                    builder.Append("        public string ").Append(members[key]).Append(" => ");
                    AppendSelection(builder, values.Select(Unescape).ToList());
                    builder.AppendLine(";");
                    continue;
                }
                var parameters = Enumerable.Range(0, arity).Select(index => "arg" + index).ToList();
                builder.Append("        public string ").Append(members[key]).Append('(')
                    .Append(string.Join(", ", parameters.Select(name => "object? " + name))).AppendLine(") =>");
                builder.Append("            global::System.String.Format(global::System.Globalization.CultureInfo.InvariantCulture, ");
                AppendSelection(builder, values);
                builder.Append(", ").Append(string.Join(", ", parameters)).AppendLine(");");
            }
            builder.AppendLine("    }");
            builder.AppendLine("}");
            return builder.ToString();
        }

        /// <summary>按实例语言选择译文；未匹配时取英文。</summary>
        private static void AppendSelection(StringBuilder builder, List<string> values)
        {
            builder.Append("_culture switch { ");
            for (var index = 1; index < values.Count; index++)
                builder.Append(index).Append(" => ").Append(Literal(values[index])).Append(", ");
            builder.Append("_ => ").Append(Literal(values[0])).Append(" }");
        }

        private static string Preview(string value)
        {
            var text = SecurityElement.Escape(value).Replace("\r", "").Replace("\n", " ");
            return text.Length > 100 ? text.Substring(0, 97) + "..." : text;
        }

        /// <summary>键名中的点号等非字母数字字符转换为下划线，与界面语言文件的生成规则一致。</summary>
        internal static string ToIdentifier(string key)
        {
            var builder = new StringBuilder(key.Length + 1);
            foreach (var c in key)
                builder.Append(char.IsLetterOrDigit(c) ? c : '_');
            if (builder.Length == 0 || char.IsDigit(builder[0]))
                builder.Insert(0, '_');
            return builder.ToString();
        }

        internal static string Literal(string value)
        {
            var builder = new StringBuilder(value.Length + 2).Append('"');
            foreach (var c in value)
            {
                switch (c)
                {
                    case '"': builder.Append("\\\""); break;
                    case '\\': builder.Append("\\\\"); break;
                    case '\r': builder.Append("\\r"); break;
                    case '\n': builder.Append("\\n"); break;
                    case '\t': builder.Append("\\t"); break;
                    default:
                        if (char.IsControl(c) || c == (char)0x2028 || c == (char)0x2029)
                            builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else
                            builder.Append(c);
                        break;
                }
            }
            return builder.Append('"').ToString();
        }

        /// <summary>无占位符的条目直接作为属性值，复合格式中的 {{ 与 }} 还原为单个括号。</summary>
        private static string Unescape(string value) => value.Replace("{{", "{").Replace("}}", "}");

        /// <summary>
        /// 按复合格式语法解析占位符：{编号[,宽度][:格式]}，{{ 与 }} 为转义；返回出现过的参数编号。
        /// </summary>
        internal static bool TryGetPlaceholders(string value, out HashSet<int> indexes, out string error)
        {
            indexes = new HashSet<int>();
            error = null;
            var i = 0;
            while (i < value.Length)
            {
                var c = value[i];
                if (c == '}')
                {
                    if (i + 1 < value.Length && value[i + 1] == '}')
                    {
                        i += 2;
                        continue;
                    }
                    error = "位置 " + i + " 的 } 没有配对，字面括号须写成 }}";
                    return false;
                }
                if (c != '{')
                {
                    i++;
                    continue;
                }
                if (i + 1 < value.Length && value[i + 1] == '{')
                {
                    i += 2;
                    continue;
                }
                var start = i++;
                var digits = i;
                while (i < value.Length && value[i] >= '0' && value[i] <= '9')
                    i++;
                if (i == digits || i - digits > 3)
                {
                    error = "位置 " + start + " 的占位符缺少参数编号";
                    return false;
                }
                var index = int.Parse(value.Substring(digits, i - digits), CultureInfo.InvariantCulture);
                while (i < value.Length && value[i] == ' ')
                    i++;
                if (i < value.Length && value[i] == ',')
                {
                    i++;
                    while (i < value.Length && value[i] == ' ')
                        i++;
                    if (i < value.Length && value[i] == '-')
                        i++;
                    var width = i;
                    while (i < value.Length && value[i] >= '0' && value[i] <= '9')
                        i++;
                    if (i == width)
                    {
                        error = "位置 " + start + " 的占位符宽度无效";
                        return false;
                    }
                    while (i < value.Length && value[i] == ' ')
                        i++;
                }
                if (i < value.Length && value[i] == ':')
                {
                    i++;
                    while (i < value.Length && value[i] != '}')
                    {
                        if (value[i] == '{')
                        {
                            error = "位置 " + start + " 的占位符格式中含有未转义的 {";
                            return false;
                        }
                        i++;
                    }
                }
                if (i >= value.Length || value[i] != '}')
                {
                    error = "位置 " + start + " 的占位符没有闭合";
                    return false;
                }
                i++;
                indexes.Add(index);
            }
            return true;
        }
    }
}
