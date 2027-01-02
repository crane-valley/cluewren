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

        static List<object> Elements(PlaytestClient client, List<string> sent)
        {
            Ops.Handle(client, 1, "ui", new Dictionary<string, object>());
            return Json.List(Json.Obj(Json.ParseObject(sent.Last()), "result"), "elements");
        }

        static string Ids(PlaytestClient client, List<string> sent) =>
            string.Join(", ", Elements(client, sent).Select(e => Json.Str((Dictionary<string, object>)e, "id")).OrderBy(id => id, System.StringComparer.Ordinal));

        static string Texts(PlaytestClient client, List<string> sent)
        {
            Ops.Handle(client, 1, "screen", new Dictionary<string, object>());
            return string.Join(", ", Json.Obj(Json.Obj(Json.ParseObject(sent.Last()), "result"), "texts")
                .Select(t => $"{t.Key}={t.Value}").OrderBy(t => t, System.StringComparer.Ordinal));
        }

        static string Click(PlaytestClient client, List<string> sent, string id)
        {
            Ops.Handle(client, 1, "ui_act", new Dictionary<string, object> { ["id"] = id, ["action"] = "click" });
            return Json.Str(Json.ParseObject(sent.Last()), "error", "clicked");
        }

        [UnityTest]
        public IEnumerator WhatIsCutOffOrBesideTheScreenIsNotSeenAndAClickScrollsItsList([Values(typeof(RectMask2D), typeof(Mask))] System.Type mask)
        {
            yield return new EnterPlayMode();
            var sent = new List<string>();
            var client = new PlaytestClient(new Playing()) { TestWire = sent.Add };
            var seen = new List<string>();
            var found = new List<string>();
            try
            {
                client.TestConnected(true);
                new GameObject("ListEvents", typeof(EventSystem));
                var canvas = new GameObject("Menu", typeof(Canvas), typeof(GraphicRaycaster));
                canvas.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
                var view = new GameObject("View", typeof(RectTransform), typeof(Image), mask, typeof(ScrollRect));
                view.transform.SetParent(canvas.transform, false);
                ((RectTransform)view.transform).sizeDelta = new Vector2(200, 200);
                var content = (RectTransform)new GameObject("Content", typeof(RectTransform)).transform;
                content.SetParent(view.transform, false);
                content.anchorMin = content.anchorMax = content.pivot = new Vector2(0.5f, 1);
                content.sizeDelta = new Vector2(200, 2000);
                view.GetComponent<ScrollRect>().content = content;
                GameObject Row(Transform parent, string name, float x, float y)
                {
                    var row = Element<Button>(parent, name, x);
                    ((RectTransform)row.transform).anchoredPosition = new Vector2(x, y);
                    if (name == "Far") row.AddComponent<Pressed>().Seen = seen;
                    var label = new GameObject(name + "Text", typeof(RectTransform), typeof(Text));
                    label.transform.SetParent(row.transform, false);
                    label.GetComponent<Text>().text = name;
                    return row;
                }
                Row(content, "Near", 0, 950);
                Row(content, "Far", 0, -950);
                Row(canvas.transform, "Parked", 5000, 0);
                for (var i = 0; i < 3; ++i) yield return null;

                found.Add(Ids(client, sent));
                found.Add(Texts(client, sent));
                found.Add(Click(client, sent, "Menu.Far"));
                found.Add(Ids(client, sent));
                found.Add(Click(client, sent, "Menu.Parked"));
                found.Add(string.Join(", ", seen));
            }
            finally
            {
                client.Shutdown();
            }
            yield return new ExitPlayMode();
            Assert.AreEqual(new[]
            {
                "Menu.Near", "Menu.NearText=Near", "clicked", "Menu.Far",
                "Menu.Parked is off the screen, where a player can't reach it: open the menu or panel it is on first", "enter, down, click",
            }, found, string.Join(" | ", found));
        }

        static ScrollRect ListOf(Transform parent, string name, float x, float y)
        {
            var view = new GameObject(name, typeof(RectTransform), typeof(Image), typeof(RectMask2D), typeof(ScrollRect));
            view.transform.SetParent(parent, false);
            ((RectTransform)view.transform).sizeDelta = new Vector2(200, 200);
            ((RectTransform)view.transform).anchoredPosition = new Vector2(x, y);
            var content = (RectTransform)new GameObject("Content", typeof(RectTransform)).transform;
            content.SetParent(view.transform, false);
            content.anchorMin = content.anchorMax = content.pivot = new Vector2(0.5f, 1);
            content.sizeDelta = new Vector2(200, 2000);
            view.GetComponent<ScrollRect>().content = content;
            return view.GetComponent<ScrollRect>();
        }

        static void Below(ScrollRect list, string name) =>
            ((RectTransform)Element<Button>(list.content, name, 0).transform).anchoredPosition = new Vector2(0, -950);

        [UnityTest]
        public IEnumerator AListIsScrolledOnlyWhereAPlayerSeesItAndNotForADragThatHasNoTarget()
        {
            yield return new EnterPlayMode();
            var sent = new List<string>();
            var client = new PlaytestClient(new Playing()) { TestWire = sent.Add };
            var found = new List<string>();
            try
            {
                client.TestConnected(true);
                new GameObject("ListEvents", typeof(EventSystem));
                var canvas = new GameObject("Menu", typeof(Canvas), typeof(GraphicRaycaster));
                canvas.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
                var closed = ListOf(canvas.transform, "Closed", 5000, 0);
                var open = ListOf(canvas.transform, "Open", 0, 0);
                var nested = ListOf(open.content, "Nested", 0, -500);
                Below(closed, "Shut");
                Below(open, "Item");
                Below(nested, "Deep");
                Element<Selectable>(canvas.transform, "Parked", 5000);
                for (var i = 0; i < 3; ++i) yield return null;

                string Scrolled() => string.Join(", ", new[] { closed, open, nested }.Where(l => l.content.anchoredPosition != Vector2.zero).Select(l => l.name));
                string Dragged(string to) => Json.Str(Drag(client, sent, "Menu.Item", to), "error");
                found.Add(Click(client, sent, "Menu.Shut"));
                found.Add(Dragged("Menu.Parked"));
                found.Add(Dragged("Menu.Gone"));
                found.Add(Scrolled());
                found.Add(Click(client, sent, "Menu.Deep"));
                found.Add(Ids(client, sent));
                found.Add(Scrolled());
            }
            finally
            {
                client.Shutdown();
            }
            yield return new ExitPlayMode();
            const string off = " is off the screen, where a player can't reach it: open the menu or panel it is on first";
            Assert.AreEqual(new[]
            {
                "Menu.Shut" + off, "Menu.Parked" + off, "no element Menu.Gone on screen to drop on", "", "clicked", "Menu.Deep", "Open, Nested",
            }, found, string.Join(" | ", found));
        }

        [UnityTest]
        public IEnumerator AClickScrollsAListOfUiToolkitInTheFrameInWhichItsPanelChanged()
        {
            yield return new EnterPlayMode();
            var sent = new List<string>();
            var client = new PlaytestClient(new Playing()) { TestWire = sent.Add };
            var found = new List<string>();
            try
            {
                client.TestConnected(true);
                var screen = new GameObject("Shop").AddComponent<UnityEngine.UIElements.UIDocument>();
                screen.panelSettings = ScriptableObject.CreateInstance<UnityEngine.UIElements.PanelSettings>();
                var gold = new UnityEngine.UIElements.Label("1");
                screen.rootVisualElement.Add(gold);
                var list = new UnityEngine.UIElements.ScrollView();
                list.style.width = 200;
                list.style.height = 200;
                screen.rootVisualElement.Add(list);
                var clicks = 0;
                foreach (var n in Enumerable.Range(0, 20))
                {
                    var row = new UnityEngine.UIElements.Button { name = "Row" + n };
                    row.style.height = 50;
                    row.style.flexShrink = 0;
                    row.RegisterCallback<UnityEngine.UIElements.ClickEvent>(_ => ++clicks);
                    list.Add(row);
                }
                for (var i = 0; i < 5; ++i) yield return null;

                found.Add(Ids(client, sent).Contains("Shop.Row15") ? "shown" : "scrolled out");
                gold.text = "2";
                found.Add(Click(client, sent, "Shop.Row15"));
                found.Add(Ids(client, sent).Contains("Shop.Row15") ? "shown" : "scrolled out");
                yield return null;
                found.Add(clicks.ToString());
            }
            finally
            {
                client.Shutdown();
            }
            yield return new ExitPlayMode();
            Assert.AreEqual(new[] { "scrolled out", "clicked", "shown", "1" }, found, string.Join(" | ", found));
        }

        [UnityTest]
        public IEnumerator TextsAreReadWithoutTheirMarkupAndAPasswordIsNotTold()
        {
            yield return new EnterPlayMode();
            var sent = new List<string>();
            var client = new PlaytestClient(new Playing()) { TestWire = sent.Add };
            string texts = "", fields = "";
            try
            {
                client.TestConnected(true);
                var canvas = new GameObject("Hud", typeof(Canvas), typeof(GraphicRaycaster));
                canvas.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
                Text Label(Transform parent, string name, string text, bool rich)
                {
                    var label = new GameObject(name, typeof(RectTransform), typeof(Text)).GetComponent<Text>();
                    label.transform.SetParent(parent, false);
                    label.supportRichText = rich;
                    label.text = text;
                    return label;
                }
                Label(canvas.transform, "Gold", "<b>Gold</b> <color=#ffcc00>12</color> <3 <Shift>", true);
                Label(canvas.transform, "Raw", "<b>x</b>", false);
                foreach (var (name, type) in new[] { ("Name", InputField.ContentType.Standard), ("Secret", InputField.ContentType.Password) })
                {
                    var field = Element<InputField>(canvas.transform, name, 0).GetComponent<InputField>();
                    field.textComponent = Label(field.transform, name + "Text", "", false);
                    field.contentType = type;
                    field.text = "abc";
                }
                var screen = new GameObject("Panel").AddComponent<UnityEngine.UIElements.UIDocument>();
                screen.panelSettings = ScriptableObject.CreateInstance<UnityEngine.UIElements.PanelSettings>();
                var root = screen.rootVisualElement;
                T Placed<T>(T element, string name) where T : UnityEngine.UIElements.VisualElement
                {
                    element.name = name;
                    element.style.width = 100;
                    element.style.height = 20;
                    root.Add(element);
                    return element;
                }
                Placed(new UnityEngine.UIElements.Label("<b>Hp</b> 3<br><sprite name=\"Key_E\"> <Shift>"), "Hp");
                Placed(new UnityEngine.UIElements.Label("<b>y</b>") { enableRichText = false }, "Plain");
                Placed(new UnityEngine.UIElements.TextField { value = "abc" }, "Nick");
                Placed(new UnityEngine.UIElements.TextField { value = "abc", isPasswordField = true }, "Pin");
                var aside = Placed(new UnityEngine.UIElements.Label("aside"), "Aside");
                aside.style.position = UnityEngine.UIElements.Position.Absolute;
                aside.style.left = 5000;
                for (var i = 0; i < 5; ++i) yield return null;

                texts = Texts(client, sent);
                fields = string.Join(", ", Elements(client, sent).Cast<Dictionary<string, object>>().Where(e => e.ContainsKey("text"))
                    .Select(e => e["id"] + "=" + e["text"]).OrderBy(e => e, System.StringComparer.Ordinal));
            }
            finally
            {
                client.Shutdown();
            }
            yield return new ExitPlayMode();
            StringAssert.Contains("Hud.Gold=Gold 12 <3 <Shift>", texts);
            StringAssert.Contains("Hud.Raw=<b>x</b>", texts);
            StringAssert.Contains("Panel.Hp=Hp 3\n[Key_E] <Shift>", texts);
            StringAssert.Contains("Panel.Plain=<b>y</b>", texts);
            StringAssert.DoesNotContain("aside", texts);
            Assert.AreEqual("Hud.Name=abc, Panel.Nick=abc", fields);
            Assert.AreEqual(1, System.Text.RegularExpressions.Regex.Matches(texts, "Panel\\.[^=]*=abc").Count, texts);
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
