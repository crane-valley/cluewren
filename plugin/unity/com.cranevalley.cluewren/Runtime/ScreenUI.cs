// Modified by Crane Valley: names renamed from Autopilot to Cluewren.
// What is on screen: texts (screen), and the controls a player's mouse can use (ui, ui_act). uGUI (Text, TextMeshPro,
// Selectables on screen-space canvases) and UI Toolkit (UIDocuments). IMGUI (OnGUI) draws without objects to read:
// it isn't seen. World-space canvases are things in the world: view tells their texts.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;
#if CLUEWREN_UGUI
using UnityEngine.EventSystems;
using UnityEngine.UI;
#endif
#if CLUEWREN_TMP
using TMPro;
#endif
#if CLUEWREN_UITK
using UIE = UnityEngine.UIElements;
#endif

namespace Cluewren
{
    public static class ScreenText
    {
        // By half a pixel: a panel parked right beside the screen shares its edge.
        static bool Meets(Rect box, Rect window) =>
            window.width > 1 && window.height > 1 && box.xMax > window.xMin + 0.5f && box.xMin < window.xMax - 0.5f
            && box.yMax > window.yMin + 0.5f && box.yMin < window.yMax - 0.5f;

        public static Rect Common(Rect a, Rect b) =>
            Rect.MinMaxRect(Mathf.Max(a.xMin, b.xMin), Mathf.Max(a.yMin, b.yMin), Mathf.Min(a.xMax, b.xMax), Mathf.Min(a.yMax, b.yMax));

        static string Unique(Dictionary<string, string> taken, string key)
        {
            if (!taken.ContainsKey(key)) return key;
            for (var i = 2; ; ++i)
                if (!taken.ContainsKey(key + "#" + i))
                    return key + "#" + i;
        }

#if CLUEWREN_UGUI
        static readonly Vector3[] corners = new Vector3[4];

        public static Rect Box(RectTransform rect, Canvas root)
        {
            var camera = root.renderMode != RenderMode.ScreenSpaceOverlay ? root.worldCamera : null;
            rect.GetWorldCorners(corners);
            var min = RectTransformUtility.WorldToScreenPoint(camera, corners[0]);
            var max = min;
            foreach (var corner in corners)
            {
                var at = RectTransformUtility.WorldToScreenPoint(camera, corner);
                min = Vector2.Min(min, at);
                max = Vector2.Max(max, at);
            }
            return Rect.MinMaxRect(min.x, min.y, max.x, max.y);
        }

        // (the engine doesn't mask a canvas that sorts by itself, as a dropdown's open list does)
        public static Rect Window(Component c, Canvas root)
        {
            var window = root.pixelRect;
            if (c is MaskableGraphic graphic && !graphic.maskable) return window;
            for (var t = c.transform; t != null; t = t.parent)
            {
                if (t != c.transform && t is RectTransform rect && (t.TryGetComponent<RectMask2D>(out var clip) && clip.isActiveAndEnabled
                        || t.TryGetComponent<Mask>(out var mask) && mask.MaskEnabled()))
                    window = Common(window, Box(rect, root));
                if (t == root.transform || t.TryGetComponent<Canvas>(out var own) && own.overrideSorting) break;
            }
            return window;
        }

        static bool InWindow(Component c, Canvas root)
        {
            if (!(c.transform is RectTransform rect)) return true;
            var box = Box(rect, root);
            var shrunk = (box.width <= 0 || box.height <= 0) && rect.rect.width > 0 && rect.rect.height > 0;
            return !shrunk && Meets(box, Window(c, root));
        }

        public static bool OnScreen(Component c, out Canvas root) => Drawn(c, out root) && InWindow(c, root);

        /// <summary>Whether a UI object is drawn, off the screen or on it: active, on an enabled screen-space canvas, not faded out.</summary>
        public static bool Drawn(Component c, out Canvas root)
        {
            root = null;
            if (c == null || !c.gameObject.activeInHierarchy) return false;
            if (c is Behaviour b && !b.enabled) return false;
            var canvas = c.GetComponentInParent<Canvas>();
            if (canvas == null || !canvas.isActiveAndEnabled) return false;
            root = canvas.rootCanvas;
            if (root.renderMode == RenderMode.WorldSpace) return false;
            foreach (var g in c.GetComponentsInParent<CanvasGroup>())
            {
                if (g.alpha <= 0.001f) return false;
                if (g.ignoreParentGroups) break;
            }
            return true;
        }

        public static string Owner(Canvas root)
        {
            return root != null ? root.name : "";
        }
#endif

        /// <summary>screen: {key: text} of every visible text on screen.</summary>
        public static Dictionary<string, string> Texts()
        {
            var texts = new Dictionary<string, string>();
#if CLUEWREN_UGUI
            foreach (var t in Loaded.All<Text>(FindObjectsInactive.Exclude))
            {
                if (!OnScreen(t, out var root) || t.color.a <= 0.001f || !(Read(t) is { Length: > 0 } text)) continue;
                texts[Unique(texts, Owner(root) + "." + t.gameObject.name)] = text;
            }
#endif
#if CLUEWREN_TMP
            foreach (var t in Loaded.All<TMP_Text>(FindObjectsInactive.Exclude))
            {
                if (t is TextMeshPro) continue;  // (a text in the world: view tells it)
                if (!OnScreen(t, out var root) || t.color.a <= 0.001f || t.alpha <= 0.001f || !(Read(t) is { Length: > 0 } text)) continue;
                texts[Unique(texts, Owner(root) + "." + t.gameObject.name)] = text;
            }
#endif
#if CLUEWREN_UITK
            foreach (var doc in Loaded.All<UIE.UIDocument>(FindObjectsInactive.Exclude))
            {
                if (doc == null || !doc.isActiveAndEnabled || doc.rootVisualElement == null) continue;
                UIE.UQueryExtensions.Query<UIE.TextElement>(doc.rootVisualElement).ForEach(e =>
                {
                    if (!OnScreen(e) || HidesPassword(e) || !(Read(e) is { Length: > 0 } text)) return;
                    var name = !string.IsNullOrEmpty(e.name) ? e.name : e.GetType().Name;
                    texts[Unique(texts, doc.gameObject.name + "." + name)] = text;
                });
            }
#endif
            return texts;
        }

        static readonly Regex LegacyTags = new Regex(@"</?(?:b|i|size|color|material)(?:=[^<>]*)?>|<quad(?:\s[^<>]*)?>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex TextTags = new Regex(@"</?(?:a|align|allcaps|alpha|b|color|cspace|font|font-weight|gradient|i|indent|line-height"
            + @"|line-indent|link|lowercase|margin|margin-left|margin-right|mark|material|mspace|nobr|noparse|page|pos|rotate|s|size|smallcaps|space"
            + @"|strikethrough|style|sub|sup|u|uppercase|voffset|width)(?:[\s=][^<>]*)?>|<#[0-9a-f]{3,8}>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex SpriteTag = new Regex(@"<sprite(?:[\s=][^<>]*?)??(?:name=(?:""(?<name>[^""<>]*)""|(?<name>[^\s<>]+))[^<>]*)?>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static string Plain(string rich)
        {
            var named = SpriteTag.Replace(rich, m => "[" + (m.Groups["name"].Success ? m.Groups["name"].Value : "sprite") + "]");
            return TextTags.Replace(Regex.Replace(named, "<br>", "\n", RegexOptions.IgnoreCase), "").Trim();
        }

        static string PlainLegacy(string text, bool rich) => (rich ? LegacyTags.Replace(text ?? "", "") : text ?? "").Trim();

        public static string Read(TextMesh t) => PlainLegacy(t.text, t.richText);

#if CLUEWREN_UGUI
        public static string Read(Text t) => PlainLegacy(t.text, t.supportRichText);
#endif
#if CLUEWREN_TMP
        public static string Read(TMP_Text t)
        {
            if (string.IsNullOrEmpty(t.text)) return "";
            if (!t.richText) return t.text.Trim();
            if (t.havePropertiesChanged) t.ForceMeshUpdate();
            var info = t.textInfo;
            if (info == null || info.characterCount == 0) return Plain(t.text);
            var read = new StringBuilder();
            for (var i = 0; i < info.characterCount && i < info.characterInfo.Length; ++i)
            {
                var c = info.characterInfo[i];
                if (c.elementType == TMP_TextElementType.Sprite) read.Append('[').Append((c.textElement as TMP_SpriteCharacter)?.name ?? "sprite").Append(']');
                else if (c.textElement != null && c.textElement.unicode > 0xFFFF) read.Append(char.ConvertFromUtf32((int)c.textElement.unicode));
                else read.Append(c.character);
            }
            return read.ToString().Trim();
        }
#endif

#if CLUEWREN_UITK
        public static string Read(UIE.TextElement e) => e.enableRichText ? Plain(e.text ?? "") : (e.text ?? "").Trim();

        // (the field's own text element holds what was typed, and draws it masked)
        static bool HidesPassword(UIE.TextElement e) => !(e is UIE.Label) && e.GetFirstAncestorOfType<UIE.TextField>()?.isPasswordField == true;

        public static bool OnScreen(UIE.VisualElement e)
        {
            if (!Drawn(e)) return false;
            var box = e.worldBound;
            var window = e.panel.visualTree.worldBound;
            if (float.IsNaN(box.width) || float.IsNaN(window.width)) return true;  // (not laid out yet)
            for (var v = e.parent; v != null; v = v.parent)
                if (v is UIE.ScrollView list && list.contentContainer.Contains(e))
                    window = Common(window, list.contentViewport.worldBound);
            return Meets(box, window);
        }

        public static bool Drawn(UIE.VisualElement e)
        {
            if (e.panel == null) return false;
            for (var v = e; v != null; v = v.parent)
            {
                var s = v.resolvedStyle;
                if (s.display == UIE.DisplayStyle.None || s.visibility == UIE.Visibility.Hidden || s.opacity <= 0.001f) return false;
            }
            return true;
        }
#endif
    }

    public static class ScreenUI
    {
        sealed class Element
        {
            public string Id, Kind, Name, Owner, Label;
            public bool Enabled;
            public bool Shown;
            public object Target;  // a uGUI Selectable, or a UI Toolkit element
        }

        static List<Element> last = new List<Element>();

        static string UniqueId(HashSet<string> ids, string id)
        {
            var u = id;
            for (var i = 2; ids.Contains(u); ++i) u = id + "#" + i;
            ids.Add(u);
            return u;
        }

        static List<Element> Scan()
        {
            var list = new List<Element>();
            var ids = new HashSet<string>();
#if CLUEWREN_UGUI
            var selectables = Loaded.All<Selectable>(FindObjectsInactive.Exclude)
                .OrderBy(s => s.transform.root.GetSiblingIndex()).ThenBy(s => Depth(s.transform)).ToList();
            foreach (var s in selectables)
            {
                if (!ScreenText.Drawn(s, out var root)) continue;
                var kind = Kind(s);
                if (kind == null) continue;
                var owner = ScreenText.Owner(root);
                list.Add(new Element
                {
                    Id = UniqueId(ids, owner + "." + s.gameObject.name),
                    Kind = kind,
                    Name = s.gameObject.name,
                    Owner = owner,
                    Label = Label(s.gameObject),
                    Enabled = s.IsInteractable(),
                    Shown = ScreenText.OnScreen(s, out _),
                    Target = s,
                });
            }
#endif
#if CLUEWREN_UITK
            foreach (var doc in Loaded.All<UIE.UIDocument>(FindObjectsInactive.Exclude))
            {
                if (doc == null || !doc.isActiveAndEnabled || doc.rootVisualElement == null) continue;
                UIE.UQueryExtensions.Query<UIE.VisualElement>(doc.rootVisualElement).ForEach(e =>
                {
                    var kind = e is UIE.Button ? "button" : e is UIE.Toggle ? "checkbox" : e is UIE.DropdownField ? "combo"
                        : e is UIE.Slider || e is UIE.SliderInt ? "slider" : e is UIE.TextField ? "text_input" : null;
                    if (kind == null || !ScreenText.Drawn(e)) return;
                    var name = !string.IsNullOrEmpty(e.name) ? e.name : e.GetType().Name;
                    var label = e is UIE.TextElement te ? ScreenText.Read(te) : e is UIE.BaseField<bool> bf ? bf.label : e is UIE.DropdownField df ? df.label
                        : e is UIE.TextField tf ? tf.label : e is UIE.Slider sl ? sl.label : "";
                    list.Add(new Element
                    {
                        Id = UniqueId(ids, doc.gameObject.name + "." + name),
                        Kind = kind,
                        Name = name,
                        Owner = doc.gameObject.name,
                        Label = label ?? "",
                        Enabled = e.enabledInHierarchy,
                        Shown = ScreenText.OnScreen(e),
                        Target = e,
                    });
                });
            }
#endif
            return list;
        }

        static int Depth(Transform t)
        {
            var d = 0;
            for (; t != null; t = t.parent) ++d;
            return d;
        }

#if CLUEWREN_UGUI
        static string Kind(Selectable s)
        {
            switch (s)
            {
                case Button _: return "button";
                case Toggle _: return "checkbox";
                case Slider _: return "slider";
                case Scrollbar _: return "slider";
                case Dropdown _: return "combo";
                case InputField _: return "text_input";
            }
#if CLUEWREN_TMP
            if (s is TMP_Dropdown) return "combo";
            if (s is TMP_InputField) return "text_input";
#endif
            return "widget";
        }

        /// <summary>The visible texts inside, then the names of its images' sprites (an icon says what a slot holds).</summary>
        static string Label(GameObject go)
        {
            var found = new List<string>();
            foreach (var t in go.GetComponentsInChildren<Text>())
                if (t.isActiveAndEnabled && found.Count < 4 && ScreenText.Read(t) is { Length: > 0 } text && !found.Contains(text))
                    found.Add(text);
#if CLUEWREN_TMP
            foreach (var t in go.GetComponentsInChildren<TMP_Text>())
                if (t.isActiveAndEnabled && found.Count < 4 && ScreenText.Read(t) is { Length: > 0 } text && !found.Contains(text))
                    found.Add(text);
#endif
            var icons = 0;
            foreach (var img in go.GetComponentsInChildren<Image>())
            {
                if (!img.isActiveAndEnabled || img.sprite == null || icons >= 2) continue;
                if (img.sprite.name == "UISprite" || img.sprite.name == "Background" || img.sprite.name == "Knob" || img.sprite.name == "Checkmark" || img.sprite.name == "UIMask" || img.sprite.name == "DropdownArrow" || img.sprite.name == "InputFieldBackground") continue;
                found.Add("[" + img.sprite.name + "]");
                ++icons;
            }
            return string.Join(" / ", found);
        }
#endif

        /// <summary>ui: the controls on screen ({"id", "kind", "name", "owner", "label", "enabled", ...}).</summary>
        public static List<object> List()
        {
            last = Scan().Where(e => e.Shown).ToList();
            var outList = new List<object>();
            foreach (var e in last)
            {
                var item = new Dictionary<string, object>
                {
                    ["id"] = e.Id, ["kind"] = e.Kind, ["name"] = e.Name, ["owner"] = e.Owner, ["label"] = e.Label, ["enabled"] = e.Enabled,
                };
#if CLUEWREN_UGUI
                switch (e.Target)
                {
                    case Toggle t: item["checked"] = t.isOn; break;
                    case Slider s: item["value"] = Json.Round(s.value, 4); break;
                    case Scrollbar sb: item["value"] = Json.Round(sb.value, 4); break;
                    case Dropdown d:
                        item["selected"] = d.options.Count > d.value && d.value >= 0 ? d.options[d.value].text : "";
                        item["options"] = d.options.Take(20).Select(o => (object)o.text).ToList();
                        break;
                    case InputField f when f.inputType != InputField.InputType.Password: item["text"] = f.text; break;
                }
#if CLUEWREN_TMP
                switch (e.Target)
                {
                    case TMP_Dropdown d:
                        item["selected"] = d.options.Count > d.value && d.value >= 0 ? d.options[d.value].text : "";
                        item["options"] = d.options.Take(20).Select(o => (object)o.text).ToList();
                        break;
                    case TMP_InputField f when f.inputType != TMP_InputField.InputType.Password: item["text"] = f.text; break;
                }
#endif
#endif
#if CLUEWREN_UITK
                switch (e.Target)
                {
                    case UIE.Toggle t: item["checked"] = t.value; break;
                    case UIE.Slider s: item["value"] = Json.Round(s.value, 4); break;
                    case UIE.SliderInt si: item["value"] = si.value; break;
                    case UIE.DropdownField d:
                        item["selected"] = d.value ?? "";
                        item["options"] = d.choices.Take(20).Select(o => (object)o).ToList();
                        break;
                    case UIE.TextField f when !f.isPasswordField: item["text"] = f.value; break;
                }
#endif
                outList.Add(item);
            }
            return outList;
        }

        /// <summary>ui_act: {"id", "action": "click"|"right_click"|"double_click"|"set"|"drag", "value"?, "text"?, "option"?, "to"?}.
        /// Returns "" or what went wrong.</summary>
        public static string Act(Dictionary<string, object> args)
        {
            var id = Json.Str(args, "id");
            var action = Json.Str(args, "action", "click");
            last = Scan();
            var e = last.FirstOrDefault(x => x.Id == id);
            if (e == null) return $"no element {id} on screen";
            if (!e.Enabled) return $"{id} is disabled";
#if CLUEWREN_UGUI
            var toId = Json.Str(args, "to");
            if (action == "drag" && e.Target is Selectable && DropOn(toId, out _) is { Length: > 0 } refused) return refused;
#endif
            var unreached = Reach(e);
            if (unreached.Length > 0) return unreached;
            var text = Given(args, "text", "value");
            var option = Given(args, "option", "text", "value");
            var number = double.IsNaN(Json.Num(args, "value", double.NaN)) ? (float?)null : (float)Json.Num(args, "value", 0);
            var on = Flag(Json.Str(args, "value"));
#if CLUEWREN_UGUI
            if (e.Target is Selectable s)
            {
                var go = s.gameObject;
                switch (action)
                {
                    case "click":
                        if (s is Dropdown dd && Json.Has(args, "option"))
                            return SetDropdown(id, Json.Str(args, "option"), dd.options.Select(o => o.text).ToList(), i => dd.value = i);
#if CLUEWREN_TMP
                        if (s is TMP_Dropdown td && Json.Has(args, "option"))
                            return SetDropdown(id, Json.Str(args, "option"), td.options.Select(o => o.text).ToList(), i => td.value = i);
#endif
                        return Click(go, id, PointerEventData.InputButton.Left, 1);
                    case "right_click":
                        return Click(go, id, PointerEventData.InputButton.Right, 1);
                    case "double_click":
                        return Click(go, id, PointerEventData.InputButton.Left, 2);
                    case "set":
                        switch (s)
                        {
                            case Slider sl:
                                if (number == null) return TakesNumber(id);
                                sl.value = number.Value;
                                return "";
                            case Scrollbar sb:
                                if (number == null) return TakesNumber(id);
                                sb.value = number.Value;
                                return "";
                            case Toggle t:
                                if (on == null) return TakesFlag(id);
                                t.isOn = on.Value;
                                return "";
                            case Dropdown d:
                                return SetDropdown(id, option, d.options.Select(o => o.text).ToList(), i => d.value = i);
                            case InputField f:
                                if (text == null) return TakesText(id);
                                f.text = text;
                                f.onEndEdit.Invoke(f.text);
                                f.onSubmit?.Invoke(f.text);
                                return "";
                        }
#if CLUEWREN_TMP
                        if (s is TMP_InputField tf)
                        {
                            if (text == null) return TakesText(id);
                            tf.text = text;
                            tf.onEndEdit.Invoke(tf.text);
                            tf.onSubmit.Invoke(tf.text);
                            return "";
                        }
                        if (s is TMP_Dropdown tdd)
                            return SetDropdown(id, option, tdd.options.Select(o => o.text).ToList(), i => tdd.value = i);
#endif
                        return $"{id} takes no value";
                    case "drag":
                    {
                        var moved = DropOn(toId, out var onto);
                        return moved.Length > 0 ? moved : Drag(go, id, onto.gameObject, toId);
                    }
                }
                return $"unknown action {action}";
            }
#endif
#if CLUEWREN_UITK
            if (e.Target is UIE.VisualElement ve)
            {
                switch (action)
                {
                    case "click":
                    case "double_click":
                        if (ve is UIE.Toggle t)
                        {
                            t.value = !t.value;
                            return "";
                        }
                        if (ve is UIE.DropdownField df && Json.Has(args, "option"))
                        {
                            return SetDropdown(id, option, df.choices, i => df.value = df.choices[i]);
                        }
                        using (var submit = UIE.NavigationSubmitEvent.GetPooled())
                        {
                            submit.target = ve;
                            ve.SendEvent(submit);
                        }
                        using (var click = UIE.ClickEvent.GetPooled())
                        {
                            click.target = ve;
                            ve.SendEvent(click);
                        }
                        return "";
                    case "set":
                        switch (ve)
                        {
                            case UIE.Slider sl:
                                if (number == null) return TakesNumber(id);
                                sl.value = number.Value;
                                return "";
                            case UIE.SliderInt si:
                                if (number == null) return TakesNumber(id);
                                si.value = (int)number.Value;
                                return "";
                            case UIE.Toggle tg:
                                if (on == null) return TakesFlag(id);
                                tg.value = on.Value;
                                return "";
                            case UIE.TextField tf:
                                if (text == null) return TakesText(id);
                                tf.value = text;
                                return "";
                            case UIE.DropdownField d:
                                return SetDropdown(id, option, d.choices, i => d.value = d.choices[i]);
                        }
                        return $"{id} takes no value";
                }
                return $"unknown action {action} for a UI Toolkit element";
            }
#endif
            return $"no element {id} on screen";
        }

        static string Reach(Element e)
        {
            var listed = false;
#if CLUEWREN_UGUI
            if (e.Target is Selectable s)
            {
                var lists = s.GetComponentsInParent<ScrollRect>()
                    .Where(l => l.isActiveAndEnabled && l.content != null && s.transform.IsChildOf(l.content)).ToList();
                listed = Show(lists, l => ScreenText.OnScreen(l, out _), (l, inner) => ScrollTo(l, (RectTransform)(inner != null ? inner : (Component)s).transform));
                if (ScreenText.OnScreen(s, out _)) return "";
            }
#endif
#if CLUEWREN_UITK
            if (e.Target is UIE.VisualElement ve)
            {
                var lists = new List<UIE.ScrollView>();
                for (var v = ve.parent; v != null; v = v.parent)
                    if (v is UIE.ScrollView list && list.contentContainer.Contains(ve)) lists.Add(list);
                listed = Show(lists, ScreenText.OnScreen, (l, inner) => l.ScrollTo(inner ?? ve));
                if (ScreenText.OnScreen(ve)) return "";
            }
#endif
            return listed ? $"{e.Id} is off the screen, and its list doesn't scroll to it" : OffScreen(e.Id);
        }

        static string OffScreen(string id) => $"{id} is off the screen, where a player can't reach it: open the menu or panel it is on first";

        static bool Show<T>(List<T> innermostFirst, Func<T, bool> onScreen, Action<T, T> scrollTo) where T : class
        {
            for (var at = innermostFirst.Count - 1; at >= 0; --at)
            {
                if (!onScreen(innermostFirst[at])) return false;
                var inner = at > 0 ? innermostFirst[at - 1] : null;
                for (var outer = at; outer < innermostFirst.Count; ++outer) scrollTo(innermostFirst[outer], inner);
            }
            return innermostFirst.Count > 0;
        }

#if CLUEWREN_UGUI
        static string DropOn(string id, out Component target)
        {
            target = last.FirstOrDefault(x => x.Id == id)?.Target as Component;
            return target == null ? $"no element {id} on screen to drop on" : ScreenText.OnScreen(target, out _) ? "" : OffScreen(id);
        }
#endif

        static string Given(Dictionary<string, object> args, params string[] keys)
        {
            foreach (var key in keys)
                if (Json.Has(args, key)) return Json.Str(args, key);
            return null;
        }

        static bool? Flag(string value)
        {
            if (bool.TryParse(value, out var on)) return on;
            return value == "1" ? true : value == "0" ? false : (bool?)null;
        }

        static string TakesNumber(string id) => $"{id} takes value, a number";

        static string TakesFlag(string id) => $"{id} takes value, true or false";

        static string TakesText(string id) => $"{id} takes text or value";

        static string SetDropdown(string id, string option, List<string> options, Action<int> set)
        {
            if (option == null) return $"{id} takes option, text or value";
            var i = options.FindIndex(o => o == option);
            if (i < 0) i = options.FindIndex(o => string.Equals(o, option, StringComparison.OrdinalIgnoreCase));
            if (i < 0) return $"{id} has no option {option} (it has: {string.Join(", ", options.Take(20))})";
            set(i);
            return "";
        }

#if CLUEWREN_UGUI
        static void ScrollTo(ScrollRect list, RectTransform item)
        {
            var view = list.viewport != null ? list.viewport : (RectTransform)list.transform;
            var corners = new Vector3[4];
            item.GetWorldCorners(corners);
            var min = view.InverseTransformPoint(corners[0]);
            var max = min;
            foreach (var corner in corners)
            {
                var at = view.InverseTransformPoint(corner);
                min = Vector3.Min(min, at);
                max = Vector3.Max(max, at);
            }
            var window = view.rect;
            var step = new Vector3(list.horizontal ? Step(min.x, max.x, window.xMin, window.xMax) : 0,
                list.vertical ? Step(min.y, max.y, window.yMin, window.yMax) : 0);
            if (step == Vector3.zero) return;
            list.StopMovement();
            list.content.position += view.TransformVector(step);
        }

        static float Step(float from, float to, float low, float high) =>
            to - from > high - low ? (low + high - from - to) / 2 : to > high ? high - to : from < low ? low - from : 0;

        static PointerEventData Pointer(GameObject go, PointerEventData.InputButton button, int clicks)
        {
            var at = Middle(go);
            var hit = Hit(go, at);
            return new PointerEventData(EventSystem.current)
            {
                position = at,
                pressPosition = at,
                pointerCurrentRaycast = hit,
                pointerPressRaycast = hit,
                button = button,
                clickCount = clicks,
                clickTime = Time.unscaledTime,
                pointerPress = go,
                rawPointerPress = go,
                pointerEnter = go,
                eligibleForClick = true,
            };
        }

        /// <summary>What a mouse at the element's middle reaches in its place, or null. Also null when the raycast doesn't find
        /// the element at all: its canvas may have no GraphicRaycaster, or its middle nothing that takes raycasts.</summary>
        static GameObject Over(GameObject go)
        {
            var system = EventSystem.current;
            if (system == null) return null;
            var hits = new List<RaycastResult>();
            system.RaycastAll(new PointerEventData(system) { position = Middle(go) }, hits);
            hits.RemoveAll(h => !h.isValid);
            var reached = hits.FindIndex(h => h.gameObject.transform.IsChildOf(go.transform));
            if (reached != 0) return reached > 0 ? hits[0].gameObject : null;
            var taker = hits[0].gameObject.GetComponentsInParent<Selectable>().FirstOrDefault(s => s.enabled);
            return taker != null && taker.gameObject != go && taker.transform.IsChildOf(go.transform) ? taker.gameObject : null;
        }

        static string Click(GameObject go, string id, PointerEventData.InputButton button, int times)
        {
            var over = Over(go);
            if (over != null) return $"{id} is covered by {Paths.Of(over)} at its middle";
            for (var clicks = 1; clicks <= times; ++clicks) Click(go, button, clicks);
            return "";
        }

        /// <summary>As a player's mouse: over it, pressed, released, clicked (the events the input module sends).</summary>
        static void Click(GameObject go, PointerEventData.InputButton button, int clicks)
        {
            var data = Pointer(go, button, clicks);
            ExecuteEvents.ExecuteHierarchy(go, data, ExecuteEvents.pointerEnterHandler);
            var pressed = ExecuteEvents.ExecuteHierarchy(go, data, ExecuteEvents.pointerDownHandler) ?? go;
            data.pointerPress = ExecuteEvents.GetEventHandler<IPointerClickHandler>(go) ?? pressed;
            ExecuteEvents.Execute(pressed, data, ExecuteEvents.pointerUpHandler);
            if (data.pointerPress != null)
                ExecuteEvents.Execute(data.pointerPress, data, ExecuteEvents.pointerClickHandler);
            ExecuteEvents.ExecuteHierarchy(go, data, ExecuteEvents.pointerExitHandler);
        }

        /// <summary>A mouse drag as StandaloneInputModule and InputSystemUIInputModule make one (press, a move past the
        /// drag threshold, release), in one move from the source's middle to the target's, the pointer put on each
        /// element itself as for Click.</summary>
        static string Drag(GameObject go, string id, GameObject onto, string toId)
        {
            var system = EventSystem.current;
            if (system == null) return $"{id} can't be dragged: the scene has no EventSystem, so its UI takes no mouse";
            if (ExecuteEvents.GetEventHandler<IDragHandler>(go) == null) return $"{id} can't be dragged";
            if (ExecuteEvents.GetEventHandler<IDropHandler>(onto) == null) return $"{toId} can't take a drop";
            var from = Middle(go);
            var at = Middle(onto);
            var threshold = (float)system.pixelDragThreshold;
            if ((at - from).sqrMagnitude < threshold * threshold)
                return $"{toId} is within the drag threshold of {id}: a move between their middles starts no drag";

            var data = new PointerEventData(system) { button = PointerEventData.InputButton.Left, position = from };
            data.pointerCurrentRaycast = Hit(go, from);
            Hover(data, go);

            data.eligibleForClick = true;
            data.useDragThreshold = true;
            data.pressPosition = from;
            data.pointerPressRaycast = data.pointerCurrentRaycast;
            if (ExecuteEvents.GetEventHandler<ISelectHandler>(go) != system.currentSelectedGameObject)
                system.SetSelectedGameObject(null, data);
            var pressed = ExecuteEvents.ExecuteHierarchy(go, data, ExecuteEvents.pointerDownHandler);
            data.pointerClick = ExecuteEvents.GetEventHandler<IPointerClickHandler>(go);
            data.pointerPress = pressed != null ? pressed : data.pointerClick;
            data.rawPointerPress = go;
            data.clickCount = 1;
            data.clickTime = Time.unscaledTime;
            data.pointerDrag = ExecuteEvents.GetEventHandler<IDragHandler>(go);
            if (data.pointerDrag != null)
                ExecuteEvents.Execute(data.pointerDrag, data, ExecuteEvents.initializePotentialDrag);

            data.delta = at - from;
            data.position = at;
            data.pointerCurrentRaycast = Hit(onto, at);
            Hover(data, onto);
            if (data.pointerDrag != null)
            {
                ExecuteEvents.Execute(data.pointerDrag, data, ExecuteEvents.beginDragHandler);
                data.dragging = true;
                if (data.pointerPress != data.pointerDrag)
                {
                    ExecuteEvents.Execute(data.pointerPress, data, ExecuteEvents.pointerUpHandler);
                    data.eligibleForClick = false;
                    data.pointerPress = null;
                    data.rawPointerPress = null;
                }
                ExecuteEvents.Execute(data.pointerDrag, data, ExecuteEvents.dragHandler);
            }

            data.delta = Vector2.zero;
            // As InputSystemUIInputModule: a release over the pressed object's own click handler is a click and no drop.
            var isClick = data.pointerClick != null && data.eligibleForClick
                && data.pointerClick == ExecuteEvents.GetEventHandler<IPointerClickHandler>(onto);
            ExecuteEvents.Execute(data.pointerPress, data, ExecuteEvents.pointerUpHandler);
            var began = data.dragging && data.pointerDrag != null;
            GameObject took = null;
            if (isClick) ExecuteEvents.Execute(data.pointerClick, data, ExecuteEvents.pointerClickHandler);
            else if (began) took = ExecuteEvents.ExecuteHierarchy(onto, data, ExecuteEvents.dropHandler);
            data.eligibleForClick = false;
            data.pointerPress = null;
            data.rawPointerPress = null;
            data.pointerClick = null;
            if (began) ExecuteEvents.Execute(data.pointerDrag, data, ExecuteEvents.endDragHandler);
            data.dragging = false;
            data.pointerDrag = null;
            Hover(data, null);
            return !began ? $"{id} can't be dragged" : took == null ? $"{toId} didn't take the drop" : "";
        }

        static Vector2 Middle(GameObject go)
        {
            if (!(go.transform is RectTransform rt)) return Vector2.zero;
            var corners = new Vector3[4];
            rt.GetWorldCorners(corners);
            var canvas = go.GetComponentInParent<Canvas>();
            var root = canvas != null ? canvas.rootCanvas : null;
            var camera = root != null && root.renderMode != RenderMode.ScreenSpaceOverlay ? root.worldCamera : null;
            var middle = RectTransformUtility.WorldToScreenPoint(camera, (corners[0] + corners[2]) / 2f);
            if (root == null) return middle;
            var window = ScreenText.Window(rt, root);
            var shown = ScreenText.Common(ScreenText.Box(rt, root), window);
            return window.Contains(middle) || shown.width <= 0 || shown.height <= 0 ? middle : shown.center;
        }

        static RaycastResult Hit(GameObject go, Vector2 at)
        {
            return new RaycastResult
            {
                gameObject = go,
                module = go.GetComponentInParent<BaseRaycaster>(),
                screenPosition = at,
                worldPosition = go.transform.position,
                worldNormal = -go.transform.forward,
            };
        }

        /// <summary>The input module's exit and enter: exits from what the pointer was over up to the parent it shares
        /// with what it is over now, then enters up to that parent.</summary>
        static void Hover(PointerEventData data, GameObject to)
        {
            Transform common = null;
            if (data.pointerEnter != null && to != null)
                for (var t = data.pointerEnter.transform; t != null && common == null; t = t.parent)
                    if (to.transform.IsChildOf(t)) common = t;
            for (var t = data.pointerEnter != null ? data.pointerEnter.transform : null; t != null && t != common; t = t.parent)
            {
                ExecuteEvents.Execute(t.gameObject, data, ExecuteEvents.pointerExitHandler);
                data.hovered.Remove(t.gameObject);
            }
            data.pointerEnter = to;
            for (var t = to != null ? to.transform : null; t != null && t != common; t = t.parent)
            {
                ExecuteEvents.Execute(t.gameObject, data, ExecuteEvents.pointerEnterHandler);
                data.hovered.Add(t.gameObject);
            }
        }
#endif
    }
}
