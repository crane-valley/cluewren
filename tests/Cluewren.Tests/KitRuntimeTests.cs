using System.Diagnostics;
using System.Text.Json;
using Cluewren.Kit;
using Cluewren.Tests.Sim;

namespace Cluewren.Tests;

public abstract class TempTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "playtest-tests", Guid.NewGuid().ToString("N"));

    protected string Tmp(string name) => Path.Combine(_dir, name);

    protected static List<JsonElement> Events(string path) => Cluewren.Kit.Trace.Read(path);

    protected static IEnumerable<JsonElement> OfKind(string path, string kind) =>
        Events(path).Where(e => e.GetProperty("kind").GetString() == kind);

    protected static Game Looking(IGameLink link, IClock? clock = null) =>
        new(link, clock) { Look = new LookScale { X = 0.1, Y = 0.1 } };

    public static Executor Ticks(int n) => async (game, _) =>
    {
        for (var i = 0; i < n; i++)
            await game.Tick();
        return null!;
    };

    public static async Task<Result> Drive(Game game, Func<CancellationToken, Task<Result>> controller, double seconds = 20)
    {
        var t0 = game.Clock.Monotonic();
        var stepper = new Stepper(game, controller);
        while (game.Clock.Monotonic() - t0 < seconds)
        {
            game.Renew();
            await stepper.Step();
            if (stepper.Done)
                return await stepper.Task!;
            await game.Clock.Delay(1.0 / 30);
        }
        await stepper.Stop();
        throw new AssertionFailedException("the controller didn't finish");
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try
        {
            if (Directory.Exists(_dir))
                Directory.Delete(_dir, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}

// time.sleep is good to a millisecond on Windows; Task.Delay rounds up to the 15.6 ms timer tick, which makes Control.Run's
// 15 Hz about 13 Hz.
public sealed class PreciseClock : IClock
{
    public static readonly PreciseClock Instance = new();

    public double Monotonic() => RealClock.Instance.Monotonic();

    public async ValueTask Delay(double seconds, CancellationToken ct = default)
    {
        var end = Monotonic() + seconds;
        if (seconds > 0.02)
            await Task.Delay(TimeSpan.FromSeconds(seconds - 0.02), ct);
        while (Monotonic() < end)
        {
            ct.ThrowIfCancellationRequested();
            Thread.Yield();
        }
    }

    public ITicker Ticker(double seconds) => new PreciseTicker(this, seconds);

    sealed class PreciseTicker(PreciseClock clock, double seconds) : ITicker
    {
        double _next = clock.Monotonic() + seconds;

        public async ValueTask Wait(CancellationToken ct = default)
        {
            var now = clock.Monotonic();
            await clock.Delay(Math.Max(0, _next - now), ct);
            _next = Math.Max(_next, now) + seconds;
        }

        public void Dispose()
        {
        }
    }
}

public sealed record Input(string? Key, string? Mode, double? Seconds);

public class FakeLink : SimLink
{
    public const string HeroPath = "Main:/Level/Hero_C_0";
    public const string CratePath = "Main:/Level/Crate_C_0";

    protected readonly Lock Gate = new();
    long _wall = Stopwatch.GetTimestamp();
    double _clockAt;

    public FakeLink() => GameTime = 0;

    public Vec Pos { get; set; } = new(0, 0, 100);

    public double Yaw { get; set; }

    public double Pitch { get; set; }

    public HashSet<string> Held { get; } = [];

    public Vec Crate { get; set; } = new(800, 600, 100);

    public bool Opened { get; set; }

    public bool Paused { get; set; }

    public List<Input> Inputs { get; } = [];

    // The game's time, when this is the kit's clock too: the game then moves only as far as the kit's ticks take it,
    // however slow the machine, where the wall clock lets a loaded one move it further between two reads.
    public VirtualClock? Clock { get; set; }

    protected double Elapse()
    {
        if (Clock is { } clock)
        {
            var passed = clock.T - _clockAt;
            _clockAt = clock.T;
            return passed;
        }
        var now = Stopwatch.GetTimestamp();
        var dt = Stopwatch.GetElapsedTime(_wall, now).TotalSeconds;
        _wall = now;
        return dt;
    }

    protected void Pass(double dt) => GameTime = (GameTime ?? 0) + dt;

    protected virtual void Advance()
    {
        var dt = Elapse();
        if (Paused)
            return;
        Pass(dt);
        if (Held.Contains("W"))
            Pos += Geom.Forward(Yaw) * (400 * dt);
    }

    protected virtual Vec ActorAt(string obj) => obj.Contains("Crate") ? Crate : Pos;

    protected virtual Vec ExtentOf(string obj) => new(50, 50, 50);

    protected virtual Vec EyeOf() => Pos + new Vec(0, 0, 60);

    protected virtual Vec VelocityOf() => new();

    protected static Dictionary<string, object?> D(params (string Key, object? Value)[] items)
    {
        var fields = new Dictionary<string, object?>();
        foreach (var (key, value) in items)
            fields[key] = value;
        return fields;
    }

    protected sealed override object? Answer(string op, JsonElement args)
    {
        lock (Gate)
        {
            Advance();
            return Read(op, args);
        }
    }

    protected virtual object? Read(string op, JsonElement args)
    {
        switch (op)
        {
            case "context":
                return D(("world", "Main:/"), ("character", HeroPath), ("controller", ""), ("camera_manager", ""),
                    ("game_time", GameTime));
            case "pause":
                Paused = !args.TryGetProperty("paused", out var paused) || paused.GetBoolean();
                return D(("paused", Paused));
            case "session":
                (Pos, Yaw, Opened) = (new Vec(0, 0, 100), 0.0, false);
                Held.Clear();
                return D(("running", true));
            case "key":
                return Key(args);
            case "view":
                return D(("body", D(("sonar", D(("ways", new List<object>()))))));
            case "pose":
                return D(("at", Pos.Ue()), ("eye", EyeOf().Ue()), ("yaw", Geom.Wrap(Yaw)), ("pitch", Pitch),
                    ("velocity", VelocityOf().Ue()));
            case "find":
                return Find(args);
            case "transforms":
                var found = new Dictionary<string, object?>();
                foreach (var item in args.GetProperty("objects").EnumerateArray())
                {
                    var obj = item.GetString()!;
                    found[obj] = D(("location", ActorAt(obj).Ue()), ("rotation", new Vec().Ue()), ("velocity", new Vec().Ue()),
                        ("center", ActorAt(obj).Ue()), ("extent", ExtentOf(obj).Ue()));
                }
                return D(("objects", found));
            case "rc":
                return Rc(args);
            default:
                return D();
        }
    }

    object? Key(JsonElement args)
    {
        var (mode, key) = (Str(args, "mode"), Str(args, "key"));
        Inputs.Add(new Input(key, mode, args.TryGetProperty("seconds", out var s) ? s.GetDouble() : null));
        if (mode == "release_all")
            Held.Clear();
        else if (mode == "hold")
            Held.Add(key!);
        else if (mode == "release")
            Held.Remove(key!);
        else if (key == "MouseX")
            Yaw = Mod(Yaw + 0.1 * Num(args, "value"), 360);
        else if (key == "MouseY")
            Pitch = Math.Max(-89, Math.Min(89, Pitch + 0.1 * Num(args, "value")));
        else if (key == "E" && Pos.Dist2d(Crate) < 150)
            Opened = true;
        return D();
    }

    protected static double Mod(double value, double by) => value - by * Math.Floor(value / by);

    object? Find(JsonElement args)
    {
        var cls = Str(args, "class");
        if (cls is null)
            return D(("objects", new List<string> { CratePath, HeroPath }));
        return D(("objects", cls.Contains("Crate") ? new List<string> { CratePath } : []));
    }

    object? Rc(JsonElement args)
    {
        var body = args.GetProperty("body");
        var (obj, fn, verb) = (Str(body, "objectPath") ?? "", Str(body, "functionName"), Str(args, "verb"));
        if (verb == "describe")
        {
            if (obj.Contains("Crate") || obj.Contains("Hero"))
                return D(("Name", obj), ("Class", "x"));
            throw new GameException(400, $"Object {obj} does not exist");
        }
        if (verb == "property")
        {
            if (obj.EndsWith("Crate_C_0") && Str(body, "propertyName") == "bOpened")
                return D(("bOpened", Opened));
            if ((obj.Contains("Crate") || obj.Contains("Hero")) && Str(body, "propertyName") == "activeInHierarchy")
                return D(("activeInHierarchy", true));
            throw new GameException(400, "no property");
        }
        throw new GameException(400, $"no function {fn}");
    }
}

public sealed class PickingJev(string likes) : IDecider
{
    int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public static Decision Answer(DecisionRequest request, string likes)
    {
        var names = request.Options.Select(o => o.Name).ToList();
        var best = names.Contains(likes) ? likes : names[0];
        var probabilities = names.ToDictionary(n => n, n => n == best ? 0.8 : 0.2 / Math.Max(1, names.Count - 1));
        return new Decision(probabilities, 0, 0, 0);
    }

    public Task<Decision> DecideAsync(DecisionRequest request, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        return Task.FromResult(Answer(request, likes));
    }
}

public class CrateHarness : Harness
{
    public string Crate { get; set; } = "";

    public CrateHarness()
    {
        Goal = "Open the crate";
        Tempo = 2.0;
        TickHz = 30.0;
    }

    public override async Task Setup(Game game) => Crate = (await game.Actors("Crate"))[0];

    public override async Task<Obs> Observe(Game game)
    {
        var (pose, opened) = await game.Batch(() => game.Pose(), () => game.Get(Crate, "bOpened"));
        return new Obs
        {
            ["_pose"] = pose.Value, ["opened"] = opened.Value.Truthy,
            ["crate"] = Geom.Where(pose.Value, await game.Loc(Crate)),
        };
    }

    public override List<Option> Options(Obs obs) =>
    [
        new("open_crate", "Walk to the crate and open it", (g, _) => Control.GoAndPress(g, Crate, "E", within: 120))
        {
            Facts = new() { ["crate"] = obs["crate"] }, Effect = (_, b) => b.Bool("opened"),
        },
        new("wait", "Stand still", TempTests.Ticks(5)),
    ];

    public override Status Status(Obs obs) =>
        obs.Bool("opened") ? new Status("done", "opened", new() { ["opened"] = true }) : new Status();
}

public sealed class LidHarness : Harness
{
    public bool Started { get; set; }

    public bool Lid { get; set; }

    public LidHarness()
    {
        Goal = "Open the lid";
        Tempo = 5.0;
        TickHz = 30.0;
    }

    public override Task Setup(Game game)
    {
        (Started, Lid) = (false, false);
        return Task.CompletedTask;
    }

    public override Task<Obs> Observe(Game game) => Task.FromResult(new Obs { ["opened"] = Lid });

    async Task<Result> OpenLid(Game game, Obs obs)
    {
        Started = true;
        for (var i = 0; i < 10; i++)
            await game.Tick();
        Lid = true;
        return new Result(true, "lid open");
    }

    public override List<Option> Options(Obs obs)
    {
        List<Option> opts = [new("wait", "Stand still", TempTests.Ticks(3))];
        if (!Started)
            opts.Insert(0, new Option("open_lid", "Open the lid", OpenLid));
        return opts;
    }

    public override Status Status(Obs obs) => obs.Bool("opened") ? new Status("done", "opened") : new Status();
}

public sealed class TurningHarness : Harness
{
    double _t0;

    public TurningHarness()
    {
        Goal = "Look around";
        Tempo = 0.0;
        TickHz = 60.0;
    }

    public override Task Setup(Game game)
    {
        _t0 = game.T;
        return Task.CompletedTask;
    }

    public override async Task<Obs> Observe(Game game)
    {
        await game.Pose();
        return new Obs { ["t"] = game.T - _t0 };
    }

    static async Task<Result> Spin(Game game, Obs obs)
    {
        while (true)
        {
            await game.Turn(15, 0);
            await game.Tick();
        }
    }

    public override List<Option> Options(Obs obs) => [new("look_around", "Turn round", Spin) { MaxSeconds = 60 }];

    public override Status Status(Obs obs) => obs.Num("t") > 5.0 ? new Status("done", "looked") : new Status();
}

public sealed class SlowFrameLink : FakeLink
{
    public const double Frame = 0.06;

    public override async ValueTask<GameAnswer> RequestAsync(string op, Action<Utf8JsonWriter>? args = null,
        TimeSpan? timeout = null, CancellationToken ct = default)
    {
        if (op != "key" && Clock is { } clock)
            clock.T += Frame;
        else if (op != "key")
            await Task.Delay(TimeSpan.FromSeconds(Frame), ct);
        return await base.RequestAsync(op, args, timeout, ct);
    }

    protected override Vec VelocityOf() => Held.Contains("W") ? Geom.Forward(Yaw) * 400 : new Vec();
}

public sealed class RampLink(bool ways = true, bool hidden = false) : FakeLink
{
    static readonly Vec Foot = new(600, -400), Top = new(600, 200, 300);

    bool _climbing;

    public List<Vec> Path { get; } = [];

    protected override void Advance()
    {
        base.Advance();
        _climbing |= ways && Pos.Dist2d(Foot) < 130;
        if (_climbing && Pos.Dist2d(Top) < 130)
            Pos = new Vec(Pos.X, Pos.Y, 400);
    }

    protected override object? Read(string op, JsonElement args)
    {
        if (op == "view" && Flag(args, "ways_up"))
        {
            var body = D(("sonar", D(("ways", new List<object>()))));
            if (ways)
                body["ways_up"] = hidden && Math.Abs(Geom.Bearing(Pos, Yaw, Foot)) > 45 ? [] : new List<object>
                {
                    D(("foot", Foot.Ue()), ("top", Top.Ue()), ("rises_by", 300)),
                };
            return D(("body", body));
        }
        var answer = base.Read(op, args);
        if (op == "pose")
            Path.Add(Pos);
        return answer;
    }
}

public sealed class BoomLink : FakeLink
{
    public double Speed { get; private set; }

    protected override void Advance()
    {
        var dt = Elapse();
        if (Paused)
            return;
        Pass(dt);
        Speed = Held.Contains("W") ? 400.0 : Math.Max(0.0, Speed - 1500.0 * dt);
        Pos += Geom.Forward(Yaw) * (Speed * dt);
    }

    protected override Vec EyeOf() => Pos + new Vec(0, 0, 60) - Geom.Forward(Yaw, Pitch) * 300;

    protected override Vec VelocityOf() => Geom.Forward(Yaw) * Speed;

    protected override Vec ExtentOf(string obj) => obj.Contains("Crate") ? new Vec(12, 12, 8) : base.ExtentOf(obj);
}

[NotInParallel, Category("runtime")]
public class KitRuntimeTests : TempTests
{
    readonly FakeLink _link;
    readonly Game _game;

    public KitRuntimeTests()
    {
        _link = new FakeLink();
        _game = Looking(_link);
    }

    [Test]
    public async Task Walk_to_reaches_target()
    {
        var watch = Stopwatch.StartNew();
        var res = await Drive(_game, ct => Control.WalkTo(_game, new Vec(500, -400, 100), within: 60, timeout: 8, ct: ct));
        Assert.True(res.Ok, res.ToString());
        Assert.True(_link.Pos.Dist2d(new Vec(500, -400)) < 80);
        Assert.DoesNotContain("W", _link.Held);
        Assert.True(watch.Elapsed.TotalSeconds < 6);
    }

    [Test]
    public async Task Runtime_plays_harness_to_done()
    {
        var jev = new PickingJev("open_crate");
        var path = Tmp("t.jsonl");
        var res = await new Runtime(_game, new CrateHarness(), path, jev, 20).Run();
        Assert.Equal("done", res.Status!.State);
        Assert.True(res.Options["open_crate"].Get("started") >= 1);
        Assert.True(jev.Calls >= 1);
        var text = Runtime.Summarize(path);
        Assert.Contains("open_crate", text);
        Assert.Contains("status=done", text);
    }

    sealed class Broken : CrateHarness
    {
        public override Task<Obs> Observe(Game game) => throw new KeyNotFoundException("nope");
    }

    [Test]
    public async Task Runtime_reports_harness_errors()
    {
        var path = Tmp("t.jsonl");
        var res = await new Runtime(_game, new Broken(), path, new PickingJev("x"), 5).Run();
        Assert.Contains("observe kept failing", res.Reason);
        Assert.Contains("KeyNotFoundException", Runtime.Summarize(path));
    }

    [Test]
    public async Task Switch_needs_margin()
    {
        var h = new CrateHarness();
        await h.Setup(_game);
        var rt = new Runtime(_game, h, Tmp("t.jsonl"), maxSeconds: 5);
        var obs = new Obs { ["_pose"] = await _game.Pose(), ["opened"] = false, ["crate"] = new Dictionary<string, object?>() };
        var opts = h.Options(obs);
        rt.Start(opts[0], obs, 0.5);
        Assert.Equal("open_crate", rt.RunningOption);
        await rt.Apply(new Dictionary<string, double> { ["open_crate"] = 0.45, ["wait"] = 0.55 }, [], 0.1, opts, obs, 0.0);
        Assert.Equal("open_crate", rt.RunningOption);
        await rt.Apply(new Dictionary<string, double> { ["open_crate"] = 0.2, ["wait"] = 0.8 }, [], 0.1, opts, obs, 0.0);
        Assert.Equal("wait", rt.RunningOption);
    }

    [Test]
    public async Task Direct_changes_are_kept_with_the_objects_name_and_a_refused_call_is_none()
    {
        const string crate = "Main:/Map/Crate_C_0";
        await _game.Set(crate, "bOpened", true, "start open");
        await Assert.ThrowsExactlyAsync<GameException>(async () => await _game.Call(crate, "K2_DestroyActor"));
        Assert.Equal(
            [("Crate_C_0", "bOpened")],
            _game.Writes.Select(w => ((string)w["name"]!, (string)(w.GetValueOrDefault("property") ?? w["call"])!)));
    }

    sealed class Reporting(FakeLink link) : CrateHarness
    {
        public override async Task Setup(Game game)
        {
            await base.Setup(game);
            link.Raise(new Dictionary<string, object?>
            {
                ["kind"] = "finding", ["t"] = 1.0,
                ["finding"] = new Dictionary<string, object?> { ["detector"] = "hud_fraction", ["summary"] = "HUD shows 6/5" },
            });
            link.Raise(new Dictionary<string, object?>
            {
                ["kind"] = "log", ["t"] = 1.2, ["verbosity"] = "Error", ["category"] = "LogScript", ["message"] = "Accessed None",
            });
        }
    }

    [Test]
    public async Task Findings_reach_the_trace()
    {
        var path = Tmp("t.jsonl");
        await new Runtime(_game, new Reporting(_link), path, new PickingJev("open_crate"), 20).Run();
        var text = Runtime.Summarize(path);
        Assert.Contains("HUD shows 6/5", text);
        Assert.Contains("Accessed None", text);
        Assert.Equal(0, _link.Listeners);
        Assert.DoesNotContainSubstring("no errors logged", Runtime.Summarize(path, errorLog: true));
    }

    [Test]
    public async Task What_the_game_reports_before_the_episode_reaches_the_trace_once_and_without_its_time()
    {
        static Dictionary<string, object?> Logged(string message, double t) => new()
        {
            ["kind"] = "log", ["t"] = t, ["verbosity"] = "Error", ["category"] = "LogScript", ["message"] = message,
        };
        var path = Tmp("t.jsonl");
        var before = new HeldEvents(_link);
        _link.Raise(Logged("No save game", 300));
        await new Runtime(_game, new Reporting(_link), path, new PickingJev("open_crate"), 20, before: before).Run();
        _link.Raise(Logged("After the end", 30));
        var text = Runtime.Summarize(path, errorLog: true);
        Assert.Contains("x1 while the level started over game_log: [Error] LogScript: No save game", text);
        Assert.Contains("x1 t=0.0 finding: HUD shows 6/5", text);
        Assert.DoesNotContainSubstring("After the end", text);
        Assert.DoesNotContainSubstring("no errors logged", text);
        Assert.Equal(0, _link.Listeners);
    }

    [Test]
    public async Task Summary_says_when_no_errors_were_logged()
    {
        var path = Tmp("t.jsonl");
        await new Runtime(_game, new CrateHarness(), path, new PickingJev("open_crate"), 20).Run();
        Assert.Contains("no errors logged during this episode", Runtime.Summarize(path, errorLog: true));
        Assert.DoesNotContainSubstring("error log", Runtime.Summarize(path));
    }

    sealed class SeeingLink : FakeLink
    {
        protected override object? Read(string op, JsonElement args) => op == "view"
            ? D(("visible", new List<object> { D(("name", "Crate_C_0"), ("distance", 500), ("screen_x", 0.1), ("screen_y", 0.0)) }))
            : base.Read(op, args);
    }

    [Test]
    public async Task Sees_always_says_whether_the_crosshair_is_on()
    {
        var game = new Game(new SeeingLink());
        Assert.Equal(new Seen(500, 0.1, 0.0, null, false), (await game.Sees([FakeLink.CratePath]))[FakeLink.CratePath]);
    }

    [Test]
    public async Task A_running_option_the_harness_stops_listing_runs_to_its_end()
    {
        var res = await new Runtime(_game, new LidHarness(), Tmp("t.jsonl"), new PickingJev("open_lid"), 10).Run();
        Assert.Equal("done", res.Status!.State);
        Assert.Equal(1, res.Options["open_lid"].Get("worked"));
        Assert.Equal(0, res.Options["open_lid"].Get("interrupted"));
    }

    [Test]
    public async Task Jev_can_still_switch_from_an_option_no_longer_listed()
    {
        var h = new LidHarness();
        var rt = new Runtime(_game, h, Tmp("t.jsonl"), new PickingJev("wait"), 2);
        await h.Setup(_game);
        var obs = await h.Observe(_game);
        var opts = h.Options(obs);
        rt.Start(opts[0], obs, 0.5);
        h.Started = true;
        var now = h.Options(obs);
        Assert.Equal(["wait"], now.Select(o => o.Name));
        List<Option> offered = [.. now, opts[0]];
        await rt.Apply(new Dictionary<string, double> { ["wait"] = 0.55, ["open_lid"] = 0.45 }, [], 0.1, offered, obs, 0.0);
        Assert.Equal("open_lid", rt.RunningOption);
        await rt.Apply(new Dictionary<string, double> { ["wait"] = 0.9, ["open_lid"] = 0.1 }, [], 0.1, offered, obs, 0.0);
        Assert.Equal("wait", rt.RunningOption);
    }

    sealed class TurningLink(int ignoreSeconds) : FakeLink
    {
        protected override void Advance()
        {
        }

        protected override object? Read(string op, JsonElement args)
        {
            if (op == "key" && Str(args, "key") == "MouseX")
            {
                Pass(1.0 / 8);
                if (GameTime <= ignoreSeconds)
                    return D();
            }
            return base.Read(op, args);
        }
    }

    [Test]
    [Arguments(0, false, false)]
    [Arguments(4, true, true)]
    [Arguments(10, true, false)]
    public async Task The_summary_says_when_the_player_stops_answering_its_inputs(int ignoredSeconds, bool flagged, bool recovered)
    {
        var game = Looking(new TurningLink(ignoredSeconds));
        var path = Tmp("turns.jsonl");
        var result = await new Runtime(game, new TurningHarness(), path, maxSeconds: 10, deadlineSeconds: 10).Run();
        Assert.Equal("done", result.Status?.State);
        Assert.True(game.T > 5 && game.TurnAsked > 0);
        Assert.Equal(flagged ? 1 : 0, OfKind(path, "unresponsive").Count());
        Assert.Equal(recovered ? 1 : 0, OfKind(path, "responsive").Count());
        var text = Runtime.Summarize(path);
        Assert.True(text.Contains("DIDN'T ANSWER ITS INPUTS") == flagged, text[..Math.Min(600, text.Length)]);
        Assert.Equal(flagged && !recovered, text.Contains("s to the end"));
    }

    [Test]
    public async Task Probes_after_an_episode_log_as_before()
    {
        var before = _game.Log;
        await new Runtime(_game, new CrateHarness(), Tmp("t.jsonl"), new PickingJev("open_crate"), 5).Run();
        Assert.Same(before, _game.Log);
        _game.Press("E");
    }

    [Test]
    public async Task Reads_waited_on_count_a_batch_once()
    {
        var crate = (await _game.Actors("Crate"))[0];
        var w0 = _game.Waits();
        await _game.Get(crate, "bOpened");
        await _game.Get(crate, "bOpened");
        Assert.Equal(2, _game.Waits() - w0);
        w0 = _game.Waits();
        await _game.Batch(Enumerable.Range(0, 5).Select(_ => (Func<ValueTask<GameValue>>)(() => _game.Get(crate, "bOpened"))));
        Assert.Equal(1, _game.Waits() - w0);
    }

    sealed class Steps : CrateHarness
    {
        public const int Samples = 40;
        public int Completed { get; private set; }

        public Steps()
        {
            Goal = "Watch the crate";
            Tempo = 0.0;
            TickHz = 60.0;
        }

        Executor Watcher(bool batched) => async (g, _) =>
        {
            while (Completed < Samples)
            {
                var reads = Enumerable.Range(0, 5).Select(_ => (Func<ValueTask<GameValue>>)(() => g.Get(Crate, "bOpened"))).ToList();
                if (batched)
                {
                    await g.Batch(reads);
                }
                else
                {
                    foreach (var read in reads)
                        await read();
                }
                Completed++;
                await g.Tick();
            }
            return null!;
        };

        public override List<Option> Options(Obs obs) =>
        [
            new("read_one_by_one", "Watch the crate", Watcher(false)), new("read_in_a_batch", "Watch the crate", Watcher(true)),
        ];

        public override Status Status(Obs obs) => new();
    }

    [Test]
    public async Task Summary_flags_steps_that_read_one_after_another()
    {
        foreach (var likes in new[] { "read_one_by_one", "read_in_a_batch" })
        {
            var path = Tmp($"{likes}.jsonl");
            var harness = new Steps();
            var res = await new Runtime(_game, harness, path, new PickingJev(likes), 10,
                stop: () => harness.Completed == Steps.Samples).Run();
            Assert.Equal("stopped", res.Reason);
            Assert.Equal(Steps.Samples, res.Steps[likes].Steps);
            Assert.Equal(likes == "read_one_by_one" ? 5.0 : 1.0, res.Steps[likes].WaitsMean);
            var text = Runtime.Summarize(path);
            Assert.Contains("Executor steps", text);
            Assert.Contains($"  {likes}: ", text);
            Assert.Equal(likes == "read_one_by_one", text.Contains("SLOW STEPS: read_one_by_one"));
        }
    }

    [Test]
    public async Task Harness_code_can_run_a_controller_to_its_end()
    {
        var game = new Game(new FakeLink());
        var t0 = game.T;
        Assert.True((await Control.Run(game, ct => Control.Wait(game, 0.3, ct))).Ok);
        Assert.True(game.T - t0 >= 0.3);
    }

    sealed class SlowObserve : Harness
    {
        double _t0;

        public int Steps { get; private set; }

        public SlowObserve()
        {
            Goal = "Count steps";
            Tempo = 0.0;
            TickHz = 20.0;
        }

        public override Task Setup(Game game)
        {
            (Steps, _t0) = (0, game.T);
            return Task.CompletedTask;
        }

        public override async Task<Obs> Observe(Game game)
        {
            await game.Pose();
            await Task.Delay(400);
            return new Obs { ["t"] = game.T - _t0 };
        }

        async Task<Result> Count(Game game, Obs obs)
        {
            while (true)
            {
                Steps++;
                await game.Tick();
            }
        }

        public override List<Option> Options(Obs obs) => [new("count", "Count", Count) { MaxSeconds = 60 }];

        public override Status Status(Obs obs) => obs.Num("t") > 3.0 ? new Status("done", "counted") : new Status();
    }

    [Test]
    public async Task A_slow_observe_doesnt_slow_the_executor()
    {
        var h = new SlowObserve();
        await new Runtime(new Game(new FakeLink()), h, Tmp("t.jsonl"), maxSeconds: 10).Run();
        Assert.True(h.Steps >= 30, $"{h.Steps}");
    }

    [Test]
    public async Task Hold_for_is_timed_by_the_game_when_the_plugin_can()
    {
        foreach (var (features, timed) in new[] { (new[] { "timed_hold" }, true), ([], false) })
        {
            var link = new FakeLink();
            link.FeatureList.AddRange(features);
            var game = new Game(link);
            await Drive(game, ct => Control.HoldFor(game, "D", 0.2, ct: ct));
            var holds = link.Inputs.Where(i => i is { Key: "D", Mode: "hold" }).ToList();
            Assert.NotEmpty(holds);
            Assert.Equal(timed, holds[0].Seconds == 0.2);
            Assert.False(game.Held().ContainsKey("D"));
        }
    }

    static Game Simulated(FakeLink link)
    {
        link.Clock = new VirtualClock();
        return Looking(link, link.Clock);
    }

    [Test]
    public async Task Look_at_and_walk_to_work_when_every_read_takes_a_frame()
    {
        var link = new SlowFrameLink();
        var game = Simulated(link);
        var r = await Drive(game, ct => Control.LookAt(game, new Vec(0, 3000, 100), tolerance: 1.5, timeout: 0.6, ct: ct));
        Assert.True(r.Ok, r.ToString());
        var target = new Vec(1200, 3000, 100);
        r = await Drive(game, ct => Control.WalkTo(game, target, within: 150, timeout: 20, ct: ct), 30);
        Assert.True(r.Ok, r.ToString());
        Assert.True(link.Pos.Dist2d(target) >= 100, $"{link.Pos.Dist2d(target)}");
    }

    sealed class CountHarness : Harness
    {
        int _n;
        double _t0;

        public CountHarness()
        {
            Goal = "Count";
            Tempo = 0.0;
            TickHz = 20.0;
        }

        public override Task Setup(Game game)
        {
            (_n, _t0) = (0, game.T);
            return Task.CompletedTask;
        }

        public override async Task<Obs> Observe(Game game)
        {
            var seen = _n;
            await game.Pose();
            await game.Clock.Delay(0.3);
            return new Obs { ["n"] = seen, ["t"] = game.T - _t0 };
        }

        async Task<Result> Bump(Game game, Obs obs)
        {
            await game.Tick();
            _n++;
            return null!;
        }

        public override List<Option> Options(Obs obs) =>
            [new("bump", "Add one", Bump) { Effect = (a, b) => b.Num("n") > a.Num("n") }];

        public override Status Status(Obs obs) => obs.Num("t") > 3.0 ? new Status("done", "counted") : new Status();
    }

    [Test]
    public async Task An_option_is_judged_on_an_observation_begun_after_it_ended()
    {
        var path = Tmp("t.jsonl");
        var res = await new Runtime(new Game(new FakeLink(), PreciseClock.Instance), new CountHarness(), path, maxSeconds: 10).Run();
        var s = res.Options["bump"];
        Assert.True(s.Get("worked") >= 3 && s.Get("failed") == 0,
            string.Join(", ", s) + string.Join(" | ", OfKind(path, "option_end").Select(e => e.GetRawText())));
    }

    sealed class Take : Harness
    {
        int _coins;
        double _t0;

        public int StartsOnTaken { get; private set; }

        public Take()
        {
            Goal = "Take the coins";
            Tempo = 0.0;
            TickHz = 20.0;
        }

        public override Task Setup(Game game)
        {
            (_coins, StartsOnTaken, _t0) = (3, 0, game.T);
            return Task.CompletedTask;
        }

        public override async Task<Obs> Observe(Game game)
        {
            var left = _coins;
            await game.Pose();
            await game.Clock.Delay(0.3);
            return new Obs { ["left"] = left, ["t"] = game.T - _t0 };
        }

        async Task<Result> TakeCoin(Game game, Obs obs)
        {
            if (_coins < obs.Num("left"))
                StartsOnTaken++;
            await game.Tick();
            _coins--;
            return null!;
        }

        public override List<Option> Options(Obs obs) =>
            obs.Num("left") > 0 ? [new("take_coin", "Take a coin", TakeCoin)] : [];

        public override Status Status(Obs obs) => obs.Num("left") == 0 ? new Status("done", "all taken") : new Status();
    }

    [Test]
    public async Task No_decision_on_a_world_from_before_the_last_option_ended()
    {
        var h = new Take();
        var res = await new Runtime(new Game(new FakeLink()), h, Tmp("t.jsonl"), maxSeconds: 10).Run();
        Assert.Equal("done", res.Status!.State);
        Assert.Equal(0, h.StartsOnTaken);
    }

    [Test]
    public async Task Walk_to_a_higher_goal_goes_by_a_way_up_it_sees()
    {
        var link = new RampLink();
        var game = Simulated(link);
        var r = await Drive(game, ct => Control.WalkTo(game, new Vec(600, 800, 400), within: 100, timeout: 30, ct: ct), 40);
        Assert.True(r.Ok, r.ToString());
        Assert.True(link.Path.Min(p => p.Dist2d(new Vec(600, -400))) < 120);
        Assert.True(link.Path.Min(p => p.Dist2d(new Vec(600, 200))) < 120);
    }

    [Test]
    public async Task Walk_to_without_ways_up_walks_straight()
    {
        var link = new RampLink(ways: false);
        var game = Simulated(link);
        var r = await Drive(game, ct => Control.WalkTo(game, new Vec(600, 800, 400), within: 100, timeout: 30, ct: ct), 40);
        Assert.False(r.Ok, r.ToString());
        Assert.StartsWith("below the target: it is 300 higher", r.Why);
        Assert.Equal(300L, r.Data["height"]);
        Assert.True(link.Pos.Dist2d(new Vec(600, 800)) < 150);
        Assert.True(link.Path.Min(p => p.Dist2d(new Vec(600, -400))) > 300);
    }

    [Test]
    [Arguments(400, false)]
    [Arguments(230, true)]
    public async Task Walk_to_arrives_beneath_a_goal_within_reach_or_when_told_not_to_climb(double height, bool climb)
    {
        var game = Simulated(new RampLink(ways: false));
        var r = await Drive(game, ct => Control.WalkTo(game, new Vec(600, 0, height), within: 100, climb: climb, ct: ct), 40);
        Assert.True(r.Ok, r.ToString());
        Assert.Equal("arrived", r.Why);
    }

    [Test]
    public async Task Walk_to_looks_round_for_a_way_up_when_it_stands_beneath_the_goal()
    {
        var link = new RampLink(hidden: true);
        var game = Simulated(link);
        var r = await Drive(game, ct => Control.WalkTo(game, new Vec(600, 800, 400), within: 100, timeout: 40, ct: ct), 60);
        Assert.True(r.Ok, r.ToString());
        Assert.Equal(400, link.Pos.Z);
    }

    [Test]
    public async Task Look_at_puts_a_third_person_crosshair_on_a_small_thing_below()
    {
        var link = new BoomLink { Crate = new Vec(220, 0, 10) };
        var game = Simulated(link);
        var r = await Drive(game, ct => Control.LookAt(game, FakeLink.CratePath, timeout: 1.5, ct: ct), 10);
        Assert.True(r.Ok, r.ToString());
        var (right, up) = await game.AimError(link.Crate);
        Assert.True(Math.Abs(up) < 1.0 && Math.Abs(right) < 1.0, $"{right}, {up}");
        Assert.True(link.Pitch < -25);
    }

    [Test]
    public async Task Walk_to_lets_go_early_by_the_slide_it_measured()
    {
        var link = new BoomLink();
        var game = Simulated(link);
        var ends = new List<double>();
        foreach (var target in new[] { new Vec(1500, 0, 100), new Vec(1500, 1500, 100), new Vec(0, 1500, 100) })
        {
            var r = await Drive(game, ct => Control.WalkTo(game, target, within: 150, timeout: 20, ct: ct), 30);
            Assert.True(r.Ok, r.ToString());
            Assert.True(link.Speed < 20.0);
            ends.Add(link.Pos.Dist2d(target));
        }
        Assert.True(game.CoastSeconds > 0.05);
        Assert.True(ends.Skip(1).All(d => d is >= 90 and <= 210), string.Join(", ", ends));
    }

    [Test]
    public async Task Wait_counts_real_time_while_the_game_clock_stands_still()
    {
        var link = new FakeLink();
        var game = new Game(link);
        link.Paused = true;
        var watch = Stopwatch.StartNew();
        await Drive(game, ct => Control.Wait(game, 1.0, ct), 10);
        // The upper bounds only tell a wait that ends from one held by the stopped game clock, which Drive cuts at 10 s:
        // closer ones fail on a loaded machine.
        Assert.True(watch.Elapsed.TotalSeconds is > 0.9 and < 5, $"{watch.Elapsed.TotalSeconds}");
        link.Paused = false;
        await game.Context(fresh: true);
        var g0 = game.T;
        watch.Restart();
        await Drive(game, ct => Control.Wait(game, 1.0, ct), 10);
        Assert.True(game.T - g0 >= 0.95 && watch.Elapsed.TotalSeconds < 5, $"{game.T - g0}, {watch.Elapsed.TotalSeconds}");
    }

    // Godot starts the game's time over on a scene change and Unreal with each new world.
    sealed class RewindLink : FakeLink
    {
        public RewindLink() => GameTime = 100;

        public void Rewind()
        {
            lock (Gate)
                GameTime = 0;
        }
    }

    sealed class Solo(Option option) : Harness
    {
        public override async Task<Obs> Observe(Game game) => new() { ["_pose"] = await game.Pose() };

        public override List<Option> Options(Obs obs) => [option];
    }

    sealed class PokeThenLevelChange(RewindLink link) : Harness
    {
        long _ended;
        int _rewound;

        public override async Task<Obs> Observe(Game game)
        {
            var ended = Interlocked.Read(ref _ended);
            if (ended != 0 && Stopwatch.GetElapsedTime(ended).TotalSeconds > 0.15 && Interlocked.Exchange(ref _rewound, 1) == 0)
                link.Rewind();
            return new Obs { ["_pose"] = await game.Pose() };
        }

        public override List<Option> Options(Obs obs) =>
        [
            new("poke", "Poke", (_, _) =>
            {
                Interlocked.CompareExchange(ref _ended, Stopwatch.GetTimestamp(), 0);
                return Task.FromResult(new Result(false, "nothing happened"));
            }),
        ];
    }

    [Test]
    public async Task Holds_and_the_time_limit_run_on_after_a_level_change_sets_the_game_time_back()
    {
        var link = new RewindLink();
        var watch = Stopwatch.StartNew();
        var res = await new Runtime(new Game(link), new PokeThenLevelChange(link) { StallSeconds = 0 }, Tmp("t.jsonl"),
            maxSeconds: 2, deadlineSeconds: 10).Run();
        Assert.True(res.Options["poke"].Get("started") >= 2, string.Join(", ", res.Options["poke"]));
        Assert.Equal(Runtime.TimeLimit, res.Reason);
        Assert.True(watch.Elapsed.TotalSeconds < 8, $"{watch.Elapsed.TotalSeconds}");
    }

    [Test]
    public async Task Option_limits_and_stalls_are_timed_through_a_level_change_that_sets_the_game_time_back()
    {
        var link = new RewindLink();
        var rewound = 0;
        var wander = new Option("wander", "Wander", async (game, _) =>
        {
            if (Interlocked.Exchange(ref rewound, 1) == 0)
                link.Rewind();
            while (true)
                await game.Tick();
        }) { MaxSeconds = 1 };
        var res = await new Runtime(new Game(link), new Solo(wander) { StallSeconds = 2.5 }, Tmp("t.jsonl"), maxSeconds: 6,
            deadlineSeconds: 12).Run();
        Assert.True(res.Options["wander"].Get("timed_out") >= 1, string.Join(", ", res.Options["wander"]));
        Assert.Equal("stalled", res.Reason);
        Assert.True(res.Progress.Stalled!.Seconds >= 2.5, $"{res.Progress.Stalled.Seconds}");
    }

    [Test]
    public async Task A_stall_that_began_before_a_level_change_reports_the_game_time_it_began_at()
    {
        var link = new RewindLink();
        var rewound = 0;
        var wander = new Option("wander", "Wander", async (game, _) =>
        {
            if (Interlocked.Exchange(ref rewound, 1) == 0)
                link.Rewind();
            while (true)
                await game.Tick();
        });
        var res = await new Runtime(new Game(link), new Solo(wander) { StallSeconds = 1 }, Tmp("t.jsonl"), maxSeconds: 6,
            deadlineSeconds: 12).Run();
        Assert.Equal("stalled", res.Reason);
        Assert.InRange(res.Progress.Stalled!.SinceT, 100, 101);
    }

    sealed class HeldReadLink(VirtualClock clock) : IGameLink
    {
        double _ahead;
        int _reads, _holdAt;

        public TaskCompletionSource Taken { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualResetEventSlim Go { get; } = new();

        public double? GameTime
        {
            get
            {
                var t = 10 + clock.T + Volatile.Read(ref _ahead);
                if (Interlocked.Increment(ref _reads) == Volatile.Read(ref _holdAt))
                {
                    Taken.TrySetResult();
                    Go.Wait(TimeSpan.FromSeconds(10));
                }
                return t;
            }
        }

        public void HoldRead(int later) => Volatile.Write(ref _holdAt, Volatile.Read(ref _reads) + later);

        public void RunAhead(double seconds) => Volatile.Write(ref _ahead, seconds);

        public ValueTask<GameAnswer> RequestAsync(string op, Action<Utf8JsonWriter>? args = null, TimeSpan? timeout = null,
            CancellationToken ct = default) => ValueTask.FromException<GameAnswer>(new GameException(404, $"{op}: no game"));

        public void Post(string op, Action<Utf8JsonWriter>? args = null)
        {
        }
    }

    [Test]
    public async Task A_wait_lasts_its_game_time_when_another_reader_takes_the_time_at_once()
    {
        var clock = new VirtualClock();
        var link = new HeldReadLink(clock);
        var game = new Game(link, clock);
        await Control.Wait(game, 0);
        link.HoldRead(3);
        var wait = Task.Run(() => Control.Wait(game, 1.0));
        await link.Taken.Task.WaitAsync(TimeSpan.FromSeconds(10));
        link.RunAhead(0.5);
        var other = Task.Run(() => Control.Wait(game, 0));
        // A reader that holds the clock keeps the other out until it is let go.
        await Task.WhenAny(other, Task.Delay(300));
        link.Go.Set();
        await Task.WhenAll(wait, other);
        var played = link.GameTime!.Value - 10;
        Assert.True(played >= 1.0 - 1e-9, $"the wait ended after {played} s of game time");
    }

    sealed class StaleAnswerLink(VirtualClock clock) : IGameLink
    {
        double _start = 10, _last;
        int _reads;

        public bool Stale { get; set; }

        public double Time => _start + 2 * clock.T;

        public void Rewind() => _start = -2 * clock.T;

        public double? GameTime => Stale && ++_reads % 2 == 0 ? _last - 0.1 : _last = Time;

        public ValueTask<GameAnswer> RequestAsync(string op, Action<Utf8JsonWriter>? args = null, TimeSpan? timeout = null,
            CancellationToken ct = default) => ValueTask.FromException<GameAnswer>(new GameException(404, $"{op}: no game"));

        public void Post(string op, Action<Utf8JsonWriter>? args = null)
        {
        }
    }

    [Test]
    public async Task An_answer_older_than_the_last_adds_no_game_time_and_a_new_level_still_counts_from_its_start()
    {
        var clock = new VirtualClock();
        var link = new StaleAnswerLink(clock) { Stale = true };
        var game = new Game(link, clock);
        var t0 = link.Time;
        await Control.Wait(game, 1.0);
        Assert.True(link.Time - t0 >= 1.0 - 1e-9, $"the wait ended after {link.Time - t0} s of game time");
        link.Stale = false;
        link.Rewind();
        t0 = link.Time;
        await Control.Wait(game, 1.0);
        Assert.InRange(link.Time - t0, 1.0 - 1e-9, 1.2);
    }

    [Test]
    public async Task Two_controllers_ticked_at_once_fail_the_option_and_the_episode_goes_on()
    {
        var both = new Option("both", "Wait twice at once", async (game, _) =>
        {
            await Task.WhenAll(Control.Wait(game, 0.3), Control.Wait(game, 0.3));
            return new Result(true, "waited");
        });
        var res = await new Runtime(new Game(new FakeLink()), new Solo(both) { StallSeconds = 0 }, Tmp("t.jsonl"), maxSeconds: 1).Run();
        Assert.True(res.Options["both"].Get("failed") >= 1, string.Join(", ", res.Options["both"]));
        Assert.Contains(res.Errors.Keys, key => key.StartsWith("option both: InvalidOperationException: two controllers ticked at once"));
        Assert.Equal(Runtime.TimeLimit, res.Reason);
    }

    sealed class InventoryLink : FakeLink
    {
        protected override object? Read(string op, JsonElement args)
        {
            if (op != "rc" || Str(args, "verb") != "call")
                return base.Read(op, args);
            return Str(args.GetProperty("body"), "functionName") switch
            {
                "AddToInventory" => D(("ReturnValue", true)),
                "AddItem" => throw new GameException(500, "the function failed"),
                var name => throw new GameException(404, $"no function {name}"),
            };
        }
    }

    [Test]
    public async Task Calls_that_ran_or_may_have_run_are_kept_as_direct_changes_and_refused_ones_are_not()
    {
        const string inventory = "Main:/Level/Inventory_C_0";
        var game = new Game(new InventoryLink());
        Assert.Equal("AddToInventory", (await Research.CallAny(game, inventory, ["GiveItem", "AddToInventory"])).Called);
        var failed = await Assert.ThrowsExactlyAsync<GameException>(async () => await game.Call(inventory, "AddItem"));
        Assert.Equal(500, failed.Status);
        Assert.Equal(["AddToInventory", "AddItem"], game.Writes.Select(w => (string)w["call"]!));
    }

    sealed class FitPart : Harness
    {
        public FitPart()
        {
            (Tempo, TickHz, StallSeconds) = (0.0, 30.0, 0.0);
            Plan =
            [
                new Step("shed", "Walk to the shed", _ => true, ["walk_to_shed"]),
                new Step("fit", "Fit the part", _ => false, ["fit_part"]),
            ];
        }

        public override async Task<Obs> Observe(Game game) => new() { ["_pose"] = await game.Pose() };

        public override List<Option> Options(Obs obs) =>
        [
            new("walk_to_shed", "Walk to the shed", Ticks(3)),
            new("fit_part", "Fit the part", (_, _) => Task.FromResult(new Result(false, "it doesn't fit"))),
        ];
    }

    [Test]
    public async Task A_step_whose_option_is_held_back_waits_for_it()
    {
        var path = Tmp("t.jsonl");
        var res = await new Runtime(new Game(new FakeLink()), new FitPart(), path, maxSeconds: 2.5).Run();
        Assert.False(res.Options.ContainsKey("walk_to_shed"), string.Join(", ", res.Options.Keys));
        Assert.Empty(OfKind(path, "plan_mismatch"));
        Assert.True(res.Options["fit_part"].Get("started") >= 2, string.Join(", ", res.Options["fit_part"]));
    }

    sealed class Appearing : Harness
    {
        int _phase;

        public Appearing() => (Tempo, TickHz, StallSeconds) = (0.0, 30.0, 0.0);

        public void Next(int from) => Interlocked.CompareExchange(ref _phase, from + 1, from);

        public override async Task<Obs> Observe(Game game) => new() { ["_pose"] = await game.Pose() };

        // The foe comes well after the start, so the first question is not put off by the gap between questions.
        async Task<Result> Explore(Game game, Obs obs)
        {
            for (var i = 0; i < 10; i++)
                await game.Tick();
            Next(0);
            while (true)
                await game.Tick();
        }

        public override List<Option> Options(Obs obs)
        {
            List<Option> opts = [new("explore", "Explore", Explore)];
            var phase = Volatile.Read(ref _phase);
            if (phase >= 1)
                opts.Add(new Option("fight", "Fight the foe", Ticks(3)));
            if (phase >= 2)
                opts.Add(new Option("grab", "Grab the pickup", Ticks(3)));
            return opts;
        }
    }

    sealed class SlowJev(Action first) : IDecider
    {
        readonly List<List<string>> _offered = [];

        public List<List<string>> Offered
        {
            get
            {
                lock (_offered)
                    return [.. _offered];
            }
        }

        public async Task<Decision> DecideAsync(DecisionRequest request, CancellationToken ct)
        {
            int n;
            lock (_offered)
            {
                _offered.Add(request.Options.Select(o => o.Name).ToList());
                n = _offered.Count;
            }
            if (n == 1)
            {
                first();
                await Task.Delay(300, ct);
            }
            return PickingJev.Answer(request, "explore");
        }
    }

    [Test]
    public async Task Options_that_change_while_a_question_is_in_flight_are_asked_about_after_its_answer()
    {
        var h = new Appearing();
        var jev = new SlowJev(() => h.Next(1));
        await new Runtime(new Game(new FakeLink()), h, Tmp("t.jsonl"), jev, maxSeconds: 2).Run();
        var offered = jev.Offered;
        Assert.Equal(["explore", "fight"], offered[0]);
        Assert.Contains(offered, names => names.Contains("grab"));
    }

    sealed class Guarding : Harness
    {
        volatile bool _guarded;

        public Guarding() => (Tempo, TickHz, StallSeconds) = (0.0, 30.0, 0.0);

        public List<string>? HeldAtFirstStep { get; private set; }

        public override async Task<Obs> Observe(Game game) => new() { ["_pose"] = await game.Pose() };

        public override async Task Idle(Game game, Obs obs)
        {
            game.Hold("RightMouseButton");
            await game.Tick();
            _guarded = true;
            while (true)
                await game.Tick();
        }

        async Task<Result> Attack(Game game, Obs obs)
        {
            HeldAtFirstStep ??= [.. game.Held().Keys];
            await game.Tick();
            return new Result(true, "hit");
        }

        public override List<Option> Options(Obs obs) => _guarded ? [new("attack", "Attack", Attack)] : [];
    }

    [Test]
    public async Task What_the_idle_held_is_let_go_before_an_option_runs()
    {
        var h = new Guarding();
        await new Runtime(new Game(new FakeLink()), h, Tmp("t.jsonl"), maxSeconds: 2).Run();
        Assert.NotNull(h.HeldAtFirstStep);
        Assert.Empty(h.HeldAtFirstStep);
    }

    sealed class BadFacts : CrateHarness
    {
        public override object? Facts(Obs obs) => throw new IndexOutOfRangeException("no item 3");
    }

    [Test]
    public async Task Facts_that_throw_are_an_error_and_the_episode_ends_as_usual()
    {
        var res = await new Runtime(_game, new BadFacts(), Tmp("t.jsonl"), new PickingJev("open_crate"), 20).Run();
        Assert.Equal("done", res.Status!.State);
        Assert.Contains(res.Errors.Keys, key => key.StartsWith("facts: IndexOutOfRangeException"));
        Assert.Equal(true, ((Dictionary<string, object?>)res.LastFacts!)["opened"]);
    }

    sealed class NoDepth
    {
        public int Depth => throw new InvalidOperationException("no depth");
    }

    sealed class BrokenFacts : Harness
    {
        int _seen;

        public override async Task<Obs> Observe(Game game) => new()
        {
            ["_pose"] = await game.Pose(), ["coins"] = 5, ["ahead"] = new List<object?> { 1, new NoDepth() },
            ["where"] = new Dictionary<string, object?> { ["floor"] = 2, ["hole"] = new NoDepth() },
        };

        public override List<Option> Options(Obs obs) => [new("a", "a", Ticks(2)), new("b", "b", Ticks(2))];

        public override Status Status(Obs obs) => ++_seen > 30 ? new Status("done", "seen") : new Status();
    }

    [Test]
    public async Task A_fact_that_cant_be_written_is_named_and_costs_nothing_else()
    {
        const string why = "(unwritable: InvalidOperationException: no depth)";
        var jev = new RecordingJev("a");
        var res = await new Runtime(_game, new BrokenFacts(), Tmp("t.jsonl"), jev, 20).Run();
        Assert.Equal("done", res.Status!.State);
        var traced = OfKind(Tmp("t.jsonl"), "obs").First().GetProperty("facts");
        foreach (var facts in new[] { res.Progress.LastFacts!.Value, traced, jev.Calls[0].State.GetProperty("situation") })
        {
            Assert.Equal(5, facts.GetProperty("coins").GetInt32());
            Assert.Equal(why, facts.GetProperty("ahead").GetString());
            Assert.Equal(2, facts.GetProperty("where").GetProperty("floor").GetInt32());
            Assert.Equal(why, facts.GetProperty("where").GetProperty("hole").GetString());
        }
        Assert.Single(OfKind(Tmp("t.jsonl"), "end"));
    }

    sealed class TraceBreaker : CrateHarness
    {
        public override async Task Setup(Game game)
        {
            await base.Setup(game);
            game.Log("note", null!);
        }
    }

    [Test]
    public async Task A_trace_that_cant_be_written_doesnt_cost_the_result()
    {
        var res = await new Runtime(_game, new TraceBreaker(), Tmp("t.jsonl"), new PickingJev("open_crate"), 20).Run();
        Assert.Equal("done", res.Status!.State);
        Assert.Contains(res.Errors.Keys, key => key.StartsWith("trace: NullReferenceException"));
    }

    [Test]
    public void An_observation_reads_through_a_batch_read()
    {
        using var number = JsonDocument.Parse("12");
        var failed = new Read<bool>(new GameException(400, "no property Open"));
        var obs = new Obs
        {
            ["shut"] = new Read<bool>(false), ["hp"] = new Read<GameValue>(GameValue.Of(number.RootElement)),
            ["name"] = new Read<string>("Gate"), ["bad"] = failed,
        };
        Assert.False(obs.Bool("shut"));
        Assert.Equal(12.0, obs.Num("hp"));
        Assert.Equal("Gate", obs.Text("name"));
        Assert.Equal("Gate", obs.Get<string>("name"));
        Assert.Equal(failed, obs.Get<Read<bool>>("bad"));
        foreach (var read in new Action[] { () => obs.Bool("bad"), () => obs.Num("bad"), () => obs.Text("bad"), () => obs.Get<bool>("bad") })
            Assert.Equal("no property Open", Assert.ThrowsExactly<GameException>(read).Message);
        Assert.Equal("{\"shut\":false,\"hp\":12,\"name\":\"Gate\",\"bad\":\"(unreadable: no property Open)\"}", Fmt.Json(obs));
        Assert.ThrowsExactly<GameException>(() => { Jsonable.Encode(obs, round: false); });
    }

    static GameValue Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return GameValue.Of(document.RootElement);
    }

    [Test]
    public void An_observations_value_is_converted_or_refused_with_its_type()
    {
        var obs = new Obs
        {
            ["hp"] = 80, ["part"] = 0.5, ["read"] = new Read<GameValue>(Json("12")), ["open"] = Json("true"), ["gate"] = Json("\"Gate\""),
            ["name"] = "Gate", ["none"] = null, ["nothing"] = Json("null"), ["at"] = Json("{\"X\": 1, \"Y\": 2, \"Z\": 3}"),
            ["box"] = Json("{\"min\": 1}"), ["id"] = Json("9007199254740993"),
        };
        Assert.Equal(new Vec(1, 2, 3), obs.Get<Vec>("at"));
        Assert.Equal(80.0, obs.Get<double>("hp"));
        Assert.Equal(80.0, obs.Get<double?>("hp"));
        Assert.Equal(80L, obs.Get<long>("hp"));
        Assert.Equal(9007199254740993, obs.Get<long>("id"));
        Assert.Equal(12, obs.Get<int>("read"));
        Assert.Equal(12f, obs.Get<float>("read"));
        Assert.True(obs.Get<bool>("open"));
        Assert.True(obs.Get<bool>("hp"));
        Assert.Equal("Gate", obs.Get<string>("gate"));
        Assert.Equal(0.0, obs.Get<double>("missing"));
        Assert.Null(obs.Get<List<Foe>>("none"));
        Assert.Null(obs.Get<double?>("nothing"));
        foreach (var (read, key, held, asked) in new (Action Read, string Key, string Held, string Asked)[]
        {
            (() => obs.Get<double>("name"), "name", "System.String", "System.Double"),
            (() => obs.Get<int>("part"), "part", "System.Double", "System.Int32"),
            (() => obs.Get<double>("gate"), "gate", "Cluewren.Kit.GameValue", "System.Double"),
            (() => obs.Get<Vec>("box"), "box", "Cluewren.Kit.GameValue", "Cluewren.Kit.Vec"),
            (() => obs.Get<List<Foe>>("hp"), "hp", "System.Int32", "Cluewren.Kit.Foe"),
        })
        {
            var error = Assert.ThrowsExactly<InvalidCastException>(read).Message;
            Assert.True(error.Contains($"\"{key}\"") && error.Contains(held) && error.Contains(asked), error);
        }
    }

    [Test]
    public void A_stall_knows_the_players_place_from_a_batch_read()
    {
        var pose = new Pose(new Vec(1, 2, 3), new Vec(1, 2, 70), 0, 0, new Vec());
        Assert.Equal(new Vec(1, 2, 3), Runtime.PoseAt(new Obs { ["_pose"] = new Read<Pose>(pose) }));
        Assert.Null(Runtime.PoseAt(new Obs { ["_pose"] = new Read<Pose>(new GameException(400, "pose: no player")) }));
    }

    sealed class CreditsLink : FakeLink
    {
        public bool Credits { get; set; }

        protected override object? Read(string op, JsonElement args) =>
            Credits && op == "context" ? D(("world", "Credits:/"), ("character", "")) : base.Read(op, args);
    }

    sealed class LastLevel : Harness
    {
        readonly CreditsLink _link;
        bool _won;

        public LastLevel(CreditsLink link) => (_link, TickHz, StallSeconds) = (link, 200, 0);

        public override async Task<Obs> Observe(Game game)
        {
            if (_link.Credits)
                throw new GameException(400, "No player");
            if (!_won)
                return new Obs();
            _link.Credits = true;
            await Task.Delay(200);
            return new Obs { ["won"] = true };
        }

        public override List<Option> Options(Obs obs) =>
        [
            new("finish", "Finish the level", async (game, _) =>
            {
                _won = true;
                while (!_link.Credits)
                    await game.Tick();
                return new Result(true, "finished");
            }),
        ];

        public override Status Status(Obs obs) => obs.Bool("won") ? new Status("done", "won") : new Status();
    }

    [Test]
    public async Task A_won_episode_stays_won_when_the_game_then_has_no_player()
    {
        var link = new CreditsLink();
        var res = await new Runtime(new Game(link), new LastLevel(link), Tmp("t.jsonl"), maxSeconds: 30).Run();
        Assert.Equal(("done", "won"), (res.Status!.State, res.Status.Note));
        Assert.Equal("status done", res.Reason);
        Assert.Equal(1, res.Options["finish"].Get("worked"));
    }

    sealed class RespawnLink(double back, double stands = double.MaxValue) : FakeLink
    {
        protected override void Advance()
        {
            var passed = 2 * Elapse();
            if (GameTime < stands)
                Pass(passed);
        }

        protected override object? Read(string op, JsonElement args)
        {
            if (GameTime is not > 1.0 || GameTime >= back)
                return base.Read(op, args);
            return op switch
            {
                "context" => D(("world", "Main:/"), ("character", "")),
                "pose" => throw new GameException(400, "No player"),
                _ => base.Read(op, args),
            };
        }
    }

    sealed class FastClock : IClock
    {
        readonly RealClock _real = new();

        public double Monotonic() => 20 * _real.Monotonic();

        public ValueTask Delay(double seconds, CancellationToken ct = default) => _real.Delay(seconds, ct);

        public ITicker Ticker(double seconds) => _real.Ticker(seconds);
    }

    sealed class Waiting : Harness
    {
        public Waiting() => (TickHz, StallSeconds) = (200, 0);

        public override async Task<Obs> Observe(Game game) => new() { ["_pose"] = await game.Pose(), ["t"] = game.T };

        public override Status Status(Obs obs) => obs.Num("t") > 5.0 ? new Status("done", "played on") : new Status();
    }

    [Test]
    public async Task An_episode_waits_for_a_player_the_game_brings_back()
    {
        var res = await new Runtime(new Game(new RespawnLink(back: 4.5)), new Waiting(), Tmp("t.jsonl"), maxSeconds: 60).Run();
        Assert.Equal("done", res.Status!.State);
        Assert.True(res.Errors.Values.Sum() > Runtime.MaxConsecutiveErrors, $"{res.Errors.Values.Sum()} errors");
    }

    [Test]
    public async Task An_episode_ends_when_the_player_stays_away()
    {
        var link = new RespawnLink(back: double.MaxValue);
        var res = await new Runtime(new Game(link), new Waiting(), Tmp("t.jsonl"), maxSeconds: 60).Run();
        Assert.Equal("the player is gone", res.Reason);
        Assert.Equal("failed", res.Status!.State);
        Assert.Contains("game.Pawn()", res.Status.Note);
        Assert.True(link.GameTime >= 6.0, $"{link.GameTime}");
    }

    [Test]
    public async Task A_slow_game_has_as_much_of_its_time_to_bring_the_player_back()
    {
        var game = new Game(new RespawnLink(back: 4.5), clock: new FastClock());
        var res = await new Runtime(game, new Waiting(), Tmp("t.jsonl"), maxSeconds: 600).Run();
        Assert.Equal("done", res.Status!.State);
    }

    [Test]
    public async Task An_episode_ends_when_the_game_stands_still_without_a_player()
    {
        var clock = new VirtualClock();
        var link = new RespawnLink(back: double.MaxValue, stands: 2.0) { Clock = clock };
        var res = await new Runtime(new Game(link, clock: clock), new Waiting(), Tmp("t.jsonl"), maxSeconds: 60).Run();
        Assert.Equal("the player is gone", res.Reason);
    }

    [Test]
    [Arguments(true, "worked")]
    [Arguments(false, "failed")]
    [Arguments(null, "failed")]
    public async Task An_option_at_its_time_limit_is_judged_by_its_effect(bool? effect, string how)
    {
        var option = new Option("hold", "Hold the point", Ticks(100000))
        {
            MaxSeconds = 0.3, Effect = effect is null ? null : (_, _) => effect,
        };
        var res = await new Runtime(_game, new Solo(option) { StallSeconds = 0 }, Tmp("t.jsonl"), maxSeconds: 1.5).Run();
        var counted = res.Options["hold"];
        Assert.True(counted.Get("timed_out") >= 1, string.Join(", ", counted));
        Assert.Equal(counted.Get("timed_out"), counted.Get(how));
        Assert.True(counted.Get("interrupted") <= 1, string.Join(", ", counted));
        Assert.Contains(OfKind(Tmp("t.jsonl"), "option_end"), e => e.GetProperty("why").GetString() == "took longer than 0s"
            && !e.GetProperty("ok").GetBoolean());
    }

    [Test]
    public async Task Keep_away_doesnt_run_where_it_feels_nothing()
    {
        var link = new FakeLink { Clock = new VirtualClock() };
        var game = Looking(link, link.Clock);
        var r = await Drive(game, ct => Control.KeepAway(game, new Vec(-200, 0, 100), ct: ct));
        Assert.Equal("no way out: the sonar gave no answer", r.Why);
        Assert.False(r.Ok);
        Assert.Equal(new Vec(0, 0, 100), link.Pos);
    }

    sealed class TidyUp(Option option) : Harness
    {
        public Result? TornDown { get; private set; }

        public override async Task<Obs> Observe(Game game) => new() { ["_pose"] = await game.Pose() };

        public override List<Option> Options(Obs obs) => [option];

        public override async Task Teardown(Game game) => TornDown = await Control.Wait(game, 0.2);
    }

    [Test]
    public async Task Teardown_can_wait_after_an_option_ran()
    {
        var h = new TidyUp(new Option("tap", "Tap", Ticks(3))) { StallSeconds = 0 };
        var res = await new Runtime(new Game(new FakeLink()), h, Tmp("t.jsonl"), maxSeconds: 1).Run();
        Assert.True(res.Options["tap"].Get("started") >= 1);
        Assert.DoesNotContain(res.Errors.Keys, key => key.StartsWith("teardown"));
        Assert.True(h.TornDown?.Ok, $"{h.TornDown}");
    }

    const string Wave1 = "Main:/Wave1/Zombie";
    const string Wave2 = "Main:/Wave2/Zombie";

    sealed class TwinsLink : FakeLink
    {
        public List<double> MaxCounts { get; } = [];

        protected override object? Read(string op, JsonElement args)
        {
            if (op != "view")
                return base.Read(op, args);
            MaxCounts.Add(Num(args, "max_count"));
            return D(("visible", new List<object>
            {
                D(("name", "Zombie"), ("path", Wave2), ("distance", 700), ("screen_x", 0.2), ("screen_y", 0.0)),
                D(("name", "Zombie"), ("path", Wave1), ("distance", 300), ("screen_x", -0.1), ("screen_y", 0.0), ("crosshair_on", true)),
            }));
        }
    }

    [Test]
    public async Task Sees_tells_actors_of_the_same_name_apart()
    {
        var link = new TwinsLink();
        var seen = await new Game(link).Sees([Wave1, Wave2]);
        Assert.Equal(new Seen(300, -0.1, 0.0, null, true), seen.GetValueOrDefault(Wave1));
        Assert.Equal(new Seen(700, 0.2, 0.0, null, false), seen.GetValueOrDefault(Wave2));
        Assert.Equal([2.0], link.MaxCounts);
    }

    sealed class FixedPitchLink : FakeLink
    {
        public bool Pitches { get; set; }

        public void Rewind()
        {
            lock (Gate)
                GameTime = 0;
        }

        protected override object? Read(string op, JsonElement args) =>
            op == "key" && Str(args, "key") == "MouseY" && !Pitches ? Pressed(args) : base.Read(op, args);

        object? Pressed(JsonElement args)
        {
            Inputs.Add(new Input("MouseY", Str(args, "mode"), null));
            return D();
        }
    }

    [Test]
    public async Task A_view_axis_that_doesnt_turn_is_not_measured_over_and_over()
    {
        var link = new FixedPitchLink { Clock = new VirtualClock() };
        var game = new Game(link, link.Clock);
        var r = await Drive(game, ct => Control.WalkTo(game, new Vec(2000, 0, 100), within: 100, timeout: 10, ct: ct), 15);
        Assert.True(r.Ok, r.ToString());
        Assert.True(link.Clock.T > 4, $"{link.Clock.T}");
        Assert.Equal(0.1, game.Look.X!.Value, 3);
        Assert.Null(game.Look.Y);
        var flicks = link.Inputs.Count(i => i.Key == "MouseY");
        Assert.True(flicks <= 6, $"{flicks} vertical flicks");
    }

    [Test]
    [Arguments("restart")]
    [Arguments("calibration")]
    [Arguments("level change")]
    public async Task A_view_axis_found_not_to_turn_is_measured_again_after_a_restart_a_calibration_or_a_level_change(
        string change)
    {
        var link = new FixedPitchLink { Clock = new VirtualClock() };
        var game = new Game(link, link.Clock);

        async Task Change()
        {
            await link.Clock.Delay(1);
            if (change == "restart")
                Assert.True(await game.Restart());
            else if (change == "calibration")
                await game.CalibrateLook();
            else
                link.Rewind();
        }

        Task<Result> Walk(Vec to) =>
            Drive(game, ct => Control.WalkTo(game, to, within: 100, timeout: 15, ct: ct), 20);

        Assert.True((await Walk(new Vec(2000, 0, 100))).Ok);
        Assert.Null(game.Look.Y);
        var flicks = link.Inputs.Count(i => i.Key == "MouseY");
        await Change();
        var r = await Walk(new Vec(0, 2000, 100));
        Assert.True(r.Ok, r.ToString());
        Assert.Null(game.Look.Y);
        var again = link.Inputs.Count(i => i.Key == "MouseY") - flicks;
        Assert.True(again is > 0 and <= 6, $"{again} vertical flicks after the {change}");
        link.Pitches = true;
        await Change();
        await game.Turn(0, 10);
        Assert.Equal(0.1, game.Look.Y ?? 0, 3);
        Assert.Equal(10, link.Pitch, 3);
    }

    sealed class GoneLink : FakeLink
    {
        protected override object? Read(string op, JsonElement args) => op == "pose" ? D() : base.Read(op, args);
    }

    [Test]
    public async Task Melee_fails_when_it_cant_read_the_player()
    {
        var game = Looking(new GoneLink());
        var r = await Drive(game, ct => Control.Melee(game, new Vec(300, 0, 100), "E", ct: ct));
        Assert.False(r.Ok, r.ToString());
        Assert.StartsWith("can't read the player", r.Why);
    }
}
