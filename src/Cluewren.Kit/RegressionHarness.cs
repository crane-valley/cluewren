using System.Text.Json;

namespace Cluewren.Kit;

public sealed record TestRead(string Id, string Type)
{
    public static TestRead Bool(string id) => new(id, "bool");
    public static TestRead Int(string id) => new(id, "int");
}

public sealed record TestItem(string Id, string Role, int[] Reads, string? InteractionKey = null)
{
    public static TestItem Initial(string id, params int[] reads) => new(id, "initial", reads);
    public static TestItem Given(string id, string? key, params int[] reads) => new(id, "precondition", reads, key);
    public static TestItem Expect(string id, string? key, params int[] reads) => new(id, "expectation", reads, key);
}

public sealed record TestDefinition(TestRead[] Reads, TestItem[] Items, bool UseNavigation = false);
public sealed record TestDescription(string StartMap, TestDefinition Definition);

public sealed record TestInput(string Kind, string Control, string? InteractionKey, int X, int Y, int HoldMs)
{
    public static TestInput Key(string key, string? interactionKey = null, int holdMs = 50) =>
        new("key", key, interactionKey, 0, 0, holdMs);

    public static TestInput Action(string name, string? interactionKey = null, int holdMs = 50) =>
        new("input", name, interactionKey, 0, 0, holdMs);

    // Axis values are thousandths. Pointer coordinates are pixels from the bottom left.
    public static TestInput Move(int x, int y, int holdMs) => new("move", "", null, x, y, holdMs);
    public static TestInput Pointer(int x, int y, string? interactionKey = null) =>
        new("pointer", "", interactionKey, x, y, 50);
}

public enum CheckState { Pending, Met, Mismatch, Unknown }

public sealed record TestOutcome(int OperationId, long ResponseFrame, string ResultCode);

public sealed record TestPose(double X, double Y, double Z, double YawDegrees);
public sealed record TestNavigation(string Context, TestPose? Pose);

public sealed record TestSample(Guid TrialId, long FrameNumber, long? GateReleaseFrame,
    int? LastAppliedOperationId, long? LastAppliedFrame,
    Dictionary<string, JsonElement> Values, Dictionary<string, TestOutcome> Outcomes)
{
    public bool? Bool(string id) => Values[id].ValueKind == JsonValueKind.Null ? null : Values[id].GetBoolean();
    public int? Int(string id) => Values[id].ValueKind == JsonValueKind.Null ? null : Values[id].GetInt32();
    public string? Outcome(string key) => Outcomes.GetValueOrDefault(key)?.ResultCode;
}

// A test has no Game link. The parent accepts one typed input at a time and owns every observation.
public abstract class RegressionHarness : Harness
{
    public abstract TestDefinition Describe();
    public abstract CheckState Check(string item, TestSample sample);
    public virtual IReadOnlyList<TestInput> Options(string item, TestSample sample) => [];
    public virtual IReadOnlyList<TestInput> Options(string item, TestSample sample, TestNavigation? navigation) =>
        Options(item, sample);
    public virtual void Teardown() { }
}
