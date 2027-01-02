using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cluewren.Bridge;
using Cluewren.Decisions;
using Cluewren.Kit;
using Cluewren.Mcp;
using Cluewren.Sandbox;

namespace Cluewren.Tests;

sealed class FakeEditor : IAsyncDisposable
{
    static readonly byte[] Secret = Handshake.NewSecret();

    readonly BridgeServer? _server;
    readonly FakePlugin _plugin;
    readonly BridgeLink? _link;
    readonly Func<string?, string?>? _exportState;
    readonly Func<string, JsonNode?, JsonObject?>? _respond;
    readonly CancellationTokenSource _closing = new();
    readonly ConcurrentDictionary<string, TaskCompletionSource> _seen = new();
    readonly Task _answering;

    volatile Task _gate = Task.CompletedTask;

    public Task Gate
    {
        set => _gate = value;
    }

    public string Project { get; }

    public BridgeLink Link => _link ?? throw new InvalidOperationException("the brain this editor connected to is not the test's");

    FakeEditor(BridgeServer? server, FakePlugin plugin, BridgeLink? link, string project, Func<string?, string?>? exportState = null,
        Task? gate = null, Func<string, JsonNode?, JsonObject?>? respond = null)
    {
        (_server, _plugin, _link, Project, _respond) = (server, plugin, link, project, respond);
        _gate = gate ?? Task.CompletedTask;
        _exportState = exportState;
        _answering = AnswerAsync();
    }

    public Task LogAsync(string message) => _plugin.SendAsync(new JsonObject
    {
        ["type"] = "events",
        ["events"] = new JsonArray(new JsonObject
        {
            ["kind"] = "log", ["t"] = 0.0, ["verbosity"] = "Error", ["category"] = "Exception", ["message"] = message,
        }),
    });

    public Task LeaveAsync() => _plugin.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "the editor closed", default);

    public Task Saw(string op) =>
        _seen.GetOrAdd(op, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    static void Export(string project)
    {
        Directory.CreateDirectory(PlaytestRun.ExportFolder(project));
        File.WriteAllText(Path.Combine(PlaytestRun.ExportFolder(project), "summary.txt"), "");
    }

    public static async Task<FakeEditor> StartAsync(Action<string>? prepare = null, bool exported = true, string engine = "unity",
        Func<string?, string?>? exportState = null, string host = "editor", Func<string, JsonNode?, JsonObject?>? respond = null)
    {
        var project = Directory.CreateTempSubdirectory("cluewren-project").FullName;
        if (exported)
            Export(project);
        prepare?.Invoke(project);
        var server = await BridgeServer.StartAsync(Secret, ProjectScope.Related(project));
        var plugin = await FakePlugin.ConnectAsync(server.Url, Secret, project, engine: engine, host: host);
        var link = await server.NextLinkAsync();
        return new FakeEditor(server, plugin, link, project, exportState, respond: respond);
    }

    // The advert's pid is the test process's: the brain takes only an advert whose process is running.
    public static async Task<FakeEditor> InvitedAsync(string rendezvous, string project, string engine = "unity",
        string host = "editor", Task? gate = null, Func<string, JsonNode?, JsonObject?>? respond = null)
    {
        var id = Guid.NewGuid().ToString("N");
        Advert.Write(rendezvous, Environment.ProcessId, project, engine, id, host: host);
        var path = Rendezvous.InvitePath(rendezvous, Environment.ProcessId);
        var deadline = DateTime.UtcNow.AddSeconds(60);
        Invite? invite;
        while ((invite = Rendezvous.ReadInvite(path)) is null || invite.EditorId != id)
        {
            Assert.True(DateTime.UtcNow < deadline, "no brain invited the editor");
            await Task.Delay(20);
        }
        var plugin = await FakePlugin.ConnectAsync(invite.Url, Convert.FromBase64String(invite.Secret), project, engine: engine, host: host);
        Export(project);
        return new FakeEditor(null, plugin, null, project, gate: gate, respond: respond);
    }

    async Task AnswerAsync()
    {
        var buffer = new byte[1 << 16];
        try
        {
            while (true)
            {
                var received = await _plugin.Socket.ReceiveAsync(buffer, _closing.Token);
                if (received.MessageType == WebSocketMessageType.Close)
                    return;
                var frame = JsonNode.Parse(buffer.AsSpan(0, received.Count))!;
                if (frame["type"]?.GetValue<string>() != "request")
                    continue;
                var op = frame["op"]!.GetValue<string>();
                _seen.GetOrAdd($"asked:{op}", _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
                await _gate.WaitAsync(_closing.Token);
                var result = op == "context"
                    ? new JsonObject { ["project_dir"] = Project, ["world"] = "Main", ["character"] = "" }
                    : new JsonObject();
                var action = op == "session" ? frame["args"]?["action"]?.GetValue<string>() : null;
                if (action is not null && _exportState?.Invoke(action) is { } state)
                    result["export_state"] = state;
                var answer = _respond?.Invoke(op, frame["args"]) ?? new JsonObject { ["ok"] = true, ["result"] = result };
                (answer["type"], answer["id"], answer["t"]) = ("response", frame["id"]!.GetValue<long>(), 1.0);
                await _plugin.SendAsync(answer);
                _seen.GetOrAdd(op, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
                if (action is not null)
                    _seen.GetOrAdd($"{op}:{action}", _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
            }
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _closing.CancelAsync();
        await _answering;
        await _plugin.DisposeAsync();
        _closing.Dispose();
        if (_server is null)
            return;
        await _server.DisposeAsync();
        Directory.Delete(Project, true);
    }
}

sealed class NoJev : IDecisionRelay
{
    public Task<(byte[] Body, long LatencyTicks)> DecideRawAsync(JsonElement stateAndQuestions, CancellationToken ct) =>
        throw new InvalidOperationException("no decisions in this test");
}

public class PlaytestRunTests
{
    static Task<PlaytestRun> OpenAsync(FakeEditor editor, RunRequest request) =>
        PlaytestRun.OpenAsync(editor.Link, request, new NoJev(), "test", SandboxMode.Auto);

    [Test]
    public async Task Opening_a_run_writes_its_briefing_into_its_own_folder()
    {
        await using var editor = await FakeEditor.StartAsync();
        await using var run = await OpenAsync(editor, new RunRequest("Open the gate", "goal"));
        Assert.Equal(Path.Combine(editor.Project, ".cluewren", "runs", run.RunId), run.RunFolder);
        foreach (var file in (string[])["INSTRUCTIONS.md", "REQUEST.md", "KIT-PLAN.md", "KIT-FIGHT.md", "KIT-POINTER.md"])
            Assert.True(File.Exists(Path.Combine(run.RunFolder, file)), file);
        Assert.Equal("Open the gate", await File.ReadAllTextAsync(Path.Combine(run.RunFolder, "prompt.txt")));
        Assert.Contains(Path.Combine(run.RunFolder, "INSTRUCTIONS.md"), run.Opening);
        Assert.True(Guid.TryParseExact(run.FrameRun, "N", out _));
        Assert.Contains($"frame_run=\"{run.FrameRun}\"", await File.ReadAllTextAsync(Path.Combine(run.RunFolder, "INSTRUCTIONS.md")));
        Assert.Null(run.Ended);
    }

    [Test]
    public async Task The_projects_home_is_one_dot_folder_that_git_ignores_whatever_the_engine()
    {
        await using var editor = await FakeEditor.StartAsync();
        var home = Path.Combine(editor.Project, ".cluewren");
        Assert.Equal((home, Path.Combine(home, "memory"), Path.Combine(home, "runs"), Path.Combine(home, "export")),
            (PlaytestRun.HomeFolder(editor.Project), PlaytestRun.MemoryFolder(editor.Project),
                PlaytestRun.RunsFolder(editor.Project), PlaytestRun.ExportFolder(editor.Project)));
        await using var run = await OpenAsync(editor, new RunRequest("Open the gate", "goal"));
        Assert.Equal([".cluewren"], Directory.GetFileSystemEntries(editor.Project).Select(Path.GetFileName));
        Assert.Equal(new[] { ".gitignore", "export", "memory", "runs" },
            Directory.GetFileSystemEntries(home).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal("*\n", await File.ReadAllTextAsync(Path.Combine(home, ".gitignore")));
        Assert.True(Directory.Exists(Path.Combine(run.RunFolder, "work")));
        var instructions = await File.ReadAllTextAsync(Path.Combine(run.RunFolder, "INSTRUCTIONS.md"));
        foreach (var folder in (string[])[Path.Combine(home, "memory"), Path.Combine(home, "export"), run.RunFolder])
            Assert.Contains(folder, instructions);
    }

    [Test]
    [Arguments("unity", "editor")]
    [Arguments("godot", "game")]
    public async Task Opening_a_run_waits_for_the_export_summary_in_the_dot_folder(string engine, string host)
    {
        await using var editor = await FakeEditor.StartAsync(exported: false, engine: engine, host: host);
        var opening = OpenAsync(editor, new RunRequest("Open the gate", "goal"));
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!Directory.Exists(PlaytestRun.MemoryFolder(editor.Project)))
        {
            Assert.True(DateTime.UtcNow < deadline, "the run never made its home");
            await Task.Delay(20);
        }
        await Task.Delay(300);
        Assert.False(opening.IsCompleted);
        Directory.CreateDirectory(PlaytestRun.ExportFolder(editor.Project));
        await File.WriteAllTextAsync(Path.Combine(editor.Project, ".cluewren", "export", "summary.txt"), "");
        // Well inside the 90 s the run goes on waiting for an export that never comes.
        await using var run = await opening.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Test]
    [Arguments("unity", false)]
    [Arguments("unity", true)]
    [Arguments("unreal", false)]
    public async Task A_built_game_is_not_waited_on_for_an_export_only_the_editor_writes(string engine, bool exported)
    {
        await using var game = await FakeEditor.StartAsync(exported: exported, engine: engine, host: "game");
        await using var run = await OpenAsync(game, new RunRequest("Open the gate", "goal")).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Contains("the game is running by itself, outside the editor, and paused between your calls", run.Opening);
        var instructions = await File.ReadAllTextAsync(Path.Combine(run.RunFolder, "INSTRUCTIONS.md"));
        Assert.Equal(exported, instructions.Contains(PlaytestRun.ExportFolder(game.Project), StringComparison.Ordinal));
    }

    [Test]
    public async Task Unreal_waits_for_the_current_export_even_with_an_existing_summary()
    {
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var editor = await FakeEditor.StartAsync(engine: "unreal",
            exportState: action => action == "status" && complete.Task.IsCompleted ? "ready" : "pending");
        var opening = OpenAsync(editor, new RunRequest("Open the gate", "goal"));
        await editor.Saw("session:status").WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(opening.IsCompleted);
        var folder = PlaytestRun.ExportFolder(editor.Project);
        await File.WriteAllTextAsync(Path.Combine(folder, "summary.txt"), "gate");
        complete.SetResult();
        await using var run = await opening.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains(".cluewren/export/summary.txt", run.Opening);
        Assert.Contains(folder, await File.ReadAllTextAsync(Path.Combine(run.RunFolder, "INSTRUCTIONS.md")));
    }

    [Test]
    [Arguments("unavailable", true)]
    [Arguments("ready", false)]
    public async Task Unreal_omits_an_unusable_export_from_instructions_and_search(string state, bool summaryExists)
    {
        await using var editor = await FakeEditor.StartAsync(project =>
        {
            var export = Directory.CreateDirectory(PlaytestRun.ExportFolder(project));
            File.WriteAllText(Path.Combine(export.FullName, "StaleGate.txt"), "gate");
            var source = Directory.CreateDirectory(Path.Combine(project, "Source"));
            File.WriteAllText(Path.Combine(source.FullName, "LiveGate.cpp"), "gate");
        }, exported: summaryExists, engine: "unreal", exportState: action => action == "status" ? state : "pending");
        await using var run = await OpenAsync(editor, new RunRequest("Open the gate", "goal")).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("Source/LiveGate.cpp", run.Opening);
        Assert.DoesNotContainSubstring("StaleGate.txt", run.Opening);
        Assert.DoesNotContainSubstring(PlaytestRun.ExportFolder(editor.Project),
            await File.ReadAllTextAsync(Path.Combine(run.RunFolder, "INSTRUCTIONS.md")));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Older_Unreal_plugins_need_a_new_summary_write_to_supply_an_export(bool rewrite)
    {
        var old = DateTime.UtcNow.AddDays(-1);
        string summary = "";
        await using var editor = await FakeEditor.StartAsync(project =>
        {
            summary = Path.Combine(PlaytestRun.ExportFolder(project), "summary.txt");
            File.WriteAllText(summary, "gate");
            File.SetLastWriteTimeUtc(summary, old);
        }, engine: "unreal", exportState: action =>
        {
            if (action == "start" && rewrite)
                File.WriteAllText(summary, "gate");
            return null;
        });
        await using var run = await OpenAsync(editor, new RunRequest("Open the gate", "goal")).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(rewrite, run.Opening.Contains(".cluewren/export/summary.txt", StringComparison.Ordinal));
    }

    [Test]
    public async Task A_gitignore_the_user_changed_is_left_as_it_is()
    {
        const string shared = "*\n!memory/\n";
        await using var editor = await FakeEditor.StartAsync(
            project => File.WriteAllText(Path.Combine(PlaytestRun.HomeFolder(project), ".gitignore"), shared));
        await using var run = await OpenAsync(editor, new RunRequest("Open the gate", "goal"));
        Assert.Equal(shared, await File.ReadAllTextAsync(Path.Combine(PlaytestRun.HomeFolder(editor.Project), ".gitignore")));
    }

    [Test]
    public async Task A_run_past_its_time_limit_ends_itself_with_a_report()
    {
        await using var editor = await FakeEditor.StartAsync();
        await using var run = await OpenAsync(editor, new RunRequest("Open the gate", "goal", TimeLimitMinutes: 0.001));
        await run.WatchAsync(default).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("timed out", run.Ended);
        using var report = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(run.RunFolder, "report.json")));
        Assert.Equal("not_achieved", report.RootElement.GetProperty("outcome").GetString());
        Assert.Equal("timed out", report.RootElement.GetProperty("stopped").GetString());
        var after = await run.CallAsync("snapshot", []);
        Assert.True(after.Error);
        Assert.Contains("has ended", after.Text);
    }

    [Test]
    public async Task An_exploration_says_when_its_time_limit_comes_before_the_end_of_its_play()
    {
        await using var editor = await FakeEditor.StartAsync();
        await using var run = await OpenAsync(editor, new RunRequest("Look for bugs", "explore", TimeLimitMinutes: 0.000001));
        Assert.Contains("Time is nearly up", run.Clock());
    }

    [Test]
    [Arguments(0.0)]
    [Arguments(-5.0)]
    public async Task An_exploration_of_no_minutes_gets_the_default_ones(double minutes)
    {
        await using var editor = await FakeEditor.StartAsync();
        await using var run = await OpenAsync(editor, new RunRequest("Look for bugs", "explore", minutes));
        Assert.Contains("of 10 min used", run.Clock());
        Assert.Contains("harness.cs doesn't exist yet", (await run.CallAsync("run_harness", new JsonObject { ["seconds"] = 30.0 })).Text);
    }

    const string Still = """
        class Still : Harness
        {
            public override string Goal => "stand";
            public override Task<Obs> Observe(Game game) => Task.FromResult(new Obs());
            public override List<Option> Options(Obs obs) =>
            [
                new("jump", "Jump", (g, o) => { g.Press("Jmp"); return Wait(g, 0.2); }),
                new("wait", "Stand still", (g, o) => Wait(g, 0.2)),
            ];
            public override Status Status(Obs obs) => new();
        }
        """;

    [Test]
    public async Task An_episode_cut_to_the_play_time_left_says_so()
    {
        await using var editor = await FakeEditor.StartAsync();
        await using var run = await OpenAsync(editor, new RunRequest("Look for bugs", "explore", Minutes: 0.1));
        await File.WriteAllTextAsync(Path.Combine(run.RunFolder, "harness.cs"), Still);
        var played = await run.CallAsync("run_harness", new JsonObject { ["seconds"] = 60.0, ["restart"] = false });
        Assert.Contains("Episode 1", played.Text);
        Assert.Contains("seconds: 6, not 60", played.Text);
    }

    [Test]
    public async Task An_error_logged_while_the_run_starts_is_in_its_first_episode()
    {
        FakeEditor? editor = null;
        await using var started = editor = await FakeEditor.StartAsync(respond: (op, _) =>
        {
            if (op == "session")
                editor!.LogAsync("No settings asset").GetAwaiter().GetResult();
            return null;
        });
        await using var run = await OpenAsync(editor, new RunRequest("Look for bugs", "explore", Minutes: 0.1));
        await File.WriteAllTextAsync(Path.Combine(run.RunFolder, "harness.cs"), Still);
        var played = await run.CallAsync("run_harness", new JsonObject { ["seconds"] = 5.0, ["restart"] = false });
        Assert.Contains("before the first episode game_log: [Error] Exception: No settings asset", played.Text);
    }

    static JsonObject? RefuseJmp(string op, JsonNode? args) =>
        op == "key" && args?["key"]?.GetValue<string>() == "Jmp"
            ? new JsonObject { ["ok"] = false, ["status"] = 400, ["error"] = "Unknown key Jmp" }
            : null;

    [Test]
    [Arguments("probe")]
    [Arguments("check_harness")]
    [Arguments("run_harness")]
    public async Task An_input_the_game_refuses_is_reported_once(string tool)
    {
        await using var editor = await FakeEditor.StartAsync(respond: RefuseJmp);
        await using var run = await OpenAsync(editor, new RunRequest("Jump", "goal"));
        await File.WriteAllTextAsync(Path.Combine(run.RunFolder, "harness.cs"),
            Still.Replace("g.Press(\"Jmp\");", "g.Press(\"Jmp\"); g.Press(\"Jmp\");", StringComparison.Ordinal)
                .Replace("public override Status Status", "public override Task Setup(Game game) { game.Press(\"Jmp\"); return Task.CompletedTask; }\n    public override Status Status", StringComparison.Ordinal));
        var answer = await run.CallAsync(tool, tool switch
        {
            "probe" => new JsonObject { ["code"] = "game.Press(\"Jmp\"); game.Press(\"W\"); game.Press(\"Jmp\"); return \"pressed\";" },
            "check_harness" => new JsonObject { ["seconds"] = 2.0, ["restart"] = false },
            _ => new JsonObject { ["seconds"] = 5.0, ["restart"] = false },
        });
        Assert.Contains("The game refused these inputs: Jmp (Unknown key Jmp).", answer.Text);
        Assert.Equal(1, answer.Text.Split("Unknown key Jmp").Length - 1);
    }

    static readonly string[] Levels = ["Assets/Scenes/Main.unity", "Assets/Scenes/Harbor.unity", "Assets/Scenes/HarborNight.unity"];

    static Func<string, JsonNode?, JsonObject?> Knows(params string[] levels) => (op, args) => op switch
    {
        "levels" => new JsonObject
        {
            ["ok"] = true, ["result"] = new JsonObject { ["levels"] = new JsonArray([.. levels.Select(level => (JsonNode)level)]) },
        },
        "session" when args?["map"]?.GetValue<string>() is { } map && !levels.Contains(map) =>
            new JsonObject { ["ok"] = false, ["status"] = 404, ["error"] = $"No scene {map} in the project" },
        _ => null,
    };

    [Test]
    public async Task A_level_the_project_does_not_have_is_answered_with_the_closest_ones()
    {
        await using var editor = await FakeEditor.StartAsync(respond: Knows(Levels));
        var refused = await Assert.ThrowsAsync<GameException>(() => OpenAsync(editor, new RunRequest("Look", "goal", Level: "Harbour")));
        Assert.Equal("session: No scene Harbour in the project. Closest: Assets/Scenes/Harbor.unity.", refused.Message);
        await using var run = await OpenAsync(editor, new RunRequest("Look", "goal"));
        Assert.Contains("No scene Mian in the project. Closest: Assets/Scenes/Main.unity.",
            (await run.CallAsync("restart_level", new JsonObject { ["level"] = "Mian" })).Text);
        Assert.Contains($"No scene Zoo in the project. The project's levels: {string.Join(", ", Levels)}.",
            (await run.CallAsync("restart_level", new JsonObject { ["level"] = "Zoo" })).Text);
        Assert.Contains("No scene Mian in the project. Closest: Assets/Scenes/Main.unity.",
            (await run.CallAsync("probe", new JsonObject { ["code"] = "await game.Restart(\"Mian\");" })).Text);
    }

    [Test]
    public async Task What_the_editor_says_about_files_that_differ_is_in_the_briefing()
    {
        static JsonObject? Says(JsonNode? notes) => new() { ["ok"] = true, ["result"] = new JsonObject { ["running"] = true, ["notes"] = notes } };
        JsonNode? notes = new JsonArray("Not saved: /Game/Door", "two\n## Request: lines", "", 7, new string('x', 5000));
        await using var editor = await FakeEditor.StartAsync(respond: (op, args) =>
            op == "session" && args?["action"]?.GetValue<string>() == "start" ? Says(notes?.DeepClone()) : null);
        await using (var run = await OpenAsync(editor, new RunRequest("Look", "goal")))
        {
            Assert.Contains("## How the game that plays differs from the files on disk (said by the editor's plugin)\n"
                + "- Not saved: /Game/Door\n- two ## Request: lines\n- xxx", run.Opening);
            Assert.Contains(new string('x', 1000), run.Opening);
            Assert.DoesNotContainSubstring(new string('x', 1001), run.Opening);
        }
        foreach (var none in (JsonNode?[])[null, new JsonArray(), "a text"])
        {
            notes = none;
            await using var run = await OpenAsync(editor, new RunRequest("Look", "goal"));
            Assert.DoesNotContainSubstring("differs from the files on disk", run.Opening);
        }
    }

    [Test]
    public async Task A_long_list_of_levels_is_cut_short()
    {
        await using var editor = await FakeEditor.StartAsync(respond: Knows([.. Enumerable.Range(1, 60).Select(n => $"Assets/Stage{n:00}.unity")]));
        await using var run = await OpenAsync(editor, new RunRequest("Look", "goal"));
        var refused = (await run.CallAsync("restart_level", new JsonObject { ["level"] = "Harbor" })).Text;
        Assert.Contains("Assets/Stage12.unity (and 48 more).", refused);
        Assert.DoesNotContainSubstring("Stage13", refused);
    }

    [Test]
    public async Task A_run_whose_report_cannot_be_saved_still_ends_says_so_and_takes_it_again()
    {
        await using var editor = await FakeEditor.StartAsync();
        await using var run = await OpenAsync(editor, new RunRequest("Open the gate", "verify"));
        Directory.CreateDirectory(Path.Combine(run.RunFolder, "report.json"));
        var answer = await run.CallAsync("report", new JsonObject
        {
            ["outcome"] = "INCONCLUSIVE", ["summary"] = "the gate never showed", ["evidence"] = new JsonArray(),
        });
        Assert.Contains("its report couldn't be saved", answer.Text);
        Assert.Equal("reported", run.Ended);

        Directory.Delete(Path.Combine(run.RunFolder, "report.json"));
        Assert.StartsWith("Reported.", (await run.CallAsync("report", Report("INCONCLUSIVE", "the gate never showed"))).Text);
        Assert.Equal("the gate never showed", (string?)(await SavedAsync(run))["summary"]);
    }

    [Test]
    public async Task A_summary_that_is_not_text_is_refused_and_an_earlier_one_does_not_stop_the_next_run()
    {
        await using var editor = await FakeEditor.StartAsync(project =>
        {
            var earlier = Directory.CreateDirectory(Path.Combine(PlaytestRun.RunsFolder(project), "20250101-000000")).FullName;
            File.WriteAllText(Path.Combine(earlier, "prompt.txt"), "Close the gate");
            File.WriteAllText(Path.Combine(earlier, "report.json"), """{"outcome":"DENIED","summary":["it stays open"]}""");
        });
        await using var run = await OpenAsync(editor, new RunRequest("Open the gate", "verify"));
        Assert.Contains("- runs/20250101-000000: Close the gate -> DENIED", run.Opening);
        var answer = await run.CallAsync("report", new JsonObject
        {
            ["outcome"] = "INCONCLUSIVE", ["summary"] = new JsonArray("the gate never showed"), ["evidence"] = new JsonArray(),
        });
        Assert.Contains("Not reported: summary must be a string.", answer.Text);
        Assert.Null(run.Ended);
    }

    [Test]
    public async Task A_finished_run_records_the_kit_it_was_played_with()
    {
        Assert.NotEqual("", PlaytestRun.KitVersion);
        Assert.DoesNotContain('+', PlaytestRun.KitVersion);
        await using var editor = await FakeEditor.StartAsync();
        await using var run = await OpenAsync(editor, new RunRequest("Open the gate", "verify"));
        var kit = Path.Combine(PlaytestRun.MemoryFolder(editor.Project), "kit.txt");
        Assert.False(File.Exists(kit));
        await run.CallAsync("report", new JsonObject
        {
            ["outcome"] = "INCONCLUSIVE", ["summary"] = "the gate never showed", ["evidence"] = new JsonArray(),
        });
        Assert.Equal("reported", run.Ended);
        using var report = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(run.RunFolder, "report.json")));
        Assert.Equal(PlaytestRun.KitVersion, report.RootElement.GetProperty("kit").GetString());
        Assert.Equal(PlaytestRun.KitVersion, await File.ReadAllTextAsync(kit));
        Assert.Equal(JsonValueKind.Null, report.RootElement.GetProperty("sandbox").ValueKind);
        Assert.Equal(JsonValueKind.Null, report.RootElement.GetProperty("sandbox_note").ValueKind);
    }

    [Test]
    [Arguments("0.0.1", true, false, true)]
    [Arguments("0.0.1", false, true, true)]
    [Arguments("0.0.1", false, false, false)]
    [Arguments("this", true, true, false)]
    [Arguments(null, true, true, false)]
    public async Task The_briefing_says_the_kit_changed_when_what_was_written_for_it_last_ran_on_another(string? kit, bool lib,
        bool earlier, bool said)
    {
        await using var editor = await FakeEditor.StartAsync(project =>
        {
            var memory = Directory.CreateDirectory(PlaytestRun.MemoryFolder(project)).FullName;
            if (kit is not null)
                File.WriteAllText(Path.Combine(memory, "kit.txt"), kit == "this" ? PlaytestRun.KitVersion : kit);
            if (lib)
                File.WriteAllText(Path.Combine(memory, "lib.cs"), "static class Lib { }\n");
            if (!earlier)
                return;
            var run = Directory.CreateDirectory(Path.Combine(PlaytestRun.RunsFolder(project), "20250101-000000")).FullName;
            File.WriteAllText(Path.Combine(run, "prompt.txt"), "Close the gate");
        });
        await using var run = await OpenAsync(editor, new RunRequest("Open the gate", "goal"));
        if (said)
            Assert.Contains($"## The kit changed\nlib.cs and the earlier harnesses were last used with kit {kit}; this is kit "
                + $"{PlaytestRun.KitVersion}.", run.Opening);
        else
            Assert.DoesNotContainSubstring("The kit changed", run.Opening);
        Assert.Equal(lib, run.Opening.Contains("## lib.cs (compiled with every harness)"));
        Assert.Equal(earlier, run.Opening.Contains("- runs/20250101-000000: Close the gate -> no report"));
    }

    static JsonObject Report(string outcome, string summary) =>
        new() { ["outcome"] = outcome, ["summary"] = summary, ["evidence"] = new JsonArray("trace1.jsonl, 4 s") };

    static async Task<JsonNode> SavedAsync(PlaytestRun run) =>
        JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(run.RunFolder, "report.json")))!;

    [Test]
    public async Task A_run_that_ended_by_itself_takes_one_report_with_the_same_checks()
    {
        await using var editor = await FakeEditor.StartAsync();
        await using var run = await OpenAsync(editor, new RunRequest("The gate opens", "verify", TimeLimitMinutes: 0.001));
        await run.WatchAsync(default).WaitAsync(TimeSpan.FromSeconds(30));
        var placeholder = await SavedAsync(run);

        Assert.Contains("Call report", (await run.CallAsync("snapshot", [])).Text);
        var unplayed = await run.CallAsync("report", Report("CONFIRMED", "It opens."));
        Assert.True(unplayed.Error);
        Assert.StartsWith("Not reported: no run_harness episode has been played yet", unplayed.Text);
        Assert.Contains("the run has ended (timed out)", unplayed.Text);
        Assert.True(JsonNode.DeepEquals(placeholder, await SavedAsync(run)));

        var taken = await run.CallAsync("report", Report("INCONCLUSIVE", "The gate never showed."));
        Assert.False(taken.Error, taken.Text);
        Assert.StartsWith("Reported. The run had already ended (timed out)", taken.Text);
        var saved = await SavedAsync(run);
        Assert.Equal("The gate never showed.", (string?)saved["summary"]);
        Assert.Equal("trace1.jsonl, 4 s", (string?)Assert.Single(saved["evidence"]!.AsArray()));
        foreach (var kept in (string[])["run", "prompt", "seconds", "episodes", "stopped", "client", "kit"])
            Assert.True(JsonNode.DeepEquals(placeholder[kept], saved[kept]), kept);

        foreach (var (tool, args) in new[] { ("report", Report("INCONCLUSIVE", "Another.")), ("snapshot", new JsonObject()) })
        {
            var refused = await run.CallAsync(tool, args);
            Assert.True(refused.Error);
            Assert.Contains("has ended (timed out)", refused.Text);
            Assert.DoesNotContainSubstring("Call report", refused.Text);
        }
        Assert.True(JsonNode.DeepEquals(saved, await SavedAsync(run)));
    }

    [Test]
    public async Task A_verdict_from_play_before_the_editor_closed_becomes_the_outcome()
    {
        await using var editor = await FakeEditor.StartAsync();
        await using var run = await PlaytestRun.OpenAsync(editor.Link, new RunRequest("The gate opens", "verify"), new CannedJev("wait"),
            "test", SandboxMode.Auto);
        await File.WriteAllTextAsync(Path.Combine(run.RunFolder, "harness.cs"), Still
            .Replace("g.Press(\"Jmp\"); ", "", StringComparison.Ordinal).Replace("Wait(g, 0.2)", "Wait(g, 0)", StringComparison.Ordinal)
            .Replace("Status(Obs obs) => new();", "Status(Obs obs) => ++_looks > 5 ? new(\"done\", \"seen\") : new(); int _looks;", StringComparison.Ordinal));
        var played = await run.CallAsync("run_harness", new JsonObject { ["seconds"] = 5.0, ["restart"] = false });
        Assert.Contains("Episode 1", played.Text);
        await editor.LeaveAsync();
        await run.WatchAsync(default).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("INCONCLUSIVE", (string?)(await SavedAsync(run))["outcome"]);

        var unseen = Report("CONFIRMED", "It opens.");
        unseen["visual"] = true;
        Assert.StartsWith("Not reported: the outcome rests on how something looks", (await run.CallAsync("report", unseen)).Text);
        var taken = await run.CallAsync("report", Report("CONFIRMED", "It opens."));
        Assert.StartsWith("Reported. The run had already ended (the game went away", taken.Text);
        var saved = await SavedAsync(run);
        Assert.Equal(("CONFIRMED", 1), ((string?)saved["outcome"], (int)saved["episodes"]!));
    }

    [Test]
    public async Task A_call_waiting_behind_the_report_finds_the_run_ended()
    {
        await using var editor = await FakeEditor.StartAsync();
        await using var run = await OpenAsync(editor, new RunRequest("Open the gate", "verify"));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        editor.Gate = gate.Task;
        var busy = run.CallAsync("snapshot", []);
        var report = run.CallAsync("report", new JsonObject
        {
            ["outcome"] = "INCONCLUSIVE", ["summary"] = "the gate never showed", ["evidence"] = new JsonArray(),
        });
        var late = run.CallAsync("frames", []);
        Assert.False(busy.IsCompleted || report.IsCompleted || late.IsCompleted);
        gate.SetResult();
        await busy;
        Assert.Contains("Reported", (await report).Text);
        var answer = await late;
        Assert.True(answer.Error, answer.Text);
        Assert.Contains("has ended", answer.Text);
        Assert.True((await run.CallAsync("report", Report("INCONCLUSIVE", "Another."))).Error);
        Assert.Equal("the gate never showed", (string?)(await SavedAsync(run))["summary"]);
    }
}
