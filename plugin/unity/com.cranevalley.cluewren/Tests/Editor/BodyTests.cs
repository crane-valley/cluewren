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
        public IEnumerator OnlyWhatTheEngineMovesHasAVelocity()
        {
            yield return new EnterPlayMode();
            var sent = new List<string>();
            var client = new PlaytestClient(EditorHost.Instance) { TestWire = sent.Add };
            var problems = new List<string>();
#if CLUEWREN_AI
            var walkable = new UnityEngine.AI.NavMeshDataInstance();
#endif
            try
            {
                client.TestConnected(true);
                var plain = new GameObject("Platform");
                var kinematic = new GameObject("Lift", typeof(Rigidbody)).GetComponent<Rigidbody>();
                kinematic.isKinematic = true;
                var still = new GameObject("Crate", typeof(Rigidbody)).GetComponent<Rigidbody>();
                var flying = new GameObject("Ball", typeof(Rigidbody)).GetComponent<Rigidbody>();
                flying.linearVelocity = new Vector3(0, 0, 2);
                var expected = new Dictionary<GameObject, double?>
                {
                    [plain] = null, [kinematic.gameObject] = null, [still.gameObject] = 0, [flying.gameObject] = 200,
                };
#if CLUEWREN_AI
                var ground = new UnityEngine.AI.NavMeshBuildSource
                {
                    shape = UnityEngine.AI.NavMeshBuildSourceShape.Box, size = new Vector3(40, 1, 40), transform = Matrix4x4.Translate(new Vector3(0, -0.5f, 0)),
                };
                walkable = UnityEngine.AI.NavMesh.AddNavMeshData(UnityEngine.AI.NavMeshBuilder.BuildNavMeshData(UnityEngine.AI.NavMesh.GetSettingsByIndex(0),
                    new List<UnityEngine.AI.NavMeshBuildSource> { ground }, new Bounds(Vector3.zero, new Vector3(50, 10, 50)), Vector3.zero, Quaternion.identity));
                var guard = new GameObject("Guard", typeof(UnityEngine.AI.NavMeshAgent)).GetComponent<UnityEngine.AI.NavMeshAgent>();
                guard.SetDestination(new Vector3(0, 0, 18));
                for (var until = Time.realtimeSinceStartup + 20; Time.realtimeSinceStartup < until && guard.velocity.z < 1;) yield return null;
                if (guard.velocity.z < 1) problems.Add("the guard doesn't walk");
                expected[guard.gameObject] = guard.velocity.z * 100;
#endif
                Ops.Handle(client, 1, "transforms", Args(("objects", expected.Keys.Select(go => (object)Paths.Of(go)).ToList())));
                var objects = Json.Obj(Json.Obj(Json.ParseObject(sent.Last()), "result"), "objects");
                foreach (var (go, speed) in expected.Select(e => (e.Key, e.Value)))
                {
                    var told = Json.Obj(Json.Obj(objects, Paths.Of(go)), "velocity");
                    if (speed == null ? told != null : told == null || System.Math.Abs(Json.Num(told, "X", 0) - speed.Value) > 1)
                        problems.Add($"{go.name}: {(told == null ? "null" : Json.Write(told))}, not {speed}");
                }
            }
            finally
            {
#if CLUEWREN_AI
                walkable.Remove();
#endif
                client.Shutdown();
            }
            yield return new ExitPlayMode();
            Assert.IsEmpty(problems, string.Join("; ", problems));
        }

        [UnityTest]
        public IEnumerator APlaceBelowTheLevelIsMeasuredFromAFloorThatCameLater()
        {
            yield return new EnterPlayMode();
            var sent = new List<string>();
            var client = new PlaytestClient(EditorHost.Instance) { TestWire = sent.Add };
            bool Told() => sent.Any(m => m.Contains("\"out_of_world\""));
            var problems = new List<string>();
            try
            {
                client.TestConnected(true);
                new GameObject("Hall", typeof(BoxCollider)).transform.position = new Vector3(0, 0, 0);
                var player = new GameObject("Diver", typeof(CharacterController));
                player.transform.position = new Vector3(0, 2, 0);
                Ops.Handle(client, 1, "context", Args(("player", Paths.Of(player))));
                for (var until = Time.realtimeSinceStartup + 2; Time.realtimeSinceStartup < until;) { client.Tick(); yield return null; }
                new GameObject("Cellar", typeof(BoxCollider)).transform.position = new Vector3(0, -500, 0);
                Physics.SyncTransforms();
                player.transform.position = new Vector3(0, -498, 0);
                for (var until = Time.realtimeSinceStartup + 2; Time.realtimeSinceStartup < until;) { client.Tick(); yield return null; }
                if (Told()) problems.Add("reported in the cellar");
                player.transform.position = new Vector3(0, -900, 0);
                for (var until = Time.realtimeSinceStartup + 10; Time.realtimeSinceStartup < until && !Told();) { client.Tick(); yield return null; }
                if (!Told()) problems.Add("not reported far below the cellar");
                new GameObject("Well", typeof(BoxCollider)).transform.position = new Vector3(0, -950, 0);
                Physics.SyncTransforms();
                for (var until = Time.realtimeSinceStartup + 7; Time.realtimeSinceStartup < until;) { client.Tick(); yield return null; }
                if (sent.Count(m => m.Contains("\"out_of_world\"")) > 1) problems.Add("still reported above the well");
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
