using System.Text.Json;
using Cluewren.Kit;
using static Cluewren.Regression.TestError;

namespace Cluewren.Regression;

public sealed record Interaction(string Key, string Target, string Command, string[] Results);
public sealed record SceneContract(string Path, string Guid, TestRead[] Reads, Interaction[] Interactions,
    bool ChecksTargets)
{
    public void Validate()
    {
        Require(Definitions.ScenePath(Path) && System.Guid.TryParseExact(Guid, "N", out var id) && id != System.Guid.Empty && id.ToString("N") == Guid &&
            Reads.Length <= 64 && Reads.All(Definitions.Read) && Reads.DistinctBy(r => r.Id).Count() == Reads.Length &&
            Interactions.Length <= 32 && Interactions.All(i => i != null && TestSuite.Id(i.Key) && TestSuite.Id(i.Target) &&
                TestSuite.Id(i.Command) && i.Results.Length is >= 1 and <= 32 && i.Results.All(TestSuite.Id) &&
                i.Results.Distinct().Count() == i.Results.Length) &&
            Interactions.DistinctBy(i => i.Key).Count() == Interactions.Length &&
            Interactions.DistinctBy(i => (i.Target, i.Command)).Count() == Interactions.Length,
            Reason.RegistryMismatch);
        Require(ChecksTargets || Interactions.Length == 0, Reason.RegistryMismatch);
    }
}

public static class Definitions
{
    public static bool Read(TestRead? read) =>
        read != null && TestSuite.Id(read.Id) && read.Type is "bool" or "int";

    public static bool ScenePath(string? path)
    {
        if (path == null || path.Length >= 260 || !path.StartsWith("Assets/", StringComparison.Ordinal) ||
            !path.EndsWith(".unity", StringComparison.Ordinal) || path.Contains('\\') || path.Contains('~') ||
            Path.GetFileNameWithoutExtension(path).Length == 0)
            return false;
        try
        {
            foreach (var part in path.Split('/'))
                LocalFolder.CheckPart(part);
            return true;
        }
        catch (TestError) { return false; }
    }

    public static SceneContract Match(TestCase test, TestDescription description, SceneContract[] scenes)
    {
        foreach (var scene in scenes)
        {
            Require(scene != null, Reason.RegistryMismatch);
            scene!.Validate();
        }
        Require(scenes.Length > 0 && scenes.DistinctBy(s => s.Path, StringComparer.OrdinalIgnoreCase).Count() == scenes.Length &&
            scenes.DistinctBy(s => s.Guid).Count() == scenes.Length, Reason.RegistryMismatch);
        var match = scenes.SingleOrDefault(s => s.Path == description.StartMap);
        Require(ScenePath(description.StartMap) && match != null, Reason.InvalidScene,
            $"StartMap is not a registered scene. Registered: {List(scenes.Select(s => s.Path))}.");
        var definition = description.Definition;
        Require(!definition.UseNavigation || match!.ChecksTargets, Reason.DefinitionMismatch,
            "UseNavigation needs a scene with target checks.");
        var reads = definition.Reads;
        Require(reads.Length <= 64, Reason.InvalidReadId, "A harness declares at most 64 reads.");
        for (int i = 0; i < reads.Length; i++)
        {
            Require(Read(reads[i]) && match!.Reads.Contains(reads[i]), Reason.InvalidReadId,
                $"Read {i} is not registered for the scene. Registered: {List(match!.Reads.Select(r => $"{r.Id} ({r.Type})"))}.");
            Require(!reads[..i].Any(r => r.Id == reads[i].Id), Reason.InvalidReadId, $"Read {i} repeats '{reads[i].Id}'.");
        }
        var names = test.Items.ToArray();
        Require(definition.Items.Length == names.Length, Reason.DefinitionMismatch,
            $"The harness has {definition.Items.Length} items, suite.json has {names.Length}: {List(names)}.");
        HashSet<string> keys = [];
        string? previous = null;
        for (int i = 0; i < names.Length; i++)
        {
            var item = definition.Items[i];
            string role = test.Role(i);
            Require(item != null && item.Id == names[i], Reason.DefinitionMismatch,
                $"Item {i + 1} of the harness must be '{names[i]}', as in suite.json.");
            Require(item!.Role == role, Reason.DefinitionMismatch, $"Item '{names[i]}' must have the role {role}.");
            Require(item.Reads.Length > 0 || item.InteractionKey != null, Reason.DefinitionMismatch,
                $"Item '{names[i]}' needs a read or an interaction key.");
            Require(item.Reads.All(index => index >= 0 && index < reads.Length) &&
                item.Reads.Distinct().Count() == item.Reads.Length, Reason.DefinitionMismatch,
                $"Item '{names[i]}' must name each of its reads once, by its index in the harness's {reads.Length} reads, from 0.");
            if (item.InteractionKey is { } key)
            {
                Require(i != 0, Reason.DefinitionMismatch, $"The initial item '{names[i]}' takes no interaction key.");
                Require(match!.ChecksTargets && match.Interactions.Any(op => op.Key == key), Reason.DefinitionMismatch,
                    $"The interaction key of item '{names[i]}' is not registered for the scene. "
                    + $"Registered: {List(match.Interactions.Select(op => op.Key))}.");
                Require(key == previous || keys.Add(key), Reason.DefinitionMismatch,
                    $"Item '{names[i]}' takes up the interaction key '{key}' again: only adjacent items can share one.");
            }
            previous = item.InteractionKey;
        }
        return match!;
    }

    static string List(IEnumerable<string> names) => string.Join(", ", names) is { Length: > 0 } text ? text : "none";

    static bool Name(string? name) => name is { Length: >= 1 and <= 64 } &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static void Input(TestInput input)
    {
        Require(input.HoldMs is >= 1 and <= 30000, Reason.ForbiddenOperation, "An input is held for 1 to 30000 ms.");
        Require(input.InteractionKey == null || TestSuite.Id(input.InteractionKey), Reason.ForbiddenOperation,
            "The interaction key of an input must be one that its item declares.");
        var (valid, form) = input.Kind switch
        {
            "key" => (Name(input.Control) && input.X == 0 && input.Y == 0,
                "A key's name takes 1 to 64 letters, digits, '-' or '_'."),
            "input" => (input.Control is { Length: <= 64 } && input.Control.Split('/') is { Length: <= 2 } parts &&
                    parts.All(Name) && input.X == 0 && input.Y == 0,
                "An action is named as Jump or Player/Jump, in up to 64 letters, digits, '-' or '_'."),
            "move" => (input.Control == "" && input.InteractionKey == null &&
                    input.X is >= -1000 and <= 1000 && input.Y is >= -1000 and <= 1000,
                "A move takes x and y from -1000 to 1000 and no interaction key."),
            "pointer" => (input.Control == "" && input.X is >= 0 and <= 65535 && input.Y is >= 0 and <= 65535,
                "A pointer takes x and y from 0 to 65535."),
            _ => (false, "An input's kind is key, input, move or pointer."),
        };
        Require(valid, Reason.ForbiddenOperation, form);
    }
}

public sealed record ApplyInput(Guid TrialId, int OperationId, long MinApplyFrame, TestInput Input);
public sealed record Applied(Guid TrialId, int OperationId, long AppliedFrame, long CompletedFrame);
public sealed record GateReleased(Guid TrialId, long GateReleaseFrame);
public sealed record ItemReport(string Id, string State, int? SampleId, int? OperationId);
public sealed record TerminalReport(string EndKind, string ReasonCode, ItemReport? Item);
public sealed record ItemEvidence(ItemReport Item, TestSample? Sample);
public sealed record EditorObservation(TestSample Sample, TestNavigation? Navigation);
public sealed record Observation(int SampleId, TestSample Sample, bool AwaitingOutcome, TestNavigation? Navigation = null);
public sealed record FailedPreparation(string ReasonCode);
public sealed record SampleDiscard(int SampleId);
public sealed record EmptyRequest;
public sealed record ChildMessage(int Version, string TrialId, int RequestId, int Seq, string Kind,
    int PermissionGeneration, JsonElement Payload)
{
    public T Body<T>() => TestJson.Read<T>(TestJson.Utf8.GetBytes(Payload.GetRawText()));

    public TestDescription? Preparation(out Reason failure)
    {
        if (Kind == "prepareFailed")
        {
            failure = Body<FailedPreparation>().ReasonCode switch
            {
                "compile_error" => Reason.CompileError,
                "describe_exception" => Reason.DescribeException,
                _ => throw new TestError(Reason.InvalidResult),
            };
            return null;
        }
        Require(Kind == "describe");
        failure = Reason.None;
        return Body<TestDescription>();
    }
}

public sealed class MessageOrder(Guid trial, int requestId)
{
    int _seq;
    int _generation;

    public ChildMessage Accept(ReadOnlySpan<byte> bytes, int generation)
    {
        Require(bytes.Length is > 0 and <= 65536 && requestId > 0 && generation >= _generation && generation <= 3);
        var message = TestJson.Read<ChildMessage>(bytes);
        Require(message.Version == 1 && message.TrialId == trial.ToString("D") && message.RequestId == requestId &&
            message.Seq > 0 && message.Seq == _seq + 1 && message.Payload.ValueKind == JsonValueKind.Object);
        var permission = message.PermissionGeneration;
        Require(permission == generation || generation == 2 && permission == 1 && _generation < 2 &&
            message.Kind == "terminal" && message.Body<TerminalReport>().EndKind == "fault");
        _generation = generation;
        _seq = message.Seq;
        return message;
    }
}
