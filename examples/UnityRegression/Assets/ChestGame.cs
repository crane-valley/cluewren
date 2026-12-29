using System;
using UnityEngine;

namespace DoorExample
{
    public sealed class ChestGame : MonoBehaviour
    {
        public static ChestGame Current { get; private set; }
        public static Func<Guid?, string, string, bool> BeforeCommand;
        public static Action<Guid, string> Completed;
        public static bool Stateless
        {
            get
            {
#if UNITY_EDITOR
                return Array.Exists(Environment.GetCommandLineArgs(), a => a == "-CluewrenRegression");
#else
                return false;
#endif
            }
        }

        public ChestTuning Tuning;
        public int RewardDelay => tuning.RewardDelay;
        ChestTuning tuning;
        public bool Held { get; private set; }
        public bool ChestOpened { get; private set; }
        public bool RewardResolved { get; private set; }
        public bool Unlocked { get; private set; }
        public bool Arrived { get; private set; }
        public bool TransitionDone { get; private set; }
        public bool KeyDown { get; private set; }
        public int Effects { get; private set; }
        public string Variant { get; private set; }

        double resume;
        Guid? rewardCommand;
        int rewardFrames, travelFrames;
        bool pending;
        Guid? pressed;

        void Awake()
        {
            Current = this;
            tuning = Instantiate(Tuning);
            Held = Stateless;
            Variant = "";
#if UNITY_EDITOR
            if (Held && System.IO.File.Exists("fixture-mode.txt"))
                Variant = System.IO.File.ReadAllText("fixture-mode.txt").Trim();
#endif
            if (Variant == "already-open") ChestOpened = true;
        }

        public void Begin()
        {
            Held = false;
#if UNITY_EDITOR
            if (Variant == "slow") resume = Time.realtimeSinceStartupAsDouble + 48;
            if (Variant == "pause-main") resume = -1;
            if (Variant == "mutate-asset") Tuning.RewardDelay += 8;
#endif
            if (gameObject.scene.path == "Assets/Other.unity")
                tuning.RewardDelay += 2;
        }

        void OnDestroy()
        {
            if (Current == this) Current = null;
            if (tuning != null) Destroy(tuning);
        }

        public bool Press(Guid? correlation)
        {
            if (Held || KeyDown || pending) return false;
            pressed = correlation;
            KeyDown = pending = true;
            return true;
        }

        public void Release() => KeyDown = false;

        public void Freeze()
        {
            Held = true;
            KeyDown = pending = false;
            pressed = rewardCommand = null;
            rewardFrames = travelFrames = 0;
            resume = 0;
        }

        void Update()
        {
            if (Held) return;
#if UNITY_EDITOR
            if (resume < 0)
            {
                resume = 0;
                System.Threading.Thread.Sleep(11000);
            }
            if (Time.realtimeSinceStartupAsDouble < resume) return;
#endif
            if (!Stateless && Input.GetKeyDown(KeyCode.E)) Press(null);
            if (!Stateless && Input.GetKeyUp(KeyCode.E)) Release();
            if (pending)
            {
                pending = false;
                Use(pressed);
            }
            if (rewardFrames > 0 && --rewardFrames == 0)
            {
                RewardResolved = true;
                Unlocked = !GameRules.ExitBug;
                Complete(rewardCommand, "opened");
            }
            if (travelFrames > 0 && --travelFrames == 0)
            {
                TransitionDone = true;
                Arrived = Variant != "closed-after-travel";
            }
        }

        void Use(Guid? eventId)
        {
            var target = ChestOpened ? "door" : "box";
            if (Variant == "wrong-box") target = "door";
            if (Variant == "wrong-door") target = "box";
            if (BeforeCommand != null && !BeforeCommand(eventId, target, "use")) return;
            if (Variant == "no-response") return;
            Effects++;
            if (target == "box")
            {
                if (Variant == "blocked")
                {
                    Complete(eventId, "blocked");
                    return;
                }
                ChestOpened = true;
                rewardCommand = eventId;
                rewardFrames = tuning.RewardDelay;
            }
            else if (Unlocked)
            {
                Complete(eventId, "accepted");
                travelFrames = 3;
            }
            else Complete(eventId, "locked");
        }

        static void Complete(Guid? eventId, string outcome)
        {
            if (eventId.HasValue) Completed?.Invoke(eventId.Value, outcome);
        }
    }
}
