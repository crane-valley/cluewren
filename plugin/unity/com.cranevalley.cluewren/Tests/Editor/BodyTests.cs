using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Cluewren.Editor;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Cluewren.Tests
{
    public class BodyTests
    {
        static GameObject Box(string name, float x, float y, float width, float height)
        {
            var go = new GameObject(name);
            go.transform.position = new Vector3(x, y, 0);
            go.AddComponent<BoxCollider2D>().size = new Vector2(width, height);
            return go;
        }

        static Dictionary<string, object> Args(params (string, object)[] entries) => entries.ToDictionary(e => e.Item1, e => e.Item2);

        [UnityTest]
        public IEnumerator A2DBodyTellsItsVelocityAndWalksFallsAndStopsAsOne()
        {
            yield return new EnterPlayMode();
            var sent = new List<string>();
            var client = new PlaytestClient(EditorHost.Instance) { TestWire = sent.Add };
            Dictionary<string, object> Answer(long id) => sent.Select(Json.ParseObject).FirstOrDefault(m => Json.Num(m, "id", 0) == id);
            var problems = new List<string>();
            try
            {
                client.TestConnected(true);
                Box("Floor", 0, -1, 40, 1);
                Box("Wall", 2, 0, 0.2f, 20);
                var player = Box("Walker", 0, 3, 1, 1);
                var body = player.AddComponent<Rigidbody2D>();
                body.freezeRotation = true;

                body.linearVelocity = new Vector2(3, 0);
                Ops.Handle(client, 1, "transforms", Args(("objects", new List<object> { Paths.Of(player) })));
                var told = Json.Obj(Json.Obj(Json.Obj(Json.Obj(Answer(1), "result"), "objects"), Paths.Of(player)), "velocity");
                if (Json.Num(told, "Y", 0) != 300) problems.Add("its velocity is " + Json.Write(told));
                body.linearVelocity = Vector2.zero;

                Ops.Handle(client, 2, "context", Args(("player", Paths.Of(player))));
                Ops.Handle(client, 3, "move", Args(("direction", Args(("Y", 1.0))), ("seconds", 1.5), ("via", "controller")));
                for (var until = Time.realtimeSinceStartup + 20; Time.realtimeSinceStartup < until && Answer(3) == null;) yield return null;
                if (Answer(3) == null) problems.Add("the walk had no end");
                var at = (Vector2)player.transform.position;
                if (at.x < 1f || at.x > 1.5f) problems.Add($"it walked to x {at.x}, not to the wall at 1.4");
                if (at.y > 0.5f) problems.Add($"it hangs at y {at.y}");
            }
            finally
            {
                client.Shutdown();
            }
            yield return new ExitPlayMode();
            Assert.IsEmpty(problems, string.Join("; ", problems));
        }

        [UnityTest]
        public IEnumerator ALongFallIsTimedByTheGamesClock()
        {
            yield return new EnterPlayMode();
            var sent = new List<string>();
            var client = new PlaytestClient(EditorHost.Instance) { TestWire = sent.Add };
            bool Told() => sent.Any(m => m.Contains("\"long_fall\""));
            var problems = new List<string>();
            try
            {
                client.TestConnected(true);
                var player = new GameObject("Faller", typeof(SphereCollider), typeof(Rigidbody));
                Ops.Handle(client, 1, "context", Args(("player", Paths.Of(player))));
                Ops.Handle(client, 2, "detectors", Args(("long_fall_seconds", 2.0)));
                var started = Time.timeAsDouble;
                for (var until = Time.realtimeSinceStartup + 20; Time.realtimeSinceStartup < until && Time.timeAsDouble < started + 1;) yield return null;
                Ops.Handle(client, 3, "pause", Args(("paused", true)));
                for (var until = Time.realtimeSinceStartup + 3; Time.realtimeSinceStartup < until;) yield return null;
                if (Told()) problems.Add("reported while the game was paused");
                Ops.Handle(client, 4, "pause", Args(("paused", false)));
                for (var until = Time.realtimeSinceStartup + 30; Time.realtimeSinceStartup < until && Time.timeAsDouble < started + 4 && !Told();) yield return null;
                if (!Told()) problems.Add($"not reported after {Time.timeAsDouble - started:0.0} s of the game's time, {-player.transform.position.y:0} m down");
            }
            finally
            {
                Time.timeScale = 1f;
                AudioListener.pause = false;
                client.Shutdown();
            }
            yield return new ExitPlayMode();
            Assert.IsEmpty(problems, string.Join("; ", problems));
        }
    }
}
