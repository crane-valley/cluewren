using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Object = UnityEngine.Object;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace Cluewren.Editor
{
    // Place the implementation in an Editor-only assembly. Each domain constructs it afresh.
    public abstract class RegressionProfile
    {
        public abstract bool Stateless { get; }
        public abstract string SaveRoot(string trialId);
        public abstract string[] PlayerPrefsKeys { get; }
        public abstract IEnumerable<RegressionScene> Scenes();
        public virtual IEnumerable<Object> AdditionalAssets() => Array.Empty<Object>();
        public abstract bool ReadyAndHeld { get; }
        public abstract void Attach(RegressionEvents events);
        public abstract bool ReleaseGate();
        public virtual RegressionNavigation Navigation() => null;
        public abstract bool Press(RegressionInput input);
        public abstract bool Release(RegressionInput input);
        public abstract bool Freeze();
    }

    public sealed class RegressionScene
    {
        public readonly string Path;
        public readonly string Guid;
        public readonly bool ChecksTargets;
        internal readonly Dictionary<string, RegressionRead> Reads = new Dictionary<string, RegressionRead>();
        internal readonly Dictionary<string, RegressionInteraction> Interactions = new Dictionary<string, RegressionInteraction>();

        public RegressionScene(string path, string guid, bool checksTargets = true)
        {
            Path = path;
            Guid = guid;
            ChecksTargets = checksTargets;
        }

        public void RegisterRead<T>(string id, Func<T?> getter) where T : struct
        {
            if (getter == null || typeof(T) != typeof(bool) && typeof(T) != typeof(int))
                throw new ArgumentException("A regression getter returns bool or int.");
            Reads.Add(id, new RegressionRead(typeof(T) == typeof(bool) ? "bool" : "int", () => getter(), getter.Method.DeclaringType));
        }

        public void RegisterInteraction(string key, string target, string command, params string[] results)
        {
            if (!ChecksTargets || results.Length == 0 ||
                Interactions.Values.Any(i => i.Target == target && i.Command == command))
                throw new ArgumentException("Regression interactions need a unique target and command.");
            Interactions.Add(key, new RegressionInteraction(target, command, results));
        }

        internal Map Describe() => new Map
        {
            ["path"] = Path, ["guid"] = Guid, ["checksTargets"] = ChecksTargets,
            ["reads"] = Reads.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new Map
                { ["id"] = p.Key, ["type"] = p.Value.Type }).ToList(),
            ["interactions"] = Interactions.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new Map
            {
                ["key"] = p.Key, ["target"] = p.Value.Target, ["command"] = p.Value.Command,
                ["results"] = p.Value.Results.ToList()
            }).ToList()
        };
    }

    internal sealed class RegressionRead
    {
        internal readonly string Type;
        internal readonly Func<object> Get;
        internal readonly Type Owner;

        internal RegressionRead(string type, Func<object> get, Type owner)
        {
            Type = type;
            Get = get;
            Owner = owner;
        }
    }

    internal sealed class RegressionInteraction
    {
        internal readonly string Target, Command;
        internal readonly string[] Results;

        internal RegressionInteraction(string target, string command, string[] results)
        {
            Target = target;
            Command = command;
            Results = results;
        }
    }

    public sealed class RegressionNavigation
    {
        readonly string context;
        readonly Vector3? position;
        readonly float yawDegrees;

        public RegressionNavigation(string context)
        {
            this.context = context;
        }

        public RegressionNavigation(string context, Vector3 position, float yawDegrees) : this(context)
        {
            this.position = position;
            this.yawDegrees = yawDegrees;
        }

        internal Map Describe() => new Map
        {
            ["context"] = context,
            ["pose"] = position is Vector3 point ? new Map
            {
                ["x"] = point.x, ["y"] = point.y, ["z"] = point.z, ["yawDegrees"] = yawDegrees
            } : null
        };
    }

    public sealed class RegressionInput
    {
        public readonly string Kind, Control;
        public readonly int X, Y;
        public readonly Guid? CorrelationId;

        internal RegressionInput(Map args, Guid? correlation)
        {
            Kind = Json.Str(args, "kind");
            Control = Json.Str(args, "control");
            X = (int)Json.Num(args, "x", 0);
            Y = (int)Json.Num(args, "y", 0);
            CorrelationId = correlation;
        }
    }

    public sealed class RegressionEvents
    {
        readonly Func<Guid?, string, string, bool> before;
        readonly Action<Guid, string> outcome;

        internal RegressionEvents(Func<Guid?, string, string, bool> before, Action<Guid, string> outcome)
        {
            this.before = before;
            this.outcome = outcome;
        }

        // Invoke from the game's command dispatcher, after resolving the target and before changing state.
        public bool BeforeCommand(Guid? correlation, string target, string command) => before(correlation, target, command);

        public void ReportOutcome(Guid correlation, string result) => outcome(correlation, result);
    }

    internal sealed class RegressionFailure : Exception
    {
        internal RegressionFailure(string code) : base(code) { }

        internal static void Require(bool condition, string code)
        {
            if (!condition) throw new RegressionFailure(code);
        }
    }
}
