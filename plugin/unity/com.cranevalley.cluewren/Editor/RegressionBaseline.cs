using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEditor.Compilation;
using UnityEditor.SceneManagement;
using UnityEngine;
using static Cluewren.Editor.RegressionFailure;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace Cluewren.Editor
{
    internal sealed class RegressionBaseline
    {
        readonly RegressionProfile profile;
        readonly RegressionScene[] scenes;
        internal readonly string Registry;
        internal RegressionProfile Profile => profile;

        internal RegressionBaseline()
        {
            var providers = TypeCache.GetTypesDerivedFrom<RegressionProfile>().Where(t => !t.IsAbstract && !t.IsGenericType).ToArray();
            Require(providers.Length == 1, "profile_unavailable");
            profile = (RegressionProfile)Activator.CreateInstance(providers[0]);
            Require(profile.Stateless && profile.PlayerPrefsKeys != null, "profile_unavailable");
            scenes = profile.Scenes().OrderBy(s => s.Path, StringComparer.Ordinal).ToArray();
            Require(scenes.Length > 0 && scenes.Select(s => s.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() == scenes.Length &&
                scenes.Select(s => s.Guid).Distinct(StringComparer.OrdinalIgnoreCase).Count() == scenes.Length, "registry_mismatch");
            foreach (var scene in scenes)
            {
                Require(scene.Path.StartsWith("Assets/", StringComparison.Ordinal) && scene.Path.EndsWith(".unity", StringComparison.Ordinal) &&
                    scene.Path.IndexOfAny(new[] { '\\', '~', ':' }) < 0 &&
                    !scene.Path.Split('/').Any(s => s.Length == 0 || s.EndsWith(".") || s.EndsWith(" ")) &&
                    AssetDatabase.GUIDToAssetPath(scene.Guid) == scene.Path &&
                    AssetDatabase.AssetPathToGUID(scene.Path) == scene.Guid, "registry_mismatch");
                CheckPath(scene.Path);
            }
            Registry = Digest(Json.Write(scenes.Select(s => s.Describe()).ToList()));
        }

        internal RegressionScene Scene(string map)
        {
            var scene = scenes.SingleOrDefault(s => s.Path == map);
            Require(scene != null, "registry_mismatch");
            return scene;
        }

        internal static void CheckSettings()
        {
            Require(PlayerSettings.runInBackground && (!EditorSettings.enterPlayModeOptionsEnabled ||
                (EditorSettings.enterPlayModeOptions & (EnterPlayModeOptions.DisableDomainReload |
                    EnterPlayModeOptions.DisableSceneReload)) == 0), "profile_unavailable");
        }

        internal static void CheckEdit(bool beforeRefresh = false)
        {
            CheckSettings();
            Require(!EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling &&
                !EditorApplication.isUpdating && (beforeRefresh || !EditorUtility.scriptCompilationFailed), "profile_unavailable");
            for (var i = 0; i < EditorSceneManager.sceneCount; i++)
                Require(!EditorSceneManager.GetSceneAt(i).isDirty, "profile_unavailable");
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            Require(stage == null || !stage.scene.isDirty, "profile_unavailable");
            foreach (var asset in Resources.FindObjectsOfTypeAll<Object>())
            {
                if (asset == null || !EditorUtility.IsPersistent(asset) || !EditorUtility.IsDirty(asset)) continue;
                string path = AssetDatabase.GetAssetPath(asset);
                if (path.StartsWith("Assets/", StringComparison.Ordinal) ||
                    path.StartsWith("Packages/", StringComparison.Ordinal) ||
                    path.StartsWith("ProjectSettings/", StringComparison.Ordinal))
                    throw new RegressionFailure("profile_unavailable");
            }
        }

        internal static string Settings()
        {
            var data = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var path in new[] { "Packages/manifest.json", "Packages/packages-lock.json" }
                .Concat(SettingsFiles("ProjectSettings")))
                data.Add(path.Replace('\\', '/'), FileDigest(path));
            return Digest(Json.Write(data.ToDictionary(p => p.Key, p => (object)p.Value)));
        }

        static IEnumerable<string> SettingsFiles(string directory)
        {
            CheckPath(directory);
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                if (!Directory.Exists(path)) yield return path;
                else foreach (var file in SettingsFiles(path)) yield return file;
            }
        }

        static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();

        static string FileDigest(string path)
        {
            CheckPath(path);
            using (var hash = SHA256.Create())
            using (var input = File.OpenRead(path))
                return Hex(hash.ComputeHash(input));
        }

        static string Digest(string content)
        {
            using (var hash = SHA256.Create())
                return Hex(hash.ComputeHash(Encoding.UTF8.GetBytes(content)));
        }

        static void CheckPath(string path)
        {
            for (var item = Path.GetFullPath(path); !string.IsNullOrEmpty(item); item = Path.GetDirectoryName(item))
                if (Directory.Exists(item) || File.Exists(item))
                    Require((File.GetAttributes(item) & FileAttributes.ReparsePoint) == 0, "profile_unavailable");
        }

        static string Physical(string path)
        {
            if (File.Exists(path)) return path;
            var package = PackageInfo.FindForAssetPath(path);
            Require(package != null && path.StartsWith(package.assetPath + "/", StringComparison.Ordinal), "baseline_changed");
            return Path.Combine(package.resolvedPath, path.Substring(package.assetPath.Length + 1));
        }

        static void CheckImport(string path)
        {
            var log = AssetImporter.GetImportLog(path);
            if (log?.logEntries == null) return;
            Require(!log.logEntries.Any(e => (e.flags & ImportLogFlags.Error) != 0), "refresh_failed");
        }

        // A disk edit that races the import must not be credited to the already-loaded assemblies.
        internal static string RefreshStamp(out string[] missingMeta) => HashEntries(CompileInputs(out missingMeta));

        static bool ProjectPackage(PackageInfo package) =>
            package.source != UnityEditor.PackageManager.PackageSource.BuiltIn &&
            !(package.name.StartsWith("com.unity.", StringComparison.Ordinal) &&
                package.source == UnityEditor.PackageManager.PackageSource.Registry);

        static Dictionary<string, string> CompileInputs(out string[] missingMeta)
        {
            var entries = new Dictionary<string, string>(StringComparer.Ordinal);
            // A pre-import compilation graph still lists removed scripts and omits new ones.
            var missing = new List<string>();
            AddInputs("Assets", "Assets", entries, missing);
            foreach (var package in PackageInfo.GetAllRegisteredPackages().Where(ProjectPackage))
                AddInputs(package.resolvedPath, package.assetPath, entries, missing);
            missingMeta = missing.ToArray();
            return entries;
        }

        internal static void AddInputs(string directory, string relative, IDictionary<string, string> entries, List<string> missing)
        {
            CheckPath(directory);
            foreach (string path in Directory.EnumerateFileSystemEntries(directory))
            {
                string name = Path.GetFileName(path);
                if (name.StartsWith(".", StringComparison.Ordinal) || name.EndsWith("~", StringComparison.Ordinal)) continue;
                string key = relative + "/" + name;
                if (Directory.Exists(path))
                    AddInputs(path, key, entries, missing);
                else
                {
                    switch (Path.GetExtension(name).ToLowerInvariant())
                    {
                        case ".cs":
                        case ".asmdef":
                        case ".asmref":
                        case ".rsp":
                        case ".dll":
                            entries.Add(key, FileDigest(path));
                            if (File.Exists(path + ".meta")) entries.Add(key + ".meta", FileDigest(path + ".meta"));
                            else missing.Add(key + ".meta");
                            break;
                    }
                }
            }
        }

        static void CollectAsset(Object asset, IDictionary<string, string> entries)
        {
            Require(asset != null && EditorUtility.IsPersistent(asset) && !EditorUtility.IsDirty(asset), "baseline_changed");
            Require(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out string guid, out long fileId) &&
                !string.IsNullOrWhiteSpace(guid), "baseline_changed");
            entries["asset:" + guid + ":" + fileId] = Digest(EditorJsonUtility.ToJson(asset));
        }

        Object[] mutable;
        string[] dependencies;

        internal static string[] Dependencies(IEnumerable<string> scenePaths, Object[] additional)
        {
            foreach (var asset in additional)
                Require(asset != null && EditorUtility.IsPersistent(asset) &&
                    !string.IsNullOrEmpty(AssetDatabase.GetAssetPath(asset)), "baseline_changed");
            var roots = scenePaths.Concat(additional.Select(AssetDatabase.GetAssetPath)).Distinct().ToArray();
            return AssetDatabase.GetDependencies(roots, true).Concat(roots)
                .Where(path => path != "Resources/unity_builtin_extra" && path != "Library/unity default resources")
                .Distinct().ToArray();
        }

        internal static IEnumerable<Object> Originals(string path)
        {
            foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(path))
                if (asset is Material || asset is ScriptableObject) yield return asset;
            if (!path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) &&
                AssetDatabase.GetMainAssetTypeAtPath(path) != typeof(GameObject)) yield break;
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            Require(prefab != null, "baseline_changed");
            foreach (var component in prefab.GetComponentsInChildren<Component>(true))
            {
                Require(component != null, "baseline_changed");
                if (component is Transform) yield return component.gameObject;
                yield return component;
            }
        }

        internal static string MutableHash(IEnumerable<Object> assets)
        {
            var values = new Dictionary<string, string>();
            foreach (var asset in assets) CollectAsset(asset, values);
            return HashEntries(values);
        }

        internal string MutableAssets()
        {
            if (mutable == null)
            {
                var additional = profile.AdditionalAssets().ToArray();
                dependencies = Dependencies(scenes.Select(scene => scene.Path), additional);
                mutable = dependencies.Where(path => !path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                    .SelectMany(Originals).Concat(additional).Distinct().ToArray();
            }
            return MutableHash(mutable);
        }

        void CollectDependencies(IDictionary<string, string> entries, bool checkShaders, long importStart, HashSet<string> generated)
        {
            foreach (var path in dependencies)
            {
                string physical = Physical(path);
                if (checkShaders)
                {
                    CheckImport(path);
                    Require(File.GetLastWriteTimeUtc(physical).Ticks <= importStart &&
                        (generated.Contains(path + ".meta") || File.GetLastWriteTimeUtc(physical + ".meta").Ticks <= importStart),
                        "refresh_failed");
                }
                entries["file:" + path] = FileDigest(physical);
                entries["meta:" + path] = FileDigest(physical + ".meta");
                if (!checkShaders || path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(path))
                {
                    if (asset is Shader shader)
                        Require(!ShaderUtil.ShaderHasError(shader), "refresh_failed");
                    if (asset is ComputeShader compute)
                        Require(!ShaderUtil.GetComputeShaderMessages(compute).Any(m => m.severity.ToString() == "Error"), "refresh_failed");
                }
            }
        }

        static string HashEntries(IEnumerable<KeyValuePair<string, string>> entries)
        {
            var text = new StringBuilder();
            foreach (var pair in entries.OrderBy(p => p.Key, StringComparer.Ordinal))
                text.Append(pair.Key.Length).Append(':').Append(pair.Key).Append(pair.Value.Length).Append(':').Append(pair.Value);
            return Digest(text.ToString());
        }

        static IEnumerable<System.Reflection.Assembly> Loaded() =>
#if UNITY_6000_6_OR_NEWER
            UnityEngine.Assemblies.CurrentAssemblies.GetLoadedAssemblies().Where(a => !a.IsDynamic);
#else
            AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic);
#endif

        static bool Platform(string name) => name == "mscorlib" || name == "netstandard" || name == "System" ||
            name.StartsWith("System.", StringComparison.Ordinal) || name.StartsWith("Microsoft.", StringComparison.Ordinal) ||
            name.StartsWith("Unity.", StringComparison.Ordinal) || name.StartsWith("UnityEngine", StringComparison.Ordinal) ||
            name.StartsWith("UnityEditor", StringComparison.Ordinal);

        static bool ProjectAssembly(UnityEditor.Compilation.Assembly assembly)
        {
            if (!Platform(assembly.name) || assembly.sourceFiles.Any(f => f.StartsWith("Assets/", StringComparison.Ordinal)))
                return true;
            var path = CompilationPipeline.GetAssemblyDefinitionFilePathFromAssemblyName(assembly.name);
            var package = string.IsNullOrEmpty(path) ? null : PackageInfo.FindForAssetPath(path);
            return package != null && ProjectPackage(package);
        }

        internal string Assemblies()
        {
            var result = new Dictionary<string, string>();
            var targets = new HashSet<string>(CompilationPipeline.GetAssemblies(AssembliesType.Editor)
                .Where(ProjectAssembly)
                .Select(a => a.name));
            foreach (var assembly in Loaded())
            {
                string name = assembly.GetName().Name;
#if UNITY_6000_7_OR_NEWER
                string path = assembly.GetLoadedAssemblyPath();
#else
                string path = assembly.Location;
#endif
                if (!targets.Contains(name) && assembly != profile.GetType().Assembly &&
                    (string.IsNullOrEmpty(path) || !path.Replace('\\', '/').StartsWith(
                        EditorHost.Instance.ProjectDir.Replace('\\', '/') + "/", StringComparison.OrdinalIgnoreCase))) continue;
                Require(!result.ContainsKey(name), "baseline_changed");
                result.Add(name, assembly.ManifestModule.ModuleVersionId.ToString("N"));
            }
            Require(result.ContainsKey(profile.GetType().Assembly.GetName().Name), "baseline_changed");
            return HashEntries(result);
        }

        internal Map Snapshot(bool shaders, string settings, long importStart = long.MaxValue,
            string beforeImport = null, string[] missingMeta = null)
        {
            CheckEdit();
            Require(profile.Stateless, "profile_unavailable");
            var entries = new Dictionary<string, string>
            {
                ["registry"] = Registry, ["settings"] = settings, ["assemblies"] = Assemblies(),
                ["preferences"] = Digest(Json.Write(profile.PlayerPrefsKeys.OrderBy(k => k, StringComparer.Ordinal).ToList()))
            };
            var getters = new HashSet<string>(scenes.SelectMany(s => s.Reads.Values)
                .Select(read => read.Owner.Assembly.GetName().Name));
            var hook = profile.GetType().Assembly.GetName().Name;
            var sources = new Dictionary<string, string>();
            var hookSources = new Dictionary<string, string>();
            var getterSources = new Dictionary<string, string>();
            foreach (var assembly in CompilationPipeline.GetAssemblies(AssembliesType.Editor))
            {
                bool adapter = assembly.name == hook || getters.Contains(assembly.name);
                if (!adapter && !ProjectAssembly(assembly))
                    continue;
                var definition = CompilationPipeline.GetAssemblyDefinitionFilePathFromAssemblyName(assembly.name);
                foreach (string source in assembly.sourceFiles.Append(definition))
                {
                    if (string.IsNullOrEmpty(source)) continue;
                    var name = source.Replace('\\', '/');
                    string path = Physical(name);
                    string hash = FileDigest(path);
                    sources[name] = hash;
                    if (assembly.name == hook) hookSources[name] = hash;
                    if (getters.Contains(assembly.name)) getterSources[name] = hash;
                }
            }
            Require(hookSources.Count > 0 && getterSources.Count > 0, "baseline_changed");
            entries["mutable"] = MutableAssets();
            var generated = new HashSet<string>(missingMeta ?? Array.Empty<string>(), StringComparer.Ordinal);
            CollectDependencies(entries, shaders, importStart, generated);
            var inputs = CompileInputs(out _);
            entries["inputs"] = HashEntries(inputs);
            if (shaders)
            {
                // Unity creates metadata for new scripts during import. All existing metadata must match.
                foreach (string name in generated) inputs.Remove(name);
                Require(HashEntries(inputs) == beforeImport, "refresh_failed");
            }
            entries["sources"] = HashEntries(sources);
            return new Map
            {
                ["project"] = PlayerSettings.productGUID.ToString(), ["engineVersion"] = Application.unityVersion,
                ["pluginVersion"] = PlaytestClient.PluginVersion, ["baselineHash"] = HashEntries(entries),
                ["hookHash"] = HashEntries(hookSources), ["getterHash"] = HashEntries(getterSources),
                ["sourceHashes"] = sources.ToDictionary(p => p.Key, p => (object)p.Value),
                ["scenes"] = scenes.Select(s => s.Describe()).ToList()
            };
        }

        internal string Persistence(string trial, string expectedStore)
        {
            Require(profile.Stateless, "profile_unavailable");
            Require(!string.IsNullOrWhiteSpace(Application.persistentDataPath), "profile_unavailable");
            var original = Path.GetFullPath(Application.persistentDataPath).TrimEnd('\\', '/');
            var given = profile.SaveRoot(trial);
            Require(!string.IsNullOrWhiteSpace(given) && given.Length > 3 && given[1] == ':' &&
                (given[2] == '\\' || given[2] == '/') && Path.IsPathRooted(given), "profile_unavailable");
            var save = Path.GetFullPath(given).TrimEnd('\\', '/');
            Require(!save.Contains("~") && !original.Contains("~") &&
                !save.StartsWith(@"\\", StringComparison.Ordinal) && !original.StartsWith(@"\\", StringComparison.Ordinal) &&
                !(original + "\\").StartsWith(save + "\\", StringComparison.OrdinalIgnoreCase) &&
                !(save + "\\").StartsWith(original + "\\", StringComparison.OrdinalIgnoreCase), "profile_unavailable");
            CheckPath(original);
            CheckPath(save);
            Require(!File.Exists(save) && (!Directory.Exists(save) || !Directory.EnumerateFileSystemEntries(save).Any()), "persistence_error");
            Require(DefaultStore() == expectedStore, "persistence_error");
            var values = new Dictionary<string, string> { ["dedicated"] = save };
            Tree(values, save);
            return HashEntries(values);
        }

        internal static string DefaultStore()
        {
            Require(!string.IsNullOrWhiteSpace(Application.persistentDataPath), "profile_unavailable");
            var original = Path.GetFullPath(Application.persistentDataPath).TrimEnd('\\', '/');
            CheckPath(original);
            var values = new Dictionary<string, string> { ["default"] = original };
            Tree(values, original, AnalyticsFolder(original));
            var key = @"Software\Unity\UnityEditor\" + Application.companyName + "\\" + Application.productName;
            using (var prefs = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default))
            using (var prefsRoot = prefs.OpenSubKey(key))
                if (prefsRoot != null) Preferences(values, prefsRoot);
            return HashEntries(values);
        }

        static string AnalyticsFolder(string root)
        {
            // The on-disk product GUID uses Unity's serialization order, unlike the public System.Guid.
            const string prefix = "productGUID: ";
            var line = File.ReadLines("ProjectSettings/ProjectSettings.asset").Select(x => x.Trim())
                .SingleOrDefault(x => x.StartsWith(prefix, StringComparison.Ordinal));
            if (line == null || !Guid.TryParseExact(line.Substring(prefix.Length), "N", out var guid)) return null;
            return Path.Combine(root, "Unity", "local." + guid.ToString("N"), "Editor", "Analytics");
        }

        internal static bool EditorAnalyticsEntry(string path, string analytics, bool directory)
        {
            if (analytics == null) return false;
            if (!directory) return path == Path.Combine(analytics, "values");
            return path == analytics || path == Path.Combine(analytics, "ArchivedEvents") ||
                path == Path.GetDirectoryName(analytics) || path == Path.GetDirectoryName(Path.GetDirectoryName(analytics)) ||
                path == Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(analytics)));
        }

        static void Tree(IDictionary<string, string> values, string folder, string analytics = null)
        {
            if (!Directory.Exists(folder)) return;
            if (!EditorAnalyticsEntry(folder, analytics, true)) values["dir:" + folder] = "";
            foreach (var path in Directory.EnumerateFileSystemEntries(folder))
            {
                var attr = File.GetAttributes(path);
                Require((attr & FileAttributes.ReparsePoint) == 0, "persistence_error");
                if ((attr & FileAttributes.Directory) != 0) Tree(values, path, analytics);
                else if (!EditorAnalyticsEntry(path, analytics, false)) values["save:" + path] = FileDigest(path);
            }
        }

        // Unity updates these exact session counters and identifiers even in an empty scene.
        internal static bool EditorSessionValue(string name, RegistryValueKind kind) =>
            kind == RegistryValueKind.Binary && (name == "unity_connect.mega_session_id_h1802243016" ||
                name == "unity_connect.session_id_h4145606137" || name == "unity_connect.installation_id_h932087899" ||
                name == "unity.player_session_count_h922449978" ||
                name == "unity.player_sessionid_h1351336811");

        static void Preferences(IDictionary<string, string> values, RegistryKey parent, bool root = true)
        {
            if (!root) values["key:" + parent.Name] = "";
            foreach (string name in parent.GetValueNames())
            {
                var kind = parent.GetValueKind(name);
                if (root && EditorSessionValue(name, kind)) continue;
                var value = parent.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                var text = value is byte[] bytes ? Hex(bytes) : value is string[] items ? Json.Write(items.ToList()) : value?.ToString();
                Require(text != null, "persistence_error");
                values["pref:" + parent.Name + "\\" + name] = kind + ":" + Digest(text);
            }
            foreach (string name in parent.GetSubKeyNames())
                using (var sub = parent.OpenSubKey(name))
                {
                    Require(sub != null, "persistence_error");
                    Preferences(values, sub, false);
                }
        }
    }
}
