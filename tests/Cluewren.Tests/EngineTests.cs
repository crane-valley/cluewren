using System.Diagnostics;
using System.Text.Json;
using Cluewren.Kit;
using Cluewren.Tests.Sim;

namespace Cluewren.Tests;

public sealed class OpLink : SimLink
{
    readonly Lock _gate = new();
    long _wall = Stopwatch.GetTimestamp();
    readonly HashSet<string> _held = [];

    readonly Dictionary<string, Vec> _things = new()
    {
        ["Level/Door_A"] = new Vec(500, 0, 100), ["Level/door_b"] = new Vec(-300, 400, 100), ["Level/Lamp"] = new Vec(0, 900, 300),
    };

    readonly Dictionary<string, List<string>> _classes = new()
    {
        ["Door"] = ["Level/Door_A", "Level/door_b"], ["Lamp"] = ["Level/Lamp"],
    };

    public OpLink() => GameTime = 0;

    public Vec Pos { get; private set; } = new(0, 0, 90);

    public double Yaw { get; private set; }

    public double Pitch { get; private set; }

    public List<string> Log { get; } = [];

    static Dictionary<string, object?> D(params (string Key, object? Value)[] items)
    {
        var fields = new Dictionary<string, object?>();
        foreach (var (key, value) in items)
            fields[key] = value;
        return fields;
    }

    protected override object? Answer(string op, JsonElement args)
    {
        lock (_gate)
        {
            var now = Stopwatch.GetTimestamp();
            var dt = Stopwatch.GetElapsedTime(_wall, now).TotalSeconds;
            _wall = now;
            GameTime = (GameTime ?? 0) + dt;
            if (_held.Contains("W"))
                Pos += Geom.Forward(Yaw) * (400 * dt);
            Log.Add(op);
            switch (op)
            {
                case "context":
                    return D(("world", "Level"), ("character", "Level/Player"), ("controller", ""), ("camera_manager", ""),
                        ("project_dir", ""));
                case "find":
                    return Find(args);
                case "transforms":
                    return Transforms(args);
                case "pose":
                    return D(("at", Pos.Ue()), ("eye", (Pos + new Vec(0, 0, 70)).Ue()), ("yaw", Yaw), ("pitch", Pitch),
                        ("velocity", new Vec().Ue()), ("on_ground", true));
                case "movement":
                    return D(("walk_speed", 400), ("jump_z", 500), ("gravity", 980), ("half_height", 90), ("radius", 40),
                        ("step", 30), ("max_slope", 45));
                case "view":
                    return D(("visible", new List<object>()), ("body", D()));
                case "pause":
                    return D(("paused", !args.TryGetProperty("paused", out var paused) || paused.GetBoolean()));
                case "key":
                    Key(args);
                    return D();
                case "rc":
                    var body = args.GetProperty("body");
                    var obj = Str(body, "objectPath");
                    if (Str(args, "verb") == "describe")
                    {
                        if (_things.ContainsKey(obj!))
                            return D(("Name", obj), ("Class", "GameObject"));
                        throw new GameException(400, $"Object {obj} does not exist");
                    }
                    if (Str(body, "propertyName") == "activeInHierarchy")
                        return _things.ContainsKey(obj!) ? D(("activeInHierarchy", true))
                            : throw new GameException(400, $"Object {obj} does not exist");
                    if (Str(args, "verb") == "property" && Str(body, "propertyName") == "position")
                        return D(("position", D(("x", 2.0), ("y", 1.0), ("z", 5.0))));
                    break;
            }
            throw new GameException(400, $"unknown op {op}");
        }
    }

    object? Find(JsonElement args)
    {
        var objects = Str(args, "class") is { } cls ? _classes.GetValueOrDefault(cls, []) : [.. _things.Keys, "Level/Player"];
        if (Str(args, "name") is { } name)
            objects = [.. objects.Where(path => path.Contains(name, StringComparison.OrdinalIgnoreCase))];
        return D(("objects", objects));
    }

    object? Transforms(JsonElement args)
    {
        var found = new Dictionary<string, object?>();
        foreach (var item in args.GetProperty("objects").EnumerateArray())
        {
            var obj = item.GetString()!;
            Vec? at = obj == "Level/Player" ? Pos : _things.TryGetValue(obj, out var thing) ? thing : null;
            found[obj] = at is not { } point ? null : D(("location", point.Ue()),
                ("rotation", D(("Pitch", 0), ("Yaw", 0), ("Roll", 0))), ("velocity", new Vec().Ue()),
                ("center", (point + new Vec(0, 0, 50)).Ue()), ("extent", new Vec(50, 10, 100).Ue()));
        }
        return D(("objects", found));
    }

    void Key(JsonElement args)
    {
        var (key, mode) = (Str(args, "key"), Str(args, "mode"));
        if (mode == "release_all")
            _held.Clear();
        else if (mode == "hold")
            _held.Add(key!);
        else if (mode == "release")
            _held.Remove(key!);
        else if (key == "MouseX")
            Yaw = Geom.Wrap(Yaw + 0.1 * Num(args, "value"));
        else if (key == "MouseY")
            Pitch = Math.Max(-89, Math.Min(89, Pitch + 0.1 * Num(args, "value")));
    }
}

public sealed class SentLink : SimLink
{
    public string Sent { get; private set; } = "";

    protected override object? Answer(string op, JsonElement args)
    {
        Sent = args.GetRawText();
        return new Dictionary<string, object?>();
    }
}

public sealed class PresenceLink(string engine) : SimLink, IGameLink
{
    public string Engine => engine;

    public int Asked { get; private set; }

    protected override object? Answer(string op, JsonElement args)
    {
        Asked++;
        var path = Str(args.GetProperty("body"), "objectPath")!;
        if (path.Contains("Gone"))
            throw new GameException(400, $"Object {path} does not exist");
        return Str(args, "verb") == "describe"
            ? new Dictionary<string, object?> { ["Name"] = path }
            : new Dictionary<string, object?> { ["activeInHierarchy"] = !path.Contains("Off") };
    }
}

public sealed class MoveLink(string engine) : SimLink, IGameLink
{
    public string Engine => engine;

    public string? Moved { get; private set; }

    protected override object? Answer(string op, JsonElement args)
    {
        if (op == "rc")
        {
            var body = args.GetProperty("body");
            Moved = body.TryGetProperty("functionName", out var function) ? function.GetString() : body.GetProperty("propertyName").GetString();
            return new Dictionary<string, object?>();
        }
        var at = new Dictionary<string, object?> { ["location"] = new Vec().Ue() };
        return new Dictionary<string, object?> { ["objects"] = new Dictionary<string, object?> { ["Level/Player"] = at } };
    }
}

[NotInParallel]
public class EngineTests : TempTests
{
    static readonly Unity Engine = new();

    [Test]
    public void An_anonymous_objects_names_reach_the_game_as_written()
    {
        var json = Fmt.Json(new { NewLocation = new Dictionary<string, object?> { ["X"] = 1 }, bSweep = false, new_name = 2 });
        Assert.Equal("""{"NewLocation":{"X":1},"bSweep":false,"new_name":2}""", json);
    }

    [Test]
    [Arguments("unity", "position")]
    [Arguments("godot", "global_position")]
    [Arguments("unreal", "K2_TeleportTo")]
    public async Task Teleport_uses_what_each_engine_moves_an_actor_with(string engine, string how)
    {
        var link = new MoveLink(engine);
        var game = new Game(link);
        await Research.Teleport(game, new Vec(100, 200, 300), actor: "Level/Player", why: "set up");
        Assert.Equal(how, link.Moved);
        Assert.Equal("set up", game.Writes[^1]["why"]);
    }

    static GameValue Value(object? value)
    {
        using var document = JsonDocument.Parse(Jsonable.Encode(value, round: false));
        return GameValue.Of(document.RootElement);
    }

    static Dictionary<string, object?> Euler(double x, double y, double z) => new() { ["x"] = x, ["y"] = y, ["z"] = z };

    static Vec Native(Dictionary<string, object?> v) => new((double)v["x"]!, (double)v["y"]!, (double)v["z"]!);

    static Vec UnityForward(Dictionary<string, object?> rot)
    {
        var (x, y) = (Geom.Radians((double)rot["x"]!), Geom.Radians((double)rot["y"]!));
        return new Vec(Math.Cos(x) * Math.Sin(y), -Math.Sin(x), Math.Cos(x) * Math.Cos(y));
    }

    static bool Close(Vec a, Vec b, double tol = 1e-6) =>
        Math.Abs(a.X - b.X) <= tol && Math.Abs(a.Y - b.Y) <= tol && Math.Abs(a.Z - b.Z) <= tol;

    [Test]
    public void Frames_round_trip()
    {
        foreach (var v in new[] { new Vec(120, -35.5, 980), new Vec(), new Vec(-1, 2, -3) })
            Assert.True(Close(Engine.ToKit(Native(Engine.ToNative(v))), v), v.ToString());
        foreach (var yaw in new double[] { -170, -90, -30, 0, 45, 90, 135, 180 })
        {
            foreach (var pitch in new double[] { -60, -10, 0, 25, 80 })
            {
                var rot = Engine.RotationToNative(yaw, pitch);
                var (ky, kp) = Engine.RotationToKit(Value(rot));
                var turned = (ky - yaw + 180) % 360;
                Assert.True(Math.Abs((turned < 0 ? turned + 360 : turned) - 180) < 1e-6 && Math.Abs(kp - pitch) < 1e-6, $"{yaw}, {pitch}");
                Assert.True(Close(Engine.ToKit(UnityForward(rot)) / 100.0, Geom.Forward(yaw, pitch)), $"{yaw}, {pitch}");
            }
        }
    }

    [Test]
    public void Godots_forward_is_minus_z_and_its_angles_are_radians()
    {
        var godot = Cluewren.Kit.Engine.For("godot");
        Assert.Equal(new Vec(100, 0, 0), godot.ToKit(new Vec(0, 0, -1)));
        Assert.Equal(new Vec(0, 100, 0), godot.ToKit(new Vec(1)));
        Assert.Equal(new Vec(0, 0, 100), godot.ToKit(new Vec(0, 1)));
        var (yaw, pitch) = godot.RotationToKit(Value(godot.RotationToNative(-90, 30)));
        Assert.Equal(-90, yaw, 9);
        Assert.Equal(30, pitch, 9);
        Assert.Equal("Player", godot.NameOf("/root/Main/Player:position"));
        var native = godot.ToNative(new Vec(120, -35.5, 980));
        Assert.True(Close(godot.ToKit(new Vec((double)native["x"]!, (double)native["y"]!, (double)native["z"]!)), new Vec(120, -35.5, 980)));
    }

    sealed class FlatLink : SimLink, IGameLink
    {
        public string Engine => "godot";

        public string? Written { get; private set; }

        Vec _at;

        protected override object? Answer(string op, JsonElement args)
        {
            if (op == "context")
                return new Dictionary<string, object?> { ["character"] = "/root/Main/Player", ["dimension"] = "2d" };
            if (op == "transforms")
                return new Dictionary<string, object?>
                {
                    ["objects"] = new Dictionary<string, object?>
                    {
                        ["/root/Main/Player"] = new Dictionary<string, object?> { ["location"] = _at.Ue() },
                    },
                };
            var value = args.GetProperty("body").GetProperty("propertyValue").GetProperty("global_position");
            Written = value.GetRawText();
            _at = new Vec(value.GetProperty("x").GetDouble(), 0, -value.GetProperty("y").GetDouble());
            return new Dictionary<string, object?>();
        }
    }

    [Test]
    public async Task A_2d_godot_game_is_in_pixels_with_y_down()
    {
        var link = new FlatLink();
        var game = new Game(link);
        Assert.Equal(new Vec(200, 0, 50), game.ToKit(Value(new { x = 200, y = -50 })));
        Assert.Equal(new Vec(0, 100, 0), game.ToKit(Value(Euler(1, 0, 0))));
        var landed = await Research.Teleport(game, new Vec(1200, 0, -300), actor: "/root/Main/Player");
        Assert.Equal("{\"x\":1200,\"y\":300}", link.Written);
        Assert.Equal(true, landed["landed"]);
    }

    [Test]
    public void Taktvales_world_is_in_metres_with_y_up()
    {
        var taktvale = Cluewren.Kit.Engine.For("taktvale");
        Assert.Equal(new Vec(100, 200, 300), taktvale.ToKit(new Vec(2, 3, -1)));
        Assert.Equal("Bat#2", taktvale.NameOf("Enemies/Bat#2"));
    }

    [Test]
    public void Unreals_frame_is_the_kits()
    {
        var unreal = Cluewren.Kit.Engine.For("unreal");
        Assert.Equal(new Vec(1, 2, 3), unreal.ToKit(new Vec(1, 2, 3)));
        Assert.Equal((90.0, -30.0), unreal.RotationToKit(Value(unreal.RotationToNative(90, -30))));
        Assert.Equal("BP_Door_C_3", unreal.NameOf("/Game/M.M:PersistentLevel.BP_Door_C_3"));
    }

    [Test]
    public void Frames_known_values()
    {
        Assert.Equal(new Vec(100, 0, 0), Engine.ToKit(Value(Euler(0, 0, 1))));
        Assert.Equal(new Vec(0, 100, 0), Engine.ToKit(Value(Euler(1, 0, 0))));
        Assert.Equal(new Vec(0, 0, 100), Engine.ToKit(Value(new[] { 0, 1, 0 })));
        Assert.Equal((90, -30), Engine.RotationToKit(Value(Euler(30, 90, 0))));
        Assert.Equal((-90, 30), Engine.RotationToKit(Value(Euler(330, 270, 0))));
        var (x, y, z) = (Engine.ToKit(new Vec(1)), Engine.ToKit(new Vec(0, 1)), Engine.ToKit(new Vec(0, 0, 1)));
        var det = x.X * (y.Y * z.Z - y.Z * z.Y) - x.Y * (y.X * z.Z - y.Z * z.X) + x.Z * (y.X * z.Y - y.Y * z.X);
        Assert.True(det > 0);
    }

    [Test]
    public async Task A_vector_goes_to_the_game_as_an_object_of_its_full_numbers()
    {
        var link = new SentLink();
        var game = new Game(link);
        var to = new Vec(0.866, 0.5, -7.25);
        const string sent = """{"X":0.866,"Y":0.5,"Z":-7.25}""";
        await game.Request("move", new Dictionary<string, object?> { ["direction"] = to, ["seconds"] = 1.5 });
        Assert.Equal("{\"direction\":" + sent + ",\"seconds\":1.5}", link.Sent);
        await game.Request("pointer", new { world = to });
        Assert.Equal("{\"world\":" + sent + "}", link.Sent);
        await game.Call("Level/Lamp", "SetPath", new { points = new[] { to }, last = new Read<Vec>(to), at = new { to } });
        Assert.Contains("{\"points\":[" + sent + "],\"last\":" + sent + ",\"at\":{\"to\":" + sent + "}}", link.Sent);
        game.Press("Player/Move", to);
        Assert.Contains("\"value\":" + sent, link.Sent);
        Assert.EndsWith("\"points\":[[1,0,-7]],\"last\":[1,0,-7],\"at\":{\"to\":[1,0,-7]}}}]",
            System.Text.Encoding.UTF8.GetString(Jsonable.Encode(game.Writes, round: false)));
    }

    [Test]
    [Arguments("unity", "Main:/Coin", true)]
    [Arguments("unity", "Main:/CoinOff", false)]
    [Arguments("unity", @"Main:/Off\|1", false)]
    [Arguments("unity", "Main:/CoinGone", false)]
    [Arguments("unity", "Main:/CoinOff|Coin", true)]
    [Arguments("unity", "Main:/Coin|Gone", false)]
    [Arguments("unity", "type:Game.TurnOff", true)]
    [Arguments("unity", "asset:CoinOff#12", true)]
    [Arguments("unreal", "/Game/M.M:PersistentLevel.CoinOff", true)]
    [Arguments("godot", "/root/Main/CoinOff", true)]
    public async Task An_object_that_unity_switched_off_is_gone(string engine, string path, bool there)
    {
        var link = new PresenceLink(engine);
        Assert.Equal(there, await new Game(link).Exists(path));
        Assert.Equal(1, link.Asked);
    }

    [Test]
    public async Task Game_backend_over_the_engine_ops()
    {
        var link = new OpLink();
        var game = new Game(link);
        Assert.Equal("unity", Engine.Name);
        Assert.Equal(["Level/Door_A", "Level/door_b"], await game.Actors("Door"));
        Assert.Equal(new[] { "Level/Door_A", "Level/Lamp", "Level/Player", "Level/door_b" }, (await game.AllActors()).Order(StringComparer.Ordinal));
        Assert.Equal(["Level/Door_A", "Level/door_b"], await game.Named("door"));
        Assert.Equal("Door", game.ResolveClass("Door"));
        Assert.Equal(new Vec(0, 900, 300), await game.Loc("Level/Lamp"));
        link.Log.Clear();
        var locs = await game.Locs(["Level/Door_A", "Level/Lamp", "Level/Gone"]);
        Assert.Equal(2, locs.Count);
        Assert.Equal(new Vec(500, 0, 100), locs["Level/Door_A"]);
        Assert.Equal(new Vec(0, 900, 300), locs["Level/Lamp"]);
        Assert.Equal(["transforms"], link.Log);
        var (center, ext) = await game.Bounds("Level/Door_A");
        Assert.Equal(new Vec(500, 0, 150), center);
        Assert.Equal(new Vec(50, 10, 100), ext);
        Assert.Equal(0, (await game.Rot("Level/Door_A"))["Yaw"].Number);
        Assert.Equal(new Vec(), await game.Velocity("Level/Door_A"));
        await Assert.ThrowsExactlyAsync<GameException>(async () => await game.Loc("Level/Gone"));
        Assert.True(await game.Exists("Level/Lamp"));
        Assert.False(await game.Exists("Level/Gone"));
        var p = await game.Pose();
        Assert.Equal(new Vec(0, 0, 90), p.At);
        Assert.Equal(new Vec(0, 0, 160), p.Eye);
        Assert.True(p.OnGround);
        Assert.Equal(new Vec(0, 0, 160), await game.Eye());
        Assert.Equal((0.0, 0.0), await game.ViewRotation());
        Assert.Equal(new Vec(0, 0, 90), await game.Me());
        var m = await Control.Movement(game);
        Assert.Equal(400, m.WalkSpeed);
        Assert.Equal(90, m.HalfHeight);
        Assert.Equal(40, m.Radius);
        Assert.True(Math.Abs(m.Peak!.Value - 500.0 * 500 / (2 * 980)) < 1e-9);
        Assert.Equal(m.Peak + 30, m.ReachUp);
        Assert.Equal(new Vec(500, 200, 100), game.ToKit(await game.Get("Level/Lamp", "position")));
        Assert.Equal("Door_A", game.NameOf("Level/Door_A"));
        Assert.Equal("Gem@2", game.NameOf("Main:/Level/Pickups/Gem@2"));
        Assert.Equal("Player", game.NameOf("Main:/Player|PlayerMover"));
    }

    [Test]
    public async Task Controllers_play_over_the_engine_ops()
    {
        var link = new OpLink();
        var game = Looking(link);
        var r = await Drive(game, ct => Control.WalkTo(game, "Level/Door_A", within: 80, timeout: 8, ct: ct), 10);
        Assert.True(r.Ok, r.Why);
        Assert.True(link.Pos.Dist2d(new Vec(500, 0, 100)) <= 80);
    }

    [Test]
    public void Name_of_follows_the_plugins_paths()
    {
        Assert.Equal("Coin@2", Engine.NameOf("Main:/Level/Coins/Coin@2"));
        Assert.Equal("Coin", Engine.NameOf("Main:/Level/Coins/Coin"));
        Assert.Equal("Player", Engine.NameOf("Main:/Player|PlayerMover"));
        Assert.Equal("Player", Engine.NameOf("Main:/Player|PlayerMover@1"));
        Assert.Equal("Door", Engine.NameOf("/Level/Door"));
        Assert.Equal(@"Door 1\/2", Engine.NameOf(@"Main:/Level/Door 1\/2|Hinge"));
        Assert.Equal(@"Pipe\|Valve", Engine.NameOf(@"Main:/Pipe\|Valve"));
        Assert.Equal(@"A\@B@1", Engine.NameOf(@"Main:/A\@B@1"));
    }

    [Test]
    public void Rotations_from_rc()
    {
        Assert.Equal((-90, -10), Engine.RotationToKit(Value(Euler(10, 270, 0))));
        var quaternion = new Dictionary<string, object?>
        {
            ["x"] = 0, ["y"] = 0.7071, ["z"] = 0, ["w"] = 0.7071, ["euler"] = Euler(0, 90, 0),
        };
        Assert.Equal((90, 0), Engine.RotationToKit(Value(quaternion)));
        var (yaw, pitch) = (45.0, 20.0);
        Assert.Equal((yaw, pitch), Engine.RotationToKit(Value(Engine.RotationToNative(yaw, pitch))));
    }

    sealed class AskingLink : SimLink
    {
        public List<(string Op, string Args)> Asked { get; } = [];

        public int Objects { get; init; } = 1;

        protected override object? Answer(string op, JsonElement args)
        {
            Asked.Add((op, args.GetRawText()));
            return new Dictionary<string, object?> { ["objects"] = Enumerable.Repeat("Main:/Door", Objects).ToList() };
        }
    }

    [Test]
    public async Task All_actors_asks_for_things()
    {
        var link = new AskingLink();
        Assert.Equal(["Main:/Door"], await new Game(link).AllActors());
        Assert.Equal([("find", """{"things":true,"limit":20001}""")], link.Asked);
    }

    [Test]
    public async Task A_list_of_actors_is_whole_or_refused()
    {
        Assert.Equal(20_000, (await new Game(new AskingLink { Objects = 20_000 }).Actors("Door")).Count);
        var game = new Game(new AskingLink { Objects = 20_001 });
        foreach (var ask in new[] { game.Actors("Door"), game.AllActors(), game.Named("door") })
            Assert.Contains("more than 20000 objects match", (await Assert.ThrowsAsync<GameException>(async () => await ask)).Message);
    }
}
