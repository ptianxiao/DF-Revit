using System.Text.Json;
using System.Text.Json.Nodes;

namespace DFRevit.Bridge;

/// <summary>An error whose message is meant for the caller, such as "No document is open".</summary>
public sealed class ToolException(string message) : Exception(message);

/// <summary>One operation, callable by AI clients over MCP and by the app over the WebSocket.</summary>
/// <param name="AiVisible">False keeps it from MCP, for results too large or too sensitive to enter a model's context.</param>
/// <param name="ProgramsOnly">True keeps it from browser pages and WebSocket clients: only a local program calling MCP
/// without an Origin header may run it, so a flaw in a web page cannot reach it.</param>
public sealed record Tool(
    string Name,
    string Description,
    JsonObject InputSchema,
    Func<JsonElement, CancellationToken, Task<object?>> Run,
    bool ReadOnly = true,
    bool AiVisible = true,
    bool ProgramsOnly = false);

public sealed class ToolRegistry
{
    private readonly Dictionary<string, Tool> _tools = new(StringComparer.Ordinal);
    public void Add(Tool tool) => _tools.Add(tool.Name, tool);
    public Tool? Find(string name) => _tools.GetValueOrDefault(name);
    public IEnumerable<Tool> All => _tools.Values;
}

public static class Schema
{
    public static JsonObject Str(string description) => new() { ["type"] = "string", ["description"] = description };
    public static JsonObject Int(string description) => new() { ["type"] = "integer", ["description"] = description };
    public static JsonObject Bool(string description) => new() { ["type"] = "boolean", ["description"] = description };
    public static JsonObject Any(string description) => new() { ["description"] = description };
    public static JsonObject IntList(string description) =>
        new() { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "integer" }, ["description"] = description };

    public static JsonObject Object(string[]? required = null, params (string Name, JsonObject Type)[] properties)
    {
        var props = new JsonObject();
        foreach (var (name, type) in properties) props[name] = type;
        var schema = new JsonObject { ["type"] = "object", ["properties"] = props };
        if (required is { Length: > 0 }) schema["required"] = new JsonArray(required.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray());
        return schema;
    }
}

public static class Args
{
    private static bool Has(JsonElement a, string name, out JsonElement v)
    {
        v = default;
        return a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out v) && v.ValueKind != JsonValueKind.Null;
    }

    public static string? Str(this JsonElement a, string name) =>
        !Has(a, name, out var v) ? null : v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText();

    public static string ReqStr(this JsonElement a, string name) =>
        a.Str(name) ?? throw new ToolException($"Missing argument '{name}'.");

    public static int Int(this JsonElement a, string name, int fallback) =>
        !Has(a, name, out var v) ? fallback
        : v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i
        : throw new ToolException($"Argument '{name}' must be an integer.");

    public static long ReqLong(this JsonElement a, string name) =>
        !Has(a, name, out var v) ? throw new ToolException($"Missing argument '{name}'.")
        : v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l) ? l
        : throw new ToolException($"Argument '{name}' must be an integer.");

    public static bool Bool(this JsonElement a, string name, bool fallback) =>
        !Has(a, name, out var v) ? fallback
        : v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean()
        : throw new ToolException($"Argument '{name}' must be true or false.");

    public static long[]? Longs(this JsonElement a, string name)
    {
        if (!Has(a, name, out var v)) return null;
        if (v.ValueKind != JsonValueKind.Array) throw new ToolException($"Argument '{name}' must be a list of integers.");
        return v.EnumerateArray().Select(x =>
            x.ValueKind == JsonValueKind.Number && x.TryGetInt64(out var l) ? l : throw new ToolException($"Argument '{name}' must be a list of integers.")).ToArray();
    }
}
