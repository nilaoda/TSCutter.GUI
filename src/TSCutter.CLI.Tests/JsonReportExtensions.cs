using System.Text.Json;

namespace TSCutter.CLI.Tests;

internal static class JsonReportExtensions
{
    internal static JsonElement Report(this string output) => JsonSerializer.Deserialize<JsonElement>(output);
    internal static JsonElement.ArrayEnumerator Rows(this JsonElement value, string name) => value.GetProperty(name).EnumerateArray();
    internal static long Number(this JsonElement value, string name) => value.GetProperty(name).GetInt64();
    internal static string? Text(this JsonElement value, string name) => value.GetProperty(name).GetString();
    internal static bool Flag(this JsonElement value, string name) => value.GetProperty(name).GetBoolean();
    internal static bool Has(this JsonElement value, string name) => value.TryGetProperty(name, out _);
}
