// Modified by Crane Valley: the check for a stale export moved here from Runtime/Codex.cs, which is removed; renamed
// from CodexExport, and the export goes to <project>/.cluewren/export and nowhere else.
// The project as readable text for the agent (<project>/.cluewren/export/): what Unity keeps in binary-ish YAML with
// GUIDs and file IDs, written out with names. Run in the editor (before play mode, when it is needed), or headless:
//
//   Unity.exe -batchmode -nographics -quit -projectPath <project> -executeMethod Cluewren.Editor.ProjectExport.Run
//
// Files:
//   summary.txt          the project at a glance (written last: the export is complete when it is there)
//   build_scenes.txt     the scenes in the build, in order
//   scripts.txt          each script of the project: its class, base class and file
//   scenes/<path>.txt    each scene's hierarchy: objects (with the bridge's paths), components and their serialized
//                        values, references by name and path, UnityEvent listeners (what a button calls)
//   prefabs/<path>.txt   each prefab, the same way
//   data/<path>.txt      ScriptableObject assets and their values
//   input/<path>.txt     Input System action maps: actions, types, bindings, composites, control schemes; and the
//                        legacy Input Manager's axes
// Values are Unity's own: x right, y up, z forward, metres.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Cluewren.Editor
{
    public static class ProjectExport
    {
        const int MaxFileChars = 2 * 1024 * 1024;
        const int MaxArray = 32;
        const int MaxDepth = 4;
        const string AssetInventory = ".assets";
        const string EditInventory = "edit\n";
        const string PlayInventory = "play\n";

        /// <summary>-executeMethod Cluewren.Editor.ProjectExport.Run</summary>
        public static void Run()
        {
            try
            {
                Export(EditorHost.ProjectDirOf(Application.dataPath));
                EditorApplication.Exit(0);
            }
            catch (Exception e)
            {
                Debug.LogError("[Cluewren] The project index export failed: " + e);
                EditorApplication.Exit(1);
            }
        }

        /// <summary>Why the export should run ("missing", "stale"), or null when it is up to date.</summary>
        public static string Needed(string project)
        {
            var folder = Folder(project);
            if (!File.Exists(Path.Combine(folder, "summary.txt"))) return "missing";
            var inventory = Path.Combine(folder, AssetInventory);
            if (!File.Exists(inventory)) return "stale";
            var saved = File.ReadAllText(inventory);
            var current = CurrentAssets(project);
            if (saved == EditInventory + current) return null;
            // A live export skips unloaded scenes. Refresh them once edit mode can read their assets.
            return EditorApplication.isPlayingOrWillChangePlaymode && saved == PlayInventory + current ? null : "stale";
        }

        const string OwnPackage = "com.cranevalley.cluewren";
        static readonly HashSet<string> AssetExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".unity", ".prefab", ".asset", ".inputactions", ".controller", ".overrideController", ".mat", ".uxml", ".uss", ".cs"
        };

        static bool SkippedDir(string name)
        {
            return name.Equals("Library", StringComparison.OrdinalIgnoreCase) || name.Equals("Temp", StringComparison.OrdinalIgnoreCase)
                   || name.Equals("Logs", StringComparison.OrdinalIgnoreCase) || name.Equals("obj", StringComparison.OrdinalIgnoreCase)
                   || name.Equals("Build", StringComparison.OrdinalIgnoreCase) || name.Equals("Builds", StringComparison.OrdinalIgnoreCase)
                   || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) || name.StartsWith(".", StringComparison.Ordinal)
                   || name.EndsWith("~", StringComparison.Ordinal) || name.Equals(OwnPackage, StringComparison.OrdinalIgnoreCase);
        }

        static IEnumerable<string> Files(string dir)
        {
            foreach (var file in Directory.EnumerateFiles(dir)) yield return file;
            foreach (var child in Directory.EnumerateDirectories(dir))
                if (!SkippedDir(Path.GetFileName(child)))
                    foreach (var file in Files(child)) yield return file;
        }

        static IEnumerable<string> AssetFiles(string dir) => Files(dir).Where(file => AssetExtensions.Contains(Path.GetExtension(file)));

        static bool Imported(string name) =>
            !name.StartsWith(".", StringComparison.Ordinal) && !name.EndsWith("~", StringComparison.Ordinal)
            && !name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase);

        internal static List<string> ChangedSince(string project, DateTime since) =>
            new[] { "Assets", "Packages" }.Select(root => Path.Combine(project, root)).Where(Directory.Exists).SelectMany(Files)
                .Where(file => Imported(Path.GetFileName(file)) && File.GetLastWriteTimeUtc(file) > since)
                .Select(file => file.Substring(project.Length + 1).Replace('\\', '/')).OrderBy(file => file, StringComparer.Ordinal).ToList();

        static string CurrentAssets(string project)
        {
            var root = Path.Combine(project, "Assets");
            if (!Directory.Exists(root)) return "";
            return string.Join("\n", AssetFiles(root).OrderBy(path => path, StringComparer.Ordinal)
                .Select(path => path.Substring(root.Length + 1) + "\t" + File.GetLastWriteTimeUtc(path).Ticks));
        }

        public static string Folder(string project) => Path.Combine(project, Paths.DataFolder, "export");

        public static string MakeFolder(string project)
        {
            var home = Path.Combine(project, Paths.DataFolder);
            if (!Directory.Exists(home))
            {
                // What is kept here stays out of the user's repository unless the user edits this file, so whoever
                // makes the folder (this export or the brain) writes it.
                Directory.CreateDirectory(home);
                File.WriteAllText(Path.Combine(home, ".gitignore"), "*\n", new UTF8Encoding(false));
            }
            var dir = Folder(project);
            Directory.CreateDirectory(dir);
            return dir;
        }

        public static void Export(string project)
        {
            var started = DateTime.Now;
            var dir = MakeFolder(project);
            var summaryPath = Path.Combine(dir, "summary.txt");
            if (File.Exists(summaryPath)) File.Delete(summaryPath);
            var inventory = CurrentAssets(project);
            var counts = new Dictionary<string, int>();
            var playing = EditorApplication.isPlayingOrWillChangePlaymode;

            // Scenes: opened one by one in edit mode; in play mode only those loaded (live), the others kept as they were
            var scenesDir = Path.Combine(dir, "scenes");
            if (!playing && Directory.Exists(scenesDir)) Directory.Delete(scenesDir, true);
            var scenePaths = AssetDatabase.FindAssets("t:Scene", new[] { "Assets" }).Select(AssetDatabase.GUIDToAssetPath).OrderBy(p => p, StringComparer.Ordinal).ToList();
            if (playing && Directory.Exists(scenesDir))
            {
                var sceneExports = new HashSet<string>(scenePaths.Select(path => Strip(path) + ".txt"), StringComparer.Ordinal);
                foreach (var file in Directory.EnumerateFiles(scenesDir, "*.txt", SearchOption.AllDirectories))
                    if (!sceneExports.Contains(file.Substring(scenesDir.Length + 1).Replace('\\', '/'))) File.Delete(file);
            }
            var n = 0;
            foreach (var path in scenePaths)
            {
                var scene = SceneManager.GetSceneByPath(path);
                var opened = false;
                if (!scene.IsValid() || !scene.isLoaded)
                {
                    if (playing) continue;
                    try
                    {
                        scene = EditorSceneManager.OpenPreviewScene(path);
                        opened = true;
                    }
                    catch (Exception e)
                    {
                        Debug.LogWarning($"[Cluewren] Couldn't open {path} for the export: {e.Message}");
                        continue;
                    }
                }
                try
                {
                    var sb = new StringBuilder();
                    sb.AppendLine($"# Scene {path}" + (BuildIndex(path) >= 0 ? $" (build index {BuildIndex(path)})" : " (not in the build)") + (playing ? " - live, as play mode has it now" : ""));
                    sb.AppendLine("# Objects by the bridge's paths; values in Unity's frame (x right, y up, z forward, metres).");
                    sb.AppendLine();
                    var roots = new List<GameObject>();
                    scene.GetRootGameObjects(roots);
                    foreach (var root in roots)
                        DumpObject(sb, root, 0, go => Paths.Of(go));
                    Write(scenesDir, Strip(path) + ".txt", sb);
                    ++n;
                }
                finally
                {
                    if (opened) EditorSceneManager.ClosePreviewScene(scene);
                }
            }
            counts["scenes"] = n;

            // Prefabs
            var prefabsDir = Path.Combine(dir, "prefabs");
            if (Directory.Exists(prefabsDir)) Directory.Delete(prefabsDir, true);
            n = 0;
            foreach (var path in AssetDatabase.FindAssets("t:Prefab", new[] { "Assets" }).Select(AssetDatabase.GUIDToAssetPath).OrderBy(p => p, StringComparer.Ordinal))
            {
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (prefab == null) continue;
                var sb = new StringBuilder();
                sb.AppendLine($"# Prefab {path}");
                sb.AppendLine("# Objects by their path in the prefab; values in Unity's frame (x right, y up, z forward, metres).");
                sb.AppendLine();
                DumpObject(sb, prefab, 0, PrefabPath);
                Write(prefabsDir, Strip(path) + ".txt", sb);
                ++n;
            }
            counts["prefabs"] = n;

            // ScriptableObject data
            var dataDir = Path.Combine(dir, "data");
            if (Directory.Exists(dataDir)) Directory.Delete(dataDir, true);
            n = 0;
            foreach (var path in AssetDatabase.FindAssets("t:ScriptableObject", new[] { "Assets" }).Select(AssetDatabase.GUIDToAssetPath).Distinct().OrderBy(p => p, StringComparer.Ordinal))
            {
                if (path.EndsWith(".inputactions", StringComparison.OrdinalIgnoreCase)) continue;
                var assets = AssetDatabase.LoadAllAssetsAtPath(path).OfType<ScriptableObject>().Where(a => a != null && Reflect.IsGameType(a.GetType())).ToList();
                if (assets.Count == 0) continue;
                var sb = new StringBuilder();
                sb.AppendLine($"# Data {path}");
                foreach (var a in assets)
                {
                    sb.AppendLine();
                    sb.AppendLine($"{a.name} ({a.GetType().Name}{ScriptOf(a)})");
                    DumpFields(sb, a, 1);
                }
                Write(dataDir, Strip(path) + ".txt", sb);
                ++n;
            }
            counts["data"] = n;

            // Input
            var inputDir = Path.Combine(dir, "input");
            if (Directory.Exists(inputDir)) Directory.Delete(inputDir, true);
            counts["input"] = ExportInput(inputDir);

            // Build scenes, scripts
            var build = new StringBuilder();
            build.AppendLine("# Scenes in the build (index: path, enabled)");
            var i = 0;
            foreach (var s in EditorBuildSettings.scenes)
                build.AppendLine($"{(s.enabled ? (i++).ToString() : "-")}: {s.path}{(s.enabled ? "" : " (disabled)")}");
            File.WriteAllText(Path.Combine(dir, "build_scenes.txt"), build.ToString(), new UTF8Encoding(false));
            var scripts = new StringBuilder();
            scripts.AppendLine("# The project's scripts: class : base class  (file)");
            var nScripts = 0;
            foreach (var path in AssetDatabase.FindAssets("t:MonoScript", new[] { "Assets" }).Select(AssetDatabase.GUIDToAssetPath).OrderBy(p => p, StringComparer.Ordinal))
            {
                var script = AssetDatabase.LoadAssetAtPath<MonoScript>(path);
                var type = script != null ? script.GetClass() : null;
                scripts.AppendLine(type != null ? $"{type.FullName} : {type.BaseType?.Name}  ({path})" : $"(no class)  ({path})");
                ++nScripts;
            }
            File.WriteAllText(Path.Combine(dir, "scripts.txt"), scripts.ToString(), new UTF8Encoding(false));

            // The summary, last
            var summary = new StringBuilder();
            summary.AppendLine($"# {PlayerSettings.productName}: the Unity project at a glance (Cluewren export)");
            summary.AppendLine();
            summary.AppendLine($"product: {PlayerSettings.productName} by {PlayerSettings.companyName}");
            summary.AppendLine($"productGUID: {PlayerSettings.productGUID}");
            summary.AppendLine($"unity: {Application.unityVersion}");
            summary.AppendLine($"render pipeline: {(UnityEngine.Rendering.GraphicsSettings.defaultRenderPipeline != null ? UnityEngine.Rendering.GraphicsSettings.defaultRenderPipeline.name : "built-in")}");
            var input = Hands.Capabilities();
            summary.AppendLine($"input handling: {input["handling"]} (Input System package {(Hands.InputSystemCompiled ? "on" : "off")}, legacy Input Manager {(Hands.LegacyInputEnabled ? "on" : "off")})");
            foreach (var note in (List<object>)input["notes"]) summary.AppendLine("  note: " + note);
            summary.AppendLine($"scripts: {nScripts} (scripts.txt)");
            summary.AppendLine($"scenes: {counts["scenes"]} exported (scenes/), build list in build_scenes.txt");
            summary.AppendLine($"prefabs: {counts["prefabs"]} (prefabs/)");
            summary.AppendLine($"data assets: {counts["data"]} (data/)");
            summary.AppendLine($"input assets: {counts["input"]} (input/)");
            summary.AppendLine();
            summary.AppendLine("Paths: scene objects as the bridge names them: <scene>:/<root>/<child> (Gem@1 for the second of that name),");
            summary.AppendLine("components as <object path>|<Type>. Values in Unity's frame: x right, y up, z forward, metres;");
            summary.AppendLine("eulerAngles in degrees (y turns right, x tilts down).");
            summary.AppendLine($"exported: {DateTime.Now:yyyy-MM-dd HH:mm:ss} in {(DateTime.Now - started).TotalSeconds:0.0} s{(playing ? " (in play mode: scenes not loaded kept from the last export)" : "")}");
            File.WriteAllText(Path.Combine(dir, AssetInventory), (playing ? PlayInventory : EditInventory) + inventory, new UTF8Encoding(false));
            File.WriteAllText(summaryPath, summary.ToString(), new UTF8Encoding(false));
        }

        static int BuildIndex(string path)
        {
            var i = 0;
            foreach (var s in EditorBuildSettings.scenes)
            {
                if (!s.enabled) continue;
                if (s.path == path) return i;
                ++i;
            }
            return -1;
        }

        static string Strip(string assetPath)
        {
            return assetPath.StartsWith("Assets/", StringComparison.Ordinal) ? assetPath.Substring(7) : assetPath;
        }

        static void Write(string dir, string rel, StringBuilder sb)
        {
            var path = Path.Combine(dir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var text = sb.Length > MaxFileChars ? sb.ToString(0, MaxFileChars) + "\n... (cut: the file was too long)\n" : sb.ToString();
            File.WriteAllText(path, text, new UTF8Encoding(false));
        }

        static string PrefabPath(GameObject go)
        {
            var parts = new List<string>();
            for (var t = go.transform; t != null; t = t.parent) parts.Add(Paths.Escape(t.name));
            parts.Reverse();
            return string.Join("/", parts);
        }

        static string V(Vector3 v)
        {
            return $"({R(v.x)}, {R(v.y)}, {R(v.z)})";
        }

        static string R(float f)
        {
            return Math.Round(f, 3).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        static string ScriptOf(Object o)
        {
            if (o is MonoBehaviour mb)
            {
                var script = MonoScript.FromMonoBehaviour(mb);
                var path = script != null ? AssetDatabase.GetAssetPath(script) : "";
                return string.IsNullOrEmpty(path) ? "" : ", " + path;
            }
            if (o is ScriptableObject so)
            {
                var script = MonoScript.FromScriptableObject(so);
                var path = script != null ? AssetDatabase.GetAssetPath(script) : "";
                return string.IsNullOrEmpty(path) ? "" : ", " + path;
            }
            return "";
        }

        static void DumpObject(StringBuilder sb, GameObject go, int depth, Func<GameObject, string> pathOf)
        {
            if (sb.Length > MaxFileChars) return;
            var pad = new string(' ', depth * 2);
            var t = go.transform;
            var flags = new List<string>();
            if (!go.activeSelf) flags.Add("inactive");
            if (go.tag != "Untagged") flags.Add("tag " + go.tag);
            if (go.layer != 0) flags.Add("layer " + LayerMask.LayerToName(go.layer));
            if (go.isStatic) flags.Add("static");
            if (PrefabUtility.IsAnyPrefabInstanceRoot(go))
            {
                var source = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go);
                if (!string.IsNullOrEmpty(source)) flags.Add("prefab " + source);
            }
            sb.Append(pad).Append(pathOf(go));
            if (flags.Count > 0) sb.Append("  [").Append(string.Join(", ", flags)).Append(']');
            sb.AppendLine();
            sb.Append(pad).Append("  position ").Append(V(t.position)).Append("  euler ").Append(V(t.eulerAngles));
            if (t.localScale != Vector3.one) sb.Append("  scale ").Append(V(t.localScale));
            if (t is RectTransform rt) sb.Append("  rect ").Append(R(rt.rect.width)).Append('x').Append(R(rt.rect.height));
            sb.AppendLine();
            foreach (var c in go.GetComponents<Component>())
            {
                if (c == null)
                {
                    sb.Append(pad).AppendLine("  (missing script)");
                    continue;
                }
                if (c is Transform) continue;
                sb.Append(pad).Append("  ").Append(c.GetType().Name);
                if (c is Behaviour b && !b.enabled) sb.Append(" (disabled)");
                sb.Append(ScriptOf(c).Length > 0 ? " (" + ScriptOf(c).Substring(2) + ")" : "");
                sb.AppendLine(":");
                DumpFields(sb, c, depth + 2);
            }
            for (var i = 0; i < t.childCount; ++i)
                DumpObject(sb, t.GetChild(i).gameObject, depth + 1, pathOf);
        }

        static readonly HashSet<string> Noise = new HashSet<string>
        {
            "m_ObjectHideFlags", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset", "m_GameObject", "m_Script",
            "m_EditorHideFlags", "m_EditorClassIdentifier", "m_Name", "m_Enabled", "m_LightProbeUsage", "m_ReflectionProbeUsage",
            "m_RayTracingMode", "m_RayTraceProcedural", "m_RenderingLayerMask", "m_RendererPriority", "m_StaticBatchInfo",
            "m_StaticBatchRoot", "m_ProbeAnchor", "m_LightProbeVolumeOverride", "m_ScaleInLightmap", "m_ReceiveGI",
            "m_PreserveUVs", "m_IgnoreNormalsForChartDetection", "m_ImportantGI", "m_StitchLightmapSeams", "m_SelectedEditorRenderState",
            "m_MinimumChartSize", "m_AutoUVMaxDistance", "m_AutoUVMaxAngle", "m_LightmapParameters", "m_SortingLayerID",
            "m_SortingLayer", "m_SortingOrder", "m_AdditionalVertexStreams", "m_EnlightenVertexStream", "m_LightmapIndex",
            "m_LightmapIndexDynamic", "m_LightmapTilingOffset", "m_LightmapTilingOffsetDynamic", "m_DynamicOccludee",
            "m_StaticShadowCaster", "m_MotionVectors", "m_SmallMeshCulling", "m_ForceMeshLod", "m_MeshLodSelectionBias",
            "m_GlobalIlluminationMeshLod", "m_MaskInteraction", "m_ProvidesContacts", "m_LayerOverridePriority",
            "m_IncludeLayers", "m_ExcludeLayers", "m_CookingOptions", "m_CullTransparentMesh", "m_RaycastPadding",
        };

        [ThreadStatic] static bool builtin;

        static void DumpFields(StringBuilder sb, Object o, int depth)
        {
            builtin = !Reflect.IsGameType(o.GetType());
            SerializedObject so;
            try
            {
                so = new SerializedObject(o);
            }
            catch
            {
                return;
            }
            var pad = new string(' ', depth * 2);
            var it = so.GetIterator();
            var lines = 0;
            if (!it.NextVisible(true)) return;
            do
            {
                if (Noise.Contains(it.name)) continue;
                if (++lines > 80)
                {
                    sb.Append(pad).AppendLine("...");
                    break;
                }
                Value(sb, it, pad, 0);
            } while (it.NextVisible(false));
        }

        static string Label(SerializedProperty p)
        {
            var n = p.name;
            return n.StartsWith("m_", StringComparison.Ordinal) && n.Length > 2 ? char.ToLowerInvariant(n[2]) + n.Substring(3) : n;
        }

        static void Value(StringBuilder sb, SerializedProperty p, string pad, int depth)
        {
            var label = Label(p);
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer:
                    sb.Append(pad).Append(label).Append(" = ").AppendLine(p.longValue.ToString());
                    return;
                case SerializedPropertyType.Boolean:
                    sb.Append(pad).Append(label).Append(" = ").AppendLine(p.boolValue ? "true" : "false");
                    return;
                case SerializedPropertyType.Float:
                    sb.Append(pad).Append(label).Append(" = ").AppendLine(Math.Round(p.doubleValue, 4).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    return;
                case SerializedPropertyType.String:
                    sb.Append(pad).Append(label).Append(" = \"").Append(Cut(p.stringValue, 300)).AppendLine("\"");
                    return;
                case SerializedPropertyType.Enum:
                    var names = p.enumDisplayNames;
                    sb.Append(pad).Append(label).Append(" = ").AppendLine(p.enumValueIndex >= 0 && p.enumValueIndex < names.Length ? names[p.enumValueIndex] : p.intValue.ToString());
                    return;
                case SerializedPropertyType.ObjectReference:
                    sb.Append(pad).Append(label).Append(" = ").AppendLine(Ref(p.objectReferenceValue));
                    return;
                case SerializedPropertyType.Vector2:
                    sb.Append(pad).Append(label).Append(" = (").Append(R(p.vector2Value.x)).Append(", ").Append(R(p.vector2Value.y)).AppendLine(")");
                    return;
                case SerializedPropertyType.Vector3:
                    sb.Append(pad).Append(label).Append(" = ").AppendLine(V(p.vector3Value));
                    return;
                case SerializedPropertyType.Vector4:
                    sb.Append(pad).Append(label).Append(" = ").AppendLine(p.vector4Value.ToString());
                    return;
                case SerializedPropertyType.Quaternion:
                    sb.Append(pad).Append(label).Append(" = euler ").AppendLine(V(p.quaternionValue.eulerAngles));
                    return;
                case SerializedPropertyType.Color:
                    sb.Append(pad).Append(label).Append(" = ").AppendLine(p.colorValue.ToString());
                    return;
                case SerializedPropertyType.Rect:
                    sb.Append(pad).Append(label).Append(" = ").AppendLine(p.rectValue.ToString());
                    return;
                case SerializedPropertyType.Bounds:
                    sb.Append(pad).Append(label).Append(" = center ").Append(V(p.boundsValue.center)).Append(" extents ").AppendLine(V(p.boundsValue.extents));
                    return;
                case SerializedPropertyType.LayerMask:
                    sb.Append(pad).Append(label).Append(" = layers ").AppendLine(p.intValue == -1 ? "Everything" : p.intValue.ToString());
                    return;
                case SerializedPropertyType.AnimationCurve:
                    sb.Append(pad).Append(label).Append(" = curve of ").Append(p.animationCurveValue?.length ?? 0).AppendLine(" keys");
                    return;
                case SerializedPropertyType.ManagedReference:
                    sb.Append(pad).Append(label).Append(" = (").Append(p.managedReferenceFullTypename).AppendLine(")");
                    break;
            }
            if (p.type == "PersistentCallGroup" || label == "persistentCalls")
            {
                PersistentCalls(sb, p, pad, label);
                return;
            }
            if (p.isArray && p.propertyType == SerializedPropertyType.Generic)
            {
                if (builtin && depth > 0) return;
                sb.Append(pad).Append(label).Append(" = [").Append(p.arraySize).AppendLine(" items]");
                if (depth >= MaxDepth) return;
                for (var i = 0; i < p.arraySize && i < MaxArray; ++i)
                {
                    var e = p.GetArrayElementAtIndex(i);
                    if (e.propertyType == SerializedPropertyType.Generic)
                    {
                        sb.Append(pad).Append("  [").Append(i).AppendLine("]");
                        Children(sb, e, pad + "    ", depth + 1);
                    }
                    else
                    {
                        var line = new StringBuilder();
                        Value(line, e, "", depth + 1);
                        sb.Append(pad).Append("  [").Append(i).Append("] ").Append(line.ToString().Substring(line.ToString().IndexOf('=') + 2));
                    }
                }
                if (p.arraySize > MaxArray) sb.Append(pad).AppendLine("  ...");
                return;
            }
            if (p.propertyType == SerializedPropertyType.Generic && p.hasVisibleChildren)
            {
                // (Unity's own components: their nested settings structs are noise; events and arrays are kept)
                if (builtin && !p.type.Contains("Event")) return;
                if (p.type.Contains("UnityEvent") || p.type.EndsWith("Event", StringComparison.Ordinal))
                {
                    var calls = p.FindPropertyRelative("m_PersistentCalls.m_Calls");
                    if (calls != null)
                    {
                        PersistentCalls(sb, p.FindPropertyRelative("m_PersistentCalls"), pad, label);
                        return;
                    }
                }
                sb.Append(pad).Append(label).AppendLine(":");
                if (depth < MaxDepth) Children(sb, p, pad + "  ", depth + 1);
            }
        }

        static void Children(StringBuilder sb, SerializedProperty p, string pad, int depth)
        {
            var copy = p.Copy();
            var end = copy.GetEndProperty();
            if (!copy.NextVisible(true)) return;
            var n = 0;
            while (!SerializedProperty.EqualContents(copy, end))
            {
                if (++n > 60) break;
                Value(sb, copy, pad, depth);
                if (!copy.NextVisible(false)) break;
            }
        }

        static void PersistentCalls(StringBuilder sb, SerializedProperty group, string pad, string label)
        {
            var calls = group?.FindPropertyRelative("m_Calls");
            sb.Append(pad).Append(label).Append(" calls: ");
            if (calls == null || calls.arraySize == 0)
            {
                sb.AppendLine("(none set in the editor; code may add listeners)");
                return;
            }
            var parts = new List<string>();
            for (var i = 0; i < calls.arraySize; ++i)
            {
                var c = calls.GetArrayElementAtIndex(i);
                var target = c.FindPropertyRelative("m_Target")?.objectReferenceValue;
                var method = c.FindPropertyRelative("m_MethodName")?.stringValue;
                var arg = c.FindPropertyRelative("m_Arguments.m_StringArgument")?.stringValue;
                parts.Add($"{Ref(target)}.{method}({(string.IsNullOrEmpty(arg) ? "" : "\"" + arg + "\"")})");
            }
            sb.AppendLine(string.Join("; ", parts));
        }

        static string Ref(Object o)
        {
            if (o == null) return "None";
            if (o is GameObject go && go.scene.IsValid()) return Paths.Of(go);
            if (o is Transform tr && tr.gameObject.scene.IsValid()) return Paths.Of(tr.gameObject);
            if (o is Component c && c.gameObject.scene.IsValid()) return Paths.Of(c);
            var path = AssetDatabase.GetAssetPath(o);
            if (o is Component pc && !string.IsNullOrEmpty(path)) return $"{pc.GetType().Name} on {PrefabPath(pc.gameObject)} ({path})";
            if (o is GameObject pg && !string.IsNullOrEmpty(path)) return $"{PrefabPath(pg)} ({path})";
            return string.IsNullOrEmpty(path) ? $"{o.GetType().Name} {o.name}" : $"{o.GetType().Name} {o.name} ({path})";
        }

        static string Cut(string s, int n)
        {
            s = (s ?? "").Replace("\n", "\\n");
            return s.Length > n ? s.Substring(0, n) + "..." : s;
        }

        // -- input ---------------------------------------------------------------------------------------------

        static int ExportInput(string dir)
        {
            var n = 0;
#if CLUEWREN_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
            var paths = AssetDatabase.FindAssets("t:InputActionAsset").Select(AssetDatabase.GUIDToAssetPath)
                .Where(p => p.StartsWith("Assets/", StringComparison.Ordinal)).Distinct().OrderBy(p => p, StringComparer.Ordinal).ToList();
            foreach (var path in paths)
            {
                var asset = AssetDatabase.LoadAssetAtPath<UnityEngine.InputSystem.InputActionAsset>(path);
                if (asset == null) continue;
                var sb = new StringBuilder();
                var projectWide = false;
                try
                {
                    projectWide = UnityEngine.InputSystem.InputSystem.actions != null && AssetDatabase.GetAssetPath(UnityEngine.InputSystem.InputSystem.actions) == path;
                }
                catch
                {
                    // (none)
                }
                sb.AppendLine($"# Input actions {path}{(projectWide ? " (the project-wide actions)" : "")}");
                foreach (var scheme in asset.controlSchemes)
                    sb.AppendLine($"control scheme {scheme.name}: {string.Join(", ", scheme.deviceRequirements.Select(d => d.controlPath + (d.isOptional ? " (optional)" : "")))}");
                foreach (var map in asset.actionMaps)
                {
                    sb.AppendLine();
                    sb.AppendLine($"map {map.name}");
                    foreach (var action in map.actions)
                    {
                        sb.AppendLine($"  action {map.name}/{action.name}: {action.type}{(string.IsNullOrEmpty(action.expectedControlType) ? "" : " " + action.expectedControlType)}"
                                      + (string.IsNullOrEmpty(action.interactions) ? "" : $" interactions {action.interactions}")
                                      + (string.IsNullOrEmpty(action.processors) ? "" : $" processors {action.processors}"));
                        foreach (var b in action.bindings)
                        {
                            if (b.isComposite) sb.AppendLine($"    composite {b.path} {b.name}");
                            else
                                sb.AppendLine($"    {(b.isPartOfComposite ? "  " + b.name + ": " : "")}{b.path}"
                                              + (string.IsNullOrEmpty(b.groups) ? "" : $" [{b.groups}]")
                                              + (string.IsNullOrEmpty(b.interactions) ? "" : $" interactions {b.interactions}")
                                              + (string.IsNullOrEmpty(b.processors) ? "" : $" processors {b.processors}"));
                        }
                    }
                }
                Write(dir, Strip(path) + ".txt", sb);
                ++n;
            }
#endif
            // The legacy Input Manager's axes (ProjectSettings/InputManager.asset)
            var manager = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/InputManager.asset").FirstOrDefault();
            if (manager != null)
            {
                var so = new SerializedObject(manager);
                var axes = so.FindProperty("m_Axes");
                if (axes != null && axes.arraySize > 0)
                {
                    var sb = new StringBuilder();
                    sb.AppendLine($"# Legacy Input Manager axes (UnityEngine.Input; {(Hands.LegacyInputEnabled ? "enabled" : "not enabled")} in this project)");
                    for (var i = 0; i < axes.arraySize; ++i)
                    {
                        var a = axes.GetArrayElementAtIndex(i);
                        string S(string f) => a.FindPropertyRelative(f)?.stringValue ?? "";
                        sb.AppendLine($"{S("m_Name")}: +{S("positiveButton")} -{S("negativeButton")} alt +{S("altPositiveButton")} -{S("altNegativeButton")} type {a.FindPropertyRelative("type")?.intValue} axis {a.FindPropertyRelative("axis")?.intValue}");
                    }
                    Write(dir, "LegacyInputManager.txt", sb);
                    ++n;
                }
            }
            return n;
        }
    }
}
