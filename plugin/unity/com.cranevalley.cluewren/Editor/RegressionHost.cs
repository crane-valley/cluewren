using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.SceneManagement;
using UnityEngine;
using static Cluewren.Editor.RegressionFailure;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace Cluewren.Editor
{
    internal sealed partial class RegressionHost
    {
        bool refreshing, recoverOnUpdate, checkedAssets;
        string lastError, startupSettings;
        long stableSince, nextRecovery;
        HashSet<string> targets;
        int importErrors;

        long RecoveryDeadline => state.phase == "starting" ? state.until + 30000 : state.until;

        void Subscribe()
        {
            CompilationPipeline.compilationStarted += _ =>
            {
                if (!TrackingImport) return;
                state.compiling = true;
                targets = new HashSet<string>(CompilationPipeline.GetAssemblies(AssembliesType.Editor).Select(a => a.name));
                state.stable = 0;
                Persist();
            };
            CompilationPipeline.compilationFinished += _ =>
            {
                if (!TrackingImport) return;
                state.compiling = false;
                state.stable = 0;
                Persist();
            };
            CompilationPipeline.assemblyCompilationFinished += (path, messages) =>
            {
                if (!TrackingImport) return;
                if (state.failure.Length == 0 && messages.Any(m => m.type == CompilerMessageType.Error))
                    state.failure = "refresh_failed";
                string assembly = Path.GetFileNameWithoutExtension(path);
                if (targets?.Contains(assembly) == true ||
                    CompilationPipeline.GetAssemblies(AssembliesType.Editor).Any(a => a.name == assembly))
                    state.editorCompilation = generation;
                state.stable = 0;
                Persist();
            };
            EditorApplication.playModeStateChanged += change =>
            {
                if (!state.playRequested && (change == PlayModeStateChange.ExitingEditMode ||
                    change == PlayModeStateChange.EnteredPlayMode))
                    RestartRequired("Play Mode was started outside the regression suite.");
                if (change == PlayModeStateChange.ExitingPlayMode && state.playRequested)
                    CheckOriginalAssets(atExit: true);
            };
            Application.logMessageReceivedThreaded += (_, __, type) =>
            {
                if (Volatile.Read(ref refreshing) && (type == LogType.Error || type == LogType.Exception || type == LogType.Assert))
                    Interlocked.Increment(ref importErrors);
            };
        }

        static bool Idle => !EditorApplication.isCompiling && !EditorApplication.isUpdating;

        void Tick()
        {
            if (quitting) return;
            try
            {
                if (TryQuit()) return;
                if (recoverOnUpdate)
                {
                    recoverOnUpdate = false;
                    Recover();
                    return;
                }
                if (state.phase == "recovering") { RestoreOrWait(); return; }
                if (state.phase == "blocked" || (state.run.Length == 0 && SessionState.GetBool(Restart, false)))
                {
                    if (client != null) Disconnect();
                    if (state.playRequested && Now >= nextRecovery)
                    {
                        nextRecovery = Now + 500;
                        if (Stopped())
                        {
                            EditorHost.RestoreStartScene();
                            state.playRequested = false;
                            Persist();
                        }
                    }
                    Advertise("restartRequired");
                    return;
                }
                if (state.run.Length == 0 && startup == 3 &&
                    (!Idle || EditorApplication.isPlayingOrWillChangePlaymode ||
                        EditorUtility.scriptCompilationFailed != (advertised == "refreshRequired")))
                    startup = 0;
                if (state.run.Length == 0 && startup < 3)
                {
                    if (withdrawReady || SessionState.GetBool(Ready, false)) Advertise("recovering");
                    if (!Idle || EditorApplication.isPlayingOrWillChangePlaymode)
                    {
                        startup = 0;
                        startupSettings = null;
                        return;
                    }
                    if (startup < 2)
                    {
                        if (startup == 0)
                        {
                            startupSettings = RegressionBaseline.Settings();
                            stableSince = Now;
                        }
                        ++startup;
                        return;
                    }
                    // The package manager can finish saving its project settings after the first idle updates.
                    if (Now - stableSince < 1000) return;
                    if (startupSettings != RegressionBaseline.Settings())
                    {
                        startup = 0;
                        return;
                    }
                    var status = Availability(SessionState.GetBool(Ready, false), EditorUtility.scriptCompilationFailed,
                        UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages().Any(p => p.name == "com.cranevalley.cluewren"));
                    if (state.settings.Length == 0) state.settings = startupSettings;
                    ValidateSettings();
                    Persist();
                    Advertise(status);
                    startup = 3;
                }
                // A connected owner may still be reading its finish reply. CheckConnection
                // enforces the resume deadline when disconnected and the heartbeat while connected.
                if (state.run.Length > 0 && !Alive(state.parent, state.parentBorn))
                {
                    Recover();
                    return;
                }
                // A repeated finish can be the first request in a fresh domain. Count idle updates
                // before dispatch, even while a previous finish reply is awaiting confirmation.
                if (TrackingImport && state.refreshIssued)
                    state.stable = ImportUpdates(state.stable, Idle && state.imported, state.compiling,
                        state.editorCompilation == generation && !EditorUtility.scriptCompilationFailed);
                CheckConnection();
                if (client == null || !client.Connected || state.run.Length == 0)
                {
                    if (state.phase == "stopping") Stopped();
                    return;
                }
                if (state.phase == "starting" || state.phase == "stopping" || state.phase == "refreshing")
                {
                    if (Now >= RecoveryDeadline) { Recover(); return; }
                    if (state.phase == "starting" && Now >= state.until)
                        throw new RegressionFailure("preparation_timeout");
                    EditorApplication.QueuePlayerLoopUpdate();
                    Progress();
                }
                if (state.phase == "held" || state.phase == "playing")
                {
                    if (!EditorApplication.isPlaying || !EditorApplication.isPlayingOrWillChangePlaymode)
                        throw new RegressionFailure("scene_changed");
                    trial.Tick(client, Now);
                }
            }
            catch (Exception e)
            {
                var problem = e is RegressionFailure ? e.Message : "profile_unavailable";
                if (state.phase == "recovering")
                {
                    if (Now >= state.until || e is RegressionFailure) BlockRecovery();
                    else nextRecovery = Now + 500;
                }
                else if (state.phase == "stopping" || problem == "baseline_changed" || problem == "persistence_error")
                {
                    if (state.phase == "stopping" && string.IsNullOrEmpty(state.stopFailure))
                        state.stopFailure = problem;
                    state.verificationFailed |= state.trial.Length > 0;
                    Persist();
                    RestartRequired("The game, its save state or the restored editor changed.");
                }
                if (state.run.Length > 0 && state.failure.Length == 0)
                {
                    state.failure = problem;
                    Persist();
                }
                if ((state.phase == "held" || state.phase == "playing") && client != null)
                    trial?.FailPending(client, problem);
                if (state.run.Length == 0) startup = 0;
                if (lastError != e.Message)
                {
                    lastError = e.Message;
                    Debug.LogError("[Cluewren] Regression editor: " + e);
                }
            }
        }

        internal static string Availability(bool initialized, bool compilationFailed, bool registered)
        {
            // Only an editor that already completed startup can import a fix for a broken script.
            Require(registered && (initialized || !compilationFailed), "profile_unavailable");
            return compilationFailed ? "refreshRequired" : "ready";
        }

        internal static int ImportUpdates(int stable, bool idle, bool compiling, bool pendingReload) =>
            idle && !compiling && !pendingReload ? Math.Min(3, stable + 1) : 0;

        void ValidateSettings()
        {
            RegressionBaseline.CheckSettings();
            Require(state.settings == RegressionBaseline.Settings(), "baseline_changed");
        }

        void Progress()
        {
            if (!string.IsNullOrEmpty(state.stopFailure) || state.failure.Length > 0 && state.phase != "stopping") return;
            if (state.phase == "refreshing")
            {
                if (!state.refreshIssued)
                {
                    state.importStart = DateTime.UtcNow.Ticks;
                    state.inputs = RegressionBaseline.RefreshStamp(out state.missingMeta);
                    state.refreshIssued = true;
                    Persist();
                    Volatile.Write(ref refreshing, true);
                    try
                    {
                        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                        state.imported = true;
                    }
                    catch (Exception) { state.failure = "refresh_failed"; }
                    finally
                    {
                        if (Volatile.Read(ref importErrors) != 0) state.failure = "refresh_failed";
                        Persist();
                    }
                    return;
                }
                if (state.stable >= 3)
                {
                    Require(!EditorUtility.scriptCompilationFailed, "refresh_failed");
                    ValidateSettings();
                    Volatile.Write(ref refreshing, false);
                    Require(Volatile.Read(ref importErrors) == 0, "refresh_failed");
                    state.phase = "completed";
                    Persist();
                }
                return;
            }
            if (state.phase == "starting")
            {
                if (!state.playRequested)
                {
                    Require(generation == state.startedIn && EditorHost.PrepareStartScene(state.scene), "registry_mismatch");
                    state.playRequested = true;
                    Persist();
                    EditorApplication.EnterPlaymode();
                    return;
                }
                Require(generation <= state.startedIn + 1, "registry_mismatch");
                if (generation == state.startedIn || !EditorApplication.isPlaying || !Idle) return;
                if (baseline == null) baseline = new RegressionBaseline();
                if (!baseline.Profile.ReadyAndHeld) return;
                ValidateSettings();
                Require(baseline.Registry == state.registry && baseline.Assemblies() == state.assemblies, "registry_mismatch");
                Require(baseline.Persistence(state.trial, state.store) == state.saves, "persistence_error");
                Require(baseline.MutableAssets() == state.mutable, "baseline_changed");
                state.releasePending = true;
                Persist();
                trial = new RegressionTrial(baseline.Profile, baseline.Scene(state.scene), state.trial,
                    Json.ParseObject(state.definition));
                state.phase = "held";
                Persist();
                return;
            }
            if (!Stopped()) return;
            RestoreScene();
            state.phase = "restored";
            state.playRequested = false;
            Persist();
        }

        bool Stopped()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isPlaying)
            {
                if (state.playRequested && EditorApplication.isPlaying) CheckOriginalAssets();
                if (state.playRequested && EditorApplication.isPlayingOrWillChangePlaymode)
                    EditorApplication.ExitPlaymode();
                return false;
            }
            return Idle;
        }

        void RestoreScene()
        {
            EditorHost.RestoreStartScene();
            var restored = EditorSceneManager.playModeStartScene;
            string path = restored == null ? "" : AssetDatabase.GetAssetPath(restored);
            Require(path == state.previous && (path.Length == 0 || AssetDatabase.AssetPathToGUID(path) == state.previousGuid),
                "baseline_changed");
            ValidateSettings();
        }

        bool ReleaseInputs(bool checkAssets = true)
        {
            if (!state.releasePending) return true;
            if (trial != null ? !trial.Freeze() : baseline == null || !baseline.Profile.Freeze()) return false;
            state.releasePending = false;
            if (checkAssets) CheckOriginalAssets();
            return true;
        }

        void CheckOriginalAssets(bool atExit = false)
        {
            if (checkedAssets && !atExit) return;
            // Exiting play mode can discard a modified in-memory asset before the Edit Mode check sees it.
            checkedAssets = true;
            try
            {
                baseline ??= new RegressionBaseline();
                state.verificationFailed |= baseline.MutableAssets() != state.mutable;
            }
            catch (Exception) { state.verificationFailed = true; }
            if (state.verificationFailed)
            {
                Persist();
                RestartRequired("An original game asset changed in play mode.");
            }
        }

        void Recover()
        {
            if (state.phase == "recovering" || state.phase == "blocked") return;
            if (state.run.Length == 0) { Reset(); return; }
            state.until = TrackingImport ? Math.Max(state.until, Now + 30000) : Now + 30000;
            state.phase = "recovering";
            try { state.releaseFailed |= !ReleaseInputs(); }
            catch (Exception) { state.releaseFailed = true; }
            finally
            {
                try { Persist(); }
                finally { Disconnect(); }
            }
            Advertise("recovering");
        }

        void BlockRecovery()
        {
            state.phase = "blocked";
            try { Persist(); }
            finally { RestartRequired("Could not confirm input release or restoration."); }
        }

        void RestoreOrWait()
        {
            if (Now < nextRecovery) return;
            EditorApplication.QueuePlayerLoopUpdate();
            if (!Stopped())
            {
                if (Now >= state.until) BlockRecovery();
                else nextRecovery = Now + 100;
                return;
            }
            RestoreScene();
            state.playRequested = false;
            if (state.releaseFailed || state.releasePending || state.verificationFailed) { BlockRecovery(); return; }
            if (state.saves.Length > 0)
            {
                var current = new RegressionBaseline();
                Require(current.Persistence(state.trial, state.store) == state.saves, "persistence_error");
                Require(Json.Str(current.Snapshot(false, state.settings), "baselineHash") == state.baseline, "baseline_changed");
            }
            else if (state.store.Length > 0)
                Require(RegressionBaseline.DefaultStore() == state.store, "persistence_error");
            Reset();
        }

        static Map Status(string id, string status) => new Map { ["id"] = id, ["state"] = status };

        void StartChange(Map data, string phase, int limit)
        {
            long until = (long)Json.Num(data, "until", 0);
            Require(until > Now && until <= Now + limit * 1000L + 1000L, "invalid_result");
            if (phase == "refreshing") state.refresh = Json.Str(data, "id");
            state.phase = phase;
            state.until = until;
            state.startedIn = generation;
            state.stable = 0;
            Persist();
        }

        public void Handle(long request, string op, Map args)
        {
            bool verifying = false;
            try
            {
                Require(client.Connected && Json.Str(args, "runId") == invitedRun && Volatile.Read(ref expired) == 0,
                    "editor_busy");
                if (activeRun != null && Now - Interlocked.Read(ref lastBeat) >= 10000)
                {
                    Interlocked.Exchange(ref expired, 1);
                    throw new RegressionFailure("editor_busy");
                }
                var data = Json.Obj(args, "payload");
                Require(data != null, "invalid_result");
                if (op == "regression.finish" && state.run.Length == 0 && Json.Bool(data, "interruptedAcquire", false))
                {
                    // The acquisition could have been refused while the caller was cancelling its wait.
                    Require(activeRun == invitedRun && state.phase == "idle" && state.session.Length == 0 &&
                        state.trial.Length == 0 && state.saves.Length == 0 && !state.playRequested &&
                        !state.releasePending && !state.releaseFailed && !state.verificationFailed &&
                        !SessionState.GetBool(Restart, false) && ReadInvite(confirm: true), "editor_busy");
                    client.Respond(request, Status(invitedRun, "notAcquired"));
                    return;
                }
                if (op != "regression.acquire")
                    Require(state.run == invitedRun && state.session == client.SessionId &&
                        Alive(state.parent, state.parentBorn), "editor_busy");
                verifying = op == "regression.verify";
                var response = Dispatch(request, op, data);
                if (response != null) client.Respond(request, response);
                // Send the input acknowledgement before serializing the registered assets.
                if (op == "regression.freeze") CheckOriginalAssets();
            }
            catch (Exception e)
            {
                if (verifying)
                {
                    state.verificationFailed = true;
                    Persist();
                    RestartRequired("Could not verify the restored trial.");
                }
                else if (e is RegressionFailure && (e.Message == "baseline_changed" || e.Message == "persistence_error"))
                    RestartRequired("The game or its save state changed.");
                if (!(e is RegressionFailure)) Debug.LogError("[Cluewren] Regression command failed: " + e);
                client.RespondError(request, e is RegressionFailure ? e.Message : "invalid_result");
            }
        }

        Map Dispatch(long request, string op, Map data)
        {
            string id = Json.Str(data, "id");
            bool stopping = op == "regression.status" && Json.Str(data, "action") == "stop";
            bool cleanup = stopping || op == "regression.freeze" || op == "regression.stop" ||
                op == "regression.verify" || op == "regression.finish";
            if (!cleanup && state.failure.Length > 0) throw new RegressionFailure(state.failure);
            if (!cleanup && SessionState.GetBool(Restart, false)) throw new RegressionFailure("baseline_changed");

            switch (op)
            {
                case "regression.acquire":
                    Require(state.run.Length == 0 && state.phase == "idle" && !SessionState.GetBool(Restart, false), "editor_busy");
                    Require(activeRun == invitedRun && ReadInvite(confirm: true), "editor_busy");
                    RegressionBaseline.CheckEdit(beforeRefresh: true);
                    ValidateSettings();
                    var previous = EditorSceneManager.playModeStartScene;
                    var path = previous != null ? AssetDatabase.GetAssetPath(previous) : "";
                    var guid = previous != null ? AssetDatabase.AssetPathToGUID(path) : "";
                    // A rejected acquisition has no matching finish. Publish before taking ownership.
                    try { Advertise("busy"); }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                    {
                        throw new RegressionFailure("profile_unavailable");
                    }
                    state.previous = path;
                    state.previousGuid = guid;
                    state.run = invitedRun;
                    state.parent = invited.Pid;
                    state.parentBorn = invitedBorn;
                    state.session = client.SessionId;
                    state.phase = "acquired";
                    Persist();
                    return Status(state.run, "ready");
                case "regression.refresh":
                    if (state.refresh == id && id.Length > 0) return Status(id, "accepted");
                    Require(state.phase == "acquired" && Guid.TryParseExact(id, "D", out _), "invalid_result");
                    StartChange(data, "refreshing", 180);
                    return Status(id, "accepted");
                case "regression.status":
                    var action = Json.Str(data, "action");
                    Require((action == "refresh" || action == "start" || action == "stop") &&
                        id == (action == "refresh" ? state.refresh : state.trial) && id.Length > 0, "invalid_result");
                    if (stopping && !string.IsNullOrEmpty(state.stopFailure)) throw new RegressionFailure(state.stopFailure);
                    if (stopping && state.phase != "stopping" && state.phase != "restored")
                        return Status(id, "notStarted");
                    return Status(id, state.phase == "starting" || state.phase == "stopping" || state.phase == "refreshing"
                        ? "running" : state.phase);
                case "regression.baseline":
                    Require(state.phase == "completed", "invalid_result");
                    try { return CaptureBaseline(); }
                    catch (Exception e)
                    {
                        state.failure = e is RegressionFailure ? e.Message : "invalid_result";
                        Persist();
                        throw;
                    }
                case "regression.before":
                    Require(state.phase == "ready" && Guid.TryParseExact(id, "D", out _), "invalid_result");
                    ValidateBaseline();
                    checkedAssets = false;
                    state.saves = baseline.Persistence(id, state.store);
                    state.trial = id;
                    state.phase = "prepared";
                    Persist();
                    return new Map { ["baselineHash"] = state.baseline };
                case "regression.start":
                    Require(state.phase == "prepared" && id == state.trial, "invalid_result");
                    RegressionBaseline.CheckEdit();
                    var description = Json.Obj(data, "payload");
                    state.scene = baseline.Scene(Json.Str(description, "startMap")).Path;
                    state.definition = Json.Write(Json.Obj(description, "definition"));
                    StartChange(data, "starting", 120);
                    return Status(id, "accepted");
                case "regression.release":
                    Require(state.phase == "held" && id == state.trial, "gate_error");
                    var gate = trial.ReleaseGate();
                    state.phase = "playing";
                    Persist();
                    return gate;
                case "regression.apply":
                    Require(state.phase == "playing" && Json.Str(data, "trialId") == state.trial, "invalid_result");
                    trial.Request(request, data, false);
                    return null;
                case "regression.sample":
                    Require((state.phase == "held" || state.phase == "playing") && id == state.trial, "invalid_result");
                    trial.Request(request, data, true);
                    return null;
                case "regression.freeze":
                    Require((state.phase == "held" || state.phase == "playing" || state.phase == "frozen") &&
                        id == state.trial && id.Length > 0 && trial != null, "invalid_result");
                    Require(ReleaseInputs(checkAssets: false), "gate_error");
                    state.phase = "frozen";
                    Persist();
                    return new Map
                    {
                        ["id"] = id, ["state"] = "frozen",
                        ["failure"] = state.failure.Length > 0 ? state.failure : trial.Failure ?? ""
                    };
                case "regression.stop":
                    Require(id.Length > 0 && id == state.trial, "invalid_result");
                    if (state.phase == "stopping" || state.phase == "restored") return Status(id, "accepted");
                    Require(state.phase == "prepared" || state.phase == "starting" || state.phase == "held" ||
                        state.phase == "playing" || state.phase == "frozen", "invalid_result");
                    Require(trial != null || state.phase == "prepared" || state.phase == "starting", "gate_error");
                    Require(ReleaseInputs(), "gate_error");
                    StartChange(data, "stopping", 30);
                    return Status(id, "accepted");
                case "regression.verify":
                    if (Json.Bool(data, "interruptedBefore", false) && state.phase == "ready" &&
                        state.trial.Length == 0 && state.saves.Length == 0 && !state.verificationFailed &&
                        !state.playRequested && !state.releasePending && Guid.TryParseExact(id, "D", out _))
                    {
                        ValidateBaseline();
                        baseline.Persistence(id, state.store);
                        Require(!SessionState.GetBool(Restart, false), "baseline_changed");
                        return new Map { ["baselineHash"] = state.baseline };
                    }
                    Require((state.phase == "restored" || state.phase == "prepared") && id == state.trial, "invalid_result");
                    Require(!state.verificationFailed, "baseline_changed");
                    ValidateBaseline();
                    Require(state.saves == baseline.Persistence(id, state.store), "persistence_error");
                    Require(!SessionState.GetBool(Restart, false), "baseline_changed");
                    trial = null;
                    state.trial = state.saves = state.definition = state.failure = "";
                    state.phase = "ready";
                    Persist();
                    return new Map { ["baselineHash"] = state.baseline };
                case "regression.finish":
                    // Only a successful verify may consume a prepared trial's restoration record.
                    Require(state.trial.Length == 0 && state.saves.Length == 0 && !state.verificationFailed &&
                        !state.releaseFailed && state.phase != "blocked" &&
                        !state.releasePending && !state.playRequested && !EditorApplication.isPlaying &&
                        !EditorApplication.isPlayingOrWillChangePlaymode &&
                        state.phase != "starting" && state.phase != "stopping" && state.phase != "recovering" &&
                        (!TrackingImport || Idle && (state.failure.Length > 0 || !state.refreshIssued ||
                            state.stable >= 3 && state.imported && !state.compiling && state.editorCompilation != generation)), "editor_busy");
                    RestoreScene();
                    if (state.store.Length > 0)
                        Require(RegressionBaseline.DefaultStore() == state.store, "persistence_error");
                    // A pending import can still reload the domain after the reply is queued.
                    // Keep its original deadline and session so the same owner can repeat finish.
                    state.phase = FinishPhase(state.phase, Json.Bool(data, "interruptedRefresh", false));
                    if (TrackingImport && state.refreshIssued) Volatile.Write(ref refreshing, true);
                    state.failure = FinishFailure(state.failure, TrackingImport && state.refreshIssued &&
                        (Volatile.Read(ref importErrors) != 0 || EditorUtility.scriptCompilationFailed),
                        SessionState.GetBool(Restart, false));
                    Persist();
                    var finished = Status(state.run, "finished");
                    if (state.failure.Length > 0) finished["failure"] = state.failure;
                    return finished;
                default:
                    throw new RegressionFailure("invalid_result");
            }
        }

        Map CaptureBaseline()
        {
            ValidateSettings();
            baseline = new RegressionBaseline();
            var snapshot = baseline.Snapshot(true, state.settings, state.importStart, state.inputs, state.missingMeta);
            state.missingMeta = null;
            state.registry = baseline.Registry;
            state.baseline = Json.Str(snapshot, "baselineHash");
            state.assemblies = baseline.Assemblies();
            state.mutable = baseline.MutableAssets();
            state.store = RegressionBaseline.DefaultStore();
            state.phase = "ready";
            Persist();
            return snapshot;
        }

        void ValidateBaseline()
        {
            ValidateSettings();
            baseline = new RegressionBaseline();
            Require(baseline.Registry == state.registry, "registry_mismatch");
            var current = baseline.Snapshot(false, state.settings);
            Require(Json.Str(current, "baselineHash") == state.baseline, "baseline_changed");
        }
    }
}
