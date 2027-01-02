using Cluewren.Bridge;

namespace Cluewren.Decisions;

public static class ApiKeys
{
    public const string TypeSafeKey = "TYPESAFE_API_KEY";
    public const string TypeSafeModel = "TYPESAFE_MODEL";
    public const string TypeSafeBaseUrl = "TYPESAFE_BASE_URL";

    public static string KeysFile => Path.Combine(Rendezvous.DefaultFolder, "keys.env");

    public static string? Find(string name, string? file = null) => Locate(name, file)?.Value;

    public static (string Value, string From)? Locate(string name, string? file = null)
    {
        if (Unquoted(Environment.GetEnvironmentVariable(name)) is { } set)
            return (set, $"the environment variable {name}");
        var path = file ?? KeysFile;
        if (!File.Exists(path))
            return null;
        foreach (var line in File.ReadLines(path))
        {
            var separator = line.IndexOf('=');
            if (separator > 0 && line.AsSpan(0, separator).Trim().SequenceEqual(name) && !line.TrimStart().StartsWith('#'))
                return Unquoted(line[(separator + 1)..]) is { } value ? (value, path) : null;
        }
        return null;
    }

    static string? Unquoted(string? written)
    {
        var value = written?.Trim() ?? "";
        if (value.Length > 1 && value[0] is '"' or '\'' && value[^1] == value[0])
            value = value[1..^1];
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}
