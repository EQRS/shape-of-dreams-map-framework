using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine;
using UnityEngine.SceneManagement;

// W10 MapFramework (M1-A): release runtime layer extracted from M0Probe.
// No ConsoleCommand attributes, no diagnostics/probe commands. Only the runtime fixes needed for a
// self-made Room scene to run: room detection (Room.isActive or manifest), UiFix, camera dedupe +
// follow setup, Rift interactable fallback, and re-run after reload/Continue.
public class MapFrameworkPlugin : ModBehaviour
{
    private const string Tag = "[MapFw]";
    private static readonly Type BrainType = Type.GetType("Cinemachine.CinemachineBrain, Cinemachine");
    private static readonly Type UrpCamDataType = Type.GetType("UnityEngine.Rendering.Universal.UniversalAdditionalCameraData, Unity.RenderPipelines.Universal.Runtime");

    private bool _enabled;
    private string _lastRoomScene;
    private float _nextPollAt;
    private float _nextReapplyAt;
    private bool _running;
    private bool _inRoom;
    private int _applyCount;
    private float _roomActiveSince;
    private bool _sawRoomInactive;

    // M1-B (t23): map packages scanned from maps/<mapId>/manifest.json (Q2-A layout).
    private class MapPackage
    {
        public string mapId;
        public string displayName;
        public string scenePath;
        public string sceneName;
        public string bundleFile;
        public string bundleSha256;
        public string mapSetHash;
        public string attachMode;
        public int nodeIndex = -1;
        public string attachSceneName;
        public string attachRoomType;
        public string attachScenePrefix;
        public string applyTo;
        public bool autoTravel;
        public bool shrineRoom;   // manifest "shrineRoom": true -> EnsureShrineRewards injects a locked Shrine_Memory (M1-F/F2)
        public bool enabledByDefault = true;  // M1-J (t33): manifest "enabledByDefault" (default true; false => package is only loaded when explicitly enabled)
        public bool requireEnable;            // M1-J (t33): manifest "requireEnable": true is an alias for enabledByDefault=false
        public bool enabled;                  // M1-J (t33): true => in _packages (participates in register/handoff); false => only logged once
        public string dir;
        public string modName;      // M1-I (t32): source mod for a data-only map mod (Mods/<mod>/maps/<mapId>), e.g. "MapTemplateMod"
        public string modId;        // M1-I (t32): about/metadata.json "id" of that mod ("" for the framework's own maps/)
        public bool loaded;
    }
    private readonly List<MapPackage> _packages = new List<MapPackage>();
    private readonly Dictionary<string, string> _seenMapSetHashes = new Dictionary<string, string>();
    private readonly HashSet<string> _autoTraveled = new HashSet<string>();
    private readonly Dictionary<string, string> _nodeWinners = new Dictionary<string, string>();     // "zone:Z#N" -> mapId (M1-E primary pick per node per world)
    private readonly Dictionary<string, string> _visitApplied = new Dictionary<string, string>();    // "zone:Z#N#mapId" -> scenePath (visit-only apply, once per node per world)
    private float _nextRegisterAt;
    private float _nextWarnAt;
    private bool _hashNoticeShown;
    private bool _hashShownOnce;
    private readonly Dictionary<string, int> _deferredNodes = new Dictionary<string, int>();   // M1-F2 (t29): world#mapId -> nodeIndex whose override was skipped because the node was the current node (cur == target); applied once the player leaves it
    // M1-J (t33): example/template packages are not loaded by default. _skippedPackages keeps the scanned-but-disabled ones
    // for the log summary only; _enabledByWhitelist holds the mapIds listed in <maps>/enabled.json (optional whitelist).
    private readonly List<MapPackage> _skippedPackages = new List<MapPackage>();
    private readonly HashSet<string> _enabledByWhitelist = new HashSet<string>(StringComparer.Ordinal);

    private class RoomManifest
    {
        public string[] sceneNames = new string[0];
        public string[] scenePrefixes = new string[0];
        public string[] bundles = new string[0];
        public string[] bundleScenes = new string[0];
    }
    private RoomManifest _manifest = new RoomManifest();

    private void Start()
    {
        if (_enabled) return;
        _enabled = true;
        LoadManifest();
        ScanMapPackages();
        LoadBundles();
        Debug.Log(Tag + " start id=" + (mod == null ? "?" : mod.metadata.id) + " modPath=" + (mod == null ? "?" : mod.path)
            + " prefixes=" + string.Join(",", _manifest.scenePrefixes) + " names=" + string.Join(",", _manifest.sceneNames)
            + " packages=" + _packages.Count
            + " sources=" + string.Join(",", _packages.Select(p => (p.modName ?? "MapFramework") + ":" + p.mapId).ToArray())
            + " skipped=" + _skippedPackages.Count
            + (_skippedPackages.Count > 0 ? " skippedIds=" + string.Join(",", _skippedPackages.Select(p => p.mapId).ToArray()) : ""));
    }

    private void OnDestroy()
    {
        _enabled = false;
        HookWorldGenerated(false);
        Debug.Log(Tag + " destroyed");
    }

    // Immediately re-register when the game regenerates the world (ZoneManager.onWorldGenerated,
    // ZoneManager.cs:126 / 2555) instead of waiting for the next poll tick; the 0.5 s poll in Update
    // remains as the safety net for the very first generation (ZoneManager may not exist yet when
    // Start() runs on the title screen).
    private ZoneManager _hookedZm;
    private void HookWorldGenerated(bool hook)
    {
        var zm = hook ? NetworkedManagerBase<ZoneManager>.instance : _hookedZm;
        if (zm == null) return;
        try
        {
            if (hook)
            {
                if (_hookedZm == zm) return;
                _hookedZm = zm;
                zm.onWorldGenerated += OnWorldGenerated;
                Debug.Log(Tag + " hook onWorldGenerated scene=" + SceneManager.GetActiveScene().name + " nodes=" + (zm.nodes == null ? -1 : zm.nodes.Count));
            }
            else
            {
                zm.onWorldGenerated -= OnWorldGenerated;
                _hookedZm = null;
            }
        }
        catch (Exception e) { Debug.LogWarning(Tag + " hook onWorldGenerated err " + e.Message); }
    }
    private void OnWorldGenerated()
    {
        try
        {
            Debug.Log(Tag + " onWorldGenerated -> register now scene=" + SceneManager.GetActiveScene().name);
            // A new world (zone change / new loop) resets the per-node ownership bookkeeping; the new nodes" room names
            // are re-resolved by FindCandidates (so roomType/sceneName attach follows the new zone, e.g. Forest -> LavaLand).
            _nodeWinners.Clear(); _visitApplied.Clear();
            RegisterMaps();
        }
        catch (Exception e) { Debug.LogWarning(Tag + " onWorldGenerated err " + e.Message); }
    }

    private void LoadManifest()
    {
        try
        {
            var mp = Path.Combine(mod.path, "about", "rooms.json");
            if (File.Exists(mp))
            {
                var json = File.ReadAllText(mp);
                var m = ParseManifest(json);
                if (m != null)
                {
                    _manifest = m;
                    Debug.Log(Tag + " manifest loaded " + mp + " prefixes=" + m.scenePrefixes.Length + " names=" + m.sceneNames.Length);
                    return;
                }
            }
            Debug.LogWarning(Tag + " manifest missing/invalid at " + mp + " -> using Room.isActive-only detection");
        }
        catch (Exception e) { Debug.LogWarning(Tag + " manifest err " + e.Message); }
    }

    // minimal manifest reader (JsonUtility is in UnityEngine.JSONSerializeModule which this mod does not reference):
    // extracts string arrays "sceneNames", "scenePrefixes", "bundles", "bundleScenes".
    private static RoomManifest ParseManifest(string json)
    {
        var m = new RoomManifest();
        m.sceneNames = ReadArray(json, "sceneNames");
        m.scenePrefixes = ReadArray(json, "scenePrefixes");
        m.bundles = ReadArray(json, "bundles");
        m.bundleScenes = ReadArray(json, "bundleScenes");
        return m;
    }
    private static string[] ReadArray(string json, string key)
    {
        int k = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
        if (k < 0) return new string[0];
        int lb = json.IndexOf('[', k);
        int rb = lb < 0 ? -1 : json.IndexOf(']', lb);
        if (lb < 0 || rb < 0) return new string[0];
        var body = json.Substring(lb + 1, rb - lb - 1);
        var list = new List<string>();
        int i = 0;
        while (i < body.Length)
        {
            int q1 = body.IndexOf('"', i);
            if (q1 < 0) break;
            int q2 = body.IndexOf('"', q1 + 1);
            if (q2 < 0) break;
            list.Add(body.Substring(q1 + 1, q2 - q1 - 1));
            i = q2 + 1;
        }
        return list.ToArray();
    }

    // ---- M1-B map packages (maps/<mapId>/manifest.json + bundle) ----
    // Manifest fields (see docs/开发_W10_地图包_manifest规范_v0.1.md):
    //   schemaVersion, mapId, displayName, scenePath, bundle, attach{mode,nodeIndex}, autoTravel, mapSetHash, bundleSha256
    // M1-I (t32): a map author can publish a DATA-ONLY mod — Mods/<AuthorMod>/{about/metadata.json, maps/<mapId>/{manifest.json, *.bundle}} —
    // without writing any DLL. DewMod.AddMod (DewMod.cs AddMod) only needs about/metadata.json with id/name/author (assemblies may be []),
    // and mods whose metadata has no assemblies never get a ModBehaviour (DewMod.Load -> assemblyPaths empty), so they are inert until
    // MapFramework picks their maps/ up. We scan every local mod directory under the Mods roots DewMod reads
    // (DewMod.GetAllLocalModDirectories: "../Mods" and "Mods" relative to the game's working dir) plus DewMod.allMods (local + Steam
    // workshop folders), after the framework's own maps/ (or instead of it when the framework has no maps/ of its own). Duplicates by
    // mapId are rejected (first scan wins) and reported once via LogOnce.
    private void ScanMapPackages()
    {
        try
        {
            var mapsDir = Path.Combine(mod.path, "maps");
            bool haveOwn = Directory.Exists(mapsDir);
            // M1-J (t33): optional whitelist <maps>/enabled.json ({"enabled":["mapId",...]}) — enables a package that declares
            // "enabledByDefault": false without moving/copying it. Read before scanning so the gate can see it.
            _enabledByWhitelist.Clear();
            if (haveOwn) LoadEnabledWhitelist(Path.Combine(mapsDir, "enabled.json"));
            if (haveOwn) ScanMapPackagesIn(mapsDir, null, null, false);
            else Debug.LogWarning(Tag + " maps dir missing " + mapsDir + " (will still scan other mods for maps/)");
            ScanOtherModMaps();
            // M1-J (t33): maps_examples/ (or samples/) is never scanned; only counted for a single info line.
            try
            {
                var ex = Path.Combine(mod.path, "maps_examples");
                if (!Directory.Exists(ex)) ex = Path.Combine(mod.path, "samples");
                if (Directory.Exists(ex))
                {
                    int nEx = Directory.GetDirectories(ex).Count(d => File.Exists(Path.Combine(d, "manifest.json")));
                    if (nEx > 0) Debug.Log(Tag + " maps_examples: " + nEx + " example package(s) NOT scanned (copy one into maps/<mapId>/ or list its mapId in maps/enabled.json to enable) dir=" + ex);
                }
            }
            catch { }
            CheckMapSetHashChanges();
        }
        catch (Exception e) { Debug.LogWarning(Tag + " ScanMapPackages err " + e.Message); }
    }

    // M1-J (t33): <maps>/enabled.json = {"enabled":["mapId", ...]}; tolerated: a bare array, or a {"mapIds":[...]} key.
    private void LoadEnabledWhitelist(string file)
    {
        try
        {
            if (!File.Exists(file)) return;
            var json = File.ReadAllText(file);
            int k = json.IndexOf("\"enabled\"", StringComparison.Ordinal);
            if (k < 0) k = json.IndexOf("\"mapIds\"", StringComparison.Ordinal);
            if (k < 0) return;
            int lb = json.IndexOf('[', k), rb = json.IndexOf(']', k);
            if (lb < 0 || rb < lb) return;
            var body = json.Substring(lb + 1, rb - lb - 1);
            foreach (var part in body.Split(','))
            {
                var id = part.Trim().Trim('"').Trim();
                if (!string.IsNullOrEmpty(id)) _enabledByWhitelist.Add(id);
            }
            if (_enabledByWhitelist.Count > 0) Debug.Log(Tag + " enabled.json: " + _enabledByWhitelist.Count + " mapId(s) whitelisted (" + string.Join(",", _enabledByWhitelist.ToArray()) + ") file=" + file);
        }
        catch (Exception e) { Debug.LogWarning(Tag + " enabled.json err " + file + " " + e.Message); }
    }

    // M1-J (t33): is this package allowed to load? enabledByDefault:false (or requireEnable:true) => only when whitelisted.
    private bool PackageEnabled(MapPackage p)
    {
        if (p == null) return false;
        if (!p.requireEnable && p.enabledByDefault) return true;
        return _enabledByWhitelist.Contains(p.mapId);
    }

    private static readonly HashSet<string> _scannedModPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    private static string ModsRoot()
    {
        // DewMod scans "../Mods" and "Mods" relative to the game's working directory (DewMod.GetAllLocalModDirectories).
        try
        {
            var cwd = Directory.GetCurrentDirectory();
            foreach (var cand in new[] { Path.Combine(cwd, "Mods"), Path.GetFullPath(Path.Combine(cwd, "..", "Mods")) })
                if (Directory.Exists(cand)) return cand;
        }
        catch { }
        return null;
    }

    private void ScanOtherModMaps()
    {
        _scannedModPaths.Clear();
        if (mod != null && !string.IsNullOrEmpty(mod.path)) _scannedModPaths.Add(Path.GetFullPath(mod.path));
        var roots = new List<string>();
        try { var r0 = ModsRoot(); if (r0 != null) roots.Add(r0); } catch { }
        try
        {
            var all = DewMod.allMods;
            if (all != null)
                foreach (var m in all)
                    if (m != null && !string.IsNullOrEmpty(m.path)) roots.Add(m.path);
        }
        catch (Exception e) { Debug.LogWarning(Tag + " ScanOtherModMaps DewMod.allMods err " + e.Message); }
        int seen = 0;
        foreach (var root in roots)
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                // root may be the Mods directory itself (local) or a mod folder (Steam workshop item installed outside Mods)
                string cand = Path.Combine(root, "maps");
                if (Directory.Exists(cand) && File.Exists(Path.Combine(root, "about", "metadata.json")))
                {
                    if (_scannedModPaths.Add(Path.GetFullPath(root))) { ScanModMaps(root); seen++; }
                    continue;
                }
                foreach (var d in Directory.GetDirectories(root))
                {
                    var maps = Path.Combine(d, "maps");
                    if (!Directory.Exists(maps)) continue;
                    if (!File.Exists(Path.Combine(d, "about", "metadata.json"))) continue; // must be a real mod (DewMod.AddMod needs it)
                    if (!_scannedModPaths.Add(Path.GetFullPath(d))) continue;
                    ScanModMaps(d);
                    seen++;
                }
            }
            catch (Exception e) { Debug.LogWarning(Tag + " ScanOtherModMaps err " + root + " " + e.Message); }
        }
        if (seen > 0) Debug.Log(Tag + " ScanOtherModMaps: scanned " + seen + " mod(s) with maps/");
    }

    private void ScanModMaps(string modDir)
    {
        try
        {
            string modName = Path.GetFileName(modDir.TrimEnd('\\', '/'));
            string modId = "";
            var meta = Path.Combine(modDir, "about", "metadata.json");
            if (File.Exists(meta))
            {
                try
                {
                    var mj = File.ReadAllText(meta);
                    var nm = ReadString(mj, "name"); if (!string.IsNullOrEmpty(nm)) modName = nm;
                    modId = ReadString(mj, "id") ?? "";
                }
                catch { }
            }
            var maps = Path.Combine(modDir, "maps");
            if (!Directory.Exists(maps)) return;
            ScanMapPackagesIn(maps, modName, modId, true);
        }
        catch (Exception e) { Debug.LogWarning(Tag + " ScanModMaps err " + modDir + " " + e.Message); }
    }

    // dir = <mod>/maps/<mapId>; the mod root is two levels up (parent of maps/). Returns the mod folder name when it
    // has about/metadata.json (or the parent folder name otherwise) — used only for log lines, never for loading.
    private static string modIdOfDir(string dir)
    {
        try
        {
            var maps = Directory.GetParent(dir);
            var root = maps == null ? null : maps.Parent;
            if (root == null) return Path.GetFileName(dir);
            var meta = Path.Combine(root.FullName, "about", "metadata.json");
            if (File.Exists(meta))
            {
                var id = ReadString(File.ReadAllText(meta), "id");
                if (!string.IsNullOrEmpty(id)) return id;
            }
            return root.Name;
        }
        catch { return "?"; }
    }

    private void ScanMapPackagesIn(string mapsDir, string modName, string modId, bool foreign)
    {
        try
        {
            foreach (var dir in Directory.GetDirectories(mapsDir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                var mp = Path.Combine(dir, "manifest.json");
                if (!File.Exists(mp)) continue;
                try
                {
                    var json = File.ReadAllText(mp);
                    var p = new MapPackage();
                    p.dir = dir;
                    p.modName = modName;
                    p.modId = modId;
                    p.mapId = ReadString(json, "mapId");
                    p.displayName = ReadString(json, "displayName");
                    p.scenePath = ReadString(json, "scenePath");
                    p.sceneName = ReadString(json, "sceneName");
                    p.bundleFile = ReadString(json, "bundle");
                    p.bundleSha256 = ReadString(json, "bundleSha256");
                    p.mapSetHash = ReadString(json, "mapSetHash");
                    p.attachMode = ReadString(json, "attachMode");
                    if (string.IsNullOrEmpty(p.attachMode)) p.attachMode = ReadNestedString(json, "attach", "mode");
                    p.nodeIndex = ReadNestedInt(json, "attach", "nodeIndex", -1);
                    p.attachSceneName = ReadNestedString(json, "attach", "sceneName");
                    p.attachRoomType = ReadNestedString(json, "attach", "roomType");
                    p.attachScenePrefix = ReadNestedString(json, "attach", "scenePrefix");
                    p.applyTo = ReadNestedString(json, "attach", "applyTo");
                    p.autoTravel = ReadBool(json, "autoTravel", false);
                    p.shrineRoom = ReadBool(json, "shrineRoom", false);
                    p.enabledByDefault = ReadBool(json, "enabledByDefault", true);
                    p.requireEnable = ReadBool(json, "requireEnable", false);
                    if (string.IsNullOrEmpty(p.mapId) || string.IsNullOrEmpty(p.scenePath) || string.IsNullOrEmpty(p.bundleFile))
                    {
                        Debug.LogWarning(Tag + " manifest incomplete, skipped: " + mp + " (need mapId/scenePath/bundle)");
                        continue;
                    }
                    if (string.IsNullOrEmpty(p.displayName)) p.displayName = p.mapId;
                    if (string.IsNullOrEmpty(p.sceneName)) p.sceneName = Path.GetFileNameWithoutExtension(p.scenePath);
                    // M1-E: semantic attach modes (sceneName / roomType / scenePrefix) mean "some node of this kind"
                    // (e.g. the boss node), so several packages may legitimately share the target; they are resolved
                    // in RegisterMaps: exactly one becomes the node's primary ("winner") and the rest only apply
                    // when the player visits the node (attach.applyTo, default "visit"). nodeIndex / nextNode are
                    // fixed targets: only the first package (scan order = sorted directory) owns them.
                    var fixedKey = p.attachMode == "nodeIndex" && p.nodeIndex >= 0 ? "node:" + p.nodeIndex
                        : p.attachMode == "nextNode" ? "nextNode" : null;
                    if (fixedKey == null)
                    {
                        if (!string.IsNullOrEmpty(p.applyTo) && p.applyTo != "visit" && p.applyTo != "never" && p.applyTo != "primary")
                            Debug.LogWarning(Tag + " manifest mapId=" + p.mapId + " unknown attach.applyTo=" + p.applyTo + " -> treated as visit");
                        if (string.IsNullOrEmpty(p.applyTo) || p.applyTo == "primary") p.applyTo = "visit";
                    }
                    else
                    {
                        if (!string.IsNullOrEmpty(p.applyTo) && p.applyTo != "primary")
                        {
                            Debug.LogWarning(Tag + " manifest mapId=" + p.mapId + " attach.applyTo=" + p.applyTo + " ignored for fixed attach.mode=" + p.attachMode + " (only primary applies)");
                        }
                        p.applyTo = "primary";
                    }
                    int schema = ReadInt(json, "schemaVersion", 0);
                    if (schema != 1) Debug.LogWarning(Tag + " manifest schemaVersion=" + schema + " (expected 1) " + mp);
                    // M1-E (t27): static conflict pre-check between packages (same fixed nodeIndex / same semantic target).
                    if (p.attachMode == "nodeIndex" && p.nodeIndex >= 0)
                    {
                        foreach (var q in _packages)
                        {
                            if (q.attachMode == "nodeIndex" && q.nodeIndex == p.nodeIndex)
                            {
                                LogOnce("prefixedConflict#" + p.mapId + "#" + q.mapId + "#" + p.nodeIndex, " attach conflict (fixed): mapId=" + p.mapId + " nodeIndex=" + p.nodeIndex + " also used by mapId=" + q.mapId + " -> only mapId=" + q.mapId + " will be registered (scan order)");
                                break;
                            }
                        }
                    }
                    // M1-J (t33): example/template packages declare "enabledByDefault": false (or "requireEnable": true) and are
                    // NOT loaded unless the player/author enables them: either list the mapId in <maps>/enabled.json, or move
                    // the package directory into maps/<mapId>/. Disabled packages do not take part in duplicate checks,
                    // bundle loading, register/handoff or mapSetHash tracking; one info line is printed (LogOnce).
                    p.enabled = PackageEnabled(p);
                    if (!p.enabled)
                    {
                        _skippedPackages.Add(p);
                        LogOnce("disabled#" + p.mapId + "#" + p.dir, " package mapId=" + p.mapId + " (" + (p.displayName ?? "") + ") dir=" + p.dir + " mod=" + (p.modName ?? "MapFramework") + " skipped (not enabled: manifest enabledByDefault=false; enable by copying the package dir into maps/<mapId>/ or adding its mapId to maps/enabled.json)");
                        continue;
                    }
                    // M1-I (t32): mapId is the package identity; a second package with the same mapId (same mod copied twice,
                    // or another mod shipping the same map) is rejected here — first scan wins — and reported once.
                    var dup = _packages.FirstOrDefault(q => string.Equals(q.mapId, p.mapId, StringComparison.Ordinal));
                    if (dup != null)
                    {
                        LogOnce("dupMapId#" + p.mapId + "#" + p.dir + "#" + dup.dir, " duplicate mapId=" + p.mapId + " in " + mp + " (mod=" + (p.modName ?? "MapFramework") + " modDir=" + (modIdOfDir(dir)) + ") -> SKIPPED, already provided by " + dup.dir + " (mod=" + (dup.modName ?? "MapFramework") + ")");
                        continue;
                    }
                    _packages.Add(p);
                    Debug.Log(Tag + " package mapId=" + p.mapId + " displayName=" + p.displayName + " scenePath=" + p.scenePath + " attach=" + p.attachMode + " nodeIndex=" + p.nodeIndex + " attachSceneName=" + (p.attachSceneName ?? "") + " roomType=" + (p.attachRoomType ?? "") + " scenePrefix=" + (p.attachScenePrefix ?? "") + " applyTo=" + p.applyTo + " autoTravel=" + p.autoTravel + " shrineRoom=" + p.shrineRoom + " mapSetHash=" + p.mapSetHash + " mod=" + (p.modName ?? "MapFramework") + " modId=" + (p.modId ?? "") + " dir=" + p.dir);
                }
                catch (Exception e) { Debug.LogWarning(Tag + " manifest err " + mp + " " + e.Message); }
            }
        }
        catch (Exception e) { Debug.LogWarning(Tag + " ScanMapPackagesIn err " + mapsDir + " " + e.Message); }
    }

    // mapSetHash change notice: persist last-seen hash per mapId under persistentDataPath/MapFramework/mapseen.json
    // so a changed map bundle (sceneId/guid may have shifted) produces a visible warning + center message.
    private void CheckMapSetHashChanges()
    {
        try
        {
            var dir = Path.Combine(Application.persistentDataPath, "MapFramework");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "mapseen.json");
            if (File.Exists(file))
            {
                var old = File.ReadAllText(file);
                foreach (var p in _packages)
                {
                    var prev = ReadString(old, p.mapId);
                    if (!string.IsNullOrEmpty(prev) && !string.IsNullOrEmpty(p.mapSetHash) && prev != p.mapSetHash)
                    {
                        Debug.LogWarning(Tag + " mapSetHash CHANGED mapId=" + p.mapId + " old=" + prev + " new=" + p.mapSetHash + " -> existing saves may reference old sceneIds/guids (room scene objects may be missing)");
                        _hashNoticeShown = true;
                    }
                    else if (!string.IsNullOrEmpty(prev)) { _seenMapSetHashes[p.mapId] = prev; }
                }
            }
            var sb = new System.Text.StringBuilder();
            sb.Append("{\n");
            bool first = true;
            foreach (var p in _packages)
            {
                if (!first) sb.Append(",\n");
                first = false;
                sb.Append("  \"").Append(p.mapId).Append("\": \"").Append(p.mapSetHash ?? "").Append("\"");
            }
            sb.Append("\n}\n");
            File.WriteAllText(file, sb.ToString());
        }
        catch (Exception e) { Debug.LogWarning(Tag + " hash notice err " + e.Message); }
    }

    // Preload all package bundles (plus legacy flat maps/*.bundle fallback) so
    // SceneManager.LoadScene("Assets/.../X.unity") resolves after Continue/reload.
    //
    // M1-D (t26) root cause of "bundle load null": DewMod.OnInit (DewMod.cs:392-426) runs a delayed
    // ReloadFromActiveMods (DewMod.cs:475-530): UnloadAll() -> Load(id) -> gameObject.AddComponent(item)
    // (DewMod.cs:552-627), so a SECOND MapFrameworkPlugin instance is created on the title screen / game
    // enter while the FIRST instance's AssetBundle is still loaded. AssetBundle.LoadFromFile() on the
    // same physical file then returns null ("... can't be loaded because another AssetBundle with the same
    // files is already loaded") and the second instance had p.loaded=false, which also made RegisterMaps
    // skip every package. Fix: reuse an already loaded AssetBundle (path cache + GetAllLoadedAssetBundles scan
    // by scenePath) and only call LoadFromFile when it is really not loaded yet.
    private static readonly List<AssetBundle> _bundles = new List<AssetBundle>();
    private static readonly Dictionary<string, AssetBundle> _bundleByPath = new Dictionary<string, AssetBundle>(StringComparer.OrdinalIgnoreCase);

    private static AssetBundle FindLoadedBundle(string scenePath)
    {
        if (string.IsNullOrEmpty(scenePath)) return null;
        foreach (var b in AssetBundle.GetAllLoadedAssetBundles())
        {
            if (b == null) continue;
            try { if (b.GetAllScenePaths().Contains(scenePath)) return b; } catch { }
        }
        return null;
    }

    private AssetBundle AcquireBundle(string fullPath, string scenePath, out string how)
    {
        how = "loaded";
        AssetBundle b;
        if (_bundleByPath.TryGetValue(fullPath, out b) && b != null)
        {
            foreach (var existing in _bundles) { if (!existing) { _bundles.Remove(existing); break; } }
            _bundles.Add(b);
            how = "reused(cache)";
            return b;
        }
        b = FindLoadedBundle(scenePath);
        if (b != null)
        {
            _bundleByPath[fullPath] = b;
            _bundles.RemoveAll(x => x == null);
            _bundles.Add(b);
            how = "reused(GetAllLoadedAssetBundles)";
            return b;
        }
        b = AssetBundle.LoadFromFile(fullPath);
        if (b != null) { _bundleByPath[fullPath] = b; _bundles.Add(b); }
        return b;
    }

    private void LoadBundles()
    {
        foreach (var p in _packages)
        {
            try
            {
                var bp = Path.GetFullPath(Path.Combine(p.dir, p.bundleFile));
                if (!File.Exists(bp)) { Debug.LogWarning(Tag + " bundle missing " + bp); continue; }
                string how;
                var b = AcquireBundle(bp, p.scenePath, out how);
                if (b == null) { Debug.LogWarning(Tag + " bundle load null " + bp + " (not loaded before, LoadFromFile returned null)"); continue; }
                var paths = b.GetAllScenePaths();
                if (!paths.Contains(p.scenePath))
                {
                    Debug.LogWarning(Tag + " bundle scenePath mismatch manifest=" + p.scenePath + " bundle=" + string.Join(",", paths) + " -> skipped");
                    continue;
                }
                p.loaded = true;
                Debug.Log(Tag + " bundle " + how + " mapId=" + p.mapId + " file=" + p.bundleFile + " name=" + b.name + " scenes=" + string.Join(",", paths) + " mod=" + (p.modName ?? "MapFramework") + " path=" + bp);
            }
            catch (Exception e) { Debug.LogWarning(Tag + " bundle load err " + p.mapId + " " + e.Message); }
        }
        if (_packages.Count == 0)
        {
            var rel = (_manifest.bundles != null && _manifest.bundles.Length > 0) ? _manifest.bundles : new[] { "maps/room_room", "maps/room_min" };
            foreach (var r in rel)
            {
                try
                {
                    var pth = Path.GetFullPath(Path.Combine(mod.path, r));
                    if (!File.Exists(pth)) { Debug.LogWarning(Tag + " legacy bundle missing " + pth); continue; }
                    string how;
                    var b = AcquireBundle(pth, null, out how);
                    if (b == null) continue;
                    Debug.Log(Tag + " legacy bundle " + how + " " + r + " scenes=" + string.Join(",", b.GetAllScenePaths()));
                }
                catch (Exception e) { Debug.LogWarning(Tag + " legacy bundle load err " + r + " " + e.Message); }
            }
        }
    }

    private void TryShowHashChangedNotice()
    {
        try
        {
            var ui = ManagerBase<InGameUIManager>.instance;
            if (ui == null) return;
            string ids = string.Join(",", _packages.Where(p => !string.IsNullOrEmpty(p.mapSetHash)).Select(p => p.mapId));
            ui.ShowCenterMessageRaw(CenterMessageType.General, "[MapFramework] 地图包已变化 (mapSetHash): " + ids + " — 旧存档可能不兼容");
            Debug.Log(Tag + " hash notice shown ids=" + ids);
        }
        catch (Exception e) { Debug.LogWarning(Tag + " hash notice ui err " + e.Message); }
    }

    // ---- node registration (Q2-A / M1-D): maps/*/manifest.json attach.mode ----
    // nodeIndex: bind to nodes[nodeIndex]; nextNode: bind to the first adjacent node of the current node;
    // sceneName: bind to the first node whose original room name (WorldNodeData.room, e.g. Room_Forest_Boss_0 /
    //            Room_Forest_Start_0) equals attach.sceneName — stable across world generation seeds where the
    //            numeric index of the boss/start node changes; manual: no auto binding.
    // roomOverride is written through ZoneManager.SetRoomOverride (ZoneManager.cs:3280) so the value lives in
    // nodes (SaveVar, ZoneManager.cs:136-137) and survives save/load; LoadNode picks it at ZoneManager.cs:1426
    // (string.IsNullOrEmpty(nodes[s.to].roomOverride) ? nodes[s.to].room : nodes[s.to].roomOverride).
    //
    // Why register used to never run (t26): (1) the second plugin instance (DewMod reload, see LoadBundles note)
    // failed LoadFromFile -> p.loaded=false, RegisterMaps skipped every package; (2) RegisterMaps returned
    // silently while the title screen was showing (zm == null / nodes empty / NetworkServer.active == false),
    // so the 1 s poll produced no log line at all. Now: register is attempted only when ZoneManager exists
    // with nodes and the server is active, and the blocked state is logged once per reason transition.
    private string _registerBlockedKey;
    private float _nextSeenRoomsAt;

    private string RegisterBlocked(out ZoneManager zm)
    {
        zm = NetworkedManagerBase<ZoneManager>.instance;
        if (zm == null) return "zm=null";
        if (zm.nodes == null) return "nodes=null";
        if (zm.nodes.Count == 0)
        {
            if (Time.unscaledTime < _nextSeenRoomsAt) return "nodes=0";
            _nextSeenRoomsAt = Time.unscaledTime + 10f;
            return "nodes=0(scene=" + SceneManager.GetActiveScene().name + ")";
        }
        if (!Mirror.NetworkServer.active) return "serverInactive(nodes=" + zm.nodes.Count + ")";
        return null;
    }

    // M1-E (t27): semantic attach modes (sceneName / roomType / scenePrefix) resolve to "the first matching node
    // of the current world"; nodeIndex / nextNode go to a fixed node.
    // ---------------------------------------------------------------------------------------------------------
    // Root cause of the 17:54 map-UI flicker (Player.log 595 lines, 17:54 run):
    //   two packages both had attach.mode=sceneName sceneName=Room_Forest_Boss_0 -> both resolved to nodes[19]
    //   and the old loop had NO conflict guard: room_min_01 wrote Room_Min_01, then room_min_room wrote
    //   Room_Min_Room, then 0.5 s later room_min_01 wrote back ... 92 register lines (46 + 46). Every write is a
    //   SyncList operation on ZoneManager.nodes (ZoneManager.cs:136-137, SetRoomOverride ZoneManager.cs:3280-3300),
    //   which re-syncs the whole node list to clients and makes the world map UI redraw/flicker.
    // Fix:
    //   1) idempotent: only SetRoomOverride when nodes[target].roomOverride != scenePath (unchanged nodes never
    //      produce a SyncList write, so no log line is repeated either);
    //   2) conflict: one node has exactly one primary owner (the package that wrote the override first, or the
    //      package already owning a selection in manifest order for the unattended states); the other packages
    //      are visit-only: they apply when the player actually travels to that node (attach.applyTo=visit, the
    //      default), never while standing in another room, so the map UI stays stable;
    //   3) fixed targets: nodeIndex / nextNode only allow the first package (scan order = sorted directory);
    //      the second one logs "attach conflict ... will NOT be registered" once;
    //   4) sceneName can be combined with attach.roomType ("boss" | "start") and/or attach.scenePrefix
    //      (e.g. "Room_LavaLand_"); when exact sceneName is not in this world's nodes (each zone has its own
    //      room pool: Zone.bossRooms/startRooms, Zone.cs:11-13, ZoneManager.cs:2379/2413) the resolver falls back
    //      to roomType-based structural match: roomType=boss -> the single node with type ExitBoss (the node
    //      carrying the room named *Boss*), roomType=start -> the Start node; a candidate whose room does not
    //      match attach.sceneName's detected pool (prefix before "Boss"/"Start") is rejected with "pool mismatch".
    private string WorldKey(ZoneManager zm)
    {
        string z = "?";
        try { if (zm.currentZone != null) z = zm.currentZone.name; } catch { }
        return z + "g" + zm.nodes.Count;
    }

    private static bool RoomNameHasType(string room, string roomType)
    {
        if (string.IsNullOrEmpty(room) || string.IsNullOrEmpty(roomType)) return false;
        if (roomType == "boss") return room.IndexOf("Boss", StringComparison.OrdinalIgnoreCase) >= 0;
        if (roomType == "start") return room.IndexOf("Start", StringComparison.OrdinalIgnoreCase) >= 0;
        return room.IndexOf(roomType, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    // Prefix of an example room name up to its type word ("Room_Forest_Boss_0" -> "Room_Forest_").
    private static string TypePrefixOf(string room, string roomType)
    {
        if (string.IsNullOrEmpty(room)) return null;
        var word = roomType == "boss" ? "Boss" : roomType == "start" ? "Start" : roomType;
        var k = room.IndexOf(word, StringComparison.OrdinalIgnoreCase);
        return k > 0 ? room.Substring(0, k) : null;
    }

    private void LogNodesList(ZoneManager zm)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < zm.nodes.Count && i < 48; i++)
            sb.Append(i).Append(':').Append(zm.nodes[i].room ?? "?").Append(zm.nodes[i].type == WorldNodeType.Start ? "(start)" : (zm.nodes[i].type == WorldNodeType.ExitBoss ? "(boss)" : "")).Append(' ');
        Debug.Log(Tag + " register nodes list: " + sb);
    }

    // Candidate nodes for a package, in preference order (fixed targets have at most one candidate).
    private List<int> FindCandidates(ZoneManager zm, MapPackage p, int cur, out string how)
    {
        how = p.attachMode;
        var list = new List<int>();
        if (p.attachMode == "manual") return list;
        if (p.attachMode == "nodeIndex")
        {
            // M1-F2 (t29): do NOT skip cur here. The caller (RegisterMaps) skips cur itself, but the deferred-apply
            // path needs FindCandidates to still return the node the player just left (cur has moved on by then),
            // and a nodeIndex package that targets node 0 (the start room) must be able to match while cur == 0.
            if (p.nodeIndex >= 0 && p.nodeIndex < zm.nodes.Count) list.Add(p.nodeIndex);
            return list;
        }
        if (p.attachMode == "nextNode")
        {
            for (int i = 0; i < zm.nodes.Count; i++)
            {
                if (i == cur) continue;
                if (zm.GetNodeDistance(cur, i) == 1) list.Add(i);
            }
            return list;
        }
        // semantic modes: sceneName (optionally + roomType / scenePrefix), roomType (alias of attach.sceneName), scenePrefix
        var wantScene = p.attachMode == "sceneName" ? p.attachSceneName : null;
        var wantType = !string.IsNullOrEmpty(p.attachRoomType) ? p.attachRoomType : (p.attachMode == "roomType" ? p.attachSceneName : null);
        var wantPrefix = !string.IsNullOrEmpty(p.attachScenePrefix) ? p.attachScenePrefix : (p.attachMode == "scenePrefix" ? p.attachSceneName : null);
        if (string.IsNullOrEmpty(wantScene) && string.IsNullOrEmpty(wantType) && string.IsNullOrEmpty(wantPrefix)) return list;
        if (!string.IsNullOrEmpty(wantScene))
        {
            int found = -1;
            for (int i = 0; i < zm.nodes.Count; i++)
            {
                if (i == cur) continue;
                if (!string.Equals(zm.nodes[i].room, wantScene, StringComparison.Ordinal)) continue;
                if (!string.IsNullOrEmpty(wantType) && !RoomNameHasType(zm.nodes[i].room, wantType)) continue;
                if (!string.IsNullOrEmpty(wantPrefix) && (zm.nodes[i].room == null || !zm.nodes[i].room.StartsWith(wantPrefix, StringComparison.OrdinalIgnoreCase))) continue;
                if (string.IsNullOrEmpty(zm.nodes[i].roomOverride)) { found = i; break; }
                if (found < 0) found = i;
            }
            if (found >= 0)
            {
                list.Add(found); how = "sceneName:" + wantScene;
                if (!string.IsNullOrEmpty(wantType) || !string.IsNullOrEmpty(wantPrefix)) how += "+roomType:" + (wantType ?? "") + "+scenePrefix:" + (wantPrefix ?? "");
                return list;
            }
            // exact room name not in this world's nodes -> fall through to the structural rule below when present
            if (string.IsNullOrEmpty(wantType) && string.IsNullOrEmpty(wantPrefix)) return list;
        }
        // structural match by node type (WorldNodeType.cs:1-10): ExitBoss = boss node (ZoneManager.cs:2406/2413),
        // Start = start node (ZoneManager.cs:2372-2379). Optional pool check: if attach.sceneName is an example
        // name like "Room_Forest_Boss_0", the candidate room must share its prefix up to the type word
        // ("Room_Forest_"), i.e. the same zone room pool (Zone.bossRooms/startRooms, Zone.cs:11-13) — so a
        // Room_Forest_* package never hijacks the LavaLand boss node.
        var examplePrefix = !string.IsNullOrEmpty(wantScene) && !string.IsNullOrEmpty(wantType) ? TypePrefixOf(wantScene, wantType) : null;
        for (int i = 0; i < zm.nodes.Count; i++)
        {
            if (i == cur) continue;
            var n = zm.nodes[i];
            bool okType;
            if (wantType == "boss") okType = n.type == WorldNodeType.ExitBoss || RoomNameHasType(n.room, "boss");
            else if (wantType == "start") okType = n.type == WorldNodeType.Start || RoomNameHasType(n.room, "start");
            else if (!string.IsNullOrEmpty(wantType)) okType = n.type.ToString().IndexOf(wantType, StringComparison.OrdinalIgnoreCase) >= 0 || RoomNameHasType(n.room, wantType);
            else okType = true;
            if (!okType) continue;
            if (!string.IsNullOrEmpty(wantPrefix) && (n.room == null || !n.room.StartsWith(wantPrefix, StringComparison.OrdinalIgnoreCase))) continue;
            if (examplePrefix != null)
            {
                if (n.room == null || !n.room.StartsWith(examplePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    LogOnce("poolMismatch#" + p.mapId + "#" + n.room, " register mapId=" + p.mapId + " attach=" + p.attachMode + " sceneName=" + (wantScene ?? "") + " roomType=" + (wantType ?? "") + ": node " + i + " room=" + (n.room ?? "?") + " does not match room pool prefix '" + examplePrefix + "' -> rejected");
                    continue;
                }
            }
            list.Add(i);
        }
        if (list.Count > 0)
        {
            how = (wantType != null ? "roomType:" + wantType : "scenePrefix:" + wantPrefix) + "@" + list[0];
            if (list.Count > 1) LogOnce("multi#" + p.mapId + "#" + WorldKey(zm), " register mapId=" + p.mapId + " attach=" + p.attachMode + " has " + list.Count + " candidate nodes (" + string.Join(",", list) + ") -> first is primary, others are visit-only");
        }
        return list;
    }

    private void RegisterMaps()
    {
        if (_packages.Count == 0) return;
        try
        {
            HookWorldGenerated(true);
            ZoneManager zm;
            var blocked = RegisterBlocked(out zm);
            if (blocked != null)
            {
                var shortKey = blocked.StartsWith("nodes=0") ? "nodes=0" : blocked.StartsWith("serverInactive") ? "serverInactive" : blocked;
                if (_registerBlockedKey != shortKey)
                {
                    _registerBlockedKey = shortKey;
                    Debug.Log(Tag + " register wait blocked=" + blocked + " (packages=" + _packages.Count + " loaded=" + _packages.Count(x => x != null && x.loaded) + " scene=" + SceneManager.GetActiveScene().name + ")");
                }
                return;
            }
            if (_registerBlockedKey != null)
            {
                Debug.Log(Tag + " register resume blocked=" + _registerBlockedKey + " -> nodes=" + zm.nodes.Count + " cur=" + zm.currentNodeIndex + " scene=" + SceneManager.GetActiveScene().name);
                _registerBlockedKey = null;
            }
            int cur = zm.currentNodeIndex;
            var world = WorldKey(zm);
            var fixedOwner = new Dictionary<int, string>(); // node -> mapId for nodeIndex / nextNode (first package wins)
            foreach (var p in _packages)
            {
                if (!p.loaded) continue;
                if (p.attachMode == "manual") continue;
                string how;
                var cands = FindCandidates(zm, p, cur, out how);
                if (cands.Count == 0)
                {
                    if (p.attachMode == "nodeIndex" && p.nodeIndex >= 0 && p.nodeIndex >= zm.nodes.Count)
                    {
                        if (Time.unscaledTime >= _nextWarnAt) { _nextWarnAt = Time.unscaledTime + 10f; Debug.LogWarning(Tag + " register mapId=" + p.mapId + " nodeIndex=" + p.nodeIndex + " out of range (nodes=" + zm.nodes.Count + ")"); }
                    }
                    else if (p.attachMode == "sceneName" && !string.IsNullOrEmpty(p.attachSceneName) && string.IsNullOrEmpty(p.attachRoomType) && string.IsNullOrEmpty(p.attachScenePrefix))
                    {
                        var lo = LogOnce("noSceneNode#" + p.mapId + "#" + p.attachSceneName + "#" + world, " register mapId=" + p.mapId + " attach.sceneName=" + p.attachSceneName + " not found in nodes (scene=" + SceneManager.GetActiveScene().name + " cur=" + cur + " zone=" + world + ")");
                        if (lo) LogNodesList(zm);
                    }
                    else if (p.attachMode == "roomType" || p.attachMode == "scenePrefix" || !string.IsNullOrEmpty(p.attachRoomType) || !string.IsNullOrEmpty(p.attachScenePrefix))
                    {
                        var lo2 = LogOnce("noRuleNode#" + p.mapId + "#" + world, " register mapId=" + p.mapId + " attach=" + p.attachMode + " sceneName=" + (p.attachSceneName ?? "") + " roomType=" + (p.attachRoomType ?? "") + " scenePrefix=" + (p.attachScenePrefix ?? "") + " matched no node (scene=" + SceneManager.GetActiveScene().name + " zone=" + world + ")");
                        if (lo2) LogNodesList(zm);
                    }
                    else if (p.attachMode == "nextNode")
                    {
                        LogOnce("noNextNode#" + p.mapId + "#" + world, " register mapId=" + p.mapId + " attach=nextNode matched no adjacent node (cur=" + cur + ")");
                    }
                    else if (p.attachMode == "sceneName")
                    {
                        LogOnce("noSceneName#" + p.mapId, " register mapId=" + p.mapId + " attach.mode=sceneName but attach.sceneName missing -> skipped");
                    }
                    else
                    {
                        LogOnce("badMode#" + p.mapId + "#" + p.attachMode, " register mapId=" + p.mapId + " unknown attach.mode=" + p.attachMode + " -> skipped");
                    }
                    continue;
                }
                // --- fixed targets (nodeIndex / nextNode): one owner per node (scan order = sorted dirs) ---
                if (p.attachMode == "nodeIndex" || p.attachMode == "nextNode")
                {
                    int ft = cands[0];
                    if (ft == cur)
                    {
                        // M1-F2 (t29): node is the current node (the player is standing in it, e.g. node 0 = the start
                        // room). SetRoomOverride warns on the current node (ZoneManager.cs:3282), so remember the
                        // target and write the override once the player leaves (see the deferred loop after this
                        // foreach). Without this a start-node package could never apply.
                        var dk = world + "#" + p.mapId;
                        if (!_deferredNodes.ContainsKey(dk))
                        {
                            _deferredNodes[dk] = ft;
                            Debug.Log(Tag + " register deferred mapId=" + p.mapId + " node=" + ft + " is current node (room=" + zm.nodes[ft].room + " how=" + how + ") -> will apply once the player leaves");
                        }
                        continue;
                    }
                    string fowner;
                    if (fixedOwner.TryGetValue(ft, out fowner) && fowner != p.mapId)
                    {
                        LogOnce("fixedConflict#" + p.mapId + "#" + ft + "#" + world, " attach conflict: mapId=" + p.mapId + " attach=" + p.attachMode + (p.attachMode == "nodeIndex" ? (" nodeIndex=" + ft) : "") + " -> node " + ft + " already owned by mapId=" + fowner + " ; mapId=" + p.mapId + " will NOT be registered");
                        continue;
                    }
                    fixedOwner[ft] = p.mapId;
                    bool fw; string fs2;
                    ApplyPrimary(zm, p, ft, cur, how, out fw, out fs2);
                    continue;
                }
                // --- semantic targets: one primary per node per world; the rest are visit-only ---
                int target = -1; bool visitOnly = false;
                foreach (var c in cands)
                {
                    if (c == cur) continue;
                    string w;
                    if (_nodeWinners.TryGetValue(world + "#" + c, out w))
                    {
                        if (w == p.mapId) { target = c; break; } // this package already owns it
                        continue;
                    }
                    target = c; break;
                }
                if (target < 0)
                {
                    // M1-F2 (t29): semantic target is the current node only -> defer (see the deferred loop below).
                    bool onlyCur = cands.Count > 0;
                    foreach (var c in cands) { if (c != cur) { onlyCur = false; break; } }
                    if (onlyCur)
                    {
                        var dk2 = world + "#" + p.mapId;
                        if (!_deferredNodes.ContainsKey(dk2))
                        {
                            _deferredNodes[dk2] = cur;
                            Debug.Log(Tag + " register deferred mapId=" + p.mapId + " node=" + cur + " is current node (room=" + zm.nodes[cur].room + " how=" + how + ") -> will apply once the player leaves");
                        }
                        continue;
                    }
                    // every candidate already has another primary owner -> visit-only on the first non-current candidate
                    if (p.applyTo == "never") continue;
                    foreach (var c in cands) { if (c == cur) continue; target = c; visitOnly = true; break; }
                    if (target < 0) continue;
                }
                if (visitOnly)
                {
                    if (cur != target) continue; // only apply while the player is actually inside that node
                    var vkey = world + "#" + target + "#" + p.mapId;
                    string vscene;
                    if (_visitApplied.TryGetValue(vkey, out vscene) && vscene == p.scenePath) continue;
                    var vbefore = zm.nodes[target].roomOverride;
                    zm.SetRoomOverride(target, p.scenePath);
                    _visitApplied[vkey] = p.scenePath;
                    Debug.Log(Tag + " register visit apply mapId=" + p.mapId + " node=" + target + " roomOverride '" + (vbefore ?? "") + "' -> '" + p.scenePath + "' (room=" + zm.nodes[target].room + " how=" + how + " applyTo=visit primaryOwner=" + _nodeWinners[world + "#" + target] + ") mapSetHash=" + p.mapSetHash);
                    continue;
                }
                bool wrote; string state;
                ApplyPrimary(zm, p, target, cur, how, out wrote, out state);
            }
            // M1-F2 (t29): retry deferred targets (they were the current node when first seen). As soon as cur has
            // moved away from the deferred node the override is written, so the node gets the package room on the
            // NEXT visit (the current room's scene is already loaded and cannot be swapped in place).
            if (_deferredNodes.Count > 0)
            {
                List<string> done = null;
                foreach (var kv in _deferredNodes)
                {
                    if (!kv.Key.StartsWith(world + "#", StringComparison.Ordinal)) continue;
                    string did = kv.Key.Substring(world.Length + 1);
                    int dn = kv.Value;
                    if (dn == cur || dn < 0 || dn >= zm.nodes.Count) continue;
                    MapPackage dp = null;
                    foreach (var q in _packages) { if (q != null && q.loaded && q.mapId == did) { dp = q; break; } }
                    if (dp == null) continue;
                    bool w3; string st3;
                    bool own = ApplyPrimary(zm, dp, dn, cur, "deferred", out w3, out st3);
                    if (own || w3 || st3 == "already" || st3 == "ownedByOther" || st3 == "external")
                    {
                        if (done == null) done = new List<string>();
                        done.Add(kv.Key);
                    }
                }
                if (done != null) foreach (var k in done) _deferredNodes.Remove(k);
            }
        }
        catch (Exception e) { Debug.LogWarning(Tag + " register err " + e.Message); }
    }

    // Write roomOverride to target if needed (idempotent). Returns true when this package owns the node
    // (either it already holds the override or it just wrote it).
    private bool ApplyPrimary(ZoneManager zm, MapPackage p, int target, int cur, string how, out bool wrote, out string state)
    {
        wrote = false; state = "noop";
        var world = WorldKey(zm);
        if (target < 0 || target >= zm.nodes.Count) return false;
        if (target == cur) return false;
        var ownerKey = world + "#" + target;
        var existing = zm.nodes[target].roomOverride;
        if (existing == p.scenePath)
        {
            if (!_nodeWinners.ContainsKey(ownerKey)) _nodeWinners[ownerKey] = p.mapId;
            state = "already";
            return true;
        }
        string owner;
        if (_nodeWinners.TryGetValue(ownerKey, out owner) && owner != p.mapId)
        {
            // another package (or an external game system) already owns this node: never overwrite it.
            LogOnce("ownedByOther#" + p.mapId + "#" + target + "#" + world, " attach conflict: mapId=" + p.mapId + " wants node " + target + " but it is owned by mapId=" + owner + " (roomOverride='" + (existing ?? "") + "') -> mapId=" + p.mapId + " will NOT overwrite it");
            state = "ownedByOther";
            return false;
        }
        if (!string.IsNullOrEmpty(existing) && !_nodeWinners.ContainsKey(ownerKey))
        {
            // something outside MapFramework wrote this node (quest/modifier: ZoneManager.cs:3206-3209, DewQuest.cs:615-617)
            _nodeWinners[ownerKey] = "external";
            LogOnce("externalOverride#" + target + "#" + world, " register mapId=" + p.mapId + " node=" + target + " already has roomOverride '" + existing + "' (not written by MapFramework) -> leaving it alone (mapId=" + p.mapId + " will not overwrite)");
            state = "external";
            return false;
        }
        var before = existing;
        zm.SetRoomOverride(target, p.scenePath);
        _nodeWinners[ownerKey] = p.mapId;
        wrote = true;
        Debug.Log(Tag + " register mapId=" + p.mapId + " node=" + target + " roomOverride '" + (before ?? "") + "' -> '" + p.scenePath + "' (room=" + zm.nodes[target].room + " how=" + how + " applyTo=" + p.applyTo + ") mapSetHash=" + p.mapSetHash);
        if (p.autoTravel && target != cur && !zm.isInRoomTransition && !_autoTraveled.Contains(p.mapId + "#" + target))
        {
            _autoTraveled.Add(p.mapId + "#" + target);
            Debug.Log(Tag + " register autoTravel mapId=" + p.mapId + " node=" + target + " (cur=" + cur + ")");
            zm.TravelToNode(target);
        }
        return true;
    }

    // Log a message only the first time for a given key (keeps the 1 s poll from spamming the log).
    private readonly HashSet<string> _loggedOnce = new HashSet<string>();
    private bool LogOnce(string key, string message)
    {
        if (!_loggedOnce.Add(key)) return false;
        Debug.LogWarning(Tag + message);
        return true;
    }

    // ---- tiny manifest JSON readers (no UnityEngine.JSONSerializeModule reference) ----
    private static string ReadString(string json, string key)
    {
        var tok = "\"" + key + "\"";
        int k = json.IndexOf(tok, StringComparison.Ordinal);
        if (k < 0) return null;
        int colon = json.IndexOf(':', k + tok.Length);
        if (colon < 0) return null;
        int i = colon + 1;
        while (i < json.Length && (json[i] == ' ' || json[i] == '\t' || json[i] == '\r' || json[i] == '\n')) i++;
        if (i >= json.Length || json[i] != '"') return null;
        var sb = new System.Text.StringBuilder();
        i++;
        while (i < json.Length)
        {
            char c = json[i];
            if (c == '\\' && i + 1 < json.Length) { sb.Append(json[i + 1]); i += 2; continue; }
            if (c == '"') break;
            sb.Append(c); i++;
        }
        return sb.ToString();
    }
    private static int ReadInt(string json, string key, int def)
    {
        var tok = "\"" + key + "\"";
        int k = json.IndexOf(tok, StringComparison.Ordinal);
        if (k < 0) return def;
        int colon = json.IndexOf(':', k + tok.Length);
        if (colon < 0) return def;
        int i = colon + 1;
        while (i < json.Length && (json[i] == ' ' || json[i] == '\t')) i++;
        int start = i;
        while (i < json.Length && (char.IsDigit(json[i]) || json[i] == '-')) i++;
        int v; return int.TryParse(json.Substring(start, i - start), out v) ? v : def;
    }
    private static bool ReadBool(string json, string key, bool def)
    {
        var tok = "\"" + key + "\"";
        int k = json.IndexOf(tok, StringComparison.Ordinal);
        if (k < 0) return def;
        int colon = json.IndexOf(':', k + tok.Length);
        if (colon < 0) return def;
        int i = colon + 1;
        while (i < json.Length && (json[i] == ' ' || json[i] == '\t' || json[i] == '\r' || json[i] == '\n')) i++;
        if (i + 4 <= json.Length && string.CompareOrdinal(json, i, "true", 0, 4) == 0) return true;
        if (i + 5 <= json.Length && string.CompareOrdinal(json, i, "false", 0, 5) == 0) return false;
        return def;
    }
    private static string ReadNestedString(string json, string objKey, string key)
    {
        var tok = "\"" + objKey + "\"";
        int k = json.IndexOf(tok, StringComparison.Ordinal);
        if (k < 0) return null;
        int lb = json.IndexOf('{', k);
        if (lb < 0) return null;
        int rb = json.IndexOf('}', lb);
        if (rb < 0) return null;
        return ReadString(json.Substring(lb, rb - lb + 1), key);
    }
    private static int ReadNestedInt(string json, string objKey, string key, int def)
    {
        var tok = "\"" + objKey + "\"";
        int k = json.IndexOf(tok, StringComparison.Ordinal);
        if (k < 0) return def;
        int lb = json.IndexOf('{', k);
        if (lb < 0) return def;
        int rb = json.IndexOf('}', lb);
        if (rb < 0) return def;
        return ReadInt(json.Substring(lb, rb - lb + 1), key, def);
    }

    // ---- room detection ----
    // A scene is a room if (a) it contains a Room component with isActive == true (self-made rooms reached by
    // real travel), or (b) its name matches the manifest (sceneNames / scenePrefixes), or (c) it has an
    // inactive Room component (room scene loaded but not yet activated by the game).
    private bool ActiveSceneIsRoom(string name, out bool roomActive, out bool hasRoomComp)
    {
        roomActive = false; hasRoomComp = false;
        foreach (var r in UnityEngine.Object.FindObjectsOfType<Room>(true))
        {
            if (r == null) continue;
            hasRoomComp = true;
            if (r.isActive) roomActive = true;
        }
        if (roomActive) return true;
        if (_manifest.sceneNames != null && _manifest.sceneNames.Contains(name)) return true;
        if (_packages.Any(p => p.sceneName == name)) return true;
        if (_manifest.scenePrefixes != null && _manifest.scenePrefixes.Any(p => !string.IsNullOrEmpty(p) && name.StartsWith(p, StringComparison.Ordinal))) return true;
        return hasRoomComp;
    }

    private void Update()
    {
        if (!_enabled) return;
        if (Time.unscaledTime < _nextPollAt) return;
        _nextPollAt = Time.unscaledTime + 0.25f;
        try
        {
            if (Time.unscaledTime >= _nextRegisterAt) { _nextRegisterAt = Time.unscaledTime + 0.5f; RegisterMaps(); }
            if (_hashNoticeShown && !_hashShownOnce) { _hashShownOnce = true; TryShowHashChangedNotice(); }
            var sc = SceneManager.GetActiveScene();
            var name = sc.name;
            bool active; bool hasComp;
            bool isRoom = ActiveSceneIsRoom(name, out active, out hasComp);
            if (isRoom)
            {
                if (!_inRoom || name != _lastRoomScene)
                {
                    // M1-F2 (t29) root cause #1: this branch (scene A -> scene B directly, e.g. Room_Forest_Start_0 ->
                    // Room_Min_Room) never reset the shrine one-shot flags; they were only reset in the "left room"
                    // branch below (now scene != room). The 18:41 Player.log shows the effect: Room_Forest_Start_0
                    // consumed _shrineRewardsAdded / _shrineSpawnTried and Room_Min_Room then had shrines=0 and no
                    // "shrine spawned" / "rewarded comp" line at all. Reset per-room state whenever the room scene
                    // changes.
                    if (_inRoom && _lastRoomScene != null)
                    {
                        Debug.Log(Tag + " room changed (was " + _lastRoomScene + ", now " + name + ")");
                        _shrineRewardsAdded = false; _shrineSpawnTried = false; _shrineSpawnTries = 0; _shrineUnlockHooked = false; _lastShrineSig = "";
                    }
                    _inRoom = true; _lastRoomScene = name; _roomActiveSince = Time.unscaledTime;
                    _nextReapplyAt = 0f;
                    Debug.Log(Tag + " room detected scene=" + name + " roomActive=" + active + " hasRoomComp=" + hasComp + " -> arming handler");
                    StartCoroutine(RunRoomFix(name, "detect"));
                }
                else if (!active)
                {
                    _sawRoomInactive = true;
                }
                else
                {
                    // room became active again (e.g. reload) or periodic re-apply
                    if ((_sawRoomInactive && active) || Time.unscaledTime >= _nextReapplyAt)
                    {
                        _sawRoomInactive = false;
                        StartCoroutine(RunRoomFix(name, active ? "reactivate" : "poll"));
                    }
                }
            }
            else if (_inRoom)
            {
                Debug.Log(Tag + " left room (was " + _lastRoomScene + ", now " + name + ")");
                _inRoom = false; _lastRoomScene = null;
                _shrineRewardsAdded = false; _shrineSpawnTried = false; _shrineSpawnTries = 0; _shrineUnlockHooked = false; _lastShrineSig = "";
            }
            ShrineDiagTick();
        }
        catch (Exception e) { Debug.LogWarning(Tag + " poll err " + e.Message); }
    }

    private IEnumerator RunRoomFix(string sceneName, string why)
    {
        if (_running) yield break;
        _running = true;
        _nextReapplyAt = Time.unscaledTime + 5f;
        yield return new WaitForSecondsRealtime(2f);
        if (SceneManager.GetActiveScene().name != sceneName) { _running = false; yield break; }
        _applyCount++;
        Debug.Log(Tag + " apply start n=" + _applyCount + " why=" + why + " scene=" + sceneName);
        try { UiFix(); } catch (Exception e) { Debug.LogError(Tag + " uifix exception " + e); }
        yield return FollowSetup();
        EnsureRiftInteractive();
        EnsureShrineRewards(sceneName);
        yield return new WaitForSecondsRealtime(1.5f);
        ShrineDiag("apply", sceneName);
        Debug.Log(Tag + " apply done n=" + _applyCount + " why=" + why + " scene=" + sceneName);
        _running = false;
    }

    // ---- UI ----
    private static void UiFix()
    {
        var dew = ManagerBase<DewCamera>.instance;
        var ui = dew == null ? null : dew.uiCamera;
        if (ui == null) { Debug.LogError(Tag + " uifix FAIL: no DewCamera.uiCamera"); return; }
        int rebound = 0, masked = 0, canvases = 0;
        foreach (var cv in UnityEngine.Object.FindObjectsOfType<Canvas>(true))
        {
            if (!cv.isRootCanvas) continue;
            if (cv.renderMode != RenderMode.ScreenSpaceCamera) continue;
            canvases++;
            if (cv.worldCamera != ui) { cv.worldCamera = ui; rebound++; }
            int layerBit = 1 << cv.gameObject.layer;
            if ((ui.cullingMask & layerBit) == 0) { ui.cullingMask |= layerBit; masked++; }
        }
        Debug.Log(Tag + " uifix canvases=" + canvases + " rebound=" + rebound + " masked=" + masked + " uiCam=" + ui.name + " mask=" + ui.cullingMask);
    }

    // ---- cameras / follow ----
    private static string PathOf(Transform t)
    {
        if (t == null) return "<null>";
        var s = t.name; var p = t.parent; int guard = 0;
        while (p != null && guard++ < 12) { s = p.name + "/" + s; p = p.parent; }
        return s;
    }
    private static Behaviour BrainOf(Camera c) { return BrainType == null ? null : c.GetComponent(BrainType) as Behaviour; }
    private static Camera PickRoomMainCamera()
    {
        var sc = SceneManager.GetActiveScene();
        Camera fallback = null;
        foreach (var c in UnityEngine.Object.FindObjectsOfType<Camera>(true))
        {
            if (!c.CompareTag("MainCamera")) continue;
            if (fallback == null) fallback = c;
            if (c.gameObject.scene == sc) return c;
        }
        return fallback != null ? fallback : Camera.main;
    }
    private static Camera PickGameMainCamera()
    {
        var sc = SceneManager.GetActiveScene();
        Camera best = null;
        foreach (var c in UnityEngine.Object.FindObjectsOfType<Camera>(true))
        {
            if (!c.CompareTag("MainCamera")) continue;
            if (c.gameObject.scene == sc) continue;
            if (!c.gameObject.activeInHierarchy || !c.enabled) continue;
            if (best == null) best = c;
            else if (BrainType != null && c.GetComponent(BrainType) != null) best = c;
        }
        return best;
    }
    private static void EnsureBrainAndUrp(Camera cam, out Behaviour brain)
    {
        brain = BrainOf(cam);
        if (UrpCamDataType != null && cam.GetComponent(UrpCamDataType) == null)
        {
            cam.gameObject.AddComponent(UrpCamDataType);
            Debug.Log(Tag + " follow added URP camera data cam=" + cam.name);
        }
        if (brain == null && BrainType != null)
        {
            brain = cam.gameObject.AddComponent(BrainType) as Behaviour;
            Debug.Log(Tag + " follow added CinemachineBrain cam=" + cam.name);
        }
    }

    private IEnumerator FollowSetup()
    {
        var roomMain = PickRoomMainCamera();
        var gameMain = PickGameMainCamera();
        var cm = ManagerBase<CameraManager>.instance;
        var ctrl = ManagerBase<ControlManager>.instance;
        var local = DewPlayer.local;
        var ent = ctrl == null ? null : ctrl.controllingEntity;
        var hero = local == null ? null : local.hero;
        if (cm != null)
        {
            if (ent != null && cm.focusedEntity != ent) cm.SetFocusedEntity(ent);
            else if (ent == null && hero != null && cm.focusedEntity != hero) cm.SetFocusedEntity(hero);
            cm.SnapCameraToFocusedEntity();
        }
        yield return null;

        var dew = ManagerBase<DewCamera>.instance;
        Camera viewCam;
        bool usingGameRig = gameMain != null;
        if (usingGameRig)
        {
            viewCam = gameMain;
            if (roomMain != null && roomMain != gameMain)
            {
                if (roomMain.enabled) roomMain.enabled = false;
                foreach (var l in roomMain.GetComponents<AudioListener>()) if (l.enabled) l.enabled = false;
                Debug.Log(Tag + " follow dedupe: room Main Camera " + roomMain.name + " disabled (+AudioListener), keeping game rig " + gameMain.name);
            }
        }
        else if (roomMain != null) { viewCam = roomMain; Debug.Log(Tag + " follow: no persistent game Main Camera, using room Main Camera " + roomMain.name); }
        else { Debug.LogError(Tag + " follow FAIL: no MainCamera-tagged camera at all"); yield break; }

        if (dew != null && dew.mainCamera != viewCam) { dew.mainCamera = viewCam; Debug.Log(Tag + " follow dew.mainCamera -> " + viewCam.name); }
        if (dew != null)
        {
            var ui = dew.uiCamera;
            foreach (var c in UnityEngine.Object.FindObjectsOfType<Camera>(true))
            {
                if (c == ui || c == viewCam) continue;
                if (c.orthographic && c.cullingMask == 32 && c.gameObject.scene != SceneManager.GetActiveScene())
                {
                    bool referenced = false;
                    foreach (var cv in UnityEngine.Object.FindObjectsOfType<Canvas>(true)) if (cv.worldCamera == c) { referenced = true; break; }
                    if (!referenced && c.enabled) { c.enabled = false; Debug.Log(Tag + " follow dedupe: disabled game UI Camera " + c.name); }
                }
            }
        }
        Behaviour brain = BrainOf(viewCam);
        if (!usingGameRig) { EnsureBrainAndUrp(viewCam, out brain); if (brain != null) brain.enabled = false; }
        yield return new WaitForSecondsRealtime(1f);
        cm = ManagerBase<CameraManager>.instance;
        bool ok = cm != null && cm.focusedEntity != null && brain != null;
        if (brain != null) brain.enabled = ok;
        Debug.Log(Tag + " follow result usingGameRig=" + usingGameRig + " viewCam=" + (viewCam == null ? "<null>" : viewCam.name) + " focused=" + (cm == null || cm.focusedEntity == null ? "<null>" : cm.focusedEntity.name) + " brain=" + (brain == null ? "<null>" : (brain.enabled ? "on" : "off")));
        if (!ok)
        {
            Debug.LogError(Tag + " follow FAIL: focusedEntity null or no Brain, Brain left disabled; starting fallback follow");
            if (hero == null && local != null) hero = local.hero;
            if (hero != null && viewCam.GetComponent<MapFwFollowDriver>() == null)
            {
                var d = viewCam.gameObject.AddComponent<MapFwFollowDriver>();
                d.Init(viewCam, hero);
                Debug.Log(Tag + " follow fallback driver attached to " + viewCam.name);
            }
        }
    }

    // ---- Shrine rewards + persistence diagnostics (M1-F t28) ----
    // Why a runtime add is needed: RoomRewards.SpawnCombatCoreShrines only runs when the node type is Combat
    // (RoomRewards.cs:85-97), and every RoomRewards.EW path only spawns shrines on non-revisit rooms. The M1-F
    // shrine room is attached to node type boss (manifest attach.roomType=boss) so the official RoomRewards never
    // creates a Shrine there; this plugin adds the test Shrine itself: on the server it instantiates the official
    // prefab DewResources.GetByType<Shrine_Memory>() (same prefab RoomRewards uses, RoomRewards.cs:208-220) and
    // spawns it via Mirror; on clients it does nothing (the server spawn is replicated). RoomRewards (the room
    // component, stripped from the bundle because it derives from DewNetworkBehaviour) is re-added on the scene
    // Room object before the Shrine so the stripped Room component's fields (monsters/rifts/rewards, Room.cs:222-
    // 225) resolve, mirroring the official room layout (RoomRewards MB exists on the official Room GO level68).
    // The added RoomRewards uses disableRewards=true so it never calls SpawnCombatCoreShrines itself.
    // Then the diagnostics print the T1-T4 fields: Shrine.isLocked (SaveVar, Shrine.cs:121-122), whether the
    // unlock listener RoomRewards.SpawnLockedShrineOnFinalSection (RoomRewards.cs:208-220) is attached to
    // Room.onRoomClear (Room.cs:67 UnityEvent, not saved), Rift.isLocked/isOpen (Rift.cs:75-85; Rift_RoomExit.cs:72)
    // and the save data about to be read back.
    private DateTime _nextShrineDiagAt = DateTime.MinValue;
    private string _lastShrineSig = "";
    private bool _shrineRewardsAdded;
    private bool _shrineSpawnTried;
    private int _shrineSpawnTries;
    private bool _shrineUnlockHooked;
    // M1-F2 (t29): does the active room belong to a package that declares "shrineRoom": true?
    // The active scene must be one of that package's own scenes (manifest.scenePath or manifest.sceneName), so the
    // game's own start room (Room_Forest_Start_0, a Room the mod never owns) never gets an injected shrine.
    private bool RoomDeclaresShrine(string sceneName)
    {
        if (string.IsNullOrEmpty(sceneName)) return false;
        foreach (var p in _packages)
        {
            if (p == null || !p.shrineRoom) continue;
            if (string.Equals(p.sceneName, sceneName, StringComparison.Ordinal)) return true;
            if (!string.IsNullOrEmpty(p.scenePath) && p.scenePath.EndsWith("/" + sceneName + ".unity", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    // M1-F2 (t29): spawn point for the injected shrine. The M1-F code used room.heroSpawnPos + (2.5,0,1.5)
    // (MapFrameworkPlugin t28), which on the Start room was (-11.41, 0.02, -66.87) - outside the room. Now:
    //   1) room.heroSpawnPos (Room.cs StartRoom: Dew.GetValidAgentPosition(heroSpawnPos.transform.position)),
    //   2) the exit rift (Rift_RoomExit / Rift instance) position, the same anchor Room.GetFinalSection uses,
    //   3) the Room object itself,
    // each snapped with Dew.GetValidAgentPosition (NavMesh.SamplePosition with a growing radius, Dew.cs) so the
    // result is on the NavMesh. A candidate is accepted only if it is within 25 units of the room center (the
    // room footprint measured in M0) so a broken heroSpawnPos can never send the shrine out of bounds again.
    private static Vector3 PickShrinePos(Room room)
    {
        var center = room.transform.position;
        Vector3 best = center;
        float bestD = float.MaxValue;
        var cands = new List<Vector3>();
        cands.Add(room.heroSpawnPos);
        try
        {
            var rr = Rift_RoomExit.instance;
            if (rr != null) cands.Add(rr.transform.position);
            var rf = Rift.instance;
            if (rf != null) cands.Add(rf.transform.position);
        }
        catch { }
        cands.Add(center);
        foreach (var raw in cands)
        {
            Vector3 p;
            try { p = Dew.GetValidAgentPosition(raw); } catch { p = raw; }
            float d = Vector3.Distance(new Vector3(p.x, 0f, p.z), new Vector3(center.x, 0f, center.z));
            if (d < bestD) { bestD = d; best = p; }
            if (d <= 25f) return p;
        }
        Debug.LogWarning(Tag + " shrine pos: no candidate within 25u of room center " + center + " -> using nearest " + best + " (d=" + bestD.ToString("0.0") + ")");
        return best;
    }

    private void EnsureShrineRewards(string sceneName)
    {
        var room = SingletonDewNetworkBehaviour<Room>.instance;
        if (room == null) return;
        // M1-F2 (t29) gating: only rooms whose manifest declares "shrineRoom": true get the injected shrine, and only
        // while the active scene is really that package's room (Room_Min_Room). M1-F (t28) had no gate: the
        // Room_Forest_Start_0 start room (a room from the game itself, still flagged as a room by ActiveSceneIsRoom
        // because it carries a Room component) spawned a Shrine_Memory at heroSpawnPos + (2.5,0,1.5) =
        // (-11.41, 0.02, -66.87) - outside the playable area - and consumed the one-shot _shrineSpawnTried, so
        // Room_Min_Room (shrines=0) never got one. That was the 18:41 Player.log symptom.
        if (!RoomDeclaresShrine(sceneName)) return;
        if (!_shrineRewardsAdded)
        {
            _shrineRewardsAdded = true;
            var rew = room.GetComponent<RoomRewards>();
            if (rew == null)
            {
                rew = room.gameObject.AddComponent<RoomRewards>();
                rew.disableRewards = true;
                Debug.Log(Tag + " rewarded comp added to room=" + room.name + " (RoomRewards, disableRewards=true, path=" + PathOf(room.transform) + ")");
            }
            else Debug.Log(Tag + " rewarded comp already present on room=" + room.name + " path=" + PathOf(rew.transform));
        }
        if (!_shrineSpawnTried && _shrineSpawnTries < 5)
        {
            _shrineSpawnTries++;
            try
            {
                if (Mirror.NetworkServer.active)
                {
                    int existing = 0;
                    foreach (var a in UnityEngine.Object.FindObjectsOfType<Actor>(true))
                    {
                        if (a == null) continue;
                        var at = a.GetType();
                        if (at.Name == "Shrine" || at.IsSubclassOf(typeof(Shrine))) existing++;
                    }
                    if (existing == 0)
                    {
                        // M1-F2 (t29): check the scene name again right before spawning: the coroutine waits 2 s +
                        // FollowSetup before reaching here and the active scene may already be a different room.
                        if (SceneManager.GetActiveScene().name != sceneName)
                        {
                            Debug.Log(Tag + " shrine spawn skipped: active scene changed (" + SceneManager.GetActiveScene().name + " != " + sceneName + ")");
                            _shrineSpawnTried = false; _shrineSpawnTries = Math.Max(0, _shrineSpawnTries - 1);
                        }
                        else
                        {
                        var prefab = DewResources.GetByType<Shrine_Memory>();
                        if (prefab == null) Debug.LogWarning(Tag + " shrine spawn FAIL: DewResources.GetByType<Shrine_Memory>() returned null");
                        else
                        {
                            var pos = PickShrinePos(room);
                            var spawned = Dew.CreateActor<Shrine_Memory>(prefab, pos, null, null);
                            if (spawned == null)
                            {
                                Debug.LogWarning(Tag + " shrine spawn FAIL: Dew.CreateActor returned null");
                            }
                            else
                            {
                                _shrineSpawnTried = true;
                                // Lock it like the official flow does (RoomRewards.cs:208-220): isLocked=true while the
                                // room is not cleared; the unlock listener below (mirror of RoomRewards.cs:213-219) clears
                                // it on Room.onRoomClear (Room.cs:67, ClearRoom Room.cs:390-407). Because onRoomClear is a
                                // UnityEvent (not serialized into saves) the listener is only re-built on a fresh room
                                // start; after a load (isRevisit=true) RoomRewards.OnRoomStartServer skips its Routine
                                // (RoomRewards.cs:85-97) so the listener is absent and isLocked (SaveVar Shrine.cs:121-122)
                                // stays true -> potential permanent lock. The diagnostics below print exactly this.
                                spawned.isLocked = true;
                                if (!_shrineUnlockHooked)
                                {
                                    _shrineUnlockHooked = true;
                                    room.onRoomClear.AddListener(delegate
                                    {
                                        if (spawned != null) spawned.isLocked = false;
                                    });
                                    Debug.Log(Tag + " shrine unlock listener attached to Room.onRoomClear (mirrors RoomRewards.cs:213-219)");
                                }
                                Debug.Log(Tag + " shrine spawned type=" + spawned.GetType().Name + " pos=" + pos + " isLocked=" + spawned.isLocked + " isServer=" + spawned.isServer + " scene=" + sceneName + " room=" + room.name + " roomCenter=" + room.transform.position + " heroSpawnPos=" + room.heroSpawnPos + " d=" + Vector3.Distance(new Vector3(pos.x, 0f, pos.z), new Vector3(room.transform.position.x, 0f, room.transform.position.z)).ToString("0.0") + " nav=" + (UnityEngine.AI.NavMesh.SamplePosition(pos, out UnityEngine.AI.NavMeshHit nh, 0.5f, -1)));
                            }
                        }
                        }
                    }
                    else _shrineSpawnTried = true;
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning(Tag + " shrine spawn err " + e.Message);
                _shrineSpawnTried = _shrineSpawnTries >= 5 ? true : false;
            }
        }
        // M1-F2 (t29): the official unlock listener is attached once per room in the same call that spawns the
        // shrine (_shrineUnlockHooked set right after the spawn). If a previous run left _shrineSpawnTried=true
        // without the hook (e.g. the spawn was skipped because a shrine already existed) the room would keep a
        // locked shrine with no unlock listener; attach the listener on the existing shrine instead.
        if (_shrineSpawnTried && !_shrineUnlockHooked)
        {
            Shrine found = null;
            foreach (var a in UnityEngine.Object.FindObjectsOfType<Actor>(true))
            {
                if (a == null) continue;
                var at = a.GetType();
                if (at.Name == "Shrine" || at.IsSubclassOf(typeof(Shrine)))
                {
                    found = a as Shrine;
                    if (found != null) break;
                }
            }
            if (found != null)
            {
                _shrineUnlockHooked = true;
                Shrine targetShrine = found;
                room.onRoomClear.AddListener(delegate
                {
                    if (targetShrine != null) targetShrine.isLocked = false;
                });
                Debug.Log(Tag + " shrine unlock listener attached (existing shrine) room=" + room.name + " path=" + PathOf(targetShrine.transform));
            }
        }
    }
    private void ShrineDiag(string why, string sceneName)
    {
        var room = SingletonDewNetworkBehaviour<Room>.instance;
        if (room == null) { Debug.Log(Tag + " shrinediag why=" + why + " room=<null>"); return; }
        int shTotal = 0, shLocked = 0, shAvail = 0, shUseCount = 0, shInRoom = 0;
        var shParts = new List<string>();
        foreach (var a in UnityEngine.Object.FindObjectsOfType<Actor>(true))
        {
            if (a == null) continue;
            var t = a.GetType();
            if (t.Name != "Shrine" && !t.IsSubclassOf(typeof(Shrine))) continue;
            shTotal++;
            bool locked = false, avail = false, active = false;
            try { locked = (bool)t.GetProperty("isLocked").GetValue(a); } catch { }
            try { avail = (bool)t.GetProperty("isAvailable").GetValue(a); } catch { }
            foreach (var b in a.GetComponentsInChildren<Renderer>(true)) { if (b.enabled) { active = true; break; } }
            try { var tot = t.GetProperty("totalUseCount"); if (tot != null) shUseCount += (int)tot.GetValue(a); } catch { }
            if (locked) shLocked++;
            if (avail) shAvail++;
            // M1-F2: a shrine counts as "in this room" when it is within the measured room footprint (25u of the
            // Room object); the 18:41 Player.log had shrines=1 at (-11.4,-66.9) while the player saw none, so the
            // diagnostic now tells "exists somewhere" apart from "inside this room".
            float sd = Vector3.Distance(new Vector3(a.transform.position.x, 0f, a.transform.position.z), new Vector3(room.transform.position.x, 0f, room.transform.position.z));
            if (sd <= 25f) shInRoom++;
            if (shTotal <= 8) shParts.Add(t.Name + "@" + a.transform.position.x.ToString("0.0") + "," + a.transform.position.z.ToString("0.0") + " locked=" + locked + " avail=" + avail + " vis=" + active + " activeSelf=" + a.gameObject.activeSelf + " d=" + sd.ToString("0.0"));
        }
        int clearListeners = 0, clearRuntime = -1;
        string rewardsType = "none", rewardsPath = "none";
        try
        {
            var ev = room.onRoomClear;
            if (ev != null)
            {
                for (int i = 0; i < ev.GetPersistentEventCount(); i++) clearListeners++;
                try
                {
                    // M1-F2 (t29): the old probe looked for "m_Calls" on UnityEvent and always printed -1 (the
                    // 18:41 Player.log has clearRuntime=-1 everywhere). UnityEventBase keeps the runtime listeners
                    // in "m_Calls" of a "Calls" object whose "m_RuntimeCalls" is an InvokableCallList; accept both
                    // shapes and print the list's Count (or the last field name seen so the probe is diagnosable).
                    object calls = null; string shape = "";
                    foreach (var f in ev.GetType().GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public))
                    {
                        if (f.Name.IndexOf("Calls", StringComparison.OrdinalIgnoreCase) >= 0 || f.FieldType.Name.IndexOf("Calls", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            calls = f.GetValue(ev); shape = f.Name; break;
                        }
                    }
                    if (calls != null)
                    {
                        object rc = null;
                        foreach (var f in calls.GetType().GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public))
                        {
                            if (f.Name.IndexOf("Runtime", StringComparison.OrdinalIgnoreCase) >= 0) { rc = f.GetValue(calls); break; }
                        }
                        if (rc is System.Collections.ICollection col) clearRuntime = col.Count;
                        else if (rc != null)
                        {
                            var cnt = rc.GetType().GetProperty("Count");
                            if (cnt != null) clearRuntime = (int)cnt.GetValue(rc);
                        }
                    }
                    if (clearRuntime < 0) Debug.LogWarning(Tag + " shrinediag clearRuntime probe failed (event=" + ev.GetType().FullName + " shape=" + shape + ")");
                }
                catch (Exception ex) { Debug.LogWarning(Tag + " shrinediag clearRuntime err " + ex.Message); }
            }
            var rew = room.GetComponent<RoomRewards>();
            if (rew != null) { rewardsType = rew.GetType().FullName; rewardsPath = PathOf(rew.transform); }
        }
        catch (Exception e) { Debug.LogWarning(Tag + " shrinediag room clear err " + e.Message); }
        bool riftPresent = false, riftLocked = false, riftOpen = false, riftNew = true;
        try
        {
            var rifts = UnityEngine.Object.FindObjectsOfType<Rift>(true);
            foreach (var r in rifts)
            {
                if (r == null || r.GetType().FullName != "Rift_RoomExit") continue;
                riftPresent = true; riftLocked = r.isLocked; riftOpen = r.isOpen;
                var pr = r.GetType().GetProperty("isNewInstance");
                if (pr != null) riftNew = (bool)pr.GetValue(r);
                break;
            }
        }
        catch (Exception e) { Debug.LogWarning(Tag + " shrinediag rift err " + e.Message); }
        bool revisit = room.isRevisit;
        bool didClear = room.didClearRoom;
        int saveCount = -1;
        try
        {
            var zm = NetworkedManagerBase<ZoneManager>.instance;
            if (zm != null && zm.nodes != null && zm.currentNodeIndex >= 0 && zm.currentNodeIndex < zm.nodes.Count)
            {
                var sd = zm.visitedNodesSaveData;
                if (sd != null && zm.currentNodeIndex < sd.Count) saveCount = sd[zm.currentNodeIndex] == null ? 0 : 1;
            }
        }
        catch { }
        var sig = sceneName + "|" + revisit + "|" + didClear + "|" + shTotal + "|" + shInRoom + "|" + shLocked + "|" + riftLocked + "|" + riftOpen + "|" + saveCount + "|" + clearRuntime;
        if (sig == _lastShrineSig && why == "poll") return;
        _lastShrineSig = sig;
        Debug.Log(Tag + " shrinediag why=" + why + " scene=" + sceneName
            + " room=" + room.name + " roomIsActive=" + room.isActive
            + " isRevisit=" + revisit + " didClearRoom=" + didClear
            + " saveData=" + (saveCount < 0 ? "?" : saveCount.ToString())
            + " shrines=" + shTotal + " shrineInRoom=" + shInRoom + " shrineLocked=" + shLocked + " shrineAvailable=" + shAvail + " shrineUseCount=" + shUseCount
            + " clearListeners=" + clearListeners + " clearRuntime=" + clearRuntime + " rewards=" + rewardsType + "@" + rewardsPath
            + " riftPresent=" + riftPresent + " riftIsLocked=" + riftLocked + " riftIsOpen=" + riftOpen + " riftIsNewInstance=" + riftNew);
        if (shParts.Count > 0) Debug.Log(Tag + " shrinediag detail " + string.Join(" ; ", shParts.ToArray()));
    }
    private void ShrineDiagTick()
    {
        if (DateTime.UtcNow < _nextShrineDiagAt) return;
        _nextShrineDiagAt = DateTime.UtcNow.AddSeconds(2);
        try
        {
            var scn = SceneManager.GetActiveScene().name;
            var room = SingletonDewNetworkBehaviour<Room>.instance;
            if (room == null) return;
            // T2/T3/T4 detection: once the room is cleared (didClearRoom true), print the state change so the user can
            // correlate "clear" with Shrine.isLocked / Rift.isOpen in the log.  A clear also flips isLocked from true to
            // false if the RoomRewards unlock listener (RoomRewards.cs:213-219) is attached.
            ShrineDiag("poll", scn);
        }
        catch (Exception e) { Debug.LogWarning(Tag + " shrine diag err " + e.Message); }
    }

    // ---- Rift fallback ----
    // If the Rift_RoomExit lacks an Interactable-layer collider (bundle built before the fix), add one;
    // attach MapFwPortalBody to the portal body quad (billboard + isOpen renderer toggle).
    private static void EnsureRiftInteractive()
    {
        try
        {
            var rifts = UnityEngine.Object.FindObjectsOfType<Rift>(true).Where(o => o != null && o.GetType().FullName == "Rift_RoomExit").ToArray();
            if (rifts.Length == 0) return;
            int intLayer = LayerMask.NameToLayer("Interactable");
            if (intLayer < 0) intLayer = 14;
            foreach (var r in rifts)
            {
                var cols = r.GetComponentsInChildren<Collider>(true).Where(c => c != null && c.gameObject.layer == intLayer).ToArray();
                if (cols.Length == 0)
                {
                    var cgo = new GameObject("Collider");
                    cgo.transform.SetParent(r.transform, false);
                    cgo.transform.localPosition = new Vector3(0f, 1.5f, 0f);
                    cgo.transform.localScale = new Vector3(4.61f, 3.9f, 0.37f);
                    cgo.layer = intLayer;
                    var box = cgo.AddComponent<BoxCollider>();
                    box.size = Vector3.one;
                    Debug.Log(Tag + " rift added Interactable Collider to " + r.gameObject.name + " layer=" + intLayer);
                }
                var bodyT = r.transform.Find("Fx Loop/Portal Body");
                if (bodyT != null && bodyT.gameObject.GetComponent<MapFwPortalBody>() == null)
                {
                    var drv = bodyT.gameObject.AddComponent<MapFwPortalBody>();
                    drv.Init(r, bodyT.GetComponent<MeshRenderer>());
                    Debug.Log(Tag + " rift attached portal body driver");
                }
            }
        }
        catch (Exception ex) { Debug.LogWarning(Tag + " rift fallback err " + ex.Message); }
    }
}

// Bills the portal body quad toward the main camera and toggles it with Rift.isOpen.
public class MapFwPortalBody : MonoBehaviour
{
    private Rift _rift;
    private MeshRenderer _mr;
    private Camera _cam;
    private bool _lastOpen;
    private bool _logged;
    public void Init(Rift rift, MeshRenderer mr) { _rift = rift; _mr = mr; _lastOpen = !rift.isOpen; }
    private void LateUpdate()
    {
        if (_rift == null || _mr == null) return;
        if (_cam == null) _cam = Camera.main;
        bool open = _rift.isOpen;
        if (_mr.enabled != open) _mr.enabled = open;
        if (_cam != null) transform.rotation = Quaternion.LookRotation(transform.position - _cam.transform.position, Vector3.up);
        if (!_logged || _lastOpen != open)
        {
            _logged = true; _lastOpen = open;
            Debug.Log("[MapFw] portalbody isOpen=" + open + " rendererEnabled=" + _mr.enabled + " cam=" + (_cam == null ? "<null>" : _cam.name));
        }
    }
}

// Fallback follow used only when CameraManager.focusedEntity is null / no CinemachineBrain.
public class MapFwFollowDriver : MonoBehaviour
{
    private Camera _cam;
    private Hero _hero;
    private Vector3 _offset;
    private int _tick;
    public void Init(Camera cam, Hero hero)
    {
        _cam = cam; _hero = hero;
        _offset = hero == null ? new Vector3(0f, 16f, -12f) : cam.transform.position - hero.Visual.GetBasePosition();
    }
    private void LateUpdate()
    {
        if (_cam == null || _hero == null) return;
        var target = _hero.Visual.GetBasePosition() + _offset;
        _cam.transform.position = Vector3.Lerp(_cam.transform.position, target, 1f - Mathf.Exp(-8f * Time.unscaledDeltaTime));
        if (_tick++ % 600 == 0) Debug.Log("[MapFw] follow driver camPos=" + _cam.transform.position);
    }
}
