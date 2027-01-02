using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cluewren.Bridge;
using Cluewren.Decisions;
using Cluewren.Kit;
using Cluewren.Sandbox;

namespace Cluewren.Mcp;

public sealed record RunRequest(string Request, string Kind, double? Minutes = null, double? TimeLimitMinutes = null,
    string? Level = null);

public sealed record ToolResult(string Text, IReadOnlyList<byte[]> Images, bool Error = false)
{
    internal (string Name, string Value)? Handle { get; init; }

    public static ToolResult Say(string text, bool error = false) => new(text, [], error);
}

public sealed partial class PlaytestRun : IAsyncDisposable
{
    public const double ProbeSeconds = 120;
    public const double ResearchSeconds = 600;
    public const double DefaultBudget = 1800;
    public const double IdleSeconds = 1200;
    public const double PlayGrace = 90;
    public const int MinDecisions = 3;
    const string DefaultExploreMinutes = "10";
    const int BriefFile = 12000;
    const int BriefRuns = 8;
    const int BriefHits = 24;
    const int BriefLevels = 40;
    const int MaxNotes = 10;
    const int MaxNote = 1000;
    const long MaxSearched = 2_000_000;
    const string NoReport = "No report";

    static readonly HashSet<string> StopWords = new("""
        verify that this those these there their they them then than when what where which while with without from into
        onto over under after before about does doesn't should would could must will have has been being player player's
        players game games level levels make makes made keep keeps goes going still stays same each every some only also
        more less most least much many first last other another again time times seconds minutes
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    static readonly string[] SearchedExport = ["scenes", "prefabs", "data"];

    static readonly HashSet<string> UnrealText = new([".h", ".cpp", ".cs", ".txt"], StringComparer.OrdinalIgnoreCase);

    static readonly HashSet<string> GodotText = new([".gd", ".cs", ".tscn", ".tres", ".gdshader"], StringComparer.OrdinalIgnoreCase);

    readonly BridgeLink _link;
    readonly RunRequest _request;
    readonly HarnessHost _host;
    readonly FrameRecorder _recorder;
    readonly string _project;
    readonly string _memory;
    readonly string _client;
    readonly double _budget;
    readonly double? _playSeconds;
    readonly DateTimeOffset _started = DateTimeOffset.UtcNow;
    readonly SemaphoreSlim _one = new(1, 1);
    DateTimeOffset _lastCall = DateTimeOffset.UtcNow;
    DateTimeOffset? _harnessWritten;
    DateTimeOffset? _playStarted;
    JsonObject? _report;
    JsonObject? _saved;
    int _described;
    string? _lookFailed;
    string? _unsaved;
    bool _busy;

    PlaytestRun(BridgeLink link, RunRequest request, HarnessHost host, FrameRecorder recorder, string project, string memory,
        string runFolder, string runId, string client)
    {
        (_link, _request, _host, _recorder, _project, _memory, RunFolder, RunId, _client) =
            (link, request, host, recorder, project, memory, runFolder, runId, client);
        _playSeconds = request.Kind == "explore"
            ? (request.Minutes is > 0 ? request.Minutes.Value : double.Parse(DefaultExploreMinutes, CultureInfo.InvariantCulture)) * 60 : null;
        _budget = request.TimeLimitMinutes is > 0 ? request.TimeLimitMinutes.Value * 60 : DefaultBudget + (_playSeconds ?? 0);
    }

    public string RunId { get; }

    public string FrameRun { get; } = Guid.NewGuid().ToString("N");

    public string RunFolder { get; }

    public string? Ended { get; private set; }

    public string Opening { get; private set; } = "";

    // One place whatever the engine. A dot folder: no engine imports it, and a C# Godot project compiles every .cs it
    // finds outside dot folders, which a run's harness.cs must not be part of.
    public static string HomeFolder(string project) => Path.Combine(project, ".cluewren");

    public static string MemoryFolder(string project) => Path.Combine(HomeFolder(project), "memory");

    public static string RunsFolder(string project) => Path.Combine(HomeFolder(project), "runs");

    public static string ExportFolder(string project) => Path.Combine(HomeFolder(project), "export");

    // Requests, reports and the project as text stay out of the user's repository unless the user edits this file (to
    // share memory/ with a team, say).
    static void MakeHome(string project)
    {
        Directory.CreateDirectory(MemoryFolder(project));
        var ignore = Path.Combine(HomeFolder(project), ".gitignore");
        if (!File.Exists(ignore))
            File.WriteAllText(ignore, "*\n", Utf8);
    }

    public static async Task<PlaytestRun> OpenAsync(BridgeLink link, RunRequest request, IDecisionRelay jev, string client,
        SandboxMode sandbox, CancellationToken ct = default)
    {
        var before = HostOptions.HoldBefore(link);
        try
        {
            return await OpenAsync(link, request, jev, client, sandbox, before, ct).ConfigureAwait(false);
        }
        catch
        {
            before.Dispose();
            throw;
        }
    }

    static async Task<PlaytestRun> OpenAsync(BridgeLink link, RunRequest request, IDecisionRelay jev, string client,
        SandboxMode sandbox, HeldEvents before, CancellationToken ct)
    {
        var (project, exportState, previousSummary, differences) = await StartSessionAsync(link, request.Level, ct).ConfigureAwait(false);
        MakeHome(project);
        var memory = MemoryFolder(project);
        var id = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var runFolder = Path.Combine(RunsFolder(project), id);
        Directory.CreateDirectory(runFolder);
        if (OperatingSystem.IsWindows())
            WindowsContainer.RetireLeftovers(RunsFolder(project), runFolder);
        var recorder = new FrameRecorder(link);
        var host = new HarnessHost(new HostOptions(link, runFolder)
        {
            Decider = jev, ProjectFolder = memory, Recorder = recorder, Mode = sandbox, Before = before,
        });
        if (!string.IsNullOrEmpty(request.Level))
            host.Game.Level = request.Level;
        var run = new PlaytestRun(link, request, host, recorder, project, memory, runFolder, id, client);
        try
        {
            await run.PrepareAsync(exportState, previousSummary, differences, ct).ConfigureAwait(false);
        }
        catch
        {
            await run.DisposeAsync().ConfigureAwait(false);
            Directory.Delete(runFolder, true);
            throw;
        }
        return run;
    }

    // Godot answers context from the editor until its game runs, so the project is asked again once the game is up.
    // Nothing is written, filmed or announced before both answers name the folder the editor connected for.
    public static async Task<IReadOnlyList<string>> StartGameAsync(BridgeLink link, string? level, CancellationToken ct) =>
        (await StartSessionAsync(link, level, ct).ConfigureAwait(false)).Differences;

    static async Task<(string Project, string? ExportState, DateTime? PreviousSummary, List<string> Differences)> StartSessionAsync(
        BridgeLink link, string? level, CancellationToken ct)
    {
        var project = link.Project ?? throw new InvalidOperationException("the editor connected without a verified project");
        var game = new Game(link);
        await ConfirmProjectAsync(game, project, ct).ConfigureAwait(false);
        // Older Unreal plugins can leave an existing summary in place while checking or replacing the export.
        var summary = Path.Combine(ExportFolder(project.Path), "summary.txt");
        var previousSummary = link.Engine == Unreal.Id && File.Exists(summary) ? File.GetLastWriteTimeUtc(summary) : (DateTime?)null;
        GameValue start;
        try
        {
            start = await game.Request("session", json =>
            {
                json.WriteString("action", "start");
                if (!string.IsNullOrEmpty(level))
                    json.WriteString("map", level);
            }, 120, ct).ConfigureAwait(false);
        }
        catch (GameException e) when (e.Status == 404 && !string.IsNullOrEmpty(level))
        {
            throw await LevelNames.ExplainAsync(link, e, level, ct).ConfigureAwait(false);
        }
        await ConfirmProjectAsync(game, project, ct).ConfigureAwait(false);
        return (project.Path, start["export_state"].Text, previousSummary, Differences(start["notes"]));
    }

    static List<string> Differences(GameValue notes) => notes.Strings()
        .Select(note => Fmt.Cut(string.Join(' ', note.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), MaxNote))
        .Where(note => note.Length > 0).Take(MaxNotes).ToList();

    static async Task ConfirmProjectAsync(Game game, VerifiedFolder project, CancellationToken ct)
    {
        var said = (await game.Context(fresh: true, ct).ConfigureAwait(false))["project_dir"].Text;
        if (string.IsNullOrEmpty(said) || !project.Holds(said))
            throw new InvalidOperationException($"the editor connected for {project.Path}, but the game says its project is "
                + $"{(string.IsNullOrEmpty(said) ? "none" : said)}");
        if (!project.Holds(project.Path))
            throw new InvalidOperationException($"{project.Path} is no longer the folder the editor connected for");
    }

    async Task PrepareAsync(string? exportState, DateTime? previousSummary, List<string> differences, CancellationToken ct)
    {
        var exportReady = await WaitForRunExportAsync(exportState, previousSummary, ct).ConfigureAwait(false);
        _link.Send(json => json.WriteString("type", "run_started"));
        await _recorder.FilmAsync(ct: ct).ConfigureAwait(false);
        var opening = await _host.OpeningAsync(ct).ConfigureAwait(false);
        var levels = await LevelBriefingAsync(ct).ConfigureAwait(false);
        File.WriteAllText(Path.Combine(RunFolder, "INSTRUCTIONS.md"), InstructionsText(_link.Engine, exportReady), Utf8);
        // Every run reads INSTRUCTIONS.md whole and pays for it again on each turn, so what only some requests need stays
        // out of it.
        foreach (var part in (string[])["KIT-PLAN.md", "KIT-FIGHT.md", "KIT-POINTER.md"])
            File.WriteAllText(Path.Combine(RunFolder, part), Resource(part), Utf8);
        File.WriteAllText(Path.Combine(RunFolder, "prompt.txt"), _request.Request, Utf8);
        var message = $"Request: {_request.Request}\n\nThe game: {_project}. This run's folder: {RunFolder}. Write "
            + $"{Path.Combine(RunFolder, "harness.cs")}, run it, revise, then report.\n\n{Briefing(levels, differences, opening, exportReady)}\n\n{LookingNote()}";
        File.WriteAllText(Path.Combine(RunFolder, "REQUEST.md"), message, Utf8);
        var where = _link.WithoutEditor ? "running by itself, outside the editor," : "open in the user's editor";
        Opening = $"""
            Playtest run {RunId} started on {_project}: the game is {where} and paused between your calls.
            First read {Path.Combine(RunFolder, "INSTRUCTIONS.md")}, all of it: it is how to work and what
            the kit is. The request and its briefing follow (also in {Path.Combine(RunFolder, "REQUEST.md")}).

            {message}
            """;
    }

    async Task<bool> WaitForRunExportAsync(string? state, DateTime? previousSummary, CancellationToken ct)
    {
        var summary = Path.Combine(ExportFolder(_project), "summary.txt");
        if (state is null)
        {
            if (previousSummary is { } timestamp && File.Exists(summary))
                return File.GetLastWriteTimeUtc(summary) > timestamp;
            // Only an editor writes the export, except on Godot, whose game writes it in the background once welcomed.
            if (_link.WithoutEditor && _link.Engine != Godot.Id)
                return File.Exists(summary);
            return await WaitForSummaryAsync(summary, previousSummary, ExportPatience, ct).ConfigureAwait(false);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ExportPatience);
        try
        {
            while (state == "pending")
            {
                await Task.Delay(ExportPoll, deadline.Token).ConfigureAwait(false);
                var status = await _host.Game.Request("session", json => json.WriteString("action", "status"),
                    ExportPatience.TotalSeconds, deadline.Token).ConfigureAwait(false);
                state = status["export_state"].Text;
            }
            ct.ThrowIfCancellationRequested();
            return !deadline.IsCancellationRequested && state == "ready" && File.Exists(summary);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        catch (GameException)
        {
            return false;
        }
    }

    public static async Task WaitForExportAsync(string folder, TimeSpan patience, CancellationToken ct) =>
        await WaitForSummaryAsync(Path.Combine(folder, "summary.txt"), null, patience, ct).ConfigureAwait(false);

    static async Task<bool> WaitForSummaryAsync(string summary, DateTime? previousSummary, TimeSpan patience, CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (File.Exists(summary) && (previousSummary is null || File.GetLastWriteTimeUtc(summary) > previousSummary.Value))
                return true;
            var remaining = patience - System.Diagnostics.Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
                return false;
            await Task.Delay(remaining < ExportPoll ? remaining : ExportPoll, ct).ConfigureAwait(false);
        }
    }

    static readonly TimeSpan ExportPatience = TimeSpan.FromSeconds(90);
    static readonly TimeSpan ExportPoll = TimeSpan.FromMilliseconds(250);

    static readonly UTF8Encoding Utf8 = new(false);

    static string Resource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"no resource {name}");
        using var reader = new StreamReader(stream, Utf8);
        return reader.ReadToEnd();
    }

    public static string SkillText() => Resource("Skill.md");

    static readonly Dictionary<string, (string Code, string Contents, string Kit)> EngineTexts = new()
    {
        [Unity.Id] = ("its code is under Assets/ and Packages/",
            "the project as text: summary.txt first, then scenes/, prefabs/, data/, scripts.txt, build_scenes.txt", "KIT-UNITY.md"),
        [Godot.Id] = ("scripts, scenes (.tscn) and resources (.tres) are text files in it",
            "summary.txt: the main scene, autoloads, input actions, classes and each scene's nodes", "KIT-GODOT.md"),
        [Unreal.Id] = ("C++ is under Source/ and settings under Config/",
            "the project as text: summary.txt first, then blueprints/, input/, data/, assets.txt, maps.txt", "KIT-UNREAL.md"),
    };

    string InstructionsText(string engine, bool exportReady) => Resource("Instructions.md")
        .Replace("{engine}", CultureInfo.InvariantCulture.TextInfo.ToTitleCase(engine))
        .Replace("{code_folders}", EngineTexts[engine].Code)
        .Replace("{export_section}", exportReady ? $"  {ExportFolder(_project)}/\n                {EngineTexts[engine].Contents}\n" : "")
        .Replace("{project}", _project).Replace("{memory}", _memory).Replace("{runs}", RunsFolder(_project))
        .Replace("{run}", RunFolder)
        .Replace("{frame_run}", FrameRun)
        .Replace("{probe_seconds}", ProbeSeconds.ToString(CultureInfo.InvariantCulture))
        .Replace("{research_minutes}", (ResearchSeconds / 60).ToString(CultureInfo.InvariantCulture))
        .Replace("{min_decisions}", MinDecisions.ToString(CultureInfo.InvariantCulture))
        .Replace("{max_frames}", FrameRecorder.MaxFrames.ToString(CultureInfo.InvariantCulture))
        .Replace("{max_fps}", FrameRecorder.MaxFps.ToString(CultureInfo.InvariantCulture))
        .Replace("{kit}", Resource("KIT.md") + Environment.NewLine + Resource(EngineTexts[engine].Kit));

    async Task<string?> LevelBriefingAsync(CancellationToken ct)
    {
        GameValue answer;
        try
        {
            answer = await _host.Game.Request("levels", (Action<Utf8JsonWriter>?)null, null, ct).ConfigureAwait(false);
        }
        catch (GameException)
        {
            return null;
        }
        var levels = answer["levels"].Strings();
        var playing = answer["playing"].Text ?? answer["open"].Text;
        if (levels.Count == 0 && string.IsNullOrEmpty(playing))
            return null;
        var own = _link.WithoutEditor ? "the level the game is in now (a restart without `level` opens the one it was started in)"
            : "the editor's own level (the one its Play button plays)";
        var why = string.IsNullOrEmpty(_request.Level) ? own : "the run was asked to play it";
        var lines = new List<string> { $"This run plays {(string.IsNullOrEmpty(playing) ? own : playing)}: {why}." };
        if (levels.Count > 0)
        {
            var more = levels.Count > BriefLevels ? $" (and {levels.Count - BriefLevels} more)" : "";
            lines.Add($"The project's levels ({levels.Count}): {string.Join(", ", levels.Take(BriefLevels))}{more}.");
            if (string.IsNullOrEmpty(_request.Level))
                lines.Add("Your first decision: does the request mean a level other than this one (by its name, or by describing "
                    + "it: \"the harbor\", \"the 2D one\", \"level 3\")? If so, call restart_level with `level` set to that level's "
                    + "path from the list before anything else. If it names none, or the level it means is the one playing, play "
                    + "on here.");
        }
        lines.Add("restart_level with `level` plays that level from then on, and every restart (run_harness's too) starts it over.");
        return "## The level\n" + string.Join("\n", lines);
    }

    static string? Read(string path, int length = BriefFile)
    {
        try
        {
            var text = File.ReadAllText(path).Trim();
            return text.Length == 0 ? null : text.Length <= length ? text : text[..length] + "\n... (cut)";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    const string KitFile = "kit.txt";

    // What lib.cs and a reused harness were written against: without the commit a build carries after the plus.
    public static string KitVersion { get; } = BridgeServer.Version.Split('+')[0];

    string Briefing(string? levels, List<string> differences, string opening, bool exportReady)
    {
        var parts = new List<string>();
        if (levels is not null)
            parts.Add(levels);
        if (differences.Count > 0)
            parts.Add("## How the game that plays differs from the files on disk (said by the editor's plugin)\n"
                + string.Join("\n", differences.Select(note => "- " + note)));
        var (notes, lib) = (Read(Path.Combine(_memory, "notes.md")), Read(Path.Combine(_memory, "lib.cs")));
        if (notes is not null)
            parts.Add($"## notes.md (what earlier requests on this game verified)\n{notes}");
        if (lib is not null)
            parts.Add($"## lib.cs (compiled with every harness)\n```csharp\n{lib}\n```");
        if (notes is null && lib is null)
            parts.Add("## notes.md, lib.cs\nNone yet: the first request on this game.");
        var runs = EarlierRuns();
        if (Read(Path.Combine(_memory, KitFile), 60) is { } kit && kit != KitVersion && (lib is not null || runs.Count > 0))
            parts.Add($"## The kit changed\nlib.cs and the earlier harnesses were last used with kit {kit}; this is kit "
                + $"{KitVersion}. What they call may have changed: when one doesn't compile, fix it against the kit in "
                + "INSTRUCTIONS.md (lib.cs first: every harness and probe compiles with it).");
        if (runs.Count > 0)
            parts.Add("## Earlier runs (each folder keeps its harness versions, traces and report; use_harness copies one's harness here)\n"
                + string.Join("\n", runs.TakeLast(BriefRuns)));
        var hits = WordHits(_project, _link.Engine, _request.Request, exportReady);
        if (hits is not null)
            parts.Add("## Where the request's words appear in the project (files, with how often)\n" + string.Join("\n", hits));
        parts.Add($"## The live game now (looked at just before you started; it is paused)\n{opening}");
        return string.Join("\n\n", parts);
    }

    // The name comes from the model: it counts only if it is one of the folders listed, so it can't walk out of runs/.
    public static string? EarlierHarness(string runs, string thisRun, string? run)
    {
        var folders = Directory.GetDirectories(runs);
        var id = Path.GetFileName(run?.TrimEnd('/', '\\'));
        var folder = id == thisRun ? null : folders.FirstOrDefault(path => Path.GetFileName(path) == id);
        var harness = folder is null ? null : Path.Combine(folder, "harness.cs");
        return File.Exists(harness) ? harness : null;
    }

    List<string> EarlierRuns()
    {
        var folder = RunsFolder(_project);
        var lines = new List<string>();
        foreach (var run in Directory.GetDirectories(folder).Order(StringComparer.Ordinal))
        {
            var id = Path.GetFileName(run);
            var prompt = Read(Path.Combine(run, "prompt.txt"), 300);
            if (id == RunId || prompt is null)
                continue;
            var (outcome, summary) = ("no report", "");
            try
            {
                using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(run, "report.json")));
                outcome = report.RootElement.TryGetProperty("outcome", out var o) ? o.GetString() ?? outcome : outcome;
                summary = report.RootElement.TryGetProperty("summary", out var s) ? s.GetString() ?? "" : "";
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
            {
            }
            lines.Add($"- runs/{id}: {prompt} -> {outcome}: {(summary.Length > 300 ? summary[..300] : summary)}");
        }
        return lines;
    }

    static string Stem(string word)
    {
        if (word.EndsWith("es", StringComparison.Ordinal) && word.Length >= 5
            && (word[..^2].EndsWith('s') || word[..^2].EndsWith('x') || word[..^2].EndsWith('z')
                || word[..^2].EndsWith("ch", StringComparison.Ordinal) || word[..^2].EndsWith("sh", StringComparison.Ordinal)))
            return word[..^2];
        foreach (var suffix in new[] { "ing", "ed", "s" })
            if (word.EndsWith(suffix, StringComparison.Ordinal) && word.Length - suffix.Length >= 4
                && !word.EndsWith("ss", StringComparison.Ordinal))
                return word[..^suffix.Length];
        return word;
    }

    [GeneratedRegex("[A-Za-z][A-Za-z']+")]
    private static partial Regex Words();

    static Dictionary<string, int>? CountWords(string path, List<string> words, ref char[] buffer)
    {
        using var reader = File.OpenText(path);
        var bytes = reader.BaseStream.Length;
        if (bytes > MaxSearched)
            return null;

        var capacity = (int)bytes;
        if (buffer.Length < 2 * capacity)
            buffer = new char[BitOperations.RoundUpToPowerOf2((uint)(2 * capacity))];

        var read = reader.ReadBlock(buffer.AsSpan(0, capacity));
        if (!reader.EndOfStream)
            return null;
        ReadOnlySpan<char> source = buffer.AsSpan(0, read);
        var lower = buffer.AsSpan(capacity, capacity);
        var written = source.ToLowerInvariant(lower);
        ReadOnlySpan<char> text = lower[..written];
        var counts = new Dictionary<string, int>(words.Count);
        foreach (var word in words)
            counts.Add(word, text.Count(word.AsSpan()));
        return counts;
    }

    public static IEnumerable<string> SearchedFiles(string project, string engine, bool includeExport = true) =>
        SearchedFiles(project, engine, includeExport, () => { });

    static IEnumerable<string> SearchedFiles(string project, string engine, bool includeExport, Action leftOut) =>
        engine == Godot.Id ? GodotFiles(project, leftOut)
        : engine == Unreal.Id ? UnrealFiles(project, includeExport, leftOut)
        : UnityFiles(project, includeExport, leftOut);

    static IEnumerable<string> UnrealFiles(string project, bool includeExport, Action leftOut)
    {
        var folders = new[] { Path.Combine(project, "Source") };
        foreach (var folder in Unlinked(project, includeExport ? folders.Append(ExportFolder(project)) : folders, leftOut))
            foreach (var file in FilesUnder(folder, leftOut))
                if (UnrealText.Contains(Path.GetExtension(file)))
                    yield return file;
    }

    static IEnumerable<string> GodotFiles(string project, Action leftOut)
    {
        var own = Path.Combine("addons", "cluewren");
        foreach (var file in FilesUnder(project, leftOut, inner =>
                     !Path.GetFileName(inner).StartsWith('.') && !inner.EndsWith(own, StringComparison.OrdinalIgnoreCase)))
            if (GodotText.Contains(Path.GetExtension(file)))
                yield return file;
    }

    static IEnumerable<string> UnityFiles(string project, bool includeExport, Action leftOut)
    {
        var folders = new[] { Path.Combine(project, "Assets") };
        var export = SearchedExport.Select(name => Path.Combine(ExportFolder(project), name));
        foreach (var folder in Unlinked(project, includeExport ? folders.Concat(export) : folders, leftOut))
            foreach (var file in FilesUnder(folder, leftOut))
                if (file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                    yield return file;
    }

    // Looked at from the project down, so nothing behind a link is touched, and never the project itself: one opened
    // through a junction is searched like any other. A folder that isn't there is not one left out.
    static IEnumerable<string> Unlinked(string project, IEnumerable<string> folders, Action leftOut)
    {
        foreach (var folder in folders)
        {
            var (at, plain) = (project, true);
            foreach (var name in Path.GetRelativePath(project, folder).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                at = Path.Combine(at, name);
                try
                {
                    var attributes = File.GetAttributes(at);
                    var elsewhere = Elsewhere(new DirectoryInfo(at), attributes);
                    plain = attributes.HasFlag(FileAttributes.Directory) && !elsewhere;
                    if (elsewhere)
                        leftOut();
                }
                catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
                {
                    plain = false;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    plain = false;
                    leftOut();
                }
                if (!plain)
                    break;
            }
            if (plain)
                yield return folder;
        }
    }

    // The search only briefs the agent, so a folder that can't be listed is left out and the run goes on. A link, to
    // a folder or to a file, is left out as well: it can lead out of the project or back into the tree it is in.
    static IEnumerable<string> FilesUnder(string root, Action leftOut, Func<string, bool>? searched = null)
    {
        var folders = new Stack<string>([root]);
        while (folders.TryPop(out var folder))
        {
            FileSystemInfo[] entries;
            try
            {
                entries = new DirectoryInfo(folder).GetFileSystemInfos();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                leftOut();
                continue;
            }
            foreach (var entry in entries)
            {
                var path = Path.Combine(folder, entry.Name);
                if (entry is DirectoryInfo && searched is not null && !searched(path))
                    continue;
                if (Elsewhere(entry))
                    leftOut();
                else if (entry is DirectoryInfo)
                    folders.Push(path);
                else
                    yield return path;
            }
        }
    }

    const FileAttributes RecallOnOpen = (FileAttributes)0x40000;
    const FileAttributes RecallOnDataAccess = (FileAttributes)0x400000;

    // OneDrive's Files On-Demand makes every synced file and folder a reparse point: only a symbolic link or junction
    // leads elsewhere. What is kept only online is left out too: reading it would download it, wait on the network and
    // fill the user's disk for a briefing.
    static bool Elsewhere(FileSystemInfo entry, FileAttributes? known = null)
    {
        var attributes = known ?? entry.Attributes;
        if ((attributes & (FileAttributes.Offline | RecallOnOpen | RecallOnDataAccess)) != 0)
            return true;
        if (!attributes.HasFlag(FileAttributes.ReparsePoint))
            return false;
        try
        {
            return entry.LinkTarget is not null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    public static List<string>? WordHits(string project, string engine, string prompt, bool includeExport = true)
    {
        var words = new List<string>();
        foreach (Match match in Words().Matches(prompt))
        {
            var word = match.Value.ToLowerInvariant();
            word = word.EndsWith("'s", StringComparison.Ordinal) ? word[..^2] : word;
            word = word.Trim('\'');
            if (word.Length >= 4 && !StopWords.Contains(word) && !words.Contains(Stem(word)))
                words.Add(Stem(word));
        }
        if (words.Count == 0)
            return null;
        var files = new List<(string Rel, Dictionary<string, int> Hits, string Name)>();
        var incomplete = false;
        char[] buffer = [];
        foreach (var file in SearchedFiles(project, engine, includeExport, () => incomplete = true))
        {
            try
            {
                var hits = CountWords(file, words, ref buffer);
                if (hits is null)
                {
                    incomplete = true;
                    continue;
                }
                var rel = Path.GetRelativePath(project, file).Replace('\\', '/');
                files.Add((rel, hits, Path.GetFileName(rel).ToLowerInvariant()));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                incomplete = true;
            }
        }
        if (files.Count == 0)
            return null;
        var common = words.Where(word => files.Count >= 20 && files.Count(f => f.Hits[word] > 0) > 0.3 * files.Count).ToList();
        var rare = words.Except(common).ToList();
        var weight = rare.ToDictionary(word => word, word => Math.Log(files.Count / (1.0 + files.Count(f => f.Hits[word] > 0))) + 1);
        var scored = files.Select(f => (f.Rel, f.Hits, Found: rare.Count(w => f.Hits[w] > 0),
                Score: rare.Where(w => f.Hits[w] > 0).Sum(w => weight[w] * (f.Name.Contains(w, StringComparison.Ordinal) ? 1.5 : 1)),
                Total: rare.Sum(w => f.Hits[w])))
            .Where(f => f.Score > 0).OrderByDescending(f => f.Found).ThenByDescending(f => f.Score).ThenByDescending(f => f.Total)
            .ThenBy(f => f.Rel, StringComparer.Ordinal).ToList();
        var lines = scored.Take(BriefHits)
            .Select(f => $"- {f.Rel} ({string.Join(", ", rare.Where(w => f.Hits[w] > 0).Select(w => $"{w}: {f.Hits[w]}"))})").ToList();
        if (common.Count > 0)
            lines.Add($"(in most files, so not ranked: {string.Join(", ", common)})");
        if (scored.Count > BriefHits)
            lines.Add($"({scored.Count - BriefHits} more files have some of them: grep for the rest)");
        var missing = rare.Where(w => files.All(f => f.Hits[w] == 0)).ToList();
        if (missing.Count > 0)
            lines.Add(incomplete
                ? $"(not in the files searched: {string.Join(", ", missing)}; links, files kept only online, what couldn't be read and files over "
                  + $"{MaxSearched / 1_000_000} MB were left out)"
                : $"(not in the project: {string.Join(", ", missing)})");
        return lines;
    }

    string LookingNote() => _recorder.Missing is not null
        ? $"## Looking at the picture\nThe game's frames can't be had in this run: {_recorder.Missing}. A request about how something "
          + "looks can't be settled: report it INCONCLUSIVE, with visual: true, saying so."
        : $"## Looking at the picture\nThe game is filmed while it plays ({FrameRecorder.DefaultFps} frames a second; run_harness "
          + $"frames_fps films an episode at up to {FrameRecorder.MaxFps}): a describer subagent looks at an episode's frames "
          + "(INSTRUCTIONS.md, \"Looking at the picture here\").";

    double Elapsed => (DateTimeOffset.UtcNow - _started).TotalSeconds;

    double? ResearchLeft()
    {
        if (_host.Episodes > 0)
            return null;
        if (_harnessWritten is null && File.Exists(Path.Combine(RunFolder, "harness.cs")))
            _harnessWritten = DateTimeOffset.UtcNow;
        var used = ((_harnessWritten ?? DateTimeOffset.UtcNow) - _started).TotalSeconds;
        return ResearchSeconds - used;
    }

    double? PlayLeft() => _playSeconds is null ? null
        : _playSeconds - (_playStarted is { } since ? (DateTimeOffset.UtcNow - since).TotalSeconds : 0);

    bool OutOfTime() => PlayLeft() < -PlayGrace;

    static string F(double value, int digits = 1) => value.ToString($"F{digits}", CultureInfo.InvariantCulture);

    public string Clock()
    {
        var used = Elapsed;
        var share = used / _budget;
        var line = $"[time: {F(used / 60)} of {F(_budget / 60, 0)} min used";
        var left = PlayLeft();
        if (left is { } play)
            line = $"[time: {F(used / 60)} min used; play: {F(Math.Max(0, _playSeconds!.Value - play) / 60)} of {F(_playSeconds.Value / 60, 0)} min used";
        var research = ResearchLeft();
        if (research is { } remaining)
        {
            line += $"; reading and probing: {F((ResearchSeconds - Math.Max(0, remaining)) / 60)} of {ResearchSeconds / 60:0} min used]";
            if (_report is null && remaining <= 0)
                return line + " The time for reading and probing is up: write harness.cs now from what you know and call run_harness. Probes are closed until an episode has played.";
            if (_report is null && remaining < 0.2 * ResearchSeconds)
                line += $" {F(remaining, 0)} s of reading and probing left: settle what the harness needs, then write it.";
        }
        else
            line += "]";
        if (left is { } remainingPlay && remainingPlay < _budget - used)
        {
            if (_report is null && remainingPlay < 5)
                line += $" The exploration's play time is up: call report now with what the episodes so far showed (the run ends in {F(Math.Max(0, PlayGrace + remainingPlay), 0)} s).";
            else if (_report is null && remainingPlay < 0.3 * _playSeconds!.Value)
                line += $" {F(remainingPlay, 0)} s of play left: make the next episode the last, then report.";
            return line;
        }
        if (_report is null && share >= 0.9)
            line += " Time is nearly up: call report now with what the episodes so far show (INCONCLUSIVE if the request isn't settled).";
        else if (_report is null && share >= 0.7)
            line += " Wrap up: once an episode settles the request, report.";
        return line;
    }

    public async Task<ToolResult> CallAsync(string tool, JsonObject args, CancellationToken ct = default)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Ended is not null)
                return AfterEnd(tool, args);
            _busy = true;
            _lastCall = DateTimeOffset.UtcNow;
            var result = await DispatchAsync(tool, args, ct).ConfigureAwait(false);
            return result with { Text = $"{result.Text}\n{Clock()}" };
        }
        catch (Exception e) when (e is GameException or GameDisconnectedException or SandboxException or IOException)
        {
            if (e is SandboxException)
                Console.Error.WriteLine($"cluewren: {tool}: the sandbox failed: {e.Message}");
            return ToolResult.Say($"{tool} failed: {e.GetType().Name}: {e.Message}\n{Clock()}", true);
        }
        finally
        {
            _busy = false;
            _lastCall = DateTimeOffset.UtcNow;
            _one.Release();
        }
    }

    public ToolResult AfterEnd(string tool, JsonObject args)
    {
        if (_report is not null && _unsaved is null)
            return ToolResult.Say($"Run {RunId} has ended ({Ended}); its report is {ReportFile}. Tell the user its outcome; "
                + "start_run starts another.", true);
        if (tool != "report")
            return ToolResult.Say($"Run {RunId} has ended ({Ended}) without a saved report. Call report with what its episodes "
                + $"showed: {ReportFile} says only that it ended. Then tell the user the outcome. No other tool works on this run; "
                + "start_run starts another.", true);
        if (Unfounded(args) is { } problem)
            return ToolResult.Say($"Not reported: {problem.Why}{(problem.Next is null ? "" : $", and the run has ended ({Ended}). Report INCONCLUSIVE")}.", true);
        _report = _saved!;
        Fill(_report, args);
        Save(_report);
        return ToolResult.Say(_unsaved is null
            ? $"Reported. The run had already ended ({Ended}); its report now has your outcome. You can stop now."
            : $"The run had already ended ({Ended}), and your report couldn't be saved ({_unsaved}). Tell the user the outcome and the evidence. You can stop now.");
    }

    static double? Number(JsonObject args, string name) =>
        args[name] is JsonValue value && value.TryGetValue<double>(out var number) ? number : null;

    static string? Text(JsonObject args, string name) =>
        args[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    static bool Flag(JsonObject args, string name, bool fallback) =>
        args[name] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : fallback;

    async Task<ToolResult> DispatchAsync(string tool, JsonObject args, CancellationToken ct)
    {
        switch (tool)
        {
            case "probe":
                return ToolResult.Say(await ProbeAsync(Text(args, "code") ?? "", ct).ConfigureAwait(false));
            case "use_harness":
                if (EarlierHarness(RunsFolder(_project), RunId, Text(args, "run")) is not { } earlier)
                    return ToolResult.Say($"No earlier run {Text(args, "run")} with a harness: the briefing lists them.", true);
                File.Copy(earlier, Path.Combine(RunFolder, "harness.cs"), true);
                return ToolResult.Say($"harness.cs is now {earlier}'s. Edit what this request changes, or run it as it is.");
            case "check_harness":
                var only =args["only"]?.AsArray().Select(name => name?.GetValue<string>() ?? "").ToList();
                return ToolResult.Say(await _host.CheckHarnessAsync(Number(args, "seconds") ?? Runtime.CheckSeconds,
                    Flag(args, "restart", true), only, ct).ConfigureAwait(false));
            case "run_harness":
                return ToolResult.Say(await RunHarnessAsync(Number(args, "seconds") ?? 30, Flag(args, "restart", true),
                    Number(args, "frames_fps"), ct).ConfigureAwait(false));
            case "snapshot":
                return ToolResult.Say(await _host.SnapshotAsync(ct).ConfigureAwait(false));
            case "restart_level":
                return ToolResult.Say(await _host.RestartLevelAsync(Text(args, "level") is { Length: > 0 } level ? level : null, ct)
                    .ConfigureAwait(false));
            case "frames":
                return Frames(Number(args, "episode"), Number(args, "start"), Number(args, "end"), Number(args, "count"));
            case "report":
                return ToolResult.Say(await ReportAsync(args, ct).ConfigureAwait(false));
            default:
                return ToolResult.Say($"No tool {tool} here.", true);
        }
    }

    async Task<string> ProbeAsync(string code, CancellationToken ct)
    {
        var research = ResearchLeft();
        if (research <= 0)
            return $"Not run: the {ResearchSeconds / 60:0} minutes of reading and probing before the first episode are up. Write "
                + "harness.cs from what you know now and call run_harness; probes open again once an episode has played.";
        var seconds = research is { } left ? Math.Max(1, Math.Min(ProbeSeconds, left)) : ProbeSeconds;
        return (await _host.ProbeAsync(code, ct, seconds).ConfigureAwait(false)).Text;
    }

    async Task<string> RunHarnessAsync(double seconds, bool restart, double? fps, CancellationToken ct)
    {
        var note = "";
        if (PlayLeft() is { } left)
        {
            if (left < HarnessHost.MinEpisode)
                return $"No episode: the exploration's {_playSeconds!.Value / 60:0} minutes of play are used up. Call report now with what the episodes so far showed.";
            if (left < Math.Min(seconds, HarnessHost.MaxEpisode))
            {
                note = HarnessHost.LengthNote(left, seconds, "what is left of the exploration's play time");
                seconds = left;
            }
        }
        var started = DateTimeOffset.UtcNow;
        if (fps is > 0)
            await _recorder.FilmAsync((int)fps.Value, ct).ConfigureAwait(false);
        try
        {
            var result = await _host.RunHarnessAsync(seconds, restart, fps, ct).ConfigureAwait(false);
            if (!result.Played)
                return result.Text;
            _playStarted ??= started;
            return note + result.Text;
        }
        finally
        {
            if (fps is > 0)
                await _recorder.FilmAsync(ct: CancellationToken.None).ConfigureAwait(false);
        }
    }

    ToolResult Frames(double? episode, double? start, double? end, double? count)
    {
        var n = episode is > 0 ? (int)episode.Value : _host.Episodes;
        var picked = _recorder.Pick(n, start, end, count is null ? null : (int)count.Value);
        if (picked.Jpegs.Count > 0)
        {
            _described++;
            _lookFailed = null;
        }
        else
            _lookFailed = picked.Text;
        return new ToolResult(picked.Text, picked.Jpegs);
    }

    (string Why, string? Next)? Unfounded(JsonObject args)
    {
        if (Text(args, "summary") is null)
            return ("summary must be a string", null);
        var outcome = (Text(args, "outcome") ?? "").Trim();
        var upper = outcome.ToUpperInvariant();
        if (_host.Episodes == 0 && upper != "INCONCLUSIVE")
            return ("no run_harness episode has been played yet", " Write harness.cs and run it: the outcome must rest on an "
                + "episode in which Jev played (probes only check assumptions). Report INCONCLUSIVE if the game can't be played at all.");
        if (_host.MostDecisions < MinDecisions && upper != "INCONCLUSIVE")
            return ($"in no episode did Jev make {MinDecisions} decisions (the most: {_host.MostDecisions})", " Options that "
                + "run alone are a script, not Jev playing. Give Jev real choices: at its decision points offer 2+ legal options that are "
                + "each a sensible thing to do now (e.g. which target, approach or action next, or keep going vs. something else), then run again.");
        if (Flag(args, "visual", false) && _described == 0 && upper is "CONFIRMED" or "DENIED")
            return _recorder.Missing is { } why
                ? ($"the outcome rests on how something looks, and the game's picture can't be looked at in this run ({why})", " Report INCONCLUSIVE, saying so.")
                : ("the outcome rests on how something looks, and no description of the episode's frames (frames, looked at by a "
                  + $"describer subagent) backs it{(_lookFailed is null ? "" : $" (the last one failed: {_lookFailed})")}", " Describe the episode's "
                  + "moment (open questions), hold the description against what true and false would look like, then report.");
        return null;
    }

    static void Fill(JsonObject report, JsonObject args)
    {
        foreach (var field in new[] { "outcome", "summary", "evidence", "findings", "visual" })
            if (args[field] is { } value)
                report[field] = value.DeepClone();
    }

    async Task<string> ReportAsync(JsonObject args, CancellationToken ct)
    {
        if (Unfounded(args) is { } problem)
            return $"Not reported: {problem.Why}.{problem.Next}";
        _report = new JsonObject();
        Fill(_report, args);
        await FinishAsync(null, ct).ConfigureAwait(false);
        return _unsaved is null ? "Reported. You can stop now."
            : $"The run has ended, but its report couldn't be saved ({_unsaved}). Tell the user the outcome and the evidence. You can stop now.";
    }

    public void StopPlaying() => _host.EndEpisode();

    public void ForgetStop() => _host.ForgetStop();

    public async Task WatchAsync(CancellationToken ct)
    {
        try
        {
            while (Ended is null)
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);
                if (Ended is not null)
                    break;
                var why = _link.Closed is { } closed ? $"the game went away ({closed})"
                    : OutOfTime() ? $"its {_playSeconds!.Value / 60:0} minutes of play were up"
                    : Elapsed > _budget ? "timed out"
                    : !_busy && (DateTimeOffset.UtcNow - _lastCall).TotalSeconds > IdleSeconds
                        ? $"the agent called no tool for {IdleSeconds / 60:0} minutes" : null;
                if (why is null)
                    continue;
                _host.EndEpisode();
                await _one.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (Ended is null)
                        await FinishAsync(why, ct).ConfigureAwait(false);
                }
                finally
                {
                    _one.Release();
                }
            }
        }
        // A run reported and disposed during the second this slept has nothing left to watch: its link reads as closed
        // and its lock is gone.
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    async Task FinishAsync(string? stopped, CancellationToken ct)
    {
        var report = _report ?? new JsonObject
        {
            ["outcome"] = _request.Kind == "explore" ? "explored" : _request.Kind == "verify" ? "INCONCLUSIVE" : "not_achieved",
            ["summary"] = $"{NoReport} ({stopped ?? "the agent ended without one"}).",
            ["evidence"] = new JsonArray(),
        };
        var (inPlay, research) = (new JsonArray(), new JsonArray());
        foreach (var write in _host.Writes)
            (write["probe"] is not null && write["in_play"] is null ? research : inPlay).Add(write.DeepClone());
        report["run"] = RunId;
        report["project"] = _project;
        report["prompt"] = _request.Request;
        report["seconds"] = Math.Round(Elapsed, 1);
        report["episodes"] = _host.Episodes;
        report["sandbox"] = _host.Sandbox is "" ? null : _host.Sandbox;
        report["sandbox_note"] = _host.SandboxNote;
        report["stopped"] = stopped;
        report["client"] = _client;
        report["kit"] = KitVersion;
        report["level_modified"] = inPlay;
        report["research_modified"] = research;
        Save(_saved = report);
        Ended = stopped ?? "reported";
        try
        {
            await _host.Game.Request("record", json => json.WriteString("action", "stop"), 10, ct).ConfigureAwait(false);
            await _host.Game.Pause(false, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is GameException or GameDisconnectedException)
        {
        }
        _link.Send(json => json.WriteString("type", "result"));
    }

    string ReportFile => Path.Combine(RunFolder, "report.json");

    void Save(JsonObject report)
    {
        _unsaved = null;
        try
        {
            File.WriteAllText(ReportFile, report.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), Utf8);
            File.WriteAllText(Path.Combine(_memory, KitFile), KitVersion, Utf8);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _unsaved = e.Message;
            Console.Error.WriteLine($"report of run {RunId} not saved: {e.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync().ConfigureAwait(false);
        await _recorder.DisposeAsync().ConfigureAwait(false);
        _one.Dispose();
    }
}
