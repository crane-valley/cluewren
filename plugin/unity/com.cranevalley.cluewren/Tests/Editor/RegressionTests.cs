using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;
using Cluewren.Editor;
using Microsoft.Win32;
using NUnit.Framework;

namespace Cluewren.Tests
{
    public sealed class RegressionTests
    {
        [TestCase(false, false, true, "ready")]
        [TestCase(true, false, true, "ready")]
        [TestCase(true, true, true, "refreshRequired")]
        [TestCase(false, true, true, null)]
        [TestCase(false, false, false, null)]
        [TestCase(true, false, false, null)]
        [TestCase(true, true, false, null)]
        public void Only_an_editor_that_was_ready_can_take_a_repair_refresh(bool initialized, bool compilationFailed,
            bool registered, string expected)
        {
            if (expected == null)
                Assert.Throws<RegressionFailure>(() => RegressionHost.Availability(initialized, compilationFailed, registered));
            else Assert.AreEqual(expected, RegressionHost.Availability(initialized, compilationFailed, registered));
        }

        [Test]
        public void A_finish_after_reload_needs_three_successive_stable_import_updates()
        {
            var stable = RegressionHost.ImportUpdates(0, true, false, false);
            Assert.AreEqual(1, stable);
            stable = RegressionHost.ImportUpdates(stable, true, false, false);
            Assert.AreEqual(2, stable);
            Assert.AreEqual(0, RegressionHost.ImportUpdates(stable, false, false, false));
            Assert.AreEqual(0, RegressionHost.ImportUpdates(stable, true, true, false));
            Assert.AreEqual(0, RegressionHost.ImportUpdates(stable, true, false, true));
            Assert.AreEqual(3, RegressionHost.ImportUpdates(stable, true, false, false));
            Assert.AreEqual(3, RegressionHost.ImportUpdates(3, true, false, false));
        }

        [TestCase("refreshing", true, true)]
        [TestCase("completed", true, true)]
        [TestCase("completed", false, false)]
        [TestCase("finishingRefresh", true, true)]
        [TestCase("finishingRefresh", false, true)]
        [TestCase("acquired", true, false)]
        [TestCase("ready", false, false)]
        [TestCase("finishing", false, false)]
        public void Only_a_finish_during_import_can_resume_after_losing_its_acknowledgement(string phase,
            bool interruptedRefresh, bool resumes)
        {
            var closing = RegressionHost.FinishPhase(phase, interruptedRefresh);
            Assert.AreEqual(resumes, RegressionHost.ResumesAfterReload(closing));
            Assert.AreEqual(closing, RegressionHost.FinishPhase(closing, interruptedRefresh));
        }

        [TestCase("", false, false, "")]
        [TestCase("", true, false, "refresh_failed")]
        [TestCase("", false, true, "baseline_changed")]
        [TestCase("persistence_error", true, true, "persistence_error")]
        public void Finish_keeps_an_editor_failure_even_if_the_caller_stopped_waiting(string failure, bool importFailed,
            bool restartRequired, string expected)
        {
            var recorded = RegressionHost.FinishFailure(failure, importFailed, restartRequired);
            Assert.AreEqual(expected, recorded);
            Assert.AreEqual(expected, RegressionHost.FinishFailure(recorded, false, false));
        }

        [Test]
        public void Navigation_exposes_only_the_context_and_optional_world_pose()
        {
            var context = new RegressionNavigation("corridor").Describe();
            Assert.AreEqual("corridor", context["context"]);
            Assert.IsNull(context["pose"]);
            var location = new RegressionNavigation("room", new UnityEngine.Vector3(1, 2, 3), 90).Describe();
            var pose = (Dictionary<string, object>)location["pose"];
            Assert.AreEqual(4, pose.Count);
            Assert.AreEqual(1f, pose["x"]);
            Assert.AreEqual(2f, pose["y"]);
            Assert.AreEqual(3f, pose["z"]);
            Assert.AreEqual(90f, pose["yawDegrees"]);
        }

        static RegressionCommands Commands()
        {
            var scene = new RegressionScene("Assets/Test.unity", Guid.NewGuid().ToString("N"));
            scene.RegisterInteraction("chest", "box", "use", "opened", "blocked");
            scene.RegisterInteraction("exit", "door", "use", "locked", "accepted");
            var commands = new RegressionCommands(scene);
            commands.Allow("chest");
            commands.Allow("exit");
            commands.Enable();
            return commands;
        }

        [Test]
        public void A_command_while_the_game_is_held_is_a_gate_error()
        {
            var scene = new RegressionScene("Assets/Test.unity", Guid.NewGuid().ToString("N"));
            var commands = new RegressionCommands(scene);
            Assert.IsFalse(commands.BeforeCommand(null, "player", "move"));
            Assert.AreEqual("gate_error", commands.Failure);
            Assert.Throws<RegressionFailure>(() => commands.Enable());
        }

        [TestCase(null, "door")]
        [TestCase("chest", "door")]
        [TestCase("exit", "box")]
        public void The_same_button_cannot_act_on_the_wrong_target(string key, string target)
        {
            var commands = Commands();
            commands.Begin(1, key);
            int effects = 0;
            if (commands.BeforeCommand(commands.Correlation, target, "use")) effects++;
            Assert.That(effects, Is.Zero);
            Assert.That(commands.Failure, Is.EqualTo("target_mismatch"));
            Assert.That(commands.Outcomes, Is.Empty);
        }

        [Test]
        public void Each_command_resolves_once_and_only_after_the_event_is_consumed()
        {
            var commands = Commands();
            commands.Begin(1, "chest");
            var chest = commands.Correlation.Value;
            Assert.That(commands.BeforeCommand(chest, "box", "use"), Is.True);
            Assert.That(commands.Waiting, Is.True);
            Assert.Throws<RegressionFailure>(() => commands.Begin(2, null));
            commands.Report(chest, "opened", 20);
            Assert.That(commands.Waiting, Is.False);
            commands.Begin(2, "exit");
            var exit = commands.Correlation.Value;
            Assert.That(exit, Is.Not.EqualTo(chest));
            Assert.That(commands.BeforeCommand(exit, "door", "use"), Is.True);
            commands.Report(exit, "locked", 23);
            var result = (Dictionary<string, object>)commands.Outcomes["exit"];
            Assert.That(result["resultCode"], Is.EqualTo("locked"));
            Assert.That(result["responseFrame"], Is.EqualTo(23));
            Assert.That(result["operationId"], Is.EqualTo(2));
            Assert.Throws<RegressionFailure>(() => commands.Begin(3, "exit"));
            commands.Report(exit, "accepted", 24);
            Assert.That(commands.Failure, Is.EqualTo("invalid_result"));
            Assert.That(result["resultCode"], Is.EqualTo("locked"));
        }

        [Test]
        public void Delayed_callbacks_cannot_match_a_different_operation()
        {
            var commands = Commands();
            commands.Begin(1, "chest");
            var token = commands.Correlation.Value;
            Assert.That(commands.BeforeCommand(token, "box", "use"), Is.True);
            commands.Report(token, "opened", 1);
            commands.Begin(2, "exit");
            Assert.That(commands.BeforeCommand(commands.Correlation, "door", "use"), Is.True);
            commands.Report(token, "locked", 3);
            Assert.That(commands.Failure, Is.EqualTo("invalid_result"));
            Assert.That(commands.Outcomes.ContainsKey("exit"), Is.False);
        }

        [Test]
        public void Old_trials_remain_inert_and_unrelated_inputs_need_no_response()
        {
            var commands = Commands();
            commands.Begin(1, null);
            Assert.That(commands.BeforeCommand(null, "player", "move"), Is.True);
            Assert.That(commands.Waiting, Is.False);
            commands.Begin(2, "exit");
            var token = commands.Correlation.Value;
            commands.Close();
            Assert.That(commands.BeforeCommand(token, "door", "use"), Is.False);
            commands.Report(token, "locked", 6);
            Assert.That(commands.Failure, Is.Null);
            Assert.That(commands.Outcomes, Is.Empty);
        }

        [Test]
        public void Only_exact_engine_metadata_is_exempt_from_save_checks()
        {
            const string session = "unity.player_session_count_h922449978";
            Assert.That(RegressionBaseline.EditorSessionValue(session, RegistryValueKind.Binary), Is.True);
            Assert.That(RegressionBaseline.EditorSessionValue(session, RegistryValueKind.DWord), Is.False);
            Assert.That(RegressionBaseline.EditorSessionValue(session + "0", RegistryValueKind.Binary), Is.False);
            Assert.That(RegressionBaseline.EditorSessionValue("unity.player_score", RegistryValueKind.Binary), Is.False);
            string analytics = Path.Combine("Root", "Unity", "local.id", "Editor", "Analytics");
            string managed = Path.Combine(analytics, "values");
            Assert.That(RegressionBaseline.EditorAnalyticsEntry(managed, analytics, false), Is.True);
            Assert.That(RegressionBaseline.EditorAnalyticsEntry(managed, null, false), Is.False);
            Assert.That(RegressionBaseline.EditorAnalyticsEntry(managed + ".save", analytics, false), Is.False);
            Assert.That(RegressionBaseline.EditorAnalyticsEntry(Path.Combine(analytics, "Progress"), analytics, true), Is.False);
        }

        [Test]
        public void Import_checks_existing_metadata_and_remembers_what_Unity_can_generate()
        {
            string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                string source = Path.Combine(root, "New.cs");
                File.WriteAllText(source, "class New {}");
                File.WriteAllText(Path.Combine(root, "Old.asmref"), "{}");
                string metadata = Path.Combine(root, "Old.asmref.meta");
                File.WriteAllText(metadata, "first");
                var missing = new List<string>();
                var before = new Dictionary<string, string>();
                RegressionBaseline.AddInputs(root, "Assets", before, missing);
                CollectionAssert.AreEqual(new[] { "Assets/New.cs.meta" }, missing);
                File.WriteAllText(metadata, "other");
                File.WriteAllText(source + ".meta", "generated");
                var after = new Dictionary<string, string>();
                missing.Clear();
                RegressionBaseline.AddInputs(root, "Assets", after, missing);
                Assert.IsEmpty(missing);
                Assert.AreEqual(before["Assets/New.cs"], after["Assets/New.cs"]);
                Assert.AreNotEqual(before["Assets/Old.asmref.meta"], after["Assets/Old.asmref.meta"]);
            }
            finally { Directory.Delete(root, true); }
        }

        [Test]
        public void The_baseline_covers_original_components_on_inactive_prefab_children()
        {
            string path = AssetDatabase.GenerateUniqueAssetPath("Assets/Regression-" + Guid.NewGuid().ToString("N") + ".prefab");
            var root = new GameObject("Root");
            try
            {
                var child = new GameObject("Child");
                child.transform.SetParent(root.transform);
                child.SetActive(false);
                child.AddComponent<BoxCollider>();
                var prefab = PrefabUtility.SaveAsPrefabAsset(root, path);
                var originals = RegressionBaseline.Originals(path).ToArray();
                var collider = prefab.GetComponentInChildren<BoxCollider>(true);
                CollectionAssert.Contains(originals, collider);
                CollectionAssert.Contains(originals, collider.gameObject);
                string before = RegressionBaseline.MutableHash(originals);
                collider.size = Vector3.one * 2;
                if (EditorUtility.IsDirty(collider))
                    Assert.Throws<RegressionFailure>(() => RegressionBaseline.MutableHash(originals));
                else
                    Assert.AreNotEqual(before, RegressionBaseline.MutableHash(originals));
            }
            finally
            {
                Object.DestroyImmediate(root);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [Test]
        public void Dynamic_prefabs_include_their_original_dependencies()
        {
            string prefix = "Assets/Regression-" + Guid.NewGuid().ToString("N");
            string materialPath = prefix + ".mat";
            string prefabPath = prefix + ".prefab";
            var root = new GameObject("Dynamic");
            try
            {
                var material = new Material(Shader.Find("Hidden/InternalErrorShader"));
                AssetDatabase.CreateAsset(material, materialPath);
                root.AddComponent<MeshRenderer>().sharedMaterial = material;
                var prefab = PrefabUtility.SaveAsPrefabAsset(root, prefabPath);
                var dependencies = RegressionBaseline.Dependencies(Array.Empty<string>(), new Object[] { prefab });
                CollectionAssert.Contains(dependencies, prefabPath);
                CollectionAssert.Contains(dependencies, materialPath);
                Assert.Throws<RegressionFailure>(() => RegressionBaseline.Dependencies(Array.Empty<string>(), new Object[] { root }));
                Assert.Throws<RegressionFailure>(() => RegressionBaseline.Dependencies(Array.Empty<string>(), new Object[] { null }));
            }
            finally
            {
                Object.DestroyImmediate(root);
                AssetDatabase.DeleteAsset(prefabPath);
                AssetDatabase.DeleteAsset(materialPath);
            }
        }

        [Test]
        public void A_scene_cannot_register_two_names_for_the_same_game_command()
        {
            var scene = new RegressionScene("Assets/Test.unity", Guid.NewGuid().ToString("N"));
            scene.RegisterInteraction("chest", "box", "use", "opened");
            Assert.Throws<ArgumentException>(() => scene.RegisterInteraction("exit", "box", "use", "earned"));
            var observation = new RegressionScene("Assets/Other.unity", Guid.NewGuid().ToString("N"), false);
            Assert.Throws<ArgumentException>(() => observation.RegisterInteraction("exit", "door", "use", "locked"));
            Assert.Throws<ArgumentException>(() => observation.RegisterRead<float>("speed", () => 1));
        }
    }
}
