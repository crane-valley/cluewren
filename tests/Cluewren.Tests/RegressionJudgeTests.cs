using System.Text.Json;
using Cluewren.Kit;
using Cluewren.Regression;

namespace Cluewren.Tests;

public sealed class RegressionJudgeTests
{
    internal static readonly Attempt Trial = new(
        new("chest-exit", 45, "ready", ["open", "reward", "interacted"], "reached"), 1, Guid.NewGuid());
    internal static readonly TestDescription Description = new("Assets/Tests/Chest.unity",
        new([TestRead.Bool("state"), TestRead.Int("count")],
        [
            TestItem.Initial("ready", 0, 1),
            TestItem.Given("open", "chest", 0),
            TestItem.Given("reward", "chest", 1),
            TestItem.Given("interacted", "exit"),
            TestItem.Expect("reached", "exit", 0),
        ]));
    internal static readonly SceneContract Scene = new(Description.StartMap, Guid.NewGuid().ToString("N"),
        Description.Definition.Reads,
        [new("chest", "box", "use", ["opened"]), new("exit", "door", "use", ["locked", "passed"])], true);

    readonly TrialJudge _judge = new(Trial, Description, [Scene]);

    static TestSample Sample(long frame = 2, long? release = null, int? op = null, long? applied = null) =>
        new(Trial.Id, frame, release, op, applied,
            new() { ["state"] = JsonSerializer.SerializeToElement(true), ["count"] = JsonSerializer.SerializeToElement(1) },
            []);

    void Initial()
    {
        _judge.Pin(Sample());
        _judge.Notify("initialChecked", new("ready", "met", 1, null));
    }

    void Play()
    {
        Initial();
        _judge.Release(new(Trial.Id, 3));
    }

    TestSample Chest()
    {
        Play();
        var op = _judge.Begin(TestInput.Key("e", "chest"));
        Assert.Equal(4, op.MinApplyFrame);
        Assert.ThrowsExactly<TestError>(() => _judge.Pin(Sample(5, 3)));
        _judge.Applied(new(Trial.Id, 1, 4, 6));
        var observed = Sample(7, 3, 1, 6);
        observed.Outcomes.Add("chest", new(1, 4, "opened"));
        return observed;
    }

    [Test]
    [Arguments("passed", "met", "satisfied", Verdict.Passed)]
    [Arguments("locked", "mismatch", "mismatch", Verdict.Failed)]
    public void A_final_answer_needs_a_later_sample_and_the_right_operation(
        string response, string state, string end, Verdict verdict)
    {
        var sample = Chest();
        _judge.Pin(sample);
        _judge.Notify("itemFinalized", new("open", "met", 2, 1));
        Assert.ThrowsExactly<TestError>(() => _judge.Begin(TestInput.Key("e", "exit")));
        Assert.ThrowsExactly<TestError>(() => _judge.Pin(sample));
        _judge.Pin(sample with { FrameNumber = 8 });
        _judge.Notify("itemFinalized", new("reward", "met", 3, 1));
        var door = _judge.Begin(TestInput.Key("e", "exit"));
        Assert.Equal(9, door.MinApplyFrame);
        _judge.Applied(new(Trial.Id, 2, 9, 9));
        var next = Sample(10, 3, 2, 9);
        next.Outcomes.Add("chest", sample.Outcomes["chest"]);
        next.Outcomes.Add("exit", new(1, 5, "locked"));
        Assert.ThrowsExactly<TestError>(() => _judge.Pin(next));
        next.Outcomes["exit"] = new(2, 9, response);
        _judge.Pin(next);
        _judge.Notify("itemFinalized", new("interacted", "met", 4, 2));
        _judge.Pin(next with { FrameNumber = 11 });
        Assert.ThrowsExactly<TestError>(() => _judge.Terminal(new(end, end, new("reached", state, 5, 1))));
        _judge.Terminal(new(end, end, new("reached", state, 5, 2)));
        Assert.Equal(verdict, _judge.Result.Verdict);
        Assert.Equal(5, _judge.Evidence.Count);
        Assert.ThrowsExactly<TestError>(() => _judge.Terminal(new(end, end, new("reached", state, 5, 2))));
        _judge.Result.Record(Reason.ConnectionError);
        Assert.True(_judge.Result.Stop);
        Assert.Equal(Verdict.Error, _judge.Result.Verdict);
    }

    [Test]
    public void The_gate_cannot_be_bypassed_and_a_missing_outcome_is_not_a_failure()
    {
        Assert.ThrowsExactly<TestError>(() => _judge.Begin(TestInput.Key("e", "chest")));
        Initial();
        Assert.ThrowsExactly<TestError>(() => _judge.Pin(Sample(3)));
        Assert.ThrowsExactly<TestError>(() => _judge.Begin(TestInput.Move(1, 0, 50)));
        Assert.ThrowsExactly<TestError>(() => _judge.Release(new(Guid.NewGuid(), 3)));
        _judge.Release(new(Trial.Id, 3));
        _judge.Begin(TestInput.Key("e", "chest"));
        Assert.ThrowsExactly<TestError>(() => _judge.Applied(new(Trial.Id, 1, 3, 4)));
        _judge.Applied(new(Trial.Id, 1, 4, 4));
        Assert.True(_judge.Pin(Sample(5, 3, 1, 4)).AwaitingOutcome);
        Assert.ThrowsExactly<TestError>(() => _judge.Notify("itemFinalized", new("open", "met", 2, 1)));
        _judge.Discard(2);
        Assert.ThrowsExactly<TestError>(() => _judge.Begin(TestInput.Move(1, 0, 50)));
        _judge.Close(Reason.ScenarioTimeout);
        Assert.Equal(Verdict.Inconclusive, _judge.Result.Verdict);
    }

    [Test]
    public void Navigation_needs_opt_in_a_released_gate_and_no_outstanding_interaction()
    {
        var hint = new TestNavigation("corridor", new(1, 2, 3, 90));
        Play();
        Assert.ThrowsExactly<TestError>(() => _judge.Pin(Sample(4, 3), hint));
        var description = Description with { Definition = Description.Definition with { UseNavigation = true } };
        var judge = new TrialJudge(Trial, description, [Scene]);
        Assert.ThrowsExactly<TestError>(() => judge.Pin(Sample(), hint));
        judge.Pin(Sample());
        judge.Notify("initialChecked", new("ready", "met", 1, null));
        judge.Release(new(Trial.Id, 3));
        Assert.ThrowsExactly<TestError>(() => judge.Pin(Sample(4, 3), hint with { Context = "../room" }));
        Assert.ThrowsExactly<TestError>(() => judge.Pin(Sample(4, 3), hint with { Pose = new(1, 2, double.NaN, 90) }));
        var observed = judge.Pin(Sample(4, 3), hint);
        Assert.Equal(hint, observed.Navigation);
        judge.Discard(observed.SampleId);
        judge.Begin(TestInput.Key("e", "chest"));
        judge.Applied(new(Trial.Id, 1, 5, 6));
        Assert.ThrowsExactly<TestError>(() => judge.Pin(Sample(7, 3, 1, 6), hint));
        Assert.True(judge.Pin(Sample(7, 3, 1, 6)).AwaitingOutcome);
    }

    [Test]
    public void A_pinned_sample_cannot_change_beneath_the_judge()
    {
        var sample = Sample();
        _judge.Pin(sample);
        sample.Values.Clear();
        _judge.Notify("initialChecked", new("ready", "met", 1, null));
        Assert.Equal(2, Assert.Single(_judge.Evidence).Sample!.Values.Count);
    }

    [Test]
    public void An_unavailable_value_cannot_prove_success_or_failure()
    {
        var sample = Sample();
        sample.Values["state"] = JsonSerializer.SerializeToElement<object?>(null);
        _judge.Pin(sample);
        Assert.ThrowsExactly<TestError>(() => _judge.Notify("initialChecked", new("ready", "met", 1, null)));
        Assert.ThrowsExactly<TestError>(() => _judge.Terminal(new("initial_state", "initial_state", new("ready", "mismatch", 1, null))));
        _judge.Terminal(new("initial_state", "initial_state", new("ready", "unknown", 1, null)));
        Assert.Equal(Reason.InitialState, _judge.Result.Primary);
    }

    [Test]
    public void A_value_alone_may_block_a_precondition_but_cannot_confirm_an_interaction()
    {
        Play();
        _judge.Begin(TestInput.Move(0, 500, 6000));
        _judge.Applied(new(Trial.Id, 1, 4, 10));
        _judge.Pin(Sample(11, 3, 1, 10));
        Assert.ThrowsExactly<TestError>(() => _judge.Notify("itemFinalized", new("open", "met", 2, null)));
        _judge.Terminal(new("blocked", "blocked", new("open", "mismatch", 2, null)));
        Assert.Equal(Reason.Blocked, _judge.Result.Primary);
        Assert.Equal(2, _judge.Evidence.Count);
    }

    [Test]
    [Arguments("Assets/../folder.unity")]
    [Arguments("Assets/Chest.unity:other")]
    [Arguments("assets/Chest.unity")]
    [Arguments("Assets/a//Chest.unity")]
    [Arguments("Assets/TESTS~1/Chest.unity")]
    [Arguments("C:/project/Assets/Chest.unity")]
    [Arguments("Assets/Levels./Chest.unity")]
    public void Scene_names_are_not_resolved_through_aliases(string path) => Assert.False(Definitions.ScenePath(path));

    [Test]
    public void Registration_has_to_match_the_game_and_the_manifest()
    {
        var d = Description.Definition;
        Assert.ThrowsExactly<TestError>(() => new TrialJudge(Trial, Description, [Scene with { ChecksTargets = false }]));
        Assert.ThrowsExactly<TestError>(() => new TrialJudge(Trial, Description, [Scene with { Reads = [TestRead.Int("state")] }]));
        Assert.ThrowsExactly<TestError>(() => new TrialJudge(Trial, Description, [Scene, Scene]));
        Assert.ThrowsExactly<TestError>(() => new TrialJudge(Trial, Description with
        {
            Definition = d with { Items = [.. d.Items.Take(4), TestItem.Expect("reached", "chest", 0)] }
        }, [Scene]));
        Assert.ThrowsExactly<TestError>(() => Definitions.Input(new("rc", "edit", null, 0, 0, 10)));
        Assert.ThrowsExactly<TestError>(() => Definitions.Input(TestInput.Key("e", "exit", 30001)));
    }

    [Test]
    [Arguments("describe", "{}")]
    [Arguments("prepareFailed", "{}")]
    [Arguments("prepareFailed", "{\"reasonCode\":\"bogus\"}")]
    [Arguments("terminal", "{}")]
    public void A_late_preparation_envelope_still_needs_a_valid_body(string kind, string payload)
    {
        var message = new ChildMessage(1, Trial.Id.ToString("D"), 1, 1, kind, 0, JsonSerializer.Deserialize<JsonElement>(payload));
        Assert.Equal(Reason.InvalidResult, Assert.ThrowsExactly<TestError>(() => message.Preparation(out _)).Reason);
    }

    [Test]
    public void All_message_kinds_share_a_single_sequence()
    {
        var order = new MessageOrder(Trial.Id, 7);
        byte[] Frame(int seq = 1, int permission = 0, Guid? id = null) =>
            JsonSerializer.SerializeToUtf8Bytes(new ChildMessage(1, (id ?? Trial.Id).ToString("D"), 7,
                seq, "describe", permission, JsonSerializer.SerializeToElement(new { })), TestJson.Format);
        Assert.ThrowsExactly<TestError>(() => order.Accept(Frame(2), 0));
        Assert.ThrowsExactly<TestError>(() => order.Accept(Frame(id: Guid.NewGuid()), 0));
        Assert.ThrowsExactly<TestError>(() => order.Accept(Frame(1, 2), 0));
        Assert.ThrowsExactly<TestError>(() => order.Accept(new byte[65537], 0));
        order.Accept(Frame(), 0);
        Assert.ThrowsExactly<TestError>(() => order.Accept(Frame(), 0));
        order.Accept(Frame(2, 1), 1);
    }
}
