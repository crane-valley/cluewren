using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine.SceneManagement;
using static Cluewren.Editor.RegressionFailure;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace Cluewren.Editor
{
    // Correlations belong to one trial. Only the game's resolved command can authorize a side effect.
    internal sealed class RegressionCommands
    {
        readonly RegressionScene scene;
        readonly HashSet<string> allowed = new HashSet<string>();
        internal readonly Map Outcomes = new Map();
        internal string Failure { get; private set; }
        internal Guid? Correlation { get; private set; }
        internal bool Waiting => awaiting != null;
        string awaiting;
        int operation;
        bool matched, active, closed;

        internal RegressionCommands(RegressionScene scene) => this.scene = scene;

        internal void Allow(string key)
        {
            Require(scene.Interactions.ContainsKey(key), "registry_mismatch");
            allowed.Add(key);
        }

        internal void Enable()
        {
            Require(!closed && Failure == null, Failure ?? "gate_error");
            active = true;
        }

        internal void Close()
        {
            active = false;
            closed = true;
        }

        bool Accepting()
        {
            if (closed || Failure != null) return false;
            if (!active) Failure = "gate_error";
            return active;
        }

        internal void Begin(int id, string key)
        {
            Require(active && Failure == null && !Waiting && scene.ChecksTargets && id > operation, "invalid_result");
            operation = id;
            if (string.IsNullOrEmpty(key)) return;
            Require(allowed.Remove(key), "invalid_result");
            awaiting = key;
            Correlation = Guid.NewGuid();
        }

        internal bool BeforeCommand(Guid? token, string target, string command)
        {
            if (!Accepting()) return false;
            if (!Waiting && token == null &&
                !scene.Interactions.Values.Any(i => i.Target == target && i.Command == command))
                return true;
            if (!Waiting || token == null || token != Correlation || matched ||
                scene.Interactions[awaiting].Target != target || scene.Interactions[awaiting].Command != command)
            {
                Failure = "target_mismatch";
                return false;
            }
            matched = true;
            return true;
        }

        internal void Report(Guid token, string result, long frame)
        {
            if (!Accepting()) return;
            if (!matched || !Waiting || token != Correlation || !scene.Interactions[awaiting].Results.Contains(result))
            {
                Failure = "invalid_result";
                return;
            }
            Outcomes.Add(awaiting, new Map
            {
                ["operationId"] = operation, ["responseFrame"] = frame, ["resultCode"] = result
            });
            awaiting = null;
            Correlation = null;
            matched = false;
        }
    }

    internal sealed class RegressionTrial
    {
        readonly RegressionProfile profile;
        readonly RegressionScene scene;
        readonly string id;
        readonly Dictionary<string, RegressionRead> reads = new Dictionary<string, RegressionRead>();
        readonly RegressionCommands commands;
        readonly bool useNavigation;
        readonly Scene original;
        long frame = -1;
        long? releaseFrame, completed;
        int last;
        string failure;
        string reported;
        bool frozen, released;
        internal string Failure => failure != null && failure != reported ? failure :
            commands.Failure != reported ? commands.Failure : null;
        RegressionInput input;
        long appliedFrame, releaseAt;
        long pendingId;
        Map pending;
        bool sampling;

        internal RegressionTrial(RegressionProfile profile, RegressionScene scene, string trialId, Map definition)
        {
            this.profile = profile;
            this.scene = scene;
            commands = new RegressionCommands(scene);
            useNavigation = Json.Bool(definition, "useNavigation", false);
            Require(!useNavigation || scene.ChecksTargets, "registry_mismatch");
            id = trialId;
            var active = SceneManager.GetActiveScene();
            Require(active.path == scene.Path && SceneManager.sceneCount == 1, "scene_changed");
            original = active;
            foreach (Map read in (List<object>)definition["reads"])
            {
                string name = Json.Str(read, "id");
                Require(scene.Reads.TryGetValue(name, out var getter) && getter.Type == Json.Str(read, "type"), "registry_mismatch");
                reads.Add(name, getter);
            }
            foreach (Map item in (List<object>)definition["items"])
            {
                string key = Json.Str(item, "interactionKey");
                if (string.IsNullOrEmpty(key)) continue;
                commands.Allow(key);
            }
            Require(profile.Stateless && profile.ReadyAndHeld, "profile_unavailable");
            profile.Attach(new RegressionEvents(commands.BeforeCommand,
                (token, result) => commands.Report(token, result, UnityEngine.Time.frameCount)));
            SceneManager.sceneLoaded += Loaded;
            SceneManager.sceneUnloaded += Unloaded;
            SceneManager.activeSceneChanged += Changed;
        }

        void Loaded(Scene _, LoadSceneMode mode) => failure = "scene_changed";
        void Unloaded(Scene _) => failure = "scene_changed";
        void Changed(Scene previous, Scene current) => failure = "scene_changed";

        internal void Check()
        {
            Require(!frozen && failure == null, failure ?? "gate_error");
            Require(commands.Failure == null, commands.Failure);
            Require(profile.Stateless, "profile_unavailable");
            Require(SceneManager.sceneCount == 1 && SceneManager.GetActiveScene() == original, "scene_changed");
            Require(releaseFrame.HasValue || profile.ReadyAndHeld, "gate_error");
        }

        internal Map ReleaseGate()
        {
            Check();
            Require(!releaseFrame.HasValue && pending == null, "gate_error");
            commands.Enable();
            try
            {
                Require(profile.ReleaseGate(), commands.Failure ?? "gate_error");
                frame = UnityEngine.Time.frameCount;
                releaseFrame = frame;
                Check();
                return new Map { ["trialId"] = id, ["gateReleaseFrame"] = frame };
            }
            catch
            {
                commands.Close();
                throw;
            }
        }

        internal void Request(long request, Map data, bool sample)
        {
            Check();
            Require(pending == null && (sample || releaseFrame.HasValue && !commands.Waiting && scene.ChecksTargets), "invalid_result");
            pendingId = request;
            pending = data;
            sampling = sample;
        }

        internal void Tick(PlaytestClient client, long now)
        {
            if (frozen) return;
            long current = UnityEngine.Time.frameCount;
            if (current <= frame) return;
            frame = current;
            if (pending == null) return;
            try
            {
                Check();
                Map reply;
                if (sampling)
                {
                    if (frame < Json.Num(pending, "minFrame", 0)) return;
                    var values = new Map();
                    Map navigation = null;
                    try
                    {
                        foreach (var pair in reads) values.Add(pair.Key, pair.Value.Get());
                        if (useNavigation && releaseFrame.HasValue && !commands.Waiting)
                            navigation = profile.Navigation()?.Describe();
                    }
                    catch (Exception) { throw new RegressionFailure("getter_error"); }
                    Check();
                    var sample = new Map
                    {
                        ["trialId"] = id, ["frameNumber"] = frame, ["gateReleaseFrame"] = releaseFrame,
                        ["lastAppliedOperationId"] = last == 0 ? (object)null : last,
                        ["lastAppliedFrame"] = completed, ["values"] = values, ["outcomes"] = commands.Outcomes
                    };
                    reply = new Map { ["sample"] = sample, ["navigation"] = navigation };
                }
                else
                {
                    if (input == null)
                    {
                        if (frame < Json.Num(pending, "minApplyFrame", 0)) return;
                        Require(Json.Num(pending, "operationId", 0) == last + 1, "invalid_result");
                        var args = Json.Obj(pending, "input");
                        var key = Json.Str(args, "interactionKey");
                        var hold = Json.Num(args, "holdMs", 0);
                        var kind = Json.Str(args, "kind");
                        Require(hold >= 1 && hold <= 30000 && (kind == "key" || kind == "input" || kind == "move" || kind == "pointer"),
                            "invalid_result");
                        commands.Begin(++last, key);
                        appliedFrame = frame;
                        releaseAt = now + (long)hold;
                        input = new RegressionInput(args, commands.Correlation);
                        bool accepted = profile.Press(input);
                        Check();
                        Require(accepted, "apply_failed");
                        return;
                    }
                    if (now < releaseAt) return;
                    Require(profile.Release(input), "apply_failed");
                    input = null;
                    Check();
                    completed = frame;
                    reply = new Map
                    {
                        ["trialId"] = id, ["operationId"] = last, ["appliedFrame"] = appliedFrame, ["completedFrame"] = completed
                    };
                }
                client.Respond(pendingId, reply);
                pending = null;
            }
            catch (Exception e)
            {
                FailPending(client, e is RegressionFailure ? e.Message : "invalid_result");
            }
        }

        internal void FailPending(PlaytestClient client, string reason)
        {
            if (pending == null) return;
            pending = null;
            if (reason == Failure) reported = reason;
            client.RespondError(pendingId, reason);
        }

        internal bool Freeze()
        {
            if (released) return true;
            if (!frozen)
            {
                // The final observation and the request to freeze can land on different editor updates.
                try
                {
                    if (!UnityEditor.EditorApplication.isPlaying || !UnityEditor.EditorApplication.isPlayingOrWillChangePlaymode ||
                        SceneManager.sceneCount != 1 || SceneManager.GetActiveScene() != original)
                        failure ??= "scene_changed";
                    else if (!profile.Stateless)
                        failure ??= "profile_unavailable";
                    else if (!releaseFrame.HasValue && !profile.ReadyAndHeld)
                        failure ??= "gate_error";
                }
                catch (Exception) { failure ??= "profile_unavailable"; }
                frozen = true;
                commands.Close();
                pending = null;
                SceneManager.sceneLoaded -= Loaded;
                SceneManager.sceneUnloaded -= Unloaded;
                SceneManager.activeSceneChanged -= Changed;
            }
            try
            {
                if (input != null && profile.Release(input)) input = null;
            }
            finally { released = profile.Freeze() && input == null; }
            return released;
        }
    }
}
