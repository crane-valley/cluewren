// A ui_act drag as the input module makes one with a mouse, seen by an inventory's own handlers.
#if CLUEWREN_UGUI
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.TestTools;
using UnityEngine.UI;

namespace Cluewren.Tests
{
    public class DragTests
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

        public sealed class Item : MonoBehaviour, IPointerDownHandler, IPointerUpHandler, IInitializePotentialDragHandler,
            IBeginDragHandler, IDragHandler, IEndDragHandler
        {
            public List<string> Seen, Wrong;
            public RectTransform Bag;

            void Check(string handler, PointerEventData e, bool dragging, bool overBag)
            {
                Seen.Add(handler);
                if (e.pointerDrag != gameObject) Wrong.Add($"{handler}: pointerDrag {e.pointerDrag}");
                if (e.dragging != dragging) Wrong.Add($"{handler}: dragging {e.dragging}");
                var over = overBag ? Bag.gameObject : gameObject;
                if (e.pointerCurrentRaycast.gameObject != over) Wrong.Add($"{handler}: over {e.pointerCurrentRaycast.gameObject}");
                if (!RectTransformUtility.RectangleContainsScreenPoint((RectTransform)over.transform, e.position, e.enterEventCamera))
                    Wrong.Add($"{handler}: position {e.position} is off {over.name}");
            }

            public void OnPointerDown(PointerEventData e) => Seen.Add("down");
            public void OnPointerUp(PointerEventData e) => Seen.Add("up");
            public void OnInitializePotentialDrag(PointerEventData e) => Check("potential", e, false, false);
            public void OnBeginDrag(PointerEventData e) => Check("begin", e, false, true);
            public void OnDrag(PointerEventData e) => Check("drag", e, true, true);

            public void OnEndDrag(PointerEventData e)
            {
                Seen.Add("end");
                if (e.pointerCurrentRaycast.gameObject != Bag.gameObject) Wrong.Add($"end: over {e.pointerCurrentRaycast.gameObject}");
            }
        }

        public sealed class Bag : MonoBehaviour, IDropHandler
        {
            public List<string> Seen;

            public void OnDrop(PointerEventData e)
            {
                Seen.Add("drop");
                var item = e.pointerDrag.GetComponent<Item>();
                if (e.dragging && RectTransformUtility.RectangleContainsScreenPoint((RectTransform)transform, e.position, e.enterEventCamera))
                    item.transform.GetChild(0).SetParent(transform, false);
            }
        }

        static GameObject Element<T>(Transform canvas, string name, float x) where T : Selectable
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Image), typeof(T));
            var rect = (RectTransform)go.transform;
            rect.SetParent(canvas, false);
            rect.anchoredPosition = new Vector2(x, 0);
            rect.sizeDelta = new Vector2(100, 100);
            return go;
        }

        static Dictionary<string, object> Drag(PlaytestClient client, List<string> sent, string id, string to)
        {
            Ops.Handle(client, 1, "ui_act", new Dictionary<string, object> { ["id"] = id, ["action"] = "drag", ["to"] = to });
            return Json.ParseObject(sent.Last());
        }

        [UnityTest]
        public IEnumerator AnItemDraggedOntoABagMovesThereThroughEachHandlerOnce(
            [Values(RenderMode.ScreenSpaceOverlay, RenderMode.ScreenSpaceCamera)] RenderMode mode)
        {
            yield return new EnterPlayMode();
            var sent = new List<string>();
            var client = new PlaytestClient(new Playing()) { TestWire = sent.Add };
            var problems = new List<string>();
            var seen = new List<string>();
            var wrong = new List<string>();
            try
            {
                client.TestConnected(true);
                new GameObject("DragEvents", typeof(EventSystem));
                var canvas = new GameObject("DragCanvas", typeof(Canvas), typeof(GraphicRaycaster));
                canvas.GetComponent<Canvas>().renderMode = mode;
                if (mode == RenderMode.ScreenSpaceCamera)
                    canvas.GetComponent<Canvas>().worldCamera = new GameObject("DragCamera", typeof(Camera)).GetComponent<Camera>();
                var slot = Element<Button>(canvas.transform, "Slot", -200);
                var bag = Element<Selectable>(canvas.transform, "Bag", 200);
                var potion = new GameObject("Potion", typeof(RectTransform));
                potion.transform.SetParent(slot.transform, false);
                var item = slot.AddComponent<Item>();
                item.Seen = seen;
                item.Wrong = wrong;
                item.Bag = (RectTransform)bag.transform;
                bag.AddComponent<Bag>().Seen = seen;
                var clicks = 0;
                slot.GetComponent<Button>().onClick.AddListener(() => ++clicks);

                var answer = Drag(client, sent, "DragCanvas.Slot", "DragCanvas.Bag");
                if (!Json.Bool(answer, "ok", false)) problems.Add("answered " + Json.Write(answer));
                if (potion.transform.parent != bag.transform) problems.Add("the potion is still in " + potion.transform.parent.name);
                var order = new[] { "down", "potential", "begin", "drag", "up", "drop", "end" };
                if (!seen.SequenceEqual(order)) problems.Add("handlers ran " + string.Join(", ", seen));
                problems.AddRange(wrong);
                if (clicks != 0) problems.Add($"the source was clicked {clicks} times");
                LogAssert.NoUnexpectedReceived();
            }
            finally
            {
                client.Shutdown();
            }
            yield return new ExitPlayMode();
            Assert.IsEmpty(problems, string.Join("; ", problems));
        }

        [UnityTest]
        public IEnumerator ASetTakesTextOrValueAndWithoutEitherLeavesTheControlAlone()
        {
            yield return new EnterPlayMode();
            var sent = new List<string>();
            var client = new PlaytestClient(new Playing()) { TestWire = sent.Add };
            var problems = new List<string>();
            try
            {
                client.TestConnected(true);
                var canvas = new GameObject("SetCanvas", typeof(Canvas), typeof(GraphicRaycaster));
                canvas.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
                var field = Element<InputField>(canvas.transform, "Field", -200).GetComponent<InputField>();
                var toggle = Element<Toggle>(canvas.transform, "Toggle", 200).GetComponent<Toggle>();

                string Set(string name, string key = null, object value = null)
                {
                    var args = new Dictionary<string, object> { ["id"] = "SetCanvas." + name, ["action"] = "set" };
                    if (key != null) args[key] = value;
                    Ops.Handle(client, 1, "ui_act", args);
                    return Json.Str(Json.ParseObject(sent.Last()), "error");
                }

                foreach (var key in new[] { "text", "value" })
                {
                    field.text = "";
                    var error = Set("Field", key, "Ann");
                    if (field.text != "Ann") problems.Add($"{key} left '{field.text}': {error}");
                }
                if (Set("Toggle", "value", true) != "" || !toggle.isOn) problems.Add("the toggle is still off");
                if (Set("Field") != "SetCanvas.Field takes text or value" || field.text != "Ann") problems.Add("the field has '" + field.text + "'");
                if (Set("Toggle") != "SetCanvas.Toggle takes value, true or false" || !toggle.isOn) problems.Add("the toggle was flipped");
            }
            finally
            {
                client.Shutdown();
            }
            yield return new ExitPlayMode();
            Assert.IsEmpty(problems, string.Join("; ", problems));
        }

        public sealed class Pressed : MonoBehaviour, IPointerEnterHandler, IPointerDownHandler, IPointerClickHandler
        {
            public List<string> Seen;

            public void OnPointerEnter(PointerEventData e) => Seen.Add("enter");

            public void OnPointerDown(PointerEventData e) => Seen.Add("down");

            public void OnPointerClick(PointerEventData e) =>
                Seen.Add(RectTransformUtility.RectangleContainsScreenPoint((RectTransform)transform, e.position, e.pressEventCamera)
                    ? "click" : $"click at {e.position}, off the element");
        }

        [UnityTest]
        public IEnumerator AClickReachesAnElementUnlessSomethingCoversIt(
            [Values(RenderMode.ScreenSpaceOverlay, RenderMode.ScreenSpaceCamera)] RenderMode mode)
        {
            yield return new EnterPlayMode();
            var sent = new List<string>();
            var client = new PlaytestClient(new Playing()) { TestWire = sent.Add };
            var problems = new List<string>();
            var seen = new List<string>();
            try
            {
                client.TestConnected(true);
                new GameObject("ClickEvents", typeof(EventSystem));
                var camera = mode == RenderMode.ScreenSpaceCamera ? new GameObject("ClickCamera", typeof(Camera)).GetComponent<Camera>() : null;
                GameObject Surface(string name, params System.Type[] parts)
                {
                    var go = new GameObject(name, parts);
                    go.GetComponent<Canvas>().renderMode = mode;
                    go.GetComponent<Canvas>().worldCamera = camera;
                    return go;
                }
                var canvas = Surface("ClickCanvas", typeof(Canvas), typeof(GraphicRaycaster));
                var play = Element<Button>(canvas.transform, "Play", 0);
                play.AddComponent<Pressed>().Seen = seen;
                Object.DestroyImmediate(Element<Button>(play.transform, "Label", 0).GetComponent<Button>());
                var veil = Element<Button>(canvas.transform, "Veil", 0);
                Object.DestroyImmediate(veil.GetComponent<Button>());
                var mute = Surface("MuteCanvas", typeof(Canvas));
                Element<Button>(mute.transform, "Quit", 0).AddComponent<Pressed>().Seen = seen;
                for (var i = 0; i < 3; ++i) yield return null;

                string Click(string id, string action)
                {
                    seen.Clear();
                    Ops.Handle(client, 1, "ui_act", new Dictionary<string, object> { ["id"] = id, ["action"] = action });
                    return Json.Str(Json.ParseObject(sent.Last()), "error");
                }

                foreach (var action in new[] { "click", "right_click", "double_click" })
                {
                    var error = Click("ClickCanvas.Play", action);
                    if (error != $"ClickCanvas.Play is covered by {Paths.Of(veil)} at its middle") problems.Add($"{action} answered '{error}'");
                    if (seen.Count > 0) problems.Add($"{action} sent " + string.Join(", ", seen));
                }
                var quit = Click("MuteCanvas.Quit", "click");
                if (quit != "" || !seen.SequenceEqual(new[] { "enter", "down", "click" })) problems.Add($"on a canvas without a raycaster: '{quit}' {string.Join(", ", seen)}");
                veil.GetComponent<Image>().raycastTarget = false;
                var free = Click("ClickCanvas.Play", "click");
                if (free != "" || !seen.SequenceEqual(new[] { "enter", "down", "click" })) problems.Add($"with nothing over it but its own label: '{free}' {string.Join(", ", seen)}");

                var close = Element<Button>(play.transform, "Close", 0);
                Object.DestroyImmediate(Element<Button>(close.transform, "Cross", 0).GetComponent<Button>());
                for (var i = 0; i < 3; ++i) yield return null;
                var nested = Click("ClickCanvas.Play", "click");
                if (nested != $"ClickCanvas.Play is covered by {Paths.Of(close)} at its middle" || seen.Count > 0) problems.Add($"with a button in its middle: '{nested}' {string.Join(", ", seen)}");
                close.GetComponent<Button>().enabled = false;
                var off = Click("ClickCanvas.Play", "click");
                if (off != "" || !seen.SequenceEqual(new[] { "enter", "down", "click" })) problems.Add($"with that button's component off: '{off}' {string.Join(", ", seen)}");
            }
            finally
            {
                client.Shutdown();
            }
            yield return new ExitPlayMode();
            Assert.IsEmpty(problems, string.Join("; ", problems));
        }

        [UnityTest]
        public IEnumerator WhatCantBeDraggedOrTakeNoDropIsRefusedBeforeAnyInput()
        {
            yield return new EnterPlayMode();
            var sent = new List<string>();
            var client = new PlaytestClient(new Playing()) { TestWire = sent.Add };
            var problems = new List<string>();
            var seen = new List<string>();
            try
            {
                client.TestConnected(true);
                new GameObject("DragEvents", typeof(EventSystem));
                var canvas = new GameObject("DragCanvas", typeof(Canvas), typeof(GraphicRaycaster));
                canvas.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
                var slot = Element<Button>(canvas.transform, "Slot", -200);
                var bag = Element<Selectable>(canvas.transform, "Bag", 200);
                var plain = Element<Button>(canvas.transform, "Plain", 0);
                var item = slot.AddComponent<Item>();
                item.Seen = seen;
                item.Wrong = new List<string>();
                item.Bag = (RectTransform)bag.transform;
                bag.AddComponent<Bag>().Seen = seen;

                foreach (var (from, to, says) in new[]
                {
                    ("DragCanvas.Plain", "DragCanvas.Bag", "DragCanvas.Plain can't be dragged"),
                    ("DragCanvas.Slot", "DragCanvas.Plain", "DragCanvas.Plain can't take a drop"),
                })
                {
                    var answer = Drag(client, sent, from, to);
                    if (Json.Bool(answer, "ok", true) || Json.Num(answer, "status", 0) != 400 || Json.Str(answer, "error") != says)
                        problems.Add($"{from} onto {to} answered {Json.Write(answer)}");
                }
                if (seen.Count > 0) problems.Add("handlers ran " + string.Join(", ", seen));
                LogAssert.NoUnexpectedReceived();
            }
            finally
            {
                client.Shutdown();
            }
            yield return new ExitPlayMode();
            Assert.IsEmpty(problems, string.Join("; ", problems));
        }
    }
}
#endif
