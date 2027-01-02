using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Cluewren.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace Cluewren.Tests
{
    public class EditorSessionTests
    {
        const string FolderKey = "Cluewren.Tests.SceneFolder";
        const string OriginalSceneKey = "Cluewren.Tests.StartScene";
        const string PreparedKey = "Cluewren.Tests.StartPrepared";

        static string ScenePath(string name) => SessionState.GetString(FolderKey, "") + "/" + name + ".unity";

        [SetUp]
        public void SaveTestScenes()
        {
            if (SessionState.GetString(FolderKey, "").Length != 0) return;
            SessionState.SetString(OriginalSceneKey, AssetDatabase.GetAssetPath(EditorSceneManager.playModeStartScene) ?? "");
            var name = "CluewrenTests-" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", name);
            SessionState.SetString(FolderKey, "Assets/" + name);
            foreach (var sceneName in new[] { "Preferred", "Requested" })
                Assert.IsTrue(EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), ScenePath(sceneName), true));
        }

        [TearDown]
        public void RestoreEditor()
        {
            var folder = SessionState.GetString(FolderKey, "");
            if (folder.Length == 0) return;
            EditorHost.RestoreStartScene();
            var original = SessionState.GetString(OriginalSceneKey, "");
            EditorSceneManager.playModeStartScene = original.Length == 0 ? null : AssetDatabase.LoadAssetAtPath<SceneAsset>(original);
            AssetDatabase.DeleteAsset(folder);
            SessionState.EraseString(FolderKey);
            SessionState.EraseString(OriginalSceneKey);
            SessionState.EraseBool(PreparedKey);
        }

        [Test]
        public void ADirtyUntitledSceneStaysOpenWhenPreparingToPlay()
        {
            var setup = EditorSceneManager.GetSceneManagerSetup();
            for (var i = 0; i < SceneManager.sceneCount; ++i)
                if (SceneManager.GetSceneAt(i).isDirty) Assert.Ignore("Run with clean scenes open.");
            var untitledSceneOpen = setup.Length == 0 || setup.Any(scene => string.IsNullOrEmpty(scene.path));
            if (!Application.isBatchMode && untitledSceneOpen)
                Assert.Ignore("Run in batch mode or with saved scenes open.");
            var scenes = EditorBuildSettings.scenes;
            var untitled = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            try
            {
                var unsaved = new GameObject("Unsaved change");
                Assert.IsTrue(EditorSceneManager.MarkSceneDirty(untitled));
                EditorSceneManager.playModeStartScene = null;
                EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath("Requested"), true) };

                Assert.IsTrue(EditorHost.PrepareStartScene(null));

                Assert.IsNull(EditorSceneManager.playModeStartScene);
                Assert.AreEqual(untitled, SceneManager.GetActiveScene());
                Assert.IsTrue(untitled.isDirty);
                Assert.AreEqual(untitled, unsaved.scene);
            }
            finally
            {
                EditorBuildSettings.scenes = scenes;
                EditorSceneManager.SaveScene(untitled, ScenePath("Scratch"));
                if (untitledSceneOpen)
                    EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
                else
                    EditorSceneManager.RestoreSceneManagerSetup(setup);
            }
        }

        [Test]
        public void ASceneIsFoundInAnyCaseWhileOnlyOneHasTheName()
        {
            Assert.AreEqual(ScenePath("Requested"), EditorHost.ScenePath(" requested "));
            Assert.AreEqual(ScenePath("Requested"), EditorHost.ScenePath(ScenePath("Requested").ToUpperInvariant()));

            AssetDatabase.CreateFolder(SessionState.GetString(FolderKey, ""), "Twin");
            Assert.IsTrue(EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), ScenePath("Twin/REQUESTED"), true));
            Assert.IsNull(EditorHost.ScenePath("requested"));
            Assert.AreEqual(ScenePath("Requested"), EditorHost.ScenePath("Requested"));
        }

        [UnityTest]
        public IEnumerator ARequestedPlayModeSceneOverridesAndThenRestoresThePreferredScene()
        {
            PrepareTestStart(ScenePath("Requested"));

            yield return new EnterPlayMode();
            Assert.AreEqual(ScenePath("Requested"), SceneManager.GetActiveScene().path);
            AssertAlreadyPlaying(EditorHost.Instance, ScenePath("Requested"), ScenePath("Preferred"));
            AssertAlreadyPlaying(new PlayerHost(), "Requested", ScenePath("Preferred"), expectedError: 404);
            yield return new ExitPlayMode();

            Assert.AreEqual(ScenePath("Preferred"), AssetDatabase.GetAssetPath(EditorSceneManager.playModeStartScene));
        }

        static void AssertAlreadyPlaying(IPlaytestHost host, string current, string different, double expectedError = 409)
        {
            var sent = new List<string>();
            var client = new PlaytestClient(host) { TestWire = sent.Add };
            try
            {
                client.TestConnected(true);
                Assert.IsTrue(host.Session(client, 1, "start", new Dictionary<string, object> { ["map"] = different }));
                var error = Json.ParseObject(sent.Single());
                Assert.AreEqual(expectedError, error["status"]);
                if (expectedError == 409) StringAssert.Contains("Restart", (string)error["error"]);
                Assert.AreEqual(ScenePath("Requested"), SceneManager.GetActiveScene().path);

                sent.Clear();
                Assert.IsTrue(host.Session(client, 2, "start", new Dictionary<string, object> { ["map"] = current }));
                var result = (Dictionary<string, object>)Json.ParseObject(sent.Single())["result"];
                Assert.AreEqual(ScenePath("Requested"), result["scene"]);

                sent.Clear();
                Assert.IsTrue(host.Session(client, 3, "restart", new Dictionary<string, object> { ["map"] = "NoSuchScene" }));
                Assert.AreEqual(404.0, Json.ParseObject(sent.Single())["status"]);
            }
            finally
            {
                client.Shutdown();
            }
        }

        [UnityTest]
        public IEnumerator ASessionWithNoOverridePlaysAndKeepsThePreferredScene()
        {
            PrepareTestStart(null);

            yield return new EnterPlayMode();
            Assert.AreEqual(ScenePath("Preferred"), SceneManager.GetActiveScene().path);
            yield return new ExitPlayMode();

            Assert.AreEqual(ScenePath("Preferred"), AssetDatabase.GetAssetPath(EditorSceneManager.playModeStartScene));
        }

        [UnityTest]
        public IEnumerator ARepeatedStartDropsAnExportForADeletedSceneWhilePlaying()
        {
            if (!Application.isBatchMode) Assert.Ignore("Run this test in an isolated batch project.");
            PrepareTestStart(null, export: true);

            yield return new EnterPlayMode();
            var path = ScenePath("Requested");
            var sceneExport = Path.Combine(ProjectExport.Folder(EditorHost.Instance.ProjectDir), "scenes", path.Substring("Assets/".Length) + ".txt");
            Assert.IsTrue(File.Exists(sceneExport));
            Assert.IsTrue(AssetDatabase.DeleteAsset(path));
            Assert.AreEqual("stale", ProjectExport.Needed(EditorHost.Instance.ProjectDir));

            var sent = new List<string>();
            var client = new PlaytestClient(EditorHost.Instance) { TestWire = sent.Add };
            try
            {
                client.TestConnected(true);
                Assert.IsTrue(EditorHost.Instance.Session(client, 1, "start", new Dictionary<string, object>()));
                Assert.IsTrue((bool)Json.ParseObject(sent.Single())["ok"]);
                Assert.IsFalse(File.Exists(sceneExport));
                Assert.IsNull(ProjectExport.Needed(EditorHost.Instance.ProjectDir));
            }
            finally
            {
                client.Shutdown();
            }
            yield return new ExitPlayMode();
            Assert.AreEqual("stale", ProjectExport.Needed(EditorHost.Instance.ProjectDir));
        }

        [UnityTest]
        public IEnumerator ARestartReopensEverySceneThatWasOpenAtTheStart()
        {
            if (!Application.isBatchMode) Assert.Ignore("Run this test in an isolated batch project.");
            if (!SessionState.GetBool(PreparedKey, false))
            {
                EditorSceneManager.playModeStartScene = null;
                EditorSceneManager.OpenScene(ScenePath("Preferred"), OpenSceneMode.Single);
                EditorSceneManager.OpenScene(ScenePath("Requested"), OpenSceneMode.Additive);
                SessionState.SetBool(PreparedKey, true);
            }

            yield return new EnterPlayMode();
            var sent = new List<string>();
            var client = new PlaytestClient(EditorHost.Instance) { TestWire = sent.Add };
            var found = new List<string>();
            try
            {
                client.TestConnected(true);
                foreach (var map in new[] { "", ScenePath("Requested") })
                {
                    sent.Clear();
                    EditorApplication.isPaused = map.Length > 0;
                    Ops.Handle(client, 7, "session", new Dictionary<string, object> { ["action"] = "restart", ["map"] = map });
                    Dictionary<string, object> answer = null;
                    for (var i = 0; i < 600 && answer == null; ++i)
                    {
                        yield return null;
                        answer = sent.Select(Json.ParseObject).FirstOrDefault(m => Json.Num(m, "id", 0) == 7);
                    }
                    found.Add(answer == null ? "no answer" : string.Join(", ", Enumerable.Range(0, SceneManager.sceneCount)
                        .Select(SceneManager.GetSceneAt).Where(s => s.isLoaded).Select(s => s.name)));
                }
            }
            finally
            {
                EditorApplication.isPaused = false;
                client.Shutdown();
            }
            yield return new ExitPlayMode();
            EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
            Assert.AreEqual(new[] { "Preferred, Requested", "Requested" }, found);
        }

        static List<object> NotesOfAStart()
        {
            var sent = new List<string>();
            var client = new PlaytestClient(EditorHost.Instance) { TestWire = sent.Add };
            try
            {
                client.TestConnected(true);
                EditorHost.Instance.Session(client, 1, "start", new Dictionary<string, object>());
                return Json.List(Json.Obj(Json.ParseObject(sent.Single()), "result"), "notes") ?? new List<object>();
            }
            finally
            {
                client.Shutdown();
            }
        }

        [UnityTest]
        public IEnumerator AGameTheUserStartedIsKeptAndTheAnswerNamesWhatChangedSince()
        {
            PrepareTestStart(null);

            yield return new EnterPlayMode();
            var folder = SessionState.GetString(FolderKey, "");
            var before = NotesOfAStart();
            foreach (var name in new[] { "Changed.txt", "Later.txt" }) File.WriteAllText(Path.Combine(Application.dataPath, "..", folder, name), "new");
            var notes = NotesOfAStart();
            yield return new ExitPlayMode();

            Assert.IsEmpty(before.Where(n => ((string)n).Contains("changed after")));
            CollectionAssert.AreEqual(new[]
            {
                folder + "/Changed.txt and 1 more file changed after the user had started this game from the editor, so it may still play the old version.",
                "It was not started again, because that ends the user's progress in it. To play what is on disk, call "
                + "game.Request(\"session\", new { action = \"restart\", fresh = true }, timeout: 90).",
            }, notes.Take(2), string.Join("\n", notes));
        }

        [UnityTest]
        public IEnumerator AStartNamesWhatIsNotSavedAndALevelThatStartsOverIsAsItWasSaved(
            [Values("", "Preferred", "Beside", "Requested")] string start)
        {
            if (!Application.isBatchMode) Assert.Ignore("Run this test in an isolated batch project.");
            if (!SessionState.GetBool(PreparedKey, false)) PrepareUnsaved(start);

            yield return new EnterPlayMode();
            var notes = NotesOfAStart();
            var found = new List<bool> { GameObject.Find("UnsavedMarker") != null };
            var sent = new List<string>();
            var client = new PlaytestClient(EditorHost.Instance) { TestWire = sent.Add };
            try
            {
                client.TestConnected(true);
                Ops.Handle(client, 7, "session", new Dictionary<string, object> { ["action"] = "restart" });
                for (var i = 0; i < 600 && !sent.Select(Json.ParseObject).Any(m => Json.Num(m, "id", 0) == 7); ++i) yield return null;
                found.Add(GameObject.Find("UnsavedMarker") != null);
            }
            finally
            {
                client.Shutdown();
            }
            yield return new ExitPlayMode();
            EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);

            CollectionAssert.AreEqual(new[] { start != "Requested", false }, found, "the unsaved object in the game: at the start, after a restart");
            CollectionAssert.AreEqual(new[]
            {
                (start == "Requested" ? "Not saved, so the run plays them as they were last saved, without what was changed in the editor since: "
                    : "Not saved, so play begins with them as they are in the editor, but a level that starts over is as it was last saved, "
                      + "and the export may show that state too: ") + ScenePath("Preferred"),
                "Not saved, so what the run uses of them is as it is in the editor, and the export may show the saved state: "
                + string.Join(", ", Enumerable.Range(1, 10).Select(Unsaved)) + " and 2 more",
            }, notes, string.Join("\n", notes));
        }

        static string Unsaved(int n) => $"{SessionState.GetString(FolderKey, "")}/M{n:00}.mat";

        static void PrepareUnsaved(string start)
        {
            EditorSceneManager.playModeStartScene = null;
            foreach (var n in Enumerable.Range(1, 12)) AssetDatabase.CreateAsset(new Material(Shader.Find("Hidden/Internal-Colored")), Unsaved(n));
            AssetDatabase.SaveAssets();
            foreach (var n in Enumerable.Range(1, 12)) EditorUtility.SetDirty(AssetDatabase.LoadAssetAtPath<Material>(Unsaved(n)));
            if (start == "Beside") EditorSceneManager.OpenScene(ScenePath("Requested"), OpenSceneMode.Single);
            var open = EditorSceneManager.OpenScene(ScenePath("Preferred"), start == "Beside" ? OpenSceneMode.Additive : OpenSceneMode.Single);
            SceneManager.MoveGameObjectToScene(new GameObject("UnsavedMarker"), open);
            EditorSceneManager.MarkSceneDirty(open);
            if (start.Length > 0)
                EditorSceneManager.playModeStartScene = AssetDatabase.LoadAssetAtPath<SceneAsset>(ScenePath(start == "Requested" ? start : "Preferred"));
            SessionState.SetBool(PreparedKey, true);
        }

        [UnityTest]
        public IEnumerator AStartInASceneThatWasNeverSavedSaysThatItCannotStartOver()
        {
            if (!Application.isBatchMode) Assert.Ignore("Run this test in an isolated batch project.");
            if (!SessionState.GetBool(PreparedKey, false))
            {
                EditorSceneManager.playModeStartScene = null;
                EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
                SessionState.SetBool(PreparedKey, true);
            }

            yield return new EnterPlayMode();
            var notes = NotesOfAStart();
            yield return new ExitPlayMode();
            StringAssert.StartsWith("The open scene was never saved", notes.FirstOrDefault() as string);
        }

        [UnityTest]
        public IEnumerator AnAssetARunWroteIntoIsPutBackAfterPlayAndWhatChangedSinceStays([Values(false, true)] bool reload)
        {
            var folder = SessionState.GetString(FolderKey, "");
            if (!SessionState.GetBool(PreparedKey, false))
            {
                foreach (var name in new[] { "Written", "Edited" })
                    AssetDatabase.CreateAsset(new Material(Shader.Find("Hidden/Internal-Colored")) { renderQueue = 3000 }, $"{folder}/{name}.mat");
                var go = new GameObject("Door");
                PrefabUtility.SaveAsPrefabAsset(go, folder + "/Door.prefab");
                UnityEngine.Object.DestroyImmediate(go);
                AssetDatabase.CreateAsset(ScriptableObject.CreateInstance<GUISkin>(), folder + "/Skin.guiskin");
                AssetDatabase.CreateAsset(new Mesh { vertices = new[] { Vector3.up } }, folder + "/Shape.asset");
                PrepareTestStart(null);
            }

            yield return new EnterPlayMode();
            void Write(UnityEngine.Object target, string property, object value) => Reflect.Property(new Dictionary<string, object>
            {
                ["objectPath"] = Paths.OfObject(target), ["propertyName"] = property,
                ["propertyValue"] = new Dictionary<string, object> { [property] = value },
            });
            Material Asset(string name) => AssetDatabase.LoadAssetAtPath<Material>($"{SessionState.GetString(FolderKey, "")}/{name}.mat");
            GameObject Door() => AssetDatabase.LoadAssetAtPath<GameObject>(SessionState.GetString(FolderKey, "") + "/Door.prefab");
            Write(Asset("Written"), "renderQueue", 2000.0);
            Write(Asset("Written"), "renderQueue", 2500.0);
            Write(Asset("Edited"), "renderQueue", 2000.0);
            Asset("Edited").renderQueue = 2100;
            Write(Door(), "activeSelf", false);
            GUISkin Skin() => AssetDatabase.LoadAssetAtPath<GUISkin>(SessionState.GetString(FolderKey, "") + "/Skin.guiskin");
            Mesh Shape() => AssetDatabase.LoadAssetAtPath<Mesh>(SessionState.GetString(FolderKey, "") + "/Shape.asset");
            Write(Skin(), "box", new Dictionary<string, object> { ["fontSize"] = 20.0, ["fixedWidth"] = 50.0 });
            Skin().box.fixedWidth = 60;
            Write(Shape(), "vertices", new List<object> { new Dictionary<string, object> { ["x"] = 5.0, ["y"] = 0.0, ["z"] = 0.0 } });
            Assert.AreEqual((2500, false), (Asset("Written").renderQueue, Door().activeSelf));
            Assert.AreEqual((20, 5f), (Skin().box.fontSize, Shape().vertices[0].x));
            if (reload)
            {
                EditorUtility.RequestScriptReload();
                yield return new WaitForDomainReload();
            }
            yield return new ExitPlayMode();
            Assert.AreEqual((3000, 2100, true), (Asset("Written").renderQueue, Asset("Edited").renderQueue, Door().activeSelf));
            Assert.AreEqual((0, Vector3.up), (Skin().box.fontSize, Shape().vertices[0]));
            if (!reload) Assert.AreEqual(60f, Skin().box.fixedWidth);
        }

        static void PrepareTestStart(string path, bool export = false)
        {
            // The test runner repeats the code before the yield when the editor reloads scripts.
            if (SessionState.GetBool(PreparedKey, false)) return;
            EditorSceneManager.playModeStartScene = AssetDatabase.LoadAssetAtPath<SceneAsset>(ScenePath("Preferred"));
            Assert.IsTrue(EditorHost.PrepareStartScene(path));
            if (export) ProjectExport.Export(EditorHost.Instance.ProjectDir);
            SessionState.SetBool(PreparedKey, true);
        }
    }
}
