// What a stop, or the end of a session, leaves behind: nothing held, a game that is paused, no player chosen for the
// next session. InputTestFixture stands in for the Input System, so this editor's own devices are never touched.
#if CLUEWREN_INPUT_SYSTEM
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Cluewren.Tests
{
    sealed class StopHost : IPlaytestHost
    {
        public string HostName => "test";
        public string ProjectDir => "";
        public string ProjectId => "";
        public bool SessionRunning => true;
        public bool Session(PlaytestClient client, long id, string action, Dictionary<string, object> args) => false;
        public void Exit(int code) { }
    }

    public class AfterAStopTests : InputTestFixture
    {
        List<string> sent;
        PlaytestClient client;

        public override void Setup()
        {
            base.Setup();
#if !ENABLE_INPUT_SYSTEM
            Assert.Ignore("this project's Active Input Handling leaves the Input System out (ENABLE_INPUT_SYSTEM)");
#endif
            sent = new List<string>();
            client = new PlaytestClient(new StopHost()) { TestWire = sent.Add };
            client.TestConnected(true);
        }

        public override void TearDown()
        {
            client?.Shutdown();
            Player.Choose("");
            Hands.RemoveDevices();
            base.TearDown();
        }

        internal static Dictionary<string, object> Args(params (string, object)[] entries) => entries.ToDictionary(e => e.Item1, e => e.Item2);

        static Keyboard Bridge() =>
            InputSystem.devices.OfType<Keyboard>().Single(d => d.name.StartsWith("CluewrenKeyboard", StringComparison.Ordinal));

        static T Bridge<T>() where T : InputDevice =>
            InputSystem.devices.OfType<T>().Single(d => d.name.StartsWith("Cluewren", StringComparison.Ordinal));

        void NextFrame()
        {
            client.Tick();
            InputSystem.Update();
        }

        Dictionary<string, object> Answer(long id) =>
            sent.Select(Json.ParseObject).LastOrDefault(m => Json.Str(m, "type") == "response" && (long)Json.Num(m, "id", -1) == id);

        [Test]
        public void ReleaseAllLetsGoOfAnActionHeldThroughTheInputOp()
        {
            var fire = new InputAction("Fire", InputActionType.Button, "<Keyboard>/f");
            fire.Enable();
            try
            {
                Ops.Handle(client, 1, "input", Args(("action", "Fire"), ("mode", "hold")));
                NextFrame();
                Assert.IsTrue(Bridge().fKey.isPressed, "held");
                Ops.Handle(client, 2, "key", Args(("mode", "release_all")));
                NextFrame();
                Assert.IsFalse(Bridge().fKey.isPressed, "the action's key is still down after release_all");
            }
            finally
            {
                fire.Disable();
                fire.Dispose();
            }
        }

        [Test]
        public void ReleaseAllEndsAMoveStillWalking()
        {
            var move = new InputAction("Move", InputActionType.Value, expectedControlType: "Vector2");
            move.AddCompositeBinding("2DVector").With("Up", "<Keyboard>/w").With("Down", "<Keyboard>/s")
                .With("Left", "<Keyboard>/a").With("Right", "<Keyboard>/d");
            move.Enable();
            var player = new GameObject("AfterAStopPlayer");
            try
            {
                Player.Choose(Paths.Of(player));
                Ops.Handle(client, 1, "move", Args(("direction", Args(("X", 1.0), ("Y", 0.0), ("Z", 0.0))), ("seconds", 60.0), ("via", "keys")));
                NextFrame();
                Assert.IsTrue(Bridge().wKey.isPressed, "walking");
                Assert.IsNull(Answer(1), "the move goes on");
                Ops.Handle(client, 2, "key", Args(("mode", "release_all")));
                NextFrame();
                Assert.IsFalse(Bridge().wKey.isPressed, "the move still presses its key after release_all");
                var answer = Answer(1);
                Assert.IsNotNull(answer, "the move is answered when it is ended");
                Assert.AreEqual(true, answer["ok"]);
            }
            finally
            {
                Object.DestroyImmediate(player);
                move.Disable();
                move.Dispose();
            }
        }

        static InputAction OfTwoSchemes(string name, string stick, string key)
        {
            var action = new InputAction(name, stick == null ? InputActionType.Button : InputActionType.Value,
                expectedControlType: stick == null ? "Button" : "Vector2");
            action.AddBinding(stick ?? "<Gamepad>/buttonSouth", groups: "Gamepad");
            if (stick == null) action.AddBinding(key, groups: "Keyboard&Mouse");
            else
                action.AddCompositeBinding("2DVector").With("Up", "<Keyboard>/w", "Keyboard&Mouse").With("Down", "<Keyboard>/s", "Keyboard&Mouse")
                    .With("Left", "<Keyboard>/a", "Keyboard&Mouse").With("Right", "<Keyboard>/d", "Keyboard&Mouse");
            return action;
        }

        [TestCase("Keyboard&Mouse", "keys")]
        [TestCase("Gamepad", "stick")]
        [TestCase(null, "stick")]
        public void AMoveGoesThroughTheControlSchemeInUse(string scheme, string expected)
        {
            var move = OfTwoSchemes("Move", "<Gamepad>/leftStick", null);
            if (scheme != null) move.bindingMask = InputBinding.MaskByGroup(scheme);
            move.Enable();
            var player = new GameObject("SchemePlayer");
            try
            {
                Player.Choose(Paths.Of(player));
                Ops.Handle(client, 1, "move", Args(("direction", Args(("X", 1.0), ("Y", 0.0), ("Z", 0.0))), ("seconds", 60.0)));
                NextFrame();
                Assert.AreEqual(1f, move.ReadValue<Vector2>().magnitude, 0.05f, "what the action reads");
                Ops.Handle(client, 2, "key", Args(("mode", "release_all")));
                NextFrame();
                Assert.AreEqual(expected, Json.Str(Json.Obj(Answer(1), "result"), "via"));
            }
            finally
            {
                Object.DestroyImmediate(player);
                move.Disable();
                move.Dispose();
            }
        }

        [Test]
        public void AnActionIsPressedThroughTheControlSchemeInUse()
        {
            var fire = OfTwoSchemes("Fire", null, "<Keyboard>/f");
            fire.bindingMask = InputBinding.MaskByGroup("Keyboard&Mouse");
            var presses = 0;
            fire.performed += _ => ++presses;
            fire.Enable();
            try
            {
                Ops.Handle(client, 1, "input", Args(("action", "Fire"), ("mode", "hold")));
                NextFrame();
                Assert.AreEqual(1, presses, "presses the game saw");
            }
            finally
            {
                fire.Disable();
                fire.Dispose();
            }
        }

        [Test]
        public void AnActionInUseThroughWhatTheBridgeCantPressIsNotPressedThroughAnotherScheme()
        {
            var pen = InputSystem.AddDevice<Pen>();
            var fire = new InputAction("Fire", InputActionType.Button);
            fire.AddBinding("<Pen>/tip", groups: "Pen");
            fire.AddBinding("<Keyboard>/f", groups: "Keyboard&Mouse");
            fire.bindingMask = InputBinding.MaskByGroup("Pen");
            fire.Enable();
            try
            {
                Ops.Handle(client, 1, "input", Args(("action", "Fire"), ("mode", "hold")));
                NextFrame();
                StringAssert.Contains("has no binding the bridge can press", Json.Str(Answer(1), "error"));
                Assert.IsFalse(Bridge().fKey.isPressed, "pressed the key of a scheme that is not in use");

                InputSystem.RemoveDevice(pen);
                Ops.Handle(client, 2, "input", Args(("action", "Fire"), ("mode", "hold")));
                NextFrame();
                Assert.IsTrue(Bridge().fKey.isPressed, "without any control in use: " + Json.Write(Answer(2)));
            }
            finally
            {
                fire.Disable();
                fire.Dispose();
            }
        }

        [TestCase("key", "SpaceBar", "<Keyboard>/space")]
        [TestCase("key", "LeftMouseButton", "<Mouse>/leftButton")]
        [TestCase("input", "Use", "<Keyboard>/e")]
        public void AQuickPressSentJustBeforeReleaseAllStillReachesTheGame(string op, string pressed, string binding)
        {
            var fire = new InputAction("Fire", InputActionType.Button, "<Keyboard>/f");
            var use = new InputAction("Use", InputActionType.Button, binding);
            var presses = 0;
            use.performed += _ => ++presses;
            fire.Enable();
            use.Enable();
            try
            {
                Ops.Handle(client, 1, "input", Args(("action", "Fire"), ("mode", "hold")));
                NextFrame();
                Assert.IsTrue(Bridge().fKey.isPressed, "held");
                Ops.Handle(client, 2, op, Args((op == "key" ? "key" : "action", pressed), ("mode", "press")));
                Ops.Handle(client, 3, "key", Args(("mode", "release_all")));
                NextFrame();
                Assert.AreEqual(1, presses, "presses the game saw");
                Assert.IsFalse(Bridge().fKey.isPressed, "the action's key is still down after release_all");
            }
            finally
            {
                fire.Disable();
                fire.Dispose();
                use.Disable();
                use.Dispose();
            }
        }

        [TestCase("W, A")]
        [TestCase("w,a")]
        [TestCase("Mouse0, Mouse1")]
        [TestCase("OEM5, C")]
        public void AListOfKeyNamesIsNoKey(string name)
        {
            Ops.Handle(client, 1, "key", Args(("key", name), ("mode", "hold")));
            var answer = Answer(1);
            Assert.AreEqual(false, answer["ok"], name);
            Assert.AreEqual("Unknown key " + name, answer["error"]);
        }

        [TestCase("W")]
        [TestCase("space")]
        [TestCase("leftShift")]
        [TestCase("Alpha1")]
        [TestCase("LeftMouseButton")]
        [TestCase("Mouse1")]
        [TestCase("Ctrl")]
        [TestCase("Esc")]
        [TestCase("LMB")]
        [TestCase(" LeftMouseButton ")]
        public void AKeyByItsNameIsStillAKey(string name)
        {
            Ops.Handle(client, 1, "key", Args(("key", name), ("mode", "hold")));
            Assert.AreEqual(true, Answer(1)["ok"], name);
        }

        [Test]
        public void AnActionNamedLikeAnotherNameOfAKeyIsPressedAndNotTheKey()
        {
            var esc = new InputAction("Esc", InputActionType.Button, "<Keyboard>/f");
            esc.Enable();
            try
            {
                Ops.Handle(client, 1, "key", Args(("key", "Esc"), ("mode", "hold")));
                NextFrame();
                Assert.IsTrue(Bridge().fKey.isPressed, "the action's key");
                Assert.IsFalse(Bridge().escapeKey.isPressed, "the Escape key");
            }
            finally
            {
                esc.Disable();
                esc.Dispose();
            }
        }

        [TestCase("<Gamepad>/leftStick/down", 0f, -1f)]
        [TestCase("<Gamepad>/leftStick/left", -1f, 0f)]
        [TestCase("<Gamepad>/leftStick/up", 0f, 1f)]
        [TestCase("<Gamepad>/rightStick/down", 0f, -1f)]
        [TestCase("<Gamepad>/rightStick/left", -1f, 0f)]
        public void AnActionBoundToAStickDirectionPushesTheStickThatWay(string binding, float x, float y)
        {
            var crouch = new InputAction("Crouch", InputActionType.Button, binding);
            crouch.Enable();
            try
            {
                Ops.Handle(client, 1, "input", Args(("action", "Crouch"), ("mode", "hold")));
                NextFrame();
                var pad = Bridge<Gamepad>();
                var stick = binding.StartsWith("<Gamepad>/left", StringComparison.Ordinal) ? pad.leftStick : pad.rightStick;
                Assert.AreEqual(new Vector2(x, y), stick.ReadUnprocessedValue());
                Assert.IsTrue(crouch.IsPressed());
            }
            finally
            {
                crouch.Disable();
                crouch.Dispose();
            }
        }

        [Test]
        public void AWheelNotchIsWhatAMouseSendsForOne([Values] InputSettings.ScrollDeltaBehavior behavior)
        {
            var platformSpecific = behavior == InputSettings.ScrollDeltaBehavior.KeepPlatformSpecificInputRange;
            var notch = platformSpecific && Application.platform == RuntimePlatform.WindowsEditor ? 120f : 1f;
            InputSystem.settings.scrollDeltaBehavior = behavior;
            Ops.Handle(client, 1, "key", Args(("key", "MouseWheelAxis"), ("value", 1.0)));
            NextFrame();
            Assert.AreEqual(notch, Bridge<Mouse>().scroll.y.ReadValue());
        }

        [Test]
        public void AChosenPlayerIsForgottenWithItsSession()
        {
            var boss = new GameObject("AfterAStopBoss");
            try
            {
                Ops.Handle(client, 1, "context", Args(("player", Paths.Of(boss))));
                Assert.AreSame(boss, Player.Find());
                Assert.AreEqual("chosen", Player.FoundBy);

                client.TestConnected(false);
                sent.Clear();
                client.Connect();
                client.TestOpen(BindingInputTests.Range(0));
                client.TestReceive(BindingInputTests.Welcome(sent.Single(), "next"));
                Assert.IsTrue(client.Connected);
                Assert.AreNotSame(boss, Player.Find(), "the player chosen in the session before");
            }
            finally
            {
                Object.DestroyImmediate(boss);
            }
        }
    }

    public class PauseTests
    {
        sealed class Playing : IPlaytestHost
        {
            public string HostName => "test";
            public string ProjectDir => "";
            public string ProjectId => "";
            public bool SessionRunning => true;
            public bool Session(PlaytestClient client, long id, string action, Dictionary<string, object> args) => false;
            public void Exit(int code) { }
        }

        [UnityTest]
        public IEnumerator PauseHoldsAfterTheGameSetItsTimeScaleBack()
        {
            yield return new EnterPlayMode();
            var sent = new List<string>();
            var client = new PlaytestClient(new Playing()) { TestWire = sent.Add };
            var problems = new List<string>();
            try
            {
                client.TestConnected(true);
                Ops.Handle(client, 1, "pause", AfterAStopTests.Args(("paused", true)));
                if (Time.timeScale != 0f) problems.Add("pause left the time scale at " + Time.timeScale);
                // (the game's own code: a Resume button clicked, a hit stop ending)
                Time.timeScale = 1f;
                if (Ops.IsPaused) problems.Add("said to be paused while the game's time runs");
                Ops.Handle(client, 2, "pause", AfterAStopTests.Args(("paused", true)));
                if (Time.timeScale != 0f) problems.Add("a second pause left the time scale at " + Time.timeScale);
                var result = Json.Obj(Json.ParseObject(sent.Last()), "result");
                if (!Json.Bool(result, "paused", false)) problems.Add("the second pause answered " + sent.Last());
                Ops.Handle(client, 3, "pause", AfterAStopTests.Args(("paused", false)));
                if (Time.timeScale != 1f) problems.Add("resuming left the time scale at " + Time.timeScale);
                if (AudioListener.pause) problems.Add("resuming left the audio paused");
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

        [UnityTest]
        public IEnumerator AGamePausedByARunGoesOnWhenItsSessionEnds([Values] bool disconnected)
        {
            yield return new EnterPlayMode();
            var client = new PlaytestClient(new Playing()) { TestWire = _ => { } };
            var problems = new List<string>();
            try
            {
                client.TestConnected(true);
                Ops.Handle(client, 1, "pause", AfterAStopTests.Args(("paused", true)));
                if (disconnected) client.Disconnect();
                else client.Closed(1000, "the run is over");
                if (Time.timeScale != 1f) problems.Add("the time scale is " + Time.timeScale);
                if (AudioListener.pause) problems.Add("the audio is paused");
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

        [UnityTest]
        public IEnumerator AnErrorLoggedBeforeASessionGoesOnIsReportedAndOneBeforeANewSessionIsNot([Values] bool goesOn)
        {
            yield return new EnterPlayMode();
            var sent = new List<string>();
            var client = new PlaytestClient(new Playing()) { TestWire = sent.Add };
            string told;
            try
            {
                client.TestConnected(true);
                client.Tick();
                client.TestConnected(false);
                client.Connect();
                if (goesOn) client.Resume("first", false);
                LogAssert.Expect(LogType.Error, "No settings asset");
                Debug.LogError("No settings asset");
                client.Tick();
                sent.Clear();
                client.TestOpen(BindingInputTests.Range(0));
                client.TestReceive(BindingInputTests.Welcome(sent.First(), "first"));
                client.Tick();
                told = string.Join("\n", sent);
            }
            finally
            {
                client.Shutdown();
                Hands.RemoveDevices();
            }
            yield return new ExitPlayMode();
            Assert.AreEqual(goesOn, told.Contains("No settings asset"), told);
        }

        [UnityTest]
        public IEnumerator ResumingLiftsThePauseOfTheEditorItself()
        {
            yield return new EnterPlayMode();
            var sent = new List<string>();
            var client = new PlaytestClient(new Playing()) { TestWire = sent.Add };
            var problems = new List<string>();
            try
            {
                client.TestConnected(true);
                bool Says() => Json.Bool(Json.Obj(Json.ParseObject(sent.Last()), "result"), "paused", false);
                EditorApplication.isPaused = true;
                Ops.Handle(client, 1, "context", AfterAStopTests.Args());
                if (!Says()) problems.Add("context says the game runs");
                Ops.Handle(client, 2, "pause", AfterAStopTests.Args(("paused", false)));
                if (EditorApplication.isPaused) problems.Add("the editor is still paused");
                if (Says()) problems.Add("the answer says the game is paused");
                if (Time.timeScale != 1f) problems.Add("the time scale is " + Time.timeScale);
            }
            finally
            {
                EditorApplication.isPaused = false;
                client.Shutdown();
            }
            yield return new ExitPlayMode();
            Assert.IsEmpty(problems, string.Join("; ", problems));
        }

        [UnityTest]
        public IEnumerator APauseOfTheEditorIsNoHitch()
        {
            yield return new EnterPlayMode();
            var sent = new List<string>();
            var client = new PlaytestClient(new Playing()) { TestWire = sent.Add };
            string told;
            try
            {
                client.TestConnected(true);
                EditorApplication.isPaused = true;
                for (var until = EditorApplication.timeSinceStartup + 2.5; EditorApplication.timeSinceStartup < until;)
                {
                    client.Tick();
                    yield return null;
                }
                Ops.Handle(client, 1, "pause", AfterAStopTests.Args(("paused", false)));
                for (var until = EditorApplication.timeSinceStartup + 1; EditorApplication.timeSinceStartup < until;) yield return null;
                told = sent.FirstOrDefault(m => m.Contains("\"hitch\""));
            }
            finally
            {
                EditorApplication.isPaused = false;
                client.Shutdown();
            }
            yield return new ExitPlayMode();
            Assert.IsNull(told);
        }
    }
}
#endif
