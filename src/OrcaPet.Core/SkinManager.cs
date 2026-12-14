using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace OrcaPet.Core
{
    /// <summary>
    /// Discovers skin metadata from bin/skins/*/skin.json, enforces strict folder containment
    /// and .png extension checks, and resolves auto-switch skin matching by workspace/bot priority.
    /// </summary>
    public class SkinManager
    {
        private readonly string _skinsRoot;
        private readonly List<SkinDefinition> _skins = new List<SkinDefinition>();
        private readonly Dictionary<string, SkinDefinition> _byId = new Dictionary<string, SkinDefinition>(StringComparer.OrdinalIgnoreCase);

        public string SkinsRoot => _skinsRoot;
        public IList<SkinDefinition> Skins => _skins;

        public SkinManager(string skinsRoot = null)
        {
            _skinsRoot = !string.IsNullOrWhiteSpace(skinsRoot)
                ? skinsRoot
                : Path.Combine(RuntimeLogger.GetBaseDirectory(), "skins");
            ReloadMetadata();
        }

        public static bool IsSafeSkinId(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return false;
            string s = id.Trim();
            if (s.Length > 64) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-';
                if (!ok) return false;
            }
            return true;
        }

        public void ReloadMetadata()
        {
            _skins.Clear();
            _byId.Clear();

            if (Directory.Exists(_skinsRoot))
            {
                string[] dirs = Directory.GetDirectories(_skinsRoot);
                Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < dirs.Length; i++)
                {
                    string folderName = Path.GetFileName(dirs[i]);
                    if (!IsSafeSkinId(folderName)) continue;
                    SkinDefinition def = LoadSkinMetadata(dirs[i]);
                    if (def != null && !_byId.ContainsKey(def.Id))
                    {
                        _skins.Add(def);
                        _byId[def.Id] = def;
                    }
                }
            }

            EnsureBuiltinFallback("orca", "小虎鲸 Orca", BuiltinSkinKind.Orca);
            EnsureBuiltinFallback("mikan", "小橘猫 Mikan", BuiltinSkinKind.Cat);
            EnsureBuiltinFallback("wisp", "小云灵 Wisp", BuiltinSkinKind.Wisp);

            // 3. Apply local overrides (skins/local.overrides.json) with priority: local override > repo skin.json default
            ApplyLocalOverrides();
        }

        private void ApplyLocalOverrides()
        {
            string overridePath = Path.Combine(_skinsRoot, "local.overrides.json");
            if (!File.Exists(overridePath)) return;
            try
            {
                string json = File.ReadAllText(overridePath, Encoding.UTF8);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return;

                foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
                {
                    if (!IsSafeSkinId(prop.Name)) continue;
                    if (!_byId.TryGetValue(prop.Name, out SkinDefinition skin)) continue;

                    var overridden = new List<string>();
                    if (prop.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in prop.Value.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String)
                            {
                                string s = item.GetString()?.Trim();
                                if (!string.IsNullOrEmpty(s)) overridden.Add(s);
                            }
                        }
                    }
                    else if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        string raw = prop.Value.GetString() ?? "";
                        string[] parts = raw.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries);
                        for (int i = 0; i < parts.Length; i++)
                        {
                            string s = parts[i].Trim();
                            if (!string.IsNullOrEmpty(s)) overridden.Add(s);
                        }
                    }
                    else
                    {
                        // Invalid value type (number/bool/object/null): skip this key and keep repo skin.json default
                        continue;
                    }
                    skin.ForTargets = overridden;
                }
            }
            catch { }
        }

        private void EnsureBuiltinFallback(string id, string displayName, BuiltinSkinKind kind)
        {
            if (_byId.ContainsKey(id)) return;
            var def = new SkinDefinition
            {
                Id = id,
                DisplayName = displayName,
                FolderPath = Path.Combine(_skinsRoot, id),
                FallbackBuiltin = kind,
                Fps = 10,
                Size = 96
            };
            _skins.Add(def);
            _byId[id] = def;
        }

        public SkinDefinition GetById(string skinId)
        {
            if (!string.IsNullOrWhiteSpace(skinId) && _byId.TryGetValue(skinId.Trim(), out SkinDefinition found))
                return found;
            if (_byId.TryGetValue("orca", out SkinDefinition orca))
                return orca;
            return _skins.Count > 0 ? _skins[0] : null;
        }

        /// <summary>
        /// Priority: workspace dedicated > bot dedicated > manual selected skin.
        /// Picks the most recently started active task when multiple run in parallel.
        /// </summary>
        public SkinDefinition ResolveDesiredSkin(PollSnapshot snapshot, AppSettings settings)
        {
            SkinDefinition manualSkin = GetById(settings?.SkinId);

            if (settings == null || !settings.AutoSwitch || snapshot == null || !snapshot.Connected || snapshot.RunningCount == 0)
                return manualSkin;

            ActiveTaskItem newest = null;
            for (int i = 0; i < snapshot.ActiveItems.Count; i++)
            {
                ActiveTaskItem item = snapshot.ActiveItems[i];
                if (newest == null || item.RecencyKey > newest.RecencyKey)
                    newest = item;
            }

            if (newest == null) return manualSkin;

            SkinDefinition wsMatch = FindMatchingSkin("workspace:", newest.WorkspaceName, newest.WorktreeId);
            if (wsMatch != null) return wsMatch;

            string botCandidate = !string.IsNullOrWhiteSpace(newest.BotName) ? newest.BotName : newest.WorkspaceName;
            SkinDefinition botMatch = FindMatchingSkin("bot:", botCandidate, null);
            if (botMatch != null) return botMatch;

            return manualSkin;
        }

        private SkinDefinition FindMatchingSkin(string prefix, string primaryName, string worktreeId)
        {
            if (string.IsNullOrWhiteSpace(primaryName) && string.IsNullOrWhiteSpace(worktreeId))
                return null;

            string name = (primaryName ?? "").Trim();
            string wtId = (worktreeId ?? "").Trim();

            for (int i = 0; i < _skins.Count; i++)
            {
                SkinDefinition skin = _skins[i];
                if (skin.ForTargets == null || skin.ForTargets.Count == 0) continue;

                for (int j = 0; j < skin.ForTargets.Count; j++)
                {
                    string rule = (skin.ForTargets[j] ?? "").Trim();
                    if (!rule.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;

                    string target = rule.Substring(prefix.Length).Trim();
                    if (string.IsNullOrEmpty(target)) continue;

                    if (!string.IsNullOrEmpty(name) && string.Equals(name, target, StringComparison.OrdinalIgnoreCase))
                        return skin;

                    if (prefix == "workspace:" && !string.IsNullOrEmpty(wtId))
                    {
                        if (wtId.EndsWith("\\" + target, StringComparison.OrdinalIgnoreCase)
                            || wtId.EndsWith("/" + target, StringComparison.OrdinalIgnoreCase))
                            return skin;
                    }
                }
            }
            return null;
        }

        public ResolvedSkinFramePaths ResolveFramePaths(SkinDefinition skin)
        {
            var result = new ResolvedSkinFramePaths();
            if (skin == null || string.IsNullOrEmpty(skin.FolderPath) || !Directory.Exists(skin.FolderPath))
                return result;

            result.DecodePixelWidth = Math.Min(128, Math.Max(48, skin.Size));
            CollectContainedPngs(skin.FolderPath, skin.IdleFrames, result.Idle);
            CollectContainedPngs(skin.FolderPath, skin.BusyFrames, result.Busy);
            CollectContainedPngs(skin.FolderPath, skin.SleepFrames, result.Sleep);
            CollectContainedPngs(skin.FolderPath, skin.BlinkFrames, result.Blink);
            CollectContainedPngs(skin.FolderPath, skin.WaitingFrames, result.Waiting);
            CollectContainedPngs(skin.FolderPath, skin.DoneFrames, result.Done);
            CollectContainedPngs(skin.FolderPath, skin.ErrorFrames, result.Error);
            return result;
        }

        private static void CollectContainedPngs(string folder, List<string> names, List<string> target)
        {
            if (names == null || string.IsNullOrEmpty(folder)) return;
            string folderAbs = Path.GetFullPath(folder);
            if (!folderAbs.EndsWith(Path.DirectorySeparatorChar.ToString()))
                folderAbs += Path.DirectorySeparatorChar;

            for (int i = 0; i < names.Count; i++)
            {
                string rel = names[i];
                if (string.IsNullOrWhiteSpace(rel)) continue;
                string full;
                try { full = Path.GetFullPath(Path.Combine(folderAbs, rel.Trim())); }
                catch { continue; }

                if (!full.StartsWith(folderAbs, StringComparison.OrdinalIgnoreCase)) continue;
                if (!Path.GetExtension(full).Equals(".png", StringComparison.OrdinalIgnoreCase)) continue;
                if (!File.Exists(full)) continue;
                target.Add(full);
            }
        }

        private SkinDefinition LoadSkinMetadata(string folderPath)
        {
            string folderName = Path.GetFileName(folderPath);
            string jsonPath = Path.Combine(folderPath, "skin.json");

            var def = new SkinDefinition
            {
                Id = folderName,
                DisplayName = folderName,
                FolderPath = folderPath,
                FallbackBuiltin = BuiltinSkinKind.Orca,
                Fps = 6,
                Size = 96
            };

            if (File.Exists(jsonPath))
            {
                try
                {
                    string json = File.ReadAllText(jsonPath, Encoding.UTF8);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        var root = doc.RootElement;
                        string disp = GetStr(root, "displayName");
                        if (!string.IsNullOrWhiteSpace(disp)) def.DisplayName = disp.Trim();

                        string name = GetStr(root, "name");
                        if (!string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(disp))
                            def.DisplayName = name.Trim();

                        def.FallbackBuiltin = ParseBuiltinKind(GetStr(root, "builtin"), folderName);

                        int fps = GetInt(root, "fps", 6);
                        if (fps >= 1 && fps <= 20) def.Fps = fps;

                        int size = GetInt(root, "size", 96);
                        if (size >= 48 && size <= 160) def.Size = size;

                        ReadStringOrArray(root, "for", def.ForTargets);

                        if (root.TryGetProperty("frames", out JsonElement framesEl) && framesEl.ValueKind == JsonValueKind.Object)
                        {
                            ReadStringOrArray(framesEl, "idle", def.IdleFrames);
                            ReadStringOrArray(framesEl, "busy", def.BusyFrames);
                            ReadStringOrArray(framesEl, "sleep", def.SleepFrames);
                            ReadStringOrArray(framesEl, "blink", def.BlinkFrames);
                            ReadStringOrArray(framesEl, "waiting", def.WaitingFrames);
                            if (def.WaitingFrames.Count == 0) ReadStringOrArray(framesEl, "confirm", def.WaitingFrames);
                            ReadStringOrArray(framesEl, "done", def.DoneFrames);
                            if (def.DoneFrames.Count == 0) ReadStringOrArray(framesEl, "happy", def.DoneFrames);
                            ReadStringOrArray(framesEl, "error", def.ErrorFrames);
                        }
                    }
                }
                catch { }
            }
            else
            {
                def.FallbackBuiltin = ParseBuiltinKind(null, folderName);
            }

            if (!def.HasExternalFrames)
            {
                AutoDiscoverFrames(folderPath, "idle", def.IdleFrames);
                AutoDiscoverFrames(folderPath, "busy", def.BusyFrames);
                AutoDiscoverFrames(folderPath, "sleep", def.SleepFrames);
                AutoDiscoverFrames(folderPath, "blink", def.BlinkFrames);
                AutoDiscoverFrames(folderPath, "waiting", def.WaitingFrames);
                AutoDiscoverFrames(folderPath, "done", def.DoneFrames);
                AutoDiscoverFrames(folderPath, "error", def.ErrorFrames);
            }

            if (!File.Exists(jsonPath) && !def.HasExternalFrames)
                return null;

            return def;
        }

        private static void AutoDiscoverFrames(string folder, string prefix, List<string> list)
        {
            try
            {
                string single = Path.Combine(folder, prefix + ".png");
                if (File.Exists(single)) list.Add(prefix + ".png");
                string[] numbered = Directory.GetFiles(folder, prefix + "_*.png");
                Array.Sort(numbered, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < numbered.Length; i++)
                    list.Add(Path.GetFileName(numbered[i]));
            }
            catch { }
        }

        private static void ReadStringOrArray(JsonElement obj, string prop, List<string> target)
        {
            if (!obj.TryGetProperty(prop, out JsonElement el)) return;
            if (el.ValueKind == JsonValueKind.String)
            {
                string s = el.GetString();
                if (!string.IsNullOrWhiteSpace(s)) target.Add(s.Trim());
            }
            else if (el.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in el.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        string s = item.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) target.Add(s.Trim());
                    }
                }
            }
        }

        private static BuiltinSkinKind ParseBuiltinKind(string builtin, string folderName)
        {
            string s = !string.IsNullOrWhiteSpace(builtin) ? builtin.Trim().ToLowerInvariant() : (folderName ?? "").ToLowerInvariant();
            if (s == "cat" || s == "mikan") return BuiltinSkinKind.Cat;
            if (s == "wisp") return BuiltinSkinKind.Wisp;
            return BuiltinSkinKind.Orca;
        }

        private static string GetStr(JsonElement obj, string prop)
        {
            if (obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String)
                return el.GetString();
            return null;
        }

        private static int GetInt(JsonElement obj, string prop, int fallback)
        {
            if (obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v))
                return v;
            return fallback;
        }
    }
}
