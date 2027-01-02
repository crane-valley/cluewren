class Check : Harness
{
    readonly List<string> wrong = [];
    int right;
    bool over;

    public Check()
    {
        Goal = "Check the plugin in the sample game";
        Tempo = 0;
        TickHz = 30;
    }

    void Is(string what, bool so)
    {
        if (so)
            right++;
        else
            wrong.Add(what);
    }

    async Task Refuses(string what, int status, Func<Task> ask)
    {
        try
        {
            await ask();
            wrong.Add($"{what}: not refused");
        }
        catch (GameException e)
        {
            Is($"{what}: {e.Message}", e.Status == status);
        }
    }

    static async Task<bool> Soon(Game game, Func<Task<bool>> so, double seconds = 5)
    {
        for (var end = game.T + seconds; game.T < end; await game.Tick())
            if (await so())
                return true;
        return false;
    }

    async Task<Result> Play(Game game)
    {
        try
        {
            await Steps(game);
        }
        catch (GameException e)
        {
            wrong.Add($"stopped: {e.Message}");
        }
        over = true;
        return new Result(wrong.Count == 0);
    }

    async Task Steps(Game game)
    {
        Task<bool> Reached() => Task.Run(async () => (await game.Get("Goal", "reached")).Truthy);

        var context = await game.Context(fresh: true);
        Is("the engine's name", context["engine"].Text == "taktvale");
        Is("the controls", context["controls"][0]["keys"].Strings().SequenceEqual(["W", "A", "S", "D"]));
        var levels = await game.Request("levels");
        Is("the levels", levels["levels"].Strings().SequenceEqual(["Right", "Left", "Above"]) && levels["playing"].Text is { });
        Is("the player", await game.Pawn() == "Mover" && game.NameOf("Goal") == "Goal");

        await game.Restart(map: "Right");
        var seen = (await game.View())["visible"].Items.Single();
        Is("the view", seen["path"].Text == "Goal" && seen["label"].Text == "a green triangle" && seen["screen_x"].Number > 0.5);
        Is("things by class", (await game.Actors("Triangle")).Count == 2);

        game.Hold("D");
        Is("a held key brings the player there", await Soon(game, Reached));
        game.Release("D");
        var at = await game.Loc("Mover");
        Is("the kit's frame", at.Y > 50 && Math.Abs(at.Z) < 1);

        await game.Restart(map: "left");
        Is("another level", (await game.Context(fresh: true))["world"].Text == "Left" && !await Reached());
        Is("a level starts over", (await game.Loc("Mover")).Y == 0);
        await game.Request("pointer", new Dictionary<string, object> { ["object"] = "Goal" });
        game.Press("LeftMouseButton");
        Is("a click where a thing is seen", await Soon(game, Reached));

        await game.Restart(map: "Left");
        await game.Request("pointer", new { world = await game.Loc("Goal") });
        game.Press("LeftMouseButton");
        Is("a click at a place in the world", await Soon(game, Reached));

        await game.Restart();
        Is("the level the run began in", (await game.Context(fresh: true))["world"].Text == "Right");
        game.Press("W");
        Is("a press is long enough to be seen", await Soon(game, async () => (await game.Loc("Mover")).Z > 1));

        await Refuses("a write", 403, async () => await game.Set("Goal", "reached", true, why: "to see it refused"));
        await Refuses("a call", 403, async () => await game.Call("Goal", "win"));
        await Refuses("an unknown property", 400, async () => await game.Get("Goal", "secret"));
        await Refuses("an unknown level", 404, async () => await game.Restart(map: "../Right"));
    }

    public override Task<Obs> Observe(Game game) => Task.FromResult(new Obs());

    public override List<Option> Options(Obs obs) => over ? [] : [new Option("check", "Check everything", (game, _) => Play(game)) { MaxSeconds = 60 }];

    public override Status Status(Obs obs) =>
        new Status(!over ? "running" : wrong.Count > 0 ? "failed" : "done", $"{right} passed, {wrong.Count} failed", new { wrong });
}
