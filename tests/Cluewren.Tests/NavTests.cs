using Cluewren.Kit;
using Cluewren.Tests.Sim;

namespace Cluewren.Tests;

public class NavTests
{
    const double Z = World.HalfHeight;

    static List<SonarWay> Look(World world, IEnumerable<double>? turns = null, double reach = 1500) =>
        world.Look(turns ?? Enumerable.Range(0, 36).Select(i => i * 10.0 - 180), reach).Select(w => new SonarWay(
            Convert.ToDouble(w["turn"]), Convert.ToDouble(w["clear"]), (string?)w["by"],
            w.TryGetValue("drop", out var drop) ? Convert.ToDouble(drop) : null,
            w.TryGetValue("normal", out var normal) && normal is Dictionary<string, object?> n
                ? new Vec(Convert.ToDouble(n["X"]), Convert.ToDouble(n["Y"])) : null)).ToList();

    [Test]
    public void Simulated_sonar_checks_wall_and_drop_edges_without_allocating_at_each_step()
    {
        var world = new World(new WorldSetup
        {
            Radius = 36,
            Walls = [new Box(500, -100, 560, 100)],
            Pits = [new Box(-100, 800, 100, 900)],
        });
        double[] turns = [0, 90, 180];
        Look(world, turns);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var ways = Look(world, turns);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(new SonarWay(0, 464, "wall", Normal: new Vec(-1)), ways[0]);
        Assert.Equal(new SonarWay(90, 796, "drop", 1000), ways[1]);
        Assert.Equal(new SonarWay(180, 1500, "reach"), ways[2]);
        Assert.True(allocated < 10_000, $"{allocated} bytes");
    }

    [Test]
    public void Map_marks_a_wall_and_plans_round_it()
    {
        var world = new World(new WorldSetup { Walls = [new Box(500, -1500, 560, 1500)] });
        var nav = new NavMap();
        nav.Observe(world.Pos, world.Yaw, Look(world), 1.0);
        var goal = new Vec(1100, 0, Z);
        Assert.False(nav.LineFree(world.Pos, goal, Z));
        var way = nav.Plan(world.Pos, goal, 100, Z);
        Assert.NotNull(way);
        Assert.True(way.Count >= 2, "a way with a corner, not straight through");
        Assert.False(nav.WayBlocked(world.Pos, way, Z));
        Assert.All(way.SkipLast(1), p => Assert.True(Math.Abs(p.Y) > 150));
    }

    [Test]
    public void A_sweep_through_a_cell_opens_it_again()
    {
        var nav = new NavMap();
        var at = new Vec(0, 0, Z);
        nav.Observe(at, 0, [new SonarWay(0, 300, "wall", Normal: new Vec(-1))], 1.0);
        Assert.True(nav.Blocked(new Vec(325, 0, Z), Z));
        nav.Observe(at, 0, [new SonarWay(0, 1000, "reach")], 2.0);
        Assert.False(nav.Blocked(new Vec(325, 0, Z), Z));
    }

    [Test]
    public void Marks_belong_to_their_floor()
    {
        var nav = new NavMap();
        nav.Observe(new Vec(0, 0, Z), 0, [new SonarWay(0, 300, "wall")], 1.0, feet: 0.0);
        Assert.True(nav.Blocked(new Vec(325, 0), 0.0));
        Assert.False(nav.Blocked(new Vec(325, 0), 400.0));
    }

    static double Shortest(World world, Vec start, Vec target, double within)
    {
        var nav = new NavMap();
        var boxes = world.Setup.Walls.Concat(world.Setup.Pits).ToList();
        var xs = boxes.SelectMany(w => new[] { w.X0, w.X1 }).Append(start.X).Append(target.X).ToList();
        var ys = boxes.SelectMany(w => new[] { w.Y0, w.Y1 }).Append(start.Y).Append(target.Y).ToList();
        var c = nav.Cell;
        for (var i = (int)Math.Floor(xs.Min() / c) - 8; i < (int)Math.Floor(xs.Max() / c) + 8; i++)
        {
            for (var j = (int)Math.Floor(ys.Min() / c) - 8; j < (int)Math.Floor(ys.Max() / c) + 8; j++)
            {
                var (x, y) = ((i + 0.5) * c, (j + 0.5) * c);
                if (world.Inside(x, y) || world.InPit(x, y))
                    nav.Hits[(i, j, NavMap.K(Z))] = 0.0;
            }
        }
        var way = nav.Plan(start, target, within, Z, 5000)!;
        return new[] { start }.Concat(way).Zip(way, (a, b) => a.Dist2d(b)).Sum();
    }

    [Test]
    [Arguments("open field")]
    [Arguments("wide wall")]
    [Arguments("very wide wall")]
    [Arguments("dead end")]
    [Arguments("room door far side")]
    [Arguments("zigzag")]
    [Arguments("wall with a gap")]
    [Arguments("pit")]
    [Arguments("pillars")]
    [Arguments("narrow door")]
    public void Walk_to_finds_its_way(string name)
    {
        var (_, setup, target, within) = Levels.All.First(level => level.Name == name);
        var world = new World(setup);
        var game = world.Game();
        var (res, _) = world.Run(game, ct => Control.WalkTo(game, target, within: within, timeout: 40, ct: ct), 45);
        Assert.True(res is { Ok: true }, $"{name}: {res}");
        Assert.False(world.Fell);
        var best = Shortest(new World(setup), new Vec(0, 0, Z), target, within);
        var bound = name == "room door far side" ? 2.5 : 1.35;
        Assert.True(world.Travelled < bound * best + 300, $"{name}: {world.Travelled:0} vs {best:0}");
    }

    [Test]
    public void Walk_to_straight_across_open_floor_is_as_quick_as_before()
    {
        var world = new World(new WorldSetup());
        var game = world.Game();
        var (res, seconds) = world.Run(game, ct => Control.WalkTo(game, new Vec(2000, 300, Z), within: 100, timeout: 20, ct: ct));
        Assert.True(res!.Ok);
        Assert.Equal(0, res.Data["replans"]);
        Assert.True(seconds < 2000 / world.Setup.Speed + 0.8);
    }

    [Test]
    public async Task A_way_planned_over_ticks_is_checked_against_what_was_seen_meanwhile()
    {
        var world = new World(new WorldSetup());
        var game = world.Game();
        var nav = await NavMap.Of(game);
        var k = NavMap.K(Z);
        // A stale wall across the whole map: the first plan runs over many ticks and fails, and the retry, with the wall
        // forgotten, searches the copy of the map taken before the obstacle below was seen.
        for (var j = -1200; j <= 1200; j++)
            nav.Hits[(100, j, k)] = -100.0;
        (int, int, int)[] obstacle = [(16, -1, k), (16, 0, k)];
        var stepper = new Stepper(game, ct => Control.WalkTo(game, new Vec(5000, 0, Z), within: 100, timeout: 40, ct: ct));
        var crossed = false;
        for (var tick = 0; tick < 45 * 30 && !stepper.Done; tick++)
        {
            await stepper.Step();
            if (tick == 2)
            {
                foreach (var cell in obstacle)
                    nav.Hits[cell] = 1e9;
                nav.Version++;
            }
            world.Step();
            crossed |= world.Pos.X is >= 400 and < 425 && world.Pos.Y is >= -25 and < 25;
        }
        Assert.True(stepper.Done, "the walk didn't end");
        var result = await stepper.Task!;
        Assert.True(result.Ok, result.ToString());
        Assert.False(crossed, "walked through a cell known to be blocked");
    }

    [Test]
    public void Searching_to_the_edges_of_a_blocked_box_stays_below_three_megabytes()
    {
        var map = new NavMap();
        for (var j = -100; j <= 100; j++)
            map.Hits[(20, j, 0)] = 1;
        var start = map.Center(0, 0);
        var goal = map.Center(140, 0);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var way = map.Plan(start, goal, 70, 0, 1500);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(way);
        Assert.True(allocated < 3_000_000, $"{allocated} bytes");
    }

    [Test]
    [Arguments(0, 0)]
    [Arguments(-16, -32)]
    [Arguments(32, -1)]
    [Arguments(-1, 15)]
    public void The_shorter_detour_and_the_reopened_gap_work_across_grid_boundaries(int x, int y)
    {
        var map = new NavMap();
        for (var j = -7; j <= 8; j++)
            map.Hits[(x, y + j, 0)] = 1;
        var start = map.Center(x - 18, y);
        var goal = map.Center(x + 18, y);
        var way = map.Plan(start, goal, 5, 0);
        Assert.NotNull(way);
        Assert.False(map.WayBlocked(start, way, 0));
        Assert.Contains(way, p => p.Y < map.Center(x, y - 7).Y);
        map.Hits.Remove((x, y, 0));
        var through = map.Plan(start, goal, 5, 0);
        Assert.NotNull(through);
        Assert.Equal(goal, Assert.Single(through));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void A_detour_only_pays_for_guesses_and_lingering_on_its_floor_and_plan(bool linger)
    {
        var map = new NavMap();
        for (var j = -4; j <= 6; j++)
            map.Hits[(0, j, 0)] = 1;
        var start = map.Center(-12, 0);
        var goal = map.Center(12, 0);

        void Mark(int k)
        {
            if (linger)
                map.Linger(map.Center(0, -6, k * NavMap.Storey), 10, 2);
            else
                for (var j = -8; j <= -5; j++)
                    map.Guesses[(0, j, k)] = 2;
        }

        List<Vec> Detour()
        {
            var way = map.Plan(start, goal, 5, 0);
            Assert.NotNull(way);
            Assert.False(map.WayBlocked(start, way, 0));
            return way;
        }

        Mark(1);
        Assert.Contains(Detour(), p => p.Y < 0);
        Mark(0);
        Assert.Contains(Detour(), p => p.Y > map.Center(0, 6).Y);
        if (linger)
            map.LingerT += 60 * NavMap.LingerHalfLife;
        else
            foreach (var cell in map.Guesses.Keys)
                map.Passes[cell] = 3;
        Assert.Contains(Detour(), p => p.Y < 0);
    }

    [Test]
    public void A_diagonal_gap_between_touching_walls_does_not_let_a_plan_escape()
    {
        var map = new NavMap();
        var start = map.Center(-16, 0);
        var goal = map.Center(-15, -1);
        foreach (var (i, j) in new[] { (-16, -1), (-15, 0), (-15, -2), (-14, -1) })
            map.Hits[(i, j, 0)] = 1;
        Assert.Null(map.Plan(start, goal, 5, 0));
        map.Hits.Remove((-15, 0, 0));
        Assert.NotNull(map.Plan(start, goal, 5, 0));
    }

    [Test]
    public void A_wide_arrival_circle_is_not_gone_through_cell_by_cell()
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var way = new NavMap().Plan(new Vec(0, 0, Z), new Vec(30000, 0, Z), 25000, Z);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.NotNull(way);
        Assert.True(allocated < 20_000_000, $"{allocated} bytes");
    }

    [Test]
    public void Walk_to_gives_up_on_a_target_it_cant_get_to()
    {
        var (_, setup, target, within) = Levels.All.First(level => level.Name == "closed room");
        var world = new World(setup);
        var game = world.Game();
        var (res, _) = world.Run(game, ct => Control.WalkTo(game, target, within: within, timeout: 30, ct: ct), 35);
        Assert.NotNull(res);
        Assert.False(res.Ok);
        Assert.Contains(res.Why, new[] { "stuck", "walk timed out" });
    }

    [Test]
    public void Walk_to_remembers_the_level_for_the_next_walk()
    {
        var (_, setup, target, within) = Levels.All.First(level => level.Name == "dead end");
        var world = new World(setup);
        var game = world.Game();
        var (first, t1) = world.Run(game, ct => Control.WalkTo(game, target, within: within, timeout: 40, ct: ct), 45);
        (world.Pos, world.Yaw) = (new Vec(0, 0, Z), 0.0);
        var (second, t2) = world.Run(game, ct => Control.WalkTo(game, target, within: within, timeout: 40, ct: ct), 45);
        Assert.True(first!.Ok && second!.Ok);
        Assert.True(t2 < t1, $"{t2} vs {t1}");
    }

    [Test]
    public void Walk_to_through_random_clutter()
    {
        var arrived = 0;
        for (uint seed = 0; seed < 12; seed++)
        {
            var (setup, target) = Levels.Clutter(seed);
            var world = new World(setup);
            var game = world.Game();
            var (res, _) = world.Run(game, ct => Control.WalkTo(game, target, within: 100, timeout: 40, ct: ct), 45);
            arrived += res is { Ok: true } ? 1 : 0;
        }
        Assert.Equal(12, arrived);
    }

    [Test]
    [Arguments(800, 3000)]
    [Arguments(1000, 1000)]
    public void Walk_to_rounds_the_far_edge_of_a_drop(double left, double right)
    {
        var world = new World(new WorldSetup { Pits = [new Box(400, -left, 900, right)] });
        var game = world.Game();
        var (res, _) = world.Run(game, ct => Control.WalkTo(game, new Vec(1300, 0, Z), within: 100, timeout: 20, ct: ct), 25);
        Assert.False(world.Fell);
        Assert.True(res is { Ok: true }, res?.Why);
        Assert.True(world.Pos.Dist2d(new Vec(1300, 0, Z)) <= 125);
    }

    [Test]
    public void Walk_to_accounts_for_a_pending_turn_when_the_detour_crosses_half_a_turn()
    {
        var world = new World(new WorldSetup { Pits = [new Box(476, -821, 974, 1999)], Yaw = -105, Lag = 2 });
        var game = world.Game();
        var (res, _) = world.Run(game, ct => Control.WalkTo(game, new Vec(1300, 0, Z), within: 100, timeout: 20, ct: ct), 25);
        Assert.False(world.Fell);
        Assert.True(res is { Ok: true }, res?.Why);
    }

    [Test]
    [Arguments(140, 140, -40, 0, 40, 0)]
    [Arguments(140, 140, -40, -40, 40, -40)]
    [Arguments(220, 220, -80, -80, 80, 80)]
    [Arguments(400, 400, -170, -170, 170, 170)]
    [Arguments(2000, 120, -900, 0, 950, 0)]
    public void Walk_to_reaches_a_goal_before_a_drop(double length, double width, double x0, double y0, double x1, double y1)
    {
        var (x, y) = (length / 2, width / 2);
        foreach (var speed in new double[] { 200, 350, 500 })
            foreach (var yaw in new double[] { 0, 90, 180, 270 })
            {
                var world = new World(new WorldSetup
                {
                    Pits = [new Box(-4000, -4000, -x, 4000), new Box(x, -4000, 4000, 4000),
                        new Box(-x, -4000, x, -y), new Box(-x, y, x, 4000)],
                    StartX = x0,
                    StartY = y0,
                    Yaw = yaw,
                    Speed = speed,
                });
                var game = world.Game();
                var (res, _) = world.Run(game,
                    ct => Control.WalkTo(game, new Vec(x1, y1, Z), within: 40, timeout: 20, ct: ct), 25);
                Assert.False(world.Fell);
                Assert.True(res is { Ok: true }, $"speed {speed}, yaw {yaw}: {res?.Why}");
            }
    }

    [Test]
    public void Walk_to_reports_a_drop_when_no_heading_has_room_to_walk()
    {
        var world = new World(new WorldSetup
        {
            Pits = [new Box(55, -300, 300, 300), new Box(-300, -300, -55, 300),
                new Box(-55, 55, 55, 300), new Box(-55, -300, 55, -55)],
        });
        var game = world.Game();
        var (res, seconds) = world.Run(game, ct => Control.WalkTo(game, new Vec(1300, 0, Z), within: 100, timeout: 20, ct: ct), 25);
        Assert.False(world.Fell);
        Assert.NotNull(res);
        Assert.False(res.Ok);
        Assert.Contains("drop", res.Why);
        Assert.True(seconds < 2);
    }

    [Test]
    public void Walk_to_never_walks_off_a_deep_drop()
    {
        var world = new World(new WorldSetup { Pits = [new Box(400, -5000, 900, 5000)] });
        var game = world.Game();
        var (res, _) = world.Run(game, ct => Control.WalkTo(game, new Vec(1300, 0, Z), within: 100, timeout: 20, ct: ct), 25);
        Assert.NotNull(res);
        Assert.False(res.Ok);
        Assert.False(world.Fell);
    }

    [Test]
    public void Walk_to_gives_up_soon_when_the_view_wont_turn()
    {
        var world = new World(new WorldSetup { Yaw = 180, ViewLocked = true });
        var game = world.Game();
        var (res, seconds) = world.Run(game, ct => Control.WalkTo(game, new Vec(1500, 0, Z), within: 100, timeout: 25, ct: ct), 30);
        Assert.NotNull(res);
        Assert.False(res.Ok);
        Assert.Contains("turn", res.Why);
        Assert.True(seconds < 4.0);
    }

    static WorldSetup Platform(double half, double yaw) => new()
    {
        Yaw = yaw,
        Pits =
        [
            new Box(half, -5000, 5000, 5000), new Box(-5000, -5000, -half, 5000), new Box(-half, half, half, 5000),
            new Box(-half, -5000, half, -half),
        ],
    };

    [Test]
    [Arguments(400, 0)]
    [Arguments(400, 180)]
    [Arguments(220, 90)]
    [Arguments(100, 0)]
    public void Keep_away_stays_on_a_platform(double half, double yaw)
    {
        foreach (var threat in new[] { new Vec(-150, 0, Z), new Vec(90, 120, Z) })
        {
            var world = new World(Platform(half, yaw));
            var game = world.Game();
            var (res, _) = world.Run(game, ct => Control.KeepAway(game, threat, timeout: 6, ct: ct), 10);
            Assert.False(world.Fell, $"threat {threat}: {res?.Why} at {world.Pos}");
            Assert.False(res!.Ok);
            if (half > 200)
                Assert.True(world.Travelled > 50, $"threat {threat}: {world.Travelled}");
            else
                Assert.Equal("no way out: drops or walls on every way away from it", res.Why);
        }
    }

    [Test]
    public void Python_random_gives_upstreams_numbers()
    {
        var rnd = new PyRandom(0);
        Assert.Equal(0.8444218515250481, rnd.NextDouble());
        Assert.Equal(0.7579544029403025, rnd.NextDouble());
    }
}
