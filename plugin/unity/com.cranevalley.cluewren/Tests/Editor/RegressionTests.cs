using System;
using System.Collections.Generic;
using System.IO;
using Cluewren.Editor;
using Microsoft.Win32;
using NUnit.Framework;

namespace Cluewren.Tests
{
    public sealed class RegressionTests
    {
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
