// Modified by Crane Valley: the editor advertises itself to the brain and connects by itself once a brain invites it
// (unless it was disconnected in the window; in batch mode only when the command line asks); the agent service,
// sign-in, uninstall and preferences paths are removed, and a command line asks for a connection, never a run; rc is
// told which files the player is built from.
// The bridge in the editor: one client for the editor's life, in edit mode and play mode alike (play mode is the
// session: the brain's `session start` enters it, as Unreal's Play In Editor). Ticked by the editor's update while
// the game isn't playing (or is paused), by the player loop while it plays.
//
// Entering play mode reloads the scripts (unless the project turned that off): the connection closes with code 1012
// and the client connects again afterwards with hello {"resume": <session>}, so the brain keeps the same run; requests
// waiting on the change (session start) are answered on the new connection.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Cluewren.Editor
{
    [InitializeOnLoad]
    public sealed class EditorHost : IPlaytestHost
    {
        const string StateKey = "Cluewren.Client";
        const string PendingKey = "Cluewren.PendingSessions";
        const string StartSceneKey = "Cluewren.PreviousStartScene";
        const string EditSceneKey = "Cluewren.EditScene";
        const string OtherScenesKey = "Cluewren.OtherScenes";
        public const string HeadlessKey = "Cluewren.Headless";
        const string DisconnectedKey = "Cluewren.Disconnected";
        const string IdKey = "Cluewren.EditorId";
        const string RefusedKey = "Cluewren.RefusedInvite";
        const string StartedMapKey = "Cluewren.StartedMap";
        const string PlayedSinceKey = "Cluewren.PlayedSince";
        const string UnsavedKey = "Cluewren.Unsaved";
        const string NotByARun = "-";
        const int MostNames = 10;
        const double AutoConnectSeconds = 1;
        static double nextAutoConnect;
        static bool restored;

        public static readonly EditorHost Instance = new EditorHost();
        public static PlaytestClient Client { get; private set; }

        sealed class SessionWait
        {
            public long Id;
            public string Action;  // start | stop | fresh
            public string Map;
            public int Stage;  // (of a start) 0 importing, 1 entering play mode
            public double Since;
            public double Asked;
            public double Limit;
            public List<object> Notes = new List<object>();
        }

        // The brain gives up on a start after 120 s, the kit on a restart after 60 s.
        const double StartLimit = 110;
        const double RestartLimit = 50;

        static readonly List<SessionWait> waits = new List<SessionWait>();
        static readonly List<string> compileErrors = new List<string>();
        static int playFrames, idleUpdates;

        static EditorHost()
        {
            if (RegressionHost.Requested)
            {
                RegressionHost.Install();
                return;
            }
            LogCapture.Install();
            EditorApplication.update += Update;
            AssemblyReloadEvents.beforeAssemblyReload += BeforeReload;
            EditorApplication.playModeStateChanged += OnPlayMode;
            CompilationPipeline.compilationStarted += _ => compileErrors.Clear();
            CompilationPipeline.assemblyCompilationFinished += (_, messages) =>
                compileErrors.AddRange(messages.Where(m => m.type == CompilerMessageType.Error).Select(m => m.message));
            EditorApplication.quitting += () =>
            {
                RestoreStartScene();
                Discovery.Withdraw();
                Client?.Shutdown();
            };
            // A batch-mode editor is a build, an import or a test run unless its command line asks for a connection.
            if (!Application.isBatchMode || PlaytestClient.Flag("CluewrenConnect") || SessionState.GetBool(HeadlessKey, false))
                Advertise();
            Bootstrap.InstallTick();
            Ops.EditorLevels = Levels;
            Ops.EditorLoad = LoadInPlayMode;
            Ops.EditorOtherScenes = () => SessionState.GetString(OtherScenesKey, "").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
            Reflect.InPlayer = InPlayer;
        }

        // -- what rc reaches ---------------------------------------------------------------------------------

        static HashSet<string> playerFiles;

        // By the file an assembly was loaded from, not its name: the editor loads its own tooling and editor-only plugins
        // (a package's Lib/Editor DLLs) under names no rule tells from a game's. What has no file, or another, is refused.
        static bool InPlayer(System.Reflection.Assembly assembly)
        {
            if (assembly.IsDynamic) return false;
            var file = assembly.Location;
            if (string.IsNullOrEmpty(file)) return false;
            playerFiles ??= PlayerFiles();
            return playerFiles.Contains(Path.GetFullPath(file));
        }

        /// <summary>The managed files the player for the active build target is built from: its script assemblies,
        /// the engine's runtime modules and the precompiled plugins it takes.</summary>
        static HashSet<string> PlayerFiles()
        {
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var scripts = CompilationPipeline.GetAssemblies(AssembliesType.PlayerWithoutTestAssemblies);
            string[] defines = null;
            foreach (var script in scripts)
            {
                files.Add(Path.GetFullPath(script.outputPath));
                defines = defines == null ? script.defines : defines.Intersect(script.defines).ToArray();
            }
            // (Unity lists its editor modules among these too)
            foreach (var module in CompilationPipeline.GetPrecompiledAssemblyPaths(CompilationPipeline.PrecompiledAssemblySources.UnityEngine))
            {
                var name = Path.GetFileNameWithoutExtension(module);
                if (name == "UnityEngine" || name.StartsWith("UnityEngine.", StringComparison.Ordinal)) files.Add(Path.GetFullPath(module));
            }
            foreach (var plugin in PluginImporter.GetImporters(EditorUserBuildSettings.activeBuildTarget))
            {
                if (plugin.isNativePlugin) continue;
                // (a plugin constrained to a define the player lacks, UNITY_EDITOR for one, is no player's)
                var constraints = plugin.DefineConstraints;
                if (constraints != null && constraints.Length > 0
                    && (defines == null || !CompilationPipeline.IsDefineConstraintsCompatible(defines, constraints)))
                    continue;
                files.Add(Path.GetFullPath(FileUtil.GetPhysicalPath(plugin.assetPath)));
            }
            return files;
        }

        // -- the client --------------------------------------------------------------------------------------

        public static PlaytestClient Ensure()
        {
            if (Client != null) return Client;
            Client = new PlaytestClient(Instance);
            Client.SessionEnded += waits.Clear;
            return Client;
        }

        // Kept across script reloads: with a new id the editor would pass over the invite of the run it is in.
        public static string EditorId()
        {
            var id = SessionState.GetString(IdKey, "");
            if (id.Length == 0)
            {
                id = Discovery.NewId();
                SessionState.SetString(IdKey, id);
            }
            return id;
        }

        public static void Advertise()
        {
            if (RegressionHost.Requested) return;
            if (Discovery.Id != null) return;
            Discovery.Advertise(EditorId(), Instance.ProjectDir, Instance.HostName);
            if (long.TryParse(SessionState.GetString(RefusedKey, ""), out var refused))
                Discovery.Invites.Refused = new DateTime(refused, DateTimeKind.Utc);
        }

        public static bool Wanted =>
            !RegressionHost.Requested && (Client != null && Client.WantConnected ||
                !Application.isBatchMode && !SessionState.GetBool(DisconnectedKey, false));

        public static void Connect()
        {
            if (RegressionHost.Requested) return;
            SessionState.EraseBool(DisconnectedKey);
            Unusable = null;
            Advertise();
            Ensure().Connect();
        }

        public static void Disconnect()
        {
            if (RegressionHost.Requested) return;
            SessionState.SetBool(DisconnectedKey, true);
            Unusable = null;
            Client?.Disconnect();
            Hands.RemoveDevices();
            SessionState.EraseString(StateKey);
        }

        static void AutoConnect()
        {
            if (Application.isBatchMode || EditorApplication.timeSinceStartup < nextAutoConnect) return;
            nextAutoConnect = EditorApplication.timeSinceStartup + AutoConnectSeconds;
            if (SessionState.GetBool(DisconnectedKey, false)) return;
            // (a client that wants a connection looks for the invite itself)
            if (Client != null && Client.WantConnected) return;
            var invite = Discovery.Invites.Look();
            // (shown in the window: an invite is there, and this editor doesn't take it)
            Unusable = Discovery.Invites.Problem;
            if (invite != null) Connect();
        }

        public static string Unusable { get; private set; }

        static void Restore()
        {
            var saved = SessionState.GetString(StateKey, "");
            if (!string.IsNullOrEmpty(saved))
            {
                SessionState.EraseString(StateKey);
                Dictionary<string, object> state = null;
                try
                {
                    state = Json.ParseObject(saved);
                }
                catch
                {
                    // (unreadable: start afresh)
                }
                if (state != null && Json.Bool(state, "want", false))
                {
                    Advertise();
                    var client = Ensure();
                    client.ExitOnFailure = Json.Bool(state, "exit_on_failure", false);
                    var pendingText = SessionState.GetString(PendingKey, "");
                    SessionState.EraseString(PendingKey);
                    if (!string.IsNullOrEmpty(pendingText))
                    {
                        foreach (var o in Json.Parse(pendingText) as List<object> ?? new List<object>())
                        {
                            if (!(o is Dictionary<string, object> w)) continue;
                            waits.Add(new SessionWait
                            {
                                Id = (long)Json.Num(w, "id", 0),
                                Action = Json.Str(w, "action"),
                                Map = Json.Str(w, "map"),
                                Stage = (int)Json.Num(w, "stage", 0),
                                Since = Json.Num(w, "since", EditorApplication.timeSinceStartup),
                                Asked = Json.Num(w, "asked", EditorApplication.timeSinceStartup),
                                Limit = Json.Num(w, "limit", StartLimit),
                                Notes = Json.List(w, "notes") ?? new List<object>(),
                            });
                        }
                    }
                    var session = Json.Str(state, "session");
                    // (a recording the brain asked for goes on over the resumed connection, once the game runs)
                    if (!string.IsNullOrEmpty(session)) Media.RestoreState(Json.Obj(state, "record"));
                    client.Resume(string.IsNullOrEmpty(session) ? null : session,
                        Json.Bool(state, "run_active", false), Json.Num(state, "connect_timeout", 0), Json.Num(state, "connect_since", 0), Json.Bool(state, "welcomed", false), (long)Json.Num(state, "received", 0));
                    return;
                }
            }
            if (Application.isBatchMode && PlaytestClient.Flag("CluewrenConnect") && !SessionState.GetBool(HeadlessKey, false))
                Headless.Start();
        }

        static void BeforeReload()
        {
            // A reload that takes this package out of the project runs none of its code afterwards, and the advert of a
            // living editor would stay for a brain to pick. The code that does load writes it again, with the same id.
            Discovery.Withdraw();
            if (Discovery.Invites != null)
                SessionState.SetString(RefusedKey, Discovery.Invites.Refused.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Reflect.RestoreAssets();
            if (Client == null) return;
            var state = Client.SaveState();
            if (Json.Bool(state, "want", false))
            {
                SessionState.SetString(StateKey, Json.Write(state));
                SessionState.SetString(PendingKey, Json.Write(waits.Select(w => (object)new Dictionary<string, object>
                {
                    ["id"] = w.Id, ["action"] = w.Action, ["map"] = w.Map, ["stage"] = w.Stage, ["since"] = w.Since,
                    ["asked"] = w.Asked, ["limit"] = w.Limit, ["notes"] = w.Notes,
                }).ToList()));
            }
            Client.CloseForReload();
        }

        static void OnPlayMode(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.EnteredPlayMode || change == PlayModeStateChange.ExitingEditMode) playFrames = 0;
            if (change == PlayModeStateChange.ExitingEditMode)
            {
                LogCapture.Drain();
                if (SessionState.GetString(StartedMapKey, NotByARun) == NotByARun) PlayedSinceNow();
                SessionState.SetString(UnsavedKey, string.Join("\n", NotesOnUnsavedScenes()));
                var active = SceneManager.GetActiveScene();
                SessionState.SetString(EditSceneKey, active.path ?? "");
                var others = Enumerable.Range(0, EditorSceneManager.playModeStartScene == null ? SceneManager.sceneCount : 0)
                    .Select(SceneManager.GetSceneAt).Where(s => s.isLoaded && s != active).Select(s => s.path);
                SessionState.SetString(OtherScenesKey, string.Join("\n", others));
            }
            if (change == PlayModeStateChange.EnteredEditMode)
            {
                Ops.ResetSession();
                Reflect.RestoreAssets();
                RestoreStartScene();
                SessionState.EraseString(StartedMapKey);
            }
            // (a project that doesn't reload scripts for play mode: no reload restores the waiting connection)
            if (change == PlayModeStateChange.EnteredPlayMode && Client == null && !string.IsNullOrEmpty(SessionState.GetString(StateKey, "")))
                Restore();
        }

        static void Update()
        {
            if (EditorApplication.isPlaying) ++playFrames;
            // Not by delayCall: an unfocused editor runs it long after Update, and the resume would tear down what AutoConnect opened.
            if (!restored)
            {
                restored = true;
                Restore();
            }
            AutoConnect();
            var client = Client;
            if (client == null) return;
            if (!EditorApplication.isPlaying || EditorApplication.isPaused)
            {
                try
                {
                    client.Tick();
                }
                catch (Exception e)
                {
                    Debug.LogWarning("[Cluewren] tick failed: " + e);
                }
            }
            TickWaits(client);
        }

        static void TickWaits(PlaytestClient client)
        {
            // Not while there is no connection: whether the session these wait in goes on is known only by the next
            // welcome, and a step taken before it (into play mode again) can't be taken back.
            if (waits.Count == 0 || !client.Connected) return;
            var now = EditorApplication.timeSinceStartup;
            foreach (var w in waits.ToList())
            {
                var done = false;
                var playing = EditorApplication.isPlaying && EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling;
                var late = w.Limit > 0 && now - w.Asked > w.Limit;
                switch (w.Action)
                {
                    case "start":
                        if (w.Stage == 0)
                        {
                            w.Since = now;
                            idleUpdates = EditorApplication.isCompiling || EditorApplication.isUpdating ? 0 : idleUpdates + 1;
                            if (late || idleUpdates < 3) break;
                            w.Stage = 1;
                            done = !EnterPlayMode(client, w.Id, w.Map);
                        }
                        else if (playing && playFrames >= 3 && SceneManager.GetActiveScene().isLoaded)
                        {
                            RespondStarted(client, w.Id, w.Map, w.Notes);
                            done = true;
                        }
                        break;
                    case "stop":
                        if (!EditorApplication.isPlayingOrWillChangePlaymode)
                        {
                            client.Respond(w.Id, new Dictionary<string, object> { ["running"] = false });
                            done = true;
                        }
                        break;
                    case "fresh":
                        if (!late && !EditorApplication.isPlayingOrWillChangePlaymode)
                        {
                            w.Action = "start";
                            Import(client);
                        }
                        break;
                }
                if (!done && (late || now - w.Since > 90))
                {
                    if (!EditorApplication.isPlayingOrWillChangePlaymode)
                    {
                        RestoreStartScene();
                        SessionState.EraseString(StartedMapKey);
                    }
                    var doing = w.Action == "fresh" ? "leaving Play mode" : w.Stage == 0 ? "importing and compiling changed files" : "entering Play mode";
                    client.RespondError(w.Id, late
                        ? $"Unity is still {doing} after {w.Limit:0} s and goes on with it. Try again in a while."
                        : $"Timed out: session {w.Action}", 500);
                    done = true;
                }
                if (done) waits.Remove(w);
            }
        }

        // -- IPlaytestHost -------------------------------------------------------------------------------------

        public string HostName => "editor";

        public string ProjectDir => ProjectDirOf(Application.dataPath);

        public static string ProjectDirOf(string dataPath) => Directory.GetParent(dataPath).FullName;

        public string ProjectId => PlayerSettings.productGUID.ToString();

        public bool SessionRunning => EditorApplication.isPlaying;

        public bool Session(PlaytestClient client, long id, string action, Dictionary<string, object> args)
        {
            var map = Json.Str(args, "map").Trim();
            string path = null;
            if (!string.IsNullOrEmpty(map) && action != "stop")
            {
                // Before anything changes, and before the 404: what is in .cluewren is not told apart from what isn't.
                if (Ops.RefusesScene(client, id, map)) return true;
                path = MapScene(map);
                if (path == null && !EditorApplication.isPlaying && !Ops.MapOutsideProject(map))
                {
                    AssetDatabase.Refresh();
                    path = MapScene(map);
                }
                if (path == null)
                {
                    Ops.NoScene(client, id, map);
                    return true;
                }
                if (Ops.RefusesScene(client, id, path)) return true;
            }
            switch (action)
            {
                case "start":
                    if (EditorApplication.isPlaying)
                    {
                        if (EditorApplication.isPlayingOrWillChangePlaymode) StartPlaying(client, id, path);
                        else
                            client.RespondError(id, "Wait for Unity to return to Edit mode, then start the session again.", 409);
                        return true;
                    }
                    Start(client, id, path, StartLimit);
                    return true;
                case "stop":
                    if (!EditorApplication.isPlaying)
                    {
                        client.Respond(id, new Dictionary<string, object> { ["running"] = false });
                        return true;
                    }
                    Hands.ReleaseAll();
                    EditorApplication.ExitPlaymode();
                    waits.Add(new SessionWait { Id = id, Action = "stop", Since = EditorApplication.timeSinceStartup });
                    return true;
                case "restart":
                    if (!EditorApplication.isPlaying)
                    {
                        Start(client, id, path, RestartLimit);
                        return true;
                    }
                    if (Json.Bool(args, "fresh", false))
                    {
                        PlayAnew(id, path, RestartLimit);
                        return true;
                    }
                    Ops.Restart(client, id, map);
                    return true;
            }
            return false;
        }

        static void PlayAnew(long id, string path, double limit, params object[] notes)
        {
            Hands.ReleaseAll();
            EditorApplication.ExitPlaymode();
            var now = EditorApplication.timeSinceStartup;
            waits.Add(new SessionWait { Id = id, Action = "fresh", Map = path, Since = now, Asked = now, Limit = limit, Notes = notes.ToList() });
        }

        static void StartPlaying(PlaytestClient client, long id, string path)
        {
            var changed = long.TryParse(SessionState.GetString(PlayedSinceKey, ""), out var since)
                ? ProjectExport.ChangedSince(Instance.ProjectDir, new DateTime(since, DateTimeKind.Utc)) : new List<string>();
            var notes = new List<object>();
            if (changed.Count > 0)
            {
                var more = changed.Count - 1;
                var what = changed[0] + (more == 0 ? "" : $" and {more} more file{(more == 1 ? "" : "s")}");
                var started = SessionState.GetString(StartedMapKey, NotByARun);
                if (started != NotByARun)
                {
                    PlayAnew(id, path ?? MapScene(started), StartLimit, $"The game was started again, because {what} changed after it had started.");
                    return;
                }
                notes.Add($"{what} changed after the user had started this game from the editor, so it may still play the old version.");
                notes.Add("It was not started again, because that ends the user's progress in it. To play what is on disk, call "
                          + "game.Request(\"session\", new { action = \"restart\", fresh = true }, timeout: 90).");
            }
            RespondStarted(client, id, path, notes, refreshExport: true);
        }

        internal static void PlayedSinceNow() =>
            SessionState.SetString(PlayedSinceKey, DateTime.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));

        static List<string> NotesOnUnsavedScenes()
        {
            var notes = new List<string>();
            var start = AssetDatabase.GetAssetPath(EditorSceneManager.playModeStartScene) ?? "";
            if (start.Length == 0 && string.IsNullOrEmpty(SceneManager.GetActiveScene().path))
                notes.Add("The open scene was never saved, and a level that is in no file can't start over, as run_harness and restart_level "
                          + "have it do. Ask the user to save it, then start a new run.");
            var scenes = Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt)
                .Where(s => s.isLoaded && s.isDirty && !string.IsNullOrEmpty(s.path)).Select(s => s.path).ToList();
            var played = scenes.Where(p => start.Length == 0 || p == start).ToList();
            var others = scenes.Except(played).ToList();
            if (played.Count > 0)
                notes.Add("Not saved, so play begins with them as they are in the editor, but a level that starts over is as it was last saved, "
                          + "and the export may show that state too: " + Listed(played));
            if (others.Count > 0)
                notes.Add("Not saved, so the run plays them as they were last saved, without what was changed in the editor since: " + Listed(others));
            return notes;
        }

        static List<string> UnsavedAssets() => Resources.FindObjectsOfTypeAll<UnityEngine.Object>()
            .Where(o => o != null && EditorUtility.IsPersistent(o) && EditorUtility.IsDirty(o)).Select(AssetDatabase.GetAssetPath)
            .Where(p => p.StartsWith("Assets/", StringComparison.Ordinal) || p.StartsWith("Packages/", StringComparison.Ordinal))
            .Distinct().ToList();

        static string Listed(List<string> names)
        {
            var more = names.Count - MostNames;
            var shown = string.Join(", ", names.OrderBy(n => n, StringComparer.Ordinal).Take(MostNames));
            return more > 0 ? $"{shown} and {more} more" : shown;
        }

        static void Start(PlaytestClient client, long id, string path, double limit)
        {
            if (Changing(client, id)) return;
            var now = EditorApplication.timeSinceStartup;
            waits.Add(new SessionWait { Id = id, Action = "start", Map = path, Since = now, Asked = now, Limit = limit });
            Import(client);
        }

        static void Import(PlaytestClient client)
        {
            client.Status("Importing and compiling changed files");
            idleUpdates = 0;
            PlayedSinceNow();
            AssetDatabase.Refresh();
        }

        static bool Changing(PlaytestClient client, long id)
        {
            if (!EditorApplication.isPlayingOrWillChangePlaymode) return false;
            client.RespondError(id, "Wait for Unity to enter Play mode, then start the session again.", 409);
            return true;
        }

        static string CompileErrors()
        {
            const int told = 5;
            const string problem = "The project's scripts don't compile, so Unity can't enter Play mode";
            if (compileErrors.Count == 0) return problem + ". Unity's Console lists the errors.";
            var more = compileErrors.Count > told ? $"\nand {compileErrors.Count - told} more" : "";
            return $"{problem}:\n{string.Join("\n", compileErrors.Take(told))}{more}";
        }

        static void RespondStarted(PlaytestClient client, long id, string path, List<object> notes, bool refreshExport = false)
        {
            var active = SceneManager.GetActiveScene().path;
            if (!string.IsNullOrEmpty(path) && path != active)
            {
                client.RespondError(id, "Unity is in Play mode in another scene. Restart the session with the requested scene, or stop the session and start it again.", 409);
                return;
            }
            if (refreshExport) RefreshExport(client);
            notes.AddRange(SessionState.GetString(UnsavedKey, "").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries));
            var assets = UnsavedAssets();
            if (assets.Count > 0)
                notes.Add("Not saved, so what the run uses of them is as it is in the editor, and the export may show the saved state: " + Listed(assets));
            var answer = new Dictionary<string, object> { ["running"] = true, ["scene"] = active };
            if (notes.Count > 0) answer["notes"] = notes;
            client.Respond(id, answer);
        }

        static void RefreshExport(PlaytestClient client)
        {
            try
            {
                if (ProjectExport.Needed(Instance.ProjectDir) != null)
                {
                    client.Status("Indexing the project (scenes, prefabs, input)");
                    ProjectExport.Export(Instance.ProjectDir);
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[Cluewren] The project index export failed: " + e.Message);
            }
        }

        static bool EnterPlayMode(PlaytestClient client, long id, string path)
        {
            if (Changing(client, id)) return false;
            if (EditorUtility.scriptCompilationFailed)
            {
                client.RespondError(id, CompileErrors(), 409);
                return false;
            }
            RefreshExport(client);
            if (string.IsNullOrEmpty(path) && SessionState.GetBool(HeadlessKey, false))
                path = SessionState.GetString(Headless.SceneKey, "");
            if (!PrepareStartScene(path))
            {
                Ops.NoScene(client, id, path);
                return false;
            }
            client.Status("Entering play mode");
            PlayForARun(path);
            return true;
        }

        internal static void PlayForARun(string path)
        {
            SessionState.SetString(StartedMapKey, path ?? "");
            EditorApplication.EnterPlaymode();
        }

        internal static bool PrepareStartScene(string path)
        {
            var previous = EditorSceneManager.playModeStartScene;
            if (string.IsNullOrEmpty(path))
            {
                var active = SceneManager.GetActiveScene();
                if (previous != null || SceneManager.sceneCount != 1 || !string.IsNullOrEmpty(active.path) || active.isDirty)
                    return true;
                path = EditorBuildSettings.scenes.FirstOrDefault(s => s.enabled)?.path;
                if (string.IsNullOrEmpty(path)) return true;
            }
            var asset = AssetDatabase.LoadAssetAtPath<SceneAsset>(path);
            if (asset == null) return false;
            if (asset == previous) return true;

            // SessionState keeps the original asset's GUID through Play mode and script reloads.
            if (SessionState.GetString(StartSceneKey, "-") == "-")
                SessionState.SetString(StartSceneKey, previous != null ? AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(previous)) : "");
            EditorSceneManager.playModeStartScene = asset;
            return true;
        }

        internal static void RestoreStartScene()
        {
            var previous = SessionState.GetString(StartSceneKey, "-");
            if (previous == "-") return;
            EditorSceneManager.playModeStartScene = previous.Length == 0 ? null : AssetDatabase.LoadAssetAtPath<SceneAsset>(AssetDatabase.GUIDToAssetPath(previous));
            SessionState.EraseString(StartSceneKey);
        }

        /// <summary>`levels` (docs/protocol.md): the project's scenes (under Assets), the one open in the editor and the
        /// one playing.</summary>
        static Dictionary<string, object> Levels()
        {
            var levels = ScenePaths().OrderBy(p => p, StringComparer.Ordinal).Cast<object>().ToList();
            var playing = EditorApplication.isPlaying ? SceneManager.GetActiveScene().path : "";
            var open = EditorApplication.isPlaying ? SessionState.GetString(EditSceneKey, "") : SceneManager.GetActiveScene().path ?? "";
            return new Dictionary<string, object> { ["levels"] = levels, ["open"] = open, ["playing"] = playing ?? "" };
        }

        static IEnumerable<string> ScenePaths() =>
            AssetDatabase.FindAssets("t:Scene", new[] { "Assets" }).Select(AssetDatabase.GUIDToAssetPath)
                .Where(p => p.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)).Distinct();

        static string OnlyScene(Func<string, string> named, string wanted)
        {
            var found = ScenePaths().Where(p => string.Equals(named(p), wanted, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
            return found.Count == 1 ? found[0] : null;
        }

        /// <summary>A scene of the project loaded in play mode, in the build list or not (Ops.Restart's `map`).</summary>
        static bool LoadInPlayMode(string map, LoadSceneMode mode)
        {
            var path = MapScene(map);
            if (string.IsNullOrEmpty(path) || !EditorApplication.isPlaying) return false;
            EditorSceneManager.LoadSceneInPlayMode(path, new LoadSceneParameters(mode));
            return true;
        }

        // The command line can use an absolute asset path. A session is limited to project-relative paths and names.
        static string MapScene(string map) => string.IsNullOrEmpty(map) || Ops.MapOutsideProject(map) ? null : ScenePath(map);

        public static string ScenePath(string map)
        {
            map = map?.Trim();
            if (string.IsNullOrEmpty(map)) return null;
            if (int.TryParse(map, out var index))
                return index >= 0 ? EditorBuildSettings.scenes.Where(s => s.enabled).ElementAtOrDefault(index)?.path : null;
            var path = map.Replace('\\', '/');
            if (path.IndexOf('/') >= 0)
            {
                if (Path.IsPathRooted(path)) path = Path.GetRelativePath(Instance.ProjectDir, path).Replace('\\', '/');
                if (!path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)) path += ".unity";
                var asset = AssetDatabase.LoadAssetAtPath<SceneAsset>(path);
                return asset != null ? AssetDatabase.GetAssetPath(asset) : OnlyScene(p => p, path);
            }
            var name = map.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(map) : map;
            var inBuild = EditorBuildSettings.scenes.FirstOrDefault(s => Path.GetFileNameWithoutExtension(s.path) == name);
            if (inBuild != null) return inBuild.path;
            var guid = AssetDatabase.FindAssets("t:Scene " + name).FirstOrDefault(g => Path.GetFileNameWithoutExtension(AssetDatabase.GUIDToAssetPath(g)) == name);
            return guid != null ? AssetDatabase.GUIDToAssetPath(guid) : OnlyScene(Path.GetFileNameWithoutExtension, name);
        }

        public void Exit(int code)
        {
            EditorApplication.delayCall += () =>
            {
                Discovery.Withdraw();
                EditorApplication.Exit(code);
            };
        }
    }
}
