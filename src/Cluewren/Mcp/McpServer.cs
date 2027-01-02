using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cluewren.Bridge;
using Cluewren.Decisions;
using Cluewren.Sandbox;

namespace Cluewren.Mcp;

public sealed partial class McpServer(TextWriter output, double waitSeconds = 40, double connectSeconds = 60) : IAsyncDisposable
{
    const string Protocol = "2025-06-18";
    const string Name = "cluewren";

    public static string Version { get; } =
        typeof(McpServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";

    const string Instructions = "Cluewren playtests the game open in the user's Unity, Unreal or Godot editor, or a running Taktvale game: call start_run with the user's "
        + "request (explore it, test it, verify a claim, reach a goal), then follow the INSTRUCTIONS.md it names. A long call answers "
        + "\"still going\": call wait for its result.";

    static readonly Dictionary<string, (string Title, bool ReadOnly, bool OpenWorld)> Hints = new()
    {
        ["start_run"] = ("Start a playtest run", false, true),
        ["wait"] = ("Wait for the call still going", true, false),
        ["stop"] = ("Stop the call still going", false, false),
        ["probe"] = ("Probe the live game", false, true),
        ["use_harness"] = ("Reuse an earlier harness", false, false),
        ["check_harness"] = ("Check the harness", false, true),
        ["run_harness"] = ("Play an episode with Jev", false, true),
        ["snapshot"] = ("What the player sees", false, false),
        ["restart_level"] = ("Restart the level", false, false),
        ["frames"] = ("Frames of an episode", true, false),
        ["report"] = ("Report the outcome", false, false),
        ["host_status"] = ("Check for a playtest host", true, false),
    };

    static readonly TimeSpan StopPatience = TimeSpan.FromSeconds(15);
    static readonly TimeSpan UnclaimedPatience = TimeSpan.FromMinutes(5);
    static readonly ToolResult HostBusy =
        ToolResult.Say(HostStatus.Describe("busy", "This server has a playtest or a call in progress. Finish it first.").ToJsonString());
    static readonly ToolResult Unanswered = ToolResult.Say("");

    static readonly (string Name, string Description, string Schema)[] Tools =
    [
        ("start_run",
            "Start a playtest in the user's editor or a built game. The decision model plays it in a harness you write. request: "
            + "what the user asks for, in their words (\"Verify that the door opens with the key\"). kind: verify for a claim to check "
            + "(CONFIRMED, DENIED or INCONCLUSIVE), goal for something to make happen in play, explore to look for bugs or to test the "
            + "game. minutes: an exploration's minutes of play (default 10). time_limit_minutes: the run's time limit (default 30, plus an "
            + "exploration's minutes). "
            + "level: the level to play, when you know its path or name (default: the one open in the editor). project: the game "
            + "project's folder as a full path to select exactly that project. host: editor for the editor only, game for "
            + "a built game only. Omit host to take whichever announced itself last. Answers with the briefing and the "
            + "instructions to follow. The game is paused between calls.",
            """{"type":"object","properties":{"request":{"type":"string"},"kind":{"type":"string","enum":["verify","goal","explore"]},"minutes":{"type":"number"},"time_limit_minutes":{"type":"number"},"level":{"type":"string"},"project":{"type":"string"},"host":{"type":"string","enum":["editor","game"]}},"required":["request","kind"]}"""),
        ("wait",
            "Wait for the call still going (an episode, the game starting) and give its result. If it is still going after about 40 s, it "
            + "says so: call wait again.",
            """{"type":"object","properties":{}}"""),
        ("stop",
            "Stop the episode, check or probe still going: it ends where it is, the keys are let go and the game is paused. Answers "
            + "with what it gave until then.",
            """{"type":"object","properties":{}}"""),
        ("probe",
            "Run C# statements against the live game (it runs while this tool runs, then pauses). `game` and everything in the kit "
            + "is in scope, with top-level await. Console output and the value of the last expression come back. Use it to find actors, "
            + "read properties, press inputs and read what changed, and to research by changing the game directly. At most 120 s each: "
            + "past that the keys are let go, the game paused, and what it printed comes back.",
            """{"type":"object","properties":{"code":{"type":"string"}},"required":["code"]}"""),
        ("use_harness",
            "Copy an earlier run's harness.cs into this run, instead of writing it out again. run: its id, from the briefing's Earlier runs.",
            """{"type":"object","properties":{"run":{"type":"string"}},"required":["run"]}"""),
        ("check_harness",
            "Try this run's harness.cs without Jev: Setup, the first observation with its facts, status, plan step and options, then each "
            + "option's executor alone, and say how each went. seconds: how long each may take. only: the option names to try.",
            """{"type":"object","properties":{"seconds":{"type":"number"},"restart":{"type":"boolean"},"only":{"type":"array","items":{"type":"string"}}}}"""),
        ("run_harness",
            "Run this request's harness.cs on the live game for `seconds` of play (5-360; default restart: the level starts over first; "
            + "restart=false continues play from where it is, and the plan's progress of the episode before is handed to the harness's "
            + "Resume) with Jev deciding. Returns a summary: how each option fared, the timeline, where the plan got, what Jev saw, "
            + "errors. The full trace is saved in the run's work folder as traceN.jsonl. frames_fps: the frames a second the episode is filmed "
            + "at (1-20; default 5: more for a fast animation).",
            """{"type":"object","properties":{"seconds":{"type":"number"},"restart":{"type":"boolean"},"frames_fps":{"type":"number"}},"required":["seconds"]}"""),
        ("snapshot",
            "What the player sees now: where it is, the visible things, what it holds, its body, the texts on screen.",
            """{"type":"object","properties":{}}"""),
        ("restart_level",
            "Start the level over (fresh state, the player respawned). level: play this level instead (a path from the briefing's list "
            + "of the project's levels): it plays from then on, every restart starting it over.",
            """{"type":"object","properties":{"level":{"type":"string"}}}"""),
        ("frames",
            "For a describer subagent only (not the agent working on the request): up to 12 of an episode's frames, as images, spread over "
            + "game times start-end. episode: its number (default: the latest); start, end: game times in it, in seconds (default: all of "
            + "it; if no frame falls between them, the nearest before and after); count: how many (default 8). Pass frame_run from "
            + "this run's INSTRUCTIONS.md to select its frames.",
            """{"type":"object","properties":{"frame_run":{"type":"string"},"episode":{"type":"integer"},"start":{"type":"number"},"end":{"type":"number"},"count":{"type":"integer"}}}"""),
        ("report",
            "The final answer to the request. outcome: for a goal 'achieved' or 'not_achieved'; for a claim 'CONFIRMED', 'DENIED' or "
            + "'INCONCLUSIVE'; for an exploration 'explored'. summary: what happened, in a few sentences. evidence: the observations from "
            + "play it rests on (with trace file and game times; a description with its episode and times). findings: for an exploration, "
            + "each suspected bug with its observation. visual: true when the outcome rests on how something looks. The game's developer "
            + "reads it: call the player \"the agent\" (never Jev).",
            """{"type":"object","properties":{"outcome":{"type":"string"},"summary":{"type":"string"},"evidence":{"type":"array","items":{"type":"string"}},"findings":{"type":"array","items":{"type":"string"}},"visual":{"type":"boolean"}},"required":["outcome","summary","evidence"]}"""),
        ("host_status",
            "Check once for a matching editor or built game without connecting or starting a run. Use the same project "
            + "(full local folder path) and host (editor or game) as start_run. Returns advertised, missing, ambiguous, "
            + "incompatible or busy, with the next step unless it is advertised. An announcement does not reserve the host.",
            """{"type":"object","properties":{"project":{"type":"string"},"host":{"type":"string","enum":["editor","game"]}},"required":[],"additionalProperties":false}"""),
    ];

    static readonly Dictionary<string, JsonObject> ModernInputs = Tools.ToDictionary(tool => tool.Name,
        tool => ModernInput(tool.Name, tool.Schema));

    sealed record Pending(Task<ToolResult> Task, string Tool, DateTimeOffset Since, string? Handle, CancellationTokenSource Dropped)
    {
        public DateTimeOffset? HandleSent { get; set; }

        public object? TakenBy { get; set; }
    }

    readonly SemaphoreSlim _send = new(1, 1);
    readonly object _gate = new();
    readonly CancellationTokenSource _stopping = new();
    readonly SemaphoreSlim _runLock = new(1, 1);
    Pending? _pending;
    string? _pendingRequest;
    Task _clearing = Task.CompletedTask;
    string _client = "an MCP client";
    BridgeServer? _bridge;
    (string Path, Invite Sent)? _invite;
    JevClient? _jev;
    PlaytestRun? _run;
    string? _runHandle;
    (string Run, string Reason, string Folder)? _ended;
    Task? _watch;
    FramesRelay? _relay;

    public string? DecisionKey { get; init; }

    public string WorkingFolder { get; init; } = Environment.CurrentDirectory;

    public string RendezvousFolder { get; init; } = Rendezvous.DefaultFolder;

    public SandboxMode Sandbox { get; init; }

    public Task ServeAsync(TextReader input) => ServeAsync(input, stopOnEnd: false);

    public async Task ServeAsync(TextReader input, bool stopOnEnd)
    {
        const int maxPending = 16;
        var patience = TimeSpan.FromSeconds(waitSeconds) + StopPatience;
        var pending = new List<Task>(maxPending);
        Task<string?>? reading = null;
        while (true)
        {
            if (reading is null && pending.Count < maxPending)
            {
                reading = input.ReadLineAsync();
                pending.Add(reading);
            }

            var finished = pending[0];
            if (pending.Count > 1)
            {
                var next = Task.WhenAny(pending);
                finished = await (reading is null ? next.WaitAsync(patience) : next).ConfigureAwait(false);
            }
            pending.Remove(finished);
            if (finished != reading)
            {
                await finished.ConfigureAwait(false);
                continue;
            }

            var line = await reading.ConfigureAwait(false);
            if (line is null)
                break;
            reading = null;
            if (!string.IsNullOrWhiteSpace(line))
            {
                var reply = HandleLineAsync(line);
                if (!reply.IsCompletedSuccessfully)
                    pending.Add(reply);
            }
        }
        if (stopOnEnd)
            lock (_gate)
                if (_pending is { } going && !going.Task.IsCompleted && Stoppable(going.Tool))
                    _run?.StopPlaying();
        var drain = stopOnEnd ? TimeSpan.FromSeconds(2) : patience;
        await Task.WhenAll(pending).WaitAsync(drain).ConfigureAwait(false);
    }

    Task HandleLineAsync(string line)
    {
        JsonNode? value;
        try
        {
            value = JsonNode.Parse(line, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });
            // JsonNode defers decoding surrogate escapes until a string is read, sometimes while sending the reply.
            if (line.Contains(@"\uD", StringComparison.OrdinalIgnoreCase))
                ReadStrings(value);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return ErrorAsync(null, -32700, "Parse error");
        }
        return value is JsonObject message ? HandleAsync(message) : ErrorAsync(null, -32600, "Invalid Request");
    }

    static void ReadStrings(JsonNode? value)
    {
        switch (value)
        {
            case JsonObject obj:
                foreach (var pair in obj)
                    ReadStrings(pair.Value);
                break;
            case JsonArray array:
                foreach (var item in array)
                    ReadStrings(item);
                break;
            case JsonValue text when text.GetValueKind() == JsonValueKind.String:
                _ = text.GetValue<string>();
                break;
        }
    }

    Task ErrorAsync(JsonNode? id, int code, string message, JsonObject? data = null)
    {
        var error = new JsonObject { ["code"] = code, ["message"] = message };
        if (data is not null)
            error["data"] = data;
        return SendAsync(new JsonObject { ["id"] = id, ["error"] = error });
    }

    async Task SendAsync(JsonObject message)
    {
        message["jsonrpc"] = "2.0";
        try
        {
            await _send.WaitAsync(_stopping.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is ObjectDisposedException or OperationCanceledException)
        {
            return;
        }
        try
        {
            await output.WriteLineAsync(message.ToJsonString()).ConfigureAwait(false);
            await output.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            _send.Release();
        }
    }

    static string ClientName(string? client)
    {
        var name = (client ?? "").Trim();
        return name.Contains("claude", StringComparison.OrdinalIgnoreCase) ? "claude-code"
            : name.Contains("codex", StringComparison.OrdinalIgnoreCase) ? "codex" : name.Length > 0 ? name : "an MCP client";
    }

    public static JsonArray ToolList() => ToolList(false);

    static JsonArray ToolList(bool modern)
    {
        var list = new JsonArray();
        foreach (var (name, description, schema) in Tools)
        {
            var (title, readOnly, openWorld) = Hints[name];
            // A 2025-03-26 client reads the title from the annotations only; 2025-06-18 added the tool's own.
            list.Add(new JsonObject
            {
                ["name"] = name, ["title"] = title, ["description"] = description,
                ["inputSchema"] = modern ? ModernInputs[name].DeepClone() : JsonNode.Parse(schema),
                ["annotations"] = new JsonObject
                {
                    ["title"] = title, ["readOnlyHint"] = readOnly, ["destructiveHint"] = !readOnly, ["openWorldHint"] = openWorld,
                },
            });
        }
        return list;
    }

    static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    static JsonNode? RequestId(JsonNode? node) => node?.GetValueKind() switch
    {
        JsonValueKind.String => node.DeepClone(),
        JsonValueKind.Number when !node.ToJsonString().AsSpan().ContainsAny('.', 'e', 'E') => node.DeepClone(),
        _ => null,
    };

    async Task HandleAsync(JsonObject message)
    {
        if (!message.ContainsKey("method") && (message.ContainsKey("result") || message.ContainsKey("error")))
            return;
        var method = Text(message["method"]);
        var version = Text(message["jsonrpc"]);
        if (!message.TryGetPropertyValue("id", out var requestId) && method is not null)
        {
            // A client that gives up on a call says so: what the call was playing must not go on for minutes with keys held.
            if (version == "2.0" && method == "notifications/cancelled" && message["params"] is JsonObject notification
                && notification["requestId"]?.ToJsonString() is { } cancelled)
                lock (_gate)
                    if (_pending is { } going && _pendingRequest == cancelled)
                        Cancel(going);
            return;
        }
        var id = RequestId(requestId);
        if (id is null || version != "2.0" || method is null)
        {
            await ErrorAsync(id, -32600, "Invalid Request").ConfigureAwait(false);
            return;
        }
        if (message.TryGetPropertyValue("params", out var data) && data is not JsonObject)
        {
            await ErrorAsync(id, -32602, "Invalid params").ConfigureAwait(false);
            return;
        }
        var parameters = data as JsonObject;
        var meta = parameters?["_meta"] as JsonObject;
        var modern = IsModern(method, meta);
        var requested = Text(meta?[Prefix + "protocolVersion"]);
        if (parameters?.ContainsKey("_meta") == true && meta is null ||
            modern && (requested is null || meta is null || !ValidMetadata(meta)))
        {
            await ErrorAsync(id, -32602, "Invalid request metadata").ConfigureAwait(false);
            return;
        }
        if (requested is not null && requested != Modern)
        {
            var retry = new JsonObject { ["requested"] = requested, ["supported"] = Versions() };
            await ErrorAsync(id, -32022, "Unsupported protocol version", retry).ConfigureAwait(false);
            return;
        }
        JsonObject result;
        switch (method)
        {
            case "server/discover":
                result = Discover();
                break;
            case "initialize" when !modern:
                var info = parameters?["clientInfo"] as JsonObject;
                var client = Text(info?["name"]);
                var protocol = Text(parameters?["protocolVersion"]);
                if (parameters?.ContainsKey("clientInfo") == true && client is null ||
                    parameters?.ContainsKey("protocolVersion") == true && protocol is null)
                {
                    await ErrorAsync(id, -32602, "Invalid clientInfo or protocolVersion").ConfigureAwait(false);
                    return;
                }
                _client = ClientName(client);
                result = new JsonObject
                {
                    ["protocolVersion"] = LegacyVersion(protocol),
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = ServerInfo(),
                    ["instructions"] = Instructions,
                };
                break;
            case "tools/list":
                result = new JsonObject { ["tools"] = ToolList(modern) };
                break;
            case "ping" when !modern:
                result = new JsonObject();
                break;
            case "tools/call":
                if (parameters is null || Text(parameters["name"]) is not { } tool || !Hints.ContainsKey(tool))
                {
                    await ErrorAsync(id, -32602, "Unknown or missing tool name").ConfigureAwait(false);
                    return;
                }
                if (parameters.TryGetPropertyValue("arguments", out var arguments) && arguments is not JsonObject)
                {
                    await ErrorAsync(id, -32602, "Tool arguments must be an object").ConfigureAwait(false);
                    return;
                }
                var args = arguments?.DeepClone() as JsonObject ?? [];
                ToolResult answer;
                try
                {
                    var modernClient = modern ? ClientName(Text(meta?[Prefix + "clientInfo"]?["name"])) : null;
                    answer = await CallAsync(tool, args, id.ToJsonString(), modernClient).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    answer = ToolResult.Say($"Cluewren failed: {e.GetType().Name}: {e.Message}", true);
                }
                if (ReferenceEquals(answer, Unanswered))
                    return;
                result = Render(answer);
                break;
            default:
                await ErrorAsync(id, -32601, "Method not found").ConfigureAwait(false);
                return;
        }
        if (modern)
            Complete(result, method);
        await SendAsync(new JsonObject { ["id"] = id, ["result"] = result }).ConfigureAwait(false);
    }

    static JsonObject Render(ToolResult result)
    {
        var content = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = result.Text } };
        foreach (var jpeg in result.Images)
            content.Add(new JsonObject
            {
                ["type"] = "image", ["data"] = JsonValue.Create(jpeg), ["mimeType"] = "image/jpeg",
            });
        // Claude Code shows the model only structuredContent when a result has it, which would hide the message.
        if (result.Handle is { } handle)
            content.Add(new JsonObject
            {
                ["type"] = "text", ["text"] = new JsonObject { [handle.Name] = handle.Value }.ToJsonString(),
            });
        return new JsonObject { ["content"] = content, ["isError"] = result.Error };
    }

    // The calls that play: a stop kept for one of them would end the next of them if it were taken for another call.
    static bool Stoppable(string tool) => tool is "probe" or "check_harness" or "run_harness";

    void Cancel(Pending call)
    {
        if (!call.Task.IsCompleted && Stoppable(call.Tool))
            _run?.StopPlaying();
        if (call.Handle is not null && call.HandleSent is null)
            Drop(call);
    }

    void Drop(Pending call)
    {
        _ = call.Dropped.CancelAsync();
        _pending = null;
        _pendingRequest = null;
        _clearing = ClearAsync(call, _clearing);
    }

    async Task ClearAsync(Pending dropped, Task earlier)
    {
        await earlier.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await ((Task)dropped.Task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        try
        {
            await _runLock.WaitAsync(_stopping.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }
        try
        {
            if (dropped.Tool == "start_run" && dropped.Task.IsCompletedSuccessfully
                && dropped.Task.Result.Handle is { } run && run.Value == _runHandle)
                await CloseRunAsync().ConfigureAwait(false);
            _run?.ForgetStop();
        }
        finally
        {
            _runLock.Release();
        }
    }

    public Task<ToolResult> CallAsync(string tool, JsonObject args, string? requestId = null) =>
        CallAsync(tool, args, requestId, null);

    async Task<ToolResult> CallAsync(string tool, JsonObject args, string? requestId, string? modernClient)
    {
        if (modernClient is null && (args.ContainsKey("call_handle") || args.ContainsKey("run_handle")))
            return ToolResult.Say("Include the protocol version and client capabilities when using handles.", true);
        if (ReadArguments(tool, args, modernClient is not null || tool == "host_status") is { } problem)
            return ToolResult.Say(problem, true);

        Pending pending;
        object? stop = null;
        lock (_gate)
        {
            if (tool is not ("wait" or "stop") && _pending is { Task.IsCompleted: true, HandleSent: { } sent } unclaimed
                && DateTimeOffset.UtcNow - sent > UnclaimedPatience)
                Drop(unclaimed);
            if (tool == "host_status" && _pending is not null)
                return HostBusy;
            if (tool is "wait" or "stop" && Text(args["call_handle"]) != _pending?.Handle)
                return ToolResult.Say("The call_handle does not match a pending call.", true);
            if (tool == "stop")
            {
                if (_pending is not { } going)
                    return ToolResult.Say("Nothing is going: no call is there to stop.");
                if (!going.Task.IsCompleted)
                {
                    if (_run is null || !Stoppable(going.Tool))
                        return ToolResult.Say($"{going.Tool} is still going and can't be stopped: call wait.");
                    _run.StopPlaying();
                }
                pending = going;
                pending.TakenBy = stop = new object();
            }
            else if (tool == "wait")
            {
                if (_pending is null)
                    return ToolResult.Say("Nothing is going: no call is waiting for its result.");
                pending = _pending;
                // The request a client can still cancel is this one: the call that began the play was answered.
                _pendingRequest = requestId ?? _pendingRequest;
            }
            else if (_pending is { } going)
            {
                var ended = going.Task.IsCompleted;
                return ToolResult.Say(modernClient is not null || going.Handle is not null
                    ? $"Another call {(ended ? "has ended" : "is still going")}. Wait for its result first. If its call_handle is lost, "
                        + "try again in five minutes."
                    : $"{going.Tool} {(ended ? "has ended" : $"is still going ({Seconds(going.Since)} s)")}: call wait for its result first.",
                    true);
            }
            else
            {
                var clearing = _clearing;
                var dropped = new CancellationTokenSource();
                pending = new Pending(Task.Run(async () =>
                {
                    await clearing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    return await DoAsync(tool, args, modernClient, dropped.Token).ConfigureAwait(false);
                }), tool, DateTimeOffset.UtcNow, modernClient is null ? null : Guid.NewGuid().ToString("N"), dropped);
                _pending = pending;
                _pendingRequest = requestId;
            }
        }
        await Task.WhenAny(pending.Task, Task.Delay(TimeSpan.FromSeconds(waitSeconds), pending.Dropped.Token)).ConfigureAwait(false);
        lock (_gate)
        {
            if (pending.Dropped.IsCancellationRequested)
                return Unanswered;
            if (!pending.Task.IsCompleted)
            {
                if (pending.TakenBy == stop)
                    pending.TakenBy = null;
                if (_pendingRequest == requestId)
                    _pendingRequest = null;
                var waiting = ToolResult.Say($"{pending.Tool} is still going ({Seconds(pending.Since)} s): call wait for its result.");
                if (pending.Handle is not { } handle)
                    return waiting;
                pending.HandleSent = DateTimeOffset.UtcNow;
                return waiting with { Handle = ("call_handle", handle) };
            }
            if (pending.TakenBy != stop)
                return ToolResult.Say($"The answer to stop gives the result of {pending.Tool}.");
            if (_pending?.Task == pending.Task)
            {
                _pending = null;
                // A stop that came after the call ended, before its result was fetched, must not end the next call.
                _run?.ForgetStop();
            }
        }
        return await pending.Task.ConfigureAwait(false);
    }

    static string Seconds(DateTimeOffset since) => ((int)(DateTimeOffset.UtcNow - since).TotalSeconds).ToString();

    async Task<ToolResult> DoAsync(string tool, JsonObject args, string? modernClient, CancellationToken dropped)
    {
        try
        {
            await _runLock.WaitAsync(_stopping.Token).ConfigureAwait(false);
        }
        // A call queued behind another reaches here after DisposeAsync has cancelled these, or disposed them.
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
        {
            return ToolResult.Say("Not run: the server is stopping.", true);
        }
        try
        {
            if (dropped.IsCancellationRequested)
                return Unanswered;
            if (tool == "host_status")
                return CheckHost(args);
            if (tool == "start_run")
                return await StartAsync(args, modernClient, dropped).ConfigureAwait(false);
            if (tool != "frames" && Text(args["run_handle"]) != _runHandle)
                return ToolResult.Say("The run_handle does not match the run.", true);
            if (_run is not { } run)
            {
                if (tool != "frames")
                    return NoRun();
                if (FramesRelay.RequestedRun(args) is null)
                    return ToolResult.Say("Pass frame_run from the run's INSTRUCTIONS.md to request its frames.", true);
                return await FramesRelay.AskAsync(WorkingFolder, args, _stopping.Token).ConfigureAwait(false)
                    ?? ToolResult.Say("No run with that frame_run is serving frames in this working folder.", true);
            }
            if (tool == "frames" && (_runHandle is not null || args.ContainsKey("frame_run"))
                && FramesRelay.RequestedRun(args) != run.FrameRun)
                return ToolResult.Say("The requested frame_run does not match this run.", true);
            var endedBefore = run.Ended is not null;
            var result = await run.CallAsync(tool, args, _stopping.Token).ConfigureAwait(false);
            if (run.Ended is not null)
                await CloseRunAsync(remember: !endedBefore).ConfigureAwait(false);
            return result;
        }
        finally
        {
            _runLock.Release();
        }
    }

    ToolResult CheckHost(JsonObject args)
    {
        var project = Text(args["project"]);
        if (project is not null && !HostSelectionOptions.IsProjectFolder(project))
            return ToolResult.Say("Specify project as the full local path of an existing game folder.", true);
        if (_run is { Ended: null })
            return HostBusy;
        try
        {
            return ToolResult.Say(HostStatus.Check(WorkingFolder, RendezvousFolder, project, Text(args["host"])).Json);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return ToolResult.Say(HostStatus.Failure, true);
        }
    }

    ToolResult NoRun()
    {
        if (_ended is not { } ended)
            return ToolResult.Say("No run has started: call start_run first.", true);
        _ended = null;
        _runHandle = null;
        return ToolResult.Say($"Run {ended.Run} has ended ({ended.Reason}); its report is {Path.Combine(ended.Folder, "report.json")}. "
            + "Tell the user its outcome; start_run starts another.", true);
    }

    // The watch's cleanup waits for the tool call in progress and closes only the run it watched: by then a later start_run
    // may have replaced it.
    async Task CloseWhenEndedAsync(PlaytestRun run)
    {
        await run.WatchAsync(_stopping.Token).ConfigureAwait(false);
        try
        {
            await _runLock.WaitAsync(_stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        try
        {
            if (_run == run && run.Ended is not null)
                await CloseRunAsync(remember: true).ConfigureAwait(false);
        }
        finally
        {
            _runLock.Release();
        }
    }

    async Task<ToolResult> StartAsync(JsonObject args, string? modernClient, CancellationToken dropped)
    {
        if (_run is { Ended: null })
            return ToolResult.Say(modernClient is not null || _runHandle is not null
                ? "A run is going: finish it with report first. If its run_handle is lost, the run ends after "
                    + $"{PlaytestRun.IdleSeconds / 60:0} minutes without a call. To start sooner, ask the user to restart "
                    + "the Cluewren MCP server."
                : $"Run {_run.RunId} is going: finish it with report first.", true);
        _ended = null;
        await CloseRunAsync().ConfigureAwait(false);
        var found = DecisionKey is null ? ApiKeys.Locate(ApiKeys.TypeSafeKey) : null;
        var key = DecisionKey ?? found?.Value;
        if (string.IsNullOrWhiteSpace(key))
            return ToolResult.Say($"The decision model's key is missing. Tell the user to put it in {ApiKeys.KeysFile} as "
                + $"{ApiKeys.TypeSafeKey}=<key>, and never to paste it here, then call start_run again. (Set in the environment "
                + "instead, it takes effect only once the agent session is restarted.)", true);
        var request = args["request"]?.GetValue<string>();
        var kind = args["kind"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(request) || kind is not ("verify" or "goal" or "explore"))
            return ToolResult.Say("start_run needs request and kind (verify, goal or explore).", true);
        var project = args["project"]?.GetValue<string>();
        if (project is not null && !HostSelectionOptions.IsProjectFolder(project))
            return ToolResult.Say($"project must be the game project's folder as a full local path (like C:\\Games\\Foo): {project} "
                + "isn't one.", true);
        string? host = null;
        if (args.TryGetPropertyValue("host", out var node)
            && (node is not JsonValue value || !value.TryGetValue(out host) || !EditorAdvert.IsHost(host)))
            return ToolResult.Say("Use editor or game for host, or omit host to allow either.", true);
        var scope = project is null ? ProjectScope.Related(WorkingFolder) : ProjectScope.ExactlyAt(project);
        _ = Task.Run(HarnessCompiler.Warm);
        var secret = Handshake.NewSecret();
        var bridge = await BridgeServer.StartAsync(secret, scope, requiredHost: host).ConfigureAwait(false);
        _bridge = bridge;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token, dropped);
        deadline.CancelAfter(TimeSpan.FromSeconds(connectSeconds));
        EditorAdvert? invited = null;
        try
        {
            var chosen = await Rendezvous.ChooseAsync(RendezvousFolder, scope, BridgeServer.Protocol, ct: deadline.Token, host: host)
                .ConfigureAwait(false);
            bridge.Expect(ProjectScope.ExactlyThe(chosen.Folder));
            var editor = chosen.Editor;
            var invitation = Rendezvous.Invite(RendezvousFolder, editor, bridge.Url, secret, BridgeServer.Protocol);
            _invite = (invitation.Path, invitation.Invite);
            invited = editor;
            var link = await _bridge.NextLinkAsync(deadline.Token).ConfigureAwait(false);
            _jev = new JevClient(JevOptions.FromSettings(key) with { KeyFrom = found?.From });
            _run = await PlaytestRun.OpenAsync(link, new RunRequest(request, kind, args["minutes"]?.GetValue<double>(),
                args["time_limit_minutes"]?.GetValue<double>(), args["level"]?.GetValue<string>()),
                _jev, modernClient ?? _client, Sandbox, _stopping.Token).ConfigureAwait(false);
            _watch = CloseWhenEndedAsync(_run);
            _relay = FramesRelay.Serve(WorkingFolder, _run.FrameRun, frames => CallAsync("frames", frames));
            var started = ToolResult.Say((_jev.KeyRefused is { } refused ? $"Note: {refused}.\n\n" : "") + _run.Opening);
            if (modernClient is null)
                return started;
            _runHandle = Guid.NewGuid().ToString("N");
            return started with { Handle = ("run_handle", _runHandle) };
        }
        catch (RendezvousException e)
        {
            var text = NoEditorText(bridge.Scope, e.Message, host);
            await CloseRunAsync().ConfigureAwait(false);
            return ToolResult.Say(text, true);
        }
        catch (OperationCanceledException) when (invited is not null)
        {
            var text = NotConnectedText(bridge, invited, connectSeconds);
            await CloseRunAsync().ConfigureAwait(false);
            return ToolResult.Say(text, true);
        }
        catch (Exception e)
        {
            await CloseRunAsync().ConfigureAwait(false);
            return ToolResult.Say($"The run didn't start: {e.Message}", true);
        }
    }

    public static string NoEditorText(ProjectScope scope, string why, string? host = null)
    {
        const string editor = "open the game's project in its editor with the Cluewren plugin";
        const string game = "start a built game: a Unity build made with the scripting define CLUEWREN_PLAYTEST with the flag "
            + "-CluewrenConnect (and -CluewrenProject=<project folder> if the project has moved since the build), or a debug "
            + "export of a Godot game with the flags -- --cluewren-connect --cluewren-project=<project folder>, or a Taktvale game "
            + "that uses the cluewren crate with the flag --cluewren-connect";
        var action = host switch { "editor" => editor, "game" => game, _ => $"{editor}, or to {game}" };
        return $"The run didn't start: {why.TrimEnd('.')}. This run takes {EditorAdvert.Target(host)} whose project is {scope.Described}"
            + (scope.Exact ? ". " : " (start_run's project names one exactly). ")
            + $"Tell the user to {action}. Then call start_run again.";
    }

    public static string NotConnectedText(BridgeServer bridge, EditorAdvert editor, double seconds)
    {
        var refused = bridge.Refused;
        return $"The {editor.Kind} of {editor.ProjectDir} ({editor.Engine}) was invited and didn't connect within {seconds:0} s. "
            + (refused.Count > 0 ? $"Refused at the handshake: {string.Join("; ", refused)}. " : "")
            + $"Its {(editor.Host == EditorAdvert.GameHost ? "log" : "Cluewren window")} shows why. Tell the user, then call start_run again.";
    }

    async Task CloseRunAsync(bool remember = false)
    {
        if (_run is not null)
        {
            if (remember && _run.Ended is { } reason)
                _ended = (_run.RunId, reason, _run.RunFolder);
            await _run.DisposeAsync().ConfigureAwait(false);
        }
        _run = null;
        if (!remember)
            _runHandle = null;
        if (_relay is not null)
            await _relay.DisposeAsync().ConfigureAwait(false);
        _relay = null;
        if (_jev is not null)
            await _jev.DisposeAsync().ConfigureAwait(false);
        _jev = null;
        if (_invite is { } invite)
            Rendezvous.Withdraw(invite.Path, invite.Sent);
        _invite = null;
        if (_bridge is not null)
            await _bridge.DisposeAsync().ConfigureAwait(false);
        _bridge = null;
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        // A run_harness whose child doesn't stop holds the lock for minutes, and with it the editor and its invite.
        var locked = await _runLock.WaitAsync(StopPatience).ConfigureAwait(false);
        try
        {
            if (_watch is not null)
                await _watch.ConfigureAwait(false);
            await CloseRunAsync().ConfigureAwait(false);
        }
        finally
        {
            if (locked)
                _runLock.Release();
        }
        // The call still holding the lock goes on to use these.
        if (!locked)
            return;
        _stopping.Dispose();
        _runLock.Dispose();
    }
}
