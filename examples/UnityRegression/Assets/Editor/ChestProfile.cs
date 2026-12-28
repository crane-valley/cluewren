using System;
using System.Collections.Generic;
using System.IO;
using Cluewren.Editor;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace DoorExample.Editor
{
    public sealed class ChestProfile : RegressionProfile
    {
        public const string PathInProject = "Assets/Chest.unity";
        static ChestGame Game => ChestGame.Current;
        public override bool Stateless => ChestGame.Stateless;
        public override string SaveRoot(string trialId) => Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Library", "ExampleSaves", trialId));
        public override string[] PlayerPrefsKeys => Array.Empty<string>();
        public override bool ReadyAndHeld => Game != null && Game.Held;

        public override IEnumerable<RegressionScene> Scenes()
        {
            foreach (var path in new[] { PathInProject, "Assets/Other.unity" })
            {
                var scene = new RegressionScene(path, AssetDatabase.AssetPathToGUID(path));
                scene.RegisterRead<bool>("open", () => Game.ChestOpened);
                scene.RegisterRead<bool>("reward", () => Game.RewardResolved);
                scene.RegisterRead<bool>("unlocked", () => Game.Unlocked);
                scene.RegisterRead<bool>("arrived", () => Game.Arrived);
                scene.RegisterRead<bool>("travel-done", () => Game.TransitionDone);
                scene.RegisterRead<int>("effects", () => Game.Effects);
                scene.RegisterRead<int>("delay", () => Game.RewardDelay);
                scene.RegisterInteraction("chest", "box", "use", "opened", "blocked");
                scene.RegisterInteraction("exit", "door", "use", "accepted", "locked");
                yield return scene;
            }
        }

        public override void Attach(RegressionEvents events)
        {
            ChestGame.BeforeCommand = events.BeforeCommand;
            ChestGame.Completed = events.ReportOutcome;
        }

        public override bool ReleaseGate()
        {
            var game = Game;
            if (game == null) return false;
            game.Begin();
            return !game.Held;
        }

        public override bool Press(RegressionInput input) =>
            input.Kind == "key" && input.Control == "e" && Game != null && Game.Press(input.CorrelationId);

        public override bool Release(RegressionInput input)
        {
            var game = Game;
            if (game == null) return false;
            game.Release();
            return !game.KeyDown;
        }

        public override bool Freeze()
        {
            ChestGame.BeforeCommand = null;
            ChestGame.Completed = null;
            var game = Game;
            if (game == null) return false;
            game.Freeze();
            return game.Held && !game.KeyDown;
        }
    }

    public static class CreateExample
    {
        public static void Scenes()
        {
            const string asset = "Assets/ChestTuning.asset";
            var tuning = AssetDatabase.LoadAssetAtPath<ChestTuning>(asset);
            if (tuning == null)
            {
                tuning = ScriptableObject.CreateInstance<ChestTuning>();
                AssetDatabase.CreateAsset(tuning, asset);
            }
            foreach (var path in new[] { ChestProfile.PathInProject, "Assets/Other.unity" })
            {
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                new GameObject("Chest and exit").AddComponent<ChestGame>().Tuning = tuning;
                if (!EditorSceneManager.SaveScene(scene, path)) throw new IOException("Cannot create " + path);
            }
            PlayerSettings.runInBackground = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.None;
            EditorSettings.enterPlayModeOptionsEnabled = false;
            UnityEditor.Analytics.AnalyticsSettings.initializeOnStartup = false;
            AssetDatabase.SaveAssets();
        }
    }
}
