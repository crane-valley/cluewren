using System.Text.Json;
using Cluewren.Kit;
using static Cluewren.Regression.TestError;

namespace Cluewren.Regression;

public enum TestPhase { Initial, Releasing, Playing, Closed }

public sealed class TrialJudge
{
    readonly Guid _id;
    readonly TestDefinition _definition;
    readonly SceneContract _scene;
    readonly Dictionary<string, Applied> _applied = [];
    readonly Dictionary<string, TestOutcome> _outcomes = [];
    List<ItemEvidence> _items = [];
    Observation? _pinned;
    ApplyInput? _applying;
    Applied? _last;
    long? _released;
    long _sampleFrame = -1;
    int _serial;

    public TrialJudge(Attempt attempt, TestDescription description, SceneContract[] scenes)
    {
        _id = attempt.Id;
        _definition = description.Definition;
        _scene = Definitions.Match(attempt.Test, description, scenes);
    }

    public TestPhase Phase { get; private set; } = TestPhase.Initial;
    public IReadOnlyList<ItemEvidence> Evidence => _items;
    public TrialResult Result { get; private set; } = new();
    public long NextFrame => checked(Math.Max(_sampleFrame, Math.Max(_released ?? -1, _last?.CompletedFrame ?? -1)) + 1);
    public bool Waiting => _applied.Count != _outcomes.Count;

    TestItem Current => _definition.Items[_items.Count];

    public void Release(GateReleased release)
    {
        Require(Phase == TestPhase.Releasing && release.TrialId == _id &&
            release.GateReleaseFrame >= _sampleFrame && release.GateReleaseFrame < long.MaxValue, Reason.GateError);
        _released = release.GateReleaseFrame;
        Phase = TestPhase.Playing;
    }

    public ApplyInput Begin(TestInput input)
    {
        Require(Phase == TestPhase.Playing && _pinned == null && _applying == null && !Waiting, Reason.ForbiddenOperation);
        Require(_scene.ChecksTargets, Reason.ForbiddenOperation,
            $"Item '{Current.Id}' offers an input, and its scene has no target checks: it can only be observed.");
        Definitions.Input(input);
        if (input.InteractionKey is { } key)
            Require(Current.InteractionKey == key && !_applied.ContainsKey(key), Reason.InvalidResult,
                $"An input for item '{Current.Id}' takes the interaction key {Current.InteractionKey ?? "none"}, and each key once.");
        return _applying = new(_id, checked((_last?.OperationId ?? 0) + 1), NextFrame, input);
    }

    public void Applied(Applied ack)
    {
        Require(Phase == TestPhase.Playing && _applying != null && ack.TrialId == _id && ack.OperationId == _applying.OperationId &&
            ack.AppliedFrame >= _applying.MinApplyFrame && ack.CompletedFrame >= ack.AppliedFrame &&
            ack.CompletedFrame < long.MaxValue);
        if (_applying!.Input.InteractionKey is { } key)
            _applied.Add(key, ack);
        _last = ack;
        _applying = null;
    }

    public void CanSample() =>
        Require(Phase is TestPhase.Initial or TestPhase.Playing && _pinned == null && _applying == null);

    public Observation Pin(TestSample sample, TestNavigation? navigation = null)
    {
        CanSample();
        Require(sample.TrialId == _id && sample.FrameNumber >= NextFrame && sample.FrameNumber < long.MaxValue &&
            sample.GateReleaseFrame == _released && sample.LastAppliedOperationId == _last?.OperationId &&
            sample.LastAppliedFrame == _last?.CompletedFrame && sample.Values.Count == _definition.Reads.Length);
        foreach (var read in _definition.Reads)
            Require(sample.Values.TryGetValue(read.Id, out var value) && (value.ValueKind == JsonValueKind.Null ||
                (read.Type == "bool" ? value.ValueKind is JsonValueKind.True or JsonValueKind.False :
                    value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _))));
        foreach (var (key, known) in _outcomes)
            Require(sample.Outcomes.GetValueOrDefault(key) == known);
        foreach (var (key, outcome) in sample.Outcomes)
        {
            Require(outcome != null && _applied.TryGetValue(key, out var op) && op.OperationId == outcome.OperationId &&
                outcome.ResponseFrame >= op.AppliedFrame && outcome.ResponseFrame <= sample.FrameNumber &&
                _scene.Interactions.Any(i => i.Key == key && i.Results.Contains(outcome.ResultCode)));
        }
        if (navigation != null)
        {
            Require(Phase == TestPhase.Playing && _definition.UseNavigation && _scene.ChecksTargets &&
                sample.Outcomes.Count == _applied.Count && TestSuite.Id(navigation.Context));
            if (navigation.Pose is { } pose)
                Require(double.IsFinite(pose.X) && double.IsFinite(pose.Y) && double.IsFinite(pose.Z) &&
                    double.IsFinite(pose.YawDegrees));
        }
        foreach (var (key, outcome) in sample.Outcomes)
            _outcomes[key] = outcome;
        _sampleFrame = sample.FrameNumber;
        var saved = sample with { Values = sample.Values.ToDictionary(p => p.Key, p => p.Value.Clone()),
            Outcomes = new(sample.Outcomes) };
        _pinned = new(checked(++_serial), saved, Waiting);
        return _pinned with { Sample = sample, Navigation = navigation };
    }

    public void Discard(int sampleId)
    {
        Require(Phase != TestPhase.Closed && _pinned?.SampleId == sampleId);
        _pinned = null;
    }

    public void Notify(string kind, ItemReport item)
    {
        Require(kind == "initialChecked" && Phase == TestPhase.Initial ||
            kind == "itemFinalized" && Phase == TestPhase.Playing && Current.Role == "precondition");
        Require(item.State == "met");
        Accept(item);
        if (kind == "initialChecked")
            Phase = TestPhase.Releasing;
    }

    void Accept(ItemReport item)
    {
        Require(Phase is TestPhase.Initial or TestPhase.Playing && _applying == null && !Waiting &&
            item.Id == Current.Id && item.State is "met" or "mismatch" or "unknown");
        var sample = _pinned?.Sample;
        Require(item.SampleId == _pinned?.SampleId && (sample != null || item.State == "unknown"));
        if (item.State != "unknown")
            Require(Current.Reads.All(i => sample!.Values[_definition.Reads[i].Id].ValueKind != JsonValueKind.Null));
        if (Current.InteractionKey is { } key)
        {
            if (_applied.TryGetValue(key, out var operation))
                Require(item.OperationId == operation.OperationId &&
                    (sample == null || sample.Outcomes.GetValueOrDefault(key)?.OperationId == operation.OperationId));
            else
                Require(item.OperationId == null && (item.State == "unknown" ||
                    item.State == "mismatch" && Current.Role == "precondition" && Current.Reads.Length > 0));
        }
        else
            Require(item.OperationId == null);
        _items.Add(new(item, sample));
        _pinned = null;
    }

    public void Terminal(TerminalReport terminal)
    {
        Require(Phase != TestPhase.Closed);
        if (terminal.EndKind == "fault")
        {
            Require(terminal.Item == null);
            Close(terminal.ReasonCode switch
            {
                "no_policy" => Reason.NoPolicy,
                "invalid_read_id" => Reason.InvalidReadId,
                "kit_exception" => Reason.KitException,
                "forbidden_operation" => Reason.ForbiddenOperation,
                _ => throw new TestError(Reason.InvalidResult),
            });
            return;
        }
        Require(terminal.Item != null && Phase != TestPhase.Releasing);
        var item = terminal.Item!;
        var reason = TerminalReason(Current.Role, item.State);
        Require(terminal.EndKind == reason.Code() && terminal.ReasonCode == terminal.EndKind);
        Accept(item);
        Close(reason);
    }

    internal static Reason TerminalReason(string role, string state) => (role, state) switch
    {
        ("initial", "mismatch" or "unknown") => Reason.InitialState,
        ("precondition", "mismatch") => Reason.Blocked,
        ("expectation", "met") => Reason.Satisfied,
        ("expectation", "mismatch") => Reason.Mismatch,
        (_, "unknown") => Reason.Unknown,
        _ => throw new TestError(Reason.InvalidResult),
    };

    // The child can be finishing one permitted request when the parent closes observation.
    // Validate it against the old state without committing new observations or issuing input.
    public void ValidateLate(ChildMessage message)
    {
        var shadow = (TrialJudge)MemberwiseClone();
        shadow._items = [.. _items];
        shadow.Result = new TrialResult();
        switch (message.Kind)
        {
            case "sample":
                message.Body<EmptyRequest>();
                shadow.CanSample();
                break;
            case "discard":
                shadow.Discard(message.Body<SampleDiscard>().SampleId);
                break;
            case "input":
                shadow.Begin(message.Body<TestInput>());
                break;
            case "initialChecked":
            case "itemFinalized":
                shadow.Notify(message.Kind, message.Body<ItemReport>());
                break;
            case "terminal":
                shadow.Terminal(message.Body<TerminalReport>());
                if (shadow.Result.Verdict == Verdict.Error)
                    Result.Record(shadow.Result.Primary);
                break;
            default:
                throw new TestError(Reason.InvalidResult);
        }
    }

    public void Close(Reason reason)
    {
        Require(Phase != TestPhase.Closed && reason != Reason.None);
        Result.Record(reason);
        Phase = TestPhase.Closed;
    }
}
