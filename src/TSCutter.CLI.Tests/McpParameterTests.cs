using System.Globalization;
using System.Text.Json.Nodes;
using TSCutter.Mcp;
using Xunit;

namespace TSCutter.CLI.Tests;

/// <summary>由参数定义生成的 JSON Schema。</summary>
public sealed class McpParameterTests
{
    [Fact]
    public void SchemaDescribesEveryKindOfParameter()
    {
        var previous = CultureInfo.CurrentCulture;
        // 有的区域用别的负号，不能影响 JSON 中的数字。
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.NegativeSign = "\u2212";
        CultureInfo.CurrentCulture = culture;
        try
        {
            var time = new McpTimeParameter("time", "Time.");
            var schema = McpParameter.ObjectSchema(
            [
                new McpTextParameter("text", "Say \"text\".") { Required = true },
                new McpTextListParameter("list", "List."),
                new McpChoiceParameter<int>("choice", [("one", 1), ("two", 2)], "Choice."),
                new McpIntegerParameter("number", -90, 20, "Number."),
                new McpBooleanParameter("flag", "Flag."),
                time,
                new McpPtsParameter("pts", "Pts."),
                new McpClipsParameter("clips", [time]) { Required = true }
            ]);
            Assert.Equal(JsonNode.Parse("""
                {"type":"object","properties":{
                  "text":{"type":"string","description":"Say \"text\"."},
                  "list":{"type":"array","items":{"type":"string"},"description":"List."},
                  "choice":{"type":"string","enum":["one","two"],"description":"Choice."},
                  "number":{"type":"integer","minimum":-90,"maximum":20,"description":"Number."},
                  "flag":{"type":"boolean","description":"Flag."},
                  "time":{"type":["number","string"],"description":"Time."},
                  "pts":{"type":"integer","description":"Pts."},
                  "clips":{"type":"array","minItems":1,"items":{"type":"object","properties":{
                    "time":{"type":["number","string"],"description":"Time."}},"additionalProperties":false}}},
                 "required":["text","clips"]}
                """)!.ToJsonString(), schema.ToJsonString());
            Assert.Null(McpParameter.ObjectSchema([time])["required"]);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
