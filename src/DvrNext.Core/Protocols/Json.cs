using System.Text.Json.Nodes;

namespace DvrNext.Core;

internal static class Json
{
    public static long? Long(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        try
        {
            if (value.TryGetValue<long>(out var l)) return l;
            if (value.TryGetValue<int>(out var i)) return i;
            if (value.TryGetValue<uint>(out var u)) return u;
            if (value.TryGetValue<double>(out var d) && double.IsFinite(d)) return (long)d;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or OverflowException) { }
        return null;
    }

    public static bool IsTrue(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var b) && b;
    public static bool IsFalse(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var b) && !b;

    public static string? Str(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            try { if (value.TryGetValue<string>(out var s)) return s; } catch (InvalidOperationException) { }
        }
        return null;
    }

    public static JsonObject? Object(JsonNode? node) => node as JsonObject;
    public static JsonArray? Array(JsonNode? node) => node as JsonArray;
    public static JsonObject Child(JsonNode? node, string name) => (node as JsonObject)?[name] as JsonObject ?? new JsonObject();
}
