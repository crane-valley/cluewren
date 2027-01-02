using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Cluewren.Mcp;

namespace Cluewren.Regression;

public sealed class TestError(Reason reason, string detail = "", Exception? inner = null)
    : Exception(detail.Length == 0 ? reason.Code() : $"{reason.Code()}: {detail}", inner)
{
    public Reason Reason { get; } = reason;
    public string Detail { get; } = detail;

    public static void Require(bool valid, Reason reason = Reason.InvalidResult, string detail = "")
    {
        if (!valid)
            throw new TestError(reason, detail);
    }
}

public static class TestJson
{
    public static readonly UTF8Encoding Utf8 = new(false, true);

    public static readonly JsonSerializerOptions Format = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        MaxDepth = 24,
    };

    public static T Read<T>(ReadOnlySpan<byte> source, Reason reason = Reason.InvalidResult)
    {
        try
        {
            Utf8.GetCharCount(source);
            return JsonSerializer.Deserialize<T>(source, Format) ?? throw new TestError(reason);
        }
        catch (DecoderFallbackException e)
        {
            throw new TestError(reason, "Invalid UTF-8.", e);
        }
        catch (JsonException e)
        {
            throw new TestError(reason, $"Invalid JSON at line {e.LineNumber + 1}, byte {e.BytePositionInLine}.", e);
        }
    }
}

public sealed record TestCase(string Id, int TimeoutSeconds, string Initial, string[] Preconditions, string Expectation)
{
    internal IEnumerable<string> Items => Preconditions.Prepend(Initial).Append(Expectation);
    internal string Role(int index) => index == 0 ? "initial" : index == Preconditions.Length + 1 ? "expectation" : "precondition";
    internal int Budget => 340 + TimeoutSeconds;
}

public sealed partial record TestSuite(int SchemaVersion, string KitVersion, string Profile, TestCase[] Cases)
{
    public const int MaxAttempts = 100;

    public static bool Id(string? name)
    {
        if (name is not { Length: >= 1 and <= 48 } || name[0] == '-' || name[^1] == '-' ||
            name.Contains("--") || name.Any(c => !(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')))
            return false;
        if (name is "con" or "prn" or "aux" or "nul")
            return false;
        return name.Length != 4 || name[3] is < '0' or > '9' || name[..3] is not ("com" or "lpt");
    }

    public static TestSuite Parse(ReadOnlySpan<byte> bytes)
    {
        var suite = Read(bytes);
        TestError.Require(suite.SchemaVersion == 1 && suite.Profile == "stateless" &&
            suite.Cases.Length is >= 1 and <= MaxAttempts, Reason.InvalidSuite,
            "Use schemaVersion 1, profile stateless and 1 to 100 cases.");
        TestError.Require(suite.KitVersion == PlaytestRun.KitVersion, Reason.KitMismatch,
            $"This installation requires kitVersion {PlaytestRun.KitVersion}.");
        HashSet<string> ids = [];
        for (var index = 0; index < suite.Cases.Length; index++)
        {
            if (Broken(suite.Cases[index], ids) is { } rule)
                throw new TestError(Reason.InvalidSuite, $"Case {index + 1}: {rule}.");
        }
        return suite;
    }

    static string? Broken(TestCase? test, HashSet<string> ids)
    {
        const string form = "use lower-case letters, digits and single internal hyphens, up to 48 characters and no Windows device name, in";
        if (test == null)
            return "replace null with a case";
        if (!Id(test.Id))
            return $"{form} id";
        if (!ids.Add(test.Id))
            return $"an earlier case has the id {test.Id} too";
        if (test.TimeoutSeconds is < 1 or > 300)
            return "timeoutSeconds must be 1 to 300";
        if (test.Preconditions.Length > 31)
            return "at most 31 preconditions are allowed";
        var items = test.Items.ToArray();
        var wrong = Array.FindIndex(items, item => !Id(item));
        if (wrong >= 0)
            return $"{form} {(test.Role(wrong) == "precondition" ? $"preconditions[{wrong - 1}]" : test.Role(wrong))}";
        var twice = items.GroupBy(item => item).FirstOrDefault(same => same.Count() > 1);
        return twice == null ? null : $"{twice.Key} is used twice in initial, preconditions and expectation";
    }

    [GeneratedRegex("missing required properties including: (.+?)\\.")]
    private static partial Regex Missing();

    static TestSuite Read(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return TestJson.Read<TestSuite>(bytes, Reason.InvalidSuite);
        }
        catch (TestError e) when (e.InnerException is JsonException { Path: { Length: <= 200 } path } json && !path.Any(char.IsControl))
        {
            var missing = Missing().Match(json.Message).Groups[1].Value;
            throw new TestError(Reason.InvalidSuite,
                $"{e.Detail} {(missing.Length > 0 ? $"{path} has no {missing.Replace("'", "")}" : $"Check {path}")}.", json);
        }
    }

    public TestPlan Select(string? id, int repeat, int? seconds) =>
        SelectCases(id == null ? [] : [id], repeat, seconds);

    public TestPlan SelectCases(IReadOnlyList<string> ids, int repeat, int? seconds)
    {
        int count = ids.Count == 0 ? Cases.Length : ids.Count;
        TestError.Require(count is >= 1 and <= MaxAttempts && repeat is >= 1 and <= MaxAttempts &&
            repeat * count <= MaxAttempts, Reason.InvalidSuite, "Select 1 to 100 attempts.");
        var cases = Cases;
        if (ids.Count != 0)
        {
            var available = Cases.ToDictionary(c => c.Id, StringComparer.Ordinal);
            cases = new TestCase[ids.Count];
            for (int i = 0; i < ids.Count; i++)
            {
                if (!available.Remove(ids[i], out var test))
                    throw new TestError(Reason.InvalidSuite, "Choose distinct, exact IDs from test --list.");
                cases[i] = test;
            }
        }
        var attempts = Enumerable.Range(1, repeat)
            .SelectMany(number => cases.Select(test => new Attempt(test, number, Guid.NewGuid()))).ToArray();
        int needed = Math.Max(600, 360 + attempts.Sum(a => a.Test.Budget));
        TestError.Require(seconds == null || seconds >= needed && seconds <= 86400, Reason.InvalidSuite,
            $"Allow at least {needed} seconds for the suite and at most 86400.");
        return new(attempts, seconds ?? needed);
    }
}

public sealed record Attempt(TestCase Test, int Number, Guid Id);
public sealed record TestPlan(Attempt[] Attempts, int Seconds)
{
    internal PlanPreview Preview(SuiteFiles files)
    {
        var caseIds = Attempts.Where(a => a.Number == 1).Select(a => a.Test.Id).ToArray();
        int repeat = Attempts[^1].Number;
        var inputs = new
        {
            schemaVersion = 1, caseIds, repeat, suiteTimeoutSeconds = Seconds,
            inputHashes = files.Hashes.OrderBy(pair => pair.Key, StringComparer.Ordinal),
        };
        var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(inputs, TestJson.Format));
        return new(1, caseIds, repeat, Attempts.Length, Seconds, Convert.ToHexStringLower(hash));
    }
}

internal sealed record PlanPreview(int SchemaVersion, string[] CaseIds, int Repeat, int AttemptCount,
    int SuiteTimeoutSeconds, string PlanSha256);
