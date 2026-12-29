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
        Require(ScenePath(description.StartMap) && match != null, Reason.InvalidScene);
        var definition = description.Definition;
        Require(!definition.UseNavigation || match!.ChecksTargets, Reason.DefinitionMismatch);
        var reads = definition.Reads;
        Require(reads.Length <= 64 && reads.All(Read) && reads.DistinctBy(r => r.Id).Count() == reads.Length &&
            reads.All(r => match!.Reads.Contains(r)), Reason.InvalidReadId);
        var names = test.Items.ToArray();
        Require(definition.Items.Length == names.Length, Reason.DefinitionMismatch);
        HashSet<string> keys = [];
        string? previous = null;
        for (int i = 0; i < names.Length; i++)
        {
            var item = definition.Items[i];
            string role = i == 0 ? "initial" : i == names.Length - 1 ? "expectation" : "precondition";
            Require(item != null && item.Id == names[i] && item.Role == role &&
                (item.Reads.Length > 0 || item.InteractionKey != null) &&
                item.Reads.All(index => index >= 0 && index < reads.Length) &&
                item.Reads.Distinct().Count() == item.Reads.Length, Reason.DefinitionMismatch);
            if (item!.InteractionKey is { } key)
                Require(i != 0 && (key == previous || keys.Add(key)) && match!.ChecksTargets &&
                    match.Interactions.Any(op => op.Key == key), Reason.DefinitionMismatch);
            previous = item.InteractionKey;
        }
        return match!;
    }

    public static void Input(TestInput input)
    {
        Require(input.HoldMs is >= 1 and <= 30000 && (input.InteractionKey == null || TestSuite.Id(input.InteractionKey)) &&
            input.Kind switch
            {
                "key" or "input" => input.Control is { Length: >= 1 and <= 64 } &&
                    input.Control.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') && input.X == 0 && input.Y == 0,
                "move" => input.Control == "" && input.InteractionKey == null &&
                    input.X is >= -1000 and <= 1000 && input.Y is >= -1000 and <= 1000,
                "pointer" => input.Control == "" && input.X is >= 0 and <= 65535 && input.Y is >= 0 and <= 65535,
                _ => false,
            }, Reason.ForbiddenOperation);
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
