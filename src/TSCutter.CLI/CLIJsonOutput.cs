using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TSCutter.CLI;

/// <summary>每次调用只写出一份结果文档；尚无结果时不写标准输出。</summary>
internal sealed class CLIJsonOutput(string command)
{
    internal JsonObject Result { get; } = new();

    internal void Write()
    {
        if (Result.Count == 0)
            return;
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = true,
            NewLine = "\n",
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        writer.WriteStartObject();
        writer.WriteNumber("schema_version", 1);
        writer.WriteString("command", command);
        foreach (var (name, value) in Result)
        {
            writer.WritePropertyName(name);
            if (value is null)
                writer.WriteNullValue();
            else
                value.WriteTo(writer);
        }
        writer.WriteEndObject();
        writer.Flush();
        Console.Out.Write(Encoding.UTF8.GetString(buffer.WrittenSpan));
        Console.Out.Write('\n');
    }
}

internal static partial class Commands
{
    private static JsonArray JsonRows<T>(IEnumerable<T> items, Func<T, JsonNode?> makeRow) =>
        new(items.Select(makeRow).ToArray());

    private static JsonArray JsonNumbers(IEnumerable<int> values) => JsonRows(values, value => value);

    private static double? JsonSeconds(double value) => double.IsFinite(value) ? value : null;

    private static string? JsonString(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
