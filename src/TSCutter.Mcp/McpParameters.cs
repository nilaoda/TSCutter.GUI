using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using TSCutter.Core.Editing;

namespace TSCutter.Mcp;

/// <summary>
/// 工具的一个参数：名称、格式与给大模型看的说明。工具列表中的 JSON Schema 由它生成，读取参数时也用同一个对象，
/// 名称、取值范围和可选的值因此只写一次。
/// </summary>
internal abstract class McpParameter(string name, string description)
{
    public string Name => name;

    /// <summary>是否列为必需的参数。</summary>
    public bool Required { get; init; }

    private JsonObject Schema()
    {
        var schema = new JsonObject();
        AddFormat(schema);
        if (description.Length > 0)
            schema["description"] = description;
        return schema;
    }

    /// <summary>写出这种参数的类型与取值限制。</summary>
    protected abstract void AddFormat(JsonObject schema);

    /// <summary>由这些参数组成的对象的 JSON Schema。</summary>
    public static JsonObject ObjectSchema(IReadOnlyList<McpParameter> parameters)
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject(parameters.Select(item => KeyValuePair.Create(item.Name, (JsonNode?)item.Schema())))
        };
        if (parameters.Any(item => item.Required))
            schema["required"] = new JsonArray(parameters.Where(item => item.Required).Select(item => (JsonNode?)item.Name).ToArray());
        return schema;
    }
}

/// <summary>文字，也用于路径。</summary>
internal sealed class McpTextParameter(string name, string description) : McpParameter(name, description)
{
    protected override void AddFormat(JsonObject schema) => schema["type"] = "string";
}

/// <summary>一组文字。</summary>
internal sealed class McpTextListParameter(string name, string description) : McpParameter(name, description)
{
    protected override void AddFormat(JsonObject schema)
    {
        schema["type"] = "array";
        schema["items"] = new JsonObject { ["type"] = "string" };
    }
}

/// <summary>从几个固定的文字中选一个，各对应一个值。</summary>
internal sealed class McpChoiceParameter<T>(string name, IReadOnlyList<(string Text, T Value)> choices, string description)
    : McpParameter(name, description) where T : struct
{
    public IReadOnlyList<(string Text, T Value)> Choices => choices;

    protected override void AddFormat(JsonObject schema)
    {
        schema["type"] = "string";
        schema["enum"] = new JsonArray(choices.Select(item => (JsonNode?)item.Text).ToArray());
    }
}

/// <summary>有范围的整数，两端的值都可以取。</summary>
internal sealed class McpIntegerParameter(string name, int minimum, int maximum, string description) : McpParameter(name, description)
{
    public int Minimum => minimum;
    public int Maximum => maximum;

    protected override void AddFormat(JsonObject schema)
    {
        schema["type"] = "integer";
        schema["minimum"] = minimum;
        schema["maximum"] = maximum;
    }
}

internal sealed class McpBooleanParameter(string name, string description) : McpParameter(name, description)
{
    protected override void AddFormat(JsonObject schema) => schema["type"] = "boolean";
}

/// <summary>时间：秒数，或 HH:MM:SS.mmm。</summary>
internal sealed class McpTimeParameter(string name, string description) : McpParameter(name, description)
{
    protected override void AddFormat(JsonObject schema) => schema["type"] = new JsonArray("number", "string");
}

/// <summary>画面的显示时间戳，取自工具列出的 pts。</summary>
internal sealed class McpPtsParameter(string name, string description) : McpParameter(name, description)
{
    protected override void AddFormat(JsonObject schema) => schema["type"] = "integer";
}

/// <summary>一组片段，每个片段是由 <paramref name="fields"/> 组成的对象，不接受其他字段。</summary>
internal sealed class McpClipsParameter(string name, IReadOnlyList<McpParameter> fields) : McpParameter(name, "")
{
    /// <summary>最多可以给出的片段数。</summary>
    public const int Maximum = CutterProjectFile.MaximumItems;

    public IReadOnlyList<McpParameter> Fields => fields;

    protected override void AddFormat(JsonObject schema)
    {
        var clip = ObjectSchema(fields);
        clip["additionalProperties"] = false;
        schema["type"] = "array";
        schema["minItems"] = 1;
        schema["items"] = clip;
    }
}
