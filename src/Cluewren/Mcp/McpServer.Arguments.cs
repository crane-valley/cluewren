using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cluewren.Mcp;

public sealed partial class McpServer
{
    const int MaxRepeated = 60;

    static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    static string? ReadArguments(string tool, JsonObject args, bool strict)
    {
        if (!ModernInputs.TryGetValue(tool, out var input))
            return null;
        foreach (var (name, value) in args.ToArray())
        {
            if (input["properties"]![name] is not JsonObject property)
            {
                if (strict)
                    return $"{tool} received an unexpected argument. Use only the listed arguments.";
                continue;
            }
            if (value is null && name != "host" && tool != "host_status")
                args.Remove(name);
            else if (ReadAs(value, property, name != "code") is { } read)
                args[name] = read;
            else
                return tool == "host_status" ? $"Invalid {name} for {tool}. Pass {Form(property)}."
                    : $"Invalid {name} for {tool}: {Repeated(value)}. Pass {Form(property)}.";
        }
        if (strict)
            foreach (var field in input["required"]!.AsArray())
                if (Text(field) is { } required && !args.ContainsKey(required))
                    return $"Pass {required} to {tool}.";
        return null;
    }

    static JsonNode? ReadAs(JsonNode? value, JsonObject property, bool trim = true)
    {
        var text = trim ? Text(value)?.Trim() : Text(value);
        switch (Text(property["type"]))
        {
            case "string":
                if (text is null || text.Length < ((int?)property["minLength"] ?? 0))
                    return null;
                return property["enum"] is not JsonArray options ? text
                    : options.Select(Text).FirstOrDefault(option => text.Equals(option, StringComparison.OrdinalIgnoreCase));
            case "array":
                var items = value is JsonArray given ? given : text is null ? null : ListOf(text);
                var read = items?.Select(item => ReadAs(item, property["items"]!.AsObject())).ToArray();
                return read is null || read.Contains(null) ? null : new JsonArray(read);
            case "boolean":
                return value is JsonValue flag && flag.TryGetValue<bool>(out var set) || bool.TryParse(text, out set) ? set : null;
            default:
                if (value?.GetValueKind() == JsonValueKind.Number)
                    text = value.ToJsonString();
                return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
                    && (Text(property["type"]) != "integer" || double.IsInteger(number)) ? number : null;
        }
    }

    static JsonArray ListOf(string text)
    {
        if (text.Length == 0)
            return [];
        try
        {
            if (text[0] == '[' && JsonNode.Parse(text) is JsonArray list && list.All(item => Text(item) is not null))
                return list;
        }
        catch (JsonException)
        {
        }
        return [text];
    }

    static string Repeated(JsonNode? value)
    {
        var text = value?.ToJsonString(Readable) ?? "null";
        return text.Length <= MaxRepeated ? text : text[..MaxRepeated] + "...";
    }

    static string Form(JsonObject property)
    {
        if (property["enum"] is JsonArray options)
            return string.Join(", ", options.SkipLast(1).Select(Text)) + $" or {Text(options[^1])}";
        return Text(property["type"]) switch
        {
            "array" => "a list of strings",
            "boolean" => "true or false",
            "number" => "a number",
            "integer" => "a whole number",
            _ => property["minLength"] is null ? "text" : "text that is not empty",
        };
    }
}
