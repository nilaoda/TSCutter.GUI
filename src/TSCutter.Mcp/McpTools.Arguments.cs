using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using TSCutter.Core.IO;
using TSCutter.Core.Media;

namespace TSCutter.Mcp;

internal static partial class McpTools
{
    /// <summary>
    /// 一次调用给出的参数，按 <see cref="McpParameter"/> 的定义读取与检查：类型或取值不对时抛出 <see cref="McpToolException"/>，
    /// 说明哪个参数有误。没有给出或为 null 的参数读取为 null。
    /// </summary>
    /// <param name="owner">读取片段中的字段时为片段的位置，例如 clips[0]，报错时写在字段名之前。</param>
    private sealed class McpArguments(IDictionary<string, JsonElement>? values, MediaWorkspace? scope, string owner = "")
    {
        /// <summary>允许读写的范围；为 null 时不限制。</summary>
        public MediaWorkspace? Scope => scope;

        public string Owner => owner;

        /// <summary>报错时的参数名称。</summary>
        public string Label(McpParameter parameter) => owner.Length > 0 ? $"{owner}.{parameter.Name}" : parameter.Name;

        private JsonElement? Find(McpParameter parameter) =>
            values is not null && values.TryGetValue(parameter.Name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;

        public string? Get(McpTextParameter parameter) => Text(parameter);

        private string? Text(McpParameter parameter) => Find(parameter) switch
        {
            null => null,
            { ValueKind: JsonValueKind.String } value => value.GetString(),
            _ => throw new McpToolException($"{Label(parameter)} must be a string.")
        };

        /// <summary>必须是绝对路径：相对路径会按服务进程的当前目录解析，结果落在用户找不到的位置。</summary>
        public string AbsolutePath(McpTextParameter parameter)
        {
            var path = Get(parameter) ?? throw new McpToolException($"{Label(parameter)} is required.");
            return Path.IsPathFullyQualified(path)
                ? Path.GetFullPath(path)
                : throw new McpToolException($"{Label(parameter)} must be an absolute path.");
        }

        public string ExistingFile(McpTextParameter parameter)
        {
            var path = AbsolutePath(parameter);
            RequireInScope(scope, path, Label(parameter));
            if (!File.Exists(path))
                throw new McpToolException($"File not found: {path}");
            return path;
        }

        /// <summary>要写出的文件：绝对路径，有范围时必须在范围内。</summary>
        public string OutputPath(McpTextParameter parameter)
        {
            var path = AbsolutePath(parameter);
            RequireInScope(scope, path, Label(parameter));
            return path;
        }

        public T? Get<T>(McpChoiceParameter<T> parameter) where T : struct
        {
            if (Text(parameter) is not { } text)
                return null;
            foreach (var choice in parameter.Choices)
                if (choice.Text == text)
                    return choice.Value;
            var names = parameter.Choices.Select(item => item.Text).ToArray();
            throw new McpToolException($"{Label(parameter)} must be {string.Join(", ", names[..^1])} or {names[^1]}, not {text}.");
        }

        public int? Get(McpIntegerParameter parameter) => Find(parameter) switch
        {
            null => null,
            { ValueKind: JsonValueKind.Number } value when value.TryGetInt32(out var number) && number >= parameter.Minimum &&
                                                           number <= parameter.Maximum => number,
            _ => throw new McpToolException($"{Label(parameter)} must be an integer from {parameter.Minimum} to {parameter.Maximum}.")
        };

        public bool? Get(McpBooleanParameter parameter) => Find(parameter) switch
        {
            null => null,
            { ValueKind: JsonValueKind.True } => true,
            { ValueKind: JsonValueKind.False } => false,
            _ => throw new McpToolException($"{Label(parameter)} must be true or false.")
        };

        /// <summary>没有给出时返回空列表。</summary>
        public IReadOnlyList<string> Get(McpTextListParameter parameter) => Find(parameter) switch
        {
            null => [],
            { ValueKind: JsonValueKind.Array } array when array.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String) =>
                array.EnumerateArray().Select(item => item.GetString()!).ToArray(),
            _ => throw new McpToolException($"{Label(parameter)} must be an array of strings.")
        };

        public double? Get(McpTimeParameter parameter) => Find(parameter) switch
        {
            null => null,
            { ValueKind: JsonValueKind.Number } value when value.TryGetDouble(out var seconds) && double.IsFinite(seconds) &&
                                                           seconds >= 0 => seconds,
            { ValueKind: JsonValueKind.String } value when TimeText.TryParse(value.GetString()!, out var seconds) => seconds,
            _ => throw new McpToolException($"{Label(parameter)} must be seconds (a non-negative number) or HH:MM:SS.mmm.")
        };

        public long? Get(McpPtsParameter parameter) => Find(parameter) switch
        {
            null => null,
            { ValueKind: JsonValueKind.Number } value when value.TryGetInt64(out var pts) => pts,
            _ => throw new McpToolException($"{Label(parameter)} must be an integer pts as listed by contact_sheet or frames_around.")
        };

        /// <summary>每个片段的字段，按给出的顺序逐个检查与返回；至少要有一个片段。</summary>
        public IEnumerable<McpArguments> Get(McpClipsParameter parameter)
        {
            var label = Label(parameter);
            if (Find(parameter) is not { ValueKind: JsonValueKind.Array } array || array.GetArrayLength() == 0)
                throw new McpToolException($"{label} must be a non-empty array.");
            if (array.GetArrayLength() > McpClipsParameter.Maximum)
                throw new McpToolException($"{label} can have at most {McpClipsParameter.Maximum} clips.");
            var names = parameter.Fields.Select(field => field.Name).ToArray();
            return array.EnumerateArray().Select((clip, i) =>
            {
                var position = $"{label}[{i}]";
                if (clip.ValueKind != JsonValueKind.Object)
                    throw new McpToolException($"{position} must be an object.");
                var fields = new Dictionary<string, JsonElement>();
                foreach (var property in clip.EnumerateObject())
                {
                    // 拼错的字段名（如 note）不能静默忽略，否则备注或边界会悄悄丢失。
                    if (!names.Contains(property.Name))
                        throw new McpToolException($"{position} has an unknown field \"{property.Name}\"; the fields of a clip are {string.Join(", ", names)}.");
                    fields[property.Name] = property.Value;
                }
                return new McpArguments(fields, scope, position);
            });
        }
    }
}
