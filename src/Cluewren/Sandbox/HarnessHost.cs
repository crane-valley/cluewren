using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cluewren.Decisions;
using Cluewren.Kit;

namespace Cluewren.Sandbox;

public sealed record HostOptions(IGameLink Link, string RunFolder)
{
    public IDecisionRelay? Decider { get; init; }

    public string? ProjectFolder { get; init; }

    public Action<string>? Say { get; init; }

    public int MaxDecisions { get; init; } = 5000;

    public long MemoryLimitBytes { get; init; } = 2L << 30;

    public SandboxMode Mode { get; init; } = SandboxMode.Auto;

    public double ProbeSeconds { get; init; } = 120;

    public IEpisodeRecorder? Recorder { get; init; }

    public HeldEvents? Before { get; init; }

    public static HeldEvents HoldBefore(IGameLink link) => new(link, most: 1000);
}

public sealed record ProbeResult(string Text, string Sandbox, IReadOnlyList<CompileProblem> Problems)
{
    public bool Compiled => Problems.Count == 0;
}

public sealed record HarnessResult(string Text, bool Played, int Episode, string? Reason, string? State, string? Note,
    int Decisions, string Summary, string Sandbox, IReadOnlyList<CompileProblem> Problems, JsonElement? Stats);

public sealed class HarnessHost : IAsyncDisposable
{
    public const double MinEpisode = 5;
    public const double MaxEpisode = 360;
    const int MaxOutput = 12000;
    const int MaxSummary = 14000;

    readonly HostOptions _options;
    readonly IGameLink _link;
    readonly Game _game;
    readonly HarnessCompiler _compiler;
    readonly string _runFolder;
    readonly string _harness;
    readonly string? _lib;
    readonly Action<string> _say;
    readonly SemaphoreSlim _one = new(1, 1);
    // Under one lock: a stop and a call that is just getting its child must each see what the other did.
    readonly Lock _stopping = new();
    SandboxSession? _running;
    bool _stopAsked;
    bool _contained;
    FileStream? _claim;
    string? _downgrade;
    // Apart from _downgrade, which sends every later child to a plain process: a missing CPU ceiling is no reason to.
    string? _uncapped;
    string? _progress;
    string? _logOmits;
    HeldEvents? _before;
    int _episodes, _played, _mostDecisions, _decisions, _writesAfterPlay;
    bool _pawnSeen;

    public HarnessHost(HostOptions options)
    {
        _options = options;
        _before = options.Before;
        _link = options.Link;
        _game = new Game(_link);
        _runFolder = Path.GetFullPath(options.RunFolder);
        Directory.CreateDirectory(Path.Combine(_runFolder, "work"));
        _compiler = new HarnessCompiler(_runFolder);
        _harness = Path.Combine(_runFolder, "harness.cs");
        var lib = Path.Combine(Path.GetFullPath(options.ProjectFolder ?? _runFolder), "lib.cs");
        _lib = lib;
        _say = options.Say ?? _link.Status;
    }

    public string Sandbox { get; private set; } = "";

    public string? SandboxNote => _downgrade;

    public int Episodes => _episodes;

    public int MostDecisions => _mostDecisions;

    public int DecisionsSpent => Volatile.Read(ref _decisions);

    public List<JsonObject> Writes { get; } = [];

    public string? Level => _game.Level;

    public Game Game => _game;

    ChildSpec Spec() => new(ChildRuntime.Dotnet(), Path.Combine(ChildRuntime.Materialize(), "Cluewren.Child.dll"),
        _runFolder, _options.MemoryLimitBytes);

    bool SpendDecision() => Interlocked.Increment(ref _decisions) <= _options.MaxDecisions;

    async Task<SandboxSession> Attach(ISandboxProcess process, NoGameLink? preflight, CancellationToken ct)
    {
        SandboxSession? session = null;
        try
        {
            var log = Path.Combine(_runFolder, "sandbox.log");
            session = preflight is null
                ? new SandboxSession(process, _link, _options.Decider, SpendDecision, _options.Recorder, _say, log)
                : new SandboxSession(process, preflight, null, () => false, null, _ => preflight.Status(""), log);
            session.Init(_runFolder, Path.Combine(_runFolder, "work"), _game.Level, Math.Max(0, _options.MaxDecisions - DecisionsSpent));
            if ((await session.Call("ping", null, 60, ct).ConfigureAwait(false)).GetString() != "pong")
                throw new SandboxException("the child didn't answer its first call");
            return session;
        }
        catch
        {
            if (session is null)
                process.Dispose();
            else
                session.Dispose();
            throw;
        }
    }

    async Task<SandboxSession> StartChild(CancellationToken ct, NoGameLink? preflight = null)
    {
        var spec = Spec();
        var mode = _downgrade is not null ? SandboxMode.Process : _options.Mode;
        if (OperatingSystem.IsWindows() && mode != SandboxMode.Process)
            _claim ??= WindowsContainer.Claim(_runFolder);
        var (process, note, uncapped) = SandboxStarter.Start(spec, mode, keepContained: _contained);
        Downgrade(note);
        _uncapped = uncapped;
        SandboxSession session;
        try
        {
            session = await Attach(process, preflight, ct).ConfigureAwait(false);
        }
        // Only while no contained child of this run has worked: after one has, what fails the next may be what harness
        // code left behind for it, and that must not buy a child without the container.
        catch (SandboxException e) when (_options.Mode == SandboxMode.Auto && process.Kind != "process" && !_contained)
        {
            Downgrade(SandboxStarter.Downgraded(e.Message));
            (var plain, _, _uncapped) = SandboxStarter.Start(spec, SandboxMode.Process);
            session = await Attach(plain, preflight, ct).ConfigureAwait(false);
        }
        Sandbox = session.Kind;
        _contained |= session.Kind != "process";
        return session;
    }

    // Also on stderr: the tool results carry the note to the agent, which may not pass it on to the user.
    void Downgrade(string? note)
    {
        if (note is null || _downgrade is not null)
            return;
        _downgrade = note;
        Console.Error.WriteLine($"cluewren: {_runFolder}: {note}");
    }

    string WithNote(string text) =>
        string.Concat(new[] { _downgrade, _uncapped }.OfType<string>().Select(note => $"Note: {note}\n")) + text;

    public static string LengthNote(double given, double asked, string why) =>
        string.Create(CultureInfo.InvariantCulture, $"seconds: {given:0.#}, not {asked:0.#} ({why}).\n");

    static string Cut(string text, int length) =>
        text.Length <= length ? text
            : text[..(length / 2)] + $"\n... ({text.Length - length} characters cut) ...\n" + text[^(length / 2)..];

    static string? Save(string path, string source)
    {
        try
        {
            File.WriteAllText(path, source);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"Note: {Path.GetFileName(path)} couldn't be saved: {e.Message}\n";
        }
    }

    void Keep(JsonElement value)
    {
        if (!value.TryGetProperty("writes", out var writes))
            return;
        foreach (var write in writes.EnumerateArray())
            if (JsonNode.Parse(write.GetRawText()) is JsonObject node)
                Writes.Add(node);
    }

    async Task Abandon(SandboxSession session)
    {
        session.Dispose();
        try
        {
            _game.ReleaseAll();
            await _game.Pause(true).ConfigureAwait(false);
        }
        catch (Exception e) when (e is GameException or GameDisconnectedException or OperationCanceledException)
        {
        }
    }

    public async Task<ProbeResult> ProbeAsync(string code, CancellationToken ct = default, double? seconds = null,
        bool keepRunning = false)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var compiled = _compiler.CompileProbe(code, _lib);
            if (!compiled.Ok)
                return new ProbeResult(WithNote("The probe doesn't compile:\n" + compiled.ProblemText), Sandbox, compiled.Problems);
            var limit = seconds ?? _options.ProbeSeconds;
            var args = new Dictionary<string, object?>
            {
                ["assembly"] = compiled.Assembly, ["type"] = compiled.Type, ["method"] = compiled.Method, ["seconds"] = limit,
                ["keep_running"] = keepRunning, ["max_output"] = MaxOutput,
            };
            if (code.Contains("CheckHarness", StringComparison.Ordinal))
            {
                var harness = _compiler.CompileHarness(_harness, _lib);
                if (harness.Ok)
                    args["harness"] = new Dictionary<string, object?> { ["assembly"] = harness.Assembly, ["type"] = harness.Type };
                else
                    args["harness_problem"] = "The harness doesn't load:\n" + harness.ProblemText;
            }
            var session = await StartChild(ct).ConfigureAwait(false);
            var stopAsked = Running(session);
            try
            {
                if (stopAsked)
                    return new ProbeResult(WithNote(StoppedEarly), Sandbox, []);
                var value = await session.Call("probe", args, limit + 30, ct).ConfigureAwait(false);
                Keep(value);
                var text = value.GetProperty("text").GetString() ?? "";
                return new ProbeResult(WithNote(Cut(text.Length > 0 ? text : "(no output)", MaxOutput) + session.RefusedInputs),
                    Sandbox, []);
            }
            catch (SandboxException e)
            {
                return new ProbeResult(WithNote($"The sandbox failed: {e.Message}"), Sandbox, []);
            }
            finally
            {
                Idle(forget: false);
                await Abandon(session).ConfigureAwait(false);
            }
        }
        finally
        {
            Idle(forget: true);
            _one.Release();
        }
    }

    public async Task<string> CheckHarnessAsync(double seconds = Runtime.CheckSeconds, bool restart = true,
        IReadOnlyList<string>? only = null, CancellationToken ct = default)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var compiled = _compiler.CompileHarness(_harness, _lib);
            if (!compiled.Ok)
                return WithNote("The harness doesn't load:\n" + compiled.ProblemText);
            var session = await StartChild(ct).ConfigureAwait(false);
            var stopAsked = Running(session);
            try
            {
                if (stopAsked)
                    return WithNote(StoppedEarly);
                var value = await session.Call("check", new Dictionary<string, object?>
                {
                    ["assembly"] = compiled.Assembly, ["type"] = compiled.Type, ["seconds"] = seconds, ["restart"] = restart,
                    ["only"] = only,
                }, Runtime.CheckMaxOptions * (seconds * 3 + 10) + 90, ct).ConfigureAwait(false);
                Keep(value);
                return WithNote((value.GetProperty("text").GetString() ?? "") + session.RefusedInputs);
            }
            catch (SandboxException e)
            {
                return WithNote($"The sandbox failed: {e.Message}");
            }
            finally
            {
                Idle(forget: false);
                await Abandon(session).ConfigureAwait(false);
            }
        }
        finally
        {
            Idle(forget: true);
            _one.Release();
        }
    }

    async Task ReadLogOmitsAsync(CancellationToken ct)
    {
        if (_logOmits is not null)
            return;
        try
        {
            _logOmits = (await _game.Context(ct: ct).ConfigureAwait(false))["log_omits"].Text ?? "";
        }
        catch (Exception e) when (e is GameException or GameDisconnectedException)
        {
        }
    }

    HarnessResult NoEpisode(string text, IReadOnlyList<CompileProblem>? problems = null) =>
        new(WithNote(text), false, _episodes, null, null, null, 0, "", Sandbox, problems ?? [], null);

    public async Task<HarnessResult> RunHarnessAsync(double seconds, bool restart = true, double? framesFps = null,
        CancellationToken ct = default)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_harness))
                return NoEpisode("harness.cs doesn't exist yet: write it first.");
            var compiled = _compiler.CompileHarness(_harness, _lib);
            if (!compiled.Ok)
                return NoEpisode("The harness doesn't load:\n" + compiled.ProblemText, compiled.Problems);
            var asked = seconds;
            seconds = Math.Clamp(asked, MinEpisode, MaxEpisode);
            var length = seconds == asked ? ""
                : LengthNote(seconds, asked, string.Create(CultureInfo.InvariantCulture, $"an episode is {MinEpisode} to {MaxEpisode} s"));
            if (!restart)
            {
                foreach (var write in Writes.Skip(_writesAfterPlay))
                    if (write["probe"] is not null)
                        write["in_play"] = true;
            }
            JsonElement? progress = null;
            if (!restart && _progress is not null)
            {
                using var saved = JsonDocument.Parse(_progress);
                progress = saved.RootElement.Clone();
            }
            await ReadLogOmitsAsync(ct).ConfigureAwait(false);
            var session = await StartChild(ct).ConfigureAwait(false);
            var n = ++_episodes;
            _played++;
            session.Episode = n;
            var stopAsked = Running(session);
            var numberTakenBack = false;
            using var stop = ct.Register(() => session.StopWithin(StopGrace));
            try
            {
                if (stopAsked)
                {
                    _episodes--;
                    _played--;
                    numberTakenBack = true;
                    return NoEpisode(StoppedEarly);
                }
                // Play that goes on from where it is begins here, before any harness code runs; one that starts the level
                // over begins when the session sees the restart answered.
                if (!restart)
                    _options.Recorder?.Begin(n);
                var value = await session.Call("run_harness", new Dictionary<string, object?>
                {
                    ["assembly"] = compiled.Assembly, ["type"] = compiled.Type, ["n"] = n, ["seconds"] = seconds,
                    ["restart"] = restart, ["pawn_seen"] = _pawnSeen, ["most_decisions"] = _mostDecisions,
                    ["progress"] = progress, ["frames_fps"] = framesFps, ["before"] = Earlier(),
                }, seconds * 3 + 150, CancellationToken.None).ConfigureAwait(false);
                Keep(value);
                var note = value.GetProperty("text").GetString() ?? "";
                if (!value.GetProperty("played").GetBoolean())
                {
                    if (!value.GetProperty("started").GetBoolean())
                    {
                        _episodes--;
                        _played--;
                        numberTakenBack = true;
                    }
                    return NoEpisode(note + session.RefusedInputs);
                }
                _before?.Dispose();
                _before = null;
                var unsaved = Save(Path.Combine(_runFolder, $"harness{n}.cs"), compiled.Source!);
                // The report's gate rests on this number, so it is no more than the decisions this process saw answered.
                var decisions = Math.Min(value.GetProperty("decisions").GetInt32(), session.DecisionsServed);
                _mostDecisions = Math.Max(_mostDecisions, decisions);
                _pawnSeen = value.GetProperty("pawn_seen").GetBoolean();
                _progress = value.GetProperty("progress").GetRawText();
                _writesAfterPlay = Writes.Count;
                var summary = value.GetProperty("summary").GetString() ?? "";
                var state = value.GetProperty("state").GetString();
                return new HarnessResult(
                    WithNote(note + unsaved + length
                        + $"Episode {n} (work/trace{n}.jsonl{(unsaved is null ? $"; harness saved as harness{n}.cs" : "")})\n"
                        + Cut(summary, MaxSummary)
                        + (string.IsNullOrEmpty(_logOmits) ? "" : $"\nNot in the game's error log: {_logOmits}.")
                        + session.RefusedInputs),
                    true, n, value.GetProperty("reason").GetString(), state, value.GetProperty("note").GetString(),
                    decisions, summary, Sandbox, [], value.GetProperty("stats"));
            }
            catch (SandboxException e)
            {
                return NoEpisode($"The sandbox failed: {e.Message}");
            }
            finally
            {
                // The episode's pictures reach to here, whatever end the harness marked before it stopped playing.
                _options.Recorder?.End(n);
                Idle(forget: false);
                await Abandon(session).ConfigureAwait(false);
                // After the session is gone: nothing it still had under way can mark this number again.
                if (numberTakenBack)
                    _options.Recorder?.Forget(n);
            }
        }
        finally
        {
            Idle(forget: true);
            _one.Release();
        }
    }

    // StartMap is the harness's own code: it is read in the child, and the harness is never made in this process.
    public async Task<(string? StartMap, string? Problem)> StartMapAsync(CancellationToken ct = default)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_harness))
                return (null, "harness.cs doesn't exist yet: write it first.");
            var compiled = _compiler.CompileHarness(_harness, _lib);
            if (!compiled.Ok)
                return (null, "The harness doesn't load:\n" + compiled.ProblemText);
            var unreachable = new NoGameLink();
            var session = await StartChild(ct, unreachable).ConfigureAwait(false);
            try
            {
                var value = await session.Call("start_map", new Dictionary<string, object?>
                {
                    ["assembly"] = compiled.Assembly, ["type"] = compiled.Type,
                }, 60, ct).ConfigureAwait(false);
                if (unreachable.Tried)
                    return (null, "The harness doesn't load: it tried to reach the game before the run started.");
                if (value.TryGetProperty("problem", out var problem) && problem.GetString() is { } text)
                    return (null, text);
                return (value.TryGetProperty("start_map", out var map) && map.ValueKind == JsonValueKind.String
                    ? map.GetString() : null, null);
            }
            finally
            {
                session.Dispose();
            }
        }
        finally
        {
            _one.Release();
        }
    }

    public static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(15);

    // Kept for a call still compiling or starting its child: it has nothing running yet to stop.
    public void EndEpisode()
    {
        SandboxSession? running;
        lock (_stopping)
        {
            _stopAsked = true;
            running = _running;
        }
        running?.StopWithin(StopGrace);
    }

    bool Running(SandboxSession session)
    {
        lock (_stopping)
        {
            _running = session;
            return _stopAsked;
        }
    }

    void Idle(bool forget)
    {
        lock (_stopping)
        {
            _running = null;
            if (forget)
                _stopAsked = false;
        }
    }

    public void ForgetStop() => Idle(forget: true);

    const string StoppedEarly = "Stopped before it began.";

    public async Task<string> SnapshotAsync(CancellationToken ct = default)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        var seen = new Dictionary<string, object?>();
        try
        {
            await _game.Pause(false, ct).ConfigureAwait(false);
            var p = await _game.Pose(ct).ConfigureAwait(false);
            seen["player"] = new Dictionary<string, object?>
            {
                ["pawn"] = await _game.Pawn(ct).ConfigureAwait(false), ["at"] = p.At.Rounded(), ["yaw"] = Fmt.Round(p.Yaw),
                ["pitch"] = Fmt.Round(p.Pitch), ["speed"] = Fmt.Round(p.Velocity.Length),
            };
            var view = await _game.View(new Dictionary<string, object?> { ["max_count"] = 16, ["max_distance"] = 4000 }, ct)
                .ConfigureAwait(false);
            string[] kept = ["name", "class", "distance", "screen_x", "screen_y", "label"];
            seen["visible"] = view["visible"].Items.Select(thing => kept.Where(key => !thing[key].IsNull)
                .ToDictionary(key => key, key => (object?)thing[key])).ToList();
            seen["held"] = view["held"].Items.Select(thing => thing["name"].Text).ToList();
            seen["body"] = new[] { "on_ground", "falling", "crouched" }.ToDictionary(key => key, key => (object?)view["body"][key]);
            seen["screen"] = await _game.Screen(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is GameException or GameDisconnectedException)
        {
            seen["error"] = $"{e.GetType().Name}: {e.Message}";
        }
        finally
        {
            try
            {
                await _game.Pause(true).ConfigureAwait(false);
            }
            catch (Exception e) when (e is GameException or GameDisconnectedException)
            {
            }
            _one.Release();
        }
        return Cut(Fmt.Json(seen), 10000);
    }

    public async Task<string> OpeningAsync(CancellationToken ct = default)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        var seen = new Dictionary<string, object?>();
        async Task Part(string key, Func<Task<object?>> read)
        {
            try
            {
                seen[key] = await read().ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                seen[key] = $"(couldn't read: {e.GetType().Name}: {e.Message})";
            }
        }
        try
        {
            await _game.Pause(false, ct).ConfigureAwait(false);
            var context = await _game.Context(fresh: true, ct).ConfigureAwait(false);
            seen["level"] = context["world"].Text;
            seen["player"] = context["character"].Truthy ? context["character"].Text
                : "(no player pawn: a menu, a loading screen, dead?)";
            _logOmits = context["log_omits"].Text ?? "";
            if (_logOmits.Length > 0)
                seen["not_in_the_game_log"] = _logOmits;
            seen["game_time"] = context["game_time"].Number is { } time ? Fmt.Round(time, 1) : null;
            var controls = new Dictionary<string, object?>();
            foreach (var control in context["controls"].Items)
                controls[control["name"].Text ?? ""] = control["keys"].Strings();
            seen["controls"] = controls;
            if (context["input"]["notes"].Count > 0)
                seen["input_notes"] = context["input"]["notes"].Strings();
            if (context["character"].Truthy)
            {
                await Part("pose", async () =>
                {
                    var p = await _game.Pose(ct).ConfigureAwait(false);
                    return new Dictionary<string, object?>
                    {
                        ["at"] = p.At.Rounded(), ["yaw"] = Fmt.Round(p.Yaw), ["pitch"] = Fmt.Round(p.Pitch),
                        ["speed"] = Fmt.Round(p.Velocity.Length),
                    };
                }).ConfigureAwait(false);
                await Part("sees", async () =>
                {
                    var view = await _game.View(new Dictionary<string, object?> { ["max_count"] = 16, ["max_distance"] = 4000 }, ct)
                        .ConfigureAwait(false);
                    string[] kept = ["name", "class", "distance", "label"];
                    return new Dictionary<string, object?>
                    {
                        ["visible"] = view["visible"].Items.Select(thing => kept.Where(key => !thing[key].IsNull)
                            .ToDictionary(key => key, key => (object?)thing[key])).ToList(),
                        ["held"] = view["held"].Items.Select(thing => thing["name"].Text).ToList(),
                    };
                }).ConfigureAwait(false);
            }
            await Part("screen_texts", async () => (await _game.Screen(ct).ConfigureAwait(false)).Take(60)
                .ToDictionary(pair => pair.Key, pair => pair.Value)).ConfigureAwait(false);
            await Part("ui", async () =>
            {
                string[] kept = ["id", "kind", "label", "enabled"];
                return (await _game.Ui(ct).ConfigureAwait(false)).Take(40).Select(element => kept
                    .Where(key => !element[key].IsNull && element[key].Text != "")
                    .ToDictionary(key => key, key => (object?)element[key])).ToList();
            }).ConfigureAwait(false);
        }
        catch (Exception e) when (e is GameException or GameDisconnectedException)
        {
            seen["error"] = $"{e.GetType().Name}: {e.Message}";
        }
        finally
        {
            try
            {
                await _game.Pause(true).ConfigureAwait(false);
            }
            catch (Exception e) when (e is GameException or GameDisconnectedException)
            {
            }
            _one.Release();
        }
        return Cut(string.Join("\n", seen.Select(pair => $"{pair.Key}: {Fmt.Json(pair.Value)}")), 10000);
    }

    public async Task<string> RestartLevelAsync(string? level = null, CancellationToken ct = default)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var where = level is not null ? $" in {level}" : "";
            try
            {
                var ok = await _game.Restart(level, ct: ct).ConfigureAwait(false);
                await _game.Pause(true, ct).ConfigureAwait(false);
                if (level is not null)
                    _game.Level = level;
                return ok ? $"Restarted{where}." : $"Restarted{where}, but no player appeared within 20 s.";
            }
            catch (Exception e) when (e is GameException or GameDisconnectedException)
            {
                if (level is not null && e is GameException { Status: 404 } missing)
                    e = await LevelNames.ExplainAsync(_link, missing, level, ct).ConfigureAwait(false);
                return $"Restart failed: {e.Message}" + (level is not null ? $" (still playing {_game.Level ?? "the level it was"})" : "");
            }
        }
        finally
        {
            _one.Release();
        }
    }

    List<Dictionary<string, object?>> Earlier() =>
        [.. (_before?.SoFar() ?? []).Select(e => new Dictionary<string, object?>(e.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value))
        {
            ["when"] = "before the first episode",
        })];

    public ValueTask DisposeAsync()
    {
        _before?.Dispose();
        _running?.Dispose();
        _one.Dispose();
        if (OperatingSystem.IsWindows() && _claim is not null)
            WindowsContainer.Release(_claim, _runFolder);
        return default;
    }
}
