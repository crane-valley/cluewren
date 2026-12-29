using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace Cluewren.Editor
{
    internal sealed partial class RegressionHost : IRegressionChannel
    {
        [Serializable]
        sealed class State
        {
            public string editor = "", project = "", settings = "", session = "", run = "", trial = "", phase = "idle";
            public string previous = "", previousGuid = "", registry = "", baseline = "", assemblies = "", saves = "";
            public string refresh = "", scene = "", definition = "", failure = "", stopFailure = "";
            public string inputs = "", mutable = "", store = "";
            public string[] missingMeta;
            public long editorBorn, parentBorn, received, until, importStart;
            public int pid, parent, startedIn, stable, editorCompilation;
            public bool playRequested, refreshIssued, compiling, imported, releasePending, releaseFailed, verificationFailed;
        }

        const string Record = "Cluewren.Regression.V1";
        const string Domain = "Cluewren.Regression.Domain";
        const string Ready = "Cluewren.Regression.Ready";
        const string Restart = "Cluewren.Regression.Restart";

        internal static bool Requested => PlaytestClient.Flag("CluewrenRegression") ||
            PlaytestClient.Flag("CluewrenLaunchId") || PlaytestClient.Flag("CluewrenReadyDir");

        static void RestartRequired(string reason = "The baseline changed.")
        {
            if (SessionState.GetBool(Restart, false)) return;
            SessionState.SetBool(Restart, true);
            Debug.LogError("[Cluewren] " + reason + " Close and restart this dedicated editor.");
        }

        readonly string root = Path.Combine(Discovery.Folder(), "regression-v1");
        readonly string launch = PlaytestClient.Arg("CluewrenLaunchId");
        readonly string readyDirectory = PlaytestClient.Arg("CluewrenReadyDir");
        readonly int pid = Process.GetCurrentProcess().Id;
        readonly long born = Born(Process.GetCurrentProcess().Id);
        readonly int generation = SessionState.GetInt(Domain, 0) + 1;
        State state;
        PlaytestClient client;
        RegressionBaseline baseline;
        RegressionTrial trial;
        Invite invited;
        string invitedRun, advertised;
        long invitedBorn, nextCheck, nextStopCheck, lastBeat, pulse;
        int expired;
        readonly object heartbeat = new object();
        volatile string activeRun;
        bool connected, quitting, launchLost, withdrawReady;
        int startup;

        [DllImport("kernel32.dll")]
        static extern ulong GetTickCount64();

        static long Now => (long)GetTickCount64();

        static long Born(int id)
        {
            using (var process = Process.GetProcessById(id))
                return process.HasExited ? 0 : new DateTimeOffset(process.StartTime.ToUniversalTime()).ToUnixTimeMilliseconds();
        }

        static bool Alive(int id, long started)
        {
            try { return id > 0 && started > 0 && Born(id) == started; }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
            catch (System.ComponentModel.Win32Exception) { return false; }
        }

        internal static void Install()
        {
            if (!PlaytestClient.Flag("CluewrenConnect") || !PlaytestClient.Flag("CluewrenRegression") ||
                Application.platform != RuntimePlatform.WindowsEditor ||
                !Application.unityVersion.StartsWith("6000.", StringComparison.Ordinal))
            {
                Debug.LogError("[Cluewren] Regression tests require Unity 6 on Windows with -CluewrenConnect -CluewrenRegression.");
                return;
            }
            var instance = new RegressionHost();
            bool valid;
            try { valid = instance.ValidLaunch(); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException)
            {
                valid = false;
            }
            if (!valid)
            {
                if (!SessionState.GetBool(Ready, false))
                {
                    Debug.LogError("[Cluewren] Supply a new -CluewrenLaunchId and an empty, local -CluewrenReadyDir together.");
                    return;
                }
                // Losing the job folder must not disable restoration across a domain reload.
                instance.launchLost = true;
                RestartRequired("The launch directory is no longer available.");
            }
            instance.Enable();
        }

        bool ValidLaunch()
        {
            if (launch.Length == 0 && readyDirectory.Length == 0)
                return !PlaytestClient.Flag("CluewrenLaunchId") && !PlaytestClient.Flag("CluewrenReadyDir");
            if (!Guid.TryParseExact(launch, "D", out var id) || id == Guid.Empty || readyDirectory.Length < 4 ||
                readyDirectory[1] != ':' || (readyDirectory[2] != '\\' && readyDirectory[2] != '/') ||
                !Path.IsPathRooted(readyDirectory) || !Directory.Exists(readyDirectory) ||
                new DriveInfo(Path.GetPathRoot(readyDirectory)).DriveType != DriveType.Fixed ||
                !Native.OwnedByCurrentUser(readyDirectory)) return false;
            for (var dir = new DirectoryInfo(readyDirectory); dir != null; dir = dir.Parent)
                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            return SessionState.GetBool(Ready, false) || !Directory.EnumerateFileSystemEntries(readyDirectory).Any();
        }

        internal static bool ResumesAfterReload(string phase) =>
            phase == "starting" || phase == "stopping" || phase == "refreshing" || phase == "finishingRefresh";

        internal static string FinishPhase(string phase, bool interruptedRefresh) =>
            phase == "finishingRefresh" || interruptedRefresh && (phase == "refreshing" || phase == "completed")
                ? "finishingRefresh" : "finishing";

        bool TrackingImport => state.phase == "refreshing" || state.phase == "finishingRefresh";

        internal static string FinishFailure(string failure, bool importFailed, bool restartRequired) =>
            !string.IsNullOrEmpty(failure) ? failure : importFailed ? "refresh_failed" :
            restartRequired ? "baseline_changed" : "";

        void Enable()
        {
            SessionState.SetInt(Domain, generation);
            string saved = SessionState.GetString(Record, "");
            state = saved.Length == 0 ? NewState("") : JsonUtility.FromJson<State>(saved);
            if (state == null || state.pid != pid || state.editorBorn != born ||
                state.editor != EditorHost.EditorId() || state.project != EditorHost.Instance.ProjectDir)
            {
                Debug.LogError("[Cluewren] Regression state is inconsistent. Restart the dedicated editor.");
                return;
            }
            EditorApplication.update += Tick;
            EditorApplication.quitting += Quit;
            AssemblyReloadEvents.beforeAssemblyReload += Reload;
            Subscribe();
            if (state.run.Length == 0 || state.phase == "recovering" || state.phase == "blocked") return;
            if (launchLost || state.releasePending || state.releaseFailed || Now >= RecoveryDeadline ||
                !ResumesAfterReload(state.phase))
            {
                recoverOnUpdate = true;
                return;
            }
            state.stable = 0;
            if (TrackingImport && state.refreshIssued)
            {
                Volatile.Write(ref refreshing, true);
                // A compilation callback from the previous domain cannot complete in this one.
                // Progress still checks the live editor flags, compile errors and stable idle updates.
                state.compiling = false;
                state.imported = true;
            }
            Persist();
        }

        State NewState(string settings) => new State
        {
            editor = EditorHost.EditorId(), pid = pid, editorBorn = born, project = EditorHost.Instance.ProjectDir,
            settings = settings
        };

        void Persist() => SessionState.SetString(Record, JsonUtility.ToJson(state));

        void Reload()
        {
            if (TrackingImport && state.failure.Length == 0 && Volatile.Read(ref importErrors) > 0)
                state.failure = "refresh_failed";
            if (state.phase == "frozen" && state.playRequested && EditorApplication.isPlaying)
                CheckOriginalAssets(atExit: true);
            // A reload outside an expected transition can discard the only handle to a held input.
            try { state.releaseFailed |= !ReleaseInputs(); }
            catch (Exception) { state.releaseFailed = true; }
            Persist();
            if (client != null)
            {
                var saved = client.SaveState();
                state.received = (long)Json.Num(saved, "received", 0);
                if (state.run.Length > 0 && !string.IsNullOrEmpty(client.SessionId)) state.session = client.SessionId;
                client.CloseForReload();
            }
            Persist();
        }

        bool TryQuit()
        {
            if (launchLost || readyDirectory.Length == 0 || Now < nextStopCheck ||
                (state.run.Length > 0 && state.phase != "blocked")) return false;
            nextStopCheck = Now + 250;
            string done = Path.Combine(readyDirectory, "stop-" + launch);
            if (!File.Exists(done) || !Native.OwnedByCurrentUser(done) ||
                EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isPlaying) return false;
            EditorApplication.Exit(0);
            return true;
        }

        void Quit()
        {
            quitting = true;
            try { ReleaseInputs(); }
            finally
            {
                try { EditorHost.RestoreStartScene(); }
                finally
                {
                    Disconnect();
                    var path = Discovery.AdvertPath(root, pid);
                    if (File.Exists(path) && Native.OwnedByCurrentUser(path)) File.Delete(path);
                }
            }
        }

        static void Publish(string path, Map data, bool replace)
        {
            string parent = Path.GetDirectoryName(path);
            Directory.CreateDirectory(parent);
            if (!Native.OwnedByCurrentUser(parent)) throw new RegressionFailure("profile_unavailable");
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var bytes = Encoding.UTF8.GetBytes(Json.Write(data));
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                long end = Now + 5000;
                for (;;)
                {
                    try
                    {
                        if (replace && File.Exists(path)) File.Replace(temp, path, null);
                        else File.Move(temp, path);
                        break;
                    }
                    catch (Exception e) when ((e is IOException || e is UnauthorizedAccessException) && Now < end &&
                        ((e.HResult & 65535) == 5 || (e.HResult & 65535) == 32 || (e.HResult & 65535) == 33))
                    {
                        Thread.Sleep(40);
                    }
                }
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        void Advertise(string status)
        {
            if ((status == "ready" || status == "refreshRequired") && SessionState.GetBool(Restart, false))
                status = "restartRequired";
            if (advertised == status) return;
            advertised = null;
            var message = new Map
            {
                ["version"] = 1, ["pid"] = pid, ["born"] = born, ["editorId"] = state.editor,
                ["projectDir"] = state.project, ["engineVersion"] = Application.unityVersion,
                ["pluginVersion"] = PlaytestClient.PluginVersion, ["state"] = status
            };
            Publish(Discovery.AdvertPath(root, pid), message, true);
            if (status == "ready" && !SessionState.GetBool(Ready, false))
            {
                if (readyDirectory.Length > 0)
                {
                    try
                    {
                        Publish(Path.Combine(readyDirectory, "ready.json"), new Map
                        {
                            ["launchId"] = launch, ["pid"] = pid, ["born"] = born, ["ready"] = true
                        }, false);
                    }
                    catch
                    {
                        // If this write fails too, retry withdrawal before advertising again.
                        withdrawReady = true;
                        Advertise("recovering");
                        throw;
                    }
                }
                SessionState.SetBool(Ready, true);
                Debug.Log("[Cluewren] Ready for regression tests.");
            }
            withdrawReady = false;
            advertised = status;
        }

        bool ReadInvite(bool confirm = false)
        {
            try { return ParseInvite(Discovery.InvitePath(root, pid), confirm); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException ||
                e is FormatException || e is ArgumentException || e is InvalidDataException) { return false; }
        }

        bool ParseInvite(string path, bool confirm)
        {
            if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                !Native.OwnedByCurrentUser(Path.GetDirectoryName(path)) ||
                !Native.OwnedByCurrentUser(path)) return false;
            Map data;
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (file.Length > 65536) return false;
                using (var reader = new StreamReader(file, new UTF8Encoding(false, true)))
                    data = Json.ParseObject(reader.ReadToEnd());
            }
            if (data == null || Json.Num(data, "version", 0) != 1 || Json.Num(data, "editorPid", 0) != pid ||
                Json.Num(data, "editorBorn", 0) != born || Json.Str(data, "editorId") != state.editor) return false;
            int parent = (int)Json.Num(data, "pid", 0);
            long birth = (long)Json.Num(data, "born", 0);
            var run = Json.Str(data, "runId");
            if (!Alive(parent, birth) || !Guid.TryParseExact(run, "D", out _) ||
                Discovery.CheckUrl(Json.Str(data, "url"), out var uri) != null) return false;
            if (state.run.Length > 0 && (state.run != run || parent != state.parent || birth != state.parentBorn)) return false;
            var secret = Convert.FromBase64String(Json.Str(data, "secret"));
            if (secret.Length != 32) return false;
            if (confirm) return invitedRun == run && invitedBorn == birth && invited.Pid == parent &&
                invited.Url == uri && invited.Secret.SequenceEqual(secret);
            invited = new Invite { Url = uri, Pid = parent, Secret = secret };
            invitedBorn = birth;
            invitedRun = run;
            return true;
        }

        public Invite Invitation() => invited;

        public void Hello(Map hello)
        {
            hello["regression_editor"] = state.editor;
            hello["regression_run"] = invitedRun;
            hello["features"] = new List<object> { "regression-v1" };
        }

        // The next editor update may come after a long Start callback in the resumed domain.
        public void Welcomed(string session)
        {
            if (state.run.Length > 0 && session != state.session) return;
            lock (heartbeat)
            {
                Interlocked.Exchange(ref lastBeat, Now);
                activeRun = invitedRun;
            }
        }

        // Called only by the receive loop. It never reads Unity objects or the mutable recovery record.
        public bool Heartbeat(string text)
        {
            string owner = activeRun;
            if (owner == null || !text.StartsWith("{\"type\":\"regressionHeartbeat\"", StringComparison.Ordinal)) return false;
            var data = Json.ParseObject(text);
            long next = (long)Json.Num(data, "pulse", 0);
            lock (heartbeat)
            {
                if (owner != activeRun || Json.Str(data, "runId") != owner || next <= pulse) return false;
                long now = Now;
                if (now - Interlocked.Read(ref lastBeat) >= 10000) Interlocked.Exchange(ref expired, 1);
                if (Volatile.Read(ref expired) != 0) return false;
                pulse = next;
                Interlocked.Exchange(ref lastBeat, now);
                return true;
            }
        }

        void Connect()
        {
            if (!ReadInvite()) return;
            client = new PlaytestClient(EditorHost.Instance) { Regression = this };
            connected = false;
            if (state.run.Length > 0) client.Resume(state.session, false, received: state.received);
            else client.Connect();
        }

        void CheckConnection()
        {
            if (client == null)
            {
                if (state.run.Length > 0 && Now >= RecoveryDeadline) Recover();
                else if (Now >= nextCheck)
                {
                    nextCheck = Now + 250;
                    if (state.run.Length > 0 || !SessionState.GetBool(Restart, false)) Connect();
                }
                return;
            }
            if (!connected && state.run.Length == 0 && Now >= nextCheck)
            {
                nextCheck = Now + 250;
                if (!ReadInvite(confirm: true)) { Reset(); return; }
            }
            if (!EditorApplication.isPlaying || EditorApplication.isPaused) client.Tick();
            if (!client.WantConnected) { Recover(); return; }
            if (client.Connected)
            {
                if (!connected)
                {
                    if (state.run.Length > 0 && client.SessionId != state.session) { Recover(); return; }
                    connected = true;
                }
                if (Now - Interlocked.Read(ref lastBeat) >= 10000) Interlocked.Exchange(ref expired, 1);
                if (Volatile.Read(ref expired) != 0) Recover();
            }
            else if (connected || !Alive(invited.Pid, invitedBorn) || (state.run.Length > 0 && Now >= RecoveryDeadline))
                Recover();
        }

        public string Disconnected()
        {
            lock (heartbeat) activeRun = null;
            return state.run.Length > 0 ? state.session : null;
        }

        void Disconnect()
        {
            Disconnected();
            client?.Shutdown();
            client = null;
            connected = false;
            invited = null;
        }

        void Reset()
        {
            Disconnect();
            state = NewState(state.settings);
            trial = null;
            baseline = null;
            nextCheck = Now + 500;
            startup = 0;
            startupSettings = lastError = null;
            nextRecovery = 0;
            targets = null;
            Volatile.Write(ref refreshing, false);
            Interlocked.Exchange(ref importErrors, 0);
            Interlocked.Exchange(ref pulse, 0);
            Interlocked.Exchange(ref expired, 0);
            Persist();
            Advertise(SessionState.GetBool(Restart, false) ? "restartRequired" : "recovering");
        }
    }
}
