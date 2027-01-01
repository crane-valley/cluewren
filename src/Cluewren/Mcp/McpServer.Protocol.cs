using System.Text.Json.Nodes;

namespace Cluewren.Mcp;

public sealed partial class McpServer
{
    const string Modern = "2026-07-28";
    const string Prefix = "io.modelcontextprotocol/";
    const string HandleInstructions = " Keep the run_handle from start_run for the tools that play and report. "
        + "If a call is still going, pass its call_handle to wait or stop. Give a frame describer only frame_run from INSTRUCTIONS.md.";

    static readonly string[] LegacyVersions = ["2025-11-25", Protocol, "2025-03-26", "2024-11-05"];

    static JsonArray Versions()
    {
        var versions = new JsonArray(Modern);
        foreach (var version in LegacyVersions)
            versions.Add(version);
        return versions;
    }

    static string LegacyVersion(string? requested) =>
        requested is null ? Protocol : LegacyVersions.Contains(requested) ? requested : LegacyVersions[0];

    static JsonObject ServerInfo() => new() { ["name"] = Name, ["version"] = Version };

    static JsonObject Discover() => new()
    {
        ["supportedVersions"] = Versions(),
        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
        ["instructions"] = Instructions + HandleInstructions,
    };

    static void Complete(JsonObject result, string method)
    {
        result["resultType"] = "complete";
        result["_meta"] = new JsonObject { [Prefix + "serverInfo"] = ServerInfo() };
        if (method is "server/discover" or "tools/list")
        {
            result["ttlMs"] = 60000;
            result["cacheScope"] = "private";
        }
    }

    static bool IsModern(string method, JsonObject? meta) =>
        method == "server/discover" || meta is not null &&
            (meta.ContainsKey(Prefix + "protocolVersion") || meta.ContainsKey(Prefix + "clientCapabilities")
                || meta.ContainsKey(Prefix + "clientInfo") || meta.ContainsKey(Prefix + "logLevel"));

    static bool ValidMetadata(JsonObject meta)
    {
        if (meta[Prefix + "clientCapabilities"] is not JsonObject capabilities ||
            capabilities.TryGetPropertyValue("extensions", out var extensions)
                && (extensions is not JsonObject map || map.Any(entry => entry.Value is not JsonObject)))
            return false;
        if (meta.TryGetPropertyValue(Prefix + "logLevel", out var level)
            && Text(level) is not ("debug" or "info" or "notice" or "warning" or "error" or "critical" or "alert" or "emergency"))
            return false;
        return !meta.TryGetPropertyValue(Prefix + "clientInfo", out var info)
            || info is JsonObject && Text(info["name"]) is not null && Text(info["version"]) is not null;
    }

    static JsonObject ModernInput(string name, string schema)
    {
        var input = JsonNode.Parse(schema)!.AsObject();
        input["additionalProperties"] = false;
        if (name is "start_run" or "host_status")
            return input;
        var field = name switch { "wait" or "stop" => "call_handle", "frames" => "frame_run", _ => "run_handle" };
        input["properties"]![field] = new JsonObject
        {
            ["type"] = "string", ["minLength"] = 1,
            ["description"] = field switch
            {
                "run_handle" => "The run_handle returned by start_run.",
                "call_handle" => "The call_handle returned when the call was still going.",
                _ => "The frame_run in the run's INSTRUCTIONS.md.",
            },
        };
        (input["required"] ??= new JsonArray()).AsArray().Add(field);
        return input;
    }

    static string? ArgumentProblem(string tool, JsonObject args)
    {
        var input = ModernInputs[tool];
        foreach (var field in input["required"]!.AsArray())
            if (Text(field) is { } required && !args.ContainsKey(required))
                return $"Pass {required} to {tool}.";
        foreach (var (name, value) in args)
        {
            if (input["properties"]![name] is not JsonObject property)
                return $"{tool} received an unexpected argument. Use only the listed arguments.";
            if (!Matches(value, property))
                return $"Invalid {name} for {tool}. Check the tool's input schema.";
        }
        return null;
    }

    static bool Matches(JsonNode? node, JsonObject property)
    {
        switch (Text(property["type"]))
        {
            case "string":
                return Text(node) is { } text && text.Length >= ((int?)property["minLength"] ?? 0)
                    && (property["enum"] is not JsonArray options || options.Any(option => Text(option) == text));
            case "array":
                return node is JsonArray items && items.All(item => Matches(item, property["items"]!.AsObject()));
            case "boolean":
                return node is JsonValue flag && flag.TryGetValue<bool>(out _);
            case "number":
            case "integer":
                return node is JsonValue number && number.TryGetValue<double>(out var value) && double.IsFinite(value)
                    && (Text(property["type"]) != "integer" || double.IsInteger(value));
            default:
                return false;
        }
    }
}
